using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace iMag.Services;

public enum RecoveryMode { None, Recovery, Dfu, PwnedDfu }

public sealed class RecoveryDeviceInfo
{
    public RecoveryMode Mode { get; init; }
    public string ModeText { get; init; } = "";
    public string ModeHint { get; init; } = "";
    public string Model { get; init; } = "未知机型";
    public string ProductType { get; init; } = "";
    public string Ecid { get; init; } = "—";
    public string Serial { get; init; } = "—";
    public string Product { get; init; } = "";
    public string Cpid { get; init; } = "";
    public string Bdid { get; init; } = "";
    public string Srtg { get; init; } = "";

    /// <summary>CPID / BDID 的数值形式（0 表示没读到），用于板型识别。</summary>
    public uint CpidValue { get; init; }
    public uint BdidValue { get; init; }
    public string Raw { get; init; } = "";
    public bool CanExitRecovery => Mode == RecoveryMode.Recovery;
}

/// <summary>
/// 恢复模式 / DFU / pwned DFU 检测：调用随程序部署的 irecovery.exe（libirecovery）。
/// irecovery -q 会输出 MODE / PRODUCT / ECID / SRNM / PWND 等字段；
/// irecovery -n 可让恢复模式设备重启回正常系统（DFU/pwnedDFU 需手动退出）。
/// </summary>
public static class RecoveryModeService
{
    public static RecoveryDeviceInfo? TryDetect()
    {
        var text = Run("-q", 3000);
        if (string.IsNullOrWhiteSpace(text) ||
            text.Contains("Unable to connect", StringComparison.OrdinalIgnoreCase))
            return null;

        var dict = Parse(text);
        if (!dict.TryGetValue("MODE", out var modeRaw) || string.IsNullOrWhiteSpace(modeRaw))
            return null;

        var modeUpper = modeRaw.ToUpperInvariant();
        bool pwned = dict.TryGetValue("PWND", out var pwnd) &&
                     !string.IsNullOrWhiteSpace(pwnd) &&
                     !pwnd.Equals("N/A", StringComparison.OrdinalIgnoreCase);

        RecoveryMode mode;
        string modeText, modeHint;
        if (modeUpper.Contains("WTF"))
        {
            mode = RecoveryMode.PwnedDfu;
            modeText = "pwned DFU 模式";
            modeHint = "设备处于 pwned DFU 模式，需手动退出。";
        }
        else if (modeUpper.Contains("DFU"))
        {
            mode = pwned ? RecoveryMode.PwnedDfu : RecoveryMode.Dfu;
            modeText = pwned ? "pwned DFU 模式" : "DFU 模式";
            modeHint = pwned
                ? "设备处于 pwned DFU 模式，需手动退出。"
                : "设备处于 DFU 模式，需按机型对应的按键组合强制重启。";
        }
        else if (modeUpper.Contains("RECOVERY"))
        {
            mode = RecoveryMode.Recovery;
            modeText = "恢复模式";
            modeHint = "设备处于恢复模式，可尝试退出。";
        }
        else
        {
            return null;
        }

        // 注意：很多机型在恢复模式下只给 CPID/BDID/ECID/SRNM/MODE，PRODUCT 与 SRTG 都是 N/A，
        // 所以这里统一过滤 N/A，越权值交给上层做多层识别（RecoveryIdentify / 服务器 / 缓存）。
        var product = Clean(Get(dict, "PRODUCT"));
        var name = Clean(Get(dict, "NAME"));
        var modelRaw = Clean(Get(dict, "MODEL"));
        var ecid = Clean(Get(dict, "ECID"));
        var serial = Clean(Get(dict, "SRNM"));
        var cpidRaw = Clean(Get(dict, "CPID"));
        var bdidRaw = Clean(Get(dict, "BDID"));
        var srtg = Clean(Get(dict, "SRTG"));
        uint cpidValue = RecoveryIdentify.ParseUInt(cpidRaw);
        uint bdidValue = RecoveryIdentify.ParseUInt(bdidRaw);

        if (string.IsNullOrWhiteSpace(ecid)) ecid = "—";
        if (string.IsNullOrWhiteSpace(serial)) serial = "—";

        (string productType, string model) = ResolveIdentity(
            product, name, modelRaw, ecid, cpidValue, bdidValue);

        // DFU 的退出方式随机型不同，页面直接使用这里生成的按键步骤。
        if (mode is RecoveryMode.Dfu or RecoveryMode.PwnedDfu)
            modeHint = DfuExitGuide.Build(productType);

        return new RecoveryDeviceInfo
        {
            Mode = mode,
            ModeText = modeText,
            ModeHint = modeHint,
            Model = model,
            ProductType = productType,
            Ecid = ecid,
            Serial = serial,
            Product = product,
            Cpid = string.IsNullOrWhiteSpace(cpidRaw) ? "—" : cpidRaw,
            Bdid = string.IsNullOrWhiteSpace(bdidRaw) ? "—" : bdidRaw,
            CpidValue = cpidValue,
            BdidValue = bdidValue,
            Srtg = srtg,
            Raw = text
        };
    }

