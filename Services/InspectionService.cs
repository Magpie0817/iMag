using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace iMag.Services;

/// <summary>单条发生变化的验机字段。</summary>
public sealed class FieldAnomaly
{
    public string Field { get; init; } = "";
    public string? Previous { get; init; }
    public string? Current { get; init; }
}

/// <summary>一次验机上传 + 比对的结果。</summary>
public sealed class InspectionResult
{
    public bool Uploaded { get; init; }
    public bool HasBaseline { get; init; }   // 服务器上是否存在「上一次」记录
    public bool Offline { get; init; }       // 未配置服务器地址
    public List<FieldAnomaly> Anomalies { get; init; } = new();
    public string? Message { get; init; }
}

/// <summary>
/// 验机数据（设备身份快照）自动上传 + 历史比对。
/// 每次连接设备时：先 GET 服务器上一次基线 → 与当前快照逐字段比对 → 再 POST 上传当前快照。
/// 任一被追踪字段「前后都非空且不一致」即记为数据异常。
/// 以 ECID 作为服务器文件名区分设备（ECID 缺失时回退 UDID）。
/// 所有网络异常被吞，断网 / 弱网不影响主流程。
/// </summary>
public static class InspectionService
{
    // 参与验机比对的项目 = 验机报告上实际列出的那 11 行。
    //
    // ★ 只放「不该变」的零件标识。以下字段**永远不要**加进来（加了就是灾难）：
    //   电量 / 剩余容量 / 充电功率 / 电流 / 电压 / 放电深度 / 循环次数 / 电池健康度 / 可用空间
    //   —— 它们随充放电实时变化，进表后每次连接都会刷出异常，用户会以为机器被维修过。
    //   iOS 版本 / Build —— 升级或恢复系统就变，属正常使用，不是零件被换；
    //   激活状态 —— 激活与否是使用状态，恢复系统后本来就是 Unactivated；
    //   TotalBytes —— 两次读取的块口径不同会差几 KB（实测同一台 16 GB 机型差 4096 字节），
    //   所以这里比较的是归一后的标称容量（16 GB），不是原始字节数。
    //   以上字段仍照常上传存档，只是不参与比对。
    private static readonly string[] ReportFields =
    {
        "MarketingName", "DeviceColor", "TotalBytes", "ModelNumber", "Region",
        "DeviceModelNumber", "BluetoothAddress", "Imei", "WiFiAddress",
        "SerialNumber", "BatterySerial",
    };

