using System;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;

namespace iMag.Services.Store;

/// <summary>
/// SRP-6a（Apple 变体）。
///
/// Apple 的登录既不是 OAuth 也不是简单的表单：它用 SRP-6a 做零知识口令证明，
/// 密码本身从不上线，只在本地算出两个派生值（s2k / s2k_fo）交给服务器。
/// 也就是说 —— 我们这边也不该把密码发给任何人，包括自己的服务器。
///
/// 参数取 RFC 5054 的 2048 位组，哈希 SHA-256，与 Apple 一致。
/// 所有「拼接」都按 SRP 规范直接连字节，不是 HMAC。
/// </summary>
internal sealed class Srp6aClient
{
    // RFC 5054 Group 2048
    private const string NHex =
        "AC6BDB41324A9A9BF166DE5E1389582FAF72B6651987EE07FC3192943DB56050" +
        "A37329CBB4A099ED8193E0757767A13DD52312AB4B03310DCD7F48A9DA04FD50E" +
        "8083969EDB767B0CF6095179A163AB3661A05FBD5FAAAE82918A9962F0B93B85" +
        "5F97993EC975EEAA80D740ADBF4FF747359D041D5C33EA71D281E446B14773BC" +
        "A97B43A23FB801676BD207A436C6481F1D2B9078717461A5B9D32E688F877485" +
        "44523B524B0D57D5EA77A2775D2ECFA032CFBDBF52FB3786160279004E57AE6A" +
        "F874E7303CE53299CCC041C7BC308D82A5698F3A8D0C38271AE35F8E9DBFBB69" +
        "4B5C803D89F7AE435DE236D525F54759B65E372FCD68EF20FA7111F9E4AFF73";

    private static readonly BigInteger N = ParseBig(NHex);
    private static readonly BigInteger G = new(2);
    private static readonly BigInteger K = ComputeK();

    private readonly BigInteger _a;
    private readonly BigInteger _A;

    /// <summary>客户端公钥 A（256 字节大端）。每次登录都要新的，不能复用。</summary>
    public byte[] PublicKey { get; }

    public Srp6aClient()
    {
        // 32 字节随机私钥足够（RFC 5054 建议至少 256 位）
        _a = new BigInteger(RandomNumberGenerator.GetBytes(32), isUnsigned: true, isBigEndian: true);
        _A = BigInteger.ModPow(G, _a, N);
        PublicKey = ToBytes(_A);
    }

    /// <summary>
    /// 由服务器给的 salt 算出会话证据。
    /// </summary>
    /// <param name="username">Apple ID（小写不敏感，Apple 内部按原样用）</param>
    /// <param name="password">明文口令 —— 只在这个方法里出现，不滞留、不落盘</param>
    /// <param name="salt">服务器返回的 salt</param>
    /// <param name="serverPublicKey">服务器返回的 B</param>
    /// <param name="iterationHint">服务器返回的迭代次数（当前 Apple 用 20000，仅作记录）</param>
    public Srp6aProof ComputeProof(string username, string password, byte[] salt, byte[] serverPublicKey,
                                   int iterationHint = 0, bool useS2kFo = false)
    {
        BigInteger B = FromBytes(serverPublicKey);
        BigInteger u = FromBytes(H(Pad(_A), Pad(B)));
        if (u.IsZero) throw new CryptographicException("SRP: u = 0，服务器公钥无效");
        if (B.IsZero) throw new CryptographicException("SRP: B = 0，服务器公钥无效");

        // x = H(salt | H(I | ":" | s2k))
        byte[] s2k = useS2kFo ? ComputeS2KFo(password, salt) : ComputeS2K(password, salt);
        byte[] inner = H(Encoding.UTF8.GetBytes(username + ":"), s2k);
        BigInteger x = FromBytes(H(salt, inner));

        BigInteger S = BigInteger.ModPow(B - K * BigInteger.ModPow(G, x, N), _a + u * x, N);
        byte[] KSession = H(Pad(S));

        // M1 = H( H(N) xor H(g) | H(I) | s | A | B | K )
        // 注意 H(g) 用的是 g 的**最小**编码（单字节 0x02），不是补齐到 256 字节；
        // 这一点和 H(N) 不同，写错会表现为「口令明明对，服务器一律回密码错误」。
        byte[] hN = SHA256.HashData(ToBytes(N));
        byte[] hG = SHA256.HashData(new[] { (byte)2 });
        byte[] xor = new byte[hN.Length];
        for (int i = 0; i < hN.Length; i++) xor[i] = (byte)(hN[i] ^ hG[i]);

        byte[] m1 = H(xor,
                      SHA256.HashData(Encoding.UTF8.GetBytes(username)),
                      salt,
                      Pad(_A),
                      Pad(B),
                      KSession);

        // M2 = H(A | M1 | K) —— 用来验证服务器真的知道这个口令
        byte[] m2 = H(Pad(_A), m1, KSession);

        return new Srp6aProof { M1 = m1, M2 = m2, S2K = s2k, SessionKey = KSession };
    }

