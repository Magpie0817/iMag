"""spd 解析自检：不联网，用已知 K 造密文，验证 _parse_spd 能吃掉各种外壳形态。

覆盖的关键场景：Apple 返回的 spd 明文**不带 <?xml / <!DOCTYPE / <plist> 信封**，
直接从 <dict> 开始 —— plistlib 靠头 5 字节自动识别格式，认不出就抛
InvalidFileException。这正是 2026-11-10 那次报错的原因。
"""

import hashlib
import hmac
import plistlib
import sys

sys.path.insert(0, ".")

from cryptography.hazmat.primitives import padding
from cryptography.hazmat.primitives.ciphers import Cipher, algorithms, modes

from imag_sign.appleauth import AppleAuth, LoginError

K = hashlib.sha256(b"iMag spd self-test session key").digest()


class _StubSrp:
    def __init__(self, k: bytes) -> None:
        self.K = k


def encrypt(plain: bytes, k: bytes = K) -> bytes:
    key = hmac.new(k, b"extra data key:", hashlib.sha256).digest()
    iv = hmac.new(k, b"extra data iv:", hashlib.sha256).digest()[:16]
    padder = padding.PKCS7(128).padder()
    body = padder.update(plain) + padder.finalize()
    enc = Cipher(algorithms.AES(key), modes.CBC(iv)).encryptor()
    return enc.update(body) + enc.finalize()


def make_auth(k: bytes = K) -> AppleAuth:
    auth = AppleAuth.__new__(AppleAuth)
    auth._srp = _StubSrp(k)
    return auth


PAYLOAD = {
    "adsid": "1234567890",
    "GsIdmsToken": "TOKEN-abcdefghijklmnop",
    "sk": b"\x01\x02\x03\x04",
    "c": b"\x05\x06",
    "t": {"com.apple.gs.idms.pet": {"token": "PET-TOKEN"}},
    "fn": "测试",
}

FULL = plistlib.dumps(PAYLOAD, fmt=plistlib.FMT_XML)          # 带完整信封
BODY_START = FULL.find(b"<dict>")
BODY_END = FULL.rfind(b"</dict>") + len(b"</dict>")
BARE = FULL[BODY_START:BODY_END]                               # 裸 <dict> 片段

CASES = [
    ("完整 XML plist", FULL),
    ("裸 <dict> 片段（Apple 实际形态）", BARE),
    ("裸片段 + 尾部垃圾字节", BARE + b"\x7f\x1c\x99\x00"),
    ("完整 XML + </plist> 后的垃圾", FULL + b"\x00\x11\x22"),
    ("前面补了空白的完整 XML", b"\r\n\t " + FULL),
    ("裸片段前带 NUL 填充", b"\x00\x00" + BARE),
    ("二进制 plist", plistlib.dumps(PAYLOAD, fmt=plistlib.FMT_BINARY)),
    ("二进制 plist + 尾巴", plistlib.dumps(PAYLOAD, fmt=plistlib.FMT_BINARY) + b"\xff\xff"),
]

print("=" * 62)
ok = fail = 0
for name, plain in CASES:
    auth = make_auth()
    try:
        got = auth._parse_spd(encrypt(plain))
    except LoginError as exc:
        print(f"  [FAIL] {name}\n         {exc}")
        fail += 1
        continue
    except Exception as exc:  # noqa: BLE001
        print(f"  [FAIL] {name}  异常 {type(exc).__name__}: {exc}")
        fail += 1
        continue
    same = got.get("adsid") == PAYLOAD["adsid"] and got.get("GsIdmsToken") == PAYLOAD["GsIdmsToken"]
    if same:
        print(f"  [ OK ] {name}")
        ok += 1
    else:
        print(f"  [FAIL] {name}  解出的字段不对：{got}")
        fail += 1

# 反向用例：K 不对时必须报错，而不是默默返回垃圾
print("-" * 62)
wrong = hashlib.sha256(b"wrong key").digest()
try:
    make_auth()._parse_spd(encrypt(BARE, k=K))
    print("  [ OK ] 正确的 K 能解出裸片段")
    ok += 1
except LoginError as exc:
    print(f"  [FAIL] 用正确的 K 解，本该成功却失败：{exc}")
    fail += 1

try:
    make_auth(k=wrong)._parse_spd(encrypt(BARE, k=K))
    print("  [FAIL] K 错误时居然解析成功（不应该）")
    fail += 1
except LoginError as exc:
    print(f"  [ OK ] K 错误时正确报错：{str(exc)[:70]}…")
    ok += 1

# 长度不是 16 倍数时立刻报错
try:
    make_auth()._parse_spd(b"\x00" * 17)
    print("  [FAIL] 非法长度没报错")
    fail += 1
except LoginError:
    print("  [ OK ] spd 长度非 16 倍数时正确报错")
    ok += 1

print("=" * 62)
print(f"通过 {ok} / 失败 {fail}")
if fail:
    raise SystemExit(1)
print("[PASS] spd 解析链可以处理 Apple 的裸 XML 片段")
