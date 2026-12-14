using System;
using System.Collections.Generic;
using System.Text;

namespace iMag.Services.Signing;

/// <summary>Mach-O 的静态体检结果（用于在签名前给出可读的拒绝原因）。</summary>
public sealed class MachOInfo
{
    public bool IsMachO { get; init; }
    public bool IsFat { get; init; }
    public bool Is64 { get; init; }
    public bool IsEncrypted { get; init; }
    public bool HasCodeSignature { get; init; }
    public string Architectures { get; init; } = "";
}

/// <summary>
/// Mach-O 重签：把新的代码签名写回可执行文件。
///
/// 做法（与 codesign / zsign 一致）：
///   ① 找到 __LINKEDIT 段与 LC_CODE_SIGNATURE 命令；
///   ② 把旧签名截掉，剩下的内容就是「被哈希的范围」（codeLimit）；
///   ③ 生成新的 SuperBlob（见 <see cref="CodeSigning"/>），16 字节对齐后追加到末尾；
///   ④ 回填 LC_CODE_SIGNATURE 的 dataoff/datasize，并把 __LINKEDIT 的 filesize /
///      vmsize 一起改大 —— 不改这里，内核读到的段还是旧长度，签名会被当成越界数据。
///
/// 只处理小端（iOS 实际全是小端）；fat 包会把每个切片单独签好再重新拼装。
/// </summary>
public static class MachO
{
    private const uint MhMagic = 0xFEEDFACE;
    private const uint MhMagic64 = 0xFEEDFACF;
    private const uint FatMagic = 0xCAFEBABE;
    private const uint FatMagic64 = 0xCAFEBABF;

    private const uint LcSegment = 0x01;
    private const uint LcSegment64 = 0x19;
    private const uint LcCodeSignature = 0x1D;
    private const uint LcEncryptionInfo = 0x21;
    private const uint LcEncryptionInfo64 = 0x2C;

    private const int Page4K = 0x1000;
    private const int Page16K = 0x4000;

    public static bool LooksLikeMachO(ReadOnlySpan<byte> head)
    {
        if (head.Length < 4) return false;
        uint be = (uint)((head[0] << 24) | (head[1] << 16) | (head[2] << 8) | head[3]);
        if (be is FatMagic or FatMagic64) return true;
        uint le = (uint)((head[3] << 24) | (head[2] << 16) | (head[1] << 8) | head[0]);
        return le is MhMagic or MhMagic64;
    }

    public static MachOInfo Inspect(byte[] data)
    {
        try
        {
            if (data.Length < 8) return new MachOInfo { IsMachO = false };
            uint be = CodeSigning.ReadBE32(data, 0);
            if (be is FatMagic or FatMagic64)
            {
                bool is64Fat = be == FatMagic64;
                int count = (int)CodeSigning.ReadBE32(data, 4);
                int archSize = is64Fat ? 32 : 20;
                var archs = new List<string>();
                bool encrypted = false, hasSig = false;
                for (int i = 0; i < Math.Min(count, 32); i++)
                {
                    int off = 8 + i * archSize;
                    if (off + archSize > data.Length) break;
                    int cpu = (int)CodeSigning.ReadBE32(data, off);
                    ulong start = is64Fat ? ReadBE64(data, off + 8) : CodeSigning.ReadBE32(data, off + 8);
                    ulong size = is64Fat ? ReadBE64(data, off + 16) : CodeSigning.ReadBE32(data, off + 12);
                    archs.Add(ArchName(cpu));
                    if (size == 0 || size > int.MaxValue || start + size > (ulong)data.Length) continue;
                    var slice = new byte[(int)size];
                    Buffer.BlockCopy(data, (int)start, slice, 0, (int)size);
                    var info = Inspect(slice);
                    encrypted |= info.IsEncrypted;
                    hasSig |= info.HasCodeSignature;
                }
                return new MachOInfo
                {
                    IsMachO = true, IsFat = true, Is64 = true,
                    IsEncrypted = encrypted, HasCodeSignature = hasSig,
                    Architectures = string.Join("/", archs)
                };
            }

            ulong leMagic = CodeSigning.ReadLE32(data, 0);
            bool is64 = leMagic == MhMagic64;
            if (!is64 && leMagic != MhMagic) return new MachOInfo { IsMachO = false };

            var s = ParseSlice(data);
            return new MachOInfo
            {
                IsMachO = true, IsFat = false, Is64 = is64,
                IsEncrypted = s.Encrypted,
                HasCodeSignature = s.CodeSigCmd >= 0,
                Architectures = ArchName((int)s.CpuType)
            };
        }
        catch
        {
            return new MachOInfo { IsMachO = false };
        }
    }