    /// <summary>
    /// Apple 的 s2k：SHA256( SHA256(密码) | salt ) 的十六进制字符串。
    /// 注意返回的是 ASCII 的 hex，不是 32 字节原始摘要 —— 后面 SRP 里当口令用。
    /// </summary>
    public static byte[] ComputeS2K(string password, byte[] salt)
    {
        byte[] inner = SHA256.HashData(Encoding.UTF8.GetBytes(password));
        byte[] outer = SHA256.HashData(Concat(inner, salt));
        return Encoding.ASCII.GetBytes(Convert.ToHexString(outer).ToLowerInvariant());
    }

    /// <summary>
    /// s2k_fo：新一代协议要求的变体，SHA256( 密码 | salt ) 的十六进制字符串。
    /// 服务器会在 init 响应里用 <c>sp</c> 指明它要哪一个，两个都发过去即可。
    /// </summary>
    public static byte[] ComputeS2KFo(string password, byte[] salt)
    {
        byte[] outer = SHA256.HashData(Concat(Encoding.UTF8.GetBytes(password), salt));
        return Encoding.ASCII.GetBytes(Convert.ToHexString(outer).ToLowerInvariant());
    }

    // ---------------------------------------------------------------- 数论工具

    private static BigInteger ComputeK()
    {
        // k = H(N | PAD(g))
        return FromBytes(SHA256.HashData(Concat(ToBytes(N), Pad(G))));
    }

    /// <summary>大端定长（256 字节）编码。SRP 的哈希输入必须补齐，不然前导零会丢字节。</summary>
    private static byte[] Pad(BigInteger v) => ToBytes(v);

    private static byte[] ToBytes(BigInteger v)
    {
        byte[] raw = v.ToByteArray(isUnsigned: true, isBigEndian: true);
        if (raw.Length >= 256) return raw;

        byte[] padded = new byte[256];
        Buffer.BlockCopy(raw, 0, padded, 256 - raw.Length, raw.Length);
        return padded;
    }

    private static BigInteger FromBytes(byte[] b) => new(b, isUnsigned: true, isBigEndian: true);

    private static BigInteger ParseBig(string hex)
    {
        byte[] bytes = Convert.FromHexString(hex);
        return new BigInteger(bytes, isUnsigned: true, isBigEndian: true);
    }

    private static byte[] H(params byte[][] parts)
    {
        int total = 0;
        foreach (byte[] p in parts) if (p != null) total += p.Length;

        byte[] buf = new byte[total];
        int at = 0;
        foreach (byte[] p in parts)
        {
            if (p == null || p.Length == 0) continue;
            Buffer.BlockCopy(p, 0, buf, at, p.Length);
            at += p.Length;
        }
        return SHA256.HashData(buf);
    }

    private static byte[] Concat(byte[] a, byte[] b)
    {
        byte[] r = new byte[a.Length + b.Length];
        Buffer.BlockCopy(a, 0, r, 0, a.Length);
        Buffer.BlockCopy(b, 0, r, a.Length, b.Length);
        return r;
    }
}

internal sealed class Srp6aProof
{
    public byte[] M1 { get; init; } = Array.Empty<byte>();
    public byte[] M2 { get; init; } = Array.Empty<byte>();
    public byte[] S2K { get; init; } = Array.Empty<byte>();
    public byte[] SessionKey { get; init; } = Array.Empty<byte>();
}
