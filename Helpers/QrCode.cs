using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace iMag.Helpers;

/// <summary>
/// 最小可用的二维码编码器（字节模式 / 纠错等级 M / 版本 1-10）。
///
/// 只做我们自己需要的两件事：把 `imag://check?code=XXXXXX` 这样的链接、
/// 和商店页地址编成二维码。没有引入第三方包：
///   - 版本 1-10 的 M 级容量足够放下 ~200 字节的 URL；
///   - 分块表来自标准（见表注释），Reed-Solomon 用 GF(256) 逐字节算；
///   - 掩码按四条罚分规则自动选最优，也可以指定掩码（自检用）。
///
/// 用法：<c>var m = QrCode.Encode("https://example.com");</c> 拿 bool[,]，true 为黑块。
/// 绘制（WriteableBitmap / XAML）在调用方完成，这里不依赖 UI 类型。
/// </summary>
public static class QrCode
{
    /// <summary>版本 1-10、M 级的分块表：每组 (总码字数, 数据码字数, 组数)。</summary>
    private static readonly (int Total, int Data, int Count)[][] BlocksByVersion =
    {
        new[] { (26, 16, 1) },                                  // 1
        new[] { (44, 28, 1) },                                  // 2
        new[] { (70, 44, 1) },                                  // 3
        new[] { (50, 32, 2) },                                  // 4
        new[] { (67, 43, 2) },                                  // 5
        new[] { (43, 27, 4) },                                  // 6
        new[] { (49, 31, 4) },                                  // 7
        new[] { (60, 38, 2), (61, 39, 2) },                     // 8
        new[] { (58, 36, 3), (59, 37, 2) },                     // 9
        new[] { (69, 43, 4), (70, 44, 1) },                     // 10
    };

    /// <summary>对齐图案中心坐标（版本 1 没有）。</summary>
    private static readonly int[][] AlignByVersion =
    {
        Array.Empty<int>(),
        new[] { 6, 18 },
        new[] { 6, 22 },
        new[] { 6, 26 },
        new[] { 6, 30 },
        new[] { 6, 34 },
        new[] { 6, 22, 38 },
        new[] { 6, 24, 42 },
        new[] { 6, 26, 46 },
        new[] { 6, 28, 50 },
    };

    private const int MaxVersion = 10;

    /// <summary>编码为模块矩阵。<paramref name="mask"/> 传 -1 表示自动选最优掩码。</summary>
    public static bool[,] Encode(string text, int mask = -1)
    {
        if (text == null) throw new ArgumentNullException(nameof(text));
        byte[] payload = Encoding.UTF8.GetBytes(text);

        int version = PickVersion(payload.Length);
        byte[] codewords = Interleave(BuildDataCodewords(payload, version), version);

        if (mask >= 0)
        {
            var m = BuildMatrix(codewords, version, mask);
            return m;
        }

        bool[,]? best = null;
        int bestScore = int.MaxValue;
        for (int k = 0; k < 8; k++)
        {
            var m = BuildMatrix(codewords, version, k);
            int score = Penalty(m);
            if (score < bestScore) { bestScore = score; best = m; }
        }
        return best!;
    }

    // ---------------------------------------------------------------- 容量与版本

    private static int DataCodewords(int version)
        => BlocksByVersion[version - 1].Sum(g => g.Data * g.Count);

    private static int PickVersion(int byteLength)
    {
        for (int v = 1; v <= MaxVersion; v++)
        {
            int countBits = v >= 10 ? 16 : 8;
            int need = 4 + countBits + byteLength * 8;
            if (need <= DataCodewords(v) * 8) return v;
        }
        throw new ArgumentException($"内容过长：{byteLength} 字节超出二维码版本 10 的容量");
    }

    // ---------------------------------------------------------------- 数据码字

    private sealed class BitBuffer
    {
        private readonly List<byte> _bytes = new();
        private int _bits;

        public int Length => _bits;

        public void Append(int value, int count)
        {
            for (int i = count - 1; i >= 0; i--)
            {
                if (_bits % 8 == 0) _bytes.Add(0);
                if (((value >> i) & 1) != 0) _bytes[^1] |= (byte)(0x80 >> (_bits % 8));
                _bits++;
            }
        }

