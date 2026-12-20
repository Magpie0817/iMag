using System;
using System.Collections.Generic;
using iMobileDevice;
using iMobileDevice.iDevice;
using iMobileDevice.Lockdown;
using iMobileDevice.Plist;

namespace iMag.Services;

/// <summary>设备与这台电脑之间的「信任（配对）」状态。</summary>
public enum DeviceTrustState
{
    /// <summary>探测失败：设备刚拔掉 / 驱动没就绪 / 原生库报错，读不到确定结论。</summary>
    Unknown,

    /// <summary>已配对，可以建立会话读取完整信息。</summary>
    Trusted,

    /// <summary>设备上已弹出（或应该弹出）「信任此电脑」，等待用户点按。</summary>
    WaitingForUser,

    /// <summary>
    /// 开机后尚未首次解锁：iOS 此时会限制配对和部分服务，必须先解锁一次。
    /// 首次解锁后即使屏幕再次锁定，也不应再拦（用户明确要求）。
    /// </summary>
    DeviceLocked,

    /// <summary>
    /// 这台电脑被设备明确拒绝过（用户在手机上点过「不信任」）。
    /// iOS 会记住 SystemBUID，此后不再弹窗，必须在手机上「还原位置与隐私」才能恢复。
    /// </summary>
    HostRejected,
}

/// <summary>
/// 一次信任探测的结果。
/// 设计要点：判定依据是「能否建立已配对的 lockdown 会话」，不再拿序列号/销售型号是否存在来猜 ——
/// 那两个字段读不到的原因很多（锁屏、会话降级、字段被裁剪），会把「已信任」误判成「未信任」。
/// </summary>
public sealed class TrustResult
{
    public DeviceTrustState State { get; init; } = DeviceTrustState.Unknown;

    /// <summary>原生错误码 / 判定依据，写日志用。</summary>
    public string Detail { get; init; } = "";

    /// <summary>配对记录文件是否可写；false 表示新配对结果保存不下来（下次启动又变回未信任）。</summary>
    public bool PairRecordWritable { get; init; } = true;

    /// <summary>本机是否已经存有这台设备的配对记录（说明以前信任过）。</summary>
    public bool HasPairRecord { get; init; }

    public bool Trusted => State == DeviceTrustState.Trusted;

    /// <summary>引导页标题。</summary>
    public string Title => State switch
    {
        DeviceTrustState.Trusted => "设备已信任",
        DeviceTrustState.WaitingForUser => "等待在设备上点\"信任\"",
        DeviceTrustState.DeviceLocked => "请解锁设备屏幕",
        DeviceTrustState.HostRejected => "请先解锁设备，再重新检测",
        _ => "无法读取设备的信任状态",
    };

    /// <summary>引导页正文（一句可执行的提示）。</summary>
    public string Hint => State switch
    {
        DeviceTrustState.WaitingForUser => "在设备上点\"信任\"。",
        DeviceTrustState.DeviceLocked => "开机后先解锁一次设备屏幕；解锁后会自动继续。",
        DeviceTrustState.HostRejected => "这台电脑已被该设备标记为不信任，需在设备上还原位置与隐私。",
        DeviceTrustState.Trusted => "设备已就绪。",
        _ => "重新插拔数据线后再试。",
    };

    /// <summary>分步操作（信任 / 解锁页按状态展示）。</summary>
    public IReadOnlyList<string> Steps => State switch
    {
        DeviceTrustState.DeviceLocked => new[]
        {
            "解锁 iPhone 屏幕（开机后的首次解锁）。",
            "解锁后会自动继续；之后即使再次锁屏也不影响连接。",
            "若未自动继续，点\"重新检测\"。",
        },
        DeviceTrustState.WaitingForUser => new[]
        {
            "解锁 iPhone。",
            "在\"要信任此电脑吗？\"中点\"信任\"并输入密码。",
            "完成后自动进入主界面。",
        },
        DeviceTrustState.HostRejected => new[]
        {
            "解锁 iPhone。",
            "点\"重新检测\"。",
            "若仍失败：设置 → 通用 → 传输或还原 iPhone → 还原。",
            "选择\"还原位置与隐私\"，重新插拔后点\"信任\"。",
        },
        _ => new[]
        {
            "换一根支持数据传输的数据线。",
            "换一个 USB 口。",
            "重启设备与电脑后再试。",
        },
    };

