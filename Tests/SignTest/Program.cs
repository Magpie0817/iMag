using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using iMag.Services.Signing;

/// <summary>
/// 代码签名内核的自检：造一个最小的 arm64 Mach-O，走一遍真实的重签流程，
/// 再把生成的 SuperBlob / CodeDirectory 逐字段解出来核对。
/// 只用于沙箱验证（没有设备，靠结构自洽 + 哈希一致来证明签名是合法的）。
/// </summary>
internal static class Program
{
    private static int _failures;

    private static int Main()
    {
        Console.WriteLine("=== Mach-O 重签 + CodeDirectory 自检 ===");

        var thin = BuildThin();
        var entitlements = PlistWriter.ToXml(new Dictionary<string, object?>
        {
            ["application-identifier"] = "ABCDE12345.com.test.app",
            ["get-task-allow"] = true
        });
        var infoPlist = PlistWriter.ToXml(new Dictionary<string, object?>
        {
            ["CFBundleIdentifier"] = "com.test.app"
        });
        var codeResources = PlistWriter.ToXml(new Dictionary<string, object?>
        {
            ["files2"] = new Dictionary<string, object?>()
        });

        var spec = new MachOSignSpec
        {
            Identifier = "com.test.app",
            TeamId = "ABCDE12345",
            Entitlements = entitlements,
            InfoPlist = infoPlist,
            CodeResources = codeResources
        };

        byte[] signed = MachO.Sign(thin, spec);
        Console.WriteLine($"原始 {thin.Length} 字节 → 签名后 {signed.Length} 字节");

        CheckSuperBlob(signed, infoPlist, codeResources, entitlements);
        CheckFat();
        CheckCms();
        CheckCmsEc();
        CheckProvision();

        Console.WriteLine(_failures == 0 ? "\n全部通过" : $"\n失败 {_failures} 项");
        return _failures == 0 ? 0 : 1;
    }

    // ---- 校验 ----

