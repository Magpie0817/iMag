"""对照：共享 keep-alive 连接 vs 新连接，背靠背各发一次 init。

  C) 同一个 requests.Session：先 GET lookup，再在同条连接 POST init
     —— 这正是 local_login / AppleAuth 的实际行为
  B) 全新的 requests.Session，只发 POST（ab_test 里拿到 200 的那种）

只发 1 次 lookup + 2 次 init，不含密码、不碰 complete，不会产生登录失败计数。

用法: python ab2.py s_z_z@126.com
"""

from __future__ import annotations

import json
import os
import plistlib
import ssl
import subprocess
import sys
import urllib.request

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))

import requests  # noqa: E402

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
    return plistlib.dumps({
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


def judge(tag: str, st: int, data: bytes) -> str:
    if data[:6] in (b"bplist", b"<?xml "):
        r1 = plistlib.loads(data).get("Response", {})
        stt = r1.get("Status") or {}
        return f"{tag}: HTTP {st}  ec={stt.get('ec')}  i={r1.get('i')}"
    return f"{tag}: HTTP {st}  边缘拦截  {data[:70].decode('utf-8', 'ignore').splitlines()[-1][:60] if data else ''}"


def new_session() -> requests.Session:
    s = requests.Session()
    s.trust_env = False
    s.verify = False
    return s


def main() -> None:
    print(f"=== 连接复用对照（账号 {ACCOUNT}）===")
    a = anisette()
    h = headers_for(a)
    print(f"  DevId = {a['X-Mme-Device-Id'][:24]}…\n")

    # 先用 urllib 取 URL bag，避免污染 C 组会话
    ctx = ssl._create_unverified_context()
    opener = urllib.request.build_opener(
        urllib.request.ProxyHandler({}), urllib.request.HTTPSHandler(context=ctx))
    with opener.open(urllib.request.Request(LOOKUP, headers=h, method="GET"), timeout=30) as r:
        gs = plistlib.loads(r.read())["urls"]["gsService"]
    print(f"  gsService = {gs}\n")

    # C：共享会话，GET → POST 走同一条 keep-alive
    s = new_session()
    gr = s.get(LOOKUP, headers=h, timeout=30)
    print(f"  C 组的 GET: HTTP {gr.status_code}")
    rc = s.post(gs, data=body_for(a), headers=h, timeout=40)
    print("  " + judge("C 复用连接  ", rc.status_code, rc.content))

    # B：完全新连接
    rb = new_session().post(gs, data=body_for(a), headers=h, timeout=40)
    print("  " + judge("B 新连接    ", rb.status_code, rb.content))

    print()
    if rc.status_code >= 500 and rb.status_code == 200:
        print("结论：503 是连接复用导致的 —— 把 POST 换成独立连接即可。")
    elif rc.status_code >= 500 and rb.status_code >= 500:
        print("结论：两种连接都被拦 —— 是账号/IP 在拦截窗口内，跟传输层无关。")
    else:
        print("结论：两种连接都能过，刚才那次是撞在窗口里。")


if __name__ == "__main__":
    main()
