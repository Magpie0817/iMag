using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using Windows.Storage;
using Windows.Storage.Pickers;
using iMag.Services;

namespace iMag.Pages;

/// <summary>
/// 小工具：SSH ramdisk。
///
/// 流程是三步，界面上按顺序给状态：
///   ① 设备进 pwned DFU（漏洞利用，或用户自己用外部工具先做掉）
///   ② 用本地 IPSW 做出引导文件组（iBSS / iBEC / ramdisk / 设备树 / 内核 / 开机图）
///   ③ 依次发给设备并启动，之后通过 USB 走 SSH 执行命令
///
/// 页面自己轮询 irecovery 看设备状态，不依赖边栏选中的设备 —— 这一套全部工作在
/// DFU / recovery 模式，那时设备不在 usbmuxd 的常规列表里。
/// </summary>
public sealed partial class RamdiskToolPage : Page, IMultiTaskHosted
{
    private readonly DispatcherTimer _poll = new() { Interval = TimeSpan.FromSeconds(4) };
    private CancellationTokenSource? _cts;
    private RamdiskBoot.State _state = new() { Present = false };

    private string? _ipswPath;
    private string? _logoPath;
    private string? _identifier;
    private string _version = "";
    private string _build = "";
    private string? _outDir;
    private string? _sshUdid;
    private bool _busy;

    /// <summary>是否由多任务页承载。</summary>
    public bool IsMultiTaskHosted { get; set; }

    public RamdiskToolPage()
    {
        this.InitializeComponent();
        this.Loaded += (_, _) => Helpers.AnimationHelper.FadeIn(this, AppSettings.Instance.ReduceEffects);

        _poll.Tick += (_, _) => { if (!_busy) _ = RefreshStateAsync(); };
        this.Loaded += (_, _) => { _poll.Start(); _ = RefreshStateAsync(); };
        this.Unloaded += (_, _) => _poll.Stop();
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        PreselectFirmware();
    }

    // ------------------------------------------------------------------ 固件

    /// <summary>固件目录里有 IPSW 就自动挑最新的一个，省去每次点选择。</summary>
    private void PreselectFirmware()
    {
        if (_ipswPath != null) return;
        try
        {
            var dir = FirmwarePaths.DownloadDir;
            if (!Directory.Exists(dir)) return;
            var newest = new DirectoryInfo(dir).GetFiles("*.ipsw")
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .FirstOrDefault();
            if (newest != null) SetFirmware(newest.FullName);
        }
        catch (Exception ex)
        {
            DiagTracer.Trace("Ramdisk", "预选固件失败：" + ex.Message);
        }
    }

    /// <summary>从 iPhone5,2_10.3.3_14G60_Restore.ipsw 这种名字里拆出机型 / 版本 / 构建号。</summary>
    private void SetFirmware(string path)
    {
        _ipswPath = path;
        _identifier = null;
        _version = "";
        _build = "";

        var name = Path.GetFileNameWithoutExtension(path);
        var parts = name.Split('_');
        if (parts.Length >= 3 && parts[0].Contains(','))
        {
            _identifier = parts[0];
            _version = parts[1];
            _build = parts[2];
        }

        IpswText.Text = Path.GetFileName(path);

        if (_identifier == null)
        {
            IpswHintText.Text = "文件名里没有机型信息，请确认这是 Apple 原始固件（形如 iPhone5,2_10.3.3_14G60_Restore.ipsw）";
            BuildBtn.IsEnabled = false;
            return;
        }

        var support = DevicePwn.ExploitFor(_identifier) != null || DevicePwn.NeedsHardware(_identifier)
            ? "" : "，这个机型不在支持的范围内";
        IpswHintText.Text = $"{_identifier}，iOS {_version} ({_build})，{SizeText(path)}{support}";
        BuildBtn.IsEnabled = !_busy;
    }

    private static string SizeText(string path)
    {
        try
        {
            var gb = new FileInfo(path).Length / 1024.0 / 1024.0 / 1024.0;
            return gb >= 1 ? $"{gb:0.0} GB" : $"{gb * 1024:0} MB";
        }
        catch { return "—"; }
    }

