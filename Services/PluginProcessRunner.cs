using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace iMag.Services;

/// <summary>插件动作（manifest.actions）的执行结果，原样回给插件页面的 window.imag.run()。</summary>
public sealed class PluginRunResult
{
    public int Code { get; set; }
    public string Stdout { get; set; } = "";
    public string Stderr { get; set; } = "";
    public bool TimedOut { get; set; }
    public string? Error { get; set; }
}

/// <summary>
/// 执行插件声明的动作（exe / ps1 / bat）。
/// 约定：
///   · 工作目录 = 插件目录，可执行文件必须在插件目录内（安装时已校验，运行前再校验一次）；
///   · 环境变量注入 IMAG_PLUGIN_ID / IMAG_PLUGIN_DIR / IMAG_PLUGIN_VERSION / IMAG_DATA_DIR /
///     IMAG_DEVICE_JSON / IMAG_APP_VERSION；
///   · elevated=true 时走 UAC（UseShellExecute + runas），此时无法重定向输出；
///   · 输出上限 512KB，超时 / 取消会杀整棵进程树。
/// </summary>
public static class PluginProcessRunner
{
    private const int MaxOutputChars = 512 * 1024;

    private static string QuoteArg(string s)
    {
        s ??= "";
        if (s.Length > 0 && s.IndexOfAny(new[] { ' ', '\t', '"' }) < 0) return s;
        var sb = new StringBuilder("\"");
        int bs = 0;
        foreach (char ch in s)
        {
            if (ch == '\\') { bs++; continue; }
            if (ch == '"')
            {
                sb.Append('\\', bs * 2 + 1).Append('"');
                bs = 0;
                continue;
            }
            if (bs > 0) { sb.Append('\\', bs); bs = 0; }
            sb.Append(ch);
        }
        if (bs > 0) sb.Append('\\', bs * 2);
        sb.Append('"');
        return sb.ToString();
    }

    public static async Task<PluginRunResult> RunAsync(
        string pluginDir, PluginActionDef action, string pluginId, string pluginVersion,
        IReadOnlyList<string> extraArgs, string dataDir, string deviceJson,
        CancellationToken ct)
    {
        var result = new PluginRunResult();
        try
        {
            var root = Path.GetFullPath(pluginDir);
            var runPath = action.Run.Replace('/', Path.DirectorySeparatorChar);
            var full = Path.GetFullPath(Path.Combine(root, runPath));
            if (!full.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar,
                    StringComparison.OrdinalIgnoreCase))
            {
                result.Error = "动作路径不在插件目录内";
                result.Code = -1;
                return result;
            }
            if (!File.Exists(full))
            {
                result.Error = "找不到动作文件：" + action.Run;
                result.Code = -1;
                return result;
            }

            var ext = Path.GetExtension(full).ToLowerInvariant();
            var psi = new ProcessStartInfo();
            var args = new List<string>();
            if (ext == ".ps1")
            {
                psi.FileName = "powershell.exe";
                args.Add("-NoProfile");
                args.Add("-ExecutionPolicy");
                args.Add("Bypass");
                args.Add("-File");
                args.Add(full);
            }
            else if (ext == ".bat" || ext == ".cmd")
            {
                psi.FileName = "cmd.exe";
                args.Add("/c");
                args.Add(full);
            }
            else
            {
                psi.FileName = full;
            }
            foreach (var a in action.Args ?? Array.Empty<string>()) args.Add(a ?? "");
            if (extraArgs != null)
                foreach (var a in extraArgs) args.Add(a ?? "");

            if (action.Elevated)
            {
                // UseShellExecute=true 时只能用单个 Arguments 字符串
                psi.Arguments = string.Join(" ", args.ConvertAll(QuoteArg));
            }
            else
            {
                foreach (var a in args) psi.ArgumentList.Add(a);
            }

            psi.WorkingDirectory = root;
            psi.UseShellExecute = action.Elevated;
            if (action.Elevated) psi.Verb = "runas";
            psi.CreateNoWindow = !action.Elevated;
            psi.RedirectStandardOutput = !action.Elevated;
            psi.RedirectStandardError = !action.Elevated;
            if (!action.Elevated)
            {
                psi.StandardOutputEncoding = Encoding.UTF8;
                psi.StandardErrorEncoding = Encoding.UTF8;
                psi.Environment["IMAG_PLUGIN_ID"] = pluginId;
                psi.Environment["IMAG_PLUGIN_DIR"] = root;
                psi.Environment["IMAG_PLUGIN_VERSION"] = pluginVersion ?? "";
                psi.Environment["IMAG_DATA_DIR"] = dataDir;
                psi.Environment["IMAG_DEVICE_JSON"] = deviceJson ?? "";
                psi.Environment["IMAG_APP_VERSION"] = BuildVersion.Version;
                psi.Environment["IMAG_UTF8"] = "1";
            }

            using var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
            var stdout = new StringBuilder();
            var stderr = new StringBuilder();
            var outLock = new object();
            if (!action.Elevated)
            {
                proc.OutputDataReceived += (_, e) =>
                {
                    if (e.Data == null) return;
                    lock (outLock)
                    {
                        if (stdout.Length < MaxOutputChars) stdout.AppendLine(e.Data);
                    }
                };
                proc.ErrorDataReceived += (_, e) =>
                {
                    if (e.Data == null) return;
                    lock (outLock)
                    {
                        if (stderr.Length < MaxOutputChars) stderr.AppendLine(e.Data);
                    }
                };
            }

            try
            {
                proc.Start();
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                result.Error = "用户取消了对管理员权限的授权";
                result.Code = -1;
                return result;
            }

            if (action.Elevated)
            {
                await proc.WaitForExitAsync(ct).ConfigureAwait(false);
                result.Code = proc.ExitCode;
                return result;
            }

            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();

            var timeoutSec = action.TimeoutSec > 0 ? action.TimeoutSec : 120;
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSec));
            try
            {
                await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                result.TimedOut = !ct.IsCancellationRequested;
                try { proc.WaitForExit(2000); } catch { }
            }

            // 让异步输出回调把缓冲吐干净
            try { proc.WaitForExit(); } catch { }
            lock (outLock)
            {
                result.Stdout = stdout.ToString();
                result.Stderr = stderr.ToString();
            }
            result.Code = proc.HasExited ? proc.ExitCode : -1;
            if (result.TimedOut) result.Error = $"执行超时（{timeoutSec} 秒），已终止";
            return result;
        }
        catch (Exception ex)
        {
            DiagTracer.Trace("Plugin", "动作执行失败: " + ex.Message);
            result.Error = "动作执行失败: " + ex.Message;
            result.Code = -1;
            return result;
        }
    }
}