    public static TrustResult Unknown(string detail, bool writable = true)
        => new() { State = DeviceTrustState.Unknown, Detail = detail, PairRecordWritable = writable };
}

/// <summary>
/// 设备信任 / 解锁状态的唯一判定入口。
///
/// 显示优先级（用户确认）：
///   1. 开机后尚未首次解锁 → <see cref="DeviceTrustState.DeviceLocked"/>（最高）
///   2. 未信任 → <see cref="DeviceTrustState.WaitingForUser"/>
///   3. 已解锁且已信任 → <see cref="DeviceTrustState.Trusted"/>，此时才加载详情
///
/// 判定顺序：
///   1. 不握手连接 + <c>lockdownd_start_session</c> —— **静默**，绝不弹窗；
///      成功即已配对，再检查是否已首次解锁（syslog_relay）。
///   2. 会话因 <c>PasswordProtected</c> 失败 → 直接报「请解锁设备屏幕」，不继续配对。
///   3. 其余失败一律视为未信任；允许配对时清理失效的本机配对记录并重试握手。
/// </summary>
public static class DeviceTrust
{
    /// <summary>探测（不弹信任框）。</summary>
    public static TrustResult Probe(string udid)
    {
        try
        {
            NativeGate.EnsureLoaded();
            lock (NativeGate.Gate)
            {
                using var device = DeviceEnumerator.Open(udid);
                var result = Establish(udid, device, allowPair: false, out var client);
                client?.Dispose();
                return result;
            }
        }
        catch (Exception ex)
        {
            App.Log("信任探测失败: " + ex.Message);
            return TrustResult.Unknown("探测异常: " + ex.Message);
        }
    }