    /// <summary>
    /// 只读取服务器上的验机基线（不比对、不上传）。供恢复 / DFU 模式补 iOS 版本用：
    /// 调用方拿基线里的 Srtg 与当前 iBoot 版本比对，一致才敢相信里面的 ProductVersion。
    /// 未配置服务器 / 404 / 网络失败一律返回 null。
    /// </summary>
    public static async Task<Dictionary<string, object?>?> GetBaselineAsync(string? ecid)
    {
        if (!OnlineGate.Allowed) return null;
        try
        {
            var baseUrl = (AppSettings.Instance.ApiBaseUrl ?? "").Trim();
            if (string.IsNullOrWhiteSpace(baseUrl)) return null;

            var key = (ecid ?? "").Trim();
            if (string.IsNullOrWhiteSpace(key)) return null;

            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
            ClientInfo.Apply(client);
            var url = $"{baseUrl.TrimEnd('/')}/api/inspection?ecid={Uri.EscapeDataString(key)}";
            DiagTracer.Trace("Inspection", "GetBaselineAsync: " + url);

            var json = await client.GetStringAsync(url);
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("data", out var dataEl) ||
                dataEl.ValueKind != JsonValueKind.Object) return null;

            return JsonToDict(dataEl);
        }
        catch (Exception ex)
        {
            DiagTracer.Trace("Inspection", "GetBaselineAsync 失败（忽略）: " + ex.Message);
            return null;
        }
    }

    public static async Task<InspectionResult> RunAsync(DeviceDetails d)
    {
        if (!OnlineGate.Allowed)
            return new InspectionResult { Offline = true, Message = OnlineGate.BlockedMessage };
        var baseUrl = (AppSettings.Instance.ApiBaseUrl ?? "").Trim();
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            DiagTracer.Trace("Inspection", "RunAsync：未配置服务器地址（离线），跳过验机上传");
            return new InspectionResult { Offline = true };
        }

        // ECID 优先；缺失回退 UDID
        var ecid = (d.Ecid ?? "").Trim();
        if (string.IsNullOrWhiteSpace(ecid)) ecid = (d.Udid ?? "").Trim();
        if (string.IsNullOrWhiteSpace(ecid))
        {
            DiagTracer.Trace("Inspection", "RunAsync：缺少 ECID / UDID，无法上传验机数据");
            return new InspectionResult { Message = L.T("InspectionService.Message.ca6326a4", "缺少 ECID / UDID，无法上传验机数据。") };
        }

        DiagTracer.Trace("Inspection", $"RunAsync 开始 → 服务器={baseUrl} ecid={(ecid.Length > 6 ? ecid.Substring(0, 6) + "…" : ecid)} 比对项={ReportFields.Length}");
        var snapshot = BuildSnapshot(d);

        try
        {
            // 15 秒对慢速线路 / 重启中的服务器太紧，放宽到 30 秒
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            ClientInfo.Apply(client);
            var root = baseUrl.TrimEnd('/');

            // 1) 先取服务器上一次存的基线（用于比对；404 / 离线视为首次）
            Dictionary<string, object?>? baseline = null;
            try
            {
                var getUrl = $"{root}/api/inspection?ecid={Uri.EscapeDataString(ecid)}";
                DiagTracer.Trace("Inspection", $"GET 基线: {getUrl}");
                var prev = await client.GetStringAsync(getUrl);
                using var doc = JsonDocument.Parse(prev);
                if (doc.RootElement.TryGetProperty("data", out var dataEl) && dataEl.ValueKind == JsonValueKind.Object)
                {
                    baseline = JsonToDict(dataEl);
                    DiagTracer.Trace("Inspection", $"基线获取成功，字段数={baseline.Count}");
                }
                else
                {
                    DiagTracer.Trace("Inspection", "基线响应无 data 对象，视为首次");
                }
            }
            catch (Exception ex)
            {
                // 取基线失败（多半 404 / 离线），忽略，视为首次
                DiagTracer.Trace("Inspection", "GET 基线失败（视为首次）: " + ex.Message);
            }

            // 2) 上传当前快照（更新服务器记录，作为下一次比对的基线）
            var payload = new Dictionary<string, object?> { ["ecid"] = ecid, ["data"] = snapshot };
            using var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
            var postUrl = $"{root}/api/inspection";
            DiagTracer.Trace("Inspection", $"POST 上传快照: {postUrl}");
            var resp = await client.PostAsync(postUrl, content);
            DiagTracer.Trace("Inspection", $"POST 响应状态码={(int)resp.StatusCode}");
            if (!resp.IsSuccessStatusCode)
            {
                DiagTracer.Trace("Inspection", $"上传失败，返回: {(int)resp.StatusCode}");
                return new InspectionResult { Message = L.T("InspectionService.Message.2a60e545", "验机服务连接失败，请稍后重试。") };
            }

            // 3) 与基线逐字段比对
            var anomalies = new List<FieldAnomaly>();
            if (baseline != null)
            {
                foreach (var f in ReportFields)
                {
                    baseline.TryGetValue(f, out var prevObj);
                    snapshot.TryGetValue(f, out var curObj);
                    var prev = Normalize(f, prevObj?.ToString());
                    var cur = Normalize(f, curObj?.ToString());
                    if (!string.IsNullOrWhiteSpace(prev) && !string.IsNullOrWhiteSpace(cur) &&
                        !string.Equals(prev, cur, StringComparison.OrdinalIgnoreCase))
                    {
                        anomalies.Add(new FieldAnomaly { Field = f, Previous = prev, Current = cur });
                    }
                }
                DiagTracer.Trace("Inspection", anomalies.Count == 0
                    ? "逐字段比对完成：无异常"
                    : $"逐字段比对完成：发现 {anomalies.Count} 处异常 → " +
                      string.Join("；", anomalies.Select(a => $"{a.Field}: {a.Previous}→{a.Current}")));
            }
            else
            {
                DiagTracer.Trace("Inspection", "无历史基线，跳过比对（首次记录）");
            }

            return new InspectionResult
            {
                Uploaded = true,
                HasBaseline = baseline != null,
                Anomalies = anomalies,
                Message = baseline == null
                    ? "已上传验机数据（首次记录）。"
                    : (anomalies.Count == 0 ? "验机数据一致，无异常。" : null)
            };
        }
        catch (Exception ex)
        {
            // 异常里带着主机名、端口和 HTTP 细节，只写进日志，界面上不出现
            App.Log("验机数据上传/比对失败: " + ex.Message);
            return new InspectionResult { Message = L.T("InspectionService.Message.2a60e545", "验机服务连接失败，请稍后重试。") };
        }
    }

    /// <summary>
    /// 比对前的归一化。目前只有硬盘容量需要：两台机器读到的原始字节数可能差几 KB，
    /// 但标称容量（16 GB / 128 GB）不会变，按报告上的口径比才不会被误判成换过硬盘。
    /// </summary>
    private static string? Normalize(string field, string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return value;
        if (field.Equals("TotalBytes", StringComparison.OrdinalIgnoreCase))
            return CapacityText.FormatFromRaw(value) ?? value.Trim();
        // 早期基线里存的是十六进制颜色，现在界面与上传都是中文名；
        // 不归一的话老记录会在第一次比对时被判成「颜色异常」。
        if (field.Equals("DeviceColor", StringComparison.OrdinalIgnoreCase))
            return DeviceColorMap.Resolve(value) ?? value.Trim();
        return value.Trim();
    }

    private static Dictionary<string, object?> BuildSnapshot(DeviceDetails d)
    {
        var snap = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        void Add(string k, object? v) { if (v != null) snap[k] = v; }
        Add("Ecid", d.Ecid);
        Add("Udid", d.Udid);
        Add("SerialNumber", d.SerialNumber);
        Add("Imei", d.Imei);
        Add("ProductType", d.ProductType);
        Add("ProductVersion", d.ProductVersion);
        // iBoot 版本：正常模式读 lockdown 的 FirmwareVersion，与恢复模式的 SRTG 同源。
        // 恢复模式下 libirecovery 也能读到，刷机必变 —— 服务器拿它判断记录出来的 iOS 版本是否还有效。
        Add("FirmwareVersion", d.FirmwareVersion);
        Add("Srtg", string.IsNullOrWhiteSpace(d.FirmwareVersion)
            ? DeviceIosCache.LookupSrtg(d.Ecid)
            : d.FirmwareVersion);
        Add("BuildVersion", d.BuildVersion);
        Add("BasebandVersion", d.BasebandVersion);
        Add("HardwareModel", d.HardwareModel);
        Add("ChipId", d.ChipId);
        Add("DeviceName", d.DeviceName);
        Add("ActivationState", d.ActivationState);
        Add("WiFiAddress", d.WiFiAddress);
        Add("BluetoothAddress", d.BluetoothAddress);
        Add("ModelNumber", d.ModelNumber);
        Add("Region", d.Region);
        Add("DeviceColor", d.DeviceColor);
        Add("MotherBoardSerial", d.MotherBoardSerial);
        Add("RearCameraSerial", d.RearCameraSerial);
        Add("FrontCameraSerial", d.FrontCameraSerial);
        Add("DisplaySerial", d.DisplaySerial);
        Add("TouchIdSerial", d.TouchIdSerial);
        Add("BatterySerial", d.BatterySerial);
        Add("DeviceClass", d.DeviceClass);
        Add("CpuArchitecture", d.CpuArchitecture);
        Add("MarketingName", d.MarketingName);
        Add("DeviceModelNumber", d.DeviceModelNumber);
        Add("TotalBytes", d.TotalBytes);
        return snap;
    }

    private static Dictionary<string, object?> JsonToDict(JsonElement el)
    {
        var dict = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in el.EnumerateObject())
        {
            dict[p.Name] = p.Value.ValueKind switch
            {
                JsonValueKind.Null => null,
                JsonValueKind.String => p.Value.GetString(),
                _ => p.Value.ToString()
            };
        }
        return dict;
    }
}
