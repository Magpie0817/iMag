using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using iMag.Services;

namespace iMag.Pages;

/// <summary>
/// 独立工具：PwnDFU。
///
/// 只做一件事 —— 把设备从 DFU 送进 pwned DFU，供 SSH ramdisk 工具接着用。
/// 放行 A4（limera1n）与 A6/A6X（checkm8），其它机型明确提示「暂不支持」。
///
/// 注意（这里踩过坑）：
///   **不能用 LibiMobileDeviceService 去读设备机型** —— DFU 模式下设备不在 usbmux 里，
///   那样查必然拿不到，界面就会表现为「找不到 DFU 模式的设备」。
///   DFU 下唯一可靠的来源是 irecovery：CPID / ECID / 是否已 pwned / 驱动是否就绪。
///
///   机型对 pwn 本身其实无所谓：A4 全系都走 limera1n，而 Limera1n.Run 不接收机型参数，
///   所以只要有 CPID 就够判断能不能做，标识只是用来走 DevicePwn 的分支。
/// </summary>
public sealed partial class PwnDfuToolPage : Page, IMultiTaskHosted
{
    /// <summary>
    /// A4 的 CPID。irecovery 输出的是不带 0x 的纯十六进制（"8930"），
    /// 所以这里只存数字部分，比较前统一去掉 0x 前缀再比。
    ///   S5L8920 / S5L8922 / S5L8930 都是 A4 世代，limera1n 通吃。
    /// </summary>
    private static readonly string[] A4Cpids = { "8920", "8922", "8930" };

    /// <summary>A6 / A6X：走原生 checkm8（imagpwn.exe + imagxhci 驱动）。</summary>
    private static readonly string[] A6Cpids = { "8950", "8955" };

    /// <summary>CPID → 平台，用于界面显示（不认识的显示原始值）。</summary>
    private static readonly System.Collections.Generic.Dictionary<string, string> CpidNames = new()
    {
        ["8920"] = "A4 · S5L8920",
        ["8922"] = "A4 · S5L8922",
        ["8930"] = "A4 · S5L8930",
        ["8950"] = "A6 · S5L8950",
        ["8955"] = "A6X · S5L8955",
        ["8960"] = "A7 · S5L8960",
        ["8965"] = "A7 · S5L8965",
        ["7000"] = "A8 · T7000",
        ["7001"] = "A8X · T7001",
        ["8000"] = "A9 · S8000",
        ["8010"] = "A10 · T8010",
        ["8015"] = "A11 · T8015",
    };

    private static string NormalizeCpid(string raw)
        => (raw ?? string.Empty).Trim()
            .Replace("0x", string.Empty, StringComparison.OrdinalIgnoreCase)
            .ToLowerInvariant();

    /// <summary>借用的 A4 标识：只用于让 DevicePwn 走 limera1n 分支，limera1n 本身与机型无关。</summary>
    private const string GenericA4 = "iPhone3,1";

    private readonly CancellationTokenSource _cts = new();
    private bool _busy;
    private string _cpid = "";
    private string _platformName = "";
    private bool _isA6;
    private string _identifier = GenericA4;

    public bool IsMultiTaskHosted { get; set; }

    public PwnDfuToolPage()
    {
        this.InitializeComponent();
        this.Loaded += (_, _) => Helpers.AnimationHelper.FadeIn(this, AppSettings.Instance.ReduceEffects);
        this.Unloaded += (_, _) => { try { _cts.Cancel(); } catch { } };
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _ = RefreshAsync();
    }

