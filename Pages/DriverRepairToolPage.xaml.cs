using System;
using System.Collections.ObjectModel;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using iMag.Helpers;
using iMag.Services;
using iMag.Services.Drivers;

namespace iMag.Pages;

/// <summary>驱动清单的一行（检测结果整体刷新时重建，不做增量更新）。</summary>
public sealed class DriverRow
{
    public string Title { get; init; } = "";
    public string Note { get; init; } = "";
    public string StateText { get; init; } = "";
    public string Glyph { get; init; } = "\uE710";
    public Brush IconBrush { get; init; } = new SolidColorBrush(Microsoft.UI.Colors.Gray);
    public Brush TextBrush { get; init; } = new SolidColorBrush(Microsoft.UI.Colors.Gray);
}

/// <summary>
/// 驱动修复工具。
///
/// 和设备是否连着无关：这里只看本机的 Apple 组件装没装齐（32/64 位应用程序支持、
/// Apple Mobile Device Support、Apple Mobile Device Service）。
/// 真正的安装动作仍交给 <see cref="DriverRepairDialog"/>，本页只负责检测、汇总与入口。
/// </summary>
public sealed partial class DriverRepairToolPage : Page, IMultiTaskHosted
{
    private static readonly Windows.UI.Color OkColor = Windows.UI.Color.FromArgb(255, 0x3F, 0xA4, 0x5B);
    private static readonly Windows.UI.Color BadColor = Windows.UI.Color.FromArgb(255, 0xD9, 0x53, 0x4F);
    private static readonly Windows.UI.Color IdleColor = Windows.UI.Color.FromArgb(255, 0x9A, 0xA0, 0xA6);

    private readonly ObservableCollection<DriverRow> _rows = new();
    private AppleDriverReport? _report;
    private bool _busy;

    /// <summary>是否由多任务页承载（返回时关闭当前多任务会话）。</summary>
    public bool IsMultiTaskHosted { get; set; }

    public DriverRepairToolPage()
    {
        this.InitializeComponent();
        DriverList.ItemsSource = _rows;
        Helpers.PageLayout.FitToWindow(this);
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _ = DetectAsync();
    }

    private async void Recheck_Click(object sender, RoutedEventArgs e) => await DetectAsync();

    private async Task DetectAsync()
    {
        if (_busy) return;
        _busy = true;
        RecheckButton.IsEnabled = false;
        RepairButton.IsEnabled = false;
        SummaryText.Text = "正在检测…";
        DetailText.Text = "读取 Apple 移动设备组件的安装状态。";
        HintText.Text = "";

        try
        {
            var report = await Task.Run(AppleDriverDetector.Detect);
            _report = report;
            Render(report);
        }
        catch (Exception ex)
        {
            App.Log("驱动检测失败: " + ex.Message);
            _report = null;
            SummaryText.Text = "检测失败";
            DetailText.Text = ex.Message;
            RepairButton.IsEnabled = false;
        }
        finally
        {
            _busy = false;
            RecheckButton.IsEnabled = true;
        }
    }

    private void Render(AppleDriverReport report)
    {
        var ok = new SolidColorBrush(OkColor);
        var bad = new SolidColorBrush(BadColor);
        var idle = new SolidColorBrush(IdleColor);

        _rows.Clear();
        foreach (var item in report.Items)
        {
            bool installed = item.State == AppleDriverState.Ok;
            var brush = installed ? ok : item.Optional ? idle : bad;
            _rows.Add(new DriverRow
            {
                Title = item.Title,
                Note = item.Note,
                StateText = item.Optional ? item.StateText + " | 可选" : item.StateText,
                Glyph = installed ? "\uE73E"
                      : item.State == AppleDriverState.Broken ? "\uE7BA" : "\uE710",
                IconBrush = brush,
                TextBrush = brush,
            });
        }

        if (!report.HasAnyProblem)
        {
            SummaryText.Text = "组件已全部就绪";
            DetailText.Text = report.AppleUsbPresent ? "设备已连接。" : "连接 iPhone 即可使用。";
            HintText.Text = "";
            RepairButton.Content = "无需修复";
            RepairButton.IsEnabled = false;
            return;
        }

        bool required = report.HasRequiredProblem;
        SummaryText.Text = required ? "缺少必需的组件" : "有可选的组件未安装";
        DetailText.Text = required
            ? "修复需要管理员权限，安装过程中不要拔掉设备。"
            : "不影响连接设备，需要时可以一并安装。";
        HintText.Text = "缺少：" + report.BrokenSummary;
        RepairButton.Content = "检查并修复";
        RepairButton.IsEnabled = true;
    }

    private async void Repair_Click(object sender, RoutedEventArgs e)
    {
        var report = _report;
        if (report == null || !report.HasAnyProblem) return;

        string reason = report.HasRequiredProblem
            ? "缺少连接设备所需的 Apple 组件。"
            : "以下组件可选，需要时一并安装。";

        await DriverRepairDialog.ShowAsync(this.XamlRoot, report, reason,
            async () => await DetectAsync());
    }

    private void Back_Click(object sender, RoutedEventArgs e)
    {
        if (IsMultiTaskHosted)
        {
            MultiTaskManager.CloseCurrentAndReturn();
            return;
        }
        if (Frame.CanGoBack) Frame.GoBack();
        else if (App.SelectedDeviceIsWireless) Frame.Navigate(typeof(DevicesPage));
        else Frame.Navigate(typeof(ToolboxPage));
    }
}
