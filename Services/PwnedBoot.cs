using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace iMag.Services;

/// <summary>
/// 随包预置的 pwned iBSS / pwnediBEC（Tools\ramdisk\pwned\&lt;机型&gt;\）。
///
/// 这批文件是 32bit-SSH-Ramdisk-Helper 那套的引导文件：已经过漏洞利用、
/// 关掉签名校验、DATA 段明文。用它们可以跳过「从固件提取 iBSS/iBEC →
/// 找密钥 → 解密 → 打补丁」整条链，代价是版本被钉死在打包时的那一代
/// iBoot（本批为 iBoot-1537 / iBoot-1940，即 iOS 5/6 时期）。
///
/// 使用前必须校验，因为同一批包里质量参差：
///   - pwnediBSS 可能是**未解密**的（iPhone3,1 那份 64 KB 全是密文，没有
///     "iBoot-" 版本串）→ 这种只能回退到「从固件提取」路径；
///   - pwnediBEC 可能还带 KBAG（iPhone3,1 就是）→ 同理回退。
///
/// 改写只在 IMG3 的 DATA 段内原地进行，**文件长度不变**，所以不需要重打包容器。
/// </summary>
public static class PwnedBoot
{
    /// <summary>一台设备的可用引导文件。</summary>
    public sealed class Set
    {
        public required string Device { get; init; }
        public required string IbssPath { get; init; }
        public required string IbecPath { get; init; }
    }

    /// <summary>pwned 资源目录（Tools\ramdisk\pwned）。</summary>
    public static string Dir
    {
        get
        {
            if (_dir != null) return _dir;

            var env = Environment.GetEnvironmentVariable("IMAG_RAMDISK_PWNED");
            if (!string.IsNullOrWhiteSpace(env) && Directory.Exists(env)) return _dir = env;

            var packaged = Path.Combine(AppContext.BaseDirectory, "Tools", "ramdisk", "pwned");
            if (Directory.Exists(packaged)) return _dir = packaged;

            // 开发期：从输出目录逐级上溯找仓库里的 Tools\ramdisk\pwned
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            for (int i = 0; i < 9 && dir != null; i++, dir = dir.Parent)
            {
                var probe = Path.Combine(dir.FullName, "Tools", "ramdisk", "pwned");
                if (Directory.Exists(probe)) return _dir = probe;
            }
            return _dir = packaged;
        }
    }
    private static string? _dir;

    /// <summary>目录里有没有这台机型的条目（不代表可用）。</summary>
    public static bool HasEntry(string identifier)
        => Directory.Exists(Path.Combine(Dir, identifier));

