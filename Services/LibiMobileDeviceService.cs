using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using iMobileDevice;
using iMobileDevice.iDevice;
using iMobileDevice.Lockdown;
using iMobileDevice.Plist;
using iMobileDevice.DiagnosticsRelay;
using iMobileDevice.Afc;

namespace iMag.Services;

/// <summary>
/// 基于 imobiledevice-net（libimobiledevice 的 C# 绑定）的设备读取实现。
/// 注意：libimobiledevice 非线程安全，所有原生调用统一走 NativeGate 锁。
///
/// 关键修复（刷机页 / 设备页崩溃 0xC0000374）：
/// 过去在定时器里频繁调用「按节点类型的 getter」（如 plist_get_string_val 读整数节点），
/// 会把 union 里的数值当指针解引用，写坏原生堆，进程退出时崩溃。
/// 现在一律用 lockdownd_get_value 取出整棵 plist，再用 plist_to_xml 导出 XML，
/// 所有键值都在托管代码中解析 —— 彻底规避「getter 类型不匹配」这一整类堆损坏。
/// </summary>
public class LibiMobileDeviceService : IDeviceService
{
    public IReadOnlyList<DeviceInfo> GetDevices()
    {
        NativeGate.EnsureLoaded();
        var result = new List<DeviceInfo>();

        lock (NativeGate.Gate)
        {
            var lockdown = iMobileDevice.LibiMobileDevice.Instance.Lockdown;

            // 一次枚举同时拿到 USB 与 Wi-Fi 设备（已按 UDID 去重、USB 优先）。
            // 注意：不能再用 idevice_get_device_list —— 新版原生库只返回 USB，
            // Wi-Fi 连接的设备会直接消失。
            var entries = DeviceEnumerator.ListAll();
            if (entries.Count == 0) return result;

            foreach (var entry in entries)
            {
                var udid = entry.Udid;
                iDeviceHandle? deviceHandle = null;
                LockdownClientHandle client = default!;
                try
                {
                    deviceHandle = DeviceEnumerator.Open(udid);

                    // USB：不自动配对握手，减少原生侧频繁会话；设备需先「信任此电脑」。
                    // Wi-Fi：**必须**握手 —— 网络链路上的 lockdown 要用配对记录里的
                    // 主机证书启用 SSL，无握手的 client 在无线链路上读不到任何键，
                    // 结果就是「设备明明在 Wi-Fi 上，应用里却一台都看不见」。
                    if (entry.Kind == DeviceConnectionKind.Network)
                    {
                        if (lockdown.lockdownd_client_new_with_handshake(deviceHandle, out client, "iMag")
                                != LockdownError.Success)
                            throw new InvalidOperationException("Wi-Fi 设备 lockdown 握手失败（需先通过 USB 信任并开启 Wi-Fi 同步）");
                    }
                    else
                    {
                        lockdown.lockdownd_client_new(deviceHandle, out client, "iMag").ThrowOnError();
                    }

                    var all  = ReadAllDict(client);
                    var info = new DeviceInfo { Udid = udid, Connection = entry.Kind };
                    info.DeviceName     = all.S("DeviceName");
                    info.ProductType    = all.S("ProductType");
                    info.ProductVersion = all.S("ProductVersion");
                    info.DeviceClass    = all.S("DeviceClass");
                    info.SerialNumber   = all.S("SerialNumber");

                    // 电量来自电池域（整数），同样经 plist_to_xml 安全取出。
                    var bat = ReadDomainDict(client, "com.apple.mobile.battery");
                    var lvl = bat?.L("BatteryCurrentCapacity");
                    if (lvl.HasValue && lvl.Value >= 0 && lvl.Value <= 100)
                        info.BatteryLevel = (int)lvl.Value;

                    result.Add(info);
                }
                catch (Exception ex)
                {
                    // 单台设备读取失败不影响其他设备（Wi-Fi 设备握手失败是最常见的一种）
                    DiagTracer.Trace("Device",
                        $"GetDevices: {(entry.Kind == DeviceConnectionKind.Network ? "Wi-Fi" : "USB")} " +
                        $"设备 {udid} 读取失败已跳过：{ex.Message}");
                }
                finally
                {
                    client?.Dispose();
                    deviceHandle?.Dispose();
                }
            }
        }

        return result;
    }

    public bool HasAnyDevice()
    {
        NativeGate.EnsureLoaded();
        lock (NativeGate.Gate)
        {
            // 与 GetDevices 用同一条枚举路径，避免「HasAnyDevice 说有、GetDevices 说是空」
            // 这种口径不一致把界面来回顶（恢复模式设备同时存在时尤其明显）。
            var count = DeviceEnumerator.ListAll().Count;
            App.Log("HasAnyDevice: 枚举到 " + count + " 台设备");
            return count > 0;
        }
    }

    public LimitedDeviceInfo GetLimitedInfo(string udid)
    {
        DiagTracer.Trace("Device", $"GetLimitedInfo 开始 udid={udid}");
        var fallback = new LimitedDeviceInfo
        {
            Udid = string.IsNullOrWhiteSpace(udid) ? "—" : udid,
            ModeText = "设备未信任",
            ModeHint = "无法读取设备信息，请在设备上点\"信任\"。"
        };
        try
        {
            NativeGate.EnsureLoaded();
            lock (NativeGate.Gate)
            {
                var lockdown = iMobileDevice.LibiMobileDevice.Instance.Lockdown;

                var deviceHandle = DeviceEnumerator.Open(udid);
                LockdownClientHandle client = default!;
                try
                {
                    // 不握手：设备未点「信任此电脑」时握手会挂起等弹窗。
                    // 无配对会话仍可读到 ProductVersion / ProductType / UniqueChipID 等基础键。
                    if (lockdown.lockdownd_client_new(deviceHandle, out client, "iMag") != LockdownError.Success)
                        return fallback;

                    var all = ReadAllDict(client);
                    var ver = all.S("ProductVersion");
                    var chip = all.L("UniqueChipID");
                    var productType = all.S("ProductType");
                    if (string.IsNullOrWhiteSpace(productType)) productType = all.S("HardwareModel");

                    var modelName = DeviceModelMap.Resolve(productType).Name;

                    var info = new LimitedDeviceInfo
                    {
                        Kind = LimitedModeKind.Untrusted,
                        Udid = fallback.Udid,
                        Model = string.IsNullOrWhiteSpace(modelName) || modelName == productType
                            ? (productType ?? "—")
                            : modelName,
                        IosVersion = string.IsNullOrWhiteSpace(ver) ? "—" : ver!,
                        Ecid = chip.HasValue ? "0x" + chip.Value.ToString("X") : "—",
                        ModeText = "设备未信任",
                        ModeHint = fallback.ModeHint
                    };
                    DiagTracer.Trace("Device",
                        $"GetLimitedInfo: Model={info.Model} iOS={info.IosVersion} ECID={info.Ecid}");
                    return info;
                }
                finally
                {
                    client?.Dispose();
                    deviceHandle.Dispose();
                }
            }
        }
        catch (Exception ex)
        {
            App.Log("GetLimitedInfo 失败（返回占位）: " + ex.Message);
            DiagTracer.Trace("Device", "GetLimitedInfo 异常: " + ex.Message);
            return fallback;
        }
    }