    private static void CheckSuperBlob(byte[] file, byte[] infoPlist, byte[] codeResources, byte[] entitlements)
    {
        var (csOff, csSize, linkeditOff, linkeditSize) = ReadLoadCommands(file);
        Check(csOff > 0, "找到 LC_CODE_SIGNATURE");
        Check(linkeditOff > 0, "找到 __LINKEDIT");
        Check(csOff + csSize == file.Length, "签名区位于文件末尾");
        Check((ulong)(linkeditSize) == (ulong)(file.Length - linkeditOff), "__LINKEDIT.filesize 已按新长度回填");
        Check(csOff % 16 == 0, "签名区 16 字节对齐");

        Check(ReadBE32(file, csOff) == 0xFADE0CC0, "SuperBlob magic 正确");
        uint blobLength = ReadBE32(file, csOff + 4);
        uint count = ReadBE32(file, csOff + 8);
        Check(blobLength == csSize, "SuperBlob 长度与 LC_CODE_SIGNATURE 一致");
        Check(count is >= 3 and <= 4, "SuperBlob 里有 CodeDirectory + Requirements + Entitlements（+CMS）");

        int cdOff = -1, reqOff = -1, entOff = -1;
        for (int i = 0; i < count; i++)
        {
            uint type = ReadBE32(file, (int)(csOff + 12 + i * 8));
            uint offset = ReadBE32(file, (int)(csOff + 12 + i * 8 + 4));
            switch (type)
            {
                case 0: cdOff = (int)(csOff + offset); break;
                case 2: reqOff = (int)(csOff + offset); break;
                case 5: entOff = (int)(csOff + offset); break;
            }
        }
        Check(cdOff > 0 && reqOff > 0 && entOff > 0, "三个 blob 都能定位到");

        // ---- CodeDirectory ----
        Check(ReadBE32(file, cdOff) == 0xFADE0C02, "CodeDirectory magic 正确");
        uint cdLength = ReadBE32(file, cdOff + 4);
        uint hashOffset = ReadBE32(file, cdOff + 16);
        uint identOffset = ReadBE32(file, cdOff + 20);
        uint nSpecial = ReadBE32(file, cdOff + 24);
        uint nCode = ReadBE32(file, cdOff + 28);
        uint codeLimit = ReadBE32(file, cdOff + 32);
        int hashSize = file[cdOff + 36];
        int hashType = file[cdOff + 37];
        int pageSize = file[cdOff + 39];
        uint teamOffset = ReadBE32(file, cdOff + 48);

        Check(cdLength == hashOffset + nCode * (uint)hashSize, "CD.length = hashOffset + nCodeSlots*hashSize");
        Console.WriteLine($"    [debug] csOff={csOff} csSize={csSize} cdOff={cdOff} cdLength={cdLength} hashOffset={hashOffset} identOffset={identOffset} nCode={nCode} codeLimit={codeLimit}");
        Check(hashSize == 32 && hashType == 2, "哈希算法 = SHA-256");
        Check(pageSize == 12, "页大小 = 4096");
        Check(codeLimit <= csOff && csOff - codeLimit < 16, "codeLimit = 签名区起点（允许 16 字节对齐填充）");
        Check(nSpecial == 5, "特殊槽数量 = 5");
        Check(nCode == (codeLimit + 4095) / 4096, "代码页数量与 codeLimit 匹配");

        Check(ReadAscii(file, cdOff + (int)identOffset) == "com.test.app", "ident = Bundle ID");
        Check(ReadAscii(file, cdOff + (int)teamOffset) == "ABCDE12345", "team = Team ID");

        // 特殊槽位置：标识/团队字符串之后才是特殊槽，绝不能压到字符串上
        uint minHashOffset = identOffset + (uint)"com.test.app".Length + 1
                             + (uint)"ABCDE12345".Length + 1 + 5 * (uint)hashSize;
        Check(hashOffset == minHashOffset, "hashOffset 已为 5 个特殊槽留出空间");

        CheckSlot(file, cdOff, (int)hashOffset, 1, infoPlist, "槽 1 = Info.plist");
        CheckSlot(file, cdOff, (int)hashOffset, 3, codeResources, "槽 3 = CodeResources");
        CheckSlot(file, cdOff, (int)hashOffset, 5, entitlements, "槽 5 = Entitlements");
        Check(AllZero(file, cdOff + (int)hashOffset - 32 * 4, 32), "未使用槽 4 保持全 0");

        // Requirements：空集合（0xfade0c01 / 长度 12 / count 0），槽 2 必须是它的哈希
        Check(ReadBE32(file, reqOff) == 0xFADE0C01 && ReadBE32(file, reqOff + 4) == 12, "Requirements 是合法空集合");
        CheckSlot(file, cdOff, (int)hashOffset, 2, file[reqOff..(reqOff + 12)], "槽 2 = Requirements");

        // Entitlements blob 头
        Check(ReadBE32(file, entOff) == 0xFADE7171, "Entitlements blob magic 正确");

        // 代码页哈希
        int badPages = 0;
        for (int i = 0; i < nCode; i++)
        {
            int start = i * 4096;
            int size = Math.Min(4096, (int)codeLimit - start);
            var expect = SHA256.HashData(file.AsSpan(start, size));
            var actual = file.AsSpan(cdOff + (int)hashOffset + i * 32, 32);
            if (!expect.AsSpan().SequenceEqual(actual)) badPages++;
        }
        Check(badPages == 0, $"所有 {nCode} 个代码页哈希一致");
    }

    private static void CheckSlot(byte[] file, int cdOff, int hashOffset, int slot, byte[] payload, string label)
    {
        var expect = SHA256.HashData(payload);
        var actual = file.AsSpan(cdOff + hashOffset - 32 * slot, 32);
        Check(expect.AsSpan().SequenceEqual(actual), label);
    }

    private static bool AllZero(byte[] b, int off, int len)
    {
        for (int i = 0; i < len; i++) if (b[off + i] != 0) return false;
        return true;
    }