    /// <summary>重签一个可执行文件（自动识别瘦包 / fat 包）。返回新字节。</summary>
    public static byte[] Sign(byte[] file, MachOSignSpec spec)
    {
        if (file.Length < 8) throw new SignException("可执行文件太小，不是有效的 Mach-O");

        uint be = CodeSigning.ReadBE32(file, 0);
        if (be is FatMagic or FatMagic64)
            return SignFat(file, spec, be == FatMagic64);

        uint le = CodeSigning.ReadLE32(file, 0);
        if (le is not (MhMagic or MhMagic64))
            throw new SignException("不是有效的 Mach-O 可执行文件（iOS 只接受小端格式）");

        int page = (le == MhMagic64) ? Page16K : Page4K;
        return SignSlice(file, spec, page);
    }

    // ---- fat ----

    private static byte[] SignFat(byte[] file, MachOSignSpec spec, bool is64Fat)
    {
        int count = (int)CodeSigning.ReadBE32(file, 4);
        int archSize = is64Fat ? 32 : 20;
        if (count <= 0 || count > 32 || 8 + count * archSize > file.Length)
            throw new SignException("fat 可执行文件的头部不合法");

        var cpus = new List<(int Cpu, int Sub, int Align, byte[] Data)>();

        for (int i = 0; i < count; i++)
        {
            int off = 8 + i * archSize;
            int cpu = (int)CodeSigning.ReadBE32(file, off);
            int sub = (int)CodeSigning.ReadBE32(file, off + 4);
            ulong start = is64Fat ? ReadBE64(file, off + 8) : CodeSigning.ReadBE32(file, off + 8);
            ulong size = is64Fat ? ReadBE64(file, off + 16) : CodeSigning.ReadBE32(file, off + 12);
            int align = (int)CodeSigning.ReadBE32(file, is64Fat ? off + 24 : off + 16);

            if (size == 0 || size > int.MaxValue || start + size > (ulong)file.Length)
                throw new SignException("fat 可执行文件的切片偏移越界");

            var slice = new byte[(int)size];
            Buffer.BlockCopy(file, (int)start, slice, 0, (int)size);

            // 32 位切片（armv7）也照签 —— 现役设备用不到，但留着才不会破坏包结构
            int page = (CodeSigning.ReadLE32(slice, 0) == MhMagic64) ? Page16K : Page4K;
            cpus.Add((cpu, sub, Math.Clamp(align, 12, 20), SignSlice(slice, spec, page)));
        }

        int headerSize = 8 + cpus.Count * archSize;
        long offset = Align(headerSize, Page4K);

        var offsets = new long[cpus.Count];
        for (int i = 0; i < cpus.Count; i++)
        {
            offset = Align(offset, 1L << cpus[i].Align);
            offsets[i] = offset;
            offset += cpus[i].Data.Length;
        }
        long total = Align(offset, Page4K);
        if (total > int.MaxValue || (!is64Fat && total > uint.MaxValue))
            throw new SignException("签名后体积过大");

        var output = new byte[total];
        CodeSigning.WriteBE32(output, 0, is64Fat ? FatMagic64 : FatMagic);
        CodeSigning.WriteBE32(output, 4, (uint)cpus.Count);

        for (int i = 0; i < cpus.Count; i++)
        {
            int off = 8 + i * archSize;
            CodeSigning.WriteBE32(output, off, (uint)cpus[i].Cpu);
            CodeSigning.WriteBE32(output, off + 4, (uint)cpus[i].Sub);
            if (is64Fat)
            {
                WriteBE64(output, off + 8, (ulong)offsets[i]);
                WriteBE64(output, off + 16, (ulong)cpus[i].Data.Length);
                CodeSigning.WriteBE32(output, off + 24, (uint)cpus[i].Align);
                CodeSigning.WriteBE32(output, off + 28, 0);
            }
            else
            {
                CodeSigning.WriteBE32(output, off + 8, (uint)offsets[i]);
                CodeSigning.WriteBE32(output, off + 12, (uint)cpus[i].Data.Length);
                CodeSigning.WriteBE32(output, off + 16, (uint)cpus[i].Align);
            }
            Buffer.BlockCopy(cpus[i].Data, 0, output, (int)offsets[i], cpus[i].Data.Length);
        }
        return output;
    }

