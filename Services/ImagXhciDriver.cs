using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace iMag.Services;

/// <summary>
/// imagxhci 驱动的安装 / 卸载。
///
/// 为什么要在 APP 里做：checkm8 需要接管整个 xHCI 控制器才能精确控制 EP0，
/// 这一步必须装内核驱动，而驱动的安装/回退都需要管理员权限。
///
/// 提权方式：用 ShellExecute(runas) 起一个 cmd 把脚本输出重定向到临时文件，
/// 再读文件——因为 UseShellExecute=true 时拿不到 stdout 重定向。
/// </summary>
public static class ImagXhciDriver
{
    private const string DevicePath = @"\\.\ImagXhci";

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string name, uint access, uint share, IntPtr sec, uint disp, uint flags, IntPtr tmpl);

    /// <summary>驱动是否已经接管（能打开设备对象就算）。</summary>
    public static bool IsBound()
    {
        try
        {
            using var h = CreateFileW(DevicePath, 0x80000000u | 0x40000000u, 0, IntPtr.Zero, 3, 0, IntPtr.Zero);
            return !h.IsInvalid;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>脚本与驱动同目录（imagxhci 插件目录，由 PluginManager 管理安装/更新）。</summary>
    public static string? ScriptPath(string name)
    {
        var p = Path.Combine(PluginManager.DirFor(PluginManager.ImagXhciId), name);
        return File.Exists(p) ? p : null;
    }

    /// <summary>安装并接管控制器。返回 (是否就绪, 界面文案, 完整输出)。</summary>
    public static Task<(bool Ok, string Message, string Output)> InstallAsync(
        IProgress<string>? log, CancellationToken ct)
        => RunScriptAsync("install-driver.app.ps1", log, ct);

    /// <summary>把控制器交还系统自带的 usbxhci。</summary>
    public static Task<(bool Ok, string Message, string Output)> RestoreAsync(
        IProgress<string>? log, CancellationToken ct)
        => RunScriptAsync("restore-usbxhci.ps1", log, ct);

    private static async Task<(bool Ok, string Message, string Output)> RunScriptAsync(
        string scriptName, IProgress<string>? log, CancellationToken ct)
    {
        var script = ScriptPath(scriptName);
        if (script == null)
            return (false, "组件还没有准备好", "");

        var logFile = Path.Combine(Path.GetTempPath(), "imag-driver-" + Guid.NewGuid().ToString("N") + ".log");
        var cmd = $"powershell -NoProfile -ExecutionPolicy Bypass -File \"{script}\" > \"{logFile}\" 2>&1";

        var psi = new ProcessStartInfo("cmd.exe")
        {
            UseShellExecute = true,          // 只有它为 true 才能 Verb=runas
            Verb = "runas",                  // 弹 UAC
            WindowStyle = ProcessWindowStyle.Hidden,
            ArgumentList = { "/c", cmd },
        };

        log?.Report("正在请求管理员权限…");
        try
        {
            using var p = Process.Start(psi);
            if (p == null) return (false, "无法启动安装程序", "");
            await p.WaitForExitAsync(ct).ConfigureAwait(false);
        }
        catch (Win32Exception)
        {
            return (false, "已取消", "");     // 用户在 UAC 上点了取消
        }
        catch (OperationCanceledException)
        {
            return (false, "已取消", "");
        }

        string output = "";
        try
        {
            if (File.Exists(logFile))
            {
                output = await File.ReadAllTextAsync(logFile, ct).ConfigureAwait(false);
                File.Delete(logFile);
            }
        }
        catch { /* 日志读不到不影响结论 */ }

        foreach (var line in output.Split('\n'))
        {
            var t = line.Trim();
            if (t.Length > 0) log?.Report(t);
        }
        DiagTracer.Trace("Drv", output);

        // 脚本约定：[ERR] 是失败原因，[OK] 驱动已就绪
        var failed = false;
        var needReboot = false;
        var lastErr = "";
        foreach (var line in output.Split('\n'))
        {
            var t = line.Trim();
            if (t.StartsWith("[ERR]", StringComparison.Ordinal))
            {
                failed = true;
                lastErr = t[5..].Trim();
                if (lastErr.Contains("重启", StringComparison.Ordinal)) needReboot = true;
            }
            else if (t.StartsWith("[OK]", StringComparison.Ordinal) &&
                     t.Contains("已就绪", StringComparison.Ordinal))
            {
                needReboot = false;
            }
        }

        if (!failed && IsBound())
            return (true, "", output);

        if (needReboot)
            return (false, "驱动已安装，需要重启电脑后生效", output);

        if (!string.IsNullOrEmpty(lastErr))
            return (false, lastErr, output);

        return (false, "驱动没有装好，换个 USB 口或重启后再试", output);
    }
}
