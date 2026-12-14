using System.Collections.Generic;

namespace iMag.Services;

/// <summary>
/// 「设备电池信息」工具的一次读取快照：关键指标 + 原始诊断项。
///
/// 为什么单独建一个类：工具页要的是「电压 / 电流 / 功率 / 循环次数 / 电池序列号 / 放电深度」
/// 这类密集刷新（2 秒一轮）的指标，走 GetDeviceDetails 会顺带读 AFC 磁盘、验机部件串号，
/// 太重；这里只做「电池域 + 诊断节点」两次请求。
/// </summary>
public sealed class BatterySnapshot
{
    public int? Level { get; set; }                  // 剩余电量 %
    public bool? IsCharging { get; set; }
    public bool? ExternalConnected { get; set; }
    public int? Health { get; set; }                 // 电池健康 %
    public int? CycleCount { get; set; }             // 循环次数
    public int? DesignCycleCount { get; set; }       // 设计循环次数
    public string? Serial { get; set; }              // 电池序列号
    public double? Voltage { get; set; }             // V
    public int? Amperage { get; set; }               // mA
    public double? Power { get; set; }               // W（带符号）
    public double? DepthOfDischarge { get; set; }    // 放电深度 %
    public double? Temperature { get; set; }         // ℃
    public int? DesignCapacity { get; set; }         // mAh
    public int? MaxCapacity { get; set; }            // mAh（满充）
    public int? CurrentCapacity { get; set; }        // mAh（当前）

    /// <summary>原始诊断项（键 → 值），页面「原始诊断项」面板直接展示，用于排查读不到的字段。</summary>
    public List<KeyValuePair<string, string>> Raw { get; } = new();

    /// <summary>从统一的 DeviceDetails 里搬字段（解析逻辑只写一份，避免两套算法漂移）。</summary>
    public static BatterySnapshot From(DeviceDetails d) => new()
    {
        Level = d.BatteryLevel,
        IsCharging = d.BatteryIsCharging,
        ExternalConnected = d.ExternalConnected,
        Health = d.BatteryHealth,
        CycleCount = d.CycleCount,
        DesignCycleCount = d.BatteryDesignCycleCount,
        Serial = d.BatterySerial,
        Voltage = d.BatteryVoltage,
        Amperage = d.BatteryAmperage,
        Power = d.BatteryPower,
        DepthOfDischarge = d.BatteryDepthOfDischarge,
        Temperature = d.BatteryTemperature,
        DesignCapacity = d.BatteryDesignCapacity,
        MaxCapacity = d.BatteryMaxCapacity,
        CurrentCapacity = d.BatteryCurrentCapacity,
    };
}