    // ---- 单个切片 ----

    private sealed class Slice
    {
        public bool Is64;
        public int HeaderSize;
        public uint CpuType;
        public uint Ncmds;
        public int CodeSigCmd = -1;
        public int LinkeditCmd = -1;
        public ulong LinkeditFileOff;
        public ulong LinkeditFileSize;
        public ulong LinkeditVmSize;
        public uint CodeSigDataOff;
        public uint CodeSigDataSize;
        public bool Encrypted;
    }

    private static Slice ParseSlice(byte[] data)
    {
        var s = new Slice();
        s.Is64 = CodeSigning.ReadLE32(data, 0) == MhMagic64;
        s.HeaderSize = s.Is64 ? 32 : 28;
        s.CpuType = CodeSigning.ReadLE32(data, 4);
        s.Ncmds = CodeSigning.ReadLE32(data, 16);

        int off = s.HeaderSize;
        for (uint i = 0; i < s.Ncmds; i++)
        {
            if (off + 8 > data.Length)
                throw new SignException("可执行文件头损坏（load command 越界）");

            uint cmd = CodeSigning.ReadLE32(data, off);
            uint size = CodeSigning.ReadLE32(data, off + 4);
            if (size < 8 || off + size > data.Length)
                throw new SignException("可执行文件头损坏（load command 长度非法）");

            switch (cmd)
            {
                case LcSegment64 when size >= 72:
                    if (SegName(data, off + 8) == "__LINKEDIT")
                    {
                        s.LinkeditCmd = off;
                        s.LinkeditVmSize = CodeSigning.ReadLE64(data, off + 32);
                        s.LinkeditFileOff = CodeSigning.ReadLE64(data, off + 40);
                        s.LinkeditFileSize = CodeSigning.ReadLE64(data, off + 48);
                    }
                    break;

                case LcSegment when size >= 56:
                    if (SegName(data, off + 8) == "__LINKEDIT")
                    {
                        s.LinkeditCmd = off;
                        s.LinkeditVmSize = CodeSigning.ReadLE32(data, off + 28);
                        s.LinkeditFileOff = CodeSigning.ReadLE32(data, off + 32);
                        s.LinkeditFileSize = CodeSigning.ReadLE32(data, off + 36);
                    }
                    break;

                case LcCodeSignature when size >= 16:
                    s.CodeSigCmd = off;
                    s.CodeSigDataOff = CodeSigning.ReadLE32(data, off + 8);
                    s.CodeSigDataSize = CodeSigning.ReadLE32(data, off + 12);
                    break;

                case LcEncryptionInfo64 when size >= 20:
                case LcEncryptionInfo when size >= 20:
                    if (CodeSigning.ReadLE32(data, off + 16) != 0) s.Encrypted = true;
                    break;
            }

            off += (int)size;
        }
        return s;
    }