    /// <summary>让恢复模式设备重启回正常系统（DFU/pwnedDFU 不要调用）。</summary>
    public static (bool ok, string output) ExitRecovery()
    {
        var text = Run("-n", 5000);
        bool ok = text != null &&
                  !text.Contains("Unable to connect", StringComparison.OrdinalIgnoreCase) &&
                  !text.Contains("ERROR", StringComparison.OrdinalIgnoreCase);
        return (ok, text ?? "");
    }

    /// <summary>把 "N/A" / 空串统一成空字符串。</summary>
    private static string Clean(string? v)
        => string.IsNullOrWhiteSpace(v) || v.Equals("N/A", StringComparison.OrdinalIgnoreCase) ? "" : v.Trim();

    /// <summary>
    /// 识别恢复 / DFU 机型的标识与显示名：
    /// PRODUCT → 正常模式缓存（ECID）→ CPID+BDID 板型表 → 原始 NAME / MODEL。
    /// </summary>
    private static (string ProductType, string Model) ResolveIdentity(
        string product, string name, string modelRaw, string ecid, uint cpid, uint bdid)
    {
        string productType = "";
        if (!string.IsNullOrWhiteSpace(product))
        {
            productType = product;
        }
        else
        {
            string? cached = DeviceIosCache.LookupProductType(ecid);
            if (!string.IsNullOrWhiteSpace(cached))
            {
                productType = cached;
            }
            else
            {
                string? board = RecoveryIdentify.TryProductType(cpid, bdid);
                if (!string.IsNullOrWhiteSpace(board)) productType = board;
            }
        }

        if (!string.IsNullOrWhiteSpace(productType))
        {
            string display = DeviceModelMap.Resolve(productType).Name;
            if (string.IsNullOrWhiteSpace(display) ||
                display.Equals(productType, StringComparison.OrdinalIgnoreCase))
            {
                display = string.IsNullOrWhiteSpace(name) ? productType : name;
            }

            return (productType, display);
        }

        if (!string.IsNullOrWhiteSpace(name)) return ("", name);
        if (!string.IsNullOrWhiteSpace(modelRaw)) return ("", modelRaw);
        return ("", "");
    }

    private static string Get(Dictionary<string, string> dict, string key)
        => dict.TryGetValue(key, out var v) ? v : "";

    private static Dictionary<string, string> Parse(string text)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            var idx = line.IndexOf(':');
            if (idx <= 0) continue;
            var key = line[..idx].Trim();
            var val = line[(idx + 1)..].Trim();
            if (key.Length == 0) continue;
            dict[key] = val;
        }
        return dict;
    }

    private static string? Run(string args, int timeoutMs)
    {
        try
        {
            var exe = Path.Combine(AppContext.BaseDirectory, "irecovery.exe");
            if (!File.Exists(exe)) return null;

            using var p = new Process
            {
                StartInfo = new ProcessStartInfo(exe, args)
                {
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8
                }
            };
            p.Start();
            // 异步读取避免 irecovery 在异常 USB 状态下卡住 ReadToEnd 导致界面线程阻塞
            var stdoutTask = p.StandardOutput.ReadToEndAsync();
            var stderrTask = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(timeoutMs))
            {
                try { p.Kill(); } catch { }
                return null;
            }
            var stdout = stdoutTask.GetAwaiter().GetResult();
            var stderr = stderrTask.GetAwaiter().GetResult();
            return (stdout + "\n" + stderr).Trim();
        }
        catch (Exception ex)
        {
            App.Log("irecovery 调用失败（忽略）: " + ex.Message);
            return null;
        }
    }
}
