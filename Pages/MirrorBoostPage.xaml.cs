using System;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using Windows.Storage;
using iMag.Services;
using iMag.Services.Mirror;

namespace iMag.Pages;

/// <summary>
/// 高帧率与反向控制：引导用户越狱后装 VNC 插件，然后带着端口 / 密码进实时屏幕。
///
/// 这一页只做三件事：检测当前设备的越狱状态与插件端口、把参数存下来、跳转到实时屏幕。
/// 真正的画面与操作都在 <see cref="MirrorPage"/> 里，避免两套投屏代码各写一半。
/// </summary>
public sealed partial class MirrorBoostPage : Page
{
    /// <summary>端口存本地设置：用户装好插件后每次进来不用重填。</summary>
    private const string PortKey = "VncPort";
    private const int DefaultPort = 5900;

    private string _udid = "";
    private bool _started;
    private bool _checking;

    public MirrorBoostPage()
    {
        InitializeComponent();
        Loaded += OnLoaded;
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _udid = e.Parameter as string ?? "";
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_started) return;
        _started = true;

        _udid = _udid.Length > 0 ? _udid : (App.SelectedDeviceUdid ?? "");
        if (_udid.Length == 0)
        {
            DeviceText.Text = "没有选择设备。请先在设备列表里点一台已连接的设备。";
            JailbreakText.Text = "—";
            PluginText.Text = "—";
            ConnectBtn.IsEnabled = false;
            CheckBtn.IsEnabled = false;
            return;
        }

        string kind = DeviceEnumerator.KindOf(_udid) == DeviceConnectionKind.Network ? "Wi-Fi" : "USB";
        DeviceText.Text = L.F("MirrorBoost.F.330c4eaa", "UDID {0}，{1} 连接", "", Shorten(_udid), kind);

        PortBox.Text = LoadPort().ToString();
        _ = CheckAsync();
    }

    // ---- 检测 ----

    private async Task CheckAsync()
    {
        if (_checking || _udid.Length == 0) return;
        _checking = true;
        CheckBtn.IsEnabled = false;
        ConnectBtn.IsEnabled = false;
        JailbreakText.Text = "检测中…";
        PluginText.Text = "检测中…";
        SetStatus("");

        try
        {
            int port = ParsePort();

            var jb = await Task.Run(() =>
            {
                try
                {
                    if (JailbreakDetector.TryGetCached(_udid, out var cached)) return cached;
                    return JailbreakDetector.Detect(_udid);
                }
                catch (Exception ex)
                {
                    App.Log("增强模式：越狱检测失败 " + ex.Message);
                    return null;
                }
            });

            if (jb == null)
            {
                JailbreakText.Text = "无法判断，设备可能未解锁或已断开";
            }
            else
            {
                JailbreakText.Text = string.IsNullOrEmpty(jb.Detail) ? jb.Text : $"{jb.Text}，{jb.Detail}";
            }

            bool ok = false;
            string detail = "";
            if (port > 0)
            {
                (ok, detail) = await Task.Run(() =>
                {
                    // 只探一次连接：能开起来就说明设备上真有程序在监听这个端口
                    using var tunnel = UsbTunnel.Open(_udid, (ushort)port, out var d);
                    return (tunnel != null, d);
                });
            }

            if (port <= 0)
            {
                PluginText.Text = "端口填写不正确";
            }
            else if (ok)
            {
                PluginText.Text = L.F("MirrorBoost.F.517eb0e9", "端口 {0} 已响应，VNC 服务正在运行", "", port);
            }
            else
            {
                PluginText.Text = L.F("MirrorBoost.F.62840128", "端口 {0} 无响应，插件未安装、未启动，或端口被改过", "", port);
                App.Log("增强模式：端口探测失败 " + detail);
            }

            if (ok)
                SetStatus(L.T("MirrorBoost.M:SetStatus.b77a7a65", "已经能连上增强模式，点上面的按钮开始。"));
            else
                SetStatus(L.T("MirrorBoost.M:SetStatus.7b66a8b9", "还没有检测到 VNC 服务。按下面步骤装好插件后，再点重新检测。"));
        }
        finally
        {
            _checking = false;
            CheckBtn.IsEnabled = true;
            ConnectBtn.IsEnabled = _udid.Length > 0;
        }
    }

    private void Check_Click(object sender, RoutedEventArgs e) => _ = CheckAsync();

    private void Back_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (Frame is null) return;
            if (Frame.CanGoBack) Frame.GoBack();
            else Frame.Navigate(typeof(ToolboxPage));
        }
        catch (Exception ex) { App.Log("增强模式：返回失败（忽略）: " + ex.Message); }
    }

    // ---- 连接 ----

    private void Connect_Click(object sender, RoutedEventArgs e)
    {
        if (_udid.Length == 0) return;

        int port = ParsePort();
        if (port <= 0)
        {
            SetStatus(L.T("MirrorBoost.M:SetStatus.a11a8e5e", "端口填写不正确，VNC 默认是 5900。"));
            return;
        }

        SavePort(port);
        string wifi = (WifiBox.Text ?? "").Trim();

        try
        {
            Frame.Navigate(typeof(MirrorPage),
                new MirrorArgs(_udid, port, PasswordBox.Password ?? "", wifi));
            TrimBackStack();
        }
        catch (Exception ex)
        {
            App.Log("增强模式：打开实时屏幕失败 " + ex.Message);
            SetStatus(L.T("MirrorBoost.M:SetStatus.70637d87", "打开实时屏幕失败，请稍后重试。"));
        }
    }

    /// <summary>
    /// 去掉回退栈里的本页与旧的投屏页：从增强模式返回时直接回到打开投屏的那个页面，
    /// 而不是先回到引导页、再回到截图模式的投屏页。
    /// </summary>
    private void TrimBackStack()
    {
        var stack = Frame.BackStack;
        for (int i = stack.Count - 1; i >= 0; i--)
        {
            var type = stack[i].SourcePageType;
            if (type == typeof(MirrorBoostPage) || type == typeof(MirrorPage))
                stack.RemoveAt(i);
        }
    }

    // ---- 参数与提示 ----

    private int ParsePort()
    {
        if (!int.TryParse((PortBox.Text ?? "").Trim(), out int port)) return 0;
        return port is > 0 and <= 65535 ? port : 0;
    }

    private static int LoadPort()
    {
        try
        {
            var v = ApplicationData.Current.LocalSettings.Values[PortKey];
            if (v is int i && i is > 0 and <= 65535) return i;
            if (v is string s && int.TryParse(s, out int p) && p is > 0 and <= 65535) return p;
        }
        catch (Exception ex) { App.Log("增强模式：读取端口设置失败（忽略）: " + ex.Message); }
        return DefaultPort;
    }

    private static void SavePort(int port)
    {
        try { ApplicationData.Current.LocalSettings.Values[PortKey] = port; }
        catch (Exception ex) { App.Log("增强模式：保存端口设置失败（忽略）: " + ex.Message); }
    }

    private void SetStatus(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            StatusText.Text = "";
            StatusText.Visibility = Visibility.Collapsed;
            return;
        }
        StatusText.Text = text;
        StatusText.Visibility = Visibility.Visible;
    }

    private static string Shorten(string udid)
        => udid.Length <= 12 ? udid : udid[..8] + "…" + udid[^4..];
}
