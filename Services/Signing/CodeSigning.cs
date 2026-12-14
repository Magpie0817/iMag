using System;
using System.Collections.Generic;
using System.Formats.Asn1;
using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace iMag.Services.Signing;

/// <summary>一次签名里要用的全部「身份 + 附属数据」。</summary>
public sealed class MachOSignSpec
{
    /// <summary>CodeDirectory 里的标识，iOS 上要求等于 Bundle ID。</summary>
    public string Identifier { get; set; } = "";

    /// <summary>Team ID（写进 CodeDirectory 的 team slot，也用于证书校验）。</summary>
    public string? TeamId { get; set; }

    /// <summary>Entitlements 的 plist XML 字节（来自描述文件）。</summary>
    public byte[]? Entitlements { get; set; }

    /// <summary>Info.plist 的最终字节（特殊槽 1）。主可执行文件才需要。</summary>
    public byte[]? InfoPlist { get; set; }

    /// <summary>_CodeSignature/CodeResources 的最终字节（特殊槽 3）。主可执行文件才需要。</summary>
    public byte[]? CodeResources { get; set; }

    /// <summary>签名证书；为 null 时生成 ad-hoc 签名（不写 CMS）。</summary>
    public X509Certificate2? Signer { get; set; }

    /// <summary>p12 里带的中间证书，一起塞进 CMS，省得设备端链不完整。</summary>
    public X509Certificate2Collection? Chain { get; set; }
}

/// <summary>
/// 生成 iOS 接受的内嵌代码签名（SuperBlob + CodeDirectory + CMS）。
///
/// 结构参照 Apple 的 cs_blobs.h：
///   SuperBlob (0xfade0cc0)
///     ├─ CodeDirectory (0xfade0c02)  ← 每个 4K 页的 SHA-256 + 特殊槽
///     ├─ Requirements (0xfade0c01)   ← 沿用原包的，没有就写空集合
///     ├─ Entitlements (0xfade7171)   ← 描述文件里的 Entitlements
///     └─ CMS Signature (0x10000)     ← 对 CodeDirectory 的 RSA 签名（分离式，无 signedAttrs）
///
/// 关键细节（错一个设备就装不上，而且报错完全不可读）：
///   · 特殊槽在 hashOffset **之前**，按 -1、-2 … 倒着排；
///   · 特殊槽 1/2/3/5 分别是 Info.plist / Requirements / CodeResources / Entitlements 的哈希，
///     没有对应数据时必须是全 0，而不是「空数据的哈希」；
///   · CMS 用分离式签名（不含 eContent），签名值是对 CodeDirectory blob 整体做的 SHA-256 + PKCS#1 v1.5；
///   · CMS 里不能带 signedAttrs —— 带了 iOS 大概率验不过（Apple 自己的签名也没有）。
/// </summary>
public static class CodeSigning
{
    private const uint MagicSuperBlob = 0xFADE0CC0;
    private const uint MagicCodeDirectory = 0xFADE0C02;
    private const uint MagicRequirements = 0xFADE0C01;
    private const uint MagicEntitlements = 0xFADE7171;
    private const uint MagicBlobWrapper = 0xFADE0B01;

    private const uint SlotCodeDirectory = 0;
    private const uint SlotRequirements = 2;
    private const uint SlotEntitlements = 5;
    private const uint SlotSignature = 0x10000;

    private const int PageSize = 4096;
    private const int PageSizeLog2 = 12;
    private const int HashSize = 32;
    private const int SpecialSlots = 5;

    private const uint CdVersion = 0x20400;

    // CodeDirectory flags
    private const uint FlagAdHoc = 0x0002;

    /// <summary>空的需求集合（12 字节，count = 0）。没有原包需求时用它。</summary>
    public static byte[] EmptyRequirements()
    {
        var b = new byte[12];
        WriteBE32(b, 0, MagicRequirements);
        WriteBE32(b, 4, 12);
        WriteBE32(b, 8, 0);
        return b;
    }

