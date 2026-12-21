using System;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using iMag.Services;

namespace iMag.Pages;

/// <summary>
/// 原生系统检测：正常模式记录 iOS 版本 → 让设备进入恢复模式 → 本地读取 iBoot → 向服务器查询对应 iOS 范围校验。
/// 检测结果由 NativeOsCheckService 交给主窗口在恢复模式页弹出；本页只负责发起和展示最近结果。
/// </summary>
public sealed partial class NativeOsCheckPage : Page, IMultiTaskHosted
{
    private readonly LibiMobileDeviceService _service = new();
    private string? _udid;
    private DeviceDetails? _details;
    private bool _busy;
    private bool _loaded;

    public bool IsMultiTaskHosted { get; set; }

    public NativeOsCheckPage()
    {
        this.InitializeComponent();
        this.Loaded += OnLoaded;
        this.Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _loaded = true;
        NativeOsCheckService.Completed -= OnCheckCompleted;
        NativeOsCheckService.Completed += OnCheckCompleted;
        ApplyServiceState();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _loaded = false;
        NativeOsCheckService.Completed -= OnCheckCompleted;
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _udid = e.Parameter as string;
        if (string.IsNullOrWhiteSpace(_udid)) _udid = App.SelectedDeviceUdid;
        _ = LoadAsync();
    }

