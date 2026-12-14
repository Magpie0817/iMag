using System.Collections.Generic;

namespace iMag.Services;

/// <summary>
/// 设备字段清单的唯一来源。
///
/// 两套口径：
///   Build     — 设备详情页（点进设备后的完整清单，含名称/芯片/容量/部件等）
///   BuildHome — 设备主页信息卡（固件版本、越狱、激活、串号、ECID… 一屏能看完的那些）
///
/// 云验机取 BuildHome：只上传主页上能看到的**稳定**字段。
/// 电压、电流、功率、剩余电量、温度这类读数随充电和使用实时变化，
/// 上传后第二天再看必然对不上，没有比对价值，因此两套口径都不收录。
///
/// 字段标签全部走语言资源（Field.*），中文写在调用处做最后兜底。
/// </summary>
public static class DeviceFieldList
{
    /// <summary>
    /// 建一个字段：Label 保留中文协议名（上传 / 查找 / 报告映射都靠它），
    /// DisplayLabel 放当前语言的翻译，界面显示用 LabelText。
    /// </summary>
    private static InfoField F(string key, string zh, string en, string value, string? alt = null)
    {
        var f = new InfoField(zh, value) { DisplayLabel = L.T(key, zh, en) };
        if (alt != null) f.AltValue = alt;
        return f;
    }

    /// <summary>设备详情页的完整清单（详情页在此基础上补页内链接）。</summary>
    public static List<InfoField> Build(DeviceDetails d)
    {
        string Dash(string? s) => string.IsNullOrEmpty(s) ? "—" : s;
        string Num<T>(T? v, string suffix = "") where T : struct => v.HasValue ? $"{v.Value}{suffix}" : "—";

        var list = new List<InfoField>
        {
            F("Field.DeviceName", "设备名称", "Device name", Dash(d.DeviceName)),
            F("Field.DeviceClass", "设备类型", "Device class", Dash(d.DeviceClass)),
            F("Field.MarketingName", "设备型号", "Marketing name", Dash(d.MarketingName)),
            F("Field.ProductType", "产品类型", "Product type", Dash(d.ProductType) + (d.DeviceModelNumber != null ? $" ({d.DeviceModelNumber})" : "")),
            F("Field.DeviceModel", "设备模型", "Device model", Dash(d.DeviceModelNumber)),
            F("Field.ModelNumber", "销售型号", "Model number", Dash(d.ModelNumber)),
            F("Field.Serial", "序列号", "Serial number", Dash(d.SerialNumber)),
            F("Field.Imei", "IMEI", "IMEI", Dash(d.Imei)),
            F("Field.Ecid", "ECID", "ECID", string.IsNullOrEmpty(d.Ecid)
                ? "—"
                : d.Ecid + (d.EcidDecimal.HasValue ? $"（{d.EcidDecimal}）" : "")),
            F("Field.Udid", "UDID", "UDID", Dash(d.Udid)),
            F("Field.ChipId", "芯片编号", "Chip ID", Dash(d.ChipId)),
            F("Field.Cpu", "CPU", "CPU", Dash(d.Cpu)),
            F("Field.CpuArch", "CPU 架构", "CPU architecture", Dash(d.CpuArchitecture)),
            F("Field.HardwareModel", "硬件模型", "Hardware model", Dash(d.HardwareModel)),
            F("Field.Region", "销售地区", "Region", Dash(d.Region)),
            F("Field.ProductionDate", "生产日期", "Production date", Dash(d.ProductionDate)),
            F("Field.Color", "颜色", "Color", Dash(d.DeviceColor)),
            F("Field.Activation", "激活状态", "Activation", Dash(d.ActivationState)),
            F("Field.IosVersion", "固件版本", "iOS version", Dash(d.ProductVersion)),
            F("Field.Jailbreak", "越狱状态", "Jailbreak", JailbreakText(d)),
            F("Field.Build", "编译版本", "Build", Dash(d.BuildVersion)),
            F("Field.Baseband", "基带版本", "Baseband", Dash(d.BasebandVersion)),
            F("Field.PhoneNumber", "电话号码", "Phone number", Dash(d.PhoneNumber)),
            F("Field.WifiAddr", "WiFi 地址", "Wi-Fi address", Dash(d.WiFiAddress)),
            F("Field.BtAddr", "蓝牙地址", "Bluetooth address", Dash(d.BluetoothAddress)),
            F("Field.Charging", "正在充电", "Charging", d.BatteryIsCharging.HasValue
                ? (d.BatteryIsCharging.Value
                    ? L.T("Field.Yes", "是", "Yes")
                    : L.T("Field.No", "否", "No"))
                : "—"),
            F("Field.CycleCount", "充电次数", "Charge cycles",
                Num(d.CycleCount, L.T("Field.CycleUnit", " 次", " cycles"))),
            F("Field.BatteryHealth", "电池寿命", "Battery health",
                d.BatteryHealth.HasValue ? $"{d.BatteryHealth}%" : "—"),
            F("Field.StorageType", "硬盘类型", "Storage type", Dash(d.StorageType)),
            F("Field.TotalSpace", "磁盘总容量", "Total capacity",
                d.TotalBytes.HasValue ? $"{d.TotalBytes / 1_000_000_000.0:0.0} GB" : "—"),
            F("Field.FreeSpace", "磁盘剩余", "Available",
                d.FreeBytes.HasValue ? $"{d.FreeBytes / 1_000_000_000.0:0.0} GB" : "—"),
        };

        return list;
    }