    /// <summary>从旧的签名里抠出 Requirements blob（沿用原包的指定需求更稳）。</summary>
    public static byte[]? ExtractRequirements(byte[] signature)
    {
        try
        {
            if (signature.Length < 12 || ReadBE32(signature, 0) != MagicSuperBlob) return null;
            uint count = ReadBE32(signature, 8);
            if (count > 64) return null;
            for (int i = 0; i < count; i++)
            {
                int entry = 12 + i * 8;
                if (entry + 8 > signature.Length) return null;
                uint type = ReadBE32(signature, entry);
                uint offset = ReadBE32(signature, entry + 4);
                if (type != SlotRequirements) continue;
                if (offset + 12 > signature.Length) return null;
                uint len = ReadBE32(signature, (int)offset + 4);
                if (len < 12 || offset + len > signature.Length) return null;
                return signature[(int)offset..(int)(offset + len)];
            }
        }
        catch
        {
            // 老签名不合法很正常 —— 直接退回空需求集合
        }
        return null;
    }

    /// <summary>生成完整的内嵌签名数据（不含对齐填充）。</summary>
    public static byte[] BuildSignature(byte[] content, int codeLimit, MachOSignSpec spec, byte[]? requirements)
    {
        requirements ??= EmptyRequirements();

        var codeDirectory = BuildCodeDirectory(content, codeLimit, spec, requirements);

        // 各 blob 先排好，再统一写 SuperBlob（索引里的偏移相对 SuperBlob 起点）
        var blobs = new List<(uint Type, byte[] Data)> { (SlotCodeDirectory, codeDirectory) };
        blobs.Add((SlotRequirements, requirements));

        if (spec.Entitlements is { Length: > 0 } ent)
            blobs.Add((SlotEntitlements, WrapBlob(MagicEntitlements, ent)));

        if (spec.Signer != null)
        {
            // ★ CMS 必须再套一层 BlobWrapper（0xfade0b01 + 长度）：
            //   SuperBlob 里的每一项都是一个「带 magic/length 的 blob」，
            //   直接把裸 ASN.1 放进去，设备端读到的 magic 就是 0x30（SEQUENCE），整段签名作废。
            blobs.Add((SlotSignature, WrapBlob(MagicBlobWrapper, BuildCms(codeDirectory, spec.Signer, spec.Chain))));
        }

        int headerSize = 12 + blobs.Count * 8;
        int total = headerSize;
        foreach (var b in blobs) total += b.Data.Length;

        var output = new byte[total];
        WriteBE32(output, 0, MagicSuperBlob);
        WriteBE32(output, 4, (uint)total);
        WriteBE32(output, 8, (uint)blobs.Count);

        int offset = headerSize;
        for (int i = 0; i < blobs.Count; i++)
        {
            WriteBE32(output, 12 + i * 8, blobs[i].Type);
            WriteBE32(output, 12 + i * 8 + 4, (uint)offset);
            Buffer.BlockCopy(blobs[i].Data, 0, output, offset, blobs[i].Data.Length);
            offset += blobs[i].Data.Length;
        }
        return output;
    }

    /// <summary>CodeDirectory：真正被逐页哈希的那一块。</summary>
    private static byte[] BuildCodeDirectory(byte[] content, int codeLimit, MachOSignSpec spec, byte[] requirements)
    {
        int nCodeSlots = (codeLimit + PageSize - 1) / PageSize;

        var ident = Encoding.UTF8.GetBytes(spec.Identifier ?? "");
        var team = string.IsNullOrEmpty(spec.TeamId) ? Array.Empty<byte>() : Encoding.UTF8.GetBytes(spec.TeamId!);

        int identOffset = 88;                                  // 固定头长度
        int teamOffset = team.Length > 0 ? identOffset + ident.Length + 1 : 0;
        // 布局：头(88) → ident → team → 特殊槽(倒序) → 代码页。
        // hashOffset 指向「代码页第 0 槽」，所以必须把 5 个特殊槽的长度一起算进去；
        // 少算这一段的直接后果是特殊槽的哈希会盖掉 ident 字符串，设备端一律验签失败。
        int baseOffset = identOffset + ident.Length + 1 + (team.Length > 0 ? team.Length + 1 : 0);
        int hashOffset = baseOffset + SpecialSlots * HashSize;
        int length = hashOffset + nCodeSlots * HashSize;

        var cd = new byte[length];
        WriteBE32(cd, 0, MagicCodeDirectory);
        WriteBE32(cd, 4, (uint)length);
        WriteBE32(cd, 8, CdVersion);
        WriteBE32(cd, 12, spec.Signer == null ? FlagAdHoc : 0u);   // flags
        WriteBE32(cd, 16, (uint)hashOffset);
        WriteBE32(cd, 20, (uint)identOffset);
        WriteBE32(cd, 24, (uint)SpecialSlots);                      // nSpecialSlots
        WriteBE32(cd, 28, (uint)nCodeSlots);
        WriteBE32(cd, 32, (uint)codeLimit);
        cd[36] = HashSize;
        cd[37] = 2;                                                 // hashType = SHA-256
        cd[38] = 0;                                                 // platform
        cd[39] = PageSizeLog2;
        // spare2(40..43) = 0
        // scatterOffset(44..47) = 0
        WriteBE32(cd, 48, (uint)teamOffset);
        // spare3(52..55) = 0
        // codeLimit64(56..63) = 0
        // execSegBase/Limit/Flags(64..87) = 0

        Encoding.UTF8.GetBytes(spec.Identifier ?? "").CopyTo(cd, identOffset);
        if (team.Length > 0) team.CopyTo(cd, teamOffset);

        // ---- 特殊槽：hashOffset - 32 * slot ----
        WriteSpecialSlot(cd, hashOffset, 1, spec.InfoPlist);
        WriteSpecialSlot(cd, hashOffset, 2, requirements);
        WriteSpecialSlot(cd, hashOffset, 3, spec.CodeResources);
        WriteSpecialSlot(cd, hashOffset, 4, null);
        WriteSpecialSlot(cd, hashOffset, 5, spec.Entitlements);

        // ---- 代码页：从文件头开始，每 4K 一页 ----
        for (int i = 0; i < nCodeSlots; i++)
        {
            int start = i * PageSize;
            int size = Math.Min(PageSize, codeLimit - start);
            var hash = SHA256.HashData(new ReadOnlySpan<byte>(content, start, size));
            Buffer.BlockCopy(hash, 0, cd, hashOffset + i * HashSize, HashSize);
        }

        return cd;
    }

