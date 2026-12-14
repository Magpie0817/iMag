using iMag.Services.DeviceSupport;
using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using iMag.Services;
using iMag.Services.Mirror;
using Microsoft.Win32;

namespace iMag.MirrorApp;

/// <summary>
/// 一个窗口两条通道，由顶栏的「高帧率」切换：
///
/// 默认走设备的截图服务（com.apple.mobile.screenshotr），免安装、免越狱，
/// 代价是每帧都由设备端编码一张 PNG，实测 6 到 12 fps，只能看不能操作。
///
/// 增强模式走设备上 VNC 插件开的 5900 端口（越狱后装插件才有），
/// 帧率 20 到 30 fps，并且鼠标键盘事件能反向送进设备。
/// </summary>
public partial class MainWindow : Window
{
    private readonly string _udid = LaunchArgs.Udid;

    private CancellationTokenSource? _cts;
    private ScreenMirrorSession? _session;
    private VncClient? _vnc;
    private bool _vncMode;
    private bool _paused;
    private bool _closing;
    private bool _starting;

    // 画面旋转 90 度（竖屏机器横过来看），只动呈现，不动采集
    private bool _rotated;

    // 全屏：无边框 + 最大化，退出时还原原来的窗口样式
    private bool _fullScreen;
    private WindowState _stateBeforeFull;
    private WindowStyle _styleBeforeFull;
    private ResizeMode _resizeBeforeFull;

    // VNC 收帧在后台线程，上屏必须合并：UI 还没画完时新的帧直接丢
    private int _renderQueued;

    private WriteableBitmap? _vncBitmap;
    private byte[]? _lastRaw;
    private int _sourceWidth;
    private int _sourceHeight;
    private double _shapeRatio;
    private int _targetWidth = 480;
    private int _failStreak;
    private bool _triedServerImage;

    private long _framesInWindow;
    private double _fps;
    private readonly Stopwatch _fpsWatch = Stopwatch.StartNew();

    private DateTime _statusHoldUntil = DateTime.MinValue;
    private readonly DispatcherTimer _statusTimer = new() { Interval = TimeSpan.FromMilliseconds(400) };

    // 指针与修饰键状态
    private bool _pointerDown;
    private byte _pointerMask;
    private int _lastPointerX = -1;
    private int _lastPointerY = -1;
    private bool _shiftDown;
    private bool _ctrlDown;
    private bool _altDown;
    private bool _winDown;

    public MainWindow()
    {
        InitializeComponent();
        FitToScreen();
        _statusTimer.Tick += (_, _) =>
        {
            if (DateTime.Now >= _statusHoldUntil) StatusText.Text = "";
        };
        _statusTimer.Start();
    }

    /// <summary>
    /// 默认尺寸按工作区收一收。XAML 里的 1040×820 是按 100% 缩放写的，
    /// 125% 缩放下会折成 1300 物理像素，小屏笔记本上窗口会顶出屏幕，
    /// 底部状态行和右端按钮都看不见。
    /// </summary>
    private void FitToScreen()
    {
        Rect area = SystemParameters.WorkArea;
        Width = Math.Min(Width, Math.Max(area.Width - 60, 640));
        Height = Math.Min(Height, Math.Max(area.Height - 60, 460));
    }