        public byte[] ToArray() => _bytes.ToArray();
    }

    private static byte[] BuildDataCodewords(byte[] payload, int version)
    {
        var bits = new BitBuffer();
        bits.Append(0b0100, 4);                                  // 字节模式
        bits.Append(payload.Length, version >= 10 ? 16 : 8);     // 字符数
        foreach (byte b in payload) bits.Append(b, 8);

        int capacity = DataCodewords(version) * 8;
        int terminator = Math.Min(4, capacity - bits.Length);
        if (terminator > 0) bits.Append(0, terminator);
        while (bits.Length % 8 != 0) bits.Append(0, 1);

        byte[] raw = bits.ToArray();
        var result = new byte[capacity / 8];
        Array.Copy(raw, result, raw.Length);
        for (int i = raw.Length; i < result.Length; i++)
            result[i] = (byte)((i - raw.Length) % 2 == 0 ? 0xEC : 0x11);
        return result;
    }

    // ---------------------------------------------------------------- 纠错与交织

    private static byte GfMul(byte x, byte y)
    {
        int z = 0;
        for (int i = 7; i >= 0; i--)
        {
            z = (z << 1) ^ ((z >> 7) * 0x11D);
            z ^= ((y >> i) & 1) * x;
        }
        return (byte)z;
    }

    /// <summary>生成多项式 ∏(x - α^i) 的系数（从高次到常数项，共 degree 项，不含首项 1）。</summary>
    private static byte[] RsDivisor(int degree)
    {
        var result = new byte[degree];
        result[degree - 1] = 1;
        byte root = 1;
        for (int i = 0; i < degree; i++)
        {
            for (int j = 0; j < degree; j++)
            {
                result[j] = GfMul(result[j], root);
                if (j + 1 < degree) result[j] ^= result[j + 1];
            }
            root = GfMul(root, 0x02);
        }
        return result;
    }

    private static byte[] RsRemainder(byte[] data, byte[] divisor)
    {
        var result = new byte[divisor.Length];
        foreach (byte b in data)
        {
            byte factor = (byte)(b ^ result[0]);
            Array.Copy(result, 1, result, 0, result.Length - 1);
            result[^1] = 0;
            for (int i = 0; i < result.Length; i++)
                result[i] ^= GfMul(divisor[i], factor);
        }
        return result;
    }

    private static byte[] Interleave(byte[] data, int version)
    {
        var groups = BlocksByVersion[version - 1];
        var dataBlocks = new List<byte[]>();
        int offset = 0;
        foreach (var (_, dataCount, count) in groups)
        {
            for (int i = 0; i < count; i++)
            {
                var block = new byte[dataCount];
                Array.Copy(data, offset, block, 0, dataCount);
                offset += dataCount;
                dataBlocks.Add(block);
            }
        }

        int ecCount = groups[0].Total - groups[0].Data;
        byte[] divisor = RsDivisor(ecCount);
        var ecBlocks = dataBlocks.Select(b => RsRemainder(b, divisor)).ToList();

        var result = new List<byte>(data.Length + ecCount * dataBlocks.Count);
        int maxData = dataBlocks.Max(b => b.Length);
        for (int i = 0; i < maxData; i++)
            foreach (var b in dataBlocks)
                if (i < b.Length) result.Add(b[i]);

        for (int i = 0; i < ecCount; i++)
            foreach (var b in ecBlocks)
                if (i < b.Length) result.Add(b[i]);

        return result.ToArray();
    }

    // ---------------------------------------------------------------- 矩阵

