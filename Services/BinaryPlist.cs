using System;
using System.Collections.Generic;
using System.Text;

namespace iMag.Services;

/// <summary>
/// 二进制 plist（文件头 <c>bplist00</c>）解析器。
///
/// 为什么需要自己解析：IPA 包里的 Info.plist 几乎全是二进制格式，而 libplist 的托管封装
/// <c>plist_from_memory(string, uint, ...)</c> 参数是 .NET string —— 二进制数据里的 0x00
/// 会被当成字符串结尾截断，根本读不出来；改成原生 P/Invoke 又要自己管句柄生命周期。
/// 这里直接在托管侧解析，纯 CPU 操作、无原生调用，也不占用 NativeGate 锁。
///
/// 只覆盖 plist 实际会出现的类型：dict / array / string / integer / real / bool / data / date。
/// 结构不合法时一律返回 null，绝不抛异常（IPA 是外部文件，什么都可能遇到）。
/// </summary>
public static class BinaryPlist
{
    private const int MaxDepth = 64;

    /// <summary>文件头是否为二进制 plist。</summary>
    public static bool LooksBinary(byte[] data)
        => data.Length >= 8
           && data[0] == (byte)'b' && data[1] == (byte)'p' && data[2] == (byte)'l'
           && data[3] == (byte)'i' && data[4] == (byte)'s' && data[5] == (byte)'t'
           && data[6] == (byte)'0' && data[7] == (byte)'0';

    /// <summary>解析二进制 plist。根节点是 dict 时返回 Dictionary，array 时返回 List。</summary>
    public static object? Parse(byte[] data)
    {
        try
        {
            if (!LooksBinary(data) || data.Length < 40) return null;

            // 末尾 32 字节固定是 trailer：
            //   6 字节保留 | offsetSize | refSize | numObjects(8) | topObject(8) | offsetTableOffset(8)
            int trailer = data.Length - 32;
            int offsetSize = data[trailer + 6];
            int refSize = data[trailer + 7];
            ulong numObjects = ReadUInt64BE(data, trailer + 8);
            ulong topObject = ReadUInt64BE(data, trailer + 16);
            ulong offsetTableOffset = ReadUInt64BE(data, trailer + 24);

            if (offsetSize is < 1 or > 8 || refSize is < 1 or > 8) return null;
            if (numObjects == 0 || numObjects > 5_000_000) return null;
            if (topObject >= numObjects) return null;
            if (offsetTableOffset + numObjects * (ulong)offsetSize > (ulong)data.Length) return null;

            var offsets = new long[numObjects];
            for (ulong i = 0; i < numObjects; i++)
                offsets[i] = (long)ReadUIntBE(data, (int)(offsetTableOffset + i * (ulong)offsetSize), offsetSize);

            var cache = new object?[numObjects];
            var parsed = new bool[numObjects];
            return ReadObject(data, offsets, refSize, (int)topObject, cache, parsed, 0);
        }
        catch
        {
            return null;
        }
    }

    private static object? ReadObject(byte[] data, long[] offsets, int refSize, int index,
                                      object?[] cache, bool[] parsed, int depth)
    {
        if (index < 0 || index >= offsets.Length || depth > MaxDepth) return null;
        if (parsed[index]) return cache[index];

        int offset = (int)offsets[index];
        if (offset < 0 || offset >= data.Length) return null;

        // 先占位，防止自引用结构造成无限递归
        parsed[index] = true;
        cache[index] = null;

        byte marker = data[offset];
        int type = marker >> 4;
        int info = marker & 0x0F;
        int pos = offset + 1;

