using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using iMag.Services;

namespace iMag.Pages;

/// <summary>电池诊断列表的一行。</summary>
public sealed class BatteryDiagItem
{
    public string Key { get; set; } = "";
    public string Value { get; set; } = "";
}

/// <summary>
/// 设备电池信息工具。
///
/// 页面分两层：
///   1) 关键指标卡（循环次数 / 电池序列号 / 电压 / 电流 / 功率 / 放电深度 / 健康度 / 容量 / 温度），
///      数据来自「电池域 com.apple.mobile.battery + 定向条目 AppleSmartBattery（失败才退回 All/GasGauge）」；
///   2) 原始诊断项（默认收起）：诊断接口返回的全部键值，读不到某个字段时用它排查。
/// </summary>
public sealed partial class BatteryInfoToolPage : Page, IMultiTaskHosted
{
    private readonly ObservableCollection<BatteryDiagItem> _items = new();
    private readonly LibiMobileDeviceService _service = new();

    // 指标卡里「会被刷新改写」的两个 TextBlock（顺序与 RenderSummary 的卡片数组一致）。
    // 卡片只建一次，之后只改 Text —— 否则 2 秒一轮的重建会清掉用户正在选中的文字。
    private readonly List<TextBlock> _cardValues = new();
    private readonly List<TextBlock> _cardHints = new();

    private string? _udid;
    private DispatcherQueueTimer? _timer;
    private bool _loading;

    /// <summary>是否由多任务页承载（返回时关闭当前多任务会话）。</summary>
    public bool IsMultiTaskHosted { get; set; }

