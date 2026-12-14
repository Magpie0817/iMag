using System;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using iMag.Helpers;
using iMag.Services;
using Windows.Storage;

namespace iMag.Pages;

public sealed partial class SettingsUpdatePage : Page
{
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromMinutes(30) };
    private CancellationTokenSource? _cts;
    private bool _downloading;
    private bool _openMode;          // 下载完成后，下载按钮转为“打开安装包”

    public SettingsUpdatePage()
    {
        this.InitializeComponent();
        Helpers.OfflineOverlay.Attach(this);
        this.Loaded += OnLoaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        // 进入二级页：平滑淡入 + 轻微上滑（可被打断）。
        AnimationHelper.FadeSlideIn(Root, AppSettings.Instance.ReduceEffects, offsetX: 0, offsetY: 16);

        var date = string.IsNullOrWhiteSpace(BuildVersion.Date) ? "" : "  (编译 " + BuildVersion.Date + ")";
        CurrentVersionText.Text = "iMag " + BuildVersion.Version + date;

        // 商店版：仍然允许「检查更新」——版本号来自我们自己的服务器，
        // 只是最后一步不再自己下载安装，而是跳到 Microsoft Store 的详情页。
        if (AppEnvironment.IsPackaged)
        {
            StoreButton.Content = "去 Microsoft Store 更新";
            StatusText.Text = "本应用通过 Microsoft Store 安装，更新由商店统一管理。";
        }
        else
        {
            // 未打包的调试版没有商店页面可跳，别留一个点了没意义的按钮
            StoreButton.Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>打开商店详情页（有商店客户端直接落到「更新」，否则退回网页）。</summary>
    private async void Store_Click(object sender, RoutedEventArgs e)
    {
        StoreButton.IsEnabled = false;
        try { await AppEnvironment.OpenStorePageAsync(); }
        finally { StoreButton.IsEnabled = true; }
    }

    private void Back_Click(object sender, RoutedEventArgs e)
    {
        if (this.Frame?.CanGoBack == true)
            this.Frame.GoBack();
    }

    private async void Check_Click(object sender, RoutedEventArgs e)
    {
        if (_downloading) return;

        CheckButton.IsEnabled = false;
        StatusText.Text = "正在检查更新…";
        UpdatePanel.Visibility = Visibility.Collapsed;
        try
        {
            var summary = await RemoteConfig.CheckUpdateAsync(BuildVersion.Version);
            switch (summary.Status)
            {
                case UpdateCheckStatus.UpdateAvailable when summary.Info != null:
                    ShowUpdate(summary.Info);
                    StatusText.Text = "";
                    break;
                case UpdateCheckStatus.UpToDate:
                    StatusText.Text = "已是最新版本。";
                    break;
                case UpdateCheckStatus.Offline:
                    StatusText.Text = "未配置服务器地址或当前离线，无法检查更新。";
                    break;
                default:
                    StatusText.Text = "检查更新失败，请稍后重试。";
                    break;
            }
        }
        catch (Exception ex)
        {
            App.Log("检查更新异常: " + ex.Message);
            StatusText.Text = "检查更新失败，请稍后重试。";
        }
        finally
        {
            CheckButton.IsEnabled = true;
        }
    }

    private void ShowUpdate(UpdateInfo info)
    {
        _openMode = false;
        UpdatePanel.Visibility = Visibility.Visible;
        NewVersionText.Text = "发现新版本 " + info.Version + (info.Mandatory ? "（建议尽快更新）" : "");
        ReleaseDateText.Text = string.IsNullOrWhiteSpace(info.ReleaseDate) ? "" : "发布日期：" + info.ReleaseDate;
        ChangelogText.Text = string.IsNullOrWhiteSpace(info.Changelog) ? "（无更新日志）" : info.Changelog;

        if (AppEnvironment.IsPackaged)
        {
            // 商店版不自己下载安装包，按钮直接指向商店详情页
            DownloadButton.Content = "去 Microsoft Store 更新";
            DownloadButton.Tag = null;
            DownloadButton.IsEnabled = true;
        }
        else
        {
            DownloadButton.Content = "下载更新";
            DownloadButton.Tag = info.DownloadUrl;
            DownloadButton.IsEnabled = !string.IsNullOrWhiteSpace(info.DownloadUrl);
        }
    }

    private async void Download_Click(object sender, RoutedEventArgs e)
    {
        if (_downloading) return;

        // 商店版：这一步改成打开商店（不自己下载安装）
        if (AppEnvironment.IsPackaged)
        {
            await AppEnvironment.OpenStorePageAsync();
            return;
        }

        // 下载完成后再次点击 = 打开已保存的安装包
        if (_openMode)
        {
            var path = DownloadButton.Tag as string;
            if (!string.IsNullOrWhiteSpace(path))
            {
                try
                {
                    var file = await StorageFile.GetFileFromPathAsync(path);
                    await Windows.System.Launcher.LaunchFileAsync(file);
                }
                catch (Exception ex) { App.Log("打开安装包失败: " + ex.Message); }
            }
            return;
        }

        var url = DownloadButton.Tag as string;
        if (!string.IsNullOrWhiteSpace(url))
            await StartDownloadAsync(url);
    }

    private async Task StartDownloadAsync(string url)
    {
        if (!OnlineGate.Allowed)
        {
            ProgressText.Text = OnlineGate.BlockedMessage;
            return;
        }
        _downloading = true;
        CheckButton.IsEnabled = false;
        DownloadButton.IsEnabled = false;
        ProgressPanel.Visibility = Visibility.Visible;
        DownloadProgress.Value = 0;
        ProgressText.Text = "准备下载…";

        _cts = new CancellationTokenSource();
        Stream? fs = null;
        try
        {
            // 推断本地文件名（保留服务器扩展名，默认 .exe）
            var uri = new Uri(url);
            var ext = Path.GetExtension(uri.AbsolutePath);
            var fileName = "iMag_update" + (string.IsNullOrWhiteSpace(ext) ? ".exe" : ext);
            var folder = ApplicationData.Current.LocalFolder;
            var file = await folder.CreateFileAsync(fileName, CreationCollisionOption.ReplaceExisting);
            var path = file.Path;

            using var response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, _cts.Token);
            response.EnsureSuccessStatusCode();
            var total = response.Content.Headers.ContentLength ?? -1L;

            DownloadProgress.IsIndeterminate = total <= 0;

            using var stream = await response.Content.ReadAsStreamAsync(_cts.Token);
            fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);

            var buffer = new byte[81920];
            long received = 0;
            long lastReceived = 0;
            double lastElapsed = 0;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            int read;
            while ((read = await stream.ReadAsync(new Memory<byte>(buffer), _cts.Token)) > 0)
            {
                await fs.WriteAsync(new Memory<byte>(buffer, 0, read), _cts.Token);
                received += read;

                var elapsed = sw.Elapsed.TotalSeconds;
                if (elapsed - lastElapsed >= 0.5)
                {
                    var dt = elapsed - lastElapsed;
                    var speed = dt > 0 ? (received - lastReceived) / dt : 0;
                    lastReceived = received;
                    lastElapsed = elapsed;
                    UpdateProgress(received, total, speed);
                }
            }
            fs.Flush();
            fs.Dispose();
            fs = null;
            sw.Stop();
            UpdateProgress(received, total, 0);

            ProgressText.Text = "下载完成：" + FormatBytes(received) + "，已保存到本地。";
            StatusText.Text = "下载完成，点击\"打开安装包\"运行更新程序。";
            DownloadButton.Content = "打开安装包";
            DownloadButton.Tag = path;
            DownloadButton.IsEnabled = true;
            _openMode = true;
        }
        catch (OperationCanceledException)
        {
            ProgressText.Text = "已取消下载。";
        }
        catch (Exception ex)
        {
            App.Log("下载更新失败: " + ex.Message);
            ProgressText.Text = "下载失败，请稍后重试。";
        }
        finally
        {
            fs?.Dispose();
            _downloading = false;
            CheckButton.IsEnabled = true;
            _cts?.Dispose();
            _cts = null;
        }
    }

    private void UpdateProgress(long received, long total, double speed)
    {
        if (total > 0)
        {
            DownloadProgress.IsIndeterminate = false;
            DownloadProgress.Value = Math.Min(100.0, (double)received / total * 100);
            var eta = speed > 0 ? (total - received) / speed : 0;
            ProgressText.Text =
                $"{FormatBytes(received)} / {FormatBytes(total)}  ({DownloadProgress.Value:F0}%)  " +
                $"↓ {FormatBytes((long)speed)}/s  剩余 {FormatTime(eta)}";
        }
        else
        {
            DownloadProgress.IsIndeterminate = true;
            ProgressText.Text = L.F("SettingsUpdate.F.f645f9b6", "{0}  已下载  ↓ {1}/s", "", FormatBytes(received), FormatBytes((long)speed));
        }
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return bytes + " B";
        double v = bytes;
        string[] units = { "KB", "MB", "GB", "TB" };
        int i = -1;
        do { v /= 1024; i++; } while (v >= 1024 && i < units.Length - 1);
        return v.ToString("F2") + " " + units[i];
    }

    private static string FormatTime(double seconds)
    {
        if (seconds <= 0 || double.IsInfinity(seconds) || double.IsNaN(seconds)) return "—";
        var ts = TimeSpan.FromSeconds(seconds);
        if (ts.TotalHours >= 1) return $"{(int)ts.TotalHours}:{ts.Minutes:D2}:{ts.Seconds:D2}";
        return $"{ts.Minutes:D2}:{ts.Seconds:D2}";
    }
}