        object? value;
        switch (type)
        {
            case 0x0: // 简单类型
                value = info switch
                {
                    0x8 => false,
                    0x9 => true,
                    _ => null,   // 0x0 null / 0xF fill
                };
                break;

            case 0x1: // 整数：1/2/4 字节无符号，8 字节有符号，16 字节取低 8 字节
            {
                int size = 1 << info;
                if (size > 16 || pos + size > data.Length) { value = null; break; }
                if (size == 8)
                {
                    value = (long)ReadUInt64BE(data, pos);
                }
                else if (size == 16)
                {
                    // 高 8 字节是符号扩展，业务上只需要低 8 字节
                    value = (long)ReadUInt64BE(data, pos + 8);
                }
                else
                {
                    value = (long)ReadUIntBE(data, pos, size);
                }
                break;
            }

            case 0x2: // 浮点
            {
                int size = 1 << info;
                if (pos + size > data.Length) { value = null; break; }
                if (size == 4)
                {
                    uint bits = (uint)ReadUIntBE(data, pos, 4);
                    value = (double)BitConverter.Int32BitsToSingle((int)bits);
                }
                else if (size == 8)
                {
                    ulong bits = ReadUInt64BE(data, pos);
                    value = BitConverter.Int64BitsToDouble((long)bits);
                }
                else value = null;
                break;
            }

            case 0x3: // 日期：自 2001-01-01 UTC 起的秒数
            {
                if (pos + 8 > data.Length) { value = null; break; }
                double seconds = BitConverter.Int64BitsToDouble((long)ReadUInt64BE(data, pos));
                value = new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(seconds);
                break;
            }

            case 0x4: // data
            {
                if (!TryGetCount(data, ref pos, info, out int count)) { value = null; break; }
                if (count < 0 || pos + count > data.Length) { value = null; break; }
                var bytes = new byte[count];
                Array.Copy(data, pos, bytes, 0, count);
                value = bytes;
                break;
            }

            case 0x5: // ASCII 字符串（实际多为 UTF-8）
            {
                if (!TryGetCount(data, ref pos, info, out int count)) { value = null; break; }
                if (count < 0 || pos + count > data.Length) { value = null; break; }
                value = Encoding.UTF8.GetString(data, pos, count);
                break;
            }

            case 0x6: // UTF-16BE 字符串
            {
                if (!TryGetCount(data, ref pos, info, out int count)) { value = null; break; }
                int bytes = count * 2;
                if (count < 0 || pos + bytes > data.Length) { value = null; break; }
                value = Encoding.BigEndianUnicode.GetString(data, pos, bytes);
                break;
            }

            case 0x8: // UID（只是整数）
            {
                int size = info + 1;
                if (pos + size > data.Length) { value = null; break; }
                value = (long)ReadUIntBE(data, pos, size);
                break;
            }

            case 0xA: // array
            case 0xC: // set（按 array 处理即可）
            {
                if (!TryGetCount(data, ref pos, info, out int count)) { value = null; break; }
                if (count < 0 || pos + count * refSize > data.Length) { value = null; break; }
                var list = new List<object?>(count);
                for (int i = 0; i < count; i++)
                {
                    int childRef = (int)ReadUIntBE(data, pos + i * refSize, refSize);
                    list.Add(ReadObject(data, offsets, refSize, childRef, cache, parsed, depth + 1));
                }
                value = list;
                break;
            }

            case 0xD: // dict
            {
                if (!TryGetCount(data, ref pos, info, out int count)) { value = null; break; }
                if (count < 0 || pos + count * 2 * refSize > data.Length) { value = null; break; }
                var dict = new Dictionary<string, object?>(count, StringComparer.Ordinal);
                for (int i = 0; i < count; i++)
                {
                    int keyRef = (int)ReadUIntBE(data, pos + i * refSize, refSize);
                    int valRef = (int)ReadUIntBE(data, pos + (count + i) * refSize, refSize);
                    if (ReadObject(data, offsets, refSize, keyRef, cache, parsed, depth + 1) is not string key) continue;
                    dict[key] = ReadObject(data, offsets, refSize, valRef, cache, parsed, depth + 1);
                }
                value = dict;
                break;
            }

            default:
                value = null;
                break;
        }

        cache[index] = value;
        return value;
    }

    /// <summary>读取元素个数：低 4 位为 0xF 时，紧随其后是一个整数对象。</summary>
    private static bool TryGetCount(byte[] data, ref int pos, int info, out int count)
    {
        count = 0;
        if (info != 0x0F) { count = info; return true; }
        if (pos >= data.Length) return false;

        byte marker = data[pos];
        if ((marker >> 4) != 0x1) return false;
        int size = 1 << (marker & 0x0F);
        pos++;
        if (size > 8 || pos + size > data.Length) return false;

        ulong v = ReadUIntBE(data, pos, size);
        pos += size;
        if (v > int.MaxValue) return false;
        count = (int)v;
        return true;
    }

    private static ulong ReadUIntBE(byte[] data, int offset, int size)
    {
        ulong v = 0;
        for (int i = 0; i < size; i++) v = (v << 8) | data[offset + i];
        return v;
    }

    private static ulong ReadUInt64BE(byte[] data, int offset)
        => ReadUIntBE(data, offset, 8);
}
