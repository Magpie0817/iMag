using System;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace iMag.Services;

public sealed class TicketRepairResult
{
    public bool Ok { get; set; }
    public string Message { get; set; } = "";

    /// <summary>从新票 shsh2 里取出的 CERT 后缀（VFJFQ 开头的 base64 串）。</summary>
    public string Suffix { get; set; } = "";

    public string Ios { get; set; } = "";
}

/// <summary>
/// 用 tsschecker 向 Apple TSS 现取一份签名票据（照搬 32 位降级工具 bat 的补票分支）：
///   iPhone5 → iOS 10.3.4；iPhone3 → 7.1.2；iPod4 → 6.1.6；其余 → 8.4.1（OTA）
/// 取到的 shsh2 里，各组件 Blob 共用的那段 “VFJFQ…” 后缀（证书 + 票据）提出来，
/// 交给 <see cref="ShshPatcher"/> 补到不完整的 SHSH 上。
/// </summary>
public static class TssTicketRepair
{
    public static string ToolDir => Path.Combine(AppContext.BaseDirectory, "Tools", "tsschecker");

    /// <summary>按机型决定要补的固件版本、tsschecker 参数（-l / -o）与 Manifest 文件名。</summary>
    public static (string Ios, string ModeArg, string? Manifest) PlanFor(string productType)
    {
        if (productType.StartsWith("iPhone5", StringComparison.OrdinalIgnoreCase))
            return ("10.3.4", "-l", productType + ".plist");
        if (productType.StartsWith("iPhone3", StringComparison.OrdinalIgnoreCase))
            return ("7.1.2", "-l", productType + ".plist");
        if (productType.StartsWith("iPod4", StringComparison.OrdinalIgnoreCase))
            return ("6.1.6", "-l", null);   // 6.1.6 没有随包 manifest，tsschecker 自己能取
        return ("8.4.1", "-o", productType + "_8.4.1.plist");
    }

    public static async Task<TicketRepairResult> FetchAsync(string productType, long ecidDecimal, CancellationToken ct)
    {
        var result = new TicketRepairResult();
        var exe = Path.Combine(ToolDir, "tsschecker.exe");
        if (!File.Exists(exe))
        {
            result.Message = "缺少 tsschecker 组件";
            return result;
        }

        var (ios, modeArg, manifestName) = PlanFor(productType);
        result.Ios = ios;

        string work = Path.Combine(Path.GetTempPath(), "imag-tss-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(work);

            var psi = new ProcessStartInfo(exe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = work,
            };
            psi.ArgumentList.Add("-d"); psi.ArgumentList.Add(productType);
            psi.ArgumentList.Add("-i"); psi.ArgumentList.Add(ios);
            psi.ArgumentList.Add("-e"); psi.ArgumentList.Add(ecidDecimal.ToString());
            if (manifestName != null)
            {
                var mf = Path.Combine(ToolDir, "Manifest", manifestName);
                if (File.Exists(mf))
                {
                    psi.ArgumentList.Add("-m");
                    psi.ArgumentList.Add(mf);
                }
            }
            psi.ArgumentList.Add("-b");
            psi.ArgumentList.Add(modeArg);
            psi.ArgumentList.Add("-s");
            psi.ArgumentList.Add("-3"); psi.ArgumentList.Add(work);

            using var p = Process.Start(psi);
            if (p == null)
            {
                result.Message = "无法启动 tsschecker";
                return result;
            }

            var outTask = p.StandardOutput.ReadToEndAsync(ct);
            var errTask = p.StandardError.ReadToEndAsync(ct);

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(90));
            try
            {
                await p.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { if (!p.HasExited) p.Kill(true); } catch { }
                result.Message = "tsschecker 超时";
                return result;
            }

            string stdout = "", stderr = "";
            try
            {
                stdout = await outTask.ConfigureAwait(false);
                stderr = await errTask.ConfigureAwait(false);
            }
            catch { }
            ct.ThrowIfCancellationRequested();

            string[] files = Directory.GetFiles(work, "*.shsh2");
            if (files.Length == 0)
            {
                DiagTracer.Trace("Tss",
                    $"无输出文件 rc={p.ExitCode} out={Shorten(stdout)} err={Shorten(stderr)}");
                result.Message = "没有取到签名票据";
                return result;
            }

            string xml = await File.ReadAllTextAsync(files[0], ct).ConfigureAwait(false);
            var m = Regex.Match(xml, "VFJFQ[^<]*</data>", RegexOptions.CultureInvariant);
            if (!m.Success)
            {
                result.Message = "取到的票据格式不对";
                return result;
            }

            string suffix = m.Value[..^"</data>".Length];
            suffix = Regex.Replace(suffix, @"\s+", "");
            if (suffix.Length < 100)
            {
                result.Message = "取到的票据为空";
                return result;
            }

            result.Suffix = suffix;
            result.Ok = true;
            result.Message = "已获取签名票据";
            DiagTracer.Trace("Tss", $"补票成功 {productType} iOS {ios} suffix={suffix.Length}");
            return result;
        }
        catch (OperationCanceledException)
        {
            result.Message = "已取消";
            return result;
        }
        catch (Exception ex)
        {
            DiagTracer.Trace("Tss", "补票异常: " + ex.Message);
            result.Message = "补票失败";
            return result;
        }
        finally
        {
            try { Directory.Delete(work, true); } catch { }
        }
    }

    private static string Shorten(string s)
    {
        s = (s ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim();
        return s.Length <= 240 ? s : s[..240];
    }
}