    private async Task RefreshAsync()
    {
        PwnBtn.IsEnabled = false;
        DeviceText.Text = "正在检测 DFU 设备…";
        SubText.Text = "";
        StatusText.Text = "";

        RamdiskBoot.State st;
        try
        {
            st = await RamdiskBoot.QueryAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            DeviceText.Text = "检测失败";
            SubText.Text = "读取不到 USB 设备，请确认数据线连接正常。";
            DiagTracer.Trace("PwnDfu", "查询失败: " + ex.Message);
            return;
        }

        if (!st.Present)
        {
            DeviceText.Text = "未检测到 DFU 模式下的设备";
            SubText.Text = "把设备连上电脑，按住电源键 3 秒，再同时按住 Home 键 10 秒，松开电源键后继续按住 Home 键 15 秒。";
            return;
        }

        var bits = new System.Collections.Generic.List<string>();
        if (st.Mode.Length > 0) bits.Add(st.Mode);
        if (st.Cpid.Length > 0) bits.Add("CPID " + st.Cpid);
        if (st.Ecid.Length > 0) bits.Add("ECID " + st.Ecid);
        bits.Add(st.Pwned ? "已 pwned" : "未 pwned");
        if (!st.DriverReady) bits.Add("驱动未就绪");
        DeviceText.Text = string.Join("，", bits);

        string cpid = NormalizeCpid(st.Cpid);
        _cpid = cpid;
        bool isA4 = Array.IndexOf(A4Cpids, cpid) >= 0;
        bool isA6 = Array.IndexOf(A6Cpids, cpid) >= 0;
        _isA6 = isA6;
        _identifier = isA6 ? (cpid == "8950" ? "iPhone5,1" : "iPhone5,3") : GenericA4;
        _platformName = CpidNames.TryGetValue(cpid, out var platform)
            ? platform
            : (cpid.Length > 0 ? "CPID " + st.Cpid : "CPID 未知");
        SubText.Text = _platformName;

        if (st.Pwned)
        {
            StatusText.Text = "设备已经在 pwned DFU，可以直接去 SSH ramdisk 工具里一键引导。";
            return;
        }

        if (!isA4 && !isA6)
        {
            StatusText.Text = $"该机型暂不支持 PwnDFU —— 当前支持 A4 与 A6 平台（CPID {st.Cpid}）。";
            return;
        }

        PwnBtn.IsEnabled = !_busy;
        StatusText.Text = "设备在普通 DFU 模式。点上面的按钮完成漏洞利用。";
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await RefreshAsync();

    private void GoRd_Click(object sender, RoutedEventArgs e)
    {
        try { Frame.Navigate(typeof(RamdiskToolPage)); }
        catch (Exception ex) { DiagTracer.Trace("PwnDfu", "跳转失败: " + ex.Message); }
    }

    private void Done_Click(object sender, RoutedEventArgs e)
    {
        SuccessPanel.Visibility = Visibility.Collapsed;
        NormalPanel.Visibility = Visibility.Visible;
        _ = RefreshAsync();
    }

    /// <summary>
    /// 替换驱动。只在驱动没就绪时安装 —— 已经能用还去装，只会触发设备重新枚举。
    /// 需要彻底重装（卸载全部再装）请走高级修复，避免误伤正在正常工作的环境。
    /// </summary>
    private async void Driver_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        using var operationLock = (App.MainWindow as MainWindow)?.BeginDeviceOperation();

        DriverBtn.IsEnabled = false;
        Bar.Visibility = Visibility.Visible;
        Bar.IsIndeterminate = true;
        StatusText.Text = "正在准备 USB 驱动，请在系统弹窗里允许管理员权限…";

        try
        {
            if (_isA6)
            {
                // A6 / A6X：装 imagxhci（接管整个 xHCI 控制器，装完通常要重启一次）。
                // 插件由 PluginManager 管理：内置包保证离线可用，联网时自动更新到服务器最新版；
                // 卸载后在这里重新下载。
                var chip = DevicePwn.ChipFor(_identifier) ?? "8950";
                var prog = new Progress<string>(p => StatusText.Text = p);

                var (ok, msg) = await PluginManager.EnsureImagXhciAsync(chip, prog, _cts.Token);
                if (!ok)
                {
                    StatusText.Text = msg;
                    return;
                }

                var r = await ImagXhciDriver.InstallAsync(prog, _cts.Token);
                StatusText.Text = r.Ok ? "驱动已就绪。" : r.Message;
            }
            else
            {
                // A4 → libusbK，其余 → WinUSB；CPID 来自上一次检测
                var kind = DfuDriver.KindFor(_cpid);
                var result = await DfuDriver.StartWatchAsync(kind, 10, _cts.Token);
                StatusText.Text = string.IsNullOrEmpty(result.Message)
                    ? "驱动已就绪。"
                    : result.Message;
            }
        }
        catch (Exception ex)
        {
            DiagTracer.Trace("PwnDfu", "装驱动失败: " + ex.Message);
            StatusText.Text = "装驱动失败。";
        }
        finally
        {
            Bar.IsIndeterminate = false;
            Bar.Visibility = Visibility.Collapsed;
            DriverBtn.IsEnabled = true;
            await RefreshAsync();
        }
    }

    private async void Pwn_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        // 漏洞利用会让设备故意断开重枚举：占住主窗口的操作锁，期间保留旧的 3 次 irecovery 容错。
        using var operationLock = (App.MainWindow as MainWindow)?.BeginDeviceOperation();

        _busy = true;
        PwnBtn.IsEnabled = false;

        // 运行中只留进度和状态，按钮与设备区先收起来，避免误触和刷屏
        DevicePanel.Visibility = Visibility.Collapsed;
        ActionPanel.Visibility = Visibility.Collapsed;
        Bar.Visibility = Visibility.Visible;
        Bar.IsIndeterminate = true;
        StatusText.Text = "正在发送漏洞利用…";

        // 每次都用新的取消令牌：复用旧的可能已取消，第二次点击就会抛 TaskCanceledException
        using var cts = new CancellationTokenSource();

        try
        {
            // A4 走 primepwn（验证通的那条，内部自带重试与 PWND 校验）；
            // A6 / A6X 走原生 checkm8（imagpwn.exe，组件按需静默下载）。
            var progress = new Progress<string>(p => StatusText.Text = p);
            bool ok;
            if (_isA6)
            {
                var r = await DevicePwn.RunAsync(_identifier, progress, cts.Token);
                ok = r.Ok;
                if (!ok && !string.IsNullOrEmpty(r.Message)) StatusText.Text = r.Message;
            }
            else
            {
                ok = await RamdiskBoot.PwnAsync(progress, cts.Token);
            }

            if (ok)
            {
                SuccessDeviceText.Text = _platformName;
                NormalPanel.Visibility = Visibility.Collapsed;
                SuccessPanel.Visibility = Visibility.Visible;
                return;
            }

            StatusText.Text = "没成功，确认设备在 DFU 后再试一次。";
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = "已取消。";
        }
        catch (Exception ex)
        {
            DiagTracer.Trace("PwnDfu", "pwn 异常: " + ex.Message);
            StatusText.Text = "进入 pwned DFU 失败。";
        }
        finally
        {
            _busy = false;
            Bar.IsIndeterminate = false;
            Bar.Visibility = Visibility.Collapsed;
            DevicePanel.Visibility = Visibility.Visible;
            ActionPanel.Visibility = Visibility.Visible;
            await RefreshAsync();
        }
    }
}