    public DeviceDetails? GetDeviceDetails(
        string udid,
        bool allowPair = true,
        Action<DeviceDetailsLoadStage, DeviceDetails>? progress = null,
        bool fastTrust = false)
    {
        DiagTracer.Trace("Device", $"GetDeviceDetails 开始 udid={udid} allowPair={allowPair} fastTrust={fastTrust}");
        NativeGate.EnsureLoaded();
        DeviceDetails? result = null;
        lock (NativeGate.Gate)
        {
            if (!DeviceEnumerator.TryOpen(udid, out var deviceHandle, out var openError))
            {
                DiagTracer.Trace("Device", $"GetDeviceDetails: 设备不在线（{openError}），跳过");
                return null;
            }
            LockdownClientHandle client = default!;
            try
            {
                // 关键修复（「设备已信任但读不到信任状态」）：
                // 不再用「序列号 / 销售型号是否为空」猜信任 —— 这两个字段读不到的原因很多
                // （锁屏、会话被降级、系统裁剪），会把已信任误判成未信任。
                // DeviceTrust 改成看「能否建立已配对的 lockdown 会话」，并按原生返回码区分
                // 等待用户点信任 / 设备锁屏 / 这台电脑被拒绝，界面据此给出可执行的提示。
                var trust = DeviceTrust.Establish(udid, deviceHandle, allowPair, out client);

                var d = new DeviceDetails
                {
                    Udid = udid,
                    Connection = DeviceEnumerator.KindOf(udid),
                    Trust = trust,
                };

                if (client == null)
                {
                    result = d;
                    return d;      // 连基础会话都建不起来：只带回 UDID 与信任状态
                }

                var all = ReadAllDict(client);
                App.Log("GetDeviceDetails: ReadAllDict 完成");
                d.DeviceName     = all.S("DeviceName");
                d.DeviceClass    = all.S("DeviceClass");
                d.ProductType    = all.S("ProductType");
                d.ProductVersion = all.S("ProductVersion");
                d.BuildVersion   = all.S("BuildVersion");
                // iBoot 版本：正常模式也能读到（就是恢复模式的 SRTG），
                // 供「恢复模式 iOS 版本对照表」上报使用；个别老系统没有这个键。
                d.FirmwareVersion = all.S("FirmwareVersion") ?? all.S("iBootVersion");
                d.SerialNumber   = all.S("SerialNumber");
                d.Imei           = all.S("InternationalMobileEquipmentIdentity");
                d.ActivationState = FormatActivation(all.S("ActivationState"));
                d.ModelNumber    = all.S("ModelNumber");
                var ucid = all.L("UniqueChipID");
                d.EcidDecimal = ucid;
                d.Ecid = ucid.HasValue ? "0x" + ucid.Value.ToString("X") : null;
                // 颜色：按代际决定读正面（DeviceColor）还是背面（DeviceEnclosureColor）。
                // DeviceEnclosureColor 属于私有键，ReadAllDict() 不保证会带出来，需要单独取。
                var colorGroup = DeviceColorRules.Classify(d.ProductType);
                var enclosureColorRaw = DeviceColorRules.NeedsEnclosureColor(colorGroup)
                    ? ReadStringValue(client, "DeviceEnclosureColor")
                    : null;
                d.DeviceColor = FormatColor(
                    colorGroup, d.ProductType, d.ModelNumber,
                    all.S("DeviceColor"), enclosureColorRaw);
                d.HardwareModel = all.S("HardwareModel");
                d.Udid = all.S("UniqueDeviceID") ?? udid;

                // 详情页扩展键：芯片编号 / 基带 / WiFi / 蓝牙 / 电话 / CPU 架构
                d.ChipId          = all.L("ChipID")?.ToString();
                d.BasebandVersion = all.S("BasebandVersion");
                d.WiFiAddress     = all.S("WiFiAddress");
                d.BluetoothAddress = all.S("BluetoothAddress");
                d.PhoneNumber     = all.S("PhoneNumber");
                d.CpuArchitecture = all.S("CPUArchitecture");

                // 销售地区：先取原始地区码（供 A 型号地区变体匹配），再转中文名
                string? regionCode = DecodeRegionCode(d.ModelNumber) ?? DecodeRegionCode(all.S("RegionInfo"));
                d.Region       = FormatRegion(d.ModelNumber, all.S("RegionInfo"));

                // 产品类型 → 市场名 / CPU
                var (name, cpu) = DeviceModelMap.Resolve(d.ProductType);
                d.MarketingName = name;
                d.Cpu = cpu;
                // 产品类型 → A 开头具体型号（按地区码选变体，如 A2785）
                d.DeviceModelNumber = DeviceModelNumbers.Resolve(d.ProductType, regionCode);

                // 生产日期：尽力从序列号解码（仅老款 12 位序列号有效）
                d.ProductionDate = DecodeProductionDate(d.SerialNumber);

                // 部件序列号（验机报告用）：lockdown 键名因固件而异，逐一尝试；读不到为 null → UI 显示「—」
                d.MotherBoardSerial = all.S("MainBoardSerialNumber") ?? all.S("BoardSerialNumber")
                                   ?? all.S("MLBSerialNumber") ?? all.S("WirelessBoardSerialNumber");
                d.RearCameraSerial  = all.S("RearCameraSerialNumber") ?? all.S("BackCameraSerialNumber");
                d.FrontCameraSerial = all.S("FrontCameraSerialNumber");
                d.DisplaySerial     = all.S("DisplaySerialNumber") ?? all.S("LCDSerialNumber") ?? all.S("PanelSerialNumber");
                d.TouchIdSerial     = all.S("TouchIDSerialNumber") ?? all.S("FingerprintSerialNumber") ?? all.S("HomeButtonSerialNumber");

                ReportProgress(progress, DeviceDetailsLoadStage.Basic, d);

                // 信任检查快速路径：未通过信任时只带走基础键与信任状态。
                // 电池 / 存储 / 诊断都等真正进入设备信息页后再完整读取，
                // 避免“请解锁 / 等待点信任”被后面的详情读取拖住。
                if (fastTrust && !trust.Trusted)
                {
                    App.Log("GetDeviceDetails: fastTrust 未信任，跳过详情读取");
                    return d;
                }

                // 电量 / 充电 / 电池健康
                var bat = ReadDomainDict(client, "com.apple.mobile.battery");
                App.Log("GetDeviceDetails: 电池域读取完成");
                var lvl = bat?.L("BatteryCurrentCapacity");
                if (lvl.HasValue) d.BatteryLevel = (int)lvl.Value;
                d.BatteryIsCharging = bat?.B("BatteryIsCharging");
                d.ExternalConnected = bat?.B("ExternalConnected");
                var health = bat?.L("MaximumCapacityPercent") ?? bat?.L("BatteryHealthPercent");
                if (health.HasValue) d.BatteryHealth = (int)health.Value;
                var cycle = bat?.L("CycleCount");
                if (cycle.HasValue) d.CycleCount = (int)cycle.Value;
                // 电池序列号：电池域（com.apple.mobile.battery）偶尔就带，先存；诊断节点稍后 ??= 兜底
                d.BatterySerial = bat?.S("BatterySerialNumber");

                // 实时充电功率兜底：诊断节点（AppleSmartBattery）未提供电压/电流时，
                // 用电池域 com.apple.mobile.battery 的 Voltage / InstantAmperage 计算（USB 端口电压 × 电流）。
                // 诊断路径优先（ExtractBattery 已算），此处仅作补盲，使更多机型在充电时显示功率。
                if (!d.ChargingPower.HasValue)
                {
                    var bv = bat?.L("Voltage");
                    var ba = bat?.L("InstantAmperage") ?? bat?.L("Amperage");
                    // 仅当电流为正（充电，电流流入电池）才记为充电功率；放电（电流为负）不显示，
                    // 避免把耗电电流误算成「充电功率」。电压/电流仍照常记录供诊断。
                    // 仅当「设备报告在充电 + 电流为正（流入电池）」才记为充电功率；
                    // 未接电源时正电流只是系统工作电流，不能当充电功率显示。
                    if (bv.HasValue && ba.HasValue)
                    {
                        d.BatteryVoltage  ??= bv.Value / 1000.0;
                        d.BatteryAmperage ??= (int)ba.Value;
                        if (ba.Value > 0 && d.BatteryIsCharging != false)
                            d.ChargingPower = bv.Value * ba.Value / 1_000_000.0;
                    }
                    DiagTracer.Trace("Device",
                        $"充电功率(电池域兜底): BatteryIsCharging={d.BatteryIsCharging} " +
                        $"Voltage={bv} InstantAmperage={ba} ChargingPower={d.ChargingPower:0.000}");
                }

                ReportProgress(progress, DeviceDetailsLoadStage.Battery, d);

                // 磁盘容量（AFC，尽力而为）
                App.Log("GetDeviceDetails: 进入 ReadDisk(AFC)");
                ReadDisk(deviceHandle, d);
                App.Log("GetDeviceDetails: ReadDisk 完成");

                ReportProgress(progress, DeviceDetailsLoadStage.Disk, d);

                if (!fastTrust)
                {
                    // 诊断信息（一次 "All" 请求）：AppleSmartBattery 电压/电流（充电功率）、
                    // 设计容量/满充容量（电池寿命兜底）、电池出厂日期（生产日期兜底）、
                    // NAND 类型（TLC/MLC 尽力而为）
                    App.Log("GetDeviceDetails: 进入 ReadDiagnosticsAll");
                    ReadDiagnosticsAll(deviceHandle, d);
                    App.Log("GetDeviceDetails: ReadDiagnosticsAll 完成");

                    // 充电次数：电池域未给时再用 GasGauge 诊断补充（ReadDiagnosticsAll 已尽力读取）
                    if (!d.CycleCount.HasValue)
                    {
                        App.Log("GetDeviceDetails: 进入 ReadCycleCount(GasGauge)");
                        ReadCycleCount(deviceHandle, d);
                        App.Log("GetDeviceDetails: ReadCycleCount 完成");
                    }

                    ReportProgress(progress, DeviceDetailsLoadStage.Diagnostics, d);
                }
                else
                {
                    // 已信任但仍在信任检查快速路径：基础键 + 存储容量足够主体流程使用，
                    // 诊断数据留给设备信息页的完整读取。
                    App.Log("GetDeviceDetails: fastTrust 跳过诊断读取");
                }

                App.Log("GetDeviceDetails: 全部读取完成，返回");
                DiagTracer.Trace("Device",
                    $"GetDeviceDetails 完成 → ProductType={d.ProductType} ProductVersion={d.ProductVersion} " +
                    $"Build={d.BuildVersion} Baseband={d.BasebandVersion} Serial={Mask(d.SerialNumber)} " +
                    $"IMEI={Mask(d.Imei)} BatteryLevel={d.BatteryLevel} BatteryHealth={d.BatteryHealth} " +
                    $"CycleCount={d.CycleCount} TotalBytes={d.TotalBytes}");
                result = d;
            }
            catch
            {
                return null;
            }
            finally
            {
                client?.Dispose();
                deviceHandle.Dispose();
            }
        }

        // 出锁后读取 Windows USB 端口功率（主数据源），避免阻塞/死锁原生锁。
        if (result != null) ApplyWindowsChargingPower(result);
        if (result != null) ReportProgress(progress, DeviceDetailsLoadStage.Complete, result);

        // 设备连上就顺手把开发者镜像准备好：投屏、安装应用、取诊断都走开发者服务，
        // 「第一次用到才现挂」会让每个功能都多等几十秒的上传。
        // 内部走后台线程 + 静默失败，不会拖慢这次详情读取；未信任时不试（挂载需要配对）。
        if (result != null && result.Trust.Trusted && !string.IsNullOrEmpty(result.ProductVersion))
            iMag.Services.DeviceSupport.DeveloperImage.AutoPrepare(
                result.Udid, result.ProductVersion, result.BuildVersion);

        return result;
    }

    private static void ReportProgress(
        Action<DeviceDetailsLoadStage, DeviceDetails>? progress,
        DeviceDetailsLoadStage stage,
        DeviceDetails d)
    {
        if (progress == null) return;
        try
        {
            progress(stage, d.Snapshot());
        }
        catch (Exception ex)
        {
            // 回调只负责把快照交给页面；页面异常不能中断读取。
            App.Log("GetDeviceDetails 进度回调异常（忽略）: " + ex.Message);
        }
    }

