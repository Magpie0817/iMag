using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;
using iMag.Helpers;
using iMag.Services;

namespace iMag.Pages;

public sealed partial class SyslogToolPage : Page, IMultiTaskHosted
{
    private Process? _proc;
    private readonly ConcurrentQueue<string> _queue = new();
    private readonly ObservableCollection<LogLine> _lines = new();   // 原始全量（暂停时缓冲丢弃）
    private readonly ObservableCollection<LogLine> _view = new();    // 用于展示 / 复制 / 清屏（按查找过滤）
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _drain;
    private bool _paused;
    private bool _closing;
    private string _query = "";

    /// <summary>是否以「独立窗口」形态展现（由 ToolWindowManager 打开时置 true）。</summary>
    public bool IsDetached { get; set; }

    /// <summary>承载本页的独立窗口（分离态下关闭它即退出工具，且不播放返回动画）。</summary>
    public Window? HostWindow { get; set; }

    /// <summary>是否由多任务页承载（切换工具时不终止日志进程）。</summary>
    public bool IsMultiTaskHosted { get; set; }

    private static readonly HashSet<SyslogToolPage> Instances = new();

    /// <summary>清空多任务时调用：停止所有实例的日志进程。</summary>
    public static void StopAllInstances()
    {
        foreach (var p in new List<SyslogToolPage>(Instances))
        {
            try { p.StopFromHost(); } catch { }
        }
    }

    /// <summary>关闭某个多任务实例时调用：停止它的日志进程。</summary>
    public void StopFromHost()
    {
        _closing = true;
        try { _drain.Stop(); } catch { }
        StopProc();
    }

    /// <summary>进入时由工具箱透传的目标设备 UDID（多设备时用 -u 指定）。</summary>
    private string? _targetUdid;

    public SyslogToolPage()
    {
        this.InitializeComponent();
        Instances.Add(this);

        // 实时背景高斯模糊阴影：窗口亚克力透出 + ThemeShadow 悬浮 + Z 方向抬升
        Panel.Shadow = new ThemeShadow();
        ElementCompositionPreview.SetIsTranslationEnabled(Panel, true);
        Panel.Translation = new Vector3(0, 0, 32);

        _drain = this.DispatcherQueue.CreateTimer();
        _drain.Interval = TimeSpan.FromMilliseconds(150);
        _drain.Tick += (_, _) => Drain();
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        // 目标设备：优先使用工具箱透传的 UDID，否则回退到全局选中设备
        if (e.Parameter is string udid && !string.IsNullOrEmpty(udid)) _targetUdid = udid;
        else _targetUdid = App.SelectedDeviceUdid;
        AppSettings.Instance.RecordUsage("syslog");
        LogList.ItemsSource = _view;
        // 多任务切换回来时进程仍在运行，不重复启动
        if (!(IsMultiTaskHosted && _proc != null))
        {
            _drain.Start();
            StartSyslog();
        }

        // 进入转场：所有工具页统一用最基础的淡入。
        // 之前的「整页 Y 轴旋转放大」(SpinEnter) 已彻底删除 —— 转场夸张且容易残留透视导致空白。
        RootPanel.Opacity = 1;
        AnimationHelper.FadeIn(RootPanel, AppSettings.Instance.ReduceEffects);

        // 安全兜底：无论如何 400ms 后强制 RootPanel 可见，杜绝任何情况下页面空白。
        var safety = this.DispatcherQueue.CreateTimer();
        safety.IsRepeating = false;
        safety.Interval = TimeSpan.FromMilliseconds(400);
        safety.Tick += (_, _) => { try { RootPanel.Opacity = 1; } catch { } };
        safety.Start();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        // 多任务切换：保留日志进程在后台运行；仅真正离开工具时才停止。
        if (IsMultiTaskHosted || MultiTaskManager.IsSwitching)
        {
            base.OnNavigatedFrom(e);
            return;
        }
        _closing = true;
        _drain.Stop();
        StopProc();
        base.OnNavigatedFrom(e);
    }

    private void StopProc()
    {
        try { if (_proc != null && !_proc.HasExited) _proc.Kill(); } catch { }
        try { _proc?.Dispose(); } catch { }
        _proc = null;
    }

    private void StartSyslog()
    {
        var exe = Path.Combine(AppContext.BaseDirectory, "idevicesyslog.exe");
        if (!File.Exists(exe))
        {
            ShowStatus(L.T("SyslogTool.M:ShowStatus.55cdda99", "未找到 idevicesyslog.exe（请确认 libimobiledevice 工具已随程序部署）。"));
            return;
        }
        // 多设备时用 -u 指定目标设备
        var args = string.IsNullOrEmpty(_targetUdid) ? "" : "-u \"" + _targetUdid + "\"";
        try
        {
            _proc = new Process
            {
                StartInfo = new ProcessStartInfo(exe, args)
                {
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8,
                }
            };
            _proc.OutputDataReceived += (_, ev) =>
            {
                if (ev.Data != null && _queue.Count < 200000) _queue.Enqueue(ev.Data);
            };
            _proc.ErrorDataReceived += (_, ev) =>
            {
                if (ev.Data != null && _queue.Count < 200000) _queue.Enqueue(ev.Data);
            };
            _proc.EnableRaisingEvents = true;
            _proc.Exited += (_, _) =>
            {
                this.DispatcherQueue.TryEnqueue(() =>
                {
                    if (!_closing)
                        ShowStatus("日志进程已退出（设备可能已断开）。已收集 " + _view.Count + " 行。");
                });
            };
            _proc.Start();
            _proc.BeginOutputReadLine();
            _proc.BeginErrorReadLine();
            ShowStatus(L.T("SyslogTool.M:ShowStatus.c1115ea5", "实时收集中…"));
        }
        catch (Exception ex)
        {
            ShowStatus("启动 idevicesyslog 失败：" + ex.Message);
        }
    }

