#!/usr/bin/env python3
"""第二轮对照实验：找出能通过 GSA init 的组合，并探测 v3 provisioning 接口。"""

import json
import plistlib

import requests

from imag_sign.srp import AppleSrp

APPLE_ID = "s_z_z@126.com"
NPEG = "https://ani.npeg.us"
JK = "https://ani.jkcoxson.com"

LOOKUP = "https://gsa.apple.com/grandslam/GsService2/lookup"


def get(base: str) -> tuple[dict, dict]:
    a = requests.get(base + "/", timeout=20).json()
    try:
        info = requests.get(base + "/v3/client_info", timeout=20).json()
    except Exception:  # noqa: BLE001
        info = {"client_info": a.get("X-MMe-Client-Info", ""),
                "user_agent": "akd/1.0 CFNetwork/808.1.4"}
    return a, info


def gs(client_info: str, ua: str) -> str:
    """lookup 也必须带一套自洽的身份，否则会拿到 HTML 而不是 plist。"""
    r = requests.get(
        LOOKUP,
        headers={
            "Content-Type": "text/x-xml-plist",
            "Accept": "text/x-xml-plist",
            "User-Agent": ua,
            "X-Mme-Client-Info": client_info,
        },
        timeout=30,
    )
    if r.status_code != 200:
        raise RuntimeError(f"lookup HTTP {r.status_code}: {r.text[:120]}")
    return plistlib.loads(r.content)["urls"]["gsService"]


def cpd_of(a: dict, override_rinfo: str | None = None) -> dict:
    return {
        "X-Apple-I-Client-Time": a.get("X-Apple-I-Client-Time", ""),
        "X-Apple-I-MD": a["X-Apple-I-MD"],
        "X-Apple-I-MD-LU": a.get("X-Apple-I-MD-LU", ""),
        "X-Apple-I-MD-M": a["X-Apple-I-MD-M"],
        "X-Apple-I-MD-RINFO": override_rinfo or a.get("X-Apple-I-MD-RINFO", "17106176"),
        "X-Apple-I-SRL-NO": a.get("X-Apple-I-SRL-NO", "0"),
        "X-Apple-I-TimeZone": a.get("X-Apple-I-TimeZone", "UTC"),
        "X-Apple-Locale": a.get("X-Apple-Locale", "en_US"),
        "X-Mme-Device-Id": a.get("X-Mme-Device-Id", ""),
        "bootstrap": True, "icscrec": True, "loc": "en_US",
        "pbe": False, "prkgen": True, "svct": "iCloud",
    }


def headers_of(a: dict, client_info: str, ua: str, xcode: bool, override_rinfo: str | None = None) -> dict:
    h = {
        "Content-Type": "text/x-xml-plist",
        "Accept": "text/x-xml-plist",
        "User-Agent": ua,
        "X-Apple-I-Client-Time": a.get("X-Apple-I-Client-Time", ""),
        "X-Apple-I-MD": a["X-Apple-I-MD"],
        "X-Apple-I-MD-M": a["X-Apple-I-MD-M"],
        "X-Apple-I-MD-LU": a.get("X-Apple-I-MD-LU", ""),
        "X-Apple-I-MD-RINFO": override_rinfo or a.get("X-Apple-I-MD-RINFO", "17106176"),
        "X-Apple-I-SRL-NO": a.get("X-Apple-I-SRL-NO", "0"),
        "X-Apple-I-TimeZone": a.get("X-Apple-I-TimeZone", "UTC"),
        "X-Apple-Locale": a.get("X-Apple-Locale", "en_US"),
        "X-Mme-Client-Info": client_info,
    }
    if xcode:
        h["X-Xcode-Version"] = "14.2 (14C18)"
        h["X-Apple-App-Info"] = "com.apple.gs.xcode.auth"
    return h


def probe(label: str, base: str, *, xcode: bool, override_rinfo: str | None = None) -> None:
    print(f"\n=== {label} ===")
    try:
        a, info = get(base)
    except Exception as exc:  # noqa: BLE001
        print(f"  anisette 失败：{exc}")
        return
    ci, ua = info["client_info"], info["user_agent"]
    print(f"  UA     = {ua}")
    print(f"  Client = {ci}")
    print(f"  RINFO  = {override_rinfo or a.get('X-Apple-I-MD-RINFO')}  Xcode头={xcode}")

    payload = {"Header": {"Version": "1.0.1"},
               "Request": {"A2k": AppleSrp().A, "cpd": cpd_of(a, override_rinfo),
                           "o": "init", "ps": ["s2k", "s2k_fo"], "u": APPLE_ID}}
    r = requests.post(gs(ci, ua), data=plistlib.dumps(payload),
                      headers=headers_of(a, ci, ua, xcode, override_rinfo), timeout=30)
    print(f"  HTTP {r.status_code}  {len(r.content)}B")
    try:
        resp = plistlib.loads(r.content).get("Response", {})
    except Exception:  # noqa: BLE001
        print("  非 plist：" + r.text[:200].replace("\n", " "))
        return
    st = resp.get("Status") or {}
    if st:
        print(f"  ❌ {dict(st)}")
    elif resp.get("B"):
        print(f"  ✅ init 通过  i={resp.get('i')} sp={resp.get('sp')} "
              f"s={len(resp.get('s') or b'')}B B={len(resp.get('B') or b'')}B")
    else:
        print(f"  ⚠️ 键={sorted(resp.keys())}")


def probe_v3(base: str) -> None:
    print(f"\n=== v3 provisioning 接口（{base}） ===")
    for path, method in (("/v3/get_headers", "POST"),
                         ("/v3/provisioning_session", "POST")):
        try:
            if method == "POST":
                r = requests.post(base + path, json={}, timeout=20)
            else:
                r = requests.get(base + path, timeout=20)
            print(f"  {method} {path} → {r.status_code} {r.headers.get('content-type','')} "
                  f"{r.text[:180]!r}")
        except Exception as exc:  # noqa: BLE001
            print(f"  {method} {path} 失败：{exc}")


def main() -> None:
    probe("A npeg + 服务器身份 + 保留 Xcode 头", NPEG, xcode=True)
    probe("B npeg + 服务器身份 + 去掉 Xcode 头", NPEG, xcode=False)
    probe("C jkcoxson + Xcode 头", JK, xcode=True)
    probe("D jkcoxson + RINFO 覆盖 17106176", JK, xcode=False, override_rinfo="17106176")
    probe_v3(JK)
    probe_v3(NPEG)


if __name__ == "__main__":
    main()