    /// <summary>
    /// 设备主页信息卡的公共字段（「设备」页与云验机共用一份，避免两处各写一遍而慢慢跑偏）。
    ///
    /// 不含 FMI 激活锁与基带结论：这两项要联网异步查，由调用方拿到结果后自行追加，
    /// 否则会留下「正在查找…」这种半成品文案。
    /// </summary>
    public static List<InfoField> BuildHome(DeviceDetails d)
    {
        string Dash(string? s) => string.IsNullOrEmpty(s) ? "—" : s;

        // 越狱状态：命中多项时只放有序短名单，完整证据在「查看详情」里
        InfoField jailbreakField;
        if (JailbreakDetector.TryGetCached(d.Udid, out var jb))
        {
            jailbreakField = new InfoField("越狱状态", jb.FieldText)
            {
                DisplayLabel = L.T("Field.Jailbreak", "越狱状态", "Jailbreak"),
                LinkText = jb.Detected ? L.T("Field.Details", "查看详情", "Details") : null,
                LinkKey = jb.Detected ? "jailbreak" : null,
            };
        }
        else
        {
            jailbreakField = new InfoField("越狱状态",
                L.T("Field.Checking", "检测中…", "Checking..."))
            {
                DisplayLabel = L.T("Field.Jailbreak", "越狱状态", "Jailbreak"),
            };
        }

        return new List<InfoField>
        {
            F("Field.IosVersion", "固件版本", "iOS version", Dash(d.ProductVersion) + (d.BuildVersion != null ? $" ({d.BuildVersion})" : "")),
            jailbreakField,
            // 未激活时由调用方补「激活设备」链接
            F("Field.Activation", "激活状态", "Activation", Dash(d.ActivationState)),
            F("Field.ProductType", "产品类型", "Product type", Dash(d.ProductType) + (d.DeviceModelNumber != null ? $" ({d.DeviceModelNumber})" : "")),
            F("Field.ModelNumber", "销售型号", "Model number", Dash(d.ModelNumber)),
            F("Field.Imei", "IMEI", "IMEI", Dash(d.Imei)),
            F("Field.Serial", "序列号", "Serial number", Dash(d.SerialNumber)),
            F("Field.Ecid", "ECID", "ECID", Dash(d.Ecid), d.EcidDecimal.HasValue ? d.EcidDecimal.Value.ToString() : null),
            F("Field.Udid", "UDID", "UDID", Dash(d.Udid)),
            F("Field.ProductionDate", "生产日期", "Production date", Dash(d.ProductionDate)),
            F("Field.Region", "销售地区", "Region", Dash(d.Region)),
            F("Field.Cpu", "CPU", "CPU", Dash(d.Cpu)),
            F("Field.StorageType", "硬盘类型", "Storage type", Dash(d.StorageType)),
            F("Field.CycleCount", "充电次数", "Charge cycles", d.CycleCount.HasValue ? d.CycleCount.Value.ToString() : "—"),
            // 电池只留这个结论性字段：其余原始读数要么随充电变化，要么在电池工具里看
            F("Field.BatteryHealth", "电池寿命", "Battery health", d.BatteryHealth.HasValue ? $"{d.BatteryHealth}%" : "—"),
        };
    }

    private static string JailbreakText(DeviceDetails d)
        => JailbreakDetector.TryGetCached(d.Udid, out var jb)
            ? jb.FieldText
            : L.T("Field.Checking", "检测中…", "Checking...");
}
