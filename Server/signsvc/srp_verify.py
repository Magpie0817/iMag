"""离线交叉验证：把我们的 SRP 与 pysrp（cocagne/srp，业界成熟实现）比对。

喂同样的 a、salt、B、迭代次数，比 A / K / M1。**不向 Apple 发任何请求。**

pysrp 侧按 Apple 的要求打开两个开关：
    rfc5054_enable()   → k/u 补零，M1 里的 H(g) 补零
    no_username_in_x() → x 不含 username

用法: python srp_verify.py
"""

from __future__ import annotations

import hashlib
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))

import srp._pysrp as pysrp  # noqa: E402

from imag_sign.srp import AppleSrp, N  # noqa: E402

pysrp.rfc5054_enable()
pysrp.no_username_in_x()

ACCOUNT = "user@example.com"
PASSWORD = "TestPass123!中文"
SALT = bytes.fromhex("00112233445566778899aabbccddeeff")
ITER = 20022


def fixed_int(seed: bytes, high_bit: bool = False) -> int:
    raw = hashlib.sha512(seed).digest() + hashlib.sha512(seed + b"+").digest() \
        + hashlib.sha512(seed + b"++").digest() + hashlib.sha512(seed + b"+++").digest()
    v = int.from_bytes(raw, "big")
    return (v | (1 << 2047)) if high_bit else v


A_INT = fixed_int(b"ephemeral-a", high_bit=True)
A_BYTES = A_INT.to_bytes(256, "big")
B_INT = fixed_int(b"server-b") % (N - 2) + 1
B_BYTES = B_INT.to_bytes(256, "big")


def main() -> None:
    print(f"账号={ACCOUNT}  密码长度={len(PASSWORD)}  salt={SALT.hex()}  迭代={ITER}")
    print(f"a 最高位已置位（与 pysrp get_random_of_length 一致）：{A_INT >> 2047 == 1}\n")

    all_ok = True
    for protocol in ("s2k", "s2k_fo"):
        is_fo = protocol == "s2k_fo"
        pw_hash = hashlib.sha256(PASSWORD.encode("utf-8")).digest()
        material = pw_hash.hex().encode("ascii") if is_fo else pw_hash
        pw_key = hashlib.pbkdf2_hmac("sha256", material, SALT, ITER, 32)

        ours = AppleSrp(a=A_INT)
        ours_m1 = ours.compute_m1(ACCOUNT, PASSWORD, B_BYTES, SALT, ITER, is_fo)

        usr = pysrp.User(ACCOUNT, b"", hash_alg=pysrp.SHA256, ng_type=pysrp.NG_2048,
                         bytes_a=A_BYTES)
        _, a_pub = usr.start_authentication()
        usr.p = pw_key
        m_py = usr.process_challenge(SALT, B_BYTES)

        a_ok = ours.A == a_pub
        k_ok = ours.K == usr.K
        m_ok = ours_m1 == m_py
        all_ok = all_ok and a_ok and k_ok and m_ok

        print(f"[{protocol}]")
        print(f"   passwordKey 一致 : {pw_key.hex()[:32]}…")
        print(f"   A2k     一致 : {a_ok}   {ours.A.hex()[:24]}…")
        print(f"   K       一致 : {k_ok}   {ours.K.hex()[:24]}…")
        print(f"   M1      一致 : {m_ok}")
        if not m_ok:
            print(f"      ours = {ours_m1.hex()}")
            print(f"      pysrp= {m_py.hex()}")
        print()

    print("=" * 46)
    print("[PASS] 与 pysrp 完全一致，可以拿真密码去试" if all_ok
          else "[FAIL] 仍有差异，先别去打 Apple")


if __name__ == "__main__":
    main()
