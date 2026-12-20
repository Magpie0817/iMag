using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace iMag.Services;

/// <summary>
/// 设备详情读取阶段。读取是同步的原生调用，但每完成一个阶段就把当前快照交给页面，
/// 让设备信息页可以先显示基础字段，而不是等磁盘 / 诊断全部读完。
/// </summary>
public enum DeviceDetailsLoadStage
{
    Initial = 0,
    Basic = 1,
    Battery = 2,
    Disk = 3,
    Diagnostics = 4,
    Complete = 5,
}

/// <summary>
/// 单台设备的完整详情（设备信息页 / 设备详情二级页展示用）。
/// 所有字段均允许为空：当某原生接口不可用时对应字段为 null，UI 显示为「—」。
/// </summary>
public sealed class DeviceDetails
{
    /// <summary>
    /// 给 UI 阶段回调用的浅拷贝。字符串不可变，里面没有可变集合，足够避免后台继续写字段时
    /// UI 同时读取同一个对象的竞争。
    /// </summary>
    public DeviceDetails Snapshot() => (DeviceDetails)MemberwiseClone();

    public string? Udid { get; set; }
    public string? DeviceName { get; set; }
    public string? DeviceClass { get; set; }        // iPhone / iPad / iPod
    public string? ProductType { get; set; }       // 原始型号，如 iPhone15,2
    public string? MarketingName { get; set; }      // 映射后的市场名
    public string? Cpu { get; set; }               // 映射后的芯片型号
    public string? DeviceModelNumber { get; set; }  // A 开头型号，如 A2785
    public string? ProductVersion { get; set; }     // iOS 版本
    public string? BuildVersion { get; set; }
    /// <summary>
    /// iBoot 版本（lockdown 的 FirmwareVersion，形如 iBoot-2817.1.1.0.1）。
    /// 与恢复模式下 irecovery 的 SRTG 同源：正常模式读到的值可以直接和恢复模式比对，
    /// 一致即说明这期间没刷过机。部分老系统不返回该键，此时为 null。
    /// </summary>
    public string? FirmwareVersion { get; set; }
    public string? SerialNumber { get; set; }       // 序列号
    public string? Imei { get; set; }               // 设备串号
    public string? ActivationState { get; set; }    // 激活状态（已激活 / 原始值）
    public string? ModelNumber { get; set; }        // 销售型号
    public string? Ecid { get; set; }               // ECID（十六进制显示）
    public long? EcidDecimal { get; set; }          // ECID（十进制，供点击切换）
    public string? DeviceColor { get; set; }        // 颜色
    public string? Region { get; set; }             // 销售地区
    public string? HardwareModel { get; set; }      // 硬件模型，如 D49AP
    public string? ChipId { get; set; }             // 芯片编号（lockdown ChipID 十进制）
    public string? BasebandVersion { get; set; }    // 基带版本
    public string? WiFiAddress { get; set; }        // WiFi(MAC) 地址
    public string? BluetoothAddress { get; set; }   // 蓝牙地址
    public string? PhoneNumber { get; set; }        // 电话号码
    public string? CpuArchitecture { get; set; }    // CPU 架构，如 arm64e

    /// <summary>实际连接方式（USB / Wi-Fi）。同一台设备同时两条链路时由枚举结果决定（优先 USB）。</summary>
    public DeviceConnectionKind Connection { get; set; } = DeviceConnectionKind.Usb;
    public string ConnectionText => Connection == DeviceConnectionKind.Network ? "Wi-Fi" : "USB";

    /// <summary>
    /// 本次读取时的信任（配对）状态。未信任时其余字段多半为空 —— 界面据此提示用户，
    /// 而不是把「读不到」笼统当成「设备有问题」。
    /// </summary>
    public TrustResult Trust { get; set; } = TrustResult.Unknown("未探测");