    /// <summary>
    /// 在已打开的 device 句柄上建立会话，并顺带判定信任状态。
    /// 返回的 <paramref name="client"/> 交由调用方释放：
    /// 已信任时是「已握手 + 已建立会话」的客户端；未信任时是「不握手」的降级客户端（可能为 null）。
    /// </summary>
    public static TrustResult Establish(string udid, iDeviceHandle device, bool allowPair, out LockdownClientHandle client)
    {
        client = default!;
        var ld = LibiMobileDevice.Instance.Lockdown;

        // Wi-Fi 链路必须握手：网络上的 lockdown 要用配对记录里的主机证书开 SSL，
        // 不握手的客户端连会话都起不来（见 DeviceEnumerator 的同类说明）。
        bool needsHandshake = DeviceEnumerator.KindOf(udid) == DeviceConnectionKind.Network;

        string sessionError = "skipped";
        string? untrustedBuid = null;
        LockdownClientHandle? probe = null;
        bool writable = LockdownStore.IsRecordWritable(udid);
        bool hasRecord = !string.IsNullOrWhiteSpace(LockdownStore.PairRecordHostId(udid));

        if (!needsHandshake)
        {
            // ── 1) 静默探测：能不能直接建立会话（不会弹任何东西）──
            var open = ld.lockdownd_client_new(device, out probe, "iMag");
            if (open != LockdownError.Success || probe == null)
            {
                probe?.Dispose();
                return TrustResult.Unknown("lockdownd 连接失败（" + open + "）");
            }

            // 会话必须带「本机对这台设备」的 HostID（配对记录里的那个）；
            // 传 null 会得到 MissingHostId，传 SystemBUID 会得到 InvalidHostId（实测）。
            var hostId = LockdownStore.PairRecordHostId(udid);
            if (!string.IsNullOrWhiteSpace(hostId))
            {
                int errCode = 0;
                var start = ld.lockdownd_start_session(probe, hostId, out _, ref errCode);
                if (start == LockdownError.Success)
                {
                    client = probe;      // 复用这个已建立会话的连接，交给调用方读取详情
                    // 已配对不等于已经可用：开机后首次解锁前，会话仍可能建立，
                    // 但部分服务（例如 syslog_relay）会返回 PasswordProtected。
                    // 首次解锁一次后，即使再锁屏，服务也保持可用；这里只拦“首次解锁前”。
                    if (NeedsFirstUnlock(probe, out var lockProbeDetail))
                    {
                        return new TrustResult
                        {
                            State = DeviceTrustState.DeviceLocked,
                            Detail = "session ok, " + lockProbeDetail,
                            PairRecordWritable = writable,
                            HasPairRecord = true,
                        };
                    }
                    return new TrustResult
                    {
                        State = DeviceTrustState.Trusted,
                        Detail = "session ok",
                        PairRecordWritable = writable,
                        HasPairRecord = true,
                    };
                }
                sessionError = $"{start}({errCode})";

                // 解锁层级最高：会话被密码保护挡住时，即使还没配对也先让用户解锁。
                // 解锁后再继续判断信任，不在这里弹配对框。
                if (start == LockdownError.PasswordProtected)
                {
                    client = probe;
                    return new TrustResult
                    {
                        State = DeviceTrustState.DeviceLocked,
                        Detail = "session=" + sessionError,
                        PairRecordWritable = writable,
                        HasPairRecord = hasRecord,
                    };
                }
            }
            else
            {
                sessionError = "no-pair-record";
            }

            // 未配对会话仍能读到 UntrustedHostBUID：iOS 明确记下「这台电脑不可信」时会带出来
            untrustedBuid = ReadString(probe, "UntrustedHostBUID");
        }

        // ── 2) 没有建立配对会话：显示“未信任 / 等待点击信任” ──
        // 不再用 UntrustedHostBUID 判 HostRejected：设备刚开机、还原位置与隐私后，
        // 本机可能还留着旧记录，但 UnknownHost / InvalidHostId 并不意味着用户刚点了“不信任”。
        // 显示优先级是“未解锁 > 未信任 > 加载详情”，这里只负责未信任这一层。
        if (!allowPair)
        {
            client = probe ?? OpenBasic(device);
            return new TrustResult
            {
                State = DeviceTrustState.WaitingForUser,
                Detail = $"session={sessionError}, buid={untrustedBuid ?? "空"}, record={(hasRecord ? "有" : "无")}",
                PairRecordWritable = writable,
                HasPairRecord = hasRecord,
            };
        }

        // ── 3) 允许配对：让设备弹「信任此电脑」，并按返回码区分原因 ──
        // 先放开探测连接，避免同一台设备上同时挂两个 lockdown 客户端。
        probe?.Dispose();

        var pair = ld.lockdownd_client_new_with_handshake(device, out LockdownClientHandle hs, "iMag");
        if (pair == LockdownError.InvalidHostId && hasRecord && !needsHandshake)
        {
            // “还原位置与隐私”之后设备已经不再信任这台电脑，但本机还留着旧记录；
            // 不删掉的话 iOS 会一直返回 InvalidHostId，不会再弹“要信任此电脑吗”。
            // 已在上面优先处理了锁屏；这里只在允许配对时清理，并重试一次握手。
            hs?.Dispose();
            if (LockdownStore.DeleteRecord(udid, out var deleteDetail))
            {
                hasRecord = false;
                DiagTracer.Trace("Device", "清理失效配对记录成功: " + deleteDetail);
                pair = ld.lockdownd_client_new_with_handshake(device, out hs, "iMag");
            }
            else
            {
                DiagTracer.Trace("Device", "清理失效配对记录失败: " + deleteDetail);
            }
        }
        if (pair == LockdownError.Success && hs != null)
        {
            client = hs;
            if (NeedsFirstUnlock(hs, out var pairedLockDetail))
            {
                return new TrustResult
                {
                    State = DeviceTrustState.DeviceLocked,
                    Detail = "paired, " + pairedLockDetail,
                    PairRecordWritable = writable,
                    HasPairRecord = true,
                };
            }
            return new TrustResult
            {
                State = DeviceTrustState.Trusted,
                Detail = "paired",
                PairRecordWritable = writable,
                HasPairRecord = true,
            };
        }
        hs?.Dispose();

        var state = Map(pair);
        DiagTracer.Trace("Device", $"配对未成功: {pair}（session={sessionError}, buid={untrustedBuid ?? "空"}）");

        // 降级：拿一个不握手的客户端，供调用方读取基础键
        client = OpenBasic(device);
        return new TrustResult
        {
            State = state,
            Detail = $"pair={pair}, session={sessionError}, buid={untrustedBuid ?? "空"}",
            PairRecordWritable = writable,
            HasPairRecord = hasRecord,
        };
    }

