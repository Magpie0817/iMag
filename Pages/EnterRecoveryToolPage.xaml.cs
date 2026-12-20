using System;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using iMag.Services;

namespace iMag.Pages;

/// <summary>
/// 小工具：把已连接的设备重启到恢复模式（应用内 libimobiledevice，不再带独立 exe）。
/// 不清数据；之后可以刷机，或在恢复模式页退出恢复模式。
/// </summary>
public sealed partial class EnterRecoveryToolPage : Page, IMultiTaskHosted
{
    private readonly LibiMobileDeviceService _service = new();
    private string? _udid;
    private DeviceDetails? _details;
    private bool _busy;

    /// <summary>是否由多任务页承载。</summary>
    public bool IsMultiTaskHosted { get; set; }

    public EnterRecoveryToolPage()
    {
        this.InitializeComponent();
        this.Loaded += (_, _) => Helpers.AnimationHelper.FadeIn(this, AppSettings.Instance.ReduceEffects);
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _udid = e.Parameter as string;
        if (string.IsNullOrWhiteSpace(_udid)) _udid = App.SelectedDeviceUdid;
        _ = LoadAsync();
    }

    private async Task LoadAsync()
    {
        if (string.IsNullOrWhiteSpace(_udid))
        {
            DeviceText.Text = "未选择设备";
            SubText.Text = "请先连接 iPhone / iPad，并在边栏选中设备信息页。";
            EnterBtn.IsEnabled = false;
            return;
        }

        DeviceText.Text = "正在读取设备信息…";
        SubText.Text = "";
        EnterBtn.IsEnabled = false;

        try
        {
            var d = await Task.Run(() =>
            {
                try { return _service.GetDeviceDetails(_udid!); }
                catch { return null; }
            });
            _details = d;

            if (d == null)
            {
                DeviceText.Text = "读取失败";
                SubText.Text = "设备可能未信任或已断开，请重新连接后再试。";
                return;
            }

            DeviceText.Text = d.DeviceName ?? d.MarketingName ?? d.ProductType ?? "iOS 设备";
            SubText.Text = $"{d.MarketingName ?? d.ProductType ?? "—"}，iOS {d.ProductVersion ?? "—"}，{d.Udid}";
            EnterBtn.IsEnabled = true;
        }
        catch (Exception ex)
        {
            DeviceText.Text = "读取失败：" + ex.Message;
        }
    }

    private void Refresh_Click(object sender, RoutedEventArgs e)
    {
        _udid = App.SelectedDeviceUdid;
        _ = LoadAsync();
    }

    private async void Enter_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        if (string.IsNullOrWhiteSpace(_udid)) return;

        var name = _details?.DeviceName ?? _details?.MarketingName ?? "当前设备";
        var confirm = new AppDialogContent
        {
            RequestedTheme = global::iMag.Helpers.ThemeHelper.DialogTheme(),
            Title = L.T("EnterRecoveryTool.Title.d5ae6313", "进入恢复模式"),
            Content = L.F("EnterRecoveryTool.F.f4478d28", "确定要把 {0} 重启到恢复模式吗？\n\n", "", name)
                    + "· 不会清除数据\n"
                    + "· 设备会先断开，然后屏幕显示数据线图标\n"
                    + "· 之后可以重刷固件，或点\"退出恢复模式\"正常开机",
            PrimaryButtonText = L.T("EnterRecoveryTool.Title.d5ae6313", "进入恢复模式"),
            CloseButtonText = L.T("ActivationDialog.CloseButtonText.002b540a", "取消"),
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = this.XamlRoot
        };
        if (await SafeShowAsync(confirm) != ContentDialogResult.Primary) return;

        _busy = true;
        EnterBtn.IsEnabled = false;
        StatusText.Text = "正在发送指令…";

        try
        {
            var (ok, output) = await Task.Run(() => RestoreService.EnterRecoveryMode(_udid));

            StatusText.Text = ok
                ? "指令已发送。设备将在几秒内断开并进入恢复模式，请稍候。\n\n" + output
                : "进入恢复模式失败：\n" + output;
        }
        catch (Exception ex)
        {
            StatusText.Text = "进入恢复模式失败：" + ex.Message;
        }
        finally
        {
            _busy = false;
            EnterBtn.IsEnabled = true;
        }
    }

    private async Task<ContentDialogResult> SafeShowAsync(ContentDialog dialog)
    {
        try { return await dialog.ShowAsync(); }
        catch { return ContentDialogResult.None; }
    }
}