    public int? BatteryLevel { get; set; }          // 电量 %
    public bool? BatteryIsCharging { get; set; }
    public bool? ExternalConnected { get; set; }    // 是否外接电源/USB 供电（电池域 ExternalConnected）
    public double? ChargingPower { get; set; }      // 实时充电功率（瓦）；Windows USB 端口为主，libimobiledevice 兜底
    public int? BatteryHealth { get; set; }          // 电池寿命 %
    public int? CycleCount { get; set; }             // 充电次数
    public string? BatterySerial { get; set; }       // 电池序列号
    public int? BatteryDesignCapacity { get; set; }  // 设计容量 mAh
    public int? BatteryMaxCapacity { get; set; }     // 实际满充电容量 mAh
    public double? BatteryVoltage { get; set; }      // 电压 V
    public int? BatteryAmperage { get; set; }        // 电流 mA（充电为正、放电为负）
    public double? BatteryPower { get; set; }        // 瞬时功率 W（由电压×电流算出；充电为正、放电为负）
    public double? BatteryDepthOfDischarge { get; set; } // 放电深度 %（PresentDOD，缺失时按容量反推）
    public int? BatteryCurrentCapacity { get; set; } // 当前容量 mAh
    public int? BatteryDesignCycleCount { get; set; } // 设计循环次数（如 1000 次），用于算循环损耗
    public double? BatteryTemperature { get; set; }  // 电池温度 ℃
    public string? StorageType { get; set; }         // 硬盘类型（TLC / MLC / 闪存）
    public string? NandInfo { get; set; }            // NAND 原始信息（详情页展示）
    public long? TotalBytes { get; set; }            // 磁盘总容量
    public long? FreeBytes { get; set; }             // 磁盘剩余
    public string? ProductionDate { get; set; }      // 生产日期（序列号解码 / 电池出厂日期）

    // ---- 部件序列号（验机报告用；受系统限制多数键读不到时为 null，UI 显示「—」） ----
    public string? MotherBoardSerial { get; set; }   // 主板序列号（lockdown: MainBoard/Board/MLB SerialNumber）
    public string? RearCameraSerial { get; set; }    // 后置摄像头串号（尽力读取）
    public string? FrontCameraSerial { get; set; }   // 前置摄像头串号（尽力读取）
    public string? DisplaySerial { get; set; }       // 液晶显示屏序列号（尽力读取）
    public string? TouchIdSerial { get; set; }       // 指纹/触控串号（尽力读取）
}

/// <summary>
/// 信息网格中的一行：标签 + 值。
/// AltValue 非空时，单击值可在 Value 与 AltValue 之间切换（用于 ECID 十进制/十六进制）。
/// 实现 INotifyPropertyChanged，切换后绑定自动刷新。
/// </summary>
public sealed class InfoField : INotifyPropertyChanged
{
    private string _value;
    private string _original = "—";
    private bool _showAlt;

    public string Label { get; set; } = "";
    public string? AltValue { get; set; }

    /// <summary>
    /// 显示用的标签（当前语言）。为空时界面退回 <see cref="LabelText"/> 里的中文。
    ///
    /// 为什么不用 Label 直接换语言：Label 还是中文协议名 —— 云验机上传、验机报告字段映射、
    /// 页面里按 Label 查找特定行（f.Label == "激活状态"）全都依赖它，改了就全断。
    /// 所以翻译放在这个平行的显示字段上。
    /// </summary>
    public string DisplayLabel { get; set; } = "";

    /// <summary>XAML 绑定用：优先翻译后的标签，没有翻译就显示协议名（中文）。</summary>
    public string LabelText => DisplayLabel.Length > 0 ? DisplayLabel : Label;

    private string? _linkText;

    /// <summary>
    /// 值右侧的蓝色链接文字（如「电池信息」「原基带」）。为空则不显示任何链接。
    /// LinkKey 由页面自行解释（"battery" / "baseband"），InfoField 本身不做导航。
    ///
    /// 为什么是通知属性：基带结论是异步比对出来的（先显示版本号，几百毫秒后才补「原基带」），
    /// 一次性绑定的 LinkInlineText 不会刷新，用户就永远看不到那个链接。
    /// </summary>
    public string? LinkText
    {
        get => _linkText;
        set
        {
            if (_linkText == value) return;
            _linkText = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(LinkText)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(LinkInlineText)));
        }
    }

    public string? LinkKey { get; set; }

    /// <summary>
    /// 供 TextBlock 内联 Run 使用：值和链接现在渲染在同一个 TextBlock 里，
    /// 这样「电池信息」紧贴数值显示，而不是被按钮布局推到整列的右边缘。
    /// Run.Text 不接受 null 绑定值，所以这里保证返回空串而不是 null。
    /// </summary>
    public string LinkInlineText => LinkText ?? "";

    public string Value
    {
        get => _value;
        set => Set(ref _value, value);
    }

    public InfoField() { _value = "—"; }

    public InfoField(string label, string value, string? altValue = null)
    {
        Label = label;
        _value = value;
        _original = value;
        AltValue = altValue;
    }

    public bool CanToggle => !string.IsNullOrEmpty(AltValue);

    /// <summary>可切换时显示的提示；不可切换时为 null（不显示 ToolTip）。</summary>
    public string? Hint => CanToggle ? "点击切换十进制 / 十六进制" : null;

    public void Toggle()
    {
        if (!CanToggle) return;
        _showAlt = !_showAlt;
        Value = _showAlt ? AltValue! : _original;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