    private void Drain()
    {
        if (_closing) return;
        bool added = false;
        while (_queue.TryDequeue(out var line))
        {
            if (_paused) continue;   // 暂停：丢弃缓冲，避免内存无限增长
            var l = new LogLine { Time = DateTime.Now.ToString("HH:mm:ss.fff"), Text = line };
            _lines.Add(l);
            if (_lines.Count > 8000) _lines.RemoveAt(0);
            if (_query.Length == 0 || l.Text.Contains(_query, StringComparison.OrdinalIgnoreCase))
            {
                _view.Add(l);
                if (_view.Count > 8000) _view.RemoveAt(0);
            }
            added = true;
        }
        if (added && _view.Count > 0)
            StatusText.Visibility = Visibility.Collapsed;
        if (added) AutoScroll();   // 自动滚动到最底部
    }

    /// <summary>滚动日志列表到底部，保持最新日志可见。</summary>
    private void AutoScroll()
    {
        if (_view.Count == 0) return;
        try { LogList.ScrollIntoView(_view[_view.Count - 1]); } catch { }
    }

    private void ShowStatus(string text)
    {
        StatusText.Text = text;
        StatusText.Visibility = Visibility.Visible;
    }

    private void Pause_Click(object sender, RoutedEventArgs e)
    {
        _paused = !_paused;
        PauseBtn.Content = _paused ? "继续" : "暂停";
        if (_paused)
            ShowStatus("已暂停（缓冲丢弃，恢复后继续收集新日志）。已收集 " + _view.Count + " 行。");
    }

    private void Copy_Click(object sender, RoutedEventArgs e) => CopyLogs();
    private void Copy_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        CopyLogs();
    }

    private void CopyLogs()
    {
        try
        {
            var sb = new StringBuilder();
            foreach (var l in _view) sb.AppendLine(l.Time + "  " + l.Text);
            var dp = new DataPackage();
            dp.SetText(sb.ToString());
            Clipboard.SetContent(dp);
            ShowStatus("已复制 " + _view.Count + " 行到剪贴板。");
        }
        catch (Exception ex) { App.Log("复制日志失败: " + ex.Message); }
    }

    private void Clear_Click(object sender, RoutedEventArgs e)
    {
        _lines.Clear();
        _view.Clear();
        while (_queue.TryDequeue(out _)) { }
        ShowStatus(L.T("SyslogTool.M:ShowStatus.b39d4522", "已清屏。"));
    }

    private void FindBtn_Click(object sender, RoutedEventArgs e) => ToggleFind();
    private void Find_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        ToggleFind();
    }
    private void ToggleFind()
    {
        bool open = FindBar.Visibility != Visibility.Visible;
        FindBar.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        if (open) FindBox.Focus(FocusState.Programmatic);
        else { _query = ""; FindBox.Text = ""; ApplyFilter(); }
    }
    private void FindBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        _query = FindBox.Text ?? "";
        ApplyFilter();
    }
    private void FindBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape)
        {
            FindBar.Visibility = Visibility.Collapsed;
            _query = ""; FindBox.Text = ""; ApplyFilter();
        }
    }

    /// <summary>按当前查找关键字重建展示集合（WinUI 3 不支持 CollectionViewSource.Filter / ICollectionView.Refresh）。</summary>
    private void ApplyFilter()
    {
        _view.Clear();
        var q = _query;
        if (q.Length == 0)
            foreach (var l in _lines) _view.Add(l);
        else
            foreach (var l in _lines)
                if (l.Text.Contains(q, StringComparison.OrdinalIgnoreCase)) _view.Add(l);
    }

    private void Back_Click(object sender, RoutedEventArgs e) => GoBack();
    private void Esc_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        // 查找栏打开时：Esc 仅关闭查找栏，不退出工具
        if (FindBar.Visibility == Visibility.Visible)
        {
            FindBar.Visibility = Visibility.Collapsed;
            _query = ""; FindBox.Text = ""; ApplyFilter();
        }
        else
        {
            GoBack();
        }
    }
    private void GoBack()
    {
        if (IsDetached)
        {
            HostWindow?.Close();   // 分离态关闭：不展示任何返回动画
            return;
        }
        if (IsMultiTaskHosted)
        {
            MultiTaskManager.CloseCurrentAndReturn();
            return;
        }
        if (AppSettings.Instance.ReduceEffects)
        {
            Frame.Navigate(typeof(ToolboxPage));
            return;
        }
        if (Frame.CanGoBack) Frame.GoBack();
        else Frame.Navigate(typeof(ToolboxPage));
    }
}

public sealed class LogLine
{
    public string Time { get; set; } = "";
    public string Text { get; set; } = "";
}
