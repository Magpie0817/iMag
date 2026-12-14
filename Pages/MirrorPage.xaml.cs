using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Navigation;
using Windows.Graphics.Imaging;
using Windows.Security.Cryptography;
using Windows.Storage.Pickers;
using iMag.Services;
using iMag.Services.Mirror;
using VirtualKey = Windows.System.VirtualKey;

namespace iMag.Pages;

/// <summary>
/// 实时屏幕：把设备当前画面连续投到窗口里。
///
/// 两条通道：
/// 1) 默认走设备的截图服务（<see cref="ScreenMirrorSession"/>），一帧一帧地取，
///    需要设备已挂载开发者镜像，帧率由设备编码速度决定，实测 6 到 12 fps，只能看不能点。
/// 2) 设备越狱后装了 VNC 插件时走 <see cref="VncClient"/>：插件按变化区域推帧，
///    能到 20 到 30 fps，并且可以把鼠标与键盘送回设备。
///
/// 两条通道的画面都落在同一个 <see cref="Preview"/> 上，切换只是换数据源。
/// </summary>
public sealed partial class MirrorPage : Page, IMultiTaskHosted
{
    /// <summary>两帧之间的最小间隔：再快也只是空转，UI 也来不及刷。</summary>
    private const int MinIntervalMs = 40;

    /// <summary>连续失败到这个次数就判定设备掉了，别再让它空转。</summary>
    private const int MaxFailStreak = 6;

    private readonly DispatcherQueue _dq;
    private readonly Stopwatch _fpsWatch = Stopwatch.StartNew();

    private string _udid = "";
    private string _pendingUdid = "";
    private MirrorArgs? _args;
    private bool _vncMode;

    private ScreenMirrorSession? _session;
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private bool _started;
    private bool _starting;          // StartAsync 正在跑，避免重复进入两条连接流程
    private bool _paused;
    private bool _closing;

    private int _targetWidth = 480;
    private byte[]? _lastRaw;
    private int _sourceWidth;
    private int _sourceHeight;
    private double _shapeRatio;      // 圆角半径占画面短边的比例，0 = 直角不裁

    private long _framesInWindow;
    private double _fps;
    private int _failStreak;
    private DateTime _statusHoldUntil = DateTime.MinValue;

    /// <summary>
    /// 镜像提示里的两个按钮。这个容器是后加的 x:Name，按项目里的惯例走 FindName：
    /// 沙箱只跑得到 XAML Pass1，obj 里的 g.i.cs 可能还是旧的，直接写字段名会编不过。
    /// </summary>
    private StackPanel? _devActions;
    private StackPanel? DevActions => _devActions ??= FindName("DevImageActions") as StackPanel;

    // ---- 增强模式（VNC）----
    private VncClient? _vnc;
    private CancellationTokenSource? _vncCts;
    private Task? _vncTask;
    private SoftwareBitmap? _vncBitmap;
    private SoftwareBitmapSource? _vncSource;
    private int _renderQueued;          // 0 = 没有待渲染，1 = 已排一次，避免每帧都排
    private bool _pointerDown;
    private byte _pointerMask;
    private int _lastPointerX = -1;
    private int _lastPointerY = -1;
    private bool _shiftDown;
    private bool _ctrlDown;
    private bool _altDown;
    private bool _winDown;

    /// <summary>是否由多任务页承载（决定返回按钮的含义）。</summary>
    public bool IsMultiTaskHosted { get; set; }

    /// <summary>是否以独立窗口形态展现（当前工具箱不分离本工具，保留以对齐其它工具页）。</summary>
    public bool IsDetached { get; set; }

    /// <summary>承载本页的独立窗口。</summary>
    public Window? HostWindow { get; set; }

