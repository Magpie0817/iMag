using System;
using System.Windows;
using System.Windows.Input;

namespace iMag.MirrorApp;

/// <summary>
/// 高帧率的入口：说清楚要准备什么，收下端口与密码。
/// 不在这个窗口里做「检测越狱」之类的判断——插件装没装、端口开没开，
/// 真连一次比任何猜测都准，连不上会退回截图模式并给出提示。
/// </summary>
public partial class BoostWindow : Window
{
    public int Port { get; private set; } = 5900;
    public string Password { get; private set; } = "";
    public bool UseWifi { get; private set; }

    public BoostWindow(string udid)
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            PortBox.Focus();
            PortBox.SelectAll();
        };
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) Connect_Click(this, new RoutedEventArgs());
            else if (e.Key == Key.Escape) DialogResult = false;
        };
    }

    private void Connect_Click(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(PortBox.Text.Trim(), out int port) || port <= 0 || port > 65535)
        {
            ErrorText.Text = "端口要填 1 到 65535 之间的数字";
            return;
        }

        Port = port;
        Password = PasswordBox.Password;
        UseWifi = WifiRadio.IsChecked == true;

        if (UseWifi)
        {
            // Wi-Fi 模式下 VncClient 按 UDID 走网络链路，不需要隧道；这里只提示一下前提
            ErrorText.Text = "";
        }

        DialogResult = true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;
}