    private static void CheckFat()
    {
        // 两个切片拼成 fat（模拟 armv7 + arm64 的老包）
        var a = BuildThin();
        var b = BuildThin();
        const int headerSize = 8 + 2 * 20;
        int off1 = Align(headerSize, 0x1000);
        int off2 = Align(off1 + a.Length, 0x1000);
        var fat = new byte[off2 + b.Length];

        WriteBE32(fat, 0, 0xCAFEBABE);
        WriteBE32(fat, 4, 2);
        WriteBE32(fat, 8, 12); WriteBE32(fat, 12, 9); WriteBE32(fat, 16, (uint)off1);
        WriteBE32(fat, 20, (uint)a.Length); WriteBE32(fat, 24, 12);
        WriteBE32(fat, 28, 0x0100000C); WriteBE32(fat, 32, 0); WriteBE32(fat, 36, (uint)off2);
        WriteBE32(fat, 40, (uint)b.Length); WriteBE32(fat, 44, 12);

        Buffer.BlockCopy(a, 0, fat, off1, a.Length);
        Buffer.BlockCopy(b, 0, fat, off2, b.Length);

        var spec = new MachOSignSpec { Identifier = "com.test.app", TeamId = "ABCDE12345" };
        var signedFat = MachO.Sign(fat, spec);

        Check(ReadBE32(signedFat, 0) == 0xCAFEBABE, "fat 头保持");
        Check(ReadBE32(signedFat, 4) == 2, "fat 切片数不变");
        uint newOff1 = ReadBE32(signedFat, 16);
        uint newOff2 = ReadBE32(signedFat, 36);
        Check(newOff1 % 0x1000 == 0 && newOff2 % 0x1000 == 0, "fat 切片按页对齐");
        Check(ReadLE32(signedFat, (int)newOff1) == 0xFEEDFACF, "切片 1 仍是 Mach-O");
        Check(ReadLE32(signedFat, (int)newOff2) == 0xFEEDFACF, "切片 2 仍是 Mach-O");
        Check(signedFat.Length >= newOff2 + ReadBE32(signedFat, 40), "fat 总长度覆盖最后一个切片");

        var info = MachO.Inspect(signedFat);
        Check(info.IsMachO && info.IsFat, "Inspect 能识别 fat 包");
    }