    public MirrorPage()
    {
        InitializeComponent();
        _dq = DispatcherQueue.GetForCurrentThread();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is MirrorArgs args)
        {
            _args = args;
            _vncMode = true;
            _pendingUdid = args.Udid;
        }
        else
        {
            _args = null;
            _vncMode = false;
            _pendingUdid = e.Parameter as string ?? "";
        }
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        // 页面离开时必须把会话关掉：截图服务与 VNC 都会一直占着一条连接
        _ = StopAsync();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_started) return;
        _started = true;

        _udid = !string.IsNullOrEmpty(_pendingUdid) ? _pendingUdid : (App.SelectedDeviceUdid ?? "");
        if (_udid.Length == 0)
        {
            ShowEmpty(L.T("Mirror.M:ShowEmpty.b82fa8bd", "没有选择设备。请先在设备列表里点一台已连接的设备。"));
            return;
        }

        UpdateTargetWidth();
        _ = LoadShapeAsync();

        if (_vncMode)
        {
            ModeBadge.Text = "增强模式";
            ModeBadge.Visibility = Visibility.Visible;
            InputHint.Visibility = Visibility.Visible;
            _vncTask = Task.Run(() => VncSuperviseAsync());
            return;
        }

        _ = StartAsync();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _ = StopAsync();
    }

    // ---- 截图服务通道 ----

    private async Task StartAsync()
    {
        if (_starting) return;
        if (_udid.Length == 0) return;
        _starting = true;
        try
        {
            // 设备没解锁 / 刚插上还没信任时截图服务会拒绝，这种情况不该让用户退出去重进：
            // 停在「等待设备」上每两秒重试一次，解锁的瞬间就自动连上。
            while (!_closing)
            {
                Busy.IsActive = true;
                SetStatus(L.T("Mirror.M:SetStatus.ab257871", "正在连接设备…"));

                var info = new MirrorOpenInfo();
                var session = await Task.Run(() => ScreenMirrorSession.Open(_udid, info));

                if (_closing)
                {
                    try { session?.Dispose(); } catch { }
                    return;
                }

                if (session != null)
                {
                    _session = session;
                    _cts = new CancellationTokenSource();
                    var token = _cts.Token;
                    _loop = Task.Run(() => LoopAsync(token));
                    return;
                }

                Busy.IsActive = false;
                App.Log("实时屏幕：会话未建立，原因 " + info.Detail);

                if (info.Failure == MirrorOpenFailure.DeviceGone)
                {
                    ShowEmpty(L.T("Mirror.M:ShowEmpty.edd87d54", "等待设备画面。请确认设备已连接、已完成信任并已解锁。"));
                    await SafeDelayAsync(2000, CancellationToken.None);
                    continue;
                }

                if (info.Failure == MirrorOpenFailure.NeedDeveloperImage)
                {
                    ShowDevImageNotice(null, null);
                    return;
                }

                if (info.Failure == MirrorOpenFailure.ImageMismatch)
                {
                    ShowDevImageNotice(info.DeviceVersion, info.ImageVersion);
                    return;
                }

                // 镜像能挂上但服务还是起不来：要么镜像与系统版本差一点点（同一代的补丁版本），
                // 要么系统本身就移除了这个服务（iOS 17 及以后）。
                ShowEmpty("开发者镜像已挂载，但设备仍未提供截图服务。"
                          + VersionLine(info.DeviceVersion)
                          + "\n镜像与系统版本可能不完全一致；iOS 17 及以后已移除该服务，"
                          + "只能走右上角的高帧率里的增强模式。");
                return;
            }
        }
        finally
        {
            _starting = false;
        }
    }

    /// <summary>
    /// 开发者镜像缺失或版本不符时的提示。
    /// 版本号一定要说出来：设备是 8.3 而镜像是 14.7.1 时，用户自己看不出问题在哪，
    /// 只会看到设备拒绝挂载。
    /// </summary>
    private void ShowDevImageNotice(string? deviceVersion, string? imageVersion)
    {
        bool mismatch = !string.IsNullOrEmpty(imageVersion);
        string expect = string.IsNullOrEmpty(deviceVersion) ? "与设备系统版本一致" : deviceVersion!;

        string head = mismatch
            ? L.F("Mirror.F.8e5bc254", "找到的镜像看着是 {0} 的，对不上设备，设备会拒绝挂载。\n请换成 {1} 的镜像。", "", imageVersion, expect)
            : "截图走的是设备的开发者服务，需要先挂载与系统版本一致的开发者镜像。"
              + VersionLine(deviceVersion) + "\n"
              + L.F("Mirror.F.784efb17", "把 {0} 的 DeveloperDiskImage.dmg 与 DeveloperDiskImage.dmg.signature 放进同一个文件夹，再选中它。", "", expect)
              + "装过 Xcode 的机器也可以直接选它的 DeviceSupport 目录。";

        EmptyText.Text = head + "\n放镜像的默认目录：" + DeveloperImage.EnsureFolder();
        if (DevActions is StackPanel show) show.Visibility = Visibility.Visible;
        EmptyPanel.Visibility = Visibility.Visible;
        Busy.IsActive = false;
        SaveBtn.IsEnabled = false;
    }

    /// <summary>「设备是 iOS 8.3。」读不到版本时返回空串，不要摆一个问号出来。</summary>
    private static string VersionLine(string? deviceVersion)
        => string.IsNullOrEmpty(deviceVersion) ? "" : L.F("Mirror.F.8ebbc23b", "设备是 iOS {0}。", "", deviceVersion);

    /// <summary>把镜像目录打开给用户看，省得自己去找 %LOCALAPPDATA% 底下那一层。</summary>
    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        DeveloperImage.OpenFolder();
        SetStatus(L.T("Mirror.M:SetStatus.de0b278f", "镜像目录已打开，把 dmg 与 signature 放进去后点选择镜像文件夹。"), 6000);
    }

    private async void DevImage_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.ComputerFolder };
            picker.FileTypeFilter.Add("*");
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);
            WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);

            var folder = await picker.PickSingleFolderAsync();
            if (folder == null) return;

            DeveloperImage.SaveFolder(folder.Path);
            if (DevActions is StackPanel hide) hide.Visibility = Visibility.Collapsed;
            Busy.IsActive = true;
            SetStatus(L.T("Mirror.M:SetStatus.60b20df3", "正在挂载开发者镜像…"));
            _ = StartAsync();
        }
        catch (Exception ex)
        {
            App.Log("实时屏幕：选择镜像文件夹失败（忽略）: " + ex.Message);
            SetStatus(L.T("Mirror.M:SetStatus.cefed958", "打开文件夹选择器失败，请重试。"), 4000);
        }
    }

    /// <summary>
    /// 取帧循环。刻意保持单线程串行：取帧 → 解码 → 上屏 → 再取下一帧，
    /// 天然就带背压，不会因为设备比 UI 快而堆一堆未显示的帧把内存顶爆。
    /// </summary>
    private async Task LoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            if (_paused)
            {
                await SafeDelayAsync(120, ct);
                continue;
            }

            var session = _session;
            if (session == null) break;

            byte[]? raw = null;
            long grabMs = 0;
            string detail = "";

            await Task.Run(() =>
            {
                raw = session.GrabRaw(out grabMs, out detail);
            }, ct).ConfigureAwait(false);

            if (ct.IsCancellationRequested) break;

            if (raw == null)
            {
                DiagTracer.Trace("投屏", "取帧失败：" + detail);
                if (++_failStreak >= MaxFailStreak)
                {
                    await ShowFatalAsync(L.T("Mirror.M:ShowFatalAsync.3fa63376", "画面中断，正在重新连接…"));
                    break;
                }
                await SafeDelayAsync(200, ct);
                continue;
            }

            _failStreak = 0;

            var frame = await ScreenMirrorSession.DecodeAsync(raw, _targetWidth).ConfigureAwait(false);
            if (frame?.Bitmap == null)
            {
                await SafeDelayAsync(60, ct);
                continue;
            }

            try
            {
                await RunOnUiAsync(async () =>
                {
                    if (_closing) return;

                    var source = new SoftwareBitmapSource();
                    await source.SetBitmapAsync(frame.Bitmap);
                    Preview.Source = source;

                    _lastRaw = frame.Raw;
                    SetSourceSize(frame.SourceWidth, frame.SourceHeight);

                    SaveBtn.IsEnabled = true;
                    EmptyPanel.Visibility = Visibility.Collapsed;
                    Busy.IsActive = false;
                    SetStatus("");
                    UpdateStats(grabMs, frame.DecodeMs);
                });
            }
            catch (Exception ex)
            {
                DiagTracer.Trace("投屏", "上屏失败：" + ex.Message);
                break;
            }

            await SafeDelayAsync(MinIntervalMs, ct);
        }

        // 走到这里只有两种可能：被取消，或者连续失败判定会话掉了。
        // 后者（比如中途锁屏 / 拔线又插回）不该让页面死在空画面上，回收旧会话重新等。
        if (!ct.IsCancellationRequested && !_closing)
        {
            var old = _session;
            _session = null;
            if (old != null) await Task.Run(() => { try { old.Dispose(); } catch { } });
            await StartAsync();
        }
    }

    // ---- 增强模式通道（VNC）----

    /// <summary>
    /// 连上设备上的 VNC 服务并一直收帧。<see cref="VncClient.RunLoop"/> 是阻塞式的，
    /// 所以整段都跑在后台线程；画面更新通过 <see cref="OnVncUpdated"/> 回到 UI 线程。
    /// </summary>
    private async Task VncSuperviseAsync()
    {
        var args = _args;
        if (args == null) return;

        while (!_closing)
        {
            await RunOnUiAsync(() =>
            {
                if (_closing) return Task.CompletedTask;
                Busy.IsActive = true;
                SetStatus(L.T("Mirror.M:SetStatus.d4c717c4", "正在连接设备上的 VNC 服务…"));
                return Task.CompletedTask;
            });

            string detail = "";
            var client = await Task.Run(() =>
                VncClient.Connect(args.Udid, args.Wifi, args.Port, args.Password, out detail));

            if (_closing)
            {
                try { client?.Dispose(); } catch { }
                return;
            }

            if (client == null)
            {
                // 参数不对时重试没有意义（端口错、密码错、插件没启动），直接把话说清楚让用户回去改
                App.Log("实时屏幕：VNC 连接失败 " + detail);
                await RunOnUiAsync(() =>
                {
                    if (_closing) return Task.CompletedTask;
                    Busy.IsActive = false;
                    InputHint.Visibility = Visibility.Collapsed;
                    ShowEmpty(L.T("Mirror.M:ShowEmpty.aa437fc6", "连不上增强模式。请确认插件已启动、端口与密码填写正确。\n返回上一页可以重新填写。"));
                    return Task.CompletedTask;
                });
                return;
            }

            _vnc = client;
            _vncCts = new CancellationTokenSource();
            var ct = _vncCts.Token;
            _failStreak = 0;
            client.Updated += OnVncUpdated;

            await RunOnUiAsync(() =>
            {
                if (_closing) return Task.CompletedTask;
                EmptyPanel.Visibility = Visibility.Collapsed;
                Busy.IsActive = false;
                ModeBadge.Text = args.Wifi.Length > 0 ? "增强模式，Wi-Fi" : "增强模式，USB";
                ModeBadge.Visibility = Visibility.Visible;
                InputHint.Visibility = Visibility.Visible;
                SetStatus("");
                return Task.CompletedTask;
            });

            try
            {
                await Task.Run(() => client.RunLoop(ct), ct);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                DiagTracer.Trace("VNC", "收帧循环结束：" + ex.Message);
            }

            bool cancelled = ct.IsCancellationRequested;
            client.Updated -= OnVncUpdated;
            _vnc = null;
            try { client.Dispose(); } catch { }
            try { _vncCts?.Dispose(); } catch { }
            _vncCts = null;

            if (_closing || cancelled) return;

            // 连接断了（锁屏、插件重启、拔线）：停一下再自己连回来
            await ShowFatalAsync(L.T("Mirror.M:ShowFatalAsync.3fa63376", "画面中断，正在重新连接…"));
            await SafeDelayAsync(1200, CancellationToken.None);
        }
    }

    /// <summary>收帧线程每拿到一帧就调这里。合并排队：UI 还没画完时新的帧直接丢掉。</summary>
    private void OnVncUpdated()
    {
        if (_paused || _closing) return;
        if (Interlocked.Exchange(ref _renderQueued, 1) == 1) return;

        if (!_dq.TryEnqueue(() =>
            {
                Volatile.Write(ref _renderQueued, 0);
                _ = RenderVncAsync();
            }))
        {
            Volatile.Write(ref _renderQueued, 0);
        }
    }

    private async Task RenderVncAsync()
    {
        var client = _vnc;
        if (client == null || _closing) return;

        int w = client.Width;
        int h = client.Height;
        var fb = client.FrameBuffer;
        if (w <= 0 || h <= 0 || fb.Length < w * h * 4) return;

        try
        {
            if (_vncBitmap == null || _vncBitmap.PixelWidth != w || _vncBitmap.PixelHeight != h)
            {
                _vncBitmap?.Dispose();
                _vncBitmap = new SoftwareBitmap(BitmapPixelFormat.Bgra8, w, h, BitmapAlphaMode.Ignore);
                _vncSource = new SoftwareBitmapSource();
                Preview.Source = _vncSource;
            }

            // VNC 收到的字节就是 B,G,R,X，可以直接当 BGRA8 灌进去。
            // 复用同一张 SoftwareBitmap：每帧新建一张 12 MB 的位图会把 GC 顶爆。
            _vncBitmap.CopyFromBuffer(CryptographicBuffer.CreateFromByteArray(fb));
            await _vncSource!.SetBitmapAsync(_vncBitmap);

            SetSourceSize(w, h);
            SaveBtn.IsEnabled = true;
            EmptyPanel.Visibility = Visibility.Collapsed;
            Busy.IsActive = false;
            UpdateStats(0, 0);
        }
        catch (Exception ex)
        {
            DiagTracer.Trace("VNC", "上屏失败：" + ex.Message);
        }
    }

    // ---- 反向操作（只在增强模式生效）----

    private void Preview_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        try { Preview.Focus(FocusState.Programmatic); } catch { }

        if (!_vncMode || _vnc == null) return;
        if (!TryMapPoint(e, out int x, out int y)) return;

        var props = e.GetCurrentPoint(Preview).Properties;
        _pointerMask = MaskOf(props);
        _pointerDown = true;
        Preview.CapturePointer(e.Pointer);
        SendPointer(x, y);
        e.Handled = true;
    }

    private void Preview_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_vncMode || _vnc == null || !_pointerDown) return;
        if (!TryMapPoint(e, out int x, out int y)) return;

        _pointerMask = MaskOf(e.GetCurrentPoint(Preview).Properties);
        SendPointer(x, y);
        e.Handled = true;
    }

    private void Preview_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_vncMode || _vnc == null) return;
        if (!_pointerDown) return;

        _pointerDown = false;
        _pointerMask = 0;
        if (TryMapPoint(e, out int x, out int y)) SendPointer(x, y);
        try { Preview.ReleasePointerCapture(e.Pointer); } catch { }
        e.Handled = true;
    }

    private void Preview_PointerCanceled(object sender, PointerRoutedEventArgs e)
    {
        if (_pointerDown)
        {
            _pointerDown = false;
            _pointerMask = 0;
            SendPointer(_lastPointerX < 0 ? 0 : _lastPointerX, _lastPointerY < 0 ? 0 : _lastPointerY);
        }
        try { Preview.ReleasePointerCapture(e.Pointer); } catch { }
    }

    private void Preview_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (!_vncMode || _vnc == null) return;

        int delta = e.GetCurrentPoint(Preview).Properties.MouseWheelDelta;
        if (delta == 0) return;
        if (!TryMapPoint(e, out int x, out int y)) return;

        _vnc.SendWheel(x, y, delta > 0);
        e.Handled = true;
    }

    private void Preview_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (!_vncMode || _vnc == null) return;

        // Esc 留给页面当返回键，不送进设备
        if (e.Key == VirtualKey.Escape) return;

        e.Handled = true;
        SendKeyToDevice(e.Key, true);
    }

    private void Preview_KeyUp(object sender, KeyRoutedEventArgs e)
    {
        if (!_vncMode || _vnc == null) return;
        if (e.Key == VirtualKey.Escape) return;

        e.Handled = true;
        SendKeyToDevice(e.Key, false);
    }

    private void SendPointer(int x, int y)
    {
        var client = _vnc;
        if (client == null) return;

        // 相同位置且按键状态没变就没有必要再发一次
        if (x == _lastPointerX && y == _lastPointerY) return;

        _lastPointerX = x;
        _lastPointerY = y;
        client.SendPointer(_pointerMask, x, y);
    }

    /// <summary>
    /// 把窗口里的点换算成画面像素。画面是 Uniform 拉伸的，四周有留白，
    /// 落在留白上的点击要丢掉，否则点在边框上会把设备点歪。
    /// </summary>
    private bool TryMapPoint(PointerRoutedEventArgs e, out int x, out int y)
    {
        x = 0;
        y = 0;

        var client = _vnc;
        if (client == null) return false;

        double aw = Preview.ActualWidth;
        double ah = Preview.ActualHeight;
        double iw = client.Width;
        double ih = client.Height;
        if (aw <= 0 || ah <= 0 || iw <= 0 || ih <= 0) return false;

        var p = e.GetCurrentPoint(Preview).Position;
        double scale = Math.Min(aw / iw, ah / ih);
        double dw = iw * scale;
        double dh = ih * scale;
        double ox = (aw - dw) / 2;
        double oy = (ah - dh) / 2;

        double rx = p.X - ox;
        double ry = p.Y - oy;
        if (rx < 0 || ry < 0 || rx > dw || ry > dh) return false;

        x = (int)Math.Clamp(rx / scale, 0, iw - 1);
        y = (int)Math.Clamp(ry / scale, 0, ih - 1);
        return true;
    }

    private static byte MaskOf(Microsoft.UI.Input.PointerPointProperties props)
    {
        byte mask = 0;
        if (props.IsLeftButtonPressed) mask |= 1;
        if (props.IsMiddleButtonPressed) mask |= 2;
        if (props.IsRightButtonPressed) mask |= 4;
        return mask;
    }

    private void SendKeyToDevice(VirtualKey key, bool down)
    {
        var client = _vnc;
        if (client == null) return;

        switch (key)
        {
            case VirtualKey.Shift:
                _shiftDown = down;
                client.SendKey(down, 0xFFE1);
                return;
            case VirtualKey.Control:
                _ctrlDown = down;
                client.SendKey(down, 0xFFE3);
                return;
            case VirtualKey.Menu:
                _altDown = down;
                client.SendKey(down, 0xFFE9);
                return;
            case VirtualKey.LeftWindows:
            case VirtualKey.RightWindows:
                _winDown = down;
                client.SendKey(down, 0xFFEB);
                return;
            case VirtualKey.CapitalLock:
                client.SendKey(down, 0xFFE5);
                return;
        }

        // 按住 Ctrl / Alt / Win 时不要再叠加大写：那是快捷键，不是要打大写字母
        bool upper = _shiftDown && !_ctrlDown && !_altDown && !_winDown;
        uint? sym = Keysym(key, upper);
        if (sym is uint s) client.SendKey(down, s);
    }

    /// <summary>Windows 虚拟键 → X11 keysym（RFB 键盘事件用的就是 keysym）。</summary>
    private static uint? Keysym(VirtualKey key, bool shift)
    {
        if (key >= VirtualKey.A && key <= VirtualKey.Z)
            return (uint)((shift ? 'A' : 'a') + (key - VirtualKey.A));

        if (key >= VirtualKey.Number0 && key <= VirtualKey.Number9)
        {
            int d = key - VirtualKey.Number0;
            return shift ? (uint)"!@#$%^&*("[d] : (uint)('0' + d);
        }

        if (key >= VirtualKey.NumberPad0 && key <= VirtualKey.NumberPad9)
            return (uint)(0xFFB0 + (key - VirtualKey.NumberPad0));

        if (key >= VirtualKey.F1 && key <= VirtualKey.F12)
            return (uint)(0xFFBE + (key - VirtualKey.F1));

        switch (key)
        {
            case VirtualKey.Enter: return 0xFF0D;
            case VirtualKey.Back: return 0xFF08;
            case VirtualKey.Tab: return 0xFF09;
            case VirtualKey.Escape: return 0xFF1B;
            case VirtualKey.Space: return 0x20;
            case VirtualKey.Left: return 0xFF51;
            case VirtualKey.Up: return 0xFF52;
            case VirtualKey.Right: return 0xFF53;
            case VirtualKey.Down: return 0xFF54;
            case VirtualKey.Home: return 0xFF50;
            case VirtualKey.End: return 0xFF57;
            case VirtualKey.PageUp: return 0xFF55;
            case VirtualKey.PageDown: return 0xFF56;
            case VirtualKey.Insert: return 0xFF63;
            case VirtualKey.Delete: return 0xFFFF;
            case VirtualKey.Add: return 0xFFAB;
            case VirtualKey.Subtract: return 0xFFAD;
            case VirtualKey.Multiply: return 0xFFAA;
            case VirtualKey.Divide: return 0xFFAF;
            case VirtualKey.Decimal: return 0xFFAE;
        }

        // OEM 标点：这些键在 VirtualKey 里没有名字，只有数值
        return (int)key switch
        {
            0xBA => (uint)(shift ? ':' : ';'),
            0xBB => (uint)(shift ? '+' : '='),
            0xBC => (uint)(shift ? '<' : ','),
            0xBD => (uint)(shift ? '_' : '-'),
            0xBE => (uint)(shift ? '>' : '.'),
            0xBF => (uint)(shift ? '?' : '/'),
            0xC0 => (uint)(shift ? '~' : '`'),
            0xDB => (uint)(shift ? '{' : '['),
            0xDC => (uint)(shift ? '|' : '\\'),
            0xDD => (uint)(shift ? '}' : ']'),
            0xDE => (uint)(shift ? '"' : '\''),
            _ => null,
        };
    }

    // ---- 统计与状态 ----

    private void UpdateStats(long grabMs, long decodeMs)
    {
        _framesInWindow++;
        double elapsed = _fpsWatch.Elapsed.TotalSeconds;
        if (elapsed >= 1.0)
        {
            _fps = _framesInWindow / elapsed;
            _framesInWindow = 0;
            _fpsWatch.Restart();
        }

        string fps = _fps > 0 ? $"{_fps:0.0} fps" : "— fps";
        StatsText.Text = _vncMode
            ? $"{_sourceWidth}×{_sourceHeight}   {fps}"
            : $"{_sourceWidth}×{_sourceHeight}   {fps}   取帧 {grabMs} ms   解码 {decodeMs} ms";
        StatsText.Visibility = Visibility.Visible;
    }

    private async Task StopAsync()
    {
        if (_closing) return;
        _closing = true;

        try { _cts?.Cancel(); } catch { }
        try { _vncCts?.Cancel(); } catch { }

        // VNC 的收帧循环阻塞在 Read 上，取消标记不会打断它 —— 直接关连接让它返回
        var vnc = _vnc;
        if (vnc != null)
        {
            try { vnc.Dispose(); } catch { }
        }

        var waiting = new List<Task>();
        if (_loop != null) waiting.Add(_loop);
        if (_vncTask != null) waiting.Add(_vncTask);
        if (waiting.Count > 0)
        {
            try { await Task.WhenAny(Task.WhenAll(waiting), Task.Delay(1500)); } catch { }
        }

        _vnc = null;

        var session = _session;
        _session = null;
        if (session != null)
        {
            await Task.Run(() => { try { session.Dispose(); } catch { } });
        }

        try { _vncBitmap?.Dispose(); } catch { }
        _vncBitmap = null;
        _vncSource = null;

        _loop = null;
        _vncTask = null;
        try { _cts?.Dispose(); } catch { }
        _cts = null;
        try { _vncCts?.Dispose(); } catch { }
        _vncCts = null;
    }

    // ---- 界面小工具 ----

    private void ShowEmpty(string text)
    {
        EmptyText.Text = text;
        EmptyPanel.Visibility = Visibility.Visible;
        if (DevActions is StackPanel hide2) hide2.Visibility = Visibility.Collapsed;
        Busy.IsActive = false;
        SaveBtn.IsEnabled = false;
    }

    private async Task ShowFatalAsync(string text)
    {
        try
        {
            await RunOnUiAsync(() =>
            {
                if (_closing) return Task.CompletedTask;
                EmptyText.Text = text;
                EmptyPanel.Visibility = Visibility.Visible;
                Busy.IsActive = false;
                SaveBtn.IsEnabled = false;
                StatsText.Visibility = Visibility.Collapsed;
                SetStatus("");
                return Task.CompletedTask;
            });
        }
        catch (Exception ex) { App.Log("实时屏幕：提示失败（忽略）: " + ex.Message); }
    }

    private void SetStatus(string text, int holdMs = 0)
    {
        if (string.IsNullOrEmpty(text))
        {
            // 循环每帧都会尝试清状态，带保持时间的提示要撑过这几帧
            if (DateTime.UtcNow < _statusHoldUntil) return;
            StatusText.Text = "";
            StatusText.Visibility = Visibility.Collapsed;
            return;
        }

        _statusHoldUntil = holdMs > 0 ? DateTime.UtcNow.AddMilliseconds(holdMs) : DateTime.MinValue;
        StatusText.Text = text;
        StatusText.Visibility = Visibility.Visible;
    }

    private Task RunOnUiAsync(Func<Task> action)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        bool queued = _dq.TryEnqueue(async () =>
        {
            try { await action(); tcs.TrySetResult(true); }
            catch (Exception ex) { tcs.TrySetException(ex); }
        });
        if (!queued) tcs.TrySetResult(false);
        return tcs.Task;
    }

    private static async Task SafeDelayAsync(int ms, CancellationToken ct)
    {
        try { await Task.Delay(ms, ct); } catch { }
    }

    private void UpdateTargetWidth()
    {
        double width = Preview.ActualWidth;
        if (width <= 0) return;

        // 多解一点：窗口拉大时不用立刻重解一次，缩小也只是多花一点解码时间
        int target = (int)Math.Round(width * 1.2);
        _targetWidth = Math.Clamp(target, 240, 1440);
    }

    // ---- 外形 ----

    /// <summary>
    /// 读一次机型，换算成圆角比例。读不到就不裁，直角也不难看，不值得为它挡住投屏。
    /// </summary>
    private async Task LoadShapeAsync()
    {
        try
        {
            var id = await Task.Run(() => DeveloperImage.DeviceIdentity(_udid));
            _shapeRatio = DeviceShape.CornerRatio(id.Type);
            if (_shapeRatio > 0) _dq.TryEnqueue(ApplyShape);
        }
        catch (Exception ex)
        {
            App.Log("实时屏幕：读取机型失败（忽略）: " + ex.Message);
        }
    }

    private void SetSourceSize(int width, int height)
    {
        if (_sourceWidth == width && _sourceHeight == height) return;
        _sourceWidth = width;
        _sourceHeight = height;
        ApplyShape();
    }

    /// <summary>
    /// 按 Uniform 的实际显示区域裁一个圆角。留白部分一起裁掉，等于把画面修成真机的外形；
    /// 认不出机型时清空裁剪，回到普通矩形。
    ///
    /// 用合成层的几何裁剪：WinUI 3 的 RectangleGeometry 只有 Rect，没有圆角半径，
    /// UIElement.Clip 这条路做不出圆角，只能走 visual.Clip。
    /// </summary>
    private void ApplyShape()
    {
        double ratio = _shapeRatio;
        double aw = Preview.ActualWidth;
        double ah = Preview.ActualHeight;

        var visual = ElementCompositionPreview.GetElementVisual(Preview);
        if (visual == null) return;

        if (ratio <= 0 || aw <= 0 || ah <= 0 || _sourceWidth <= 0 || _sourceHeight <= 0)
        {
            if (visual.Clip != null) visual.Clip = null;
            return;
        }

        double scale = Math.Min(aw / _sourceWidth, ah / _sourceHeight);
        double dw = _sourceWidth * scale;
        double dh = _sourceHeight * scale;
        double r = Math.Min(dw, dh) * ratio;

        var compositor = visual.Compositor;
        var geometry = compositor.CreateRoundedRectangleGeometry();
        geometry.Size = new Vector2((float)dw, (float)dh);
        geometry.CornerRadius = new Vector2((float)r, (float)r);
        geometry.Offset = new Vector2((float)((aw - dw) / 2), (float)((ah - dh) / 2));
        visual.Clip = compositor.CreateGeometricClip(geometry);
    }

    // ---- 交互 ----

    private void Preview_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateTargetWidth();
        // 布局过程里不要改渲染属性，排到下一轮再裁外形
        _dq.TryEnqueue(ApplyShape);
    }

    private void Back_Click(object sender, RoutedEventArgs e) => GoBack();

    private void Esc_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        GoBack();
    }

    private void Pause_Click(object sender, RoutedEventArgs e) => TogglePause();

    private void Pause_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        TogglePause();
    }

    private void TogglePause()
    {
        _paused = !_paused;
        PauseBtn.Content = _paused ? "继续" : "暂停";
        SetStatus(_paused ? "已暂停，点继续恢复。" : "");
    }

    private void Boost_Click(object sender, RoutedEventArgs e)
    {
        try { Frame.Navigate(typeof(MirrorBoostPage), _udid); }
        catch (Exception ex) { App.Log("打开高帧率说明失败（忽略）: " + ex.Message); }
    }

    private void Save_Click(object sender, RoutedEventArgs e) => _ = SaveFrameAsync();

    private void Save_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        _ = SaveFrameAsync();
    }

    private async Task SaveFrameAsync()
    {
        if (_vncMode)
        {
            await SaveVncFrameAsync();
            return;
        }

        var raw = _lastRaw;
        if (raw == null || raw.Length == 0) return;

        var (ext, label) = DetectImageFormat(raw);
        SaveBtn.IsEnabled = false;
        try
        {
            var picker = new FileSavePicker
            {
                SuggestedFileName = L.F("Mirror.F.3cb03f36", "屏幕-{0:yyyyMMdd-HHmmss}", "", DateTime.Now)
            };
            picker.FileTypeChoices.Add(label, new List<string> { ext });

            if (App.MainWindow != null)
            {
                var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);
                WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
            }

            var file = await picker.PickSaveFileAsync();
            if (file == null) return;

            using var stream = await file.OpenStreamForWriteAsync();
            stream.SetLength(0);
            await stream.WriteAsync(raw, 0, raw.Length);
            await stream.FlushAsync();
            SetStatus(L.T("Mirror.M:SetStatus.6879c3d8", "画面已保存。"), 3000);
        }
        catch (Exception ex)
        {
            App.Log("实时屏幕：保存画面失败: " + ex.Message);
            SetStatus(L.T("Mirror.M:SetStatus.50f25043", "保存失败，请稍后重试。"));
        }
        finally
        {
            SaveBtn.IsEnabled = _lastRaw != null;
        }
    }

    /// <summary>增强模式的画面是原始像素，存成 PNG 才能在别的软件里打开。</summary>
    private async Task SaveVncFrameAsync()
    {
        var bmp = _vncBitmap;
        if (bmp == null) return;

        SaveBtn.IsEnabled = false;
        try
        {
            var picker = new FileSavePicker
            {
                SuggestedFileName = L.F("Mirror.F.3cb03f36", "屏幕-{0:yyyyMMdd-HHmmss}", "", DateTime.Now)
            };
            picker.FileTypeChoices.Add("PNG 图片", new List<string> { ".png" });

            if (App.MainWindow != null)
            {
                var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);
                WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
            }

            var file = await picker.PickSaveFileAsync();
            if (file == null) return;

            using var stream = await file.OpenAsync(Windows.Storage.FileAccessMode.ReadWrite);
            stream.Size = 0;
            var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
            encoder.SetSoftwareBitmap(bmp);
            await encoder.FlushAsync();
            SetStatus(L.T("Mirror.M:SetStatus.6879c3d8", "画面已保存。"), 3000);
        }
        catch (Exception ex)
        {
            App.Log("实时屏幕：保存增强模式画面失败: " + ex.Message);
            SetStatus(L.T("Mirror.M:SetStatus.50f25043", "保存失败，请稍后重试。"));
        }
        finally
        {
            SaveBtn.IsEnabled = _vncBitmap != null;
        }
    }

    /// <summary>
    /// 设备给的字节到底是 PNG 还是 TIFF，按文件头判断：
    /// iOS 9 以后是 PNG，iOS 8 及更早是 TIFF。扩展名写错会在看图软件里打不开。
    /// </summary>
    private static (string Ext, string Label) DetectImageFormat(byte[] data)
    {
        if (data.Length >= 4 && data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47)
            return (".png", "PNG 图片");
        if (data.Length >= 3 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF)
            return (".jpg", "JPEG 图片");
        if (data.Length >= 4 &&
            ((data[0] == 0x49 && data[1] == 0x49 && data[2] == 0x2A) ||
             (data[0] == 0x4D && data[1] == 0x4D && data[2] == 0x00)))
            return (".tiff", "TIFF 图片");
        return (".png", "图片");
    }

    private void GoBack()
    {
        if (IsDetached)
        {
            HostWindow?.Close();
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
