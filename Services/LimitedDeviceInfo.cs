namespace iMag.Services;

/// <summary>精简模式（受限界面）的类型。</summary>
public enum LimitedModeKind
{
    /// <summary>设备已连接但用户无法「信任此电脑」。</summary>
    Untrusted,
    /// <summary>恢复模式（可以用软件退出）。</summary>
    Recovery,
    /// <summary>DFU 模式（需手动退出）。</summary>
    Dfu,
    /// <summary>pwned DFU 模式（需手动退出）。</summary>
    PwnedDfu
}

/// <summary>
/// 精简模式的数据：只保留「设备型号 / iOS 版本 / ECID / 标识」四项，
/// 标识在未信任时是 UDID、恢复 / DFU 模式下是序列号（此时没有 UDID）。
/// 外加模式本身的标题、提示与可用操作。恢复 / DFU / pwnedDFU 与「未信任」共用同一套界面。
/// </summary>
public sealed class LimitedDeviceInfo
{
    public LimitedModeKind Kind { get; init; } = LimitedModeKind.Untrusted;

    public string Model { get; init; } = "—";
    public string IosVersion { get; init; } = "—";
    public string Ecid { get; init; } = "—";

    /// <summary>第四行标识的标签：未信任时是「UDID」，恢复 / DFU 模式下是「序列号」。</summary>
    public string IdLabel { get; init; } = "UDID";
    /// <summary>第四行标识的值：未信任时填 UDID，恢复 / DFU 模式下填序列号（SRNM）。</summary>
    public string Udid { get; init; } = "—";

    /// <summary>模式标题，如「恢复模式」「DFU 模式」「设备未信任」。</summary>
    public string ModeText { get; init; } = "";
    /// <summary>模式说明文字。</summary>
    public string ModeHint { get; init; } = "";

    public bool CanExitRecovery => Kind == LimitedModeKind.Recovery;
    public bool CanRetryTrust => Kind == LimitedModeKind.Untrusted;
    public bool NeedsManualExit => Kind is LimitedModeKind.Dfu or LimitedModeKind.PwnedDfu;
}
