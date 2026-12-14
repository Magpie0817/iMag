using System;
using System.Collections.Generic;
using System.Text;

namespace iMag.Services;

/// <summary>
/// 32 位 iBoot（iBSS / iBEC）二进制补丁。
///
/// 替代 iBoot32Patcher：随包的 Windows 构建在 iOS 7.1.2（iBoot-1940）上
/// MOVW 搜索失效，连已知的 pwned 镜像都认不出来，所以按 iBoot32Patcher
/// 的算法重新实现两份必需补丁：
///
///   1) RSA 校验：找到 verify_shsh 函数里的 MOVW Rx, #'RT'（证书类型 "CERT"），
///      回溯到函数头（PUSH {R4-R7,LR}），再找指向它的 BL，替换成
///      MOVS R0,#0 ; STR R0,[R3]（即校验恒返回 0）。
///   2) boot-args：把默认串 "rd=md0 nand-enable-reformat=1 -progress" 换成
///      自定义串；放不下就挪到 "Reliance on this certificate" 文案处，
///      改指针字面量，并把 null_str 的 LDR 改指向新的 boot-args，保证一定生效。
///
/// 输入是 xpwntool 解出来的裸 iBoot（不含 IMG3 头）。
/// </summary>
public static class IbootPatch
{
    private const string BootArgsPrefix = "rd=md0";
    private const string RelianceCert = "Reliance on this certificate";

    /// <summary>是否属于 iOS 5-7 那套（verify_shsh 里有 MOVW #'RT'）。</summary>
    public static bool IsMovwImage(byte[] buf) => FindMovwRt(buf) >= 0;

    /// <summary>打全套补丁（从固件提取的路径用）。</summary>
    public static bool Apply(byte[] buf, string? bootArgs)
    {
        bool changed = false;
        if (bootArgs != null && bootArgs.Length > 0)
            changed |= PatchBootArgs(buf, bootArgs);
        changed |= PatchRsaCheck(buf);
        return changed;
    }

    /// <summary>只关签名校验（随包 pwned iBSS 用：它本来就没校验，补不到也正常）。</summary>
    public static bool ApplyRsa(byte[] buf) => PatchRsaCheck(buf);

    /// <summary>只改 boot-args（随包 pwned iBEC 用，其 DATA 已明文但 boot-args 还是出厂默认）。</summary>
    public static bool ApplyBootArgs(byte[] buf, string bootArgs)
        => bootArgs.Length > 0 && PatchBootArgs(buf, bootArgs);

    // ------------------------------------------------------------------ RSA

    private static bool PatchRsaCheck(byte[] buf)
    {
        int bl = FindRsaBl(buf);
        if (bl < 0) return false;

        // BL verify_shsh → MOVS R0,#0 ; STR R0,[R3]
        buf[bl] = 0x00; buf[bl + 1] = 0x20; buf[bl + 2] = 0x18; buf[bl + 3] = 0x60;
        return true;
    }

    /// <summary>
    /// 两套定位法（与 iBoot32Patcher 一致）：
    ///   iOS 5-7：verify_shsh 里 MOVW Rx, #'RT'（"CERT" 的类型字段）；
    ///   其它：直接找 "CERT" 字符串的 LDR 引用。
    /// 找到锚点后回溯函数头，再找指向它的 BL。
    /// </summary>
    private static int FindRsaBl(byte[] buf)
    {
        int anchor = FindMovwRt(buf);
        // IMG3 标签在文件里是反序存的：'CERT' 常量落盘为 "TREC"
        if (anchor < 0) anchor = IndexOf(buf, new byte[] { (byte)'T', (byte)'R', (byte)'E', (byte)'C' });
        if (anchor < 0) return -1;

        int top = FindPushPrologue(buf, anchor, 0x500);
        if (top < 0) return -1;
        return FindBlTo(buf, top + 1);   // +1 = Thumb 位
    }