    /// <summary>
    /// 出锁后调用：用 Windows USB 端口功率（主数据源）覆盖充电功率；
    /// 仅当设备确实在充电/外接时生效，否则保留 libimobiledevice 兜底值。
    /// 任何 Windows 侧失败都静默回退（不影响详情加载）。
    /// </summary>
    private static void ApplyWindowsChargingPower(DeviceDetails d)
    {
        // 未充电/未外接时无需端口功率；跳过 Windows 枚举以省开销。
        if (d.BatteryIsCharging != true && d.ExternalConnected != true)
        {
            DiagTracer.Trace("Device", "充电功率(Windows USB): 设备未充电/未外接，跳过");
            return;
        }
        try
        {
            var usb = UsbPowerReader.GetAppleDevicePower();
            DiagTracer.Trace("Device",
                $"充电功率(Windows USB): Success={usb.Success} {usb.Detail ?? ""} PowerW={usb.PowerW:0.00}");
            if (usb.Success && usb.PowerW >= 0.05)
            {
                // Windows 为主：成功即覆盖（用户决策）。libimobiledevice 值作为失败时保留的兜底。
                d.ChargingPower = usb.PowerW;
            }
        }
        catch (Exception ex)
        {
            DiagTracer.Trace("Device", $"充电功率(Windows USB 异常): {ex.Message}");
        }
    }

    public void Restart(string udid)
    {
        NativeGate.EnsureLoaded();
        lock (NativeGate.Gate)
        {
            var deviceHandle = DeviceEnumerator.Open(udid);
            try
            {
                var diag = iMobileDevice.LibiMobileDevice.Instance.DiagnosticsRelay;
                diag.diagnostics_relay_client_start_service(deviceHandle, out DiagnosticsRelayClientHandle client, "iMag").ThrowOnError();
                try { diag.diagnostics_relay_restart(client, DiagnosticsRelayAction.ActionFlagWaitForDisconnect).ThrowOnError(); }
                finally { client.Dispose(); }
            }
            finally { deviceHandle.Dispose(); }
        }
    }

    public void Shutdown(string udid)
    {
        NativeGate.EnsureLoaded();
        lock (NativeGate.Gate)
        {
            var deviceHandle = DeviceEnumerator.Open(udid);
            try
            {
                var diag = iMobileDevice.LibiMobileDevice.Instance.DiagnosticsRelay;
                diag.diagnostics_relay_client_start_service(deviceHandle, out DiagnosticsRelayClientHandle client, "iMag").ThrowOnError();
                try { diag.diagnostics_relay_shutdown(client, DiagnosticsRelayAction.ActionFlagWaitForDisconnect).ThrowOnError(); }
                finally { client.Dispose(); }
            }
            finally { deviceHandle.Dispose(); }
        }
    }

    // ---- 内部辅助 ----

    private static Dictionary<string, object?>? ReadAllDict(LockdownClientHandle client)
    {
        var lockdown = iMobileDevice.LibiMobileDevice.Instance.Lockdown;
        var plist    = iMobileDevice.LibiMobileDevice.Instance.Plist;
        if (lockdown.lockdownd_get_value(client, null, null, out PlistHandle value) != LockdownError.Success)
            return null;
        using (value)
        {
            uint len = 0;
            plist.plist_to_xml(value, out string xml, ref len);
            return PlistXml.ParseDict(xml);
        }
    }

    private static Dictionary<string, object?>? ReadDomainDict(LockdownClientHandle client, string domain)
    {
        var lockdown = iMobileDevice.LibiMobileDevice.Instance.Lockdown;
        var plist    = iMobileDevice.LibiMobileDevice.Instance.Plist;
        if (lockdown.lockdownd_get_value(client, domain, null, out PlistHandle value) != LockdownError.Success)
            return null;
        using (value)
        {
            uint len = 0;
            plist.plist_to_xml(value, out string xml, ref len);
            return PlistXml.ParseDict(xml);
        }
    }

