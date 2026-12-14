"""复现 local_login 的 503：走 AppleAuth 的真实代码路径，但用不存在的账号。

只发 2 个请求，不涉及任何真实账号或密码。
"""

from __future__ import annotations

import os
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))

import requests  # noqa: E402

from imag_sign.appleauth import AppleAuth  # noqa: E402
from local_login import LocalAnisette  # noqa: E402

_orig_post = requests.Session.post
_orig_get = requests.Session.get
_seen: list[tuple[str, int]] = []


def _dump(tag, r, sent_headers):
    _seen.append((tag, r.status_code))
    print(f"\n--- {tag}: HTTP {r.status_code} ---")
    for k, v in sent_headers.items():
        print(f"    > {k}: {str(v)[:70]}")
    print("    < resp:")
    for k in ("Server", "Content-Type", "Content-Length", "X-Akamai-Request-ID"):
        if r.headers.get(k):
            print(f"      {k}: {r.headers[k][:80]}")
    if r.status_code != 200:
        print("    < body:", r.text[:400].replace("\n", " "))


def post(self, url, **kw):
    r = _orig_post(self, url, **kw)
    _dump("POST " + url.rsplit("/", 2)[-2] + "/" + url.rsplit("/", 1)[-1], r, kw.get("headers", {}))
    return r


def get(self, url, **kw):
    r = _orig_get(self, url, **kw)
    _dump("GET " + url.rsplit("/", 1)[-1], r, kw.get("headers", {}))
    return r


requests.Session.post = post
requests.Session.get = get

auth = AppleAuth("probe@example.com", "irrelevant", anisette=LocalAnisette())
auth.http.trust_env = False
auth.http.verify = False

print("=== 用 AppleAuth 真实路径请求（假账号）===")
state = auth.begin()
print(f"\n结果: ok={state.ok}  message={state.message}")
print(f"请求数: {len(_seen)}  {_seen}")