    /// <summary>扫描 MOVW Rx, #0x5254（"RT"，来自 "CERT"）。</summary>
    private static int FindMovwRt(byte[] b)
    {
        for (int i = 0; i + 4 <= b.Length; i += 2)
        {
            int hw1 = b[i] | (b[i + 1] << 8);
            int hw2 = b[i + 2] | (b[i + 3] << 8);
            if ((hw1 & 0xFFF0) != 0xF240) continue;      // MOVW 模板 + imm4
            if ((hw2 & 0x8000) != 0) continue;           // bit31 必须为 0
            int imm4 = hw1 & 0xF;
            int iBit = (hw1 >> 10) & 1;
            int imm3 = (hw2 >> 12) & 7;
            int imm8 = hw2 & 0xFF;
            int val = (imm4 << 12) | (iBit << 11) | (imm3 << 8) | imm8;
            if (val == 0x5254) return i;
        }
        return -1;
    }

    /// <summary>从 movw 往回找 PUSH {R4-R7,LR}（半字 0xB5F0）。</summary>
    private static int FindPushPrologue(byte[] b, int from, int window)
    {
        int low = Math.Max(0, from - window);
        for (int i = from; i >= low; i -= 2)
        {
            if (i + 2 > b.Length) continue;
            int hw = b[i] | (b[i + 1] << 8);
            if (hw == 0xB5F0) return i;
        }
        return -1;
    }

    /// <summary>找目标为 functionTop 的 Thumb BL。</summary>
    private static int FindBlTo(byte[] b, int targetOffset)
    {
        for (int i = 0; i + 4 <= b.Length; i += 2)
        {
            int hw1 = b[i] | (b[i + 1] << 8);
            int hw2 = b[i + 2] | (b[i + 3] << 8);
            if ((hw1 & 0xF800) != 0xF000) continue;
            if ((hw2 & 0xD000) != 0xD000) continue;

            int s = (hw1 >> 10) & 1;
            int imm10 = hw1 & 0x3FF;
            int j1 = (hw2 >> 13) & 1;
            int j2 = (hw2 >> 11) & 1;
            int xBit = (hw2 >> 12) & 1;      // BL 的 bit0（Thumb 位），目标地址是奇数
            int imm11 = hw2 & 0x7FF;
            int i1 = (~(j1 ^ s)) & 1;
            int i2 = (~(j2 ^ s)) & 1;
            int imm32 = (s << 24) | (i1 << 23) | (i2 << 22) | (imm10 << 12) | (imm11 << 1) | xBit;
            if ((imm32 & 0x01000000) != 0) imm32 |= unchecked((int)0xFE000000);  // 符号扩展

            int dest = i + 4 + imm32;
            if (dest == targetOffset) return i;
        }
        return -1;
    }

    // ------------------------------------------------------------------ boot-args

    /// <summary>boot-args 改写点（全部是文件内偏移）。</summary>
    private struct BootArgsFix
    {
        public int StrLoc, OrigLen, Xref, WriteAt, Ldr, LdrRd, Cmp, It, NullReg, LdrNull, Imm8;
    }

