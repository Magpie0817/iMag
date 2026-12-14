"""A/B 对照：同一个账号、同一套 anisette 头，只换 HTTP 传输层，看 503 跟谁走。

  A) urllib  —— 之前 diag503 里一直返回 200 的那条路
  B) requests —— AppleAuth 实际用的那条路

两个请求体完全一样。只发 2 个请求。

用法: python ab_test.py s_z_z@126.com
"""

from __future__ import annotations

import json
import os
import plistlib
import ssl
import subprocess
import sys
import urllib.error
import urllib.request

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))

from imag_sign.srp import AppleSrp  # noqa: E402

ICLOUD_DIR = r"C:\Program Files (x86)\i4Tools7\iCloudDll"
LOOKUP = "https://gsa.apple.com/grandslam/GsService2/lookup"
ACCOUNT = next((x for x in sys.argv[1:] if "@" in x), "probe@example.com")


def anisette() -> dict:
    r = subprocess.run([os.path.join(ICLOUD_DIR, "Anisette.exe")], cwd=ICLOUD_DIR,
                       capture_output=True, timeout=90)
    return json.loads(r.stdout.decode("utf-8", "ignore"))


def headers_for(a: dict) -> dict:
    return {
        "Content-Type": "text/x-xml-plist",
        "Accept": "text/x-xml-plist",
        "User-Agent": "com.apple.AuthKitWin/1 (com.apple.iCloud/7.17)",
        "X-Mme-Client-Info": a.get("X-MMe-Client-Info"),
        "X-Apple-I-Client-Time": a["X-Apple-I-Client-Time"],
        "X-Apple-I-MD": a["X-Apple-I-MD"],
        "X-Apple-I-MD-M": a["X-Apple-I-MD-M"],
        "X-Apple-I-MD-LU": a["X-Apple-I-MD-LU"],
        "X-Apple-I-MD-RINFO": a["X-Apple-I-MD-RINFO"],
        "X-Apple-I-SRL-NO": a.get("X-Apple-I-SRL-NO", "0"),
        "X-Apple-I-TimeZone": a.get("X-Apple-I-TimeZone", "UTC"),
        "X-Apple-Locale": a.get("X-Apple-Locale", "en_US"),
        "X-Mme-Device-Id": a["X-Mme-Device-Id"],
    }


def body_for(a: dict) -> bytes:
    srp = AppleSrp()
    return plistlib.dumps({
        "Header": {"Version": "1.0.1"},
        "Request": {
            "A2k": srp.A,
            "cpd": {
                **{k: a[k] for k in (
                    "X-Apple-I-Client-Time", "X-Apple-I-MD", "X-Apple-I-MD-LU",
                    "X-Apple-I-MD-M", "X-Apple-I-MD-RINFO", "X-Mme-Device-Id",
                ) if k in a},
                "X-Apple-I-SRL-NO": a.get("X-Apple-I-SRL-NO", "0"),
                "X-Apple-I-TimeZone": a.get("X-Apple-I-TimeZone", "UTC"),
                "X-Apple-Locale": a.get("X-Apple-Locale", "en_US"),
                "bootstrap": True, "icscrec": True, "pbe": False,
                "prkgen": True, "svct": "iCloud",
                "loc": a.get("X-Apple-Locale", "en_US"),
            },
            "o": "init",
            "ps": ["s2k", "s2k_fo"],
            "u": ACCOUNT,
        },
    }, fmt=plistlib.FMT_XML)


def via_urllib(url: str, h: dict, body: bytes):
    ctx = ssl._create_unverified_context()
    opener = urllib.request.build_opener(
        urllib.request.ProxyHandler({}), urllib.request.HTTPSHandler(context=ctx))
    req = urllib.request.Request(url, data=body, headers=h, method="POST")
    try:
        with opener.open(req, timeout=40) as r:
            return r.status, r.read()
    except urllib.error.HTTPError as e:
        return e.code, e.read()
    except Exception as e:  # noqa: BLE001
        return 0, str(e).encode()


def via_requests(url: str, h: dict, body: bytes):
    import requests
    s = requests.Session()
    s.trust_env = False
    s.verify = False
    r = s.post(url, data=body, headers=h, timeout=40)
    return r.status_code, r.content


def judge(tag: str, st: int, data: bytes) -> str:
    if data[:6] in (b"bplist", b"<?xml "):
        r1 = plistlib.loads(data).get("Response", {})
        stt = r1.get("Status") or {}
        return f"{tag}: HTTP {st}  ec={stt.get('ec')}  i={r1.get('i')}"
    return f"{tag}: HTTP {st}  {data[:90].decode('utf-8', 'ignore').replace(chr(10), ' ')}"


def main() -> None:
    print(f"=== A/B 对照（账号 {ACCOUNT}）===")
    a = anisette()
    h = headers_for(a)
    print(f"  DevId = {a['X-Mme-Device-Id'][:24]}…\n")

    # 先取 URL bag（urllib 版，已知能用）
    ctx = ssl._create_unverified_context()
    opener = urllib.request.build_opener(
        urllib.request.ProxyHandler({}), urllib.request.HTTPSHandler(context=ctx))
    req = urllib.request.Request(LOOKUP, headers=h, method="GET")
    with opener.open(req, timeout=30) as r:
        urls = plistlib.loads(r.read())["urls"]
    gs = urls["gsService"]
    print(f"  gsService = {gs}\n")

    b = body_for(a)
    st1, d1 = via_urllib(gs, h, b)
    print("  " + judge("A urllib  ", st1, d1))
    st2, d2 = via_requests(gs, h, b)
    print("  " + judge("B requests", st2, d2))

    print()
    if st1 == 200 and st2 >= 500:
        print("结论：503 跟传输层走 —— requests 的 TLS/头指纹被 Akamai 拦了，改用 urllib。")
    elif st1 >= 500 and st2 >= 500:
        print("结论：两条路都是 503 —— 账号/IP 在限流窗口内，只能等。")
    elif st1 == 200 and st2 == 200:
        print("结论：现在两条路都能过 —— 你刚才那次是撞在限流窗口里。")
    else:
        print("结论：结果不对称，另有变量（见上）。")


if __name__ == "__main__":
    main()
