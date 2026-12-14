"""验证修法：同样复用 Session，但每个请求都带 Connection: close。

如果 200，就把这一行加进 AppleAuth._base_headers()。

只发 1 次 lookup + 1 次 init，不含密码、不碰 complete。

用法: python ab3.py s_z_z@126.com
"""

from __future__ import annotations

import json
import os
import plistlib
import subprocess
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))

import requests  # noqa: E402

from imag_sign.srp import AppleSrp  # noqa: E402

ICLOUD_DIR = r"C:\Program Files (x86)\i4Tools7\iCloudDll"
LOOKUP = "https://gsa.apple.com/grandslam/GsService2/lookup"
ACCOUNT = next((x for x in sys.argv[1:] if "@" in x), "probe@example.com")


def main() -> None:
    r = subprocess.run([os.path.join(ICLOUD_DIR, "Anisette.exe")], cwd=ICLOUD_DIR,
                       capture_output=True, timeout=90)
    a = json.loads(r.stdout.decode("utf-8", "ignore"))

    h = {
        "Content-Type": "text/x-xml-plist",
        "Accept": "text/x-xml-plist",
        "Connection": "close",              # ← 唯一的改动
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

    s = requests.Session()
    s.trust_env = False
    s.verify = False

    g = s.get(LOOKUP, headers=h, timeout=30)
    print(f"  GET  lookup: HTTP {g.status_code}")
    gs = plistlib.loads(g.content)["urls"]["gsService"]

    body = plistlib.dumps({
        "Header": {"Version": "1.0.1"},
        "Request": {
            "A2k": AppleSrp().A,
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

    p = s.post(gs, data=body, headers=h, timeout=40)
    print(f"  POST init  : HTTP {p.status_code}")
    if p.status_code == 200 and p.content[:6] in (b"bplist", b"<?xml "):
        r1 = plistlib.loads(p.content).get("Response", {})
        st = r1.get("Status") or {}
        print(f"      ec={st.get('ec')}  i={r1.get('i')}  sp={r1.get('sp')}")
        print("\n[PASS] 带 Connection: close 的复用 Session 也能过 → 修法成立")
    else:
        print("      正文:", p.text[:150].replace("\n", " "))
        print("\n[FAIL] 这个修法不成立，得换成每个 POST 新建 Session")


if __name__ == "__main__":
    main()
