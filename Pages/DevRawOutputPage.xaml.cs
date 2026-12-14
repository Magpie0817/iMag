using System;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using iMag.Services;

namespace iMag.Pages;

/// <summary>
/// 开发人员模式 →「原始诊断输出」：非模态地把设备信息 / 基带 / 验机等流程的“原始过程”
/// 实时打印到屏幕上，供排查“某项读不出来 / 基带对不上”等问题。
///
/// 关键点：
///  - 不阻塞任何按钮操作——诊断数据由后台 <see cref="DiagTracer"/> 持续累积（即使没打开本页也在记录），
///    本页只是把环形缓冲里的文本展示出来并定时刷新；
///  - 文本可选中（Ctrl+C 复制选中片段），并提供「复制全部」按钮（写入系统剪贴板）。
/// </summary>
public sealed partial class DevRawOutputPage : Page
{
    private readonly DispatcherQueueTimer _refreshTimer;
    private bool _autoScroll = true;
    private bool _dirty = true;   // 仅在确实有新诊断数据时重建文本，避免空转刷屏

    public DevRawOutputPage()
    {
        this.InitializeComponent();

        // 用定时器合并高频 Trace 调用：最多每 300ms 刷新一次 UI，避免大批量日志时界面卡顿。
        _refreshTimer = this.DispatcherQueue.CreateTimer();
        _refreshTimer.Interval = TimeSpan.FromMilliseconds(300);
        _refreshTimer.Tick += (_, _) => Refresh();

        DiagTracer.Changed += OnDiagChanged;

        this.Loaded += (_, _) =>
        {
            _dirty = true;
            _refreshTimer.Start();
            Refresh();
        };
        this.Unloaded += (_, _) =>
        {
            _refreshTimer.Stop();
            DiagTracer.Changed -= OnDiagChanged;
        };
    }

    private void OnDiagChanged()
    {
        // 只置脏标记：真正的重绘由定时器合并执行，避免每次 Trace 都重绘整块文本。
        _dirty = true;
    }

    private void Refresh()
    {
        if (!_dirty) return;
        _dirty = false;

        var lines = DiagTracer.Snapshot();
        LogText.Text = lines.Count == 0
            ? "（暂无数据。进入应用管理刷新列表，或在设备信息页执行基带检查，过程会实时出现在这里。）"
            : string.Join("\n", lines);

        if (_autoScroll)
            LogScroll.ChangeView(null, LogScroll.ScrollableHeight, null);
    }

    private void Back_Click(object sender, RoutedEventArgs e)
    {
        if (Frame.CanGoBack) Frame.GoBack();
    }

    private void AutoScroll_Changed(object sender, RoutedEventArgs e)
    {
        if (sender is CheckBox cb) _autoScroll = cb.IsChecked == true;
    }

    private void Clear_Click(object sender, RoutedEventArgs e)
    {
        DiagTracer.Clear();
        Refresh();
    }

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var text = string.Join("\n", DiagTracer.Snapshot());
            if (string.IsNullOrEmpty(text))
            {
                CopyButton.Content = "无内容";
                RevertCopyLabel();
                return;
            }

            var pkg = new Windows.ApplicationModel.DataTransfer.DataPackage();
            pkg.SetText(text);
            Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(pkg);

            CopyButton.Content = "已复制";
            RevertCopyLabel();
        }
        catch (Exception ex)
        {
            App.Log("复制诊断输出失败（忽略）: " + ex.Message);
            CopyButton.Content = "复制失败";
            RevertCopyLabel();
        }
    }

    // 「已复制」状态 1.2s 后恢复到「复制全部」，避免误导。
    private void RevertCopyLabel()
    {
        // 注意：本版 WinUI 的 DispatcherQueue.TryEnqueue 只有 (priority, handler) 重载，
        // 没有 (TimeSpan, handler)；改用一次性 DispatcherQueueTimer 延时复位。
        var t = this.DispatcherQueue.CreateTimer();
        t.Interval = TimeSpan.FromMilliseconds(1200);
        t.Tick += (_, _) =>
        {
            t.Stop();
            if (CopyButton != null) CopyButton.Content = "复制全部";
        };
        t.Start();
    }
}