    /// <summary>列出所有带 pwned 文件的机型。</summary>
    public static IReadOnlyList<string> Available()
    {
        var list = new List<string>();
        try
        {
            if (!Directory.Exists(Dir)) return list;
            foreach (var d in Directory.EnumerateDirectories(Dir))
            {
                var name = Path.GetFileName(d);
                if (File.Exists(Path.Combine(d, "pwnediBSS")) &&
                    File.Exists(Path.Combine(d, "pwnediBEC")))
                    list.Add(name);
            }
            list.Sort(StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex)
        {
            DiagTracer.Trace("Pwned", "枚举失败: " + ex.Message);
        }
        return list;
    }

    /// <summary>
    /// 取可用的一组。不可用时返回 null，并给出原因（写日志，不直接给界面看）。
    /// </summary>
    public static Set? Resolve(string identifier, out string? reason)
    {
        reason = null;
        var dir = Path.Combine(Dir, identifier);
        var bss = Path.Combine(dir, "pwnediBSS");
        var bec = Path.Combine(dir, "pwnediBEC");
        if (!File.Exists(bss) || !File.Exists(bec))
        {
            reason = "随包没有该机型的 pwned 引导文件";
            return null;
        }

        byte[] bssBytes, becBytes;
        try
        {
            bssBytes = File.ReadAllBytes(bss);
            becBytes = File.ReadAllBytes(bec);
        }
        catch (Exception ex)
        {
            reason = "读取失败: " + ex.Message;
            return null;
        }

        // iBSS：明文 iBoot 一定带 "iBoot-" 版本串；带 IMG3 头的先看 DATA 段
        var bssPayload = Img3.IsImg3(bssBytes) ? Img3.DataPayload(bssBytes) : bssBytes;
        if (bssPayload == null || !LooksPlain(bssPayload))
        {
            reason = "pwnediBSS 未解密（无 iBoot 版本串）";
            return null;
        }

        // iBEC：必须是明文 DATA 段
        if (!Img3.IsImg3(becBytes))
        {
            reason = "pwnediBEC 不是 IMG3 容器";
            return null;
        }
        if (Img3.HasTag(becBytes, "KBAG"))
        {
            reason = "pwnediBEC 仍带 KBAG（DATA 未解密）";
            return null;
        }
        var becPayload = Img3.DataPayload(becBytes);
        if (becPayload == null || !LooksPlain(becPayload))
        {
            reason = "pwnediBEC DATA 段不是明文 iBoot";
            return null;
        }

        return new Set { Device = identifier, IbssPath = bss, IbecPath = bec };
    }

    /// <summary>
    /// 把 pwned 引导文件处理成可直接喂给 irecovery 的形态写进输出目录：
    ///   iBSS —— 原样（顺带尝试补一遍签名校验，补不到就认为已打过）
    ///   iBEC —— DATA 段原地改 boot-args（rd=md0 那串），长度不变
    /// </summary>
    /// <returns>每个动作的结果描述，仅用于日志。</returns>
    public static (bool IbecPatched, bool IbssRsaPatched) Emit(
        Set set, string outDir, string bootArgs, System.Threading.CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        // ---- iBSS
        var bssBytes = File.ReadAllBytes(set.IbssPath);
        bool rsaPatched = false;
        if (Img3.IsImg3(bssBytes))
        {
            var payload = Img3.DataPayload(bssBytes);
            if (payload != null && IbootPatch.ApplyRsa(payload))
            {
                Img3.WriteDataPayload(bssBytes, payload);
                rsaPatched = true;
            }
        }
        else
        {
            rsaPatched = IbootPatch.ApplyRsa(bssBytes);
        }
        File.WriteAllBytes(Path.Combine(outDir, "iBSS"), bssBytes);

        // ---- iBEC
        var becBytes = File.ReadAllBytes(set.IbecPath);
        var becPayload = Img3.DataPayload(becBytes)!;
        bool becPatched = IbootPatch.ApplyBootArgs(becPayload, bootArgs);
        if (becPatched) Img3.WriteDataPayload(becBytes, becPayload);
        File.WriteAllBytes(Path.Combine(outDir, "iBEC"), becBytes);

        return (becPatched, rsaPatched);
    }

    /// <summary>明文 iBoot 的特征：里面有 iBoot-&lt;版本&gt; 串，密文则整篇高熵。</summary>
    private static bool LooksPlain(byte[] buf)
    {
        var needle = Encoding.ASCII.GetBytes("iBoot-");
        for (int i = 0; i + needle.Length <= buf.Length; i++)
        {
            int j = 0;
            while (j < needle.Length && buf[i + j] == needle[j]) j++;
            if (j == needle.Length) return true;
        }
        return false;
    }
}

/// <summary>IMG3 容器的最小操作集（只认标签链，不碰签名字段）。</summary>
internal static class Img3
{
    public const int HeaderSize = 20;
    public const int TagHeaderSize = 12;

    public static bool IsImg3(byte[] b)
        => b.Length >= HeaderSize && b[0] == '3' && b[1] == 'g' && b[2] == 'm' && b[3] == 'I';

    /// <summary>标签名在文件里是反序存的（"GM3I" → IMG3）。</summary>
    private static string TagName(byte[] b, int at)
        => new(new[] { (char)b[at + 3], (char)b[at + 2], (char)b[at + 1], (char)b[at] });

    public static bool HasTag(byte[] b, string name)
    {
        int pos = HeaderSize;
        while (pos + TagHeaderSize <= b.Length)
        {
            uint total = BitConverter.ToUInt32(b, pos + 4);
            if (total < TagHeaderSize || pos + total > b.Length) break;
            if (TagName(b, pos) == name) return true;
            pos += (int)total;
        }
        return false;
    }

    /// <summary>取 DATA 标签的负载副本（明文 iBoot）。</summary>
    public static byte[]? DataPayload(byte[] b)
    {
        int pos = HeaderSize;
        while (pos + TagHeaderSize <= b.Length)
        {
            uint total = BitConverter.ToUInt32(b, pos + 4);
            uint dataLen = BitConverter.ToUInt32(b, pos + 8);
            if (total < TagHeaderSize || pos + total > b.Length) break;
            if (TagName(b, pos) == "DATA")
            {
                if (dataLen > b.Length - pos - TagHeaderSize) return null;
                var payload = new byte[dataLen];
                Array.Copy(b, pos + TagHeaderSize, payload, 0, dataLen);
                return payload;
            }
            pos += (int)total;
        }
        return null;
    }

    /// <summary>把同长度的负载写回 DATA 标签（长度不同直接抛，防止把容器写坏）。</summary>
    public static void WriteDataPayload(byte[] b, byte[] payload)
    {
        int pos = HeaderSize;
        while (pos + TagHeaderSize <= b.Length)
        {
            uint total = BitConverter.ToUInt32(b, pos + 4);
            uint dataLen = BitConverter.ToUInt32(b, pos + 8);
            if (total < TagHeaderSize || pos + total > b.Length) break;
            if (TagName(b, pos) == "DATA")
            {
                if (dataLen != payload.Length)
                    throw new InvalidOperationException(
                        $"DATA 段长度变化（{dataLen} → {payload.Length}），拒绝写回");
                Array.Copy(payload, 0, b, pos + TagHeaderSize, payload.Length);
                return;
            }
            pos += (int)total;
        }
        throw new InvalidOperationException("IMG3 里没有 DATA 标签");
    }
}
