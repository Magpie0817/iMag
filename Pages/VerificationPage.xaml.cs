using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using iMag.Helpers;
using iMag.Services;

namespace iMag.Pages;

/// <summary>
/// 验机报告页：仿「检测项目 / 出厂值 / 读出值 / 检测结果」表格。
/// 出厂值取自服务器首次验机记录（历史基线），逐项与设备侧读出值比对：
/// 型号 / 颜色 / 容量 / 销售型号 / 地区 / 监管型号 / 蓝牙 / 蜂窝 / Wi-Fi /
/// 整机序列号 / 主板 / 电池 / 前后摄像头 / 屏幕 / 指纹（后几项受 iOS 限制，尽力读取）。
/// </summary>
public sealed partial class VerificationPage : Page
{
    private readonly IDeviceService _service = new LibiMobileDeviceService();
    private string? _udid;

    // 最近一次读取结果：切「隐藏关键信息」时直接重建列表，不必重新连设备
    private DeviceDetails? _lastDetails;
    private Dictionary<string, string?>? _lastBaseline;
    private bool _suppressHideToggle;   // 程序化设置勾选态时不重复重建

    public VerificationPage()
    {
        this.InitializeComponent();
        Helpers.OfflineOverlay.Attach(this);
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _udid = e.Parameter as string;

        _suppressHideToggle = true;
        HideSensitiveCheck.IsChecked = AppSettings.Instance.HideSensitiveInfo;
        _suppressHideToggle = false;

        _ = LoadAsync();
        AnimationHelper.FadeSlideIn(RootGrid, AppSettings.Instance.ReduceEffects);
    }