    /// <summary>
    /// 定位 boot-args 改写点。不同 iBoot 版本的控制流不一样：
    ///   iOS 7（iBoot-1940）：LDR r1,=[bootargs] / CMP / IT / MOV，空串 LDR 在 CMP 后较远处；
    ///   iOS 6（iBoot-1940.10.58 一类）：LDR r1,=[bootargs] / CMP r4,#0 / LDR r6,=[空串] /
    ///   IT NE / MOV r6,r1 —— 空串 LDR 紧贴 CMP。
    /// 所以 LDR 的搜索窗口从 CMP 起算，取窗口内**最后一个**装载目标寄存器的 LDR。
    /// </summary>
    private static bool TryLocateBootArgs(byte[] buf, string bootArgs, out BootArgsFix fix, out string why)
    {
        fix = default;
        why = "";

        // 不写死整串：不同版本默认串长度不同（iPad2,7 是 "rd=md0 nand-enable-reformat=1 -v"），
        // 按 "rd=md0" 定位后读到 \0 为准。同一串可能在帮助文本里再出现一次，
        // 所以逐个候选试，认指针字面量为准。
        uint baseAddr = ReadU32(buf, 0x20) & 0xFFFFF000;
        var needle = Encoding.ASCII.GetBytes(BootArgsPrefix);
        for (int strLoc = IndexOf(buf, needle); strLoc >= 0; strLoc = IndexOf(buf, needle, strLoc + 1))
        {
            int origLen = 0;
            while (strLoc + origLen < buf.Length && buf[strLoc + origLen] != 0) origLen++;
            if (origLen > 0x100) continue;

            int xref = FindU32(buf, baseAddr + (uint)strLoc);
            if (xref < 0) { why = $"串@{strLoc:X} 没有对应指针（基址 {baseAddr:X8}）"; continue; }

            int writeAt = strLoc;
            if (bootArgs.Length > origLen)
            {
                int reliance = IndexOf(buf, Encoding.ASCII.GetBytes(RelianceCert));
                if (reliance < 0) { why = "找不到可挪用的长串位置（Reliance…）"; continue; }
                writeAt = reliance;
            }
            if (writeAt + bootArgs.Length + 1 > buf.Length) { why = "写入越界"; continue; }

            int ldr = FindLdrTo(buf, xref);
            if (ldr < 0) { why = $"指针@{xref:X} 回溯不到 LDR"; continue; }
            int ldrRd = ((buf[ldr] | (buf[ldr + 1] << 8)) >> 8) & 7;

            int cmp = FindCmpZero(buf, ldr);
            if (cmp < 0) { why = "LDR 后找不到 CMP Rx,#0"; continue; }

            int it = FindItEqNe(buf, cmp);
            if (it < 0) { why = "CMP 后找不到 IT"; continue; }

            int movOff = it + 2;
            if (movOff + 2 > buf.Length) { why = "IT 后越界"; continue; }
            int movHw = buf[movOff] | (buf[movOff + 1] << 8);
            int movRd = movHw & 7;
            int movRs = (movHw >> 3) & 7;

            int nullReg = ldrRd == movRs ? movRd : movRs;
            int ldrNull = FindLastLdrRd(buf, cmp, 0x200, nullReg);
            if (ldrNull < 0) { why = $"CMP 后找不到装载 r{nullReg} 的 LDR"; continue; }

            // LDR(literal) 的寻址基址是 (pc+4) 按 4 对齐后的地址，不是指令自身偏移；
            // 直接用 ldrNull 会算出非 4 的倍数（0x1CA3E 这种 ≡2 的偏移必错）。
            int pcBase = (ldrNull + 4) & ~3;
            int diff = xref - pcBase;
            if (diff < 0 || diff % 4 != 0 || diff / 4 > 0xFF)
            {
                why = $"LDR(null)@{ldrNull:X} 基址@{pcBase:X} 到指针@{xref:X} 距离 {diff:X} 不是合法 imm8";
                continue;
            }

            fix = new BootArgsFix
            {
                StrLoc = strLoc, OrigLen = origLen, Xref = xref, WriteAt = writeAt,
                Ldr = ldr, LdrRd = ldrRd, Cmp = cmp, It = it,
                NullReg = nullReg, LdrNull = ldrNull, Imm8 = diff / 4,
            };
            return true;
        }

        if (why.Length == 0) why = "文件里没有 \"" + BootArgsPrefix + "\"";
        return false;
    }

    /// <summary>诊断用：说明 boot-args 改写能否成功、卡在哪一步。</summary>
    public static string DiagnoseBootArgs(byte[] buf, string bootArgs)
        => TryLocateBootArgs(buf, bootArgs, out var f, out var why)
            ? $"OK str@{f.StrLoc:X} ptr@{f.Xref:X} ldr@{f.Ldr:X} cmp@{f.Cmp:X} it@{f.It:X} " +
              $"nullReg=r{f.NullReg} ldrNull@{f.LdrNull:X} imm8={f.Imm8} 写@{f.WriteAt:X}"
            : "失败：" + why;

