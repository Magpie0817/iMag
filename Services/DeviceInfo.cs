using Microsoft.UI.Xaml;

namespace iMag.Services;

/// <summary>
/// 一台已连接 iOS 设备的基础信息
/// </summary>
public class DeviceInfo
{
    public string? Udid { get; set; }
    public string? DeviceName { get; set; }
    public string? ProductType { get; set; }     // 如 iPhone15,2
    public string? ProductVersion { get; set; }   // iOS 版本
    public string? SerialNumber { get; set; }
    public string? DeviceClass { get; set; }      // iPhone / iPad
    public int? BatteryLevel { get; set; }        // 0-100

    /// <summary>实际连接方式（USB / Wi-Fi）。由 <see cref="DeviceEnumerator"/> 枚举得出。</summary>
    public DeviceConnectionKind Connection { get; set; } = DeviceConnectionKind.Usb;

    public bool IsWireless => Connection == DeviceConnectionKind.Network;

    /// <summary>连接方式文案（给信息网格 / 状态栏用）。</summary>
    public string ConnectionText => Connection == DeviceConnectionKind.Network ? "Wi-Fi" : "USB";

    /// <summary>
    /// 恢复 / DFU / pwned DFU 设备在列表里的占位项：没有 UDID（系统不提供），
    /// 只用于让用户能在设备切换器里选到它。
    /// </summary>
    public bool IsRecovery { get; set; }

    /// <summary>恢复设备的去重键：ECID + 模式。</summary>
    public string? RecoveryKey { get; set; }

    /// <summary>是否已与这台设备建立过 SSH 连接（越狱 OpenSSH，或 SSH ramdisk 通道）。</summary>
    public bool SshConnected =>
        !IsRecovery && !string.IsNullOrWhiteSpace(Udid) && SshSessions.IsConnected(Udid);

    /// <summary>设备名用默认前景色（未建立 SSH 连接时显示）。</summary>
    public Visibility PlainNameVisibility => SshConnected ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>设备名用绿色显示（已建立 SSH 连接时显示）。</summary>
    public Visibility SshNameVisibility => SshConnected ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>下拉框第二行文案：连接方式 + iOS 版本（恢复设备则标明模式）。</summary>
    public string Subtitle
    {
        get
        {
            if (IsRecovery) return "恢复 / DFU 设备";
            var head = ConnectionText + " 连接";
            if (!string.IsNullOrWhiteSpace(ProductVersion)) head += " | iOS " + ProductVersion;
            if (SshConnected) head += " | SSH";
            return head;
        }
    }
}