    private static void WriteSpecialSlot(byte[] cd, int hashOffset, int slot, byte[]? data)
    {
        if (data == null || data.Length == 0) return;      // 留全 0
        int pos = hashOffset - HashSize * slot;
        if (pos < 0) return;
        var hash = SHA256.HashData(data);
        Buffer.BlockCopy(hash, 0, cd, pos, HashSize);
    }

    /// <summary>给 blob 套上 8 字节头（magic + 长度）。</summary>
    private static byte[] WrapBlob(uint magic, byte[] payload)
    {
        var b = new byte[8 + payload.Length];
        WriteBE32(b, 0, magic);
        WriteBE32(b, 4, (uint)b.Length);
        Buffer.BlockCopy(payload, 0, b, 8, payload.Length);
        return b;
    }

    // ---- CMS ----

    /// <summary>
    /// 手写 CMS SignedData（分离式）。用 System.Formats.Asn1 直接编 DER，
    /// 而不用 SignedCms —— 后者会强行塞签名的属性（contentType / messageDigest / signingTime），
    /// 与 Apple 的格式不一致。
    ///
    /// **两种私钥都要支持**：付费账号的证书可能是 RSA，而免费 Apple ID 签出来的
    /// 开发者证书（Xcode 自动创建的那种）是 ECDSA P-256 —— 只认 RSA 的话，
    /// 好不容易拿到的免费证书会在这一步报「证书私钥不可用」。
    /// ECDSA 的签名值必须是 DER 序列（SEQUENCE { r, s }），不能给裸 r||s。
    /// </summary>
    private static byte[] BuildCms(byte[] codeDirectory, X509Certificate2 signer, X509Certificate2Collection? chain)
    {
        byte[] signature;
        bool isEc;

        using (var ec = signer.GetECDsaPrivateKey())
        {
            if (ec != null)
            {
                signature = ec.SignData(codeDirectory, HashAlgorithmName.SHA256,
                                        DSASignatureFormat.Rfc3279DerSequence);
                isEc = true;
            }
            else
            {
                using var rsa = signer.GetRSAPrivateKey()
                    ?? throw new SignException("证书私钥不可用（p12 里必须包含私钥）");
                signature = rsa.SignData(codeDirectory, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                isEc = false;
            }
        }

        var serial = SerialBigEndian(signer);

        var writer = new AsnWriter(AsnEncodingRules.DER);
        using (writer.PushSequence())                                   // ContentInfo
        {
            writer.WriteObjectIdentifier("1.2.840.113549.1.7.2");        // signedData
            using (writer.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 0, isConstructed: true)))
            using (writer.PushSequence())                               // SignedData
            {
                writer.WriteInteger(1);                                 // version

                using (writer.PushSetOf())                              // digestAlgorithms
                using (writer.PushSequence())
                {
                    writer.WriteObjectIdentifier("2.16.840.1.101.3.4.2.1");   // sha256
                    writer.WriteNull();
                }

                using (writer.PushSequence())                           // encapContentInfo（分离式，无内容）
                {
                    writer.WriteObjectIdentifier("1.2.840.113549.1.7.1");     // data
                }

                using (writer.PushSetOf(new Asn1Tag(TagClass.ContextSpecific, 0, isConstructed: true)))
                {
                    writer.WriteEncodedValue(signer.RawData);
                    if (chain != null)
                    {
                        foreach (var c in chain)
                        {
                            if (c.Thumbprint == signer.Thumbprint) continue;
                            // 只带中间证书；根证书带上也无害，但没必要
                            if (c.SubjectName.RawData.AsSpan().SequenceEqual(c.IssuerName.RawData)) continue;
                            writer.WriteEncodedValue(c.RawData);
                        }
                    }
                }

                using (writer.PushSetOf())                              // signerInfos
                using (writer.PushSequence())                           // SignerInfo
                {
                    writer.WriteInteger(1);
                    using (writer.PushSequence())                       // issuerAndSerialNumber
                    {
                        writer.WriteEncodedValue(signer.IssuerName.RawData);
                        writer.WriteInteger(serial);
                    }
                    using (writer.PushSequence())
                    {
                        writer.WriteObjectIdentifier("2.16.840.1.101.3.4.2.1");
                        writer.WriteNull();
                    }
                    if (isEc)
                    {
                        // ecdsa-with-SHA256：参数必须缺省（写 NULL 反而不合规）
                        using (writer.PushSequence())
                            writer.WriteObjectIdentifier("1.2.840.10045.4.3.2");
                    }
                    else
                    {
                        using (writer.PushSequence())
                        {
                            writer.WriteObjectIdentifier("1.2.840.113549.1.1.1");   // rsaEncryption
                            writer.WriteNull();
                        }
                    }
                    writer.WriteOctetString(signature);
                }
            }
        }
        return writer.Encode();
    }

    /// <summary>证书序列号：GetSerialNumber() 是小端，CMS 里要写大端正整数。</summary>
    private static byte[] SerialBigEndian(X509Certificate2 cert)
    {
        var le = cert.GetSerialNumber();
        Array.Reverse(le);
        int start = 0;
        while (start < le.Length - 1 && le[start] == 0) start++;
        var result = new byte[le.Length - start];
        Array.Copy(le, start, result, 0, result.Length);

        // 最高位为 1 时要补一个 0x00，否则会被解释成负数
        if ((result[0] & 0x80) != 0)
        {
            var padded = new byte[result.Length + 1];
            Buffer.BlockCopy(result, 0, padded, 1, result.Length);
            return padded;
        }
        return result;
    }

    // ---- 字节序 ----

    internal static uint ReadBE32(byte[] b, int o)
        => (uint)((b[o] << 24) | (b[o + 1] << 16) | (b[o + 2] << 8) | b[o + 3]);

    internal static void WriteBE32(byte[] b, int o, uint v)
    {
        b[o] = (byte)(v >> 24);
        b[o + 1] = (byte)(v >> 16);
        b[o + 2] = (byte)(v >> 8);
        b[o + 3] = (byte)v;
    }

    internal static void WriteLE32(byte[] b, int o, uint v)
    {
        b[o] = (byte)v;
        b[o + 1] = (byte)(v >> 8);
        b[o + 2] = (byte)(v >> 16);
        b[o + 3] = (byte)(v >> 24);
    }

    internal static uint ReadLE32(byte[] b, int o)
        => (uint)((b[o + 3] << 24) | (b[o + 2] << 16) | (b[o + 1] << 8) | b[o]);

    internal static void WriteLE64(byte[] b, int o, ulong v)
    {
        WriteLE32(b, o, (uint)(v & 0xFFFFFFFF));
        WriteLE32(b, o + 4, (uint)(v >> 32));
    }

    internal static ulong ReadLE64(byte[] b, int o)
        => ReadLE32(b, o) | ((ulong)ReadLE32(b, o + 4) << 32);
}

/// <summary>签名过程中可以直接展示给用户的原因。</summary>
public sealed class SignException : Exception
{
    public SignException(string message) : base(message) { }
}
