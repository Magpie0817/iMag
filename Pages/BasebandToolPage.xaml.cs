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
/// 小工具：屏蔽 / 还原基带（Baseband ⇄ Baseband2）。
///
/// 只在设备已建立 SSH 连接时可用：越狱 OpenSSH（usbmuxd 直连），
/// 或 SSH ramdisk 工具留下的 iproxy 通道；没有连接时提示先去 SSH ramdisk 工具。
/// ramdisk 里系统分区挂在 /mnt1，正常系统直接在 /，脚本里自动判断。
/// </summary>
public sealed partial class BasebandToolPage : Page, IMultiTaskHosted
{
    private const string NoSshHint =
        "未建立 SSH 连接。请先在「SSH ramdisk」工具里引导设备并连上 SSH，或连接已越狱并开启 OpenSSH 的设备后再试。";

    private CancellationTokenSource _cts = new();
    private string? _udid;
    private bool _busy;
    private bool _connected;
    private bool _unsupported;

    public bool IsMultiTaskHosted { get; set; }

    public BasebandToolPage()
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
        _ = RefreshAsync();
    }

    private void UpdateButtons()
    {
        bool on = _connected && !_busy && !_unsupported;
        MaskBtn.IsEnabled = on;
        RestoreBtn.IsEnabled = on;
        RebootBtn.IsEnabled = on;
        RefreshBtn.IsEnabled = !_busy;
    }

    private async Task RefreshAsync()
    {
        if (_busy) return;
        _busy = true;
        _connected = false;
        _unsupported = false;
        Bar.Visibility = Visibility.Visible;
        StatusText.Text = "正在检测设备…";
        UpdateButtons();

        try
        {
            // 32 位机型门禁：非 32 位设备直接显示「尚不支持此设备」
            bool? support = await Task.Run(() => LegacyDeviceGate.TryResolve(_udid));
            if (support == false)
            {
                _unsupported = true;
                StatusText.Text = LegacyDeviceGate.UnsupportedText;
                return;
            }

            _connected = await SshSessions.EnsureAsync(_udid, _cts.Token);
            if (!_connected)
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
                    _unsupported = true;
                    _connected = false;
                    StatusText.Text = LegacyDeviceGate.UnsupportedText;
                    return;
                }
            }

            var s = SshSessions.Current;
            StatusText.Text = s?.IsRamdisk == true
                ? "SSH 已连接（ramdisk 通道）"
                : "SSH 已连接（OpenSSH）";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            DiagTracer.Trace("Baseband", "检测 SSH 失败: " + ex.Message);
            StatusText.Text = "检测 SSH 连接失败。";
        }
        finally
        {
            _busy = false;
            Bar.Visibility = Visibility.Collapsed;
            UpdateButtons();
        }
    }

    private async Task<bool> ConfirmAsync(string title, string content)
    {
        try
        {
            var dialog = new AppDialogContent
            {
                XamlRoot = this.XamlRoot,
                Title = title,
                Content = content,
                PrimaryButtonText = "继续",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close,
            };
            return await dialog.ShowAsync() == ContentDialogResult.Primary;
        }
        catch
        {
            return false;
        }
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await RefreshAsync();

    private async void Mask_Click(object sender, RoutedEventArgs e)
    {
        if (!await ConfirmAsync("屏蔽基带", "屏蔽后基带固件目录改名为 Baseband2，重启设备后生效。继续吗？")) return;
        await RunOpAsync(mask: true);
    }

    private async void Restore_Click(object sender, RoutedEventArgs e)
    {
        if (!await ConfirmAsync("还原基带", "把 Baseband2 改回 Baseband，重启设备后生效。继续吗？")) return;
        await RunOpAsync(mask: false);
    }

    private async Task RunOpAsync(bool mask)
    {
        if (_busy) return;
        _busy = true;
        Bar.Visibility = Visibility.Visible;
        StatusText.Text = mask ? "正在屏蔽基带…" : "正在还原基带…";
        UpdateButtons();

        try
        {
            if (!await SshSessions.EnsureAsync(_udid, _cts.Token))
            {
                _connected = false;
                StatusText.Text = NoSshHint;
                return;
            }

            string script = SshToolOps.BuildBasebandScript(mask);
            var (run, stdout, stderr, detail) = await Task.Run(() =>
            {
                bool r = SshSessions.TryRun(script, TimeSpan.FromSeconds(40),
                    out var o, out var er, out var d);
                return (r, o, er, d);
            });

            DiagTracer.Trace("Baseband", $"mask={mask} run={run} detail={detail} out={stdout} err={stderr}");

            if (!run)
            {
                StatusText.Text = "执行失败，SSH 连接可能已断开。";
                _connected = false;
                return;
            }

            string o2 = stdout ?? "";
            if (o2.Contains("ERR:NO_ROOT", StringComparison.Ordinal))
                StatusText.Text = "没能挂载系统分区，操作未执行。";
            else if (o2.Contains("ERR:NOT_FOUND", StringComparison.Ordinal))
                StatusText.Text = "没有找到基带固件目录。";
            else if (o2.Contains("ERR:MOVE", StringComparison.Ordinal))
                StatusText.Text = "移动目录失败，操作未完成。";
            else if (o2.Contains("ALREADY_MASKED", StringComparison.Ordinal))
                StatusText.Text = "当前已经是屏蔽状态。";
            else if (o2.Contains("ALREADY_RESTORED", StringComparison.Ordinal))
                StatusText.Text = "当前已经是正常状态。";
            else if (o2.Contains("MASKED:", StringComparison.Ordinal))
                StatusText.Text = "基带已屏蔽，重启设备后生效。";
            else if (o2.Contains("RESTORED:", StringComparison.Ordinal))
                StatusText.Text = "基带已还原，重启设备后生效。";
            else
                StatusText.Text = "操作完成。";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            DiagTracer.Trace("Baseband", "操作异常: " + ex.Message);
            StatusText.Text = "操作失败。";
        }
        finally
        {
            _busy = false;
            Bar.Visibility = Visibility.Collapsed;
            UpdateButtons();
        }
    }

    private async void Reboot_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        if (!await ConfirmAsync("重启设备", "设备会退出 ramdisk 并回到正常系统。继续吗？")) return;

        _busy = true;
        Bar.Visibility = Visibility.Visible;
        StatusText.Text = "正在重启设备…";
        UpdateButtons();

        try
        {
            if (!await SshSessions.EnsureAsync(_udid, _cts.Token))
            {
                _connected = false;
                StatusText.Text = NoSshHint;
                return;
            }

            string script = SshToolOps.BuildRebootScript();
            await Task.Run(() => SshSessions.TryRun(script, TimeSpan.FromSeconds(10),
                out _, out _, out _));

            SshSessions.Clear();   // 设备重启后原通道失效
            _connected = false;
            StatusText.Text = "重启指令已发送，设备会回到正常系统。";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            DiagTracer.Trace("Baseband", "重启异常: " + ex.Message);
            StatusText.Text = "重启指令没有发出去。";
        }
        finally
        {
            _busy = false;
            Bar.Visibility = Visibility.Collapsed;
            UpdateButtons();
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