    private static LockdownClientHandle OpenBasic(iDeviceHandle device)
    {
        try
        {
            var ld = LibiMobileDevice.Instance.Lockdown;
            if (ld.lockdownd_client_new(device, out LockdownClientHandle basic, "iMag") == LockdownError.Success)
                return basic;
        }
        catch (Exception ex)
        {
            App.Log("建立基础 lockdown 会话失败（忽略）: " + ex.Message);
        }
        return default!;
    }

    /// <summary>
    /// 已建立会话后判断“开机后是否尚未首次解锁”：启动一次 syslog_relay 服务（不连接、立刻释放）。
    /// iOS 在首次解锁前会返回 PasswordProtected；首次解锁后即使再次锁屏也能正常启动，
    /// 因此不能把它当成“当前屏幕锁定”。其它服务错误不当作锁屏，避免误拦设备。
    /// </summary>
    private static bool NeedsFirstUnlock(LockdownClientHandle client, out string detail)
    {
        detail = "";
        try
        {
            var ld = LibiMobileDevice.Instance.Lockdown;
            var start = ld.lockdownd_start_service(client, "com.apple.syslog_relay",
                out LockdownServiceDescriptorHandle service);
            LockdownServiceDescriptorHandle? descriptor = service;
            descriptor?.Dispose();
            if (start == LockdownError.PasswordProtected)
            {
                detail = "syslog_relay=PasswordProtected";
                return true;
            }
            if (start != LockdownError.Success)
                detail = "syslog_relay=" + start;
            return false;
        }
        catch (Exception ex)
        {
            detail = "lockprobe=" + ex.GetType().Name;
            return false;
        }
    }

    private static DeviceTrustState Map(LockdownError error) => error switch
    {
        LockdownError.PasswordProtected => DeviceTrustState.DeviceLocked,
        LockdownError.UserDeniedPairing => DeviceTrustState.WaitingForUser,
        LockdownError.PairingDialogResponsePending => DeviceTrustState.WaitingForUser,
        LockdownError.InvalidHostId => DeviceTrustState.WaitingForUser,
        LockdownError.PairingFailed => DeviceTrustState.WaitingForUser,
        LockdownError.MissingPairRecord => DeviceTrustState.WaitingForUser,
        LockdownError.SslError => DeviceTrustState.WaitingForUser,
        LockdownError.SessionInactive => DeviceTrustState.WaitingForUser,
        _ => DeviceTrustState.Unknown,
    };

    private static string? ReadString(LockdownClientHandle client, string key)
    {
        try
        {
            var ld = LibiMobileDevice.Instance.Lockdown;
            if (ld.lockdownd_get_value(client, null, key, out PlistHandle value) != LockdownError.Success
                || value == null)
                return null;
            using (value)
            {
                var plist = LibiMobileDevice.Instance.Plist;
                uint len = 0;
                plist.plist_to_xml(value, out string xml, ref len);
                return PlistXml.ParseString(xml);
            }
        }
        catch (Exception ex)
        {
            App.Log($"读取 {key} 失败（忽略）: {ex.Message}");
            return null;
        }
    }
}
