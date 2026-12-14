"""诊断 GSA 的 503 到底是谁返回的：Apple 的 CDN，还是本机安全软件的中间人。

只发 2 个请求（lookup + init），用一个不存在的账号，不碰真实账号，不涉及密码。

用法:
    python diag503.py            # 只 lookup
    python diag503.py --init     # lookup + init
"""

from __future__ import annotations

import json
import os
import plistlib
import subprocess
import sys
import ssl
import urllib.error
import urllib.request

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))

from imag_sign.srp import AppleSrp  # noqa: E402

ICLOUD_DIR = r"C:\Program Files (x86)\i4Tools7\iCloudDll"
LOOKUP = "https://gsa.apple.com/grandslam/GsService2/lookup"
FAKE = next((x for x in sys.argv[1:] if "@" in x), "probe@example.com")


def local_anisette() -> dict:
    exe = os.path.join(ICLOUD_DIR, "Anisette.exe")
    r = subprocess.run([exe], cwd=ICLOUD_DIR, capture_output=True, timeout=90)
    txt = r.stdout.decode("utf-8", "ignore").strip()
    if not txt.startswith("{"):
        raise SystemExit(f"Anisette.exe 输出异常：{txt[:300]}")
    return json.loads(txt)


def headers_for(a: dict) -> dict:
    return {
        "Content-Type": "text/x-xml-plist",
        "Accept": "text/x-xml-plist",
        "User-Agent": "com.apple.AuthKitWin/1 (com.apple.iCloud/7.17)",
        "X-Mme-Client-Info": a.get("X-MMe-Client-Info")
        or "<PC> <Windows;6.2(0,0);9200> <com.apple.AuthKitWin/1 (com.apple.iCloud/7.17)>",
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


def http(url: str, headers: dict, body: bytes | None = None):
    ctx = ssl._create_unverified_context()
    opener = urllib.request.build_opener(
        urllib.request.ProxyHandler({}), urllib.request.HTTPSHandler(context=ctx)
    )
    req = urllib.request.Request(url, data=body, headers=headers,
                                 method="POST" if body else "GET")
    try:
        with opener.open(req, timeout=40) as r:
            return r.status, dict(r.headers), r.read()
    except urllib.error.HTTPError as e:
        return e.code, dict(e.headers), e.read()
    except Exception as e:  # noqa: BLE001
        return 0, {}, str(e).encode()


def report(tag: str, st: int, h: dict, data: bytes) -> bool:
    kind = "plist" if data[:6] in (b"bplist", b"<?xml ") else (
        "html" if b"<html" in data[:300].lower() else "?")
    print(f"\n[{tag}] HTTP {st}  类型={kind}  {len(data)}B")
    for k in ("Server", "Content-Type", "X-Akamai-Request-ID", "X-Akamai-Grn",
              "X-True-Client-IP", "Via", "X-Cache", "Set-Cookie"):
        if h.get(k):
            v = str(h[k])
            print(f"    {k}: {v[:90]}")
    if st != 200 or kind != "plist":
        print("    --- 正文前 400 字 ---")
        print("    " + data[:400].decode("utf-8", "ignore").replace("\n", " ")[:400])
        return False
    return True


def main() -> None:
    print("=== 503 归因诊断（账号用 probe@example.com，只探身份层）===")
    a = local_anisette()
    print(f"  MD-LU = {a['X-Apple-I-MD-LU']}   RINFO = {a['X-Apple-I-MD-RINFO']}")
    print(f"  DevId = {a['X-Mme-Device-Id']}")

    st, h, data = http(LOOKUP, headers_for(a))
    if not report("lookup(GET)", st, h, data):
        print("\n结论：连不认证的 lookup 都挂 → 是 IP / 链路层被拦，等就行。")
        return
    urls = plistlib.loads(data).get("urls", {})
    print(f"    urls: {len(urls)} 个端点")

    if "--init" not in sys.argv:
        print("\n结论：lookup 正常。加 --init 再测 POST。")
        return

    srp = AppleSrp()
    body = plistlib.dumps({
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
            "u": FAKE,
        },
    }, fmt=plistlib.FMT_XML)

    st, h, data = http(urls["gsService"], headers_for(a), body)
    if not report("init(POST)", st, h, data):
        print("\n结论：lookup 通、init 被挡 → 拦的是 POST 这一层（限流或身份风控）。")
        return
    r1 = plistlib.loads(data).get("Response", {})
    stt = r1.get("Status") or {}
    print(f"    ec={stt.get('ec')}  em={stt.get('em')}  i={r1.get('i')}  sp={r1.get('sp')}")
    print("\n结论：init 正常返回（ec 只反映账号，不反映设备）→ 链路是好的。")


if __name__ == "__main__":
    main()