    private static void CheckCms()
    {
        Console.WriteLine("--- CMS（带证书）---");
        using var rsa = RSA.Create(2048);
        var req = new System.Security.Cryptography.X509Certificates.CertificateRequest(
            "CN=iPhone Distribution: Test Co (ABCDE12345), OU=ABCDE12345",
            rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var cert = req.CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddDays(365));

        var spec = new MachOSignSpec
        {
            Identifier = "com.test.app",
            TeamId = "ABCDE12345",
            Signer = cert
        };
        var signed = MachO.Sign(BuildThin(), spec);

        var (csOff, csSize, _, _) = ReadLoadCommands(signed);
        uint count = ReadBE32(signed, csOff + 8);
        int cmsOff = -1, cmsLen = 0, cdOff = -1, cdLen = 0;
        for (int i = 0; i < count; i++)
        {
            uint type = ReadBE32(signed, (int)(csOff + 12 + i * 8));
            uint offset = ReadBE32(signed, (int)(csOff + 12 + i * 8 + 4));
            if (type == 0x10000)
            {
                cmsOff = (int)(csOff + offset);
                cmsLen = (int)ReadBE32(signed, cmsOff + 4);
            }
            else if (type == 0)
            {
                cdOff = (int)(csOff + offset);
                cdLen = (int)ReadBE32(signed, cdOff + 4);
            }
        }
        Check(cmsOff > 0 && cmsLen > 0, "SuperBlob 里带 CMS 签名");
        Console.WriteLine($"    [debug] cmsOff={cmsOff} cmsLen={cmsLen} fileLen={signed.Length} end={cmsOff + cmsLen}");
        if (cmsOff < 0) return;

        // ad-hoc 时 flags 应为 2；有证书时应为 0
        Check(ReadBE32(signed, cdOff + 12) == 0, "有证书时 CodeDirectory flags = 0（非 ad-hoc）");

        try
        {
            var cd = signed[cdOff..(cdOff + cdLen)];
            Check(ReadBE32(signed, cmsOff) == 0xFADE0B01, "CMS 外层是 BlobWrapper（0xfade0b01）");
            var cms = signed[(cmsOff + 8)..(cmsOff + cmsLen)];

            // 手工解 CMS（不依赖 System.Security.Cryptography.Pkcs 包）：
            // ContentInfo → [0] → SignedData → certificates / signerInfos → 直接验 RSA 签名
            var outer = new System.Formats.Asn1.AsnReader(cms, System.Formats.Asn1.AsnEncodingRules.DER).ReadSequence();
            Check(outer.ReadObjectIdentifier() == "1.2.840.113549.1.7.2", "CMS contentType = signedData");
            var wrapper = outer.ReadSequence(new System.Formats.Asn1.Asn1Tag(
                System.Formats.Asn1.TagClass.ContextSpecific, 0, isConstructed: true));
            var sd = wrapper.ReadSequence();
            sd.ReadInteger();
            sd.ReadSetOf();
            var encap = sd.ReadSequence();
            Check(encap.ReadObjectIdentifier() == "1.2.840.113549.1.7.1", "encapContentInfo = data（分离式）");
            Check(!encap.HasData, "分离式签名：不带 eContent");

            var certsTag = new System.Formats.Asn1.Asn1Tag(
                System.Formats.Asn1.TagClass.ContextSpecific, 0, isConstructed: true);
            var certs = sd.ReadSetOf(certsTag);
            bool hasSignerCert = false;
            while (certs.HasData)
            {
                var der = certs.ReadEncodedValue().ToArray();
                if (der.AsSpan().SequenceEqual(cert.RawData)) hasSignerCert = true;
            }
            Check(hasSignerCert, "certificates 里包含签名证书");

            var signerInfos = sd.ReadSetOf();
            var si = signerInfos.ReadSequence();
            si.ReadInteger();
            var ias = si.ReadSequence();
            ias.ReadEncodedValue();           // issuer
            ias.ReadInteger();                // serial

            var digestAlg = si.ReadSequence();
            Check(digestAlg.ReadObjectIdentifier() == "2.16.840.1.101.3.4.2.1", "digestAlgorithm = SHA-256");
            var sigAlg = si.ReadSequence();
            Check(sigAlg.ReadObjectIdentifier() == "1.2.840.113549.1.1.1", "signatureAlgorithm = rsaEncryption");

            Check(si.PeekTag().TagValue == 4 && si.PeekTag().TagClass == System.Formats.Asn1.TagClass.Universal,
                "签名值前没有 signedAttrs（与 Apple 格式一致）");

            var sig = si.ReadOctetString();
            using var pub = cert.GetRSAPublicKey();
            bool ok = pub != null && pub.VerifyData(cd, sig, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            Check(ok, "RSA 签名覆盖整个 CodeDirectory 且校验通过");
        }
        catch (Exception ex)
        {
            Check(false, "CMS 校验失败：" + ex.Message);
        }
    }

    /// <summary>
    /// 免费 Apple ID 的开发者证书是 ECDSA P-256，签名内核必须能签这种。
    /// 结构与 RSA 完全相同，只有 signatureAlgorithm 换成 ecdsa-with-SHA256（无参数）
    /// 且签名值是 DER 序列而不是裸 r||s。
    /// </summary>
    private static void CheckCmsEc()
    {
        Console.WriteLine("--- CMS（ECDSA P-256，对应免费 Apple ID 证书）---");
        using var ec = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var req = new CertificateRequest(
            "CN=Apple Development: Test (ABCDE12345), OU=ABCDE12345",
            ec, HashAlgorithmName.SHA256);
        using var cert = req.CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddDays(7));

        var spec = new MachOSignSpec
        {
            Identifier = "com.test.app",
            TeamId = "ABCDE12345",
            Signer = cert
        };
        var signed = MachO.Sign(BuildThin(), spec);

        var (csOff, _, _, _) = ReadLoadCommands(signed);
        uint count = ReadBE32(signed, csOff + 8);
        int cmsOff = -1, cmsLen = 0, cdOff = -1, cdLen = 0;
        for (int i = 0; i < count; i++)
        {
            uint type = ReadBE32(signed, (int)(csOff + 12 + i * 8));
            uint offset = ReadBE32(signed, (int)(csOff + 12 + i * 8 + 4));
            if (type == 0x10000) { cmsOff = (int)(csOff + offset); cmsLen = (int)ReadBE32(signed, cmsOff + 4); }
            else if (type == 0) { cdOff = (int)(csOff + offset); cdLen = (int)ReadBE32(signed, cdOff + 4); }
        }
        Check(cmsOff > 0 && cmsLen > 0, "EC：SuperBlob 里带 CMS 签名");
        if (cmsOff < 0) return;

        try
        {
            Check(ReadBE32(signed, cmsOff) == 0xFADE0B01, "EC：CMS 外层是 BlobWrapper");
            var cd = signed[cdOff..(cdOff + cdLen)];
            var cms = signed[(cmsOff + 8)..(cmsOff + cmsLen)];

            var outer = new System.Formats.Asn1.AsnReader(cms, System.Formats.Asn1.AsnEncodingRules.DER).ReadSequence();
            Check(outer.ReadObjectIdentifier() == "1.2.840.113549.1.7.2", "EC：contentType = signedData");
            var wrapper = outer.ReadSequence(new System.Formats.Asn1.Asn1Tag(
                System.Formats.Asn1.TagClass.ContextSpecific, 0, isConstructed: true));
            var sd = wrapper.ReadSequence();
            sd.ReadInteger();
            sd.ReadSetOf();
            var encap = sd.ReadSequence();
            Check(encap.ReadObjectIdentifier() == "1.2.840.113549.1.7.1", "EC：encapContentInfo = data");
            Check(!encap.HasData, "EC：分离式签名：不带 eContent");

            var certs = sd.ReadSetOf(new System.Formats.Asn1.Asn1Tag(
                System.Formats.Asn1.TagClass.ContextSpecific, 0, isConstructed: true));
            bool hasSignerCert = false;
            while (certs.HasData)
            {
                var der = certs.ReadEncodedValue().ToArray();
                if (der.AsSpan().SequenceEqual(cert.RawData)) hasSignerCert = true;
            }
            Check(hasSignerCert, "EC：certificates 里包含签名证书");

            var si = sd.ReadSetOf().ReadSequence();
            si.ReadInteger();
            var ias = si.ReadSequence();
            ias.ReadEncodedValue();
            ias.ReadInteger();
            var digestAlg = si.ReadSequence();
            Check(digestAlg.ReadObjectIdentifier() == "2.16.840.1.101.3.4.2.1", "EC：digestAlgorithm = SHA-256");

            var sigAlg = si.ReadSequence();
            Check(sigAlg.ReadObjectIdentifier() == "1.2.840.10045.4.3.2",
                  "EC：signatureAlgorithm = ecdsa-with-SHA256");
            Check(!sigAlg.HasData, "EC：ecdsa 的参数必须缺省（不能写 NULL）");

            Check(si.PeekTag().TagValue == 4 && si.PeekTag().TagClass == System.Formats.Asn1.TagClass.Universal,
                  "EC：签名值前没有 signedAttrs");

            var sig = si.ReadOctetString();
            using var pub = cert.GetECDsaPublicKey();
            bool ok = pub != null && pub.VerifyData(cd, sig, HashAlgorithmName.SHA256,
                                                    DSASignatureFormat.Rfc3279DerSequence);
            Check(ok, "EC：ECDSA 签名覆盖整个 CodeDirectory 且校验通过");
        }
        catch (Exception ex)
        {
            Check(false, "EC CMS 校验失败：" + ex.Message);
        }
    }

