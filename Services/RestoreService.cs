using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using iMobileDevice;
using iMobileDevice.Lockdown;

namespace iMag.Services;

/// <summary>
/// 调用随程序部署的 <c>idevicerestore.exe</c> 刷写 IPSW，并实时转发输出。
///
/// 参数约定：
/// - 保留资料：<c>idevicerestore -u &lt;udid&gt; &lt;ipsw&gt;</c>
/// - 全新刷机：<c>idevicerestore -e -u &lt;udid&gt; &lt;ipsw&gt;</c>（-e = 刷前擦除）
/// </summary>
public sealed class RestoreService
{
    private Process? _proc;

    /// <summary>逐行输出（stdout + stderr 合并）。</summary>
    public event Action<string>? LogReceived;
    /// <summary>进程结束：参数为 (是否成功, 退出码)。</summary>
    public event Action<bool, int>? Finished;

    public bool IsRunning => _proc != null && !_proc.HasExited;

    /// <summary>
    /// 把设备切换到恢复模式。
    /// 直接调用已随应用加载的 libimobiledevice，不再单独带一个 ideviceenterrecovery.exe。
    /// iOS 14.5 起首次 lockdown 会话会被拒绝，需要和上游工具一样改用带配对的握手客户端重试。
    /// idevicerestore 自己也会切，但先在正常模式下跑会多绕一圈 FDR 失败，日志很乱且更慢。
    /// </summary>
    public static (bool Ok, string Output) EnterRecoveryMode(string? udid)
    {
        var target = (udid ?? "").Trim();
        if (target.Length == 0) return (false, "没有可用的设备 UDID");

        try
        {
            NativeGate.EnsureLoaded();
            lock (NativeGate.Gate)
            {
                if (!DeviceEnumerator.TryOpen(target, out var device, out var openError))
                    return (false, "无法打开设备：" + openError);

                using (device)
                {
                    var ld = LibiMobileDevice.Instance.Lockdown;
                    var open = ld.lockdownd_client_new(device, out var client, "iMag");
                    if (open != LockdownError.Success || client == null)
                        return (false, "无法连接 lockdownd：" + LockdownErrorText(open));

                    LockdownError result;
                    using (client)
                        result = ld.lockdownd_enter_recovery(client);

                    if (result == LockdownError.SessionInactive)
                    {
                        var handshake = ld.lockdownd_client_new_with_handshake(device, out var paired, "iMag");
                        if (handshake != LockdownError.Success || paired == null)
                            return (false, "配对握手失败：" + LockdownErrorText(handshake));

                        using (paired)
                            result = ld.lockdownd_enter_recovery(paired);
                    }

                    if (result != LockdownError.Success)
                        return (false, "进入恢复模式失败：" + LockdownErrorText(result));

                    return (true, "设备正在进入恢复模式。");
                }
            }
        }
        catch (Exception ex) { return (false, ex.Message); }
    }

    private static string LockdownErrorText(LockdownError error)
    {
        try
        {
            var ptr = LibiMobileDevice.Instance.Lockdown.lockdownd_strerror(error);
            var text = ptr == IntPtr.Zero ? null : Marshal.PtrToStringAnsi(ptr);
            if (!string.IsNullOrWhiteSpace(text))
                return $"{error} ({text})";
        }
        catch { /* 仅用于错误提示，取不到文案就退回枚举名 */ }
        return error.ToString();
    }

    /// <summary>开始刷机。返回 false 表示启动失败（原因记在日志里）。</summary>
    public bool Start(string ipswPath, bool erase, string? udid)
    {
        if (IsRunning) return false;

        try
        {
            var exe = Path.Combine(AppContext.BaseDirectory, "idevicerestore.exe");
            if (!File.Exists(exe))
            {
                LogReceived?.Invoke("未找到 idevicerestore.exe（请确认 libimobiledevice 工具已随程序部署）。");
                return false;
            }
            if (!File.Exists(ipswPath))
            {
                LogReceived?.Invoke("固件文件不存在：" + ipswPath);
                return false;
            }

            var args = "";
            if (erase) args += "-e ";
            if (!string.IsNullOrWhiteSpace(udid)) args += $"-u {udid} ";
            args += "\"" + ipswPath + "\"";

            LogReceived?.Invoke("> idevicerestore " + args);

            var psi = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = args,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(exe) ?? AppContext.BaseDirectory
            };

            var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
            proc.OutputDataReceived += (_, e) => { if (e.Data != null) LogReceived?.Invoke(e.Data); };
            proc.ErrorDataReceived += (_, e) => { if (e.Data != null) LogReceived?.Invoke(e.Data); };
            proc.Exited += (_, _) =>
            {
                int code = -1;
                try { code = proc.ExitCode; } catch { }
                var ok = code == 0;
                LogReceived?.Invoke(ok ? "[完成] 刷机完成（退出码 0）" : $"[失败] idevicerestore 退出，退出码 {code}");
                _proc = null;
                try { proc.Dispose(); } catch { }
                Finished?.Invoke(ok, code);
            };

            if (!proc.Start())
            {
                LogReceived?.Invoke("启动 idevicerestore 失败。");
                return false;
            }

            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
            _proc = proc;
            return true;
        }
        catch (Exception ex)
        {
            LogReceived?.Invoke("启动刷机失败: " + ex.Message);
            return false;
        }
    }

    /// <summary>
    /// 停止刷机（直接结束进程）。注意：中途停止会让设备停留在恢复模式，
    /// 必须重新刷写才能开机 —— 调用方需先给出警告。
    /// </summary>
    public void Stop()
    {
        try
        {
            if (_proc != null && !_proc.HasExited)
            {
                LogReceived?.Invoke("[注意] 用户中止刷机，正在结束 idevicerestore...");
                _proc.Kill(entireProcessTree: true);
                LogReceived?.Invoke("[注意] 刷机已中止：设备可能停在恢复模式，需要重新刷机才能开机。");
            }
        }
        catch (Exception ex) { LogReceived?.Invoke("停止失败: " + ex.Message); }
    }

    /// <summary>页面卸载 / 程序退出时确保子进程不残留。</summary>
    public void Dispose() => Stop();
}
