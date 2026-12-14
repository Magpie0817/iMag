using System;
using System.IO;

namespace iMag.Services;

/// <summary>
/// 开机 logo（AppleLogo）替换。
///
/// 32 位设备的 AppleLogo 是一个 IMG3 容器，type = "logo"，iOS 7 之后 iBoot
/// 按 PNG 解析负载。这里照原文件头重建一个「头 + PNG」的明文 IMG3：
/// pwned 状态下签名校验已关闭，容器里不需要 SHSH / CERT。
/// 换图属于装饰性功能，失败时调用方回退原图，不影响引导。
/// </summary>
public static class AppleLogo
{
    /// <summary>把 template（原 applelogo）复制成新容器，负载换成 pngPath 的内容。</summary>
    public static void Replace(string template, string pngPath, string outPath)
    {
        var src = File.ReadAllBytes(template);
        if (src.Length < 20 || src[0] != '3' || src[1] != 'g' || src[2] != 'm' || src[3] != 'I')
            throw new InvalidDataException("不是 IMG3 容器");

        var png = File.ReadAllBytes(pngPath);
        if (png.Length < 8 || png[0] != 0x89 || png[1] != 'P' || png[2] != 'N' || png[3] != 'G')
            throw new InvalidDataException("不是 PNG 文件");

        // 头 20 字节：magic, fullSize, dataSize, sigCheckArea, type
        var header = new byte[20];
        Array.Copy(src, header, 20);
        WriteUInt32(header, 4, (uint)(20 + png.Length));
        WriteUInt32(header, 8, (uint)png.Length);
        WriteUInt32(header, 12, (uint)png.Length);
        header[16] = (byte)'l'; header[17] = (byte)'o'; header[18] = (byte)'g'; header[19] = (byte)'o';

        using var fs = File.Create(outPath);
        fs.Write(header, 0, header.Length);
        fs.Write(png, 0, png.Length);
    }

    private static void WriteUInt32(byte[] buffer, int offset, uint value)
    {
        buffer[offset] = (byte)value;
        buffer[offset + 1] = (byte)(value >> 8);
        buffer[offset + 2] = (byte)(value >> 16);
        buffer[offset + 3] = (byte)(value >> 24);
    }
}