    private static void CheckProvision()
    {
        Console.WriteLine("--- mobileprovision 解析 ---");

        var plist = PlistWriter.ToXmlText(new Dictionary<string, object?>
        {
            ["Name"] = "Test Profile",
            ["AppIDName"] = "Test App",
            ["TeamIdentifier"] = new List<object?> { "ABCDE12345" },
            ["TeamName"] = "Test Team",
            ["ApplicationIdentifierPrefix"] = new List<object?> { "ABCDE12345" },
            ["CreationDate"] = new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc),
            ["ExpirationDate"] = DateTime.UtcNow.AddDays(7),
            ["ProvisionedDevices"] = new List<object?> { "00008110-0011223344556677" },
            ["Entitlements"] = new Dictionary<string, object?>
            {
                ["application-identifier"] = "ABCDE12345.com.orig.app",
                ["get-task-allow"] = true,
                ["keychain-access-groups"] = new List<object?> { "ABCDE12345.com.orig.app" }
            }
        });

        var prov = MobileProvision.TryParse(Encoding.UTF8.GetBytes(plist));
        Check(prov != null, "能解析（裸 plist 兜底路径）");
        if (prov == null) return;

        Check(prov.Name == "Test Profile", "读取 Name");
        Check(prov.TeamId == "ABCDE12345", "读取 TeamIdentifier");
        Check(prov.TeamName == "Test Team", "读取 TeamName");
        Check(prov.Devices.Count == 1, "读取 ProvisionedDevices");
        Check(prov.BundleIdPattern == "com.orig.app", "BundleIdPattern 去掉 TeamID 前缀");
        Check(prov.AllowsBundleId("com.orig.app"), "允许原 Bundle ID");
        Check(!prov.AllowsBundleId("com.other.app"), "拒绝不匹配的 Bundle ID");
        Check(prov.ContainsDevice("00008110-0011223344556677"), "包含登记的 UDID");
        Check(!prov.ContainsDevice("00008110-FFFFFFFFFFFFFFFF"), "拒绝未登记的 UDID");
        Check(!prov.IsExpired, "未过期");

