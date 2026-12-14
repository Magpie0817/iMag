using iMag.Services.DeviceSupport;
using System;
using System.Windows;
using System.Windows.Threading;
using iMag.Services;
using iMag.Services.Mirror;

namespace iMag.MirrorApp;

public partial class App : Application
{
    private void OnStartup(object sender, StartupEventArgs e)
    {
        // 共享源码通过这个出口写日志；必须在任何原生调用之前接上
        SupportLog.Log = HostLog.Write;

        LaunchArgs.Parse(e.Args);
        HostLog.Write("启动，参数 UDID=" + (LaunchArgs.Udid.Length > 0 ? LaunchArgs.Udid : "(空)")
                      + "，版本 " + typeof(App).Assembly.GetName().Version);

        // 没有 UDID 就等于不知道要看哪台设备，直接把话说明白，不要开一个空白窗
        if (LaunchArgs.Udid.Length == 0)
        {
            MessageBox.Show("没有收到设备标识。请从 iMag 里打开实时屏幕。",
                            "iMag 实时屏幕", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown(1);
            return;
        }

        // 未处理异常：写进同一份日志，别让程序悄无声息地消失
        DispatcherUnhandledException += OnDispatcherException;
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            HostLog.Write("未处理异常: " + args.ExceptionObject);

        var window = new MainWindow();
        MainWindow = window;
        window.Show();
    }

    private void OnDispatcherException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        HostLog.Write("界面线程异常: " + e.Exception);
        MessageBox.Show("程序遇到问题，已经记录到日志。" + Environment.NewLine + Environment.NewLine
                        + e.Exception.Message,
                        "iMag 实时屏幕", MessageBoxButton.OK, MessageBoxImage.Warning);
        e.Handled = true;
    }
}
