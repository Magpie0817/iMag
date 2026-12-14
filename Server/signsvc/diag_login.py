#!/usr/bin/env python3
"""诊断 GSA 登录握手：把 Apple 的原始响应原样打出来，不猜。

用法：
    python3 diag_login.py            # 用默认 Apple ID
    python3 diag_login.py xxx@x.com  # 指定 Apple ID

这个脚本不会拿密码去登录（init 阶段与密码无关），可以安全反复跑。
"""

import plistlib
import sys

import requests

from imag_sign.anisette import Anisette
from imag_sign.srp import AppleSrp

APPLE_ID = (sys.argv[1] if len(sys.argv) > 1 else "s_z_z@126.com").strip().lower()

BASE_HEADERS = {
    "Content-Type": "text/x-xml-plist",
    "Accept": "text/x-xml-plist",
    "User-Agent": "Xcode",
    "X-Xcode-Version": "14.2 (14C18)",
    "X-Apple-App-Info": "com.apple.gs.xcode.auth",
}


def show(label: str, value) -> None:
    text = str(value)
    if len(text) > 60:
        text = text[:24] + "…" + text[-8:] + f" (len={len(str(value))})"
    print(f"    {label:32} = {text}")


def main() -> int:
    # ---------- 1. anisette ----------
    print("=== 1. anisette ===")
    anisette = Anisette()
    print(f"    服务地址: {anisette.base_url}")
    data = anisette.fetch()
    for key in sorted(data):
        show(key, data[key])

    # ---------- 2. lookup ----------
    print("\n=== 2. lookup（取 URL bag） ===")
    lookup_headers = dict(BASE_HEADERS)
    lookup_headers["X-Mme-Client-Info"] = data.get("X-MMe-Client-Info", "")
    r = requests.get(
        "https://gsa.apple.com/grandslam/GsService2/lookup",
        headers=lookup_headers,
        timeout=30,
    )
    print(f"    HTTP {r.status_code}  {len(r.content)} bytes")
    if r.status_code != 200:
        print("    " + r.text[:600].replace("\n", " "))
        return 1
    bag = plistlib.loads(r.content)
    gs_service = bag.get("urls", {}).get("gsService", "")
    print(f"    gsService = {gs_service}")
    if not gs_service:
        print("    URL bag 里没有 gsService！")
        return 1

    # ---------- 3. init（这一步与密码无关） ----------
    print("\n=== 3. init（与密码无关，失败即设备身份问题） ===")
    srp = AppleSrp()
    md_lu = data.get("X-Apple-I-MD-LU", "")
    device_id = data.get("X-Mme-Device-Id", "")
    client_time = data.get("X-Apple-I-Client-Time", "")

    post_headers = dict(BASE_HEADERS)
    post_headers.update({
        "X-Apple-I-Client-Time": client_time,
        "X-Apple-I-MD": data["X-Apple-I-MD"],
        "X-Apple-I-MD-M": data["X-Apple-I-MD-M"],
        "X-Apple-I-MD-LU": md_lu,
        "X-Apple-I-MD-RINFO": data.get("X-Apple-I-MD-RINFO", "17106176"),
        "X-Apple-I-SRL-NO": data.get("X-Apple-I-SRL-NO", "0"),
        "X-Apple-I-TimeZone": data.get("X-Apple-I-TimeZone", "UTC"),
        "X-Apple-Locale": data.get("X-Apple-Locale", "en_US"),
        "X-Mme-Client-Info": data.get("X-MMe-Client-Info", ""),
    })

    cpd = {
        "X-Apple-I-Client-Time": client_time,
        "X-Apple-I-MD": data["X-Apple-I-MD"],
        "X-Apple-I-MD-LU": md_lu,
        "X-Apple-I-MD-M": data["X-Apple-I-MD-M"],
        "X-Apple-I-MD-RINFO": data.get("X-Apple-I-MD-RINFO", "17106176"),
        "X-Apple-I-SRL-NO": data.get("X-Apple-I-SRL-NO", "0"),
        "X-Apple-I-TimeZone": data.get("X-Apple-I-TimeZone", "UTC"),
        "X-Apple-Locale": data.get("X-Apple-Locale", "en_US"),
        "X-Mme-Device-Id": device_id,
        "bootstrap": True,
        "icscrec": True,
        "loc": "en_US",
        "pbe": False,
        "prkgen": True,
        "svct": "iCloud",
    }

    payload = {
        "Header": {"Version": "1.0.1"},
        "Request": {
            "A2k": srp.A,
            "cpd": cpd,
            "o": "init",
            "ps": ["s2k", "s2k_fo"],
            "u": APPLE_ID,
        },
    }

    r = requests.post(
        gs_service,
        data=plistlib.dumps(payload),
        headers=post_headers,
        timeout=30,
    )
    print(f"    HTTP {r.status_code}  {len(r.content)} bytes")

    try:
        out = plistlib.loads(r.content)
    except Exception as exc:  # noqa: BLE001
        print(f"    解析失败：{exc}")
        print("    原文：" + r.text[:800].replace("\n", " "))
        return 1

    resp = out.get("Response", {})
    status = resp.get("Status") or {}
    print(f"    Status = {dict(status)}")
    print(f"    响应字段 = {sorted(resp.keys())}")
    show("i", resp.get("i", ""))
    show("sp", resp.get("sp", ""))
    show("c", resp.get("c", ""))
    show("s(bytes)", len(resp.get("s") or b""))
    show("B(bytes)", len(resp.get("B") or b""))

    if status:
        print("\n    >>> Apple 明确拒绝了 init，问题在设备身份（anisette），不在密码")
        if status.get("hsc"):
            print(f"    >>> hsc = {status.get('hsc')}（433/434/435 表示需要重置 anisette 数据）")
    elif resp.get("B"):
        print("\n    >>> init 通过，SRP 参数齐全（说明 anisette 没问题，问题在后面的 complete）")
    else:
        print("\n    >>> init 没有 Status 也没有 B，响应不完整")

    return 0


if __name__ == "__main__":
    raise SystemExit(main())