        var ent = prov.BuildEntitlements("com.new.app", "ABCDE12345");
        Check(ent["application-identifier"] as string == "ABCDE12345.com.new.app",
            "改 Bundle ID 后 application-identifier 同步改写");
        Check(ent["keychain-access-groups"] is List<object?> g && g[0] as string == "ABCDE12345.com.new.app",
            "keychain-access-groups 第一项同步改写");
        Check(ent["get-task-allow"] is true, "其余 Entitlements 原样保留");

        Check(MobileProvision.PatternMatches("com.foo.*", "com.foo.bar"), "通配前缀匹配");
        Check(!MobileProvision.PatternMatches("com.foo.*", "com.foobar"), "通配不越界（点是边界）");
        Check(MobileProvision.SuggestBundleId("com.foo.*", "com.bar.baz", "ABCDE12345") == "com.foo.baz",
            "通配前缀 + 原包名最后一段");
    }

    // ---- 构造最小 Mach-O ----

    private static byte[] BuildThin()
    {
        const int headerSize = 32;
        const int segSize = 72;
        const int csSize = 16;
        const int cmdsSize = segSize * 2 + csSize;   // 160
        const int filler = 5000;

        int contentEnd = headerSize + cmdsSize;      // 192
        int linkeditOff = contentEnd + filler;       // 5192
        int total = linkeditOff + 16;                // 旧签名 16 字节

        var f = new byte[total];
        WriteLE32(f, 0, 0xFEEDFACF);
        WriteLE32(f, 4, 0x0100000C);                 // CPU_TYPE_ARM64
        WriteLE32(f, 8, 0);                          // cpusubtype
        WriteLE32(f, 12, 2);                         // MH_EXECUTE
        WriteLE32(f, 16, 3);                         // ncmds
        WriteLE32(f, 20, cmdsSize);
        WriteLE32(f, 24, 0);
        WriteLE32(f, 28, 0);

        int p = headerSize;
        WriteSegment64(f, p, "__TEXT", 0x100000000, 0x4000, 0, (uint)linkeditOff, 5, 5);
        p += segSize;
        WriteSegment64(f, p, "__LINKEDIT", 0x100004000, 0x4000, (uint)linkeditOff, 16, 1, 1);
        p += segSize;

        WriteLE32(f, p, 0x1D);                       // LC_CODE_SIGNATURE
        WriteLE32(f, p + 4, 16);
        WriteLE32(f, p + 8, (uint)linkeditOff);
        WriteLE32(f, p + 12, 16);

        // 填充可辨识的内容，让每页哈希不同
        for (int i = contentEnd; i < linkeditOff; i++) f[i] = (byte)(i * 31 + 7);
        for (int i = linkeditOff; i < total; i++) f[i] = 0xAA;   // 旧签名

        return f;
    }

    private static void WriteSegment64(byte[] f, int off, string name, ulong vmaddr, ulong vmsize,
        uint fileoff, uint filesize, uint maxprot, uint initprot)
    {
        WriteLE32(f, off, 0x19);
        WriteLE32(f, off + 4, 72);
        var bytes = Encoding.ASCII.GetBytes(name);
        Buffer.BlockCopy(bytes, 0, f, off + 8, bytes.Length);
        WriteLE64(f, off + 24, vmaddr);
        WriteLE64(f, off + 32, vmsize);
        WriteLE64(f, off + 40, fileoff);
        WriteLE64(f, off + 48, filesize);
        WriteLE32(f, off + 56, maxprot);
        WriteLE32(f, off + 60, initprot);
        WriteLE32(f, off + 64, 0);     // nsects
        WriteLE32(f, off + 68, 0);     // flags
    }

    private static (int CsOff, int CsSize, int LinkeditOff, int LinkeditSize) ReadLoadCommands(byte[] f)
    {
        int ncmds = (int)ReadLE32(f, 16);
        int off = 32;
        int csOff = -1, csSize = 0, leOff = -1, leSize = 0;

        for (int i = 0; i < ncmds; i++)
        {
            uint cmd = ReadLE32(f, off);
            uint size = ReadLE32(f, off + 4);
            if (cmd == 0x1D)
            {
                csOff = (int)ReadLE32(f, off + 8);
                csSize = (int)ReadLE32(f, off + 12);
            }
            else if (cmd == 0x19)
            {
                var name = ReadAscii(f, off + 8);
                if (name == "__LINKEDIT")
                {
                    leOff = (int)ReadLE64(f, off + 40);
                    leSize = (int)ReadLE64(f, off + 48);
                }
            }
            off += (int)size;
        }
        return (csOff, csSize, leOff, leSize);
    }

    // ---- 断言与小工具 ----

    private static void Check(bool ok, string label)
    {
        Console.WriteLine((ok ? "  [OK]   " : "  [FAIL] ") + label);
        if (!ok) _failures++;
    }

    private static string ReadAscii(byte[] b, int off)
    {
        int end = off;
        while (end < b.Length && b[end] != 0) end++;
        return Encoding.ASCII.GetString(b, off, end - off);
    }

    private static int Align(int v, int a) => (v + a - 1) / a * a;

    private static uint ReadBE32(byte[] b, int o) => (uint)((b[o] << 24) | (b[o + 1] << 16) | (b[o + 2] << 8) | b[o + 3]);
    private static uint ReadLE32(byte[] b, int o) => (uint)((b[o + 3] << 24) | (b[o + 2] << 16) | (b[o + 1] << 8) | b[o]);
    private static ulong ReadLE64(byte[] b, int o) => ReadLE32(b, o) | ((ulong)ReadLE32(b, o + 4) << 32);
    private static void WriteBE32(byte[] b, int o, uint v)
    {
        b[o] = (byte)(v >> 24); b[o + 1] = (byte)(v >> 16); b[o + 2] = (byte)(v >> 8); b[o + 3] = (byte)v;
    }
    private static void WriteLE32(byte[] b, int o, uint v)
    {
        b[o] = (byte)v; b[o + 1] = (byte)(v >> 8); b[o + 2] = (byte)(v >> 16); b[o + 3] = (byte)(v >> 24);
    }
    private static void WriteLE64(byte[] b, int o, ulong v)
    {
        WriteLE32(b, o, (uint)(v & 0xFFFFFFFF));
        WriteLE32(b, o + 4, (uint)(v >> 32));
    }
}
