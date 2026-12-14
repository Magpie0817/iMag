#!/usr/bin/env python3
"""不碰账号的自检：anisette / Apple 端点 / 加密库，三样都通才能进登录。

用法：
    cd /opt/imag-sign && python3 selftest.py
"""

import sys


def line(ok: bool, name: str, detail: str = "") -> None:
    print(f"  [{'OK ' if ok else 'FAIL'}] {name}" + (f" — {detail}" if detail else ""))


def main() -> int:
    print("1) 依赖")
    try:
        import cryptography

        line(True, "cryptography", cryptography.__version__)
    except Exception as exc:  # noqa: BLE001
        line(False, "cryptography", str(exc))
        return 1
    try:
        import requests

        line(True, "requests", requests.__version__)
    except Exception as exc:  # noqa: BLE001
        line(False, "requests", str(exc))
        return 1

    print("\n2) anisette")
    from imag_sign.anisette import Anisette, AnisetteError
    from imag_sign.appleauth import AppleAuth

    try:
        an = Anisette()
        d = an.fetch()
        line(True, "取头", f"{an.base_url} · {len(d)} 个字段")
        line(bool(d.get("X-Apple-I-MD")), "X-Apple-I-MD（一次性 OTP）", str(d.get("X-Apple-I-MD"))[:28])
        line(bool(d.get("X-Apple-I-MD-M")), "X-Apple-I-MD-M（机器 ID）", str(d.get("X-Apple-I-MD-M"))[:28])
    except AnisetteError as exc:
        line(False, "anisette", str(exc))
        return 2

    print("\n3) Apple 登录端点（不需要账号）")
    auth = AppleAuth("probe@example.com", "not-a-real-password", an)
    try:
        auth._load_url_bag()  # noqa: SLF001 - 自检脚本，故意直接调内部
        line(True, "URL bag", f"{len(auth.urls)} 个端点")
        line(bool(auth.urls.get("gsService")), "gsService", str(auth.urls.get("gsService")))
        for key in ("trustedDeviceSecondaryAuth", "secondaryAuth", "validateCode"):
            if auth.urls.get(key):
                line(True, key, str(auth.urls[key]))
    except Exception as exc:  # noqa: BLE001
        line(False, "URL bag", str(exc))
        return 3

    print("\n全部通过，可以跑 login_test.py 了。")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
