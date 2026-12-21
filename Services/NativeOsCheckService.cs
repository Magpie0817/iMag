using System;

namespace iMag.Services;

public enum NativeOsCheckOutcome
{
    Match,
    Mismatch,
    Unknown,
    ImperfectDowngrade
}

/// <summary>“原生系统检测”的一次结果，供恢复模式页弹窗和工具页显示。</summary>
public sealed class NativeOsCheckResult
{
    public string Udid { get; init; } = "";
    public string Ecid { get; init; } = "";
    public string DeviceName { get; init; } = "";
    public string ProductType { get; init; } = "";
    public string IosVersion { get; init; } = "";
    public string IosBuild { get; init; } = "";
    public string IosRange { get; init; } = "";
    public string IBootVersion { get; init; } = "";
    public NativeOsCheckOutcome Outcome { get; init; }
    public string Verdict { get; init; } = "";
    public string Message { get; init; } = "";
    public string Detail { get; init; } = "";
    public DateTime CompletedAt { get; init; }
}

/// <summary>
/// 原生系统检测的跨页面状态：
/// 正常模式工具页记录 iOS 版本并发起进入恢复模式；恢复模式本地读到 iBoot 后联网查询服务器范围，
/// 再用服务器返回的 iOS 范围校验。若设备未进入恢复模式而直接进入 DFU，判为不完美降级。
/// </summary>
public static class NativeOsCheckService
{
    private sealed class PendingCheck
    {
        public string Udid { get; init; } = "";
        public string Ecid { get; init; } = "";
        public string DeviceName { get; init; } = "";
        public string ProductType { get; init; } = "";
        public string IosVersion { get; init; } = "";
        public string IosBuild { get; init; } = "";
    }

    private static readonly object Gate = new();
    private static PendingCheck? _pending;
    private static NativeOsCheckResult? _lastResult;

    public static event Action<NativeOsCheckResult>? Completed;

    public static bool IsPending
    {
        get { lock (Gate) return _pending != null; }
    }

    public static NativeOsCheckResult? LastResult
    {
        get { lock (Gate) return _lastResult; }
    }

    public static bool MatchesPendingTarget(RecoveryDeviceInfo info)
    {
        if (info == null) return false;
        lock (Gate) return _pending != null && TargetMatches(_pending, info);
    }

    /// <summary>开始一次检测前调用：先记下正常模式读到的 iOS 版本，再发送进入恢复模式指令。</summary>
    public static (bool Ok, string Message) Begin(
        string? udid, string? ecid, string? deviceName, string? productType,
        string? iosVersion, string? buildVersion)
    {
        var u = (udid ?? "").Trim();
        var e = DeviceIosCache.Normalize(ecid);
        var ios = (iosVersion ?? "").Trim();
        if (u.Length == 0) return (false, "没有选择正常模式设备");
        if (e.Length == 0 || e == "—") return (false, "没有读到设备 ECID，无法关联恢复模式设备");
        if (ios.Length == 0) return (false, "没有读到正常模式下的 iOS 版本");

        lock (Gate)
        {
            if (_pending != null) return (false, "已有一个原生系统检测正在进行");
            _lastResult = null;
            _pending = new PendingCheck
            {
                Udid = u,
                Ecid = e,
                DeviceName = (deviceName ?? "").Trim(),
                ProductType = (productType ?? "").Trim(),
                IosVersion = ios,
                IosBuild = (buildVersion ?? "").Trim()
            };
        }
        return (true, "");
    }

    public static void CancelPending()
    {
        lock (Gate) _pending = null;
    }

    /// <summary>
    /// DFU / pwnedDFU 情况：踢入恢复模式后设备直接进入 DFU，提示不完美降级。
    /// 恢复模式的结算由服务器联网查询完成后的 TryEvaluateWithServerRange 处理。
    /// </summary>
    public static NativeOsCheckResult? TryEvaluate(RecoveryDeviceInfo info)
    {
        if (info == null) return null;
        if (info.Mode is not (RecoveryMode.Dfu or RecoveryMode.PwnedDfu)) return null;

        PendingCheck? pending;
        lock (Gate)
        {
            if (_pending == null || !TargetMatches(_pending, info)) return null;
            pending = _pending;
            _pending = null;
        }

        return Publish(BuildDfuResult(pending, info));
    }

