using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;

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
    /// 把设备切换到恢复模式（ideviceenterrecovery）。
    /// idevicerestore 自己也会切，但先在正常模式下跑会多绕一圈 FDR 失败，日志很乱且更慢。
    /// </summary>
    public static (bool Ok, string Output) EnterRecoveryMode(string? udid)
    {
        try
        {
            var exe = Path.Combine(AppContext.BaseDirectory, "ideviceenterrecovery.exe");
            if (!File.Exists(exe)) return (false, "未找到 ideviceenterrecovery.exe");

            var psi = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = string.IsNullOrWhiteSpace(udid) ? "" : "\"" + udid.Trim() + "\"",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(exe) ?? AppContext.BaseDirectory
            };

            using var p = Process.Start(psi);
            if (p == null) return (false, "启动 ideviceenterrecovery 失败");

            var output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
            if (!p.WaitForExit(15000))
            {
                try { p.Kill(entireProcessTree: true); } catch { }
                return (false, "进入恢复模式超时");
            }
            return (p.ExitCode == 0, output.Trim());
        }
        catch (Exception ex) { return (false, ex.Message); }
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
