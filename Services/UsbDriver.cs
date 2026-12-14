using System;
using System.Diagnostics;
using System.IO;
using Windows.Storage;

namespace iMag.Services;

/// <summary>
/// DFU 设备的 USB 驱动。
///
/// Apple 自带的 usbaapl64 是内核驱动，不允许用户态程序直接收发控制传输，
/// 而 limera1n 要把一次 0x800 字节的请求中途掐断，必须拿到原始端点。
/// 所以第一次用之前，需要把这个设备的驱动换成 WinUSB / libusbK ——
/// 这件事由 Zadig 完成（GPL，独立程序，随组件包下载，不链接）。
/// </summary>
public static class UsbDriver
{
    /// <summary>Zadig 的位置（组件目录里）。没有就是还没下载组件包。</summary>
    public static string? ZadigPath
    {
        get
        {
            foreach (var dir in DevicePwn.Candidates())
            {
                var exe = Path.Combine(dir, "zadig.exe");
                if (File.Exists(exe)) return exe;
            }
            return null;
        }
    }

    public static bool Available => ZadigPath != null;

    /// <summary>界面上的说明。</summary>
    public const string Guide =
        "第一次使用前要换一次 USB 驱动，之后一直有效：\n\n" +
        "1. 让设备进入 DFU 模式并保持连接；\n" +
        "2. 点下面的按钮打开 Zadig；\n" +
        "3. 在列表里选 Apple Mobile Device (DFU Mode)，点 Install Driver。\n\n" +
        "换过之后 iTunes 会认不出 DFU 状态的设备，这是正常的；需要恢复时在设备管理器里卸载该设备并勾选删除驱动，再重新插拔即可。";

    /// <summary>启动 Zadig。返回 false 表示组件不在本机。</summary>
    public static bool Launch(out string error)
    {
        error = "";
        var exe = ZadigPath;
        if (exe == null)
        {
            error = "组件包里没有 Zadig";
            return false;
        }

        try
        {
            Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(exe)! });
            return true;
        }
        catch (Exception ex)
        {
            DiagTracer.Trace("Pwn", "启动 Zadig 失败：" + ex.Message);
            error = "无法启动 Zadig";
            return false;
        }
    }

    /// <summary>组件下载目录（LocalState\pwn），没有就建一个。</summary>
    public static string EnsureLocalDir()
    {
        try
        {
            var dir = Path.Combine(ApplicationData.Current.LocalFolder.Path, "pwn");
            Directory.CreateDirectory(dir);
            return dir;
        }
        catch
        {
            return "";
        }
    }
}
