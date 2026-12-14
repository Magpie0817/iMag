using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using iMag.Helpers;
using iMag.Services;

namespace iMag.Pages;

/// <summary>
/// 小工具：读屏锁版本（照搬 32 位降级工具 bat 的「屏幕锁读取 iOS 版本」）。
///
/// 通过 SSH 读系统分区的 SystemVersion.plist：ramdisk 里先把 /dev/disk0s1s1 挂到 /mnt1，
/// 正常越狱系统直接读 /。没有 SSH 连接时提示先去 SSH ramdisk 工具引导。
/// </summary>
public sealed partial class LockVersionToolPage : Page, IMultiTaskHosted
{
    private const string NoSshHint =
        "未建立 SSH 连接。请先在「SSH ramdisk」工具里引导设备并连上 SSH，再回来读取。";

    private CancellationTokenSource _cts = new();
    private string? _udid;
    private bool _busy;

    public bool IsMultiTaskHosted { get; set; }

    public LockVersionToolPage()
    {
        this.InitializeComponent();
        this.Loaded += (_, _) => AnimationHelper.FadeIn(this, AppSettings.Instance.ReduceEffects);
        this.Unloaded += (_, _) => { try { _cts.Cancel(); } catch { } };
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (_cts.IsCancellationRequested) _cts = new CancellationTokenSource();
        _udid = e.Parameter as string ?? App.SelectedDeviceUdid;
        _ = ReadAsync();
    }

    private void Refresh_Click(object sender, RoutedEventArgs e) => _ = ReadAsync();

    private async Task ReadAsync()
    {
        if (_busy) return;
        _busy = true;
        RefreshBtn.IsEnabled = false;
        Bar.Visibility = Visibility.Visible;
        ResultText.Text = "";
        StatusText.Text = "正在检测设备…";

        try
        {
            // 32 位机型门禁：非 32 位设备直接显示「尚不支持此设备」
            bool? support = await Task.Run(() => LegacyDeviceGate.TryResolve(_udid));
            if (support == false)
            {
                StatusText.Text = LegacyDeviceGate.UnsupportedText;
                return;
            }

            if (!await SshSessions.EnsureAsync(_udid, _cts.Token))
            {
                StatusText.Text = NoSshHint;
                return;
            }

            // 型号读不到（典型是 ramdisk 里）：用内核架构兜底
            if (support == null)
            {
                var arm64 = await LegacyDeviceGate.ProbeArm64ViaSshAsync(_cts.Token);
                if (arm64 == true)
                {
                    StatusText.Text = LegacyDeviceGate.UnsupportedText;
                    return;
                }
            }

            StatusText.Text = "正在读取系统版本…";
            string script = SshToolOps.BuildReadVersionScript();
            var (run, stdout, stderr, detail) = await Task.Run(() =>
            {
                bool r = SshSessions.TryRun(script, TimeSpan.FromSeconds(30),
                    out var o, out var er, out var d);
                return (r, o, er, d);
            });

            DiagTracer.Trace("LockVer",
                $"run={run} detail={detail} len={(stdout ?? "").Length} err={(stderr ?? "").Length}");

            if (!run)
            {
                StatusText.Text = "读取失败，SSH 连接可能已断开。";
                return;
            }

            string o2 = stdout ?? "";
            if (o2.Contains("ERR:NO_ROOT", StringComparison.Ordinal))
            {
                StatusText.Text = "没能挂载系统分区，读取未执行。";
                return;
            }

            var dict = PlistXml.ParseDict(o2);
            string? ver = dict?.S("ProductVersion");
            string? build = dict?.S("ProductBuildVersion");
            if (string.IsNullOrWhiteSpace(ver))
            {
                StatusText.Text = "没有读到系统版本。";
                return;
            }

            ResultText.Text = string.IsNullOrWhiteSpace(build)
                ? $"iOS {ver}"
                : $"iOS {ver}（{build}）";
            StatusText.Text = "读取完成";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            DiagTracer.Trace("LockVer", "读取异常: " + ex.Message);
            StatusText.Text = "读取失败。";
        }
        finally
        {
            _busy = false;
            RefreshBtn.IsEnabled = true;
            Bar.Visibility = Visibility.Collapsed;
        }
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