    private static bool PatchBootArgs(byte[] buf, string bootArgs)
    {
        if (!TryLocateBootArgs(buf, bootArgs, out var f, out var why))
        {
            DiagTracer.Trace("IbootPatch", "boot-args 未改写：" + why);
            return false;
        }

        // ---- 落笔：写串 → 改指针 → 改 null 检查用的 LDR
        var bytes = Encoding.ASCII.GetBytes(bootArgs);
        Array.Copy(bytes, 0, buf, f.WriteAt, bytes.Length);
        buf[f.WriteAt + bytes.Length] = 0;

        if (f.WriteAt != f.StrLoc)
            WriteU32(buf, f.Xref, (ReadU32(buf, 0x20) & 0xFFFFF000) + (uint)f.WriteAt);

        int hw = buf[f.LdrNull] | (buf[f.LdrNull + 1] << 8);
        hw = (hw & 0xFF00) | f.Imm8;
        buf[f.LdrNull] = (byte)(hw & 0xFF);
        buf[f.LdrNull + 1] = (byte)(hw >> 8);
        return true;
    }

    private static int FindLdrTo(byte[] b, int target)
    {
        int low = Math.Max(0, target - 0x420);
        for (int i = target - 2; i >= low; i -= 2)
        {
            if (i + 2 > b.Length) continue;
            int hw = b[i] | (b[i + 1] << 8);
            if ((hw & 0xF800) != 0x4800) continue;
            int pc = (i + 4) & ~3;
            int addr = pc + (hw & 0xFF) * 4;
            if (addr == target) return i;
        }
        return -1;
    }

    /// <summary>从 LDR 往后 0x100 字节内找任意 CMP Rx, #0（原实现不限定寄存器）。</summary>
    private static int FindCmpZero(byte[] b, int from)
    {
        int end = Math.Min(b.Length - 2, from + 0x100);
        for (int i = from; i < end; i += 2)
        {
            int hw = b[i] | (b[i + 1] << 8);
            if ((hw & 0xF800) != 0x2800) continue;
            if ((hw & 0xFF) != 0) continue;
            return i;
        }
        return -1;
    }

    private static int FindItEqNe(byte[] b, int from)
    {
        for (int i = from; i < Math.Min(b.Length - 2, from + 0x40); i += 2)
        {
            int hw = b[i] | (b[i + 1] << 8);
            if (hw == 0xBF08 || hw == 0xBF18) return i;
        }
        return -1;
    }

    private static int FindLastLdrRd(byte[] b, int from, int window, int rd)
    {
        int last = -1;
        int end = Math.Min(b.Length - 2, from + window);
        for (int i = from; i < end; i += 2)
        {
            int hw = b[i] | (b[i + 1] << 8);
            if ((hw & 0xF800) != 0x4800) continue;
            if (((hw >> 8) & 7) == rd) last = i;
        }
        return last;
    }

    // ------------------------------------------------------------------ 工具

    private static int IndexOf(byte[] haystack, byte[] needle) => IndexOf(haystack, needle, 0);

    private static int IndexOf(byte[] haystack, byte[] needle, int from)
    {
        for (int i = Math.Max(0, from); i + needle.Length <= haystack.Length; i++)
        {
            int j = 0;
            while (j < needle.Length && haystack[i + j] == needle[j]) j++;
            if (j == needle.Length) return i;
        }
        return -1;
    }

    private static int FindU32(byte[] b, uint value)
    {
        for (int i = 0; i + 4 <= b.Length; i++)
            if (ReadU32(b, i) == value) return i;
        return -1;
    }

    private static uint ReadU32(byte[] b, int at)
        => (uint)(b[at] | (b[at + 1] << 8) | (b[at + 2] << 16) | (b[at + 3] << 24));

    private static void WriteU32(byte[] b, int at, uint v)
    {
        b[at] = (byte)v;
        b[at + 1] = (byte)(v >> 8);
        b[at + 2] = (byte)(v >> 16);
        b[at + 3] = (byte)(v >> 24);
    }
}