    // ------------------------------------------------------------------ 生命周期

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        UpdateTargetWidth();
        await LoadDeviceIdentityAsync();
        await StartCaptureAsync();
    }

    private void Window_Closing(object sender, System.ComponentModel.CancelEventArgs e)
    {
        _closing = true;
        try { _cts?.Cancel(); } catch { }
        try { _vnc?.Dispose(); } catch { }
        try { _session?.Dispose(); } catch { }
        HostLog.Write("窗口关闭");
    }

    // ------------------------------------------------------------------ 截图通道

    /// <summary>
    /// 建立截图会话。只有「设备暂时不在」才值得每两秒重试；
    /// 缺镜像、镜像版本不对、系统根本没这个服务，重试只是空转，直接把原因和下一步摆出来。
    /// </summary>
    private async Task StartCaptureAsync()
    {
        if (_starting || _closing || _session != null) return;
        _starting = true;
        try
        {
            while (!_closing)
            {
                ShowHint("正在连接设备…");
                SetStatus("正在建立会话");

                var info = new MirrorOpenInfo();
                string udid = _udid;
                var session = await Task.Run(() => ScreenMirrorSession.Open(udid, info));

                if (_closing)
                {
                    try { session?.Dispose(); } catch { }
                    return;
                }

                if (session != null)
                {
                    _session = session;
                    _failStreak = 0;
                    _cts = new CancellationTokenSource();
                    var token = _cts.Token;
                    _ = Task.Run(() => CaptureLoopAsync(session, token));
                    return;
                }

                HostLog.Write("会话未建立，原因 " + info.Failure + "，" + info.Detail);
                ClearHint();

                switch (info.Failure)
                {
                    case MirrorOpenFailure.DeviceGone:
                        ShowHint("等待设备画面。请确认设备已连接、已完成信任并已解锁。");
                        await Task.Delay(2000);
                        continue;

                    case MirrorOpenFailure.NeedDeveloperImage:
                    case MirrorOpenFailure.ImageMismatch:
                        // 先问一句服务器：有对应版本的镜像就顺手取回来，用户不用自己去翻 Xcode。
                        // 只试一次 —— 服务器也没有的时候，再重试多少次都是一样的结果。
                        if (!_triedServerImage && !string.IsNullOrEmpty(info.DeviceVersion))
                        {
                            _triedServerImage = true;
                            ShowHint("正在准备 iOS " + info.DeviceVersion + " 的开发者镜像，首次使用需要下载，请稍等…");
                            var (fetched, _) = await DeveloperImage.FetchFromServerAsync(info.DeviceVersion);
                            if (fetched)
                            {
                                ClearHint();
                                continue;
                            }
                        }

                        ShowImageNotice(info.DeviceVersion, info.ImageVersion);
                        return;

                    default:
                        ShowHint("设备没有提供截图服务。iOS 17 及以后已移除该服务，只能用右上角的高帧率；"
                                 + "iOS 16 及以后还需要在设置里打开开发者模式。");
                        SetStatus("");
                        return;
                }
            }
        }
        finally
        {
            _starting = false;
        }
    }

    /// <summary>取帧 → 解码 → 上屏。三者串行，天然有背压，不会越取越积压。</summary>
    private async Task CaptureLoopAsync(ScreenMirrorSession session, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && !_closing)
        {
            if (_paused)
            {
                try { await Task.Delay(120, ct); } catch (OperationCanceledException) { return; }
                continue;
            }

            byte[]? raw = null;
            long grabMs = 0;
            string detail = "";

            try
            {
                await Task.Run(() => { raw = session.GrabRaw(out grabMs, out detail); }, ct);
            }
            catch (OperationCanceledException) { return; }

            if (ct.IsCancellationRequested || _closing) return;

            if (raw == null || raw.Length == 0)
            {
                _failStreak++;
                HostLog.Write("取帧失败（连续 " + _failStreak + " 次）：" + detail);

                // 连续失败说明这条会话已经不可用（拔线、锁屏、镜像掉了）：
                // 回收会话，回到「等待设备」重新建立，而不是无限打日志
                if (_failStreak >= 6)
                {
                    await Dispatcher.InvokeAsync(() =>
                    {
                        if (_closing) return;
                        ShowHint("等待设备画面。请确认设备已连接、已完成信任并已解锁。");
                    });
                    await RestartCaptureAsync();
                    return;
                }

                try { await Task.Delay(400, ct); } catch (OperationCanceledException) { return; }
                continue;
            }

            _failStreak = 0;

            var sw = Stopwatch.StartNew();
            int width = _targetWidth;
            var bitmap = ScreenDecoder.Decode(raw, width, out int srcW, out int srcH);
            long decodeMs = sw.ElapsedMilliseconds;

            if (bitmap == null) continue;

            await Dispatcher.InvokeAsync(() =>
            {
                if (_closing) return;
                _lastRaw = raw;
                Preview.Source = bitmap;
                SetSourceSize(srcW, srcH);
                ClearHint();
                SetShotButtonsEnabled(true);
                UpdateStats(grabMs, decodeMs);
            });
        }
    }

    /// <summary>会话失效后重建：丢掉旧的，回到 StartCaptureAsync 的循环里重试。</summary>
    private async Task RestartCaptureAsync()
    {
        try { _session?.Dispose(); } catch { }
        _session = null;

        if (_closing) return;
        await Task.Delay(1500);
        if (_closing) return;

        _starting = false;   // 允许重新进入
        await StartCaptureAsync();
    }

    // ------------------------------------------------------------------ 增强模式

    private async void Boost_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new BoostWindow(_udid) { Owner = this };
        if (dialog.ShowDialog() != true) return;

        await SwitchToVncAsync(dialog.Port, dialog.Password, dialog.UseWifi);
    }

    /// <summary>切到 VNC：先停截图，连上再换画面；连不上就退回去继续截图，别把界面留在半路。</summary>
    private async Task SwitchToVncAsync(int port, string password, bool wifi)
    {
        SetStatus("正在连接增强模式…");
        ShowHint("正在连接设备上的 VNC 服务…");

        try { _cts?.Cancel(); } catch { }
        try { _session?.Dispose(); } catch { }
        _session = null;

        string detail = "";
        string udid = _udid;
        var client = await Task.Run(() => VncClient.Connect(udid, wifi ? "1" : "", port, password, out detail));

        if (_closing)
        {
            try { client?.Dispose(); } catch { }
            return;
        }

        if (client == null)
        {
            HostLog.Write("VNC 连接失败 " + detail);
            ShowHint("连不上增强模式。请确认插件已启动、端口与密码填写正确。");
            SetStatus("");
            await Task.Delay(600);
            await StartCaptureAsync();
            return;
        }

        _vnc = client;
        _vncMode = true;
        client.Updated += OnVncUpdated;

        ModeBadgeText.Text = wifi ? "增强模式｜Wi-Fi" : "增强模式｜USB";
        ModeBadge.Visibility = Visibility.Visible;
        SetStatus("");
        ClearHint();

        // 收帧循环要有自己的取消源：截图那条已经被取消掉了，直接复用它会让循环立刻退出
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        _ = Task.Run(() =>
        {
            try { client.RunLoop(ct); }
            catch (OperationCanceledException) { }
            catch (Exception ex) { HostLog.Write("VNC 收帧循环结束：" + ex.Message); }
        });
    }

    /// <summary>收帧线程每拿到一帧就调这里。合并排队：上一帧还没画完，这一帧直接丢。</summary>
    private void OnVncUpdated()
    {
        if (_paused || _closing) return;
        if (Interlocked.Exchange(ref _renderQueued, 1) == 1) return;

        Dispatcher.BeginInvoke(new Action(() =>
        {
            Volatile.Write(ref _renderQueued, 0);
            RenderVnc();
        }), DispatcherPriority.Render);
    }

    /// <summary>
    /// VNC 的帧缓冲就是 B,G,R,X，可以直接当 Bgra32 灌进 WriteableBitmap。
    /// 位图复用：每帧新建一张 12 MB 的位图，几秒钟就能把内存顶爆。
    /// </summary>
    private void RenderVnc()
    {
        var client = _vnc;
        if (client == null || _closing) return;

        int w = client.Width;
        int h = client.Height;
        var buffer = client.FrameBuffer;
        if (w <= 0 || h <= 0 || buffer.Length < w * h * 4) return;

        try
        {
            if (_vncBitmap == null || _vncBitmap.PixelWidth != w || _vncBitmap.PixelHeight != h)
            {
                _vncBitmap = new WriteableBitmap(w, h, 96, 96, PixelFormats.Bgra32, null);
                Preview.Source = _vncBitmap;
            }

            _vncBitmap.WritePixels(new Int32Rect(0, 0, w, h), buffer, w * 4, 0);
            SetSourceSize(w, h);
            ClearHint();
            SetShotButtonsEnabled(true);
            UpdateStats(0, 0);
        }
        catch (Exception ex)
        {
            HostLog.Write("上屏失败：" + ex.Message);
        }
    }

    // ------------------------------------------------------------------ 反向操作

    private void Preview_MouseDown(object sender, MouseButtonEventArgs e)
    {
        Preview.Focus();
        if (!_vncMode || _vnc == null) return;
        if (!TryMapPoint(e.GetPosition(Preview), out int x, out int y)) return;

        _pointerMask = MaskOf(e.ChangedButton);
        _pointerDown = true;
        Preview.CaptureMouse();
        SendPointer(x, y);
        e.Handled = true;
    }

    private void Preview_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_vncMode || _vnc == null || !_pointerDown) return;
        if (!TryMapPoint(e.GetPosition(Preview), out int x, out int y)) return;

        SendPointer(x, y);
        e.Handled = true;
    }

    private void Preview_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_vncMode || _vnc == null || !_pointerDown) return;

        _pointerDown = false;
        _pointerMask = 0;
        if (TryMapPoint(e.GetPosition(Preview), out int x, out int y)) SendPointer(x, y);
        Preview.ReleaseMouseCapture();
        e.Handled = true;
    }

    private void Preview_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (!_vncMode || _vnc == null || e.Delta == 0) return;
        if (!TryMapPoint(e.GetPosition(Preview), out int x, out int y)) return;

        _vnc.SendWheel(x, y, e.Delta > 0);
        e.Handled = true;
    }

    private static byte MaskOf(MouseButton button) => button switch
    {
        MouseButton.Left => (byte)1,
        MouseButton.Middle => (byte)2,
        MouseButton.Right => (byte)4,
        _ => (byte)0,
    };

    private void SendPointer(int x, int y)
    {
        var client = _vnc;
        if (client == null) return;

        // 位置和按键都没变就不用再发一遍，省掉大量重复的移动事件
        if (x == _lastPointerX && y == _lastPointerY) return;

        _lastPointerX = x;
        _lastPointerY = y;
        client.SendPointer(_pointerMask, x, y);
    }

    /// <summary>
    /// 窗口坐标 → 画面像素。画面是 Uniform 拉伸的，四周有留白，
    /// 落在留白上的点要丢掉，否则点在边框上会把设备点歪。
    /// </summary>
    private bool TryMapPoint(Point point, out int x, out int y)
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

        double scale = Math.Min(aw / iw, ah / ih);
        double dw = iw * scale;
        double dh = ih * scale;
        double ox = (aw - dw) / 2;
        double oy = (ah - dh) / 2;

        double rx = point.X - ox;
        double ry = point.Y - oy;
        if (rx < 0 || ry < 0 || rx > dw || ry > dh) return false;

        x = (int)Math.Min(Math.Max(rx / scale, 0), iw - 1);
        y = (int)Math.Min(Math.Max(ry / scale, 0), ih - 1);
        return true;
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        // 快捷键只在不做反向操作时生效，VNC 模式下键盘要原样送进设备
        if (!_vncMode)
        {
            bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;

            if (e.Key == Key.F11)
            {
                ToggleFullScreen();
                e.Handled = true;
                return;
            }
            if (e.Key == Key.R)
            {
                Rotate_Click(this, new RoutedEventArgs());
                e.Handled = true;
                return;
            }
            if (e.Key == Key.Space)
            {
                Pause_Click(this, new RoutedEventArgs());
                e.Handled = true;
                return;
            }
            if (ctrl && e.Key == Key.S)
            {
                ShotToFile_Click(this, new RoutedEventArgs());
                e.Handled = true;
                return;
            }
            if (ctrl && e.Key == Key.C)
            {
                ShotToClip_Click(this, new RoutedEventArgs());
                e.Handled = true;
                return;
            }
        }

        if (e.Key == Key.Escape)
        {
            // 全屏时先退出全屏，再按一次才关窗口
            if (_fullScreen) ToggleFullScreen();
            else Close();
            e.Handled = true;
            return;
        }

        if (!_vncMode || _vnc == null) return;

        int vk = KeyInterop.VirtualKeyFromKey(e.Key);
        if (vk == 0) return;

        SendKeyToDevice(vk, true);
        e.Handled = true;
    }

    private void Window_PreviewKeyUp(object sender, KeyEventArgs e)
    {
        if (!_vncMode || _vnc == null) return;
        if (e.Key == Key.Escape) return;

        int vk = KeyInterop.VirtualKeyFromKey(e.Key);
        if (vk == 0) return;

        SendKeyToDevice(vk, false);
        e.Handled = true;
    }

    private void SendKeyToDevice(int vk, bool down)
    {
        var client = _vnc;
        if (client == null) return;

        switch (vk)
        {
            case 0x10: _shiftDown = down; client.SendKey(down, 0xFFE1); return;   // Shift
            case 0x11: _ctrlDown = down; client.SendKey(down, 0xFFE3); return;    // Ctrl
            case 0x12: _altDown = down; client.SendKey(down, 0xFFE9); return;     // Alt
            case 0x5B:                                                            // 左 Win
            case 0x5C: _winDown = down; client.SendKey(down, 0xFFEB); return;     // 右 Win
            case 0x14: client.SendKey(down, 0xFFE5); return;                      // CapsLock
        }

        // 按住 Ctrl / Alt / Win 时不再叠加大写：那是快捷键，不是要打大写字母
        bool upper = _shiftDown && !_ctrlDown && !_altDown && !_winDown;
        uint? symbol = Keysym(vk, upper);
        if (symbol is uint s) client.SendKey(down, s);
    }

    /// <summary>Win32 虚拟键 → X11 keysym（RFB 键盘事件送的就是 keysym）。</summary>
    private static uint? Keysym(int vk, bool shift)
    {
        if (vk >= 0x41 && vk <= 0x5A)                       // A-Z
            return (uint)((shift ? 'A' : 'a') + (vk - 0x41));

        if (vk >= 0x30 && vk <= 0x39)                       // 主键盘数字
        {
            int digit = vk - 0x30;
            return shift ? (uint)"!@#$%^&*("[digit] : (uint)('0' + digit);
        }

        if (vk >= 0x60 && vk <= 0x69)                       // 小键盘数字
            return (uint)(0xFFB0 + (vk - 0x60));

        if (vk >= 0x70 && vk <= 0x7B)                       // F1-F12
            return (uint)(0xFFBE + (vk - 0x70));

        switch (vk)
        {
            case 0x0D: return 0xFF0D;   // Enter
            case 0x08: return 0xFF08;   // Backspace
            case 0x09: return 0xFF09;   // Tab
            case 0x1B: return 0xFF1B;   // Esc
            case 0x20: return 0x20;     // Space
            case 0x25: return 0xFF51;   // ←
            case 0x26: return 0xFF52;   // ↑
            case 0x27: return 0xFF53;   // →
            case 0x28: return 0xFF54;   // ↓
            case 0x24: return 0xFF50;   // Home
            case 0x23: return 0xFF57;   // End
            case 0x21: return 0xFF55;   // PageUp
            case 0x22: return 0xFF56;   // PageDown
            case 0x2D: return 0xFF63;   // Insert
            case 0x2E: return 0xFFFF;   // Delete
            case 0x6B: return 0xFFAB;   // 小键盘 +
            case 0x6D: return 0xFFAD;   // 小键盘 -
            case 0x6A: return 0xFFAA;   // 小键盘 *
            case 0x6F: return 0xFFAF;   // 小键盘 /
            case 0x6E: return 0xFFAE;   // 小键盘 .
        }

        // OEM 标点：这些键没有名字，只有数值
        return vk switch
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

    // ------------------------------------------------------------------ 顶栏动作

    private void Pause_Click(object sender, RoutedEventArgs e)
    {
        _paused = !_paused;
        PauseBtn.Content = _paused ? "继续" : "暂停";
        SetStatus(_paused ? "已暂停" : "");
        if (!_paused && _vncMode) RenderVnc();
    }

    /// <summary>截图固定落到「图片\iMag 截图」，不弹保存框：连着点几下不用每次选路径。</summary>
    private static string ShotsFolder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "iMag 截图");

    private void ShotToFile_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var raw = _vncMode ? null : _lastRaw;
            var frame = CurrentFrame();

            if (frame == null && (raw == null || raw.Length == 0))
            {
                SetStatus("还没有可保存的画面", 3000);
                return;
            }

            Directory.CreateDirectory(ShotsFolder);
            string name = "iMag-" + DateTime.Now.ToString("yyMMdd-HHmmss-fff");

            string path;
            if (raw != null && raw.Length > 0)
            {
                // 设备给的字节可能是 PNG 也可能是 TIFF，扩展名跟着魔数走，别写一个名不副实的文件
                path = Path.Combine(ShotsFolder, name + ScreenDecoder.ExtensionOf(raw));
                File.WriteAllBytes(path, raw);
            }
            else
            {
                path = Path.Combine(ShotsFolder, name + ".png");
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(frame!));
                using var fs = File.Create(path);
                encoder.Save(fs);
            }

            SetStatus("已保存到 iMag 截图", 3000);
            HostLog.Write("画面已保存到 " + path);
        }
        catch (Exception ex)
        {
            HostLog.Write("保存失败: " + ex.Message);
            SetStatus("保存失败", 4000);
        }
    }

    private void ShotToClip_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var frame = CurrentFrame();
            if (frame == null)
            {
                SetStatus("还没有可复制的画面", 3000);
                return;
            }

            Clipboard.SetImage(frame);
            Clipboard.Flush();          // 不刷新的话，本程序一关剪贴板里就空了
            SetStatus("已复制到剪贴板", 3000);
        }
        catch (Exception ex)
        {
            HostLog.Write("复制到剪贴板失败: " + ex.Message);
            SetStatus("复制失败", 4000);
        }
    }

    private void OpenShots_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(ShotsFolder);
            Process.Start(new ProcessStartInfo("explorer.exe", "\"" + ShotsFolder + "\"")
            {
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            HostLog.Write("打开截图目录失败（忽略）: " + ex.Message);
            SetStatus("打不开截图目录", 4000);
        }
    }

    /// <summary>当前画面。VNC 通道的位图已经解码好了，截图通道要现解一次设备给的原始字节。</summary>
    private BitmapSource? CurrentFrame()
    {
        if (_vncMode) return _vncBitmap;

        var raw = _lastRaw;
        if (raw == null || raw.Length == 0) return null;

        try
        {
            using var ms = new MemoryStream(raw);
            var frame = BitmapFrame.Create(ms, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            frame.Freeze();
            return frame;
        }
        catch (Exception ex)
        {
            HostLog.Write("解码画面失败（忽略）: " + ex.Message);
            return null;
        }
    }

    private void SetShotButtonsEnabled(bool on)
    {
        ShotToFileBtn.IsEnabled = on;
        ShotToClipBtn.IsEnabled = on;
    }

    private void FullScreen_Click(object sender, RoutedEventArgs e) => ToggleFullScreen();

    private void ToggleFullScreen()
    {
        if (!_fullScreen)
        {
            _stateBeforeFull = WindowState;
            _styleBeforeFull = WindowStyle;
            _resizeBeforeFull = ResizeMode;

            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            // 已经是最大化时先回普通：无边框直接最大化会留着任务栏那一条
            if (WindowState == WindowState.Maximized) WindowState = WindowState.Normal;
            WindowState = WindowState.Maximized;
            _fullScreen = true;
        }
        else
        {
            WindowStyle = _styleBeforeFull;
            ResizeMode = _resizeBeforeFull;
            WindowState = _stateBeforeFull;
            _fullScreen = false;
        }
    }

    private void Rotate_Click(object sender, RoutedEventArgs e)
    {
        _rotated = !_rotated;
        Preview.LayoutTransform = _rotated ? new RotateTransform(90) : Transform.Identity;
        ApplyShape();
        SetStatus(_rotated ? "已横过来" : "", 2000);
    }

    private async void PickImage_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            // 用「选文件」而不是「选文件夹」：用户手上就是一个 dmg，让他指着那个文件更不容易选错层级；
            // 签名文件按约定就放在 dmg 旁边，取目录就够了。
            var dialog = new OpenFileDialog
            {
                Title = "选择开发者镜像（DeveloperDiskImage.dmg）",
                Filter = "开发者镜像|*.dmg|所有文件|*.*",
                CheckFileExists = true,
            };

            string? saved = DeveloperImage.SavedFolder;
            if (!string.IsNullOrEmpty(saved) && Directory.Exists(saved))
                dialog.InitialDirectory = saved;

            if (dialog.ShowDialog(this) != true) return;

            string? folder = Path.GetDirectoryName(dialog.FileName);
            if (string.IsNullOrEmpty(folder)) return;

            DeveloperImage.SaveFolder(folder);
            HintButtons.Visibility = Visibility.Collapsed;
            SetStatus("正在挂载开发者镜像…");
            await StartCaptureAsync();
        }
        catch (Exception ex)
        {
            HostLog.Write("选择镜像文件夹失败（忽略）: " + ex.Message);
            SetStatus("打开文件选择器失败", 4000);
        }
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        try { DeveloperImage.OpenFolder(); }
        catch (Exception ex) { HostLog.Write("打开镜像目录失败（忽略）: " + ex.Message); }
    }

    // ------------------------------------------------------------------ 提示与统计

    private void ShowHint(string text)
    {
        HintText.Text = text;
        HintPanel.Visibility = Visibility.Visible;
        SetShotButtonsEnabled(false);
    }

    private void ClearHint() => HintPanel.Visibility = Visibility.Collapsed;

    /// <summary>缺镜像 / 版本不对：说明要准备什么，并给出选择目录的入口。</summary>
    private void ShowImageNotice(string? deviceVersion, string? imageVersion)
    {
        string device = string.IsNullOrEmpty(deviceVersion) ? "这台设备" : "这台设备（iOS " + deviceVersion + "）";

        HintText.Text = imageVersion == null
            ? device + " 的截图服务需要先挂载开发者镜像。\n"
              + "把 DeveloperDiskImage.dmg 和 DeveloperDiskImage.dmg.signature 放进同一个文件夹后选择它；\n"
              + "镜像版本必须和系统版本一致，否则设备会拒绝挂载。"
            : device + " 与找到的镜像（" + imageVersion + "）版本对不上，设备拒绝了挂载。\n"
              + "请换成 iOS " + (deviceVersion ?? "对应版本") + " 的 DeveloperDiskImage.dmg 与 .signature。";

        HintPanel.Visibility = Visibility.Visible;
        HintButtons.Visibility = Visibility.Visible;
        PickImageBtn.Visibility = Visibility.Visible;
        SetShotButtonsEnabled(false);
        SetStatus("");
    }

    private void SetStatus(string text, int holdMs = 0)
    {
        StatusText.Text = text;
        _statusHoldUntil = holdMs > 0 ? DateTime.Now.AddMilliseconds(holdMs) : DateTime.MinValue;
    }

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

        string fps = _fps > 0 ? _fps.ToString("0.0") + " fps" : "— fps";
        StatsText.Text = _vncMode
            ? _sourceWidth + "×" + _sourceHeight + "   " + fps
            : _sourceWidth + "×" + _sourceHeight + "   " + fps + "   取帧 " + grabMs + " ms   解码 " + decodeMs + " ms";
    }

    // ------------------------------------------------------------------ 外形与尺寸

    private async Task LoadDeviceIdentityAsync()
    {
        try
        {
            string udid = _udid;
            var identity = await Task.Run(() => DeveloperImage.DeviceIdentity(udid));

            if (!string.IsNullOrEmpty(identity.Type) || !string.IsNullOrEmpty(identity.Version))
            {
                DeviceText.Text = (identity.Type ?? "") + (string.IsNullOrEmpty(identity.Version) ? "" : " ｜ iOS " + identity.Version);
            }

            _shapeRatio = DeviceShape.CornerRatio(identity.Type);
            ApplyShape();
        }
        catch (Exception ex)
        {
            HostLog.Write("读取机型失败（忽略）: " + ex.Message);
        }
    }

    private void UpdateTargetWidth()
    {
        double width = Preview.ActualWidth;
        if (width <= 0) return;

        // 多解一点：窗口拉大时不用立刻重解一次，缩小也只是多花一点解码时间
        _targetWidth = (int)Math.Min(Math.Max(Math.Round(width * 1.2), 240), 1440);
    }

    private void Preview_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateTargetWidth();
        ApplyShape();
    }

    private void SetSourceSize(int width, int height)
    {
        if (_sourceWidth == width && _sourceHeight == height) return;
        _sourceWidth = width;
        _sourceHeight = height;
        ApplyShape();
    }

    /// <summary>
    /// 按 Uniform 的实际显示区域裁一个圆角：留白一起裁掉，画面就修成了真机的外形。
    /// 认不出机型时清掉裁剪，宁可直角也不要把画面切掉一块。
    /// </summary>
    private void ApplyShape()
    {
        double ratio = _shapeRatio;
        double aw = Preview.ActualWidth;
        double ah = Preview.ActualHeight;

        // 旋转后控件的布局尺寸已经换过，按原来的宽高算出来的圆角框会错位，横屏就不裁了
        if (_rotated || ratio <= 0 || aw <= 0 || ah <= 0 || _sourceWidth <= 0 || _sourceHeight <= 0)
        {
            if (Preview.Clip != null) Preview.Clip = null;
            return;
        }

        double scale = Math.Min(aw / _sourceWidth, ah / _sourceHeight);
        double dw = _sourceWidth * scale;
        double dh = _sourceHeight * scale;
        double radius = Math.Min(dw, dh) * ratio;

        Preview.Clip = new RectangleGeometry(
            new Rect((aw - dw) / 2, (ah - dh) / 2, dw, dh), radius, radius);
    }
}