    /// <summary>
    /// 服务器联网查询已返回（guess 为 null 表示查询失败/未查到）。
    /// 只有目标设备当前仍能本地读到同一个 iBoot 时才结算，绝不在 iBoot 丢失时用服务器数据补全。
    /// </summary>
    public static NativeOsCheckResult? TryEvaluateWithServerRange(
        RecoveryDeviceInfo info, string? iboot, IbootGuess? guess)
    {
        if (info == null || info.Mode != RecoveryMode.Recovery) return null;
        var currentIboot = (info.Srtg ?? "").Trim();
        var usedIboot = (iboot ?? "").Trim();
        if (currentIboot.Length == 0 ||
            !string.Equals(currentIboot, usedIboot, StringComparison.OrdinalIgnoreCase))
            return null;

        PendingCheck? pending;
        lock (Gate)
        {
            if (_pending == null || !TargetMatches(_pending, info)) return null;
            pending = _pending;
            _pending = null;
        }

        return Publish(BuildServerRangeResult(pending, currentIboot, guess));
    }

    private static bool TargetMatches(PendingCheck pending, RecoveryDeviceInfo info)
    {
        var target = DeviceIosCache.Normalize(pending.Ecid);
        var current = DeviceIosCache.Normalize(info.Ecid);
        return target.Length > 0 &&
               string.Equals(target, current, StringComparison.OrdinalIgnoreCase);
    }

    private static NativeOsCheckResult Publish(NativeOsCheckResult result)
    {
        lock (Gate) _lastResult = result;
        try { Completed?.Invoke(result); }
        catch (Exception ex) { DiagTracer.Trace("NativeCheck", "完成事件异常（忽略）: " + ex.Message); }
        return result;
    }

    private static NativeOsCheckResult BuildServerRangeResult(
        PendingCheck p, string iboot, IbootGuess? guess)
    {
        var range = (guess?.Display ?? "").Trim();
        bool? inRange = guess == null ? null : IbootMapService.IsIosInGuessRange(guess, p.IosVersion);

        NativeOsCheckOutcome outcome;
        string verdict;
        string message;
        string detail;

        if (guess == null)
        {
            outcome = NativeOsCheckOutcome.Unknown;
            verdict = "无法判断";
            message = "无法判断设备是否为原生：服务器联网查询失败或没有返回结果";
            detail = "服务器联网查询没有得到可用的 iBoot→iOS 版本范围。";
        }
        else if (range.Length == 0 || inRange == null)
        {
            outcome = NativeOsCheckOutcome.Unknown;
            verdict = "无法判断";
            message = "无法判断设备是否为原生：服务器返回的 iBoot 对应范围不可用";
            detail = "该 iBoot 未匹配到有效的 iOS 版本范围，或版本范围过于发散。";
        }
        else if (inRange == true)
        {
            outcome = NativeOsCheckOutcome.Match;
            verdict = "可能是原生";
            message = $"iOS {range} 与本地读取的 iBoot 对应，设备可能是原生；" +
                      "请结合开机行为进一步判断（如开机logo是否闪烁，是否在开机过程中跑代码）";
            detail = $"正常模式读取的 iOS 版本：{p.IosVersion}";
        }
        else
        {
            outcome = NativeOsCheckOutcome.Mismatch;
            verdict = "非原生";
            message = $"iOS {p.IosVersion} 与 iBoot 对应的版本不符，设备非原生";
            detail = $"iBoot 对应系统范围：{range}";
        }

        return new NativeOsCheckResult
        {
            Udid = p.Udid,
            Ecid = p.Ecid,
            DeviceName = p.DeviceName,
            ProductType = p.ProductType,
            IosVersion = p.IosVersion,
            IosBuild = p.IosBuild,
            IosRange = range,
            IBootVersion = iboot,
            Outcome = outcome,
            Verdict = verdict,
            Message = message,
            Detail = detail,
            CompletedAt = DateTime.Now
        };
    }

    private static NativeOsCheckResult BuildDfuResult(PendingCheck p, RecoveryDeviceInfo info)
    {
        return new NativeOsCheckResult
        {
            Udid = p.Udid,
            Ecid = p.Ecid,
            DeviceName = p.DeviceName,
            ProductType = p.ProductType,
            IosVersion = p.IosVersion,
            IosBuild = p.IosBuild,
            IBootVersion = "",
            Outcome = NativeOsCheckOutcome.ImperfectDowngrade,
            Verdict = "设备为不完美降级",
            Message = "设备为不完美降级",
            Detail = "踢入恢复模式后设备没有进入恢复模式，而是直接进入了 DFU，无法读取 iBoot。",
            CompletedAt = DateTime.Now
        };
    }
}
