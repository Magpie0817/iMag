using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace iMag.Services;

/// <summary>
/// 当前设备的 SSH 连接登记。
///
/// 两条来路：
///   1) 越狱设备（OpenSSH）：任何一次 <see cref="DeviceSsh.TryRun"/> 成功都会登记，走 usbmuxd 直连；
///   2) SSH ramdisk：<c>RamdiskToolPage</c> 打开 iproxy 通道并确认能登录后登记（带本地端口）。
///
/// 屏蔽 / 还原基带、读屏锁版本等工具只在这条登记存在（或直连探测成功）时可用；
/// 设备列表里对应设备也以绿色显示。
/// </summary>
public static class SshSessions
{
    public sealed class Session
    {
        /// <summary>设备 UDID；ramdisk 里拿不到时可能为空。</summary>
        public string? Udid { get; init; }

        /// <summary>&gt;0 表示走 ramdisk 工具留下的 iproxy 本地端口；0 表示走 usbmuxd 直连 Udid。</summary>
        public int LocalPort { get; init; }

        /// <summary>机型标识（如 iPhone5,2）；ramdisk 工具建立会话时带过来，用于 32 位机型判定。</summary>
        public string? ProductType { get; init; }

        public DateTime At { get; init; }

        public bool IsRamdisk => LocalPort > 0;
    }

    private static readonly object _sync = new();
    private static Session? _current;

    /// <summary>连接状态变化。可能在后台线程触发，订阅方自行切回 UI 线程。</summary>
    public static event Action? Changed;

    public static Session? Current
    {
        get { lock (_sync) return _current; }
    }

    /// <summary>该 UDID 的设备当前是否处于「SSH 已连接」状态。</summary>
    public static bool IsConnected(string? udid)
    {
        if (string.IsNullOrWhiteSpace(udid)) return false;
        lock (_sync)
            return _current?.Udid != null &&
                   string.Equals(_current.Udid, udid, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>登记一台已建立 SSH 连接的设备（localPort &gt; 0 时为 ramdisk 的 iproxy 端口）。</summary>
    public static void Mark(string? udid, int localPort = 0, string? productType = null)
    {
        string? normalized = string.IsNullOrWhiteSpace(udid) ? null : udid;
        if (normalized == null && localPort <= 0) return;

        lock (_sync)
        {
            string? pt = string.IsNullOrWhiteSpace(productType) ? null : productType!.Trim();

            // 同一会话又登记一次时，别把之前记下的机型冲掉
            if (pt == null && _current != null && _current.LocalPort == localPort &&
                string.Equals(_current.Udid, normalized, StringComparison.OrdinalIgnoreCase))
                pt = _current.ProductType;

            if (_current != null && _current.LocalPort == localPort &&
                string.Equals(_current.Udid, normalized, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(_current.ProductType, pt, StringComparison.OrdinalIgnoreCase))
                return;   // 没变化，不重复刷界面

            _current = new Session
            {
                Udid = normalized,
                LocalPort = localPort,
                ProductType = pt,
                At = DateTime.Now,
            };
        }
        Changed?.Invoke();
    }

    /// <summary>设备断开 / 重启后调用：只清匹配的那条。</summary>
    public static void Invalidate(string? udid)
    {
        bool changed = false;
        lock (_sync)
        {
            if (_current != null &&
                string.Equals(_current.Udid, udid, StringComparison.OrdinalIgnoreCase))
            {
                _current = null;
                changed = true;
            }
        }
        if (changed) Changed?.Invoke();
    }

    public static void Clear()
    {
        bool changed;
        lock (_sync)
        {
            changed = _current != null;
            _current = null;
        }
        if (changed) Changed?.Invoke();
    }

    /// <summary>在当前登记的通道上执行一段脚本。</summary>
    public static bool TryRun(string script, TimeSpan timeout,
        out string stdout, out string stderr, out string detail)
    {
        stdout = "";
        stderr = "";
        detail = "";

        var s = Current;
        if (s == null)
        {
            detail = "没有 SSH 连接";
            return false;
        }

        if (s.LocalPort > 0)
            return DeviceSsh.TryRunPort(s.LocalPort, script, timeout, out stdout, out stderr, out detail);

        if (!string.IsNullOrEmpty(s.Udid))
            return DeviceSsh.TryRun(s.Udid, script, timeout, out stdout, out stderr, out detail);

        detail = "没有可用的 SSH 通道";
        return false;
    }

    public static bool TryRun(string script, out string stdout, out string stderr, out string detail)
        => TryRun(script, TimeSpan.FromSeconds(20), out stdout, out stderr, out detail);

    /// <summary>
    /// 确保有一个可用的 SSH 会话：
    ///   1) 已有登记 → 先验证是否还通；
    ///   2) 对指定设备、以及当前枚举到的设备逐个尝试直连（越狱 OpenSSH / ramdisk 已挂上 usbmuxd）。
    /// 都没有返回 false，由界面提示用户先去 SSH ramdisk 工具里建立连接。
    /// </summary>
    public static async Task<bool> EnsureAsync(string? preferredUdid, CancellationToken ct = default)
    {
        var cur = Current;
        if (cur != null)
        {
            bool alive = await Task.Run(() =>
                TryRun("echo ok", TimeSpan.FromSeconds(6), out var o, out _, out _) &&
                o.Contains("ok", StringComparison.Ordinal)).ConfigureAwait(false);
            if (alive) return true;
            Invalidate(cur.Udid);
        }

        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(preferredUdid)) candidates.Add(preferredUdid!);
        try
        {
            foreach (var e in DeviceEnumerator.ListAll())
            {
                if (string.IsNullOrWhiteSpace(e.Udid)) continue;
                if (candidates.Exists(x => string.Equals(x, e.Udid, StringComparison.OrdinalIgnoreCase))) continue;
                candidates.Add(e.Udid);
            }
        }
        catch { }

        foreach (var udid in candidates)
        {
            ct.ThrowIfCancellationRequested();
            bool ok = await Task.Run(() =>
                DeviceSsh.TryRun(udid, "echo ok", TimeSpan.FromSeconds(6), out var o, out _, out _) &&
                o.Contains("ok", StringComparison.Ordinal)).ConfigureAwait(false);
            if (ok)
            {
                Mark(udid);   // DeviceSsh.TryRun 内部也会登记，这里兜底
                return true;
            }
        }

        return false;
    }
}