    public BatteryInfoToolPage()
    {
        this.InitializeComponent();
        InfoList.ItemsSource = _items;
        // 多任务关闭实例时，Frame 被移除不会触发 OnNavigatedFrom，这里兜底停掉自动刷新；
        // 切回该实例（重新挂回可视树）时按开关状态恢复，避免「自动刷新莫名失效」。
        this.Unloaded += (_, _) => _timer?.Stop();
        this.Loaded += (_, _) =>
        {
            // 与其它工具页统一：进入只做最基础的淡入
            Helpers.AnimationHelper.FadeIn(this, AppSettings.Instance.ReduceEffects);
            if (AutoRefresh.IsOn) StartAutoRefresh();
        };
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _udid = e.Parameter as string ?? App.SelectedDeviceUdid;
        if (string.IsNullOrEmpty(_udid))
        {
            StatusText.Text = "未选择设备，请先连接并选择一台 iOS 设备。";
            return;
        }
        _ = LoadAsync();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        _timer?.Stop();
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await LoadAsync();

    private async Task LoadAsync()
    {
        if (_loading || string.IsNullOrEmpty(_udid)) return;
        _loading = true;
        RefreshBtn.IsEnabled = false;
        try
        {
            var snap = await Task.Run(() => _service.GetBatterySnapshot(_udid!));

            RenderSummary(snap);

            _items.Clear();
            foreach (var row in snap.Raw)
                _items.Add(new BatteryDiagItem { Key = row.Key, Value = row.Value });

            bool nothing = snap.Raw.Count == 0 && snap.Level is null && snap.Voltage is null;
            StatusText.Text = nothing
                ? "没有读取到电池信息（请确认设备已连接并已信任此电脑）。"
                : L.F("BatteryInfoTool.F.c914c13a", "关键指标来自电池域与诊断节点；原始诊断项 {0} 条，可在下方展开查看。", "", snap.Raw.Count);
        }
        catch (Exception ex)
        {
            StatusText.Text = "读取失败：" + ex.Message;
        }
        finally
        {
            _loading = false;
            RefreshBtn.IsEnabled = true;
        }
    }

    /// <summary>
    /// 铺 12 张关键指标卡（3 列 × 4 行）。固定在代码里摆放，不做流式布局——
    /// 之前用 WrapGrid + 固定宽度的写法会出现「右侧空一块、最后一张换行」。
    ///
    /// 卡片**只建一次**，之后每轮刷新只改 Text：本页 2 秒一轮自动刷新，
    /// 每轮 Clear + 重建会把用户正在选中的文字（如复制电池序列号）清掉，也会白扔一堆对象。
    /// </summary>
    private void RenderSummary(BatterySnapshot s)
    {
        string levelHint = s.IsCharging == true ? "正在充电"
                         : s.ExternalConnected == true ? "已接电源，未充电"
                         : "使用电池供电";

        // 电流 / 功率的方向提示必须结合「是否充电」判断：
        // 未接电源时设备也可能报正的 InstantAmperage（系统自身工作电流），
        // 只看符号会把待机电流说成「流入电池（充电）」，和下面「不在充电」自相矛盾。
        string currentHint = s.Amperage switch
        {
            null => "",
            _ when s.IsCharging == true => "流入电池（充电）",
            < 0 => "流出电池（放电）",
            > 0 => "系统工作电流（未充电）",
            _ => "电流为 0"
        };

        string powerHint = s.Power switch
        {
            null => "",
            _ when s.IsCharging == true => "充电功率",
            _ => "放电功率（耗电）"
        };

        string cycleHint = s.DesignCycleCount is > 0 && s.CycleCount is { } cyc
            ? L.F("BatteryInfoTool.F.51d787d6", "设计 {0} 次，已用 {1:0}%", "", s.DesignCycleCount, cyc * 100.0 / s.DesignCycleCount.Value)
            : "";

        var cards = new (string Label, string Value, string Hint)[]
        {
            ("剩余电量",   s.Level is { } lv ? $"{lv}%" : "—", levelHint),
            ("电池健康",   s.Health is { } h ? $"{h}%" : "—", s.Health is null ? "设备未提供健康百分比" : ""),
            ("循环次数",   s.CycleCount is { } c ? L.F("BatteryInfoTool.F.75a65ce1", "{0} 次", "", c) : "—", cycleHint),
            ("电池序列号", string.IsNullOrEmpty(s.Serial) ? "—" : s.Serial!, ""),
            ("电池电压",   s.Voltage is { } v ? $"{v:0.000} V" : "—", ""),
            ("电池电流",   s.Amperage is { } a ? $"{a:N0} mA" : "—", currentHint),
            ("瞬时功率",   s.Power is { } p ? $"{Math.Abs(p):0.00} W" : "—", powerHint),
            ("放电深度",   s.DepthOfDischarge is { } dod ? $"{dod:0.0}%" : "—", "已放出的容量占比"),
            ("电池温度",   s.Temperature is { } t ? $"{t:0.0} ℃" : "—", ""),
            ("设计容量",   s.DesignCapacity is { } dc ? $"{dc:N0} mAh" : "—", ""),
            ("满充容量",   s.MaxCapacity is { } mc ? $"{mc:N0} mAh" : "—", "MaxCapacity / RawMaxCapacity"),
            ("当前容量",   s.CurrentCapacity is { } cur ? $"{cur:N0} mAh" : "—", ""),
        };

        if (_cardValues.Count != cards.Length) BuildMetricCards(cards);
        for (int i = 0; i < cards.Length; i++)
        {
            _cardValues[i].Text = cards[i].Value;
            _cardHints[i].Text = cards[i].Hint;
            _cardHints[i].Visibility = string.IsNullOrEmpty(cards[i].Hint) ? Visibility.Collapsed : Visibility.Visible;
        }
    }

    /// <summary>建卡（只在首次或指标数量变化时调用），把可刷新的 TextBlock 记进数组供后续更新。</summary>
    private void BuildMetricCards((string Label, string Value, string Hint)[] cards)
    {
        SummaryGrid.Children.Clear();
        _cardValues.Clear();
        _cardHints.Clear();

        for (int i = 0; i < cards.Length; i++)
        {
            var stack = new StackPanel { Spacing = 3 };
            stack.Children.Add(new TextBlock { Text = cards[i].Label, Style = (Style)Resources["MetricLabel"] });

            var value = new TextBlock { Style = (Style)Resources["MetricValue"] };
            stack.Children.Add(value);

            var hint = new TextBlock
            {
                Style = (Style)Resources["MetricLabel"],   // 复用次要色样式，只把字号压小
                FontSize = 11,
            };
            stack.Children.Add(hint);

            var card = new Border { Style = (Style)Resources["MetricCard"], Child = stack };
            Grid.SetRow(card, i / 3);
            Grid.SetColumn(card, i % 3);
            SummaryGrid.Children.Add(card);

            _cardValues.Add(value);
            _cardHints.Add(hint);
        }
    }

    private void RawToggle_Toggled(object sender, RoutedEventArgs e)
        => InfoList.Visibility = RawToggle.IsOn ? Visibility.Visible : Visibility.Collapsed;

    private void AutoRefresh_Toggled(object sender, RoutedEventArgs e)
    {
        if (AutoRefresh.IsOn) StartAutoRefresh();
        else _timer?.Stop();
    }

    /// <summary>启动自动刷新（只注册一次 Tick，避免反复开关导致重复回调）。</summary>
    private void StartAutoRefresh()
    {
        if (_timer == null)
        {
            _timer = this.DispatcherQueue.CreateTimer();
            _timer.Interval = TimeSpan.FromSeconds(2);
            _timer.Tick += Timer_Tick;
        }
        _timer.Start();
    }

    private async void Timer_Tick(DispatcherQueueTimer sender, object args) => await LoadAsync();

    private void Back_Click(object sender, RoutedEventArgs e)
    {
        if (IsMultiTaskHosted)
        {
            MultiTaskManager.CloseCurrentAndReturn();
            return;
        }
        if (Frame.CanGoBack) Frame.GoBack();
        // Wi-Fi 连接下工具箱是禁用的（只能看设备信息），兜底回设备信息页
        else if (App.SelectedDeviceIsWireless) Frame.Navigate(typeof(DevicesPage));
        else Frame.Navigate(typeof(ToolboxPage));
    }
}
