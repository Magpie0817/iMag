#!/usr/bin/env python3
"""第四轮：判别 Apple 到底在检查哪个字段（RINFO / client_info / MD-M）。

-80045 与 -80043 之间只差一个维度，用交叉实验定位。
"""

import plistlib

import requests

from imag_sign.srp import AppleSrp

APPLE_ID = "s_z_z@126.com"
LOCAL = "http://127.0.0.1:6969"
LOOKUP = "https://gsa.apple.com/grandslam/GsService2/lookup"

MAC131 = "<MacBookPro13,2> <macOS;13.1;22C65> <com.apple.AuthKit/1 (com.apple.akd/1.0)>"
MAC131_XCODE = "<MacBookPro13,2> <macOS;13.1;22C65> <com.apple.AuthKit/1 (com.apple.dt.Xcode/3594.4.19)>"
MAC10126 = "<MacBookPro13,3> <Mac OS X;10.12.6;16G29> <com.apple.AuthKit/1 (com.apple.akd/1.0)>"
WIN62 = "<PC> <Windows;6.2;9200> <com.apple.AuthKit/1 (com.apple.akd/1.0)>"

UA_MAC = "akd/1.0 CFNetwork/808.1.4"
UA_10126 = "akd/1.0 CFNetwork/811.5.4 Darwin/16.7.0"
UA_WIN = "akd/1.0 CFNetwork/590.2.9"


def run(label: str, base: str, client_info: str, ua: str,
        rinfo: str | None, xcode: bool = False) -> None:
    print(f"\n=== {label} ===")
    try:
        a = requests.get(base + "/", timeout=25).json()
    except Exception as exc:  # noqa: BLE001
        print(f"  anisette 失败：{exc}")
        return

    actual_rinfo = rinfo or a.get("X-Apple-I-MD-RINFO", "17106176")
    print(f"  Client = {client_info}")
    print(f"  UA     = {ua}")
    print(f"  RINFO  = {actual_rinfo}（服务原始 {a.get('X-Apple-I-MD-RINFO')}）")

    cpd = {
        "X-Apple-I-Client-Time": a.get("X-Apple-I-Client-Time", ""),
        "X-Apple-I-MD": a["X-Apple-I-MD"],
        "X-Apple-I-MD-LU": a.get("X-Apple-I-MD-LU", ""),
        "X-Apple-I-MD-M": a["X-Apple-I-MD-M"],
        "X-Apple-I-MD-RINFO": actual_rinfo,
        "X-Apple-I-SRL-NO": a.get("X-Apple-I-SRL-NO", "0"),
        "X-Apple-I-TimeZone": a.get("X-Apple-I-TimeZone", "UTC"),
        "X-Apple-Locale": a.get("X-Apple-Locale", "en_US"),
        "X-Mme-Device-Id": a.get("X-Mme-Device-Id", ""),
        "bootstrap": True, "icscrec": True, "loc": "en_US",
        "pbe": False, "prkgen": True, "svct": "iCloud",
    }
    headers = {
        "Content-Type": "text/x-xml-plist",
        "Accept": "text/x-xml-plist",
        "User-Agent": ua,
        "X-Apple-I-Client-Time": a.get("X-Apple-I-Client-Time", ""),
        "X-Apple-I-MD": a["X-Apple-I-MD"],
        "X-Apple-I-MD-M": a["X-Apple-I-MD-M"],
        "X-Apple-I-MD-LU": a.get("X-Apple-I-MD-LU", ""),
        "X-Apple-I-MD-RINFO": actual_rinfo,
        "X-Apple-I-SRL-NO": a.get("X-Apple-I-SRL-NO", "0"),
        "X-Apple-I-TimeZone": a.get("X-Apple-I-TimeZone", "UTC"),
        "X-Apple-Locale": a.get("X-Apple-Locale", "en_US"),
        "X-Mme-Client-Info": client_info,
    }
    if xcode:
        headers["X-Xcode-Version"] = "14.2 (14C18)"
        headers["X-Apple-App-Info"] = "com.apple.gs.xcode.auth"

    payload = {"Header": {"Version": "1.0.1"},
               "Request": {"A2k": AppleSrp().A, "cpd": cpd, "o": "init",
                           "ps": ["s2k", "s2k_fo"], "u": APPLE_ID}}

    try:
        look = requests.get(LOOKUP, headers={
            "Content-Type": "text/x-xml-plist",
            "Accept": "text/x-xml-plist",
            "User-Agent": ua,
            "X-Mme-Client-Info": client_info,
        }, timeout=30)
        if look.status_code != 200:
            print(f"  lookup HTTP {look.status_code}：{look.text[:100]}")
            return
        gs = plistlib.loads(look.content)["urls"]["gsService"]

        r = requests.post(gs, data=plistlib.dumps(payload), headers=headers, timeout=30)
    except Exception as exc:  # noqa: BLE001
        print(f"  请求失败：{exc}")
        return

    print(f"  HTTP {r.status_code}  {len(r.content)}B")
    try:
        resp = plistlib.loads(r.content).get("Response", {})
    except Exception:  # noqa: BLE001
        print("  非 plist：" + r.text[:160].replace("\n", " "))
        return
    st = resp.get("Status") or {}
    if st:
        print(f"  ❌ ec={st.get('ec')} hsc={st.get('hsc')} em={st.get('em')!r}")
    elif resp.get("B"):
        print("  ✅ init 通过！")
    else:
        print(f"  ⚠️ 键={sorted(resp.keys())}")


def auto(label: str, base: str, xcode: bool = False) -> None:
    """完全用服务器自报的身份，不做任何假设。"""
    print(f"\n########## {label} ##########")
    try:
        info = requests.get(base + "/v3/client_info", timeout=25).json()
    except Exception as exc:  # noqa: BLE001
        print(f"  client_info 失败：{exc}")
        return
    ci, ua = info.get("client_info", ""), info.get("user_agent", "")
    if not ci or not ua:
        print(f"  服务器没有报身份：{info}")
        return
    run(f"{label}（原样身份）", base, ci, ua, None, xcode=xcode)


def main() -> None:
    auto("anisette.lillq.me", "https://anisette.lillq.me")
    auto("ani.sidestore.app", "https://ani.sidestore.app")


if __name__ == "__main__":
    main()
