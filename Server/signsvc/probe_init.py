#!/usr/bin/env python3
"""对照实验：不同请求头组合下，GSA init 能不能过。

-init 与密码无关，所以这个脚本可以安全反复跑。
-每个组合都重新取一次 anisette OTP（一次性，不能复用）。
"""

import plistlib

import requests

from imag_sign.srp import AppleSrp

APPLE_ID = "s_z_z@126.com"
SIDESTORE = "https://ani.sidestore.io"
JKCOXSON = "https://ani.jkcoxson.com"


def fetch_anisette(base: str) -> tuple[dict, dict]:
    """返回 (v1 头字典, v3 client_info 字典)。"""
    headers = requests.get(base + "/", timeout=20).json()
    try:
        info = requests.get(base + "/v3/client_info", timeout=20).json()
    except Exception:  # noqa: BLE001
        info = {
            "client_info": headers.get("X-MMe-Client-Info", ""),
            "user_agent": "akd/1.0 CFNetwork/808.1.4",
        }
    return headers, info


def build_headers(a: dict, client_info: str, user_agent: str, xcode: bool) -> dict:
    h = {
        "Content-Type": "text/x-xml-plist",
        "Accept": "text/x-xml-plist",
        "User-Agent": user_agent,
        "X-Apple-I-Client-Time": a.get("X-Apple-I-Client-Time", ""),
        "X-Apple-I-MD": a["X-Apple-I-MD"],
        "X-Apple-I-MD-M": a["X-Apple-I-MD-M"],
        "X-Apple-I-MD-LU": a.get("X-Apple-I-MD-LU", ""),
        "X-Apple-I-MD-RINFO": a.get("X-Apple-I-MD-RINFO", "17106176"),
        "X-Apple-I-SRL-NO": a.get("X-Apple-I-SRL-NO", "0"),
        "X-Apple-I-TimeZone": a.get("X-Apple-I-TimeZone", "UTC"),
        "X-Apple-Locale": a.get("X-Apple-Locale", "en_US"),
        "X-Mme-Client-Info": client_info,
    }
    if xcode:
        h["X-Xcode-Version"] = "14.2 (14C18)"
        h["X-Apple-App-Info"] = "com.apple.gs.xcode.auth"
    return h


def build_cpd(a: dict) -> dict:
    return {
        "X-Apple-I-Client-Time": a.get("X-Apple-I-Client-Time", ""),
        "X-Apple-I-MD": a["X-Apple-I-MD"],
        "X-Apple-I-MD-LU": a.get("X-Apple-I-MD-LU", ""),
        "X-Apple-I-MD-M": a["X-Apple-I-MD-M"],
        "X-Apple-I-MD-RINFO": a.get("X-Apple-I-MD-RINFO", "17106176"),
        "X-Apple-I-SRL-NO": a.get("X-Apple-I-SRL-NO", "0"),
        "X-Apple-I-TimeZone": a.get("X-Apple-I-TimeZone", "UTC"),
        "X-Apple-Locale": a.get("X-Apple-Locale", "en_US"),
        "X-Mme-Device-Id": a.get("X-Mme-Device-Id", ""),
        "bootstrap": True,
        "icscrec": True,
        "loc": "en_US",
        "pbe": False,
        "prkgen": True,
        "svct": "iCloud",
    }


def gs_service() -> str:
    r = requests.get(
        "https://gsa.apple.com/grandslam/GsService2/lookup",
        headers={
            "Content-Type": "text/x-xml-plist",
            "Accept": "text/x-xml-plist",
            "User-Agent": "akd/1.0 CFNetwork/808.1.4",
            "X-Mme-Client-Info": "<MacBookPro13,2> <macOS;13.1;22C65> <com.apple.AuthKit/1 (com.apple.akd/1.0)>",
        },
        timeout=30,
    )
    r.raise_for_status()
    return plistlib.loads(r.content)["urls"]["gsService"]


def probe(label: str, base: str, *, use_server_identity: bool, xcode: bool) -> None:
    print(f"\n=== {label} ===")
    try:
        a, info = fetch_anisette(base)
    except Exception as exc:  # noqa: BLE001
        print(f"  取 anisette 失败：{exc}")
        return

    client_info = info["client_info"] if use_server_identity else a.get("X-MMe-Client-Info", "")
    user_agent = info["user_agent"] if use_server_identity else "Xcode"
    print(f"  UA      = {user_agent}")
    print(f"  Client  = {client_info[:70]}")
    print(f"  Xcode 头 = {xcode}")

    payload = {
        "Header": {"Version": "1.0.1"},
        "Request": {
            "A2k": AppleSrp().A,
            "cpd": build_cpd(a),
            "o": "init",
            "ps": ["s2k", "s2k_fo"],
            "u": APPLE_ID,
        },
    }
    try:
        r = requests.post(
            gs_service(),
            data=plistlib.dumps(payload),
            headers=build_headers(a, client_info, user_agent, xcode),
            timeout=30,
        )
    except Exception as exc:  # noqa: BLE001
        print(f"  请求失败：{exc}")
        return

    print(f"  HTTP {r.status_code}  {len(r.content)} bytes")
    try:
        resp = plistlib.loads(r.content).get("Response", {})
    except Exception:  # noqa: BLE001
        print("  非 plist：" + r.text[:300].replace("\n", " "))
        return

    status = resp.get("Status") or {}
    if status:
        print(f"  ❌ Status = {dict(status)}")
    elif resp.get("B"):
        print("  ✅ init 通过：B/s/i/c 齐全")
        print(f"     i={resp.get('i')} sp={resp.get('sp')} "
              f"s={len(resp.get('s') or b'')}B B={len(resp.get('B') or b'')}B")
    else:
        print(f"  ⚠️ 既无 Status 也无 B，键={sorted(resp.keys())}")


def main() -> None:
    probe("① 现状：sidestore + UA=Xcode + Xcode头", SIDESTORE,
          use_server_identity=False, xcode=True)
    probe("② sidestore + 服务器 UA + 保留 Xcode 头", SIDESTORE,
          use_server_identity=True, xcode=True)
    probe("③ sidestore + 服务器 UA + 去掉 Xcode 头", SIDESTORE,
          use_server_identity=True, xcode=False)
    probe("④ jkcoxson + 服务器 UA + 去掉 Xcode 头", JKCOXSON,
          use_server_identity=True, xcode=False)


if __name__ == "__main__":
    main()
