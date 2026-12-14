using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using iMag.Helpers;
using iMag.Services;

namespace iMag.Pages;

/// <summary>
/// 设备详情二级页：展示从 imobiledevice（lockdown / 电池域 / 诊断 / AFC）
/// 能读到的全部信息。左上角返回按钮回到设备信息页。
/// </summary>
public sealed partial class DeviceDetailsPage : Page
{
    private readonly ObservableCollection<InfoField> _col1 = new();
    private readonly ObservableCollection<InfoField> _col2 = new();
    private readonly ObservableCollection<InfoField> _col3 = new();

    /// <summary>本页展示的设备 UDID（点「电池信息」时带去电池工具页）。</summary>
    private string? _udid;

    /// <summary>系统版本：激活时用来判断走新流程还是旧流程。</summary>
    private string? _productVersion;

    // 单击可切换进制的行（ECID）：双击是复制，所以要等双击判定窗口过去再切。
    private InfoField? _pendingToggle;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _toggleTimer;

    public DeviceDetailsPage()
    {
        this.InitializeComponent();
        Col1.ItemsSource = _col1;
        Col2.ItemsSource = _col2;
        Col3.ItemsSource = _col3;
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is not DeviceDetails d) return;

        _udid = d.Udid;
        _productVersion = d.ProductVersion;
        SubTitle.Text = d.DeviceName ?? d.MarketingName ?? "";

        // 激活状态回写全局：未激活时边栏收起应用管理 / 数据管理
        if (!string.IsNullOrWhiteSpace(d.ActivationState) && !string.IsNullOrEmpty(d.Udid) &&
            (string.IsNullOrEmpty(App.SelectedDeviceUdid) ||
             string.Equals(App.SelectedDeviceUdid, d.Udid, StringComparison.OrdinalIgnoreCase)))
            App.SetSelectedDeviceActivated(!DeviceActivation.IsUnactivated(d.ActivationState));

        // 字段依次放入当前最短的列，三列高度大致均衡
        var fields = BuildAllFields(d);
        var lists = new[] { _col1, _col2, _col3 };
        foreach (var f in fields)
            lists.OrderBy(l => l.Count).First().Add(f);

        // 进入动画：整页淡入 + 轻滑入（减弱动效时瞬时显示，且动画可被打断）
        AnimationHelper.FadeSlideIn(RootGrid, AppSettings.Instance.ReduceEffects);

        // 查看一次设备详情（含基带信息）+3
        _ = AccountService.Instance.AddExpAsync("baseband_view");
    }

    private static List<InfoField> BuildAllFields(DeviceDetails d)
    {
        // 字段清单与云验机共用一份（Services/DeviceFieldList.cs），这里只补页内链接
        var list = DeviceFieldList.Build(d);
        bool jailbroken = JailbreakDetector.TryGetCached(d.Udid, out var jb) && jb.Detected;

        foreach (var f in list)
        {
            if (f.Label == "激活状态" && DeviceActivation.IsUnactivated(d.ActivationState))
            {
                f.LinkText = "激活设备";
                f.LinkKey = "activate";
            }
            else if (f.Label == "电池寿命")
            {
                f.LinkText = "电池信息";
                f.LinkKey = "battery";
            }
            else if (f.Label == "越狱状态" && jailbroken)
            {
                f.LinkText = "查看详情";
                f.LinkKey = "jailbreak";
            }
        }

        // 与设备信息页保持一致：读取不到的键值不展示，避免整页「—」。
        // 链接字段（电池信息）除外 —— 它的价值在跳转。
        return list
            .Where(f => !(string.IsNullOrEmpty(f.LinkText)
                          && (string.IsNullOrWhiteSpace(f.Value) || f.Value == "—")))
            .ToList();
    }

    /// <summary>
    /// 点信息行的值 → 打开「设备电池信息」。
    /// 链接文字现在和值渲染在同一个 TextBlock 里（<c>Run</c> 内联），
    /// 所以点击整块文本即可，不再有独立的按钮。
    /// </summary>
    private void Field_Tapped(object sender, Microsoft.UI.Xaml.Input.TappedRoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: InfoField f }) return;

        if (f.LinkKey == "battery")
        {
            OpenBatteryTool();
            return;
        }

        if (f.LinkKey == "jailbreak" && JailbreakDetector.TryGetCached(_udid, out var jb))
            _ = JailbreakDetailsDialog.ShowAsync(this.XamlRoot, jb, _udid);

        if (f.LinkKey == "activate")
            _ = ActivateAsync(f);

        // ECID 这类可切换行：单击换进制（与设备信息卡一致），延后执行是为了不吞掉双击复制
        if (f.CanToggle) QueueToggle(f);
    }

    /// <summary>
    /// 可切换行（ECID 十进制 / 十六进制）的单击动作。压 260 ms 再执行：
    /// 双击复制时第一次单击也会先触发 Tapped，立即切换就会出现「复制完进制也变了」。
    /// </summary>
    private void QueueToggle(InfoField field)
    {
        _pendingToggle = field;

        if (_toggleTimer == null)
        {
            _toggleTimer = DispatcherQueue.CreateTimer();
            _toggleTimer.Interval = TimeSpan.FromMilliseconds(260);
            _toggleTimer.IsRepeating = false;
            _toggleTimer.Tick += (_, _) =>
            {
                var pending = _pendingToggle;
                _pendingToggle = null;
                if (pending is { CanToggle: true }) pending.Toggle();
            };
        }

        _toggleTimer.Stop();
        _toggleTimer.Start();
    }

    /// <summary>双击整行复制值。</summary>
    private void Field_DoubleTapped(object sender, Microsoft.UI.Xaml.Input.DoubleTappedRoutedEventArgs e)
    {
        _pendingToggle = null;
        _toggleTimer?.Stop();

        if (sender is not FrameworkElement { DataContext: InfoField f } row) return;
        e.Handled = true;
        FieldCopy.CopyWithHint(row, f.Value);
    }

    /// <summary>未激活设备的激活入口。成功后直接把这一行改成「已激活」，不必回上一页重进。</summary>
    private async System.Threading.Tasks.Task ActivateAsync(InfoField field)
    {
        if (string.IsNullOrEmpty(_udid)) return;

        bool activated;
        try { activated = await ActivationDialog.ShowAsync(this.XamlRoot, _udid, _productVersion); }
        catch (Exception ex) { App.Log("激活流程异常（忽略）: " + ex.Message); return; }
        if (!activated) return;

        field.Value = "已激活";
        field.LinkText = null;
        field.LinkKey = null;
    }

    /// <summary>右键复制字段值（值里的文本选择是关掉的，见 XAML 里的说明）。双击也能复制。</summary>
    private void Field_RightTapped(object sender, Microsoft.UI.Xaml.Input.RightTappedRoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: InfoField f }) return;
        FieldCopy.Copy(f.Value);
    }

    private void OpenBatteryTool()
    {
        try { Frame.Navigate(typeof(BatteryInfoToolPage), _udid); }
        catch (Exception ex) { App.Log("打开设备电池信息失败（忽略）: " + ex.Message); }
    }

    private void Back_Click(object sender, RoutedEventArgs e)
    {
        if (Frame.CanGoBack) Frame.GoBack();
    }
}
