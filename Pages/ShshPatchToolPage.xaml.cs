using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using Windows.Storage.Pickers;
using iMag.Services;

namespace iMag.Pages;

/// <summary>
/// 小工具：修补爱思 SHSH（纯本地，任意时候可用）。
/// 删掉 BasebandFirmware 键并转成标准 XML plist，结果另存为「原名_已修补.shsh」。
/// </summary>
public sealed partial class ShshPatchToolPage : Page, IMultiTaskHosted
{
    private readonly CancellationTokenSource _cts = new();
    private bool _busy;
    private string? _lastOutputPath;

    public bool IsMultiTaskHosted { get; set; }

    public ShshPatchToolPage()
    {
        this.InitializeComponent();
        this.Loaded += (_, _) => Helpers.AnimationHelper.FadeIn(this, AppSettings.Instance.ReduceEffects);
        this.Unloaded += (_, _) => { try { _cts.Cancel(); } catch { } };
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (string.IsNullOrEmpty(StatusText.Text)) StatusText.Text = "选择一个 .shsh 文件";
    }

    private async void Pick_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        try
        {
            var picker = new FileOpenPicker();
            var win = App.MainWindow;
            if (win != null)
                WinRT.Interop.InitializeWithWindow.Initialize(picker,
                    WinRT.Interop.WindowNative.GetWindowHandle(win));
            picker.FileTypeFilter.Add(".shsh");
            picker.FileTypeFilter.Add(".shsh2");
            picker.FileTypeFilter.Add("*");
            picker.SuggestedStartLocation = PickerLocationId.Downloads;

            var file = await picker.PickSingleFileAsync();
            if (file == null) return;
            await RunAsync(file.Path);
        }
        catch (Exception ex)
        {
            DiagTracer.Trace("Shsh", "选择文件失败: " + ex.Message);
            StatusText.Text = "打开文件选择器失败";
        }
    }

    private async Task RunAsync(string path)
    {
        _busy = true;
        PickBtn.IsEnabled = false;
        OpenFolderBtn.Visibility = Visibility.Collapsed;
        OpenFolderBtn.IsEnabled = false;
        ResultPanel.Visibility = Visibility.Collapsed;
        _lastOutputPath = null;
        StatusText.Text = "正在修补…";

        try
        {
            var r = await Task.Run(() => ShshPatcher.Patch(path));

            // 缺 APTicket：离线修不了；连着 32 位设备时用 tsschecker 在线补票再合并
            if (r.NeedTicket)
            {
                StatusText.Text = "缺少 APTicket，正在尝试补票…";
                var dev = await ResolveDeviceAsync();
                if (dev == null)
                {
                    r.Message = "SHSH 缺少 APTicket，连接 32 位设备后可补票";
                }
                else
                {
                    var t = await TssTicketRepair.FetchAsync(dev.Value.ProductType, dev.Value.Ecid, _cts.Token);
                    if (t.Ok)
                    {
                        r = await Task.Run(() => ShshPatcher.Patch(path, t.Suffix));
                        if (r.Ok) r.Message = "修补完成（已在线补票）";
                        else if (r.NeedTicket) r.Message = "SHSH 缺少 APTicket，补票后仍不完整";
                        else r.Message = "修补失败";
                    }
                    else
                    {
                        DiagTracer.Trace("Shsh", "在线补票失败: " + t.Message);
                        r.Message = "SHSH 缺少 APTicket，在线补票失败";
                    }
                }
            }

            StatusText.Text = Path.GetFileName(path);
            ResultTitle.Text = r.Message;

            var sb = new StringBuilder();
            sb.Append("格式：").Append(r.Binary ? "二进制 plist（已转 XML）" : "XML plist");
            sb.Append('\n').Append("BasebandFirmware：").Append(r.RemovedBaseband ? "已删除" : "无");
            sb.Append('\n').Append("APTicket：").Append(
                r.HasTicket ? (r.TicketFilled ? "已补齐（在线补票）" : "存在") : "缺失");
            if (!string.IsNullOrEmpty(r.OutputPath))
                sb.Append('\n').Append("保存为：").Append(Path.GetFileName(r.OutputPath));
            ResultDetail.Text = sb.ToString();
            ResultPanel.Visibility = Visibility.Visible;

            if (!string.IsNullOrEmpty(r.OutputPath))
            {
                _lastOutputPath = r.OutputPath;
                OpenFolderBtn.IsEnabled = true;
                OpenFolderBtn.Visibility = Visibility.Visible;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            DiagTracer.Trace("Shsh", "修补异常: " + ex);
            StatusText.Text = "修补失败";
        }
        finally
        {
            _busy = false;
            PickBtn.IsEnabled = true;
        }
    }

    /// <summary>取当前连接的 32 位设备的机型与 ECID（十进制）；不满足返回 null。</summary>
    private static async Task<(string ProductType, long Ecid)?> ResolveDeviceAsync()
    {
        string? udid = App.SelectedDeviceUdid;
        if (string.IsNullOrWhiteSpace(udid)) return null;
        try
        {
            var d = await Task.Run(() => new LibiMobileDeviceService().GetDeviceDetails(udid!, allowPair: false));
            if (d == null) return null;
            string? pt = d.ProductType;
            long? ecid = d.EcidDecimal;
            if (string.IsNullOrWhiteSpace(pt) || ecid is null || ecid.Value <= 0) return null;
            if (!DeviceModelMap.IsLegacy32Bit(pt)) return null;
            return (pt!, ecid.Value);
        }
        catch
        {
            return null;
        }
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (string.IsNullOrEmpty(_lastOutputPath) || !File.Exists(_lastOutputPath)) return;
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe",
                $"/select,\"{_lastOutputPath}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            DiagTracer.Trace("Shsh", "打开目录失败: " + ex.Message);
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