    /// <summary>
    /// 单独读取一个 lockdown 键并转成字符串。
    /// DeviceEnclosureColor 不在 ReadAllDict 的常规输出里，需要按 key 再取一次。
    /// 读取失败（老系统没有这个键、设备未信任等）返回 null，由颜色规则回退到正面颜色。
    /// </summary>
    private static string? ReadStringValue(LockdownClientHandle client, string key)
    {
        try
        {
            var lockdown = iMobileDevice.LibiMobileDevice.Instance.Lockdown;
            if (lockdown.lockdownd_get_value(client, null, key, out PlistHandle value) != LockdownError.Success
                || value == null)
                return null;
            using (value)
            {
                var plist = iMobileDevice.LibiMobileDevice.Instance.Plist;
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

    private static void ReadDisk(iDeviceHandle deviceHandle, DeviceDetails d)
    {
        try
        {
            var afc = iMobileDevice.LibiMobileDevice.Instance.Afc;
            App.Log("ReadDisk: afc_client_start_service");
            if (afc.afc_client_start_service(deviceHandle, out AfcClientHandle afcHandle, "iMag") != AfcError.Success)
                return;
            try
            {
                if (afc.afc_get_device_info(afcHandle, out ReadOnlyCollection<string> info) != AfcError.Success) return;
                var dict = new Dictionary<string, string>();
                for (int i = 0; i + 1 < info.Count; i += 2) dict[info[i]] = info[i + 1];
                if (dict.TryGetValue("FSTotalBytes", out var t) && long.TryParse(t, out var total)) d.TotalBytes = total;
                if (dict.TryGetValue("FSFreeBytes", out var f) && long.TryParse(f, out var free)) d.FreeBytes = free;
            }
            finally { afcHandle.Dispose(); }
        }
        catch { }
    }

    private static void ReadCycleCount(iDeviceHandle deviceHandle, DeviceDetails d)
    {
        if (d.CycleCount.HasValue) return;
        try
        {
            var diag  = iMobileDevice.LibiMobileDevice.Instance.DiagnosticsRelay;
            var plist = iMobileDevice.LibiMobileDevice.Instance.Plist;
            App.Log("ReadCycleCount: diagnostics_relay_client_start_service");
            if (diag.diagnostics_relay_client_start_service(deviceHandle, out DiagnosticsRelayClientHandle client, "iMag") != DiagnosticsRelayError.Success)
                return;
            try
            {
                if (diag.diagnostics_relay_request_diagnostics(client, "GasGauge", out PlistHandle gas) != DiagnosticsRelayError.Success) return;
                using (gas)
                {
                    uint len = 0;
                    plist.plist_to_xml(gas, out string xml, ref len);
                    var root = PlistXml.ParseDict(xml);
                    var gg = PlistXml.FindDict(root, "GasGauge");
                    var cycle = gg?.L("CycleCount");
                    if (cycle.HasValue) d.CycleCount = (int)cycle.Value;
                }
            }
            finally { client.Dispose(); }
        }
        catch { }
    }

    /// <summary>
    /// 诊断采集：分别请求 "All" 与 "GasGauge"。不同固件返回结构不一（有的把各节点整体包在
    /// Diagnostics 之下、有的平铺），且 "All" 在部分固件上直接失败而单类型 GasGauge 可用——
    /// 此前电池电压 / 充电功率 / 电池序列号 / NAND / 生产日期全部读不到即因此（充电次数走的
    /// 是独立 GasGauge 请求所以正常）。两份结果都做「容器无关」的托管侧扫描，互为兜底。
    ///
    /// 关键稳定性修复：为每一次 request_diagnostics 单独建立并释放一个 diagnostics 客户端，
    /// 不复用同一个 relay 会话连发两个重型请求（重复复用同一会话是 libimobiledevice 在部分
    /// 固件上触发原生堆损坏 / 0xC000027B 闪退的高风险点）。每次会话失败都不影响其余请求。
    /// </summary>
    private static void ReadDiagnosticsAll(iDeviceHandle deviceHandle, DeviceDetails d)
    {
        // Wi-Fi（无线）链路：All / IORegistry 这两次请求会在网络上传输几百 KB 的 plist，
        // 而且整个传输期间独占 NativeGate 原生锁 —— 设备轮询、页面刷新都得排队，
        // 表现就是「无线连着，界面一会儿一卡」。无线链路只做定向电池条目，
        // 正好覆盖设备信息页/验机要用的循环次数、健康度、电池序列号、电压电流。
        bool wireless = d.Connection == DeviceConnectionKind.Network;

        var roots = new List<Dictionary<string, object?>>();
        try
        {
            if (!wireless)
            {
                // "IORegistry" 不是 request_diagnostics 的合法类型（只认 All / WiFi / GasGauge / NAND），
                // 以前把它列在这里等于每次白建一次 relay 会话；真正的 IORegistry 只能按条目查。
                foreach (var type in new[] { "All", "GasGauge" })
                {
                    try
                    {
                        App.Log($"ReadDiagnosticsAll: 建立 diagnostics 会话并请求 {type}");
                        var (node, ok) = RequestDiagnostics(deviceHandle, type);
                        if (!ok || node == null) continue;
                        using (node)
                        {
                            var parsed = ToManagedDict(node);
                            if (parsed == null) continue;
                            roots.Add(parsed);
                            // 返回可能整体包在 Diagnostics 之下：解包后同样加入候选
                            if (PlistXml.FindDict(parsed, "Diagnostics") is { } inner) roots.Add(inner);
                        }
                        App.Log($"ReadDiagnosticsAll: {type} 解析完成");
                    }
                    catch (Exception ex)
                    {
                        App.Log($"ReadDiagnosticsAll: {type} 请求失败（忽略）: " + ex.Message);
                    }
                }
            }
            else
            {
                DiagTracer.Trace("Battery", "Wi-Fi 链路：跳过整树诊断，只读定向电池条目");
            }

            // 电池节点：先按常见键名定位，再按内容特征（电压/电流/循环/电池序列号）扫描。
            // 这里遍历**所有**候选节点逐个合并，而不是只解析第一个 —— 见 EnumerateBatteryNodes。
            var batteryNode = roots.Count > 0 ? FindBatteryNode(roots) : null;
            if (roots.Count > 0) ExtractBatteryFromAll(roots, d);

            if (roots.Count > 0)
            {
                // 部件序列号（主板 / 摄像头 / 屏幕 / 指纹）：在诊断树里按键名模式尽力扫描
                foreach (var root in roots) ScanPartSerials(root, d);
            }

            // NAND 类型：诊断域基本拿不到（见 NandIoregistryEntries 的注释），IORegistry 条目
            // 才是唯一真实来源，而且不依赖诊断树是否请求成功，所以放在 if 之外。
            // 无线链路不查：每条目一次原生往返，会把 2 秒一轮的刷新拖垮。
            if (!wireless) EnsureStorageType(deviceHandle, roots, d);

            // 兜底：整树里没定位到电池节点，或关键字段（序列号 / 电压 / 循环次数）仍为空时，
            // 再定向读 AppleSmartBattery / AppleARMPMUCharger 条目。
            // 「电池信息」工具页走的正是定向条目 —— 若小工具能读到而详情页/验机读不到，
            // 说明该固件的 All 树结构和预期不一样（例如 All 被拒、GasGauge 里根本没有 Serial 键）。
            // 这条兜底把两条读取路径对齐，避免「同一个字段两个页面结论不同」。
            bool batteryIncomplete = batteryNode == null
                                     || string.IsNullOrEmpty(d.BatterySerial)
                                     || !d.BatteryVoltage.HasValue
                                     || !d.CycleCount.HasValue;
            if (batteryIncomplete)
            {
                foreach (var entry in new[] { "AppleSmartBattery", "AppleARMPMUCharger" })
                {
                    var (entryNode, entryOk) = QueryIoregistryEntry(deviceHandle, entry);
                    if (!entryOk || entryNode == null) continue;
                    using (entryNode)
                    {
                        var parsed = ToManagedDict(entryNode);
                        if (parsed == null || parsed.Count == 0) continue;
                        DiagTracer.Trace("Battery",
                            $"整树未取全电池字段，定向条目 {entry} 兜底：{parsed.Count} 个键");
                        // 同样走「所有候选节点合并」：定向条目可能只包一层，
                        // 真正的属性字典在 AppleSmartBattery / AppleARMPMUCharger 子节点里。
                        ExtractBatteryFromAll(new List<Dictionary<string, object?>> { parsed }, d);
                    }
                    // 电压 + 电池序列号都到手就够，不必再查另一个条目名
                    if (d.BatteryVoltage.HasValue && !string.IsNullOrEmpty(d.BatterySerial)) break;
                }
            }
        }
        catch (Exception ex)
        {
            App.Log("ReadDiagnosticsAll 处理异常（忽略）: " + ex.Message);
        }
    }

    /// <summary>
    /// 为单次诊断请求单独建立 diagnostics 会话：start_service → request_diagnostics → 返回 plist
    /// 句柄；会话无论成败都在 finally 中释放，避免复用会话导致原生堆损坏。
    /// </summary>
    private static (PlistHandle? node, bool ok) RequestDiagnostics(iDeviceHandle deviceHandle, string type)
    {
        var diag = iMobileDevice.LibiMobileDevice.Instance.DiagnosticsRelay;
        if (diag.diagnostics_relay_client_start_service(deviceHandle, out DiagnosticsRelayClientHandle client, "iMag")
                != DiagnosticsRelayError.Success)
            return (null, false);
        try
        {
            if (diag.diagnostics_relay_request_diagnostics(client, type, out PlistHandle node)
                    == DiagnosticsRelayError.Success)
                return (node, true);
            return (null, false);
        }
        finally
        {
            try { client.Dispose(); } catch { /* 释放异常忽略 */ }
        }
    }

    /// <summary>
    /// 定向读取 IORegistry 里的**单个条目**（对应命令行 `idevicediagnostics ioregistry AppleSmartBattery`）。
    ///
    /// 为什么要有这条：`request_diagnostics("All")` 会把整棵 IORegistry 吐出来（几百 KB 的 plist，
    /// 解析要几百毫秒），而电池工具页是 2 秒一轮自动刷新 —— 用 "All" 既慢又费电。条目查询只要
    /// 电池那几十个键，量级差两个数量级。
    /// 返回结构有两种：根节点就是属性字典，或 {AppleSmartBattery: {...}}，FindBatteryNode 两种都认。
    /// </summary>
    private static (PlistHandle? node, bool ok) QueryIoregistryEntry(iDeviceHandle deviceHandle, string entryName)
    {
        var diag = iMobileDevice.LibiMobileDevice.Instance.DiagnosticsRelay;
        if (diag.diagnostics_relay_client_start_service(deviceHandle, out DiagnosticsRelayClientHandle client, "iMag")
                != DiagnosticsRelayError.Success)
            return (null, false);
        try
        {
            // entryClass 传空串等价于命令行不指定 class（库内部把 NULL 也当空串处理）
            if (diag.diagnostics_relay_query_ioregistry_entry(client, entryName, "", out PlistHandle node)
                    == DiagnosticsRelayError.Success)
                return (node, true);
            return (null, false);
        }
        catch (Exception ex)
        {
            App.Log($"QueryIoregistryEntry({entryName}) 异常（忽略）: " + ex.Message);
            return (null, false);
        }
        finally
        {
            try { client.Dispose(); } catch { /* 释放异常忽略 */ }
        }
    }

    /// <summary>把原生 plist 句柄转成托管字典（不接管句柄所有权，调用方负责 Dispose）。</summary>
    private static Dictionary<string, object?>? ToManagedDict(PlistHandle node)
    {
        uint len = 0;
        var plist = iMobileDevice.LibiMobileDevice.Instance.Plist;
        plist.plist_to_xml(node, out string xml, ref len);
        return PlistXml.ParseDict(xml);
    }

    /// <summary>
    /// 采集诊断节点到 roots。preferIoregistryEntry=true 时先做定向条目查询，
    /// **成功就不再发重型整树请求**（电池工具页 2 秒一轮刷新只能接受这个量级）；
    /// 失败或无内容时退回 All / GasGauge，保证信息量不降级。
    ///
    /// 每次 request_diagnostics / 条目查询都单独建会话并释放：复用同一 relay 会话连发重型请求
    /// 是原生堆损坏（0xC000027B）的高风险点。
    /// </summary>
    private static void CollectDiagnostics(iDeviceHandle deviceHandle, List<Dictionary<string, object?>> roots, bool preferIoregistryEntry)
    {
        if (preferIoregistryEntry)
        {
            // 条目名按机型分家（官方文档写得很明确）：
            //   iPhone 8 及更新（绝大多数用户）→ AppleSmartBattery
            //   iPhone 7 及更旧                  → AppleARMPMUCharger
            // 关键是**不能第一个成功就停**：iOS 8 的 AppleSmartBattery 只返回
            // CycleCount / DesignCapacity / FullChargeCapacity / Status 四个键，
            // 电压/电流/电池序列号都在 AppleARMPMUCharger 里。
            bool coreComplete = false;
            foreach (var entry in new[] { "AppleSmartBattery", "AppleARMPMUCharger" })
            {
                try
                {
                    var (node, ok) = QueryIoregistryEntry(deviceHandle, entry);
                    if (!ok || node == null) continue;
                    using (node)
                    {
                        var parsed = ToManagedDict(node);
                        if (parsed == null || parsed.Count == 0) continue;
                        if (!IsBatteryRoot(parsed))
                        {
                            DiagTracer.Trace("Battery", $"条目 {entry} 返回 {parsed.Count} 个键但不像电池节点，忽略");
                            continue;
                        }
                        roots.Add(parsed);
                        DiagTracer.Trace("Battery", $"电池条目 {entry} 定向读取成功：{parsed.Count} 个键");
                        coreComplete = HasCoreBatteryFields(parsed);
                    }
                    // 已拿到「电压 + 电流 + 电池序列号」就不用再查另一条，省一次原生往返
                    if (coreComplete) break;
                }
                catch (Exception ex) { App.Log($"CollectDiagnostics({entry}) 失败（忽略）: {ex.Message}"); }
            }

            // ★ 只有核心字段真的齐了才能提前结束。
            //   以前这里是 `if (roots.Count > 0) return;` —— 老固件（iPhone SE / iOS 9 实测）
            //   AppleSmartBattery 只回 DesignCapacity / AppleRawMaxCapacity / CycleCount 三个键，
            //   roots 非空就直接返回，GasGauge 整树再也不会请求，于是工具页出现
            //   「容量和循环次数有值，电压 / 电流 / 温度 / 序列号 / 放电深度全是 —」。
            if (roots.Count > 0 && coreComplete) return;
            DiagTracer.Trace("Battery", roots.Count > 0
                ? "定向条目只拿到部分字段，继续请求 GasGauge 整树补齐"
                : "定向条目查询失败，退回 All / GasGauge 整树请求");
        }

        // 已经有部分字段时只补 GasGauge（比 All 轻得多），避免 2 秒一轮的刷新把 CPU 打满
        foreach (var type in roots.Count > 0 ? new[] { "GasGauge" } : new[] { "All", "GasGauge" })
        {
            try
            {
                var (node, ok) = RequestDiagnostics(deviceHandle, type);
                if (!ok || node == null) continue;
                using (node)
                {
                    var parsed = ToManagedDict(node);
                    if (parsed == null) continue;
                    roots.Add(parsed);
                    // 返回可能整体包在 Diagnostics 之下：解包后同样加入候选
                    if (PlistXml.FindDict(parsed, "Diagnostics") is { } inner) roots.Add(inner);
                }
            }
            catch (Exception ex) { App.Log($"CollectDiagnostics({type}) 失败（忽略）: {ex.Message}"); }
        }
    }

    /// <summary>
    /// 判断一个字典是不是电池节点：要么自身就带电池特征键（定向条目查询的返回正是如此），
    /// 要么包着一层 AppleSmartBattery / AppleARMPMUCharger。
    /// </summary>
    private static bool IsBatteryRoot(Dictionary<string, object?> dict)
        => LooksBattery(dict)
           || (PlistXml.FindDict(dict, "AppleSmartBattery") is { } sb && LooksBattery(sb))
           || (PlistXml.FindDict(dict, "AppleARMPMUCharger") is { } pm && LooksBattery(pm));

    /// <summary>
    /// 「设备电池信息」工具用：一次读回结构化快照（关键指标 + 原始诊断行）。
    ///
    /// 只做「电池域 + 电池条目」两次请求，不含 AFC/磁盘、也不扫部件串号 ——
    /// 该页开了自动刷新（2 秒一轮），必须足够轻。
    ///
    /// 电池域（com.apple.mobile.battery）负责「电量 / 是否充电 / 健康百分比 / 电池序列号」，
    /// 诊断侧优先走**定向条目查询** AppleSmartBattery（只要电池那几十个键），
    /// 拿不到再退回 All / GasGauge（整车诊断，重）。解析复用 ExtractBattery，
    /// 和详情页/验机共用同一套算法，避免两套逻辑漂移。
    /// </summary>
    public BatterySnapshot GetBatterySnapshot(string udid)
    {
        NativeGate.EnsureLoaded();
        var d = new DeviceDetails { Udid = udid };
        var roots = new List<Dictionary<string, object?>>();

        lock (NativeGate.Gate)
        {
            var deviceHandle = DeviceEnumerator.Open(udid);
            try
            {
                // ---- 1) 电池域（需要已配对，失败不影响诊断部分）----
                try
                {
                    var lockdown = iMobileDevice.LibiMobileDevice.Instance.Lockdown;
                    if (lockdown.lockdownd_client_new_with_handshake(deviceHandle, out LockdownClientHandle client, "iMag")
                            == LockdownError.Success)
                    {
                        try
                        {
                            var bat = ReadDomainDict(client, "com.apple.mobile.battery");
                            if (bat != null)
                            {
                                if (bat.L("BatteryCurrentCapacity") is { } lvl) d.BatteryLevel = (int)lvl;
                                d.BatteryIsCharging = bat.B("BatteryIsCharging");
                                d.ExternalConnected = bat.B("ExternalConnected");
                                if ((bat.L("MaximumCapacityPercent") ?? bat.L("BatteryHealthPercent")) is { } h)
                                    d.BatteryHealth = (int)h;
                                d.BatterySerial = bat.S("BatterySerialNumber");
                            }
                        }
                        finally { client.Dispose(); }
                    }
                }
                catch (Exception ex) { App.Log("GetBatterySnapshot: 电池域读取失败（忽略）: " + ex.Message); }

                // ---- 2) 诊断节点：先定向条目，再整树兜底 ----
                CollectDiagnostics(deviceHandle, roots, preferIoregistryEntry: true);

                if (roots.Count > 0) ExtractBatteryFromAll(roots, d);
            }
            finally
            {
                deviceHandle.Dispose();
            }
        }

        var snap = BatterySnapshot.From(d);
        foreach (var root in roots) FlattenDiagnostics("诊断", root, snap.Raw);

        DiagTracer.Trace("Battery",
            $"电池快照: 电量={snap.Level}% 健康={snap.Health}% 循环={snap.CycleCount}/{snap.DesignCycleCount} " +
            $"电压={snap.Voltage:0.00}V 电流={snap.Amperage}mA 功率={snap.Power:0.000}W " +
            $"放电深度={snap.DepthOfDischarge}% 序列号={(string.IsNullOrEmpty(snap.Serial) ? "(空)" : snap.Serial)} " +
            $"原始项={snap.Raw.Count}");

        // 关键字段一个都没解析出来时，把首条原始键名打出来 ——
        // 用来区分「设备根本没给」和「我们没解析」，别再靠猜。
        if (snap.Raw.Count > 0 && snap.CycleCount is null && string.IsNullOrEmpty(snap.Serial))
            DiagTracer.Trace("Battery", "⚠ 循环次数 / 电池序列号均为空，原始首个键：" + snap.Raw[0].Key);

        return snap;
    }

    private static void FlattenDiagnostics(string prefix, Dictionary<string, object?> dict, List<KeyValuePair<string, string>> output)
    {
        foreach (var kv in dict)
        {
            var key = prefix + "/" + kv.Key;
            switch (kv.Value)
            {
                case Dictionary<string, object?> sub:
                    FlattenDiagnostics(key, sub, output);
                    break;
                case List<object?> list:
                    for (int i = 0; i < list.Count; i++)
                    {
                        if (list[i] is Dictionary<string, object?> item)
                            FlattenDiagnostics($"{key}[{i}]", item, output);
                        else
                            output.Add(new(key + $"[{i}]", FormatDiagValue(list[i])));
                    }
                    break;
                default:
                    output.Add(new(key, FormatDiagValue(kv.Value)));
                    break;
            }
        }
    }

    private static string FormatDiagValue(object? value) => value switch
    {
        null => "—",
        bool b => b ? "true" : "false",
        double d => d.ToString("0.###"),
        _ => value.ToString() ?? "—"
    };

    private static bool LooksBattery(Dictionary<string, object?> sub)
        => sub.ContainsKey("Voltage") || sub.ContainsKey("InstantAmperage") ||
           sub.ContainsKey("Amperage") || sub.ContainsKey("BatterySerialNumber") ||
           sub.ContainsKey("CycleCount") || sub.ContainsKey("ManufactureDate") ||
           sub.ContainsKey("DesignCapacity") || sub.ContainsKey("PresentDOD") ||
           sub.ContainsKey("AppleRawMaxCapacity");

    private static bool LooksNand(Dictionary<string, object?> sub)
        => sub.ContainsKey("NANDType") || sub.ContainsKey("CellType") ||
           sub.ContainsKey("NANDCellType") || sub.ContainsKey("NANDTechnology") ||
           sub.ContainsKey("NANDVendor");

    /// <summary>定位电池节点：常见键名（AppleSmartBattery / GasGauge，含 Diagnostics 包裹层级），
    /// 找不到再对一层子字典按内容特征扫描。</summary>
    private static Dictionary<string, object?>? FindBatteryNode(List<Dictionary<string, object?>> roots)
    {
        foreach (var root in roots)
            foreach (var path in new[]
            {
                new[] { "AppleSmartBattery" }, new[] { "AppleARMPMUCharger" }, new[] { "GasGauge" },
                new[] { "Diagnostics", "AppleSmartBattery" }, new[] { "Diagnostics", "AppleARMPMUCharger" }, new[] { "Diagnostics", "GasGauge" },
                new[] { "IORegistry", "AppleSmartBattery" }, new[] { "IORegistry", "AppleARMPMUCharger" }
            })
                if (PlistXml.FindDict(root, path) is { } node && LooksBattery(node))
                    return node;

        // 定向读 ioregistry 条目时，返回的根节点**本身就是**电池属性字典（没有再包一层键名），
        // 所以这里必须先判自己，否则会被下面「只扫一层子字典」的逻辑漏掉。
        foreach (var root in roots)
            if (LooksBattery(root) && !LooksNand(root))
                return root;

        foreach (var root in roots)
            foreach (var kv in root)
                if (kv.Value is Dictionary<string, object?> sub && LooksBattery(sub) && !LooksNand(sub))
                    return sub;
        return null;
    }

    /// <summary>
    /// 枚举一批诊断根节点里**所有**电池节点（按引用去重）。
    ///
    /// 为什么不能「找到第一个就够」：不同 iOS 版本会把电池字段拆在不同 domain 里。
    /// 典型是 iPad5,3 / iOS 8.3 —— AppleSmartBattery 只返回
    /// CycleCount / DesignCapacity / FullChargeCapacity / Status 四个键，
    /// 而 Voltage / InstantAmperage / Serial 在 AppleARMPMUCharger 里。
    /// 只解析第一个节点，就会出现「验机有电池序列号、电池工具页却全是 —」的怪现象。
    /// </summary>
    private static IEnumerable<Dictionary<string, object?>> EnumerateBatteryNodes(
        List<Dictionary<string, object?>> roots)
    {
        var seen = new HashSet<Dictionary<string, object?>>(ReferenceEqualityComparer.Instance);
        foreach (var root in roots)
            foreach (var node in BatteryNodesOf(root))
                if (seen.Add(node)) yield return node;
    }

    /// <summary>从一个诊断根里挑出电池节点：自身 / 常见包裹层级 / 一层子字典按内容特征。</summary>
    private static IEnumerable<Dictionary<string, object?>> BatteryNodesOf(Dictionary<string, object?> root)
    {
        var found = new List<Dictionary<string, object?>>();
        void Add(Dictionary<string, object?>? node)
        {
            if (node != null && LooksBattery(node) && !LooksNand(node) && !found.Contains(node))
                found.Add(node);
        }

        Add(root);

        foreach (var path in new[]
        {
            new[] { "AppleSmartBattery" }, new[] { "AppleARMPMUCharger" }, new[] { "GasGauge" },
            new[] { "Diagnostics", "AppleSmartBattery" }, new[] { "Diagnostics", "AppleARMPMUCharger" }, new[] { "Diagnostics", "GasGauge" },
            new[] { "IORegistry", "AppleSmartBattery" }, new[] { "IORegistry", "AppleARMPMUCharger" }, new[] { "IORegistry", "GasGauge" }
        })
            Add(PlistXml.FindDict(root, path));

        foreach (var kv in root)
            if (kv.Value is Dictionary<string, object?> sub) Add(sub);

        // 老固件会把 GasGauge 再往下包一到两层，上面的固定路径与一层子字典都找不到时，
        // 向下递归取第一处「像电池的字典」—— 以前找不到就直接放弃，电压电流整片是 —。
        if (found.Count == 0)
        {
            foreach (var node in WalkDicts(root, 1))
            {
                if (LooksBattery(node) && !LooksNand(node)) { found.Add(node); break; }
            }
        }

        return found;
    }

    /// <summary>深度优先枚举子字典（限制层数，避免整棵 IORegistry 全量遍历）。</summary>
    private static IEnumerable<Dictionary<string, object?>> WalkDicts(Dictionary<string, object?> node, int depth)
    {
        if (depth > 3) yield break;
        foreach (var kv in node)
            if (kv.Value is Dictionary<string, object?> sub)
            {
                yield return sub;
                foreach (var child in WalkDicts(sub, depth + 1)) yield return child;
            }
    }

    /// <summary>
    /// 把 roots 里所有电池节点的字段合并进 DeviceDetails。
    /// ExtractBattery 只填空位，所以多个节点可以安全叠加（跨 domain 拼出完整数据）。
    /// </summary>
    private static void ExtractBatteryFromAll(List<Dictionary<string, object?>> roots, DeviceDetails d)
    {
        foreach (var node in EnumerateBatteryNodes(roots))
            ExtractBattery(node, d);
    }

    /// <summary>
    /// 该节点是否已经提供了「电压 + 电流 + 电池序列号」三个核心字段。
    /// 用于决定定向查询要不要继续试下一个条目名 —— iOS 8 的 AppleSmartBattery
    /// 只有容量/循环四个键，必须继续查 AppleARMPMUCharger 才能拿到电压和序列号。
    /// </summary>
    private static bool HasCoreBatteryFields(Dictionary<string, object?> dict)
    {
        foreach (var node in BatteryNodesOf(dict))
        {
            bool hasVoltage = node.ContainsKey("Voltage") || node.ContainsKey("AppleRawBatteryVoltage");
            bool hasAmp     = node.ContainsKey("InstantAmperage") || node.ContainsKey("Amperage");
            bool hasSerial  = node.ContainsKey("Serial") || node.ContainsKey("BatterySerialNumber");
            if (hasVoltage && hasAmp && hasSerial) return true;
        }
        return false;
    }

    /// <summary>定位 NAND 节点：常见键名（NAND / NANDDIAGS），找不到再按内容特征扫描。</summary>
    private static Dictionary<string, object?>? FindNandNode(List<Dictionary<string, object?>> roots)
    {
        foreach (var root in roots)
            foreach (var path in new[]
            {
                new[] { "NAND" }, new[] { "NANDDIAGS" },
                new[] { "Diagnostics", "NAND" }, new[] { "Diagnostics", "NANDDIAGS" }
            })
                if (PlistXml.FindDict(root, path) is { } node)
                    return node;

        foreach (var root in roots)
            foreach (var kv in root)
                if (kv.Value is Dictionary<string, object?> sub && LooksNand(sub))
                    return sub;
        return null;
    }

    /// <summary>
    /// 从电池节点（AppleSmartBattery / GasGauge）提取：电压、电流、瞬时功率、容量与电池健康、
    /// 循环次数、电池序列号、放电深度、出厂日期（生产日期兜底）、温度。全部防御性读取。
    ///
    /// 键名与单位来自 **iOS 固件**，不随 libimobiledevice 版本变化 —— 换新版原生库只会提高
    /// diagnostics 会话的成功率，不会改变这些键：
    ///     Voltage / AppleRawBatteryVoltage                      mV
    ///     InstantAmperage / Amperage                            mA（充电为正、放电为负）
    ///     DesignCapacity、AppleRawMaxCapacity、NominalChargeCapacity、FullChargeCapacity  mAh
    ///     CycleCount、DesignCycleCount9C                        次
    ///     PresentDOD / DepthOfDischarge                         放电深度 %
    /// 注意 MaxCapacity 在部分机型返的是百分比（恒 100），所以容量一律优先取 &gt;100 的 mAh 值。
    /// </summary>
    private static void ExtractBattery(Dictionary<string, object?>? bat, DeviceDetails d)
    {
        if (bat == null) return;

        // ---- 电压(mV) / 电流(mA) → 瞬时功率（瓦，充电为正、放电为负）----
        var voltage = bat.L("Voltage") ?? bat.L("AppleRawBatteryVoltage");
        var amp     = bat.L("InstantAmperage") ?? bat.L("Amperage") ?? bat.L("Current");

        // ★ 电压与电流必须各自独立记录：老固件（iOS 8/9 的 GasGauge）只给 Voltage 不给
        //   InstantAmperage，写成「两个都有才一起赋值」会把能读到的电压也一起丢掉。
        if (voltage.HasValue) d.BatteryVoltage ??= voltage.Value / 1000.0;
        if (amp.HasValue) d.BatteryAmperage ??= (int)amp.Value;

        if (voltage.HasValue && amp.HasValue)
        {
            // 带符号功率一律记录：放电时是耗电功率（负号），充电时才是充电功率。
            d.BatteryPower ??= voltage.Value * amp.Value / 1_000_000.0;
            // 充电功率只认「设备报告在充电 + 电流为正」。
            // 只看电流符号不够：iPad 等机型在未接电源时也会给出正的 InstantAmperage
            // （系统自身工作电流），照符号判定就会出现「2.0W」和「不在充电」并排显示的怪状。
            // BatteryIsCharging 为 null（读不到）时保持宽容，避免把真在充电的机型误判掉。
            if (amp.Value > 0 && d.BatteryIsCharging != false) d.ChargingPower ??= d.BatteryPower;
        }
        DiagTracer.Trace("Device",
            $"电池: Voltage={voltage} InstantAmperage={amp} Power={d.BatteryPower:0.000}W " +
            $"ChargingPower={d.ChargingPower:0.000}");

        // 设计容量 / 满充容量 → 电池寿命
        // 修复（libimobiledevice #1095）：部分机型 MaxCapacity / FullChargeCapacity 返回的是
        // 百分比（恒为 100），真正的 mAh 容量在 AppleRawMaxCapacity / NominalChargeCapacity 里。
        // 优先取任意一个 >100 的 mAh 值；只有全部缺失时才把 <=100 的值当百分比。
        var design = bat.L("DesignCapacity");
        long? max = null;
        foreach (var key in new[] { "AppleRawMaxCapacity", "NominalChargeCapacity", "FullChargeCapacity", "MaxCapacity" })
        {
            var v = bat.L(key);
            if (!v.HasValue || v.Value <= 0) continue;
            if (v.Value > 100) { max = v; break; }   // 真实 mAh，优先
            max ??= v;                               // 兜底：可能是百分比
        }
        if (design.HasValue && design.Value > 0) d.BatteryDesignCapacity = (int)design.Value;
        if (max.HasValue && max.Value > 100)
        {
            d.BatteryMaxCapacity = (int)max.Value;
            if (design.HasValue && design.Value > 0)
            {
                // 诊断里的真实 mAh 比电池域的 MaximumCapacityPercent 更可靠：
                // 后者在部分机型恒为 100，必须覆盖。
                d.BatteryHealth = Math.Clamp((int)Math.Round(max.Value * 100.0 / design.Value), 1, 100);
            }
        }
        else if (!d.BatteryHealth.HasValue && max.HasValue && max.Value is > 0 and <= 100)
        {
            d.BatteryHealth = (int)max.Value; // 已是百分比
        }
        if (!d.CycleCount.HasValue && bat.L("CycleCount") is { } cyc && cyc > 0)
            d.CycleCount = (int)cyc;

        // 设计循环次数（如 1000）：用来判断「循环损耗」是否已到寿命线（循环次数 / 设计次数）
        if (bat.L("DesignCycleCount9C") is { } dcc && dcc > 0)
            d.BatteryDesignCycleCount = (int)dcc;

        // ---- 当前容量 / 放电深度 ----
        // AppleRawCurrentCapacity 一定是 mAh；CurrentCapacity 在部分固件上是百分比，
        // 只有在「已经拿到 mAh 满充容量」时才敢采信它。
        if (bat.L("AppleRawCurrentCapacity") is { } rawCur && rawCur > 0)
            d.BatteryCurrentCapacity = (int)rawCur;
        else if (d.BatteryMaxCapacity is > 100 &&
                 bat.L("CurrentCapacity") is { } cc && cc > 0 && cc <= d.BatteryMaxCapacity.Value)
            d.BatteryCurrentCapacity = (int)cc;

        // 放电深度：设备直接给了就用（PresentDOD 最常见），否则按 1 - 当前容量/满充容量 反推。
        var dod = bat.L("PresentDOD") ?? bat.L("DepthOfDischarge") ?? bat.L("BatteryDepthOfDischarge");
        if (dod is >= 0 and <= 100)
        {
            d.BatteryDepthOfDischarge = dod.Value;
        }
        else if (d.BatteryCurrentCapacity is > 0 && d.BatteryMaxCapacity is > 100)
        {
            d.BatteryDepthOfDischarge = Math.Round(
                (1.0 - (double)d.BatteryCurrentCapacity.Value / d.BatteryMaxCapacity.Value) * 100, 1);
        }

        // 电池序列号：AppleSmartBattery / AppleARMPMUCharger 里的键**就叫 Serial**
        // （raw plist 形如 <key>Serial</key><string>F5D2106808F1KLF8Y</string>）；
        // 个别固件才写作 BatterySerialNumber。SerialNumber 放最后 —— 它更可能是整机序列号，
        // 放在前面会把「设备序列号」误当成电池序列号。
        d.BatterySerial ??= bat.S("BatterySerialNumber") ?? bat.S("Serial") ?? bat.S("SerialNumber");
        if (string.IsNullOrEmpty(d.BatterySerial))
            DiagTracer.Trace("Battery",
                "电池序列号为空，节点顶层键：" + string.Join(", ", bat.Keys.Take(12)));

        // 电池出厂日期（packed date：年-1980<<9 | 月<<5 | 日）→ 生产日期兜底
        var mfg = bat.L("ManufactureDate");
        if (mfg.HasValue)
        {
            int year  = 1980 + (int)((mfg.Value >> 9) & 0x7F);
            int month = (int)((mfg.Value >> 5) & 0xF);
            int day   = (int)(mfg.Value & 0x1F);
            if (year is >= 1990 and <= 2100 && month is >= 1 and <= 12 && day is >= 1 and <= 31)
                d.ProductionDate ??= $"{year}-{month:D2}-{day:D2}";
        }

        // 电池温度：AppleSmartBattery 用 0.1K（2980 ≈ 24.85℃），
        // 老固件的 GasGauge 用 0.1℃（250 = 25.0℃）—— 以前一律按 0.1K 减 273.15，
        // 老设备算出来是 -248℃ 被范围过滤掉，工具页温度永远显示 —。
        var temp = bat.L("Temperature");
        if (temp.HasValue)
        {
            double c = temp.Value > 1500 ? temp.Value / 10.0 - 273.15 : temp.Value / 10.0;
            if (c is > -20 and < 120) d.BatteryTemperature = Math.Round(c, 1);
        }
    }

    /// <summary>
    /// IORegistry 里可能出现 <c>default-bits-per-cell</c> 的条目，按机型世代从新到旧。
    ///
    /// 为什么必须走这条路：诊断域（request_diagnostics 的 "NAND"）在多数固件上直接返回
    /// <c>NANDInfoFailed</c>（iOS 9 实测，iOS 11 及以后同样）；而按 plane 拉整棵 IORegistry
    /// 从 **iOS 9.1 起就失效**（libimobiledevice #263：IORegistryEntryGetLocationInPlane 返回
    /// -536870160，主机侧只能拿到空树）。唯一还能用的就是按条目定向查询。
    ///
    /// 节点名不能靠猜：iPhone SE / iOS 9.3.2 上 ASPStorage、AppleNANDController、
    /// AppleS8000NAND 全部返回空，能读到的只有 defaults / device-tree / arm-io，
    /// 而这三个节点里没有 nand-* 属性 —— 该机型非越狱确实取不到类型。
    /// 新机型（NVMe）由 AppleANS2NVMeController 暴露 bits-per-cell，这条才会命中。
    /// </summary>
    private static readonly string[] NandIoregistryEntries =
    {
        "AppleANS2NVMeController",     // A12 - A14（NVMe）
        "AppleANS3NVMeController",     // A15 及更新
        "ASPStorage",                  // A9 - A11（NAND 控制器容器）
        "AppleNANDController",
        "defaults",                    // 老设备 device tree 属性汇总节点
        "device-tree",
    };

    /// <summary>在候选树里找 bits-per-cell，找不到返回 null。</summary>
    private static int? FindBitsPerCell(List<Dictionary<string, object?>> roots)
    {
        foreach (var root in roots)
        {
            if (FindScalarByKey(root, "default-bits-per-cell", 6) is not { } found) continue;
            var v = ParseInt(found);
            if (v != null) return v;
        }
        return null;
    }

    /// <summary>
    /// 依次查 NandIoregistryEntries，把命中节点解包后并入 roots（供同一个 ExtractNand 解析）。
    /// 一旦某个节点里出现 bits-per-cell 就停 —— 再查只是白等一轮原生往返。
    ///
    /// 每次查询各自建会话并在 finally 释放：复用同一 relay 会话连发是原生堆损坏的高风险点。
    /// </summary>
    private static void CollectNandEntries(iDeviceHandle deviceHandle, List<Dictionary<string, object?>> roots)
    {
        foreach (var entry in NandIoregistryEntries)
        {
            try
            {
                var (node, ok) = QueryIoregistryEntry(deviceHandle, entry);
                if (!ok || node == null) continue;
                using (node)
                {
                    var parsed = ToManagedDict(node);
                    if (parsed == null || parsed.Count == 0) continue;
                    // 返回统一包一层 IORegistry：解包后并入，避免多套解析口径
                    roots.Add(PlistXml.FindDict(parsed, "IORegistry") ?? parsed);
                }
                if (FindBitsPerCell(roots) is null) continue;
                DiagTracer.Trace("Device", $"NAND 条目 {entry} 命中 bits-per-cell");
                return;
            }
            catch (Exception ex) { App.Log($"CollectNandEntries({entry}) 失败（忽略）: {ex.Message}"); }
        }
        DiagTracer.Trace("Device", "NAND 条目全部未命中，本机非越狱取不到闪存类型");
    }

    /// <summary>
    /// 已确认「这个系统版本读不到闪存类型」的设备，不再每轮详情刷新都白跑几次原生往返。
    /// key = UDID|系统版本：刷机换版本后会重新尝试，不会因为一次失败永久放弃。
    /// </summary>
    private static readonly HashSet<string> NandMissCache = new();

    /// <summary>
    /// 确保 <see cref="DeviceDetails.StorageType"/> 有结论：先扫诊断树，没有定论再去 IORegistry
    /// 按条目找。拿不到就保持 null —— 界面据此隐藏「硬盘类型」这一行，不再用「闪存」冒充。
    /// </summary>
    private static void EnsureStorageType(iDeviceHandle deviceHandle, List<Dictionary<string, object?>> roots, DeviceDetails d)
    {
        ExtractNand(roots, d);
        if (d.StorageType != null) return;

        string key = (d.Udid ?? "") + "|" + (d.ProductVersion ?? "");
        lock (NandMissCache)
        {
            if (NandMissCache.Contains(key)) return;
        }

        try
        {
            CollectNandEntries(deviceHandle, roots);
            ExtractNand(roots, d);
            if (d.StorageType == null)
            {
                lock (NandMissCache) NandMissCache.Add(key);
            }
        }
        catch (Exception ex) { App.Log("EnsureStorageType 失败（忽略）: " + ex.Message); }
    }

    /// <summary>
    /// 每个单元能存几位（bits per cell）→ 闪存类型。
    /// Apple 在 IORegistry 的 NAND 控制器属性里直接给了 <c>default-bits-per-cell</c>，
    /// 这是判断 TLC/MLC 最硬的依据（网上那套「免 JB 看 TLC」用的就是它）。
    /// </summary>
    private static readonly Dictionary<int, string> CellBitsMap = new()
    {
        [1] = "SLC",
        [2] = "MLC",
        [3] = "TLC",
        [4] = "QLC",
        [5] = "PLC",
    };

    /// <summary>字段文本里出现这些字样就归一成标准写法（"TLC2P" / "3D TLC" / "MLC NAND" 都认）。</summary>
    private static readonly (string Needle, string Cell)[] CellTextMap =
    {
        ("qlc", "QLC"), ("tlc", "TLC"), ("mlc", "MLC"), ("slc", "SLC"), ("plc", "PLC"),
    };

    /// <summary>
    /// 从诊断树里提取闪存类型（SLC / MLC / TLC / QLC）与厂商。
    ///
    /// 三条来源，按可信度从高到低：
    ///   ① NAND 节点（或整棵树）里的 <c>default-bits-per-cell</c>：1/2/3/4 直接对应
    ///      SLC/MLC/TLC/QLC，最准；
    ///   ② NANDType / CellType / FlashType 之类文本字段里含 TLC/MLC 字样；
    ///   ③ firmware-version 里的厂商前缀（HYX 海力士 / SD SanDisk / TB 东芝）。
    /// 三条都拿不到时**不再写 "NAND"** —— 用户明确要求这个位置不要出现 NAND，
    /// 宁可写「闪存」也不写一个等于没说的词。
    /// </summary>
    private static void ExtractNand(List<Dictionary<string, object?>> roots, DeviceDetails d)
    {
        var nand = FindNandNode(roots);

        string? rawType = null, vendor = null, firmware = null;
        if (nand != null)
        {
            rawType  = AnyStr(nand, "NANDType", "CellType", "NANDCellType", "NANDTechnology",
                              "Technology", "FlashType", "Type", "NANDGeneration");
            vendor   = AnyStr(nand, "NANDVendor", "Vendor", "NANDManuf", "Manufacturer", "Manuf", "FlashVendor");
            firmware = AnyStr(nand, "firmware-version", "FirmwareVersion", "nand-marketing-name");
        }

        // ① bits per cell：先在 NAND 节点里找，再全树扫
        int? bits = nand != null
            ? AnyInt(nand, "default-bits-per-cell", "DefaultBitsPerCell", "bits-per-cell", "BitsPerCell")
            : null;
        bits ??= FindBitsPerCell(roots);

        string? cell = null;
        if (bits.HasValue && CellBitsMap.TryGetValue(bits.Value, out var byBits)) cell = byBits;

        // ② 文本字段
        cell ??= CellFromText(rawType);
        // ③ 固件串里也可能带（..._TLC2P）
        if (cell == null) cell = CellFromText(firmware);
        if (vendor == null) vendor = VendorFromFirmware(firmware);

        if (cell != null)
            d.StorageType = cell;   // 只写类型本身：「硬盘类型 TLC」。类型词由界面标签表达，不再拼「闪存」
        // 拿不到类型就留空，绝不用「闪存」冒充结论：
        // 用户要的是「读不到就不显示」，而不是一件永远只有两个字、看不出是没读到还是真没数据的字段。

        // NAND 信息只保留「厂商 / 固件」：闪存类型（TLC 等）已经由「硬盘类型」行显示，
        // 这里再放一遍 cell 就是同页两处 TLC。cell 为 null 且 rawType 另有内容（异常形态）时仍兜底带上。
        var info = string.Join(" / ", new[] { vendor, cell == null ? rawType : null, firmware }
                                        .Where(s => !string.IsNullOrEmpty(s))
                                        .Distinct());
        if (!string.IsNullOrEmpty(info)) d.NandInfo = info;

        DiagTracer.Trace("Device",
            $"NAND: bits={bits} raw={rawType ?? "-"} vendor={vendor ?? "-"} cell={cell ?? "-"} fw={firmware ?? "-"}");
    }

    /// <summary>从一段文本里认出闪存类型（TLC / MLC / QLC / SLC）。</summary>
    private static string? CellFromText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var low = text!.ToLowerInvariant();
        foreach (var (needle, cell) in CellTextMap)
            if (low.Contains(needle)) return cell;
        return null;
    }

    /// <summary>固件串前缀 → NAND 厂商（Apple 给的那串形如 050260P_HYX_BD16）。</summary>
    private static string? VendorFromFirmware(string? firmware)
    {
        if (string.IsNullOrWhiteSpace(firmware)) return null;
        var up = firmware!.ToUpperInvariant();
        if (up.Contains("HYX") || up.Contains("HYNIX") || up.Contains("H9") || up.Contains("H2J")) return "SK 海力士";
        if (up.Contains("_SD_") || up.Contains("SANDISK") || up.Contains("SDY")) return "SanDisk";
        if (up.Contains("_TB_") || up.Contains("TOSHIBA") || up.Contains("KIOXIA")) return "东芝";
        if (up.Contains("MICRON") || up.Contains("MU_")) return "美光";
        if (up.Contains("SAMSUNG") || up.Contains("_KSI")) return "三星";
        return null;
    }

    private static int? ParseInt(string? raw)
        => int.TryParse((raw ?? "").Trim(), out var v) ? v : null;

    /// <summary>依次尝试多个键，取首个能读成整数的值（字符串 "3" 也认）。</summary>
    private static int? AnyInt(Dictionary<string, object?> dict, params string[] keys)
    {
        foreach (var k in keys)
        {
            if (dict.L(k) is { } l) return (int)l;
            if (ParseInt(dict.S(k)) is { } v) return v;
        }
        return null;
    }

    /// <summary>在诊断树里按精确键名找第一个标量值（限制深度，避免整棵树乱翻）。</summary>
    private static string? FindScalarByKey(Dictionary<string, object?> node, string key, int depth)
    {
        if (depth < 0) return null;
        foreach (var (k, v) in node)
        {
            if (string.Equals(k, key, StringComparison.OrdinalIgnoreCase))
            {
                if (v is string s) return s;
                if (v is long l) return l.ToString();
                if (v is int i) return i.ToString();
                if (v is double dd) return ((long)dd).ToString();
            }
            if (v is Dictionary<string, object?> sub && FindScalarByKey(sub, key, depth - 1) is { } found)
                return found;
        }
        return null;
    }

    /// <summary>依次尝试多个键，取首个非空字符串值（整数值转字符串，兼容不同固件键型）。</summary>
    private static string? AnyStr(Dictionary<string, object?> dict, params string[] keys)
    {
        foreach (var k in keys)
        {
            if (dict.S(k) is { } s && !string.IsNullOrEmpty(s)) return s;
            if (dict.L(k) is { } l) return l.ToString();
        }
        return null;
    }

    /// <summary>
    /// 在诊断树里按键名模式尽力扫描部件序列号（主板 / 前后摄像头 / 屏幕 / 指纹）。
    /// 键名因固件差异很大，全部防御式匹配；只认「上下文键名含部件词」的 SerialNumber，
    /// 避免把整机序列号错认成部件序列号。
    /// </summary>
    private static void ScanPartSerials(Dictionary<string, object?> node, DeviceDetails d, int depth = 0, string? parentKey = null)
    {
        if (depth > 3) return;
        foreach (var (key, val) in node)
        {
            if (val is Dictionary<string, object?> sub)
            {
                ScanPartSerials(sub, d, depth + 1, key);
                continue;
            }
            if (val is not string s || string.IsNullOrEmpty(s)) continue;
            if (!key.Contains("SerialNumber", StringComparison.OrdinalIgnoreCase)) continue;

            string ctx = (parentKey ?? "") + key;
            if (ctx.Contains("Battery", StringComparison.OrdinalIgnoreCase) ||
                ctx.Contains("GasGauge", StringComparison.OrdinalIgnoreCase))
                d.BatterySerial ??= s;
            else if (ctx.Contains("Front", StringComparison.OrdinalIgnoreCase))
                d.FrontCameraSerial ??= s;
            else if (ctx.Contains("Camera", StringComparison.OrdinalIgnoreCase) ||
                     ctx.Contains("Rear", StringComparison.OrdinalIgnoreCase) ||
                     ctx.Contains("Back", StringComparison.OrdinalIgnoreCase))
                d.RearCameraSerial ??= s;
            else if (ctx.Contains("Display", StringComparison.OrdinalIgnoreCase) ||
                     ctx.Contains("LCD", StringComparison.OrdinalIgnoreCase) ||
                     ctx.Contains("Panel", StringComparison.OrdinalIgnoreCase))
                d.DisplaySerial ??= s;
            else if (ctx.Contains("Touch", StringComparison.OrdinalIgnoreCase) ||
                     ctx.Contains("Fingerprint", StringComparison.OrdinalIgnoreCase) ||
                     ctx.Contains("HomeButton", StringComparison.OrdinalIgnoreCase))
                d.TouchIdSerial ??= s;
            else if (ctx.Contains("Board", StringComparison.OrdinalIgnoreCase) ||
                     ctx.Contains("MLB", StringComparison.OrdinalIgnoreCase))
                d.MotherBoardSerial ??= s;
        }
    }

    private static string? FormatActivation(string? raw)
    {
        if (string.IsNullOrEmpty(raw)) return null;
        return raw.Equals("Activated", StringComparison.OrdinalIgnoreCase) ? "已激活" : raw;
    }

    // lockdown 的颜色可能是正面（DeviceColor）或背面（DeviceEnclosureColor），
    // 原始值又随代际使用数字档位 / 十六进制 / 英文名；统一交给 DeviceColorRules
    // 按机型选源并换算成中文，界面上不会出现颜色代码。
    private static string? FormatColor(
        DeviceColorReadGroup group,
        string? productType,
        string? modelNumber,
        string? frontRaw,
        string? enclosureRaw)
    {
        var resolved = DeviceColorRules.Resolve(group, productType, modelNumber, frontRaw, enclosureRaw);
        // 原始值进诊断流：不同世代 lockdown 的颜色写法差别很大，
        // 判错时能直接看到机型、读取来源和两边原始值。
        DiagTracer.Trace("Color",
            $"{group} {productType ?? "(无型号)"} " +
            $"DeviceColor={frontRaw ?? "(空)"} " +
            $"DeviceEnclosureColor={enclosureRaw ?? "(空)"} → {resolved ?? "(空)"}");
        return resolved;
    }

    // 销售地区：lockdown 的 RegionInfo 常为 "CH/A" 形式，ModelNumber 末尾也含两位地区码
    // （如 "MLXY3CH/A" → CH）。优先解 ModelNumber，再退回 RegionInfo。
    // 因变量名与 System.Environment.RegionInfo 冲突，本方法取名 RegionCode。
    private static readonly Dictionary<string, string> RegionMap = new()
    {
        ["CH"] = "中国大陆 (国行)", ["ZP"] = "中国香港",   ["TA"] = "中国台湾",
        ["LL"] = "美国",            ["J"]  = "日本",        ["KH"] = "韩国",
        ["X"]  = "澳大利亚",        ["B"]  = "英国",        ["C"]  = "加拿大",
        ["F"]  = "法国",            ["FD"] = "法国",        ["GR"] = "德国",
        ["GN"] = "德国",           ["IP"] = "意大利",      ["PP"] = "菲律宾",
        ["FB"] = "法国",           ["PY"] = "西班牙",      ["T"]  = "意大利",
        ["DN"] = "奥地利/德国",     ["FE"] = "法国",        ["PK"] = "波兰",
        ["PL"] = "波兰",           ["PO"] = "葡萄牙",      ["RU"] = "俄罗斯",
        ["LA"] = "中美/南美",       ["LE"] = "阿根廷",      ["MC"] = "澳门",
        ["MY"] = "马来西亚",        ["SG"] = "新加坡",      ["TH"] = "泰国",
        ["VN"] = "越南",           ["AE"] = "阿联酋",      ["SA"] = "沙特",
        ["ZA"] = "南非",           ["ID"] = "印尼",        ["TR"] = "土耳其",
        ["HP"] = "荷兰",
    };

    /// <summary>从销售型号（如 "MLXY3CH/A"）或 RegionInfo 中提取原始地区码（CH / LL / JP…）。</summary>
    private static string? DecodeRegionCode(string? s)
    {
        if (string.IsNullOrEmpty(s)) return null;
        // 形如 "...CH/A" 或 "CH/A"：取 /A 之前的两位地区码
        int slash = s.LastIndexOf('/');
        string code = slash >= 0 ? s.Substring(0, slash) : s;
        // 去掉前置字母如 "MLXY3"，保留末尾地区码（CH/JP/LL…）
        if (code.Length > 2)
        {
            // 从右往左找出连续字母（地区码），其余多为型号数字字母前缀
            int i = code.Length - 1;
            while (i >= 0 && char.IsLetter(code[i])) i--;
            code = code.Substring(i + 1);
        }
        return code.Length is >= 1 and <= 3 ? code : null;
    }

    private static string? FormatRegion(string? modelNumber, string? regionInfo)
    {
        string? Decode(string? s)
        {
            var code = DecodeRegionCode(s);
            if (code != null && RegionMap.TryGetValue(code, out var name)) return name;
            return null;
        }

        return Decode(modelNumber) ?? Decode(regionInfo) ?? regionInfo;
    }

    // 苹果 12 位序列号：第 4 位=年份(2010 起)，第 5 位=周数（仅老格式有效）
    private static string? DecodeProductionDate(string? serial)
    {
        if (string.IsNullOrEmpty(serial) || serial.Length < 5) return null;
        try
        {
            char yc = serial[3];
            char wc = serial[4];
            int year = yc switch
            {
                'C' or 'c' => 2010, 'D' => 2011, 'F' => 2012, 'G' => 2013, 'H' => 2014,
                'J' => 2015, 'K' => 2016, 'L' => 2017, 'M' => 2018, 'N' => 2019,
                'P' => 2020, 'Q' => 2021, 'R' => 2022, _ => -1
            };
            if (year < 0) return null;
            if (!int.TryParse(wc.ToString(), out int week) || week < 1 || week > 53) return null;
            var dt = ISOWeek.ToDateTime(year, week, DayOfWeek.Monday);
            return $"{dt:yyyy}-{dt:MM}";
        }
        catch { return null; }
    }

    /// <summary>把敏感串号在日志中脱敏：保留前 2 后 2，中间用 * 代替，避免原始输出页泄露隐私。</summary>
    private static string? Mask(string? s)
    {
        if (string.IsNullOrEmpty(s) || s.Length <= 4) return s;
        return s.Substring(0, 2) + new string('*', Math.Min(s.Length - 4, 8)) + s.Substring(s.Length - 2);
    }
}
