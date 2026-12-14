using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using iMag.Services;

namespace iMag.Pages;

/// <summary>
/// 固件下载管理：在「多任务」里查看所有下载任务的实时进度，支持暂停 / 继续 / 停止 / 清空。
/// 任务是全局的（<see cref="DownloadManager"/>），关掉本页再打开仍在继续。
///
/// 另外这里还列「已签名的 IPA」（IPA 签名工具的输出）：文件已经在本地，
/// 所以不走进度队列，直接给一个「安装」按钮装到设备上。
/// </summary>
public sealed partial class DownloadManagerPage : Page, IMultiTaskHosted
{
    // 与刷机页共用同一目录（设置 → 固件下载里可改）
    private static string FirmwareDir => FirmwarePaths.DownloadDir;

    private DispatcherQueueTimer? _timer;
    private bool _installingSigned;

    /// <summary>是否由多任务页承载（返回时关闭当前多任务会话）。</summary>
    public bool IsMultiTaskHosted { get; set; }

    public DownloadManagerPage()
    {
        this.InitializeComponent();
        TaskList.ItemsSource = DownloadManager.Tasks;
        SignedList.ItemsSource = DownloadManager.SignedIpas;

        Helpers.PageLayout.FitToWindow(this);
        this.Loaded += OnPageLoaded;
        this.Unloaded += OnPageUnloaded;
        UpdateSignedSection();
    }

    private void OnPageUnloaded(object sender, RoutedEventArgs e)
    {
        _timer?.Stop();
        DownloadManager.SignedIpas.CollectionChanged -= OnSignedChanged;
    }

    private void OnSignedChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
        => UpdateSignedSection();

    private void UpdateSignedSection()
    {
        try
        {
            SignedSection.Visibility = DownloadManager.SignedIpas.Count > 0
                ? Visibility.Visible
                : Visibility.Collapsed;
        }
        catch { /* 页面还没加载完 */ }
    }

    private void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        Helpers.AnimationHelper.FadeIn(this, AppSettings.Instance.ReduceEffects);

        // 页面带缓存（NavigationCacheMode=Required），每次进来重新订阅、离开时退订
        DownloadManager.SignedIpas.CollectionChanged -= OnSignedChanged;
        DownloadManager.SignedIpas.CollectionChanged += OnSignedChanged;

        _timer ??= this.DispatcherQueue.CreateTimer();
        _timer.Interval = TimeSpan.FromSeconds(1);
        _timer.IsRepeating = true;
        _timer.Tick -= OnTick;
        _timer.Tick += OnTick;
        _timer.Start();

        DownloadManager.MarkSeen();   // 打开过就不再提示
        UpdateSignedSection();
        RefreshUi();
    }

    private void OnTick(DispatcherQueueTimer sender, object args) => RefreshUi();

    private void RefreshUi()
    {
        try
        {
            DownloadManager.Tick();

            var tasks = DownloadManager.Tasks;
            EmptyHint.Visibility = tasks.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

            int running = 0, paused = 0, done = 0;
            foreach (var t in tasks)
            {
                switch (t.State)
                {
                    case DownloadState.Downloading: running++; break;
                    case DownloadState.Paused: paused++; break;
                    case DownloadState.Completed: done++; break;
                }
            }
            SummaryText.Text = tasks.Count == 0
                ? ""
                : L.F("DownloadManager.F.d5e5f77c", "共 {0} 个任务，下载中 {1}，已暂停 {2}，已完成 {3}", "", tasks.Count, running, paused, done);
        }
        catch (Exception ex) { App.Log("刷新下载列表失败（忽略）: " + ex.Message); }
    }

    // ---- 已签名的 IPA ----

    private async void InstallSigned_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.DataContext is not SignedIpaItem item) return;
        if (item.IsInstalling) return;

        if (_installingSigned)
        {
            item.EndInstall(false, "正在安装上一个应用，请稍候");
            return;
        }

        var udid = App.SelectedDeviceUdid;
        if (string.IsNullOrEmpty(udid))
        {
            item.EndInstall(false, "请先连接设备并信任此电脑");
            return;
        }

        _installingSigned = true;
        item.BeginInstall();
        try
        {
            var pkg = await Task.Run(() => IpaAnalyzer.Analyze(item.FilePath));
            if (!pkg.IsValid)
            {
                item.EndInstall(false, pkg.Error);
                return;
            }
            if (!pkg.IsSigned)
            {
                item.EndInstall(false, "包未签名，iOS 会拒绝安装");
                return;
            }

            var dispatcher = this.DispatcherQueue;
            var onProgress = new Action<int, string?>((percent, _) =>
                dispatcher.TryEnqueue(() => item.ReportProgress(percent)));

            await Task.Run(() => IpaInstaller.Install(udid, pkg, onProgress));
            item.EndInstall(true, null);
        }
        catch (IpaInstallException ex)
        {
            item.EndInstall(false, ex.Message);
            DiagTracer.Trace("签名", "安装失败：" + ex.Message);
        }
        catch (Exception ex)
        {
            App.Log("安装已签名 IPA 失败: " + ex);
            item.EndInstall(false, ex.Message);
        }
        finally
        {
            _installingSigned = false;
        }
    }

    private void OpenSignedLocation_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.DataContext is not SignedIpaItem item) return;
        try
        {
            if (!File.Exists(item.FilePath)) return;
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = "/select,\"" + item.FilePath + "\"",
                UseShellExecute = true
            });
        }
        catch (Exception ex) { App.Log("打开已签名 IPA 位置失败: " + ex.Message); }
    }

    private void ClearSigned_Click(object sender, RoutedEventArgs e)
    {
        // 只清列表，不动磁盘上的文件（用户可能还要手动拷走）
        DownloadManager.SignedIpas.Clear();
        UpdateSignedSection();
    }

    // ---- 下载任务 ----

    private void PauseResume_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.DataContext is not DownloadTask t) return;

        if (t.State == DownloadState.Paused) DownloadManager.Resume(t);
        else DownloadManager.Pause(t);

        RefreshUi();
    }

    private void Stop_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.DataContext is not DownloadTask t) return;
        DownloadManager.Stop(t);
        RefreshUi();
    }

    private void PauseAll_Click(object sender, RoutedEventArgs e)
    {
        DownloadManager.PauseAll();
        RefreshUi();
    }

    private void ResumeAll_Click(object sender, RoutedEventArgs e)
    {
        DownloadManager.ResumeAll();
        RefreshUi();
    }

    private void ClearFinished_Click(object sender, RoutedEventArgs e)
    {
        DownloadManager.ClearFinished();
        RefreshUi();
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(FirmwareDir);
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = "\"" + FirmwareDir + "\"",
                UseShellExecute = true
            });
        }
        catch (Exception ex) { App.Log("打开固件文件夹失败: " + ex.Message); }
    }
}