    private static bool[,] BuildMatrix(byte[] codewords, int version, int mask)
    {
        int size = version * 4 + 17;
        var modules = new bool[size, size];
        var reserved = new bool[size, size];

        void Set(int row, int col, bool dark)
        {
            modules[row, col] = dark;
            reserved[row, col] = true;
        }

        // 三个定位图案（含 1 格白色分隔带）
        void Finder(int row, int col)
        {
            for (int dr = -1; dr <= 7; dr++)
            {
                for (int dc = -1; dc <= 7; dc++)
                {
                    int r = row + dr, c = col + dc;
                    if (r < 0 || r >= size || c < 0 || c >= size) continue;
                    bool dark = dr >= 0 && dr <= 6 && dc >= 0 && dc <= 6 &&
                                (dr == 0 || dr == 6 || dc == 0 || dc == 6 ||
                                 (dr >= 2 && dr <= 4 && dc >= 2 && dc <= 4));
                    Set(r, c, dark);
                }
            }
        }
        Finder(0, 0);
        Finder(0, size - 7);
        Finder(size - 7, 0);

        // 定时图案
        for (int i = 8; i < size - 8; i++)
        {
            Set(6, i, i % 2 == 0);
            Set(i, 6, i % 2 == 0);
        }

        // 对齐图案
        int[] positions = AlignByVersion[version - 1];
        foreach (int r0 in positions)
        {
            foreach (int c0 in positions)
            {
                if ((r0 == 6 && c0 == 6) ||
                    (r0 == 6 && c0 == size - 7) ||
                    (r0 == size - 7 && c0 == 6)) continue;

                for (int dr = -2; dr <= 2; dr++)
                    for (int dc = -2; dc <= 2; dc++)
                        Set(r0 + dr, c0 + dc, Math.Max(Math.Abs(dr), Math.Abs(dc)) != 1);
            }
        }

        // 固定黑块
        Set(size - 8, 8, true);

        // 预留格式信息区（值稍后按掩码写入）
        for (int i = 0; i <= 8; i++)
        {
            if (!reserved[8, i]) reserved[8, i] = true;
            if (!reserved[i, 8]) reserved[i, 8] = true;
        }
        for (int i = 0; i < 8; i++)
        {
            if (!reserved[8, size - 1 - i]) reserved[8, size - 1 - i] = true;
            if (!reserved[size - 1 - i, 8]) reserved[size - 1 - i, 8] = true;
        }

        // 版本信息区（版本 7 起）
        if (version >= 7)
        {
            for (int i = 0; i < 6; i++)
                for (int j = 0; j < 3; j++)
                {
                    reserved[i, size - 11 + j] = true;
                    reserved[size - 11 + j, i] = true;
                }
        }

        // 数据区：从右下角起，两列一组蛇形向上/向下
        int bitIndex = 0;
        int row2 = size - 1;
        bool upward = true;
        for (int col = size - 1; col > 0; col -= 2)
        {
            if (col == 6) col--;      // 跳过定时列

            while (true)
            {
                for (int k = 0; k < 2; k++)
                {
                    int c = col - k;
                    if (reserved[row2, c]) continue;
                    bool dark = false;
                    if (bitIndex < codewords.Length * 8)
                    {
                        int b = codewords[bitIndex >> 3];
                        dark = ((b >> (7 - (bitIndex & 7))) & 1) != 0;
                    }
                    modules[row2, c] = dark ^ Mask(mask, row2, c);
                    bitIndex++;
                }

                row2 += upward ? -1 : 1;
                if (row2 < 0 || row2 >= size)
                {
                    row2 -= upward ? -1 : 1;
                    upward = !upward;
                    break;
                }
            }
        }

        WriteFormat(modules, size, mask);
        if (version >= 7) WriteVersion(modules, size, version);
        return modules;
    }

    private static bool Mask(int mask, int row, int col) => mask switch
    {
        0 => (row + col) % 2 == 0,
        1 => row % 2 == 0,
        2 => col % 3 == 0,
        3 => (row + col) % 3 == 0,
        4 => (row / 2 + col / 3) % 2 == 0,
        5 => row * col % 2 + row * col % 3 == 0,
        6 => (row * col % 2 + row * col % 3) % 2 == 0,
        7 => ((row * col) % 3 + (row + col) % 2) % 2 == 0,
        _ => false,
    };

    private static int Bch(int data, int poly, int polyBits)
    {
        int d = data << (polyBits - 1);
        while (BitLength(d) >= polyBits) d ^= poly << (BitLength(d) - polyBits);
        return d;
    }

    private static int BitLength(int v)
    {
        int n = 0;
        while (v != 0) { v >>= 1; n++; }
        return n;
    }

