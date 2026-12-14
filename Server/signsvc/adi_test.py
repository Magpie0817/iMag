"""用本机 Anisette.exe（Apple 官方 CoreADI 运行时）产出的身份，直接探 Apple GSA。

对比实验：服务器端 Provision 生成的假身份 → 503 / -80045。
如果本机这套能过，就说明「本机 ADI」路线成立，可以完全脱离服务器。

只发 2~3 个请求，避免触发限流。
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

# Anisette.exe 自报的身份，UA 与之配套
CLIENT_INFO = "<PC> <Windows;6.2(0,0);9200> <com.apple.AuthKitWin/1 (com.apple.iCloud/7.17)>"
UA_CANDIDATES = [
    "com.apple.AuthKitWin/1 (com.apple.iCloud/7.17)",
    "akd/1.0 CFNetwork/808.1.4",
]


def local_anisette() -> dict:
    exe = os.path.join(ICLOUD_DIR, "Anisette.exe")
    r = subprocess.run([exe], cwd=ICLOUD_DIR, capture_output=True, timeout=60)
    txt = r.stdout.decode("utf-8", "ignore").strip()
    if not txt.startswith("{"):
        raise SystemExit(f"Anisette.exe 输出异常：{txt[:300]}\n{r.stderr.decode('utf-8', 'ignore')[:300]}")
    return json.loads(txt)


def headers_for(a: dict, ua: str) -> dict:
    return {
        "Content-Type": "text/x-xml-plist",
        "Accept": "text/x-xml-plist",
        "User-Agent": ua,
        "X-Mme-Client-Info": a.get("X-MMe-Client-Info") or CLIENT_INFO,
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


INSECURE = "--insecure" in sys.argv or True  # 探测环境有 MITM，先只看身份是否被接受

ACCOUNT = next((x for x in sys.argv[1:] if "@" in x), "probe@example.com")


def http(method: str, url: str, headers: dict, body: bytes | None = None):
    # 直连：本机的系统代理会把 Apple 的 GSA 打到 502
    ctx = ssl._create_unverified_context() if INSECURE else ssl.create_default_context()
    opener = urllib.request.build_opener(
        urllib.request.ProxyHandler({}), urllib.request.HTTPSHandler(context=ctx)
    )
    req = urllib.request.Request(url, data=body, headers=headers, method=method)
    try:
        with opener.open(req, timeout=40) as r:
            return r.status, r.read()
    except urllib.error.HTTPError as e:
        return e.code, e.read()
    except Exception as e:  # noqa: BLE001
        return 0, str(e).encode()


def show(tag: str, status: int, data: bytes) -> bool:
    kind = "plist" if data[:6] in (b"bplist", b"<?xml ") else ("html" if b"<html" in data[:200].lower() else "?")
    print(f"  {tag}: HTTP {status}  [{kind}] {len(data)}B")
    if status != 200 or kind != "plist":
        print("    " + data[:300].decode("utf-8", "ignore").replace("\n", " "))
        return False
    try:
        pl = plistlib.loads(data)
    except Exception as exc:  # noqa: BLE001
        print(f"    plist 解析失败 {exc}")
        return False
    if "urls" in pl:
        print(f"    urls: {len(pl['urls'])} 个端点, gsService={'gsService' in pl['urls']}")
        return True
    print("    " + json.dumps({k: str(v)[:60] for k, v in pl.items()}, ensure_ascii=False)[:400])
    return True


def main() -> None:
    print("=== 本机 ADI（Apple 官方 CoreADI）实测 ===")
    a = local_anisette()
    print(f"  MD-M   = {a['X-Apple-I-MD-M'][:32]}…")
    print(f"  MD-LU  = {a['X-Apple-I-MD-LU']}")
    print(f"  RINFO  = {a['X-Apple-I-MD-RINFO']}")
    print(f"  DevId  = {a['X-Mme-Device-Id']}")
    print()

    ok_ua = None
    urls = {}
    for ua in UA_CANDIDATES:
        print(f"[lookup] UA = {ua}")
        st, data = http("GET", LOOKUP, headers_for(a, ua))
        if show("lookup", st, data):
            try:
                urls = plistlib.loads(data).get("urls", {})
            except Exception:  # noqa: BLE001
                urls = {}
            ok_ua = ua
            break
        print()

    if not ok_ua:
        print("\n[FAIL] 本机身份被 Apple 拒绝（同服务器 Provision 的结局）")
        return

    gs = urls.get("gsService")
    print(f"\n[init] POST {gs}")
    srp = AppleSrp()
    body = plistlib.dumps(
        {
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
        },
        fmt=plistlib.FMT_XML,
    )
    st, data = http("POST", gs, headers_for(a, ok_ua), body)
    if st == 200 and data[:6] in (b"bplist", b"<?xml "):
        pl = plistlib.loads(data)
        r1 = pl.get("Response", {})
        print(f"    Status   = {r1.get('Status')}")
        print(f"    i(迭代)  = {r1.get('i')}   sp = {r1.get('sp')}   salt={'有' if r1.get('s') else '无'}")
        print(f"    c(cookie)= {'有' if r1.get('c') else '无'}")
        if r1.get("Status") is None and r1.get("i"):
            print("\n[PASS] Apple 接受了本机 ADI 身份，并正常进入 SRP 挑战 —— 说明账号存在性校验前就放行了")
        elif r1.get("Status"):
            print(f"\n[INFO] 有 Status 返回（{r1.get('Status')}），看 ec/em 判断是 anisette 还是账号问题")
    else:
        print(f"    HTTP {st}  {data[:300].decode('utf-8', 'ignore')}")


if __name__ == "__main__":
    main()
