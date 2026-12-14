"""离线自检：spd（AES-256-CBC + PKCS7）与 et（AES-256-GCM，XYZ|iv|ct）的解密。

不联网、不碰账号。构造一份和自己解密逻辑对偶的密文，验证能还原。
"""

from __future__ import annotations

import hashlib
import hmac
import os
import plistlib
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))

from cryptography.hazmat.primitives import padding  # noqa: E402
from cryptography.hazmat.primitives.ciphers import Cipher, algorithms, modes  # noqa: E402

from imag_sign.appleauth import AppleAuth  # noqa: E402
from imag_sign.srp import AppleSrp  # noqa: E402

K = bytes.fromhex("11" * 32)

PAYLOAD = {
    "adsid": "1234567890",
    "GsIdmsToken": "idms-token-abc",
    "sk": bytes.fromhex("22" * 32),
    "c": "cookie-value",
}


def main() -> None:
    auth = AppleAuth("user@example.com", "pw", anisette=None)
    auth._srp = AppleSrp()
    auth._srp.K = K
    ok = True

    # ---- spd: AES-256-CBC + PKCS7 ----
    key = hmac.new(K, b"extra data key:", hashlib.sha256).digest()
    iv = hmac.new(K, b"extra data iv:", hashlib.sha256).digest()[:16]
    plain = plistlib.dumps(PAYLOAD, fmt=plistlib.FMT_XML)
    p = padding.PKCS7(128).padder()
    padded = p.update(plain) + p.finalize()
    enc = Cipher(algorithms.AES(key), modes.CBC(iv)).encryptor()
    spd = enc.update(padded) + enc.finalize()

    try:
        parsed = auth._parse_spd(spd)
        spd_ok = parsed == PAYLOAD
    except Exception as exc:  # noqa: BLE001
        parsed, spd_ok = f"解析失败 {exc}", False
    print(f"spd  AES-CBC+PKCS7 : {'OK' if spd_ok else 'FAIL'}  明文 {len(plain)}B → 字段 {sorted(parsed) if isinstance(parsed, dict) else parsed}")
    if not spd_ok:
        print("     ", parsed)
        ok = False

    # ---- et: b"XYZ" + iv(16) + (密文||tag) ----
    sk = PAYLOAD["sk"]
    tree = plistlib.dumps({"t": {"com.apple.gs.xcode.auth": {"token": "tok-xyz"}}},
                          fmt=plistlib.FMT_XML)
    eiv = bytes.fromhex("33" * 16)
    e = Cipher(algorithms.AES(sk), modes.GCM(eiv)).encryptor()
    e.authenticate_additional_data(b"XYZ")
    body = e.update(tree) + e.finalize() + e.tag
    et = b"XYZ" + eiv + body

    try:
        back = auth._decrypt_gcm(sk, et)
        gcm_ok = plistlib.loads(back) == plistlib.loads(tree)
    except Exception as exc:  # noqa: BLE001
        gcm_ok = False
        print("      GCM 异常:", exc)
    print(f"et   AES-GCM       : {'OK' if gcm_ok else 'FAIL'}  et {len(et)}B")

    print("\n[PASS] 两条解密链路都正确" if ok and gcm_ok else "\n[FAIL] 解密逻辑有问题")


if __name__ == "__main__":
    main()
