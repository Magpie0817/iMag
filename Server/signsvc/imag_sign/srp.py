"""Apple SRP-6a 实现（GSA / GrandSlam 变体）。

参数与公式**逐行对齐** cocagne/pysrp 在下面两个开关下的行为：
    srp.rfc5054_enable()      → k 与 u 的哈希输入都左补零到 N 的字节长度；
                                M1 里的 H(g) 也补零到 256 字节
    srp.no_username_in_x()    → x 不含 username，即 x = H(salt || H(":" || pwkey))

要点（错一个 M1 就对不上，Apple 会回 -22406「密码错误」）：

1. N 必须是 **RFC 5054 的 2048 位群** AC6BDB41…9E4AFF73，g = 2。
   用成 3072 位群的开头（FFFFFFFF…C90FDAA2…）会算出一组全错的 S / M1。
2. K = H(S) 用 S 的**最短**大端编码（不补零）。
3. M1 = H( H(N) xor H(PAD(g)) || H(username) || salt || A || B || K )，
   其中 A、B 用**最短**大端编码；H(username) 用的是明文 Apple ID，不是空串。

passwordHash 的两种模式（Apple 的 sp 字段）：
    s2k     → H(password) 的原始字节
    s2k_fo  → H(password) 的十六进制小写字符串的 ASCII 字节
两者再一起进 PBKDF2-HMAC-SHA256(passwordHash, salt, iterations)。
"""

import hashlib
import hmac
import os

# RFC 5054 §3 的 2048 位群（Apple NG_2048），g = 2
N = int(
    "AC6BDB41324A9A9BF166DE5E1389582FAF72B6651987EE07FC3192943DB56050"
    "A37329CBB4A099ED8193E0757767A13DD52312AB4B03310DCD7F48A9DA04FD50"
    "E8083969EDB767B0CF6095179A163AB3661A05FBD5FAAAE82918A9962F0B93B8"
    "55F97993EC975EEAA80D740ADBF4FF747359D041D5C33EA71D281E446B14773B"
    "CA97B43A23FB801676BD207A436C6481F1D2B9078717461A5B9D32E688F87748"
    "544523B524B0D57D5EA77A2775D2ECFA032CFBDBF52FB37861602790" \
    "04E57AE6AF874E7303CE53299CCC041C7BC308D82A5698F3A8D0C38271AE35F8"
    "E9DBFBB694B5C803D89F7AE435DE236D525F54759B65E372FCD68EF20FA7111F"
    "9E4AFF73",
    16,
)
g = 2
N_BYTES = 256          # RFC 5054 2048 位 = 256 字节
_HASH = hashlib.sha256

assert N.bit_length() == 2048, "N 必须是 2048 位"


def _h(*chunks: bytes) -> bytes:
    h = _HASH()
    for c in chunks:
        h.update(c)
    return h.digest()


def _pad(n: int, size: int = N_BYTES) -> bytes:
    """大端编码并左侧补零到固定长度（RFC 5054 的 PAD）。"""
    return n.to_bytes(size, "big")


def _short(n: int) -> bytes:
    """大端编码，去掉前导零（最短形式）。0 编码为单个 0x00。"""
    if n == 0:
        return b"\x00"
    return n.to_bytes((n.bit_length() + 7) // 8, "big")


class AppleSrp:
    """一次登录握手的全部中间状态。"""

    def __init__(self, a: int | None = None) -> None:
        # k = H(PAD(N) || PAD(g))
        self._k = int.from_bytes(_h(_pad(N), _pad(g)), "big")
        # pysrp 用 256 字节随机数并置最高位；这里保持一致
        self._a = a if a is not None else (
            int.from_bytes(os.urandom(256), "big") | (1 << 2047)
        )
        self._A = pow(g, self._a, N)
        # 发给 Apple 的 A2k 用最短编码（pysrp 的 long_to_bytes(A) 同样不补零）
        self.A: bytes = _short(self._A)
        self.K: bytes = b""
        self.M1: bytes = b""

    def compute_m1(
        self,
        apple_id: str,
        password: str,
        server_b: bytes,
        salt: bytes,
        iterations: int,
        is_s2k_fo: bool,
    ) -> bytes:
        B = int.from_bytes(server_b, "big")

        # 1) passwordKey = PBKDF2-HMAC-SHA256(passwordHash, salt, i, 32)
        pw_hash = _h(password.encode("utf-8"))
        password_hash = pw_hash.hex().encode("ascii") if is_s2k_fo else pw_hash
        password_key = hashlib.pbkdf2_hmac("sha256", password_hash, salt, iterations, 32)

        # 2) u = H(PAD(A) || PAD(B))
        u = int.from_bytes(_h(_pad(self._A), _pad(B)), "big")

        # 3) x = H(salt || H(":" || passwordKey)) —— 不含 username
        inner = _h(b":" + password_key)
        x = int.from_bytes(_h(salt, inner), "big")

        # 4) S = (B - k*g^x)^(a + u*x) mod N
        base = (B - self._k * pow(g, x, N)) % N
        S = pow(base, self._a + u * x, N)

        # 5) K = H(S)，S 用最短编码
        self.K = _h(_short(S))

        # 6) M1 = H( H(N) xor H(PAD(g)) || H(apple_id) || salt || A || B || K )
        h_n = _h(_short(N))
        h_g = _h(_pad(g))
        xor = bytes(a ^ b for a, b in zip(h_n, h_g))

        self.M1 = _h(
            xor,
            _h(apple_id.encode("utf-8")),
            salt,
            self.A,
            _short(B),
            self.K,
        )
        return self.M1

    def verify_m2(self, server_m2: bytes) -> bool:
        """服务器发回的 M2 应当等于 H(A || M1 || K)。"""
        return hmac.compare_digest(_h(self.A, self.M1, self.K), server_m2)