    private async void PickIpsw_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FileOpenPicker();
            var win = App.MainWindow;
            if (win != null)
                WinRT.Interop.InitializeWithWindow.Initialize(picker,
                    WinRT.Interop.WindowNative.GetWindowHandle(win));
            picker.FileTypeFilter.Add(".ipsw");
            picker.SuggestedStartLocation = PickerLocationId.Downloads;

            var file = await picker.PickSingleFileAsync();
            if (file != null) SetFirmware(file.Path);
        }
        catch (Exception ex)
        {
            IpswHintText.Text = "打开文件选择器失败：" + ex.Message;
        }
    }

    private async void PickLogo_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FileOpenPicker();
            var win = App.MainWindow;
            if (win != null)
                WinRT.Interop.InitializeWithWindow.Initialize(picker,
                    WinRT.Interop.WindowNative.GetWindowHandle(win));
            picker.FileTypeFilter.Add(".png");
            picker.SuggestedStartLocation = PickerLocationId.PicturesLibrary;

            var file = await picker.PickSingleFileAsync();
            if (file == null) return;
            _logoPath = file.Path;
            ClearLogoBtn.Visibility = Visibility.Visible;
            IpswHintText.Text = IpswHintText.Text.Split('　')[0] + "，开机图：" + file.Name;
        }
        catch (Exception ex)
        {
            IpswHintText.Text = "打开文件选择器失败：" + ex.Message;
        }
    }

    private void ClearLogo_Click(object sender, RoutedEventArgs e)
    {
        _logoPath = null;
        ClearLogoBtn.Visibility = Visibility.Collapsed;
        if (_ipswPath != null) SetFirmware(_ipswPath);
    }

    // ------------------------------------------------------------------ 设备状态

    private async Task RefreshStateAsync()
    {
        RamdiskBoot.State st;
        try
        {
            st = await RamdiskBoot.QueryAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            DiagTracer.Trace("Ramdisk", "查询设备失败：" + ex.Message);
            return;
        }

        _state = st;
        ApplyState();
    }

    private void ApplyState()
    {
        if (!_state.Present)
        {
            DeviceText.Text = L.T("RamdiskTool.NoDevice", "未检测到 DFU 模式下的设备");
            DeviceHintText.Text = "把设备连上电脑，按组合键进入 DFU：按住电源键 3 秒，再同时按住 Home 键 10 秒，松开电源键后继续按住 Home 键 15 秒。";
            PwnBtn.IsEnabled = false;
            BuildBtn.IsEnabled = false;
            return;
        }

        var bits = new List<string>();
        if (_state.Mode.Length > 0) bits.Add(_state.Mode);
        if (_state.Cpid.Length > 0) bits.Add("CPID " + _state.Cpid);
        if (_state.Ecid.Length > 0) bits.Add("ECID " + _state.Ecid);
        DeviceText.Text = string.Join("，", bits);

        // 驱动只作为提示：能不能发得动由实际发送结果决定，不在这里卡住流程。
        if (_state.Pwned)
        {
            DeviceHintText.Text = "已进入 pwned DFU，可以发送未签名的引导文件。";
            PwnBtn.IsEnabled = false;
        }
        else
        {
            bool native = _identifier != null && DevicePwn.IsNative(_identifier);
            bool hasBundle = DevicePwn.BundleRoot != null;
            DeviceHintText.Text = native
                ? "设备在普通 DFU 模式，点「进入 pwned DFU」完成漏洞利用。"
                : (hasBundle
                    ? "设备在普通 DFU 模式，点「进入 pwned DFU」完成漏洞利用。"
                    : "设备在普通 DFU 模式，点「进入 pwned DFU」完成漏洞利用（首次会自动下载组件）。");
            PwnBtn.IsEnabled = !_busy && _identifier != null && DevicePwn.ExploitFor(_identifier) != null;
        }

        BuildBtn.IsEnabled = !_busy && _identifier != null;
    }

    private void Refresh_Click(object sender, RoutedEventArgs e) => _ = RefreshStateAsync();

    private async void Driver_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;

        // 驱动已经就绪就别再动它 —— 重复 pnputil 安装会替换现有驱动、设备重新枚举，
        // 对已经能用的环境只有风险没有收益。真需要重装请走「强制重装」。
        if (_state.DriverReady)
        {
            SetStep("驱动已经就绪，不需要重装。");
            return;
        }

        if (!DfuDriver.HasBundle)
        {
            await ShowInfoAsync("USB 驱动", "程序里缺少驱动组件（Tools\\ramdisk\\drv），请更新到完整版本后再试。");
            return;
        }

        // 装驱动 / 进入 pwned DFU 会让设备主动重枚举，期间不要触发主界面的立即拔线逻辑。
        using var operationLock = (App.MainWindow as MainWindow)?.BeginDeviceOperation();
        _busy = true;
        DriverBtn.IsEnabled = false;
        PwnBtn.IsEnabled = false;
        BuildBtn.IsEnabled = false;
        SetStep("正在准备 USB 驱动，请在系统弹窗里允许管理员权限…");

        try
        {
            // 一次 UAC：装证书、装驱动、把在线设备切过来，然后常驻守望 20 分钟。
            // 守望是必须的 —— pwn 之后、发完 iBSS 之后设备都会重新枚举成新实例，
            // 苹果的驱动会趁机把 Recovery 抢走，没有人在旁边盯着就发不出去。
            // A4 用 libusbK（只有它能中途掐断控制传输），其余用 WinUSB。
            string kind = DfuDriver.KindFor(_state.Cpid);
            var r = await DfuDriver.StartWatchAsync(kind, 20, CancellationToken.None);
            SetStep(r.Ok
                ? "驱动已就绪。接下来 20 分钟内设备重新枚举都会自动接管，可以直接点「进入 pwned DFU」。"
                : r.Message);
        }
        catch (Exception ex)
        {
            SetStep("驱动准备失败：" + ex.Message);
        }
        finally
        {
            _busy = false;
            DriverBtn.IsEnabled = true;
            await RefreshStateAsync();
        }
    }

    private async void Pwn_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _identifier == null) return;
        using var operationLock = (App.MainWindow as MainWindow)?.BeginDeviceOperation();

        _busy = true;
        PwnBtn.IsEnabled = false;
        CancelBtn.IsEnabled = true;
        _cts = new CancellationTokenSource();

        try
        {
            // 不再自动装驱动：能发得动就不该动它（i4Tools 之类的工具早把设备挂好了）。
            // 真发不出去时，日志里会有 irecovery 的原文，再据此提示用户。
            if (!_state.DriverReady)
                SetStep("驱动状态未就绪，先尝试直接发送");

            await RefreshStateAsync();

            // SHAtter / checkm8 都要靠外部组件，不在本机就自动从服务器补
            if (!DevicePwn.IsNative(_identifier))
            {
                SetStep("正在准备漏洞利用组件…");
                var (ok, msg) = await DevicePwn.EnsureBundleAsync(
                    new Progress<string>(_ => { }),
                    new Progress<double>(p => Bar.Value = p * 100),
                    _cts.Token);
                if (!ok) { SetStep(msg); return; }
                Bar.Value = 0;
            }

            SetStep("正在做漏洞利用，过程中设备会短暂断开…");
            var result = await DevicePwn.RunAsync(_identifier, null, _cts.Token);
            SetStep(result.Ok
                ? (result.AlreadyPwned ? "设备本来就在 pwned DFU。" : "漏洞利用完成，设备已进入 pwned DFU。")
                : "漏洞利用失败：" + result.Message);
        }
        catch (OperationCanceledException) { SetStep("已取消。"); }
        catch (Exception ex)
        {
            SetStep("漏洞利用失败：" + ex.Message);
            DiagTracer.Trace("Ramdisk", "pwn 异常：" + ex);
        }
        finally
        {
            _busy = false;
            CancelBtn.IsEnabled = false;
            _cts?.Dispose();
            _cts = null;
            await RefreshStateAsync();
        }
    }

    // ------------------------------------------------------------------ 制作与引导

    private async void Build_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        if (_ipswPath == null || _identifier == null)
        {
            await ShowInfoAsync("还没有选固件", "先选一个本地 IPSW，制作过程需要从里面取 iBSS、ramdisk、内核等组件。");
            return;
        }

        var missing = RamdiskMakerService.CheckTools();
        if (missing != null)
        {
            SetStep("工具不完整，缺少 " + missing);
            return;
        }

        // 没有进 pwned DFU 就先做漏洞利用（有组件时）
        if (!_state.Present)
        {
            await ShowInfoAsync("设备没连上", "把设备连上并进入 DFU 模式后再试。");
            return;
        }

        using var operationLock = (App.MainWindow as MainWindow)?.BeginDeviceOperation();
        _busy = true;
        BuildBtn.IsEnabled = false;
        PwnBtn.IsEnabled = false;
        CancelBtn.IsEnabled = true;
        _cts = new CancellationTokenSource();
        Bar.Value = 0;
        SetStep("准备中…");

        try
        {
            // 同 pwn：驱动只做提示，不自动安装
            if (!_state.DriverReady)
                SetStep("驱动状态未就绪，先尝试直接发送");

            await RefreshStateAsync();

            if (!_state.Pwned)
            {
                // A6 的 checkm8 组件首次使用时从服务器补全
                if (!DevicePwn.IsNative(_identifier))
                {
                    SetStep("正在准备漏洞利用组件…");
                    var (bundleOk, bundleMsg) = await DevicePwn.EnsureBundleAsync(
                        new Progress<string>(_ => { }),
                        new Progress<double>(p => Bar.Value = p * 100),
                        _cts.Token);
                    if (!bundleOk) { SetStep(bundleMsg); return; }
                    Bar.Value = 0;
                }

                SetStep("正在做漏洞利用…");
                var pwn = await DevicePwn.RunAsync(_identifier, null, _cts.Token);
                if (!pwn.Ok)
                {
                    SetStep("漏洞利用失败：" + pwn.Message);
                    return;
                }
                await RefreshStateAsync();
            }

            // 输出目录放在用户数据目录里，重装应用不会丢
            var outDir = Path.Combine(ApplicationData.Current.LocalFolder.Path,
                "ramdisk", _identifier + "_" + _build);
            _outDir = outDir;

            var progress = new Progress<RamdiskMakerService.Progress>(p =>
            {
                Bar.Value = p.Percent;
                SetStep(p.Step);
            });

            SetStep("开始制作引导文件…");
            var result = await RamdiskMakerService.BuildAsync(
                _identifier, _ipswPath, _version, _build, outDir,
                progress, _cts.Token, _logoPath);

            SetStep(result.BootSource == "pwned"
                ? "引导文件已就绪（随包 pwned 引导文件）。开始引导…"
                : "引导文件已就绪（从固件提取并打补丁）。开始引导…");
            Bar.Value = 100;

            var bootLog = new Progress<string>(s => SetStep(s));
            bool ok = await RamdiskBoot.BootAsync(outDir, bootLog, _cts.Token);

            SetStep(ok
                ? "已发送启动指令。设备屏幕会先黑一下，然后出现开机图，大约 20 到 40 秒后可以连 SSH。"
                : "引导中断，检查上面停在哪一步。");
            if (ok)
            {
                await TryOpenSshWindowAsync(_cts.Token);
            }
        }
        catch (OperationCanceledException)
        {
            SetStep("已取消。");
        }
        catch (Exception ex)
        {
            SetStep("制作失败：" + ex.Message);
            DiagTracer.Trace("Ramdisk", "制作异常：" + ex);
        }
        finally
        {
            _busy = false;
            CancelBtn.IsEnabled = false;
            BuildBtn.IsEnabled = _identifier != null;
            _cts?.Dispose();
            _cts = null;
            await RefreshStateAsync();
        }
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        try { _cts?.Cancel(); } catch { }
        SetStep("正在取消…");
    }

    /// <summary>
    /// 状态行 + 过程日志。单行状态给人看当前在做什么，日志框留给"刚才发生了什么"，
    /// 出问题时用户可以直接把日志贴出来，不用猜停在哪一步。
    /// </summary>
    /// <summary>
    /// 一键流程：服务器取认证包（已缓存则直接用）→ 没 pwn 就 pwn → 引导 → 弹 SSH。
    /// 刻意不给用户任何选项：包内容由服务器决定，客户端只按 SHA256 校验。
    /// </summary>
    private async void OneClick_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        using var operationLock = (App.MainWindow as MainWindow)?.BeginDeviceOperation();

        _busy = true;
        OneClickBtn.IsEnabled = false;
        CancelBtn.IsEnabled = true;

        // 分步显示：这一步只看进度，设备区和操作区都先收起来
        Step1Panel.Visibility = Visibility.Collapsed;
        Step3Panel.Visibility = Visibility.Collapsed;
        Bar.Value = 0;
        ClearLog();

        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        try
        {
            // 机型以 DFU 实测的 CPID + BDID 为准，_identifier（固件文件名）只作兜底
            var (cpid, bdid) = DeviceBoardMap.ParseFromRaw(_state.Raw);
            var fromBoard = DeviceBoardMap.Resolve(cpid, bdid);
            var id = fromBoard ?? _identifier;

            if (fromBoard != null && _identifier != null && fromBoard != _identifier)
                DiagTracer.Trace("Ramdisk", $"机型不一致：DFU={fromBoard}，固件={_identifier}，按 DFU 取包");

            if (string.IsNullOrWhiteSpace(id))
            {
                SetStep($"认不出机型（CPID {cpid} / BDID {bdid}）");
                return;
            }

            var progress = new Progress<string>(SetStep);

            SetStep("正在准备引导包…");
            var pkg = await RamdiskPackage.EnsureAsync(id, progress, ct).ConfigureAwait(true);
            if (!pkg.Ok) { SetStep("取引导包失败：" + pkg.Message); return; }
            SetStep(pkg.Message);

            var st = await RamdiskBoot.QueryAsync(ct).ConfigureAwait(true);
            if (!st.Present) { SetStep("没有检测到 DFU 模式下的设备"); return; }

            if (!st.Pwned)
            {
                SetStep("正在进入 pwned DFU…");
                if (!await RamdiskBoot.PwnAsync(progress, ct).ConfigureAwait(true))
                {
                    SetStep("进入 pwned DFU 失败");
                    return;
                }
            }

            SetStep("开始引导…");
            Bar.Value = 40;
            var bootLog = new Progress<string>(SetStep);
            bool ok = await RamdiskBoot.BootAsync(pkg.Dir, bootLog, ct).ConfigureAwait(true);
            if (!ok) { SetStep("引导中断"); return; }

            Bar.Value = 100;
            Step3Panel.Visibility = Visibility.Visible;
            SetStep("引导完成，设备起来后这里可以重开终端或重启设备。");
            await TryOpenSshWindowAsync(ct, id).ConfigureAwait(true);
        }
        catch (OperationCanceledException) { SetStep("已取消"); }
        catch (Exception ex)
        {
            DiagTracer.Trace("Ramdisk", "一键流程异常: " + ex);
            SetStep("失败，稍后重试");
        }
        finally
        {
            _busy = false;
            OneClickBtn.IsEnabled = true;
            CancelBtn.IsEnabled = false;
            Step1Panel.Visibility = Visibility.Visible;
            _cts?.Dispose();
            _cts = null;
        }
    }

    /// <summary>让系统分配一个空闲端口，避免和别的转发冲突。</summary>
    private static int PickFreePort()
    {
        try
        {
            var l = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            l.Start();
            int p = ((System.Net.IPEndPoint)l.LocalEndpoint).Port;
            l.Stop();
            return p;
        }
        catch { return 2222; }
    }

    private void SetStep(string text)
    {
        StepText.Text = text;
        AppendLog(text);
    }

    /// <summary>
    /// 只把"结论性"的信息写到状态行。逐行刷进度会拖死 UI，也没有信息量——
    /// 进度由进度条体现，出错才需要文字（例如 irecovery 退出码 -1）。
    /// </summary>
    private void AppendLog(string text)
    {
        if (!string.IsNullOrWhiteSpace(text)) StepText.Text = text;
    }

    private void ClearLog() => StepText.Text = string.Empty;

    /// <summary>
    /// 用系统 ssh 客户端连到本地转发端口。<br/>
    /// 老设备只支持 ssh-rsa，必须显式放开 HostKeyAlgorithms / PubkeyAcceptedAlgorithms，
    /// 否则新版 OpenSSH 会拒绝（no matching host key type）。
    /// </summary>
    private static void LaunchSshWindow(int localPort)
    {
        // 优先用 PuTTY：是真正的终端程序，滚动/复制/粘贴都正常，也不用担心编码问题。
        // 没装就退回系统自带的 ssh（用 cmd 承载，同样是一个独立的窗口）。
        var putty = new[]
        {
            @"C:\Program Files\PuTTY\putty.exe",
            @"C:\Program Files (x86)\PuTTY\putty.exe",
        }.FirstOrDefault(System.IO.File.Exists);

        try
        {
            if (putty != null)
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(putty,
                    $"-ssh -P {localPort} -l root 127.0.0.1")
                {
                    UseShellExecute = true,
                });
                return;
            }

            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe",
                "/k ssh -o StrictHostKeyChecking=no -o UserKnownHostsFile=NUL " +
                "-o HostKeyAlgorithms=+ssh-rsa -o PubkeyAcceptedAlgorithms=+ssh-rsa " +
                $"-p {localPort} root@127.0.0.1")
            {
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            DiagTracer.Trace("Ramdisk", "打开终端失败: " + ex.Message);
        }
    }

    /// <summary>用户误关了 SSH 窗口时，重新开一个（复用同一个转发端口）。</summary>
    private async void ReopenSsh_Click(object sender, RoutedEventArgs e)
    {
        ReopenSshBtn.IsEnabled = false;
        try
        {
            if (_tunnel == null)
            {
                await TryOpenSshWindowAsync(CancellationToken.None);
            }
            else
            {
                LaunchSshWindow(_tunnel.LocalPort);
                SetStep("SSH 窗口已重新打开，密码 alpine。");
            }
        }
        finally
        {
            ReopenSshBtn.IsEnabled = true;
        }
    }

    /// <summary>打开数据管理页。注意：ramdisk 里没有 AFC 服务，这个入口主要是给正常系统用。</summary>
    private void File_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Frame.Navigate(typeof(DataManagerPage));
        }
        catch (Exception ex)
        {
            DiagTracer.Trace("Ramdisk", "打开数据管理失败: " + ex.Message);
            SetStep("打开文件管理失败。");
        }
    }

    /// <summary>
    /// 重启设备。优先走 iBoot 的 reboot 命令（不依赖 SSH 是否已经连上），
    /// 失败再退回 SSH 里执行 reboot。
    /// </summary>
    private async void Reboot_Click(object sender, RoutedEventArgs e)
    {
        RebootBtn.IsEnabled = false;
        SetStep("正在发送重启指令…");

        try
        {
            bool ok = await RamdiskBoot.CommandAsync("reboot", CancellationToken.None);

            if (!ok)
            {
                var udid = App.SelectedDeviceUdid;
                if (!string.IsNullOrWhiteSpace(udid))
                    ok = await Task.Run(() => DeviceSsh.TryRun(udid!, "reboot", out _, out _, out _));
            }

            if (ok) SshSessions.Clear();   // 设备重启后原 SSH 通道失效

            SetStep(ok
                ? "重启指令已发送。设备会回到正常系统。"
                : "重启指令没有发出去，检查设备是否还连着。");
        }
        catch (Exception ex)
        {
            DiagTracer.Trace("Ramdisk", "重启失败: " + ex.Message);
            SetStep("重启失败。");
        }
        finally
        {
            RebootBtn.IsEnabled = true;
        }
    }

    // ------------------------------------------------------------------ 自动打开 SSH 窗口

    private RamdiskMux.Tunnel? _tunnel;

    /// <summary>
    /// 引导成功后弹一个外部终端（PuTTY 优先，没有就用系统 ssh）。
    ///
    /// 这里**不再做任何 SSH 探测**：以前用 DeviceSsh.TryRun 逐次试连，
    /// 每次失败都要等连接超时，而且是同步调用，直接把 UI 线程锁死（表现为未响应）。
    /// 现在只负责"开端口 → 弹窗"，能不能连上看终端自己的输出。
    /// </summary>
    /// <summary>
    /// 引导完成后：等设备自己出现在 usbmux → 挂载分区 → 弹终端 → 才报成功。
    ///
    /// 不能要求用户插拔数据线：ramdisk 里的 usbmuxd 起来后设备会**自己**枚举出来，
    /// 这里轮询等它即可。挂载也必须做 —— 不挂载的话系统分区读不到，文件管理是空的。
    /// </summary>
    private async Task TryOpenSshWindowAsync(CancellationToken ct, string? productType = null)
    {
        try
        {
            // 不再等 UDID：ramdisk 里的设备未必能被 idevice_id 枚举到，
            // 但 iproxy 不带 -u 一样能连（实测 SSH banner 正常）。
            // 给 restored 留出挂载时间：升级页面出现后约 10 秒通道才就绪。
            SetStep("等待通道就绪…");
            await Task.Delay(8000, ct).ConfigureAwait(true);

            SetStep("正在打开通道…");

            // 用随包的 iproxy（旧版那套，与 AFC 的新版隔离在不同目录）
            var port = PickFreePort();
            var tunnel = await RamdiskMux.OpenAsync(port, null, ct, SetStep).ConfigureAwait(true);
            if (tunnel == null)
            {
                SetStep("通道没起来，确认设备在 ramdisk 里。");
                return;
            }

            _tunnel = tunnel;
            LaunchSshWindow(tunnel.LocalPort);

            // 到这里才算成功：终端已经弹出来，用户能直接敲命令
            SetStep("已连接，终端已打开（root / alpine）。");

            // 后台确认 SSH 能登录后登记会话：其它工具（屏蔽基带 / 读屏锁版本）复用它，
            // 设备列表里也把对应设备显示为绿色。
            _ = RegisterSshSessionAsync(tunnel.LocalPort, productType ?? _identifier);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            DiagTracer.Trace("Ramdisk", "打开终端失败: " + ex.Message);
            SetStep("打开终端失败。");
        }
    }

    /// <summary>
    /// 通道通了不代表 sshd 已经起来：后台多试几次登录，成功后登记 SSH 会话。
    /// ramdisk 里的设备未必能被 usbmuxd 枚举出 UDID，这时只记端口（工具仍可用，列表无法标绿）。
    /// </summary>
    private static async Task RegisterSshSessionAsync(int port, string? productType = null)
    {
        for (int i = 0; i < 20; i++)
        {
            try
            {
                bool ok = await Task.Run(() =>
                    DeviceSsh.TryRunPort(port, "echo ok", TimeSpan.FromSeconds(8), out var o, out _, out _) &&
                    o.Contains("ok", StringComparison.Ordinal)).ConfigureAwait(false);
                if (ok)
                {
                    string? udid = null;
                    try
                    {
                        var entries = DeviceEnumerator.ListAll();
                        if (entries.Count == 1)
                            udid = entries[0].Udid;
                        else if (entries.Count > 1)
                            udid = entries.FirstOrDefault(e =>
                                       string.Equals(e.Udid, App.SelectedDeviceUdid, StringComparison.OrdinalIgnoreCase))?.Udid
                                   ?? entries[0].Udid;
                    }
                    catch { }

                    SshSessions.Mark(udid, port, productType);
                    DiagTracer.Trace("Ramdisk", $"SSH 会话已登记（udid={udid ?? "-"}, port={port}, model={productType ?? "-"}）");
                    return;
                }
            }
            catch { }

            await Task.Delay(1500).ConfigureAwait(false);
        }
        DiagTracer.Trace("Ramdisk", $"SSH 会话登记超时（port={port}）");
    }

    /// <summary>
    /// 用系统 ssh 客户端连到本地转发端口。<br/>
    /// 老设备只支持 ssh-rsa，必须显式放开 HostKeyAlgorithms / PubkeyAcceptedAlgorithms，
    /// 否则新版 OpenSSH 会拒绝（no matching host key type）。
    /// </summary>

    /// <summary>用户误关了 SSH 窗口时，重新开一个（复用同一个转发端口）。</summary>

    /// <summary>打开数据管理页。注意：ramdisk 里没有 AFC 服务，这个入口主要是给正常系统用。</summary>

    /// <summary>
    /// 重启设备。优先走 iBoot 的 reboot 命令（不依赖 SSH 是否已经连上），
    /// 失败再退回 SSH 里执行 reboot。
    /// </summary>

    // ------------------------------------------------------------------ 自动打开 SSH 窗口


    /// <summary>
    /// 引导成功后弹一个外部终端（PuTTY 优先，没有就用系统 ssh）。
    ///
    /// 这里**不再做任何 SSH 探测**：以前用 DeviceSsh.TryRun 逐次试连，
    /// 每次失败都要等连接超时，而且是同步调用，直接把 UI 线程锁死（表现为未响应）。
    /// 现在只负责"开端口 → 弹窗"，能不能连上看终端自己的输出。
    /// </summary>

    /// <summary>
    /// 用系统 ssh 客户端连到本地转发端口。<br/>
    /// 老设备只支持 ssh-rsa，必须显式放开 HostKeyAlgorithms / PubkeyAcceptedAlgorithms，
    /// 否则新版 OpenSSH 会拒绝（no matching host key type）。
    /// </summary>

    /// <summary>用户误关了 SSH 窗口时，重新开一个（复用同一个转发端口）。</summary>

    /// <summary>打开数据管理页。注意：ramdisk 里没有 AFC 服务，这个入口主要是给正常系统用。</summary>

    /// <summary>
    /// 重启设备。优先走 iBoot 的 reboot 命令（不依赖 SSH 是否已经连上），
    /// 失败再退回 SSH 里执行 reboot。
    /// </summary>

    // ------------------------------------------------------------------ 自动打开 SSH 窗口


    /// <summary>
    /// 引导成功后自动弹一个 SSH 终端窗口。
    ///
    /// 两步：
    ///   1. UsbPortForward 在 127.0.0.1 上开一个到设备 22 端口的转发；
    ///   2. 起 cmd 连上去 —— 老设备只支持 ssh-rsa，必须显式放开 HostKeyAlgorithms / PubkeyAcceptedAlgorithms，
    ///      否则新版 OpenSSH 会直接拒绝（"no matching host key type"）。
    ///
    /// 设备刚起来时 sshd 还没监听，所以带重试；失败只提示，不影响页面里手动执行命令。
    /// </summary>

    // ------------------------------------------------------------------ SSH


    /// <summary>逐个试当前 usbmuxd 里的设备，谁 22 端口能通就是 ramdisk。</summary>
    private static string? FindSshDevice()
    {
        foreach (var entry in DeviceEnumerator.ListAll())
        {
            try
            {
                if (DeviceSsh.TryRun(entry.Udid, "echo ok", out var stdout, out _, out _) &&
                    stdout.Contains("ok", StringComparison.Ordinal))
                    return entry.Udid;
            }
            catch { }
        }
        return null;
    }


    /// <summary>执行一条命令。抽成独立方法是为了给 await 一个明确的返回类型。</summary>
    private static (bool Ok, string Out, string Err, string Detail) RunCommand(string udid, string command)
    {
        bool ok = DeviceSsh.TryRun(udid, command, TimeSpan.FromSeconds(40),
            out var stdout, out var stderr, out var detail);
        return (ok, stdout ?? "", stderr ?? "", detail ?? "");
    }



    // ------------------------------------------------------------------ 通用

    private async Task ShowInfoAsync(string title, string content)
    {
        var dialog = new AppDialogContent
        {
            RequestedTheme = global::iMag.Helpers.ThemeHelper.DialogTheme(),
            Title = title,
            Content = content,
            CloseButtonText = "知道了",
            XamlRoot = this.XamlRoot,
        };
        try { await dialog.ShowAsync(); } catch { }
    }
}