    private async Task LoadAsync()
    {
        if (string.IsNullOrEmpty(_udid))
        {
            SubTitle.Text = "未连接设备";
            return;
        }

        LoadingBar.Visibility = Visibility.Visible;
        try
        {
            var d = await Task.Run(() => _service.GetDeviceDetails(_udid!));
            if (d == null)
            {
                SubTitle.Text = "读取失败（请确认已信任此电脑）";
                ItemList.ItemsSource = null;
                return;
            }

            // 取服务器历史基线作为「出厂值」（无基线 / 离线时留空）
            var ecid = (d.Ecid ?? "").Trim();
            if (string.IsNullOrWhiteSpace(ecid)) ecid = (d.Udid ?? "").Trim();
            Dictionary<string, string?>? baseline = null;
            if (!string.IsNullOrWhiteSpace(ecid) &&
                !string.IsNullOrWhiteSpace(AppSettings.Instance.ApiBaseUrl))
            {
                baseline = await FetchBaselineAsync(ecid);
            }

            SubTitle.Text = d.DeviceName ?? d.MarketingName ?? "";
            _lastDetails = d;
            _lastBaseline = baseline;
            ItemList.ItemsSource = BuildItems(d, baseline);
            _ = AccountService.Instance.AddExpAsync("inspection_view");   // 查看一次验机报告 +5
        }
        catch (Exception ex)
        {
            SubTitle.Text = "读取失败：" + ex.Message;
        }
        finally
        {
            LoadingBar.Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>从服务器取该设备的历史验机基线（首次记录），用于「出厂值」列展示与比对。</summary>
    private static async Task<Dictionary<string, string?>?> FetchBaselineAsync(string ecid)
    {
        if (!OnlineGate.Allowed) return null;
        var baseUrl = (AppSettings.Instance.ApiBaseUrl ?? "").Trim();
        if (string.IsNullOrWhiteSpace(baseUrl)) return null;
        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            ClientInfo.Apply(client);
            var url = $"{baseUrl.TrimEnd('/')}/api/inspection?ecid={Uri.EscapeDataString(ecid)}";
            var json = await client.GetStringAsync(url);
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("data", out var dataEl) ||
                dataEl.ValueKind != JsonValueKind.Object)
            {
                return null;
            }
            var dict = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in dataEl.EnumerateObject())
                dict[p.Name] = p.Value.ValueKind == JsonValueKind.Null ? null : p.Value.ToString();
            return dict;
        }
        catch
        {
            // 无基线（首次 / 404）/ 离线 → 出厂值留空
            return null;
        }
    }

    /// <summary>
    /// 组装验机报告的行。供本页与「云验机」共用，避免两处各写一份比对规则。
    /// <paramref name="maskSensitive"/> 为 null 时跟随「隐藏关键信息」设置；
    /// 云验机上传固定传 true —— 上传到服务器的报告只保留序列号头尾。
    /// </summary>
    public static List<VerifyItem> BuildItems(DeviceDetails d, IReadOnlyDictionary<string, string?>? baseline,
        bool? maskSensitive = null)
    {
        // 从基线取某字段的出厂值（缺失 / 空则视为无出厂值）
        string? Fac(string key) =>
            (baseline != null && baseline.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v)) ? v : null;

        // 从基线取「硬盘容量」出厂值（存的是原始字节数），格式化为 “128 GB” 后再比对
        string? FacCap(string key) => CapacityText.FormatFromRaw(Fac(key));
        // 基线里可能是老记录的颜色代码（#3b3b3c），与界面上的中文名统一后再比
        string? FacColor(string key) => DeviceColorMap.Resolve(Fac(key));

        var list = new List<VerifyItem>();

        // 掩码开关只影响显示，判定仍在 VerifyItem 里用原值做
        bool mask = maskSensitive ?? AppSettings.Instance.HideSensitiveInfo;
        VerifyItem Row(string label, string? read, string? facKey = null)
            => new(label, read, facKey == null ? null : Fac(facKey), mask);

        // 设备型号：基线已上传 MarketingName，与读出值比对（一致 / 异常）
        list.Add(Row(L.T("Report.Field.MarketingName", "设备型号", "Marketing name"), d.MarketingName ?? d.ProductType, "MarketingName"));
        list.Add(new VerifyItem(L.T("Report.Field.DeviceColor", "设备颜色", "Color"), d.DeviceColor, FacColor("DeviceColor"), mask));
        // 硬盘容量：基线已上传 TotalBytes（原始字节），格式化后与读出值比对
        list.Add(new VerifyItem(L.T("Report.Field.TotalBytes", "硬盘容量", "Capacity"), CapacityText.Format(d.TotalBytes), FacCap("TotalBytes"), mask));
        list.Add(Row(L.T("Report.Field.ModelNumber", "销售型号", "Model number"), d.ModelNumber, "ModelNumber"));
        list.Add(Row(L.T("Report.Field.Region", "销售地区", "Region"), d.Region, "Region"));
        // 监管型号：基线已上传 DeviceModelNumber，与读出值比对
        list.Add(Row(L.T("Report.Field.DeviceModelNumber", "监管型号", "Regulatory model"), d.DeviceModelNumber, "DeviceModelNumber"));
        list.Add(Row(L.T("Report.Field.BtAddr", "蓝牙地址", "Bluetooth address"), d.BluetoothAddress, "BluetoothAddress"));
        list.Add(Row(L.T("Report.Field.Imei", "蜂窝地址", "Cellular address"), d.Imei, "Imei"));
        list.Add(Row(L.T("Report.Field.WifiAddr", "Wi-Fi 地址", "Wi-Fi address"), d.WiFiAddress, "WiFiAddress"));
        list.Add(Row(L.T("Report.Field.Serial", "整机序列号", "Serial number"), d.SerialNumber, "SerialNumber"));

        // 电池里只有「电池序列号」参与验机比对（换电池必变，是「是否被换过」最硬的证据）。
        // 循环次数 / 健康度 / 电压 / 放电深度都是**易变量**：充一次电、看一段视频就会变，
        // 放进这张表只会在每次连接时刷出一堆「异常」，用户会以为机器被修过 ——
        // 这些读数统一在「电池信息」工具里看，不进验机报告。
        list.Add(Row(L.T("Report.Field.BatterySerial", "电池序列号", "Battery serial"), d.BatterySerial, "BatterySerial"));

        var dev = AppSettings.Instance;
        if (dev.ShowMotherboardSerial) list.Add(Row(L.T("Report.Field.MotherboardSerial", "主板序列号", "Logic board serial"), d.MotherBoardSerial, "MotherBoardSerial"));
        if (dev.ShowRearCameraSerial) list.Add(Row(L.T("Report.Field.RearCameraSerial", "后置摄像头串号", "Rear camera serial"), d.RearCameraSerial, "RearCameraSerial"));
        if (dev.ShowFrontCameraSerial) list.Add(Row(L.T("Report.Field.FrontCameraSerial", "前置摄像头串号", "Front camera serial"), d.FrontCameraSerial, "FrontCameraSerial"));
        if (dev.ShowDisplaySerial) list.Add(Row(L.T("Report.Field.DisplaySerial", "液晶显示屏", "Display"), d.DisplaySerial, "DisplaySerial"));
        if (dev.ShowTouchIdSerial) list.Add(Row(L.T("Report.Field.TouchIdSerial", "指纹串号", "Touch ID serial"), d.TouchIdSerial, "TouchIdSerial"));

        return list;
    }

    /// <summary>勾选「隐藏关键信息」：只重建列表，掩码从当前设置读取。</summary>
    private void HideSensitive_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressHideToggle) return;
        AppSettings.Instance.HideSensitiveInfo = HideSensitiveCheck.IsChecked == true;
        if (_lastDetails != null)
            ItemList.ItemsSource = BuildItems(_lastDetails, _lastBaseline);
    }

    private void Back_Click(object sender, RoutedEventArgs e)
    {
        if (Frame.CanGoBack) Frame.GoBack();
    }

    private void Refresh_Click(object sender, RoutedEventArgs e) => _ = LoadAsync();
}