    private void OnCheckCompleted(NativeOsCheckResult result)
    {
        if (!_loaded) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            try
            {
                StatusText.Text = "检测完成。";
                ApplyServiceState();
            }
            catch { }
        });
    }

    private void ApplyServiceState()
    {
        try
        {
            bool pending = NativeOsCheckService.IsPending;
            CancelBtn.Visibility = pending && !_busy ? Visibility.Visible : Visibility.Collapsed;
            if (pending && !_busy)
                StatusText.Text = "检测进行中：等待设备进入恢复模式并读取本地 iBoot…";

            var result = NativeOsCheckService.LastResult;
            if (result != null)
            {
                ResultTitle.Text = result.Verdict;
                ResultMessage.Text = result.Message;
                ResultRange.Text = string.IsNullOrWhiteSpace(result.IosRange)
                    ? ""
                    : "服务器匹配的 iOS 版本范围：" + result.IosRange;
                ResultRange.Visibility = string.IsNullOrWhiteSpace(ResultRange.Text)
                    ? Visibility.Collapsed : Visibility.Visible;
                ResultDetail.Text = (result.Detail ?? "").Trim();
                ResultDetail.Visibility = string.IsNullOrWhiteSpace(ResultDetail.Text)
                    ? Visibility.Collapsed : Visibility.Visible;
                ResultPanel.Visibility = Visibility.Visible;
            }
            else
            {
                ResultPanel.Visibility = Visibility.Collapsed;
            }

            StartBtn.IsEnabled = !_busy && !pending && CanStart();
            RefreshBtn.IsEnabled = !_busy;
        }
        catch { }
    }

    private bool CanStart()
    {
        return _details != null &&
               _details.Trust.Trusted &&
               !string.IsNullOrWhiteSpace(_details.ProductVersion) &&
               !string.IsNullOrWhiteSpace(_details.Ecid);
    }

    private async Task LoadAsync()
    {
        if (_busy) return;
        if (string.IsNullOrWhiteSpace(_udid))
        {
            _details = null;
            DeviceText.Text = "未选择正常模式设备。请先连接并选中一台已信任的设备。";
            IosText.Text = "";
            BuildText.Text = "";
            EcidText.Text = "";
            ApplyServiceState();
            return;
        }

        _details = null;
        DeviceText.Text = "正在读取正常模式设备信息…";
        IosText.Text = "正常模式 iOS 版本：—";
        BuildText.Text = "构建号：—";
        EcidText.Text = "ECID：—";
        ApplyServiceState();

        try
        {
            var d = await Task.Run(() =>
            {
                try { return _service.GetDeviceDetails(_udid!, true, null, fastTrust: true); }
                catch { return null; }
            });
            if (d == null)
            {
                DeviceText.Text = "读取失败：设备可能未信任、已断开，或当前不在正常模式。";
                ApplyServiceState();
                return;
            }

            _details = d;
            var name = d.DeviceName ?? d.MarketingName ?? d.ProductType ?? "iOS 设备";
            DeviceText.Text = name + (string.IsNullOrWhiteSpace(d.ProductType) ? "" : "（" + d.ProductType + "）");
            IosText.Text = "正常模式 iOS 版本：" + (string.IsNullOrWhiteSpace(d.ProductVersion) ? "—" : d.ProductVersion);
            BuildText.Text = "构建号：" + (string.IsNullOrWhiteSpace(d.BuildVersion) ? "—" : d.BuildVersion);
            EcidText.Text = "ECID：" + (string.IsNullOrWhiteSpace(d.Ecid) ? "—" : d.Ecid);
            if (!d.Trust.Trusted)
            {
                DeviceText.Text = "设备尚未信任电脑，请先完成信任后再检测。";
                _details = null;
            }
            ApplyServiceState();
        }
        catch (Exception ex)
        {
            _details = null;
            DeviceText.Text = "读取失败：" + ex.Message;
            ApplyServiceState();
        }
    }

    private void Refresh_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || NativeOsCheckService.IsPending) return;
        _udid = App.SelectedDeviceUdid ?? _udid;
        _ = LoadAsync();
    }

    private async void Start_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || NativeOsCheckService.IsPending) return;
        if (_details == null || !_details.Trust.Trusted ||
            string.IsNullOrWhiteSpace(_details.ProductVersion) ||
            string.IsNullOrWhiteSpace(_details.Ecid) ||
            string.IsNullOrWhiteSpace(_udid))
        {
            StatusText.Text = "当前没有可用于检测的正常模式设备。";
            return;
        }

        var name = _details.DeviceName ?? _details.MarketingName ?? _details.ProductType ?? "当前设备";
        var confirm = new AppDialogContent
        {
            RequestedTheme = Helpers.ThemeHelper.DialogTheme(),
            Title = "开始原生系统检测",
            Content = $"将检测 {name}（iOS {_details.ProductVersion}）。\n\n" +
                      "检测会先记录正常模式下的 iOS 版本，然后让设备重启进入恢复模式并读取本地 iBoot，不会清除数据。\n" +
                      "设备会停留在恢复模式，检测完成后需要你手动退出恢复模式。\n\n继续吗？",
            PrimaryButtonText = "开始检测",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = this.XamlRoot
        };

        ContentDialogResult choice;
        try { choice = await confirm.ShowAsync(); }
        catch { return; }
        if (choice != ContentDialogResult.Primary) return;

        var (started, startMessage) = NativeOsCheckService.Begin(
            _udid,
            _details.Ecid,
            name,
            _details.ProductType,
            _details.ProductVersion,
            _details.BuildVersion);
        if (!started)
        {
            StatusText.Text = startMessage;
            return;
        }
        ResultPanel.Visibility = Visibility.Collapsed;

        _busy = true;
        StartBtn.IsEnabled = false;
        RefreshBtn.IsEnabled = false;
        CancelBtn.Visibility = Visibility.Collapsed;
        StatusText.Text = "正在发送进入恢复模式指令…";

        bool sent = false;
        string output = "";
        try
        {
            (sent, output) = await Task.Run(() => RestoreService.EnterRecoveryMode(_udid));
        }
        catch (Exception ex)
        {
            output = ex.Message;
        }
        finally
        {
            _busy = false;
        }

        if (!sent)
        {
            NativeOsCheckService.CancelPending();
            StatusText.Text = "进入恢复模式失败：" + output;
            ApplyServiceState();
            return;
        }

        _details = null;   // 设备即将离开正常模式；正常返回后需重新读取才能再次检测
        StatusText.Text = "已发送指令。设备正在进入恢复模式，读取本地 iBoot 后会自动显示检测结果。";
        ApplyServiceState();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        NativeOsCheckService.CancelPending();
        StatusText.Text = "已取消等待检测结果。";
        ApplyServiceState();
    }
}