    private static byte[] SignSlice(byte[] original, MachOSignSpec spec, int pageSize)
    {
        var s = ParseSlice(original);

        if (s.Encrypted)
            throw new SignException("IPA 是 App Store 加密包，必须先解密才能签名（cryptid ≠ 0）");
        if (s.CodeSigCmd < 0)
            throw new SignException("可执行文件没有签名字段（LC_CODE_SIGNATURE），无法重签");
        if (s.LinkeditCmd < 0)
            throw new SignException("可执行文件缺少 __LINKEDIT 段，无法写入签名");
        if (s.LinkeditFileOff + s.LinkeditFileSize > (ulong)original.Length)
            throw new SignException("可执行文件的 __LINKEDIT 段越界（文件被截断？）");

        byte[] requirements = CodeSigning.EmptyRequirements();
        int codeLimit;

        if (s.CodeSigDataOff is > 0 and <= int.MaxValue && s.CodeSigDataSize > 0
            && (ulong)s.CodeSigDataOff + s.CodeSigDataSize <= (ulong)original.Length)
        {
            var oldSig = new byte[s.CodeSigDataSize];
            Buffer.BlockCopy(original, (int)s.CodeSigDataOff, oldSig, 0, (int)s.CodeSigDataSize);
            requirements = CodeSigning.ExtractRequirements(oldSig) ?? requirements;
            codeLimit = (int)s.CodeSigDataOff;
        }
        else
        {
            codeLimit = original.Length;
        }

        // 签名区在文件末尾：codeLimit 就是它的起点。
        // 只有在「__LINKEDIT 里还有签名区之外的内容跑到 codeLimit 后面」这种异常布局下，
        // 才退化成整份文件一起哈希（老签名当普通数据），以免截掉真实代码。
        if ((ulong)codeLimit < s.LinkeditFileOff + s.LinkeditFileSize)
        {
            long linkeditContentEnd = (long)(s.LinkeditFileOff + s.LinkeditFileSize) - s.CodeSigDataSize;
            if (linkeditContentEnd > codeLimit) codeLimit = original.Length;
        }
        if (codeLimit > original.Length) codeLimit = original.Length;

        var content = new byte[codeLimit];
        Buffer.BlockCopy(original, 0, content, 0, codeLimit);

        int sigOff = (int)Align(codeLimit, 16);

        // ★ 关键：CodeDirectory 的哈希覆盖 load command 本身，所以
        //   LC_CODE_SIGNATURE / __LINKEDIT 的回填必须在**算签名之前**完成。
        //   签名长度又要等 CodeDirectory 建好才知道，于是「先按估算长度回填 → 算一遍 →
        //   用真实长度回填 → 再算一遍」。长度在两轮之间必然收敛（RSA 签名定长、CD 定长）。
        CodeSigning.WriteLE32(content, s.CodeSigCmd + 8, (uint)sigOff);

        byte[]? signature = null;
        int sigLen = 0;
        for (int pass = 0; pass < 5; pass++)
        {
            PatchLinkedit(content, s, sigOff, sigLen, pageSize);
            var probe = CodeSigning.BuildSignature(content, codeLimit, spec, requirements);
            if (probe.Length == sigLen)
            {
                signature = probe;
                break;
            }
            sigLen = probe.Length;
            signature = probe;
        }
        if (signature == null)
            throw new SignException("生成代码签名失败（长度未收敛）");

        int newSize = sigOff + signature.Length;

        var output = new byte[newSize];
        Buffer.BlockCopy(content, 0, output, 0, codeLimit);
        Buffer.BlockCopy(signature, 0, output, sigOff, signature.Length);
        return output;
    }

    /// <summary>回填 LC_CODE_SIGNATURE 的长度与 __LINKEDIT 的 filesize / vmsize。</summary>
    private static void PatchLinkedit(byte[] content, Slice s, int sigOff, int sigLen, int pageSize)
    {
        CodeSigning.WriteLE32(content, s.CodeSigCmd + 8, (uint)sigOff);
        CodeSigning.WriteLE32(content, s.CodeSigCmd + 12, (uint)sigLen);

        ulong newFileSize = (ulong)(sigOff + sigLen) - s.LinkeditFileOff;
        ulong newVmSize = (ulong)Align((long)newFileSize, pageSize);
        if (newVmSize < s.LinkeditVmSize) newVmSize = s.LinkeditVmSize;   // 只增不减，避免踩到后面的段

        if (s.Is64)
        {
            CodeSigning.WriteLE64(content, s.LinkeditCmd + 32, newVmSize);
            CodeSigning.WriteLE64(content, s.LinkeditCmd + 48, newFileSize);
        }
        else
        {
            CodeSigning.WriteLE32(content, s.LinkeditCmd + 28, (uint)newVmSize);
            CodeSigning.WriteLE32(content, s.LinkeditCmd + 36, (uint)newFileSize);
        }
    }

    // ---- 小工具 ----

    private static string SegName(byte[] data, int off)
    {
        if (off + 16 > data.Length) return "";
        int len = 0;
        while (len < 16 && data[off + len] != 0) len++;
        return Encoding.ASCII.GetString(data, off, len);
    }

    private static long Align(long value, long alignment)
        => alignment <= 1 ? value : (value + alignment - 1) / alignment * alignment;

    private static ulong ReadBE64(byte[] b, int o)
        => ((ulong)CodeSigning.ReadBE32(b, o) << 32) | CodeSigning.ReadBE32(b, o + 4);

    private static void WriteBE64(byte[] b, int o, ulong v)
    {
        CodeSigning.WriteBE32(b, o, (uint)(v >> 32));
        CodeSigning.WriteBE32(b, o + 4, (uint)(v & 0xFFFFFFFF));
    }

    private static string ArchName(int cpu) => cpu switch
    {
        12 => "armv7",
        0x0100000C => "arm64",
        0x0200000C => "arm64_32",
        0x01000007 => "x86_64",
        7 => "i386",
        _ => "cpu" + cpu
    };
}
