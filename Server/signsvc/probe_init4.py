#!/usr/bin/env python3
"""第三轮：omnisette 公共服务的 v1 头 + 匹配身份，测 init。"""

import plistlib

import requests

from imag_sign.srp import AppleSrp

APPLE_ID = "s_z_z@126.com"
OMNI = "http://127.0.0.1:6969"
LOOKUP = "https://gsa.apple.com/grandslam/GsService2/lookup"


def fetch(base: str) -> tuple[dict, dict]:
    a = requests.get(base + "/", timeout=25).json()
    try:
        info = requests.get(base + "/v3/client_info", timeout=25).json()
    except Exception:  # noqa: BLE001
        info = {"client_info": a.get("X-MMe-Client-Info", ""),
                "user_agent": "akd/1.0 CFNetwork/808.1.4"}
    return a, info


def gs(client_info: str, ua: str) -> str:
    r = requests.get(LOOKUP, headers={
        "Content-Type": "text/x-xml-plist",
        "Accept": "text/x-xml-plist",
        "User-Agent": ua,
        "X-Mme-Client-Info": client_info,
    }, timeout=30)
    if r.status_code != 200:
        raise RuntimeError(f"lookup HTTP {r.status_code}: {r.text[:120]}")
    return plistlib.loads(r.content)["urls"]["gsService"]


def run(label: str, base: str, *, xcode: bool) -> None:
    print(f"\n=== {label} ===")
    try:
        a, info = fetch(base)
    except Exception as exc:  # noqa: BLE001
        print(f"  取 anisette 失败：{exc}")
        return

    print("  --- anisette 字段 ---")
    for k in sorted(a):
        v = str(a[k])
        if len(v) > 46:
            v = v[:20] + "…" + v[-6:]
        print(f"    {k:24} = {v}")

    ci, ua = info["client_info"], info["user_agent"]
    print(f"  UA     = {ua}")
    print(f"  Client = {ci}")

    cpd = {
        "X-Apple-I-Client-Time": a.get("X-Apple-I-Client-Time", ""),
        "X-Apple-I-MD": a["X-Apple-I-MD"],
        "X-Apple-I-MD-LU": a.get("X-Apple-I-MD-LU", ""),
        "X-Apple-I-MD-M": a["X-Apple-I-MD-M"],
        "X-Apple-I-MD-RINFO": a.get("X-Apple-I-MD-RINFO", "17106176"),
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
        "X-Apple-I-MD-RINFO": a.get("X-Apple-I-MD-RINFO", "17106176"),
        "X-Apple-I-SRL-NO": a.get("X-Apple-I-SRL-NO", "0"),
        "X-Apple-I-TimeZone": a.get("X-Apple-I-TimeZone", "UTC"),
        "X-Apple-Locale": a.get("X-Apple-Locale", "en_US"),
        "X-Mme-Client-Info": ci,
    }
    if xcode:
        headers["X-Xcode-Version"] = "14.2 (14C18)"
        headers["X-Apple-App-Info"] = "com.apple.gs.xcode.auth"

    payload = {"Header": {"Version": "1.0.1"},
               "Request": {"A2k": AppleSrp().A, "cpd": cpd, "o": "init",
                           "ps": ["s2k", "s2k_fo"], "u": APPLE_ID}}

    try:
        r = requests.post(gs(ci, ua), data=plistlib.dumps(payload), headers=headers, timeout=30)
    except Exception as exc:  # noqa: BLE001
        print(f"  请求失败：{exc}")
        return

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
        print("  >>> anisette 这条路通了，可以继续写 complete")
    else:
        print(f"  ⚠️ 键={sorted(resp.keys())}")


def main() -> None:
    run("自建 anisette + 服务器身份 + Xcode 头", OMNI, xcode=True)
    run("自建 anisette + 服务器身份 + 无 Xcode 头", OMNI, xcode=False)


if __name__ == "__main__":
    main()