    private static void WriteFormat(bool[,] modules, int size, int mask)
    {
        // M 级 = 00
        int bits = ((0b00 << 3) | mask) << 10;
        bits |= Bch((0b00 << 3) | mask, 0b10100110111, 11);
        bits ^= 0b101010000010010;

        for (int i = 0; i < 15; i++)
        {
            bool dark = ((bits >> i) & 1) != 0;

            if (i < 6) modules[i, 8] = dark;
            else if (i < 8) modules[i + 1, 8] = dark;
            else modules[size - 15 + i, 8] = dark;

            if (i < 8) modules[8, size - 1 - i] = dark;
            else if (i == 8) modules[8, 7] = dark;
            else modules[8, 15 - i - 1] = dark;
        }

        modules[size - 8, 8] = true;
    }

    private static void WriteVersion(bool[,] modules, int size, int version)
    {
        int bits = (version << 12) | Bch(version, 0b1111100100101, 13);
        for (int i = 0; i < 18; i++)
        {
            bool dark = ((bits >> i) & 1) != 0;
            modules[i / 3, size - 11 + i % 3] = dark;
            modules[size - 11 + i % 3, i / 3] = dark;
        }
    }

    // ---------------------------------------------------------------- 掩码罚分

    private static int Penalty(bool[,] m)
    {
        int size = m.GetLength(0);
        int score = 0;

        // 规则 1：同色连续 ≥5
        for (int row = 0; row < size; row++)
        {
            int run = 1;
            for (int col = 1; col < size; col++)
            {
                if (m[row, col] == m[row, col - 1]) run++;
                else { if (run >= 5) score += 3 + (run - 5); run = 1; }
            }
            if (run >= 5) score += 3 + (run - 5);
        }
        for (int col = 0; col < size; col++)
        {
            int run = 1;
            for (int row = 1; row < size; row++)
            {
                if (m[row, col] == m[row - 1, col]) run++;
                else { if (run >= 5) score += 3 + (run - 5); run = 1; }
            }
            if (run >= 5) score += 3 + (run - 5);
        }

        // 规则 2：2x2 同色
        for (int row = 0; row < size - 1; row++)
            for (int col = 0; col < size - 1; col++)
            {
                bool v = m[row, col];
                if (v == m[row, col + 1] && v == m[row + 1, col] && v == m[row + 1, col + 1])
                    score += 3;
            }

        // 规则 3：1:1:3:1:1（任一侧有 4 格空白）
        static bool At(bool[,] g, int r, int c, int[] pattern)
        {
            for (int i = 0; i < pattern.Length; i++)
            {
                int rr = r + i;
                if (rr < 0 || rr >= g.GetLength(0)) return false;
                if ((pattern[i] == 1) != g[rr, c]) return false;
            }
            return true;
        }
        static bool AtH(bool[,] g, int r, int c, int[] pattern)
        {
            for (int i = 0; i < pattern.Length; i++)
            {
                int cc = c + i;
                if (cc < 0 || cc >= g.GetLength(1)) return false;
                if ((pattern[i] == 1) != g[r, cc]) return false;
            }
            return true;
        }

        int[] core = { 1, 0, 1, 1, 1, 0, 1 };
        for (int row = 0; row < size; row++)
            for (int col = 0; col + 7 <= size; col++)
            {
                if (!AtH(m, row, col, core)) continue;
                bool before = true, after = true;
                for (int k = 1; k <= 4; k++)
                {
                    if (col - k < 0 || m[row, col - k]) before = false;
                    if (col + 6 + k >= size || m[row, col + 6 + k]) after = false;
                }
                if (before || after) score += 40;
            }
        for (int col = 0; col < size; col++)
            for (int row = 0; row + 7 <= size; row++)
            {
                if (!At(m, row, col, core)) continue;
                bool before = true, after = true;
                for (int k = 1; k <= 4; k++)
                {
                    if (row - k < 0 || m[row - k, col]) before = false;
                    if (row + 6 + k >= size || m[row + 6 + k, col]) after = false;
                }
                if (before || after) score += 40;
            }

        // 规则 4：黑白比例偏离 50%
        int dark = 0;
        for (int row = 0; row < size; row++)
            for (int col = 0; col < size; col++)
                if (m[row, col]) dark++;
        double percent = dark * 100.0 / (size * size);
        score += (int)(Math.Abs(percent - 50) / 5) * 10;

        return score;
    }
}
