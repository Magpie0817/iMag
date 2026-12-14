#!/usr/bin/env python3
"""
iMag 固件密钥守护进程（宿主机）。

web 容器是 Debian 13 + php，没有 Python / Chromium，抓不了带 Cloudflare 挑战的
theapplewiki。所以把 Playwright 放在宿主机：容器通过 docker0（172.17.0.1:8788）
用 token 请求，抓到的结果落 /opt/imag/Server/data/fwkeys/{device}__{build}.json
（这个目录同时挂进容器 /var/lib/imag-data，PHP 直接读文件就行）。

启动：xvfb-run -a python3 fwkeysd.py（systemd 单元见 imag-fwkeysd.service）
"""
import asyncio
import json
import os
import sys
import threading
import urllib.parse
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import fetch_fwkeys  # noqa: E402

DATA_DIR = os.environ.get("IMAG_DATA_DIR", "/opt/imag/Server/data")
CACHE_DIR = os.path.join(DATA_DIR, "fwkeys")
TOKEN_FILE = os.path.join(DATA_DIR, "fwkeys.token")
PORT = int(os.environ.get("IMAG_FWKEYS_PORT", "8788"))

_locks = {}
_locks_guard = threading.Lock()


def cache_path(device: str, build: str) -> str:
    safe = "".join(c for c in device if c.isalnum() or c in ",_") + "__" + \
           "".join(c for c in build if c.isalnum())
    return os.path.join(CACHE_DIR, safe + ".json")


def get_or_fetch(device: str, build: str, version: str) -> dict:
    path = cache_path(device, build)
    if os.path.isfile(path):
        try:
            with open(path, encoding="utf-8") as f:
                return json.load(f)
        except Exception:
            pass

    with _locks_guard:
        lock = _locks.setdefault(path, threading.Lock())

    with lock:
        if os.path.isfile(path):
            try:
                with open(path, encoding="utf-8") as f:
                    return json.load(f)
            except Exception:
                pass

        try:
            result = asyncio.run(fetch_fwkeys.fetch(device, build, version))
        except Exception as ex:  # 抓取进程异常也不能拖垮守护进程
            result = {"ok": False, "error": "fetch_failed", "detail": str(ex)[:200]}

        if result.get("ok") or result.get("error") == "not_listed":
            os.makedirs(CACHE_DIR, exist_ok=True)
            tmp = path + ".tmp"
            with open(tmp, "w", encoding="utf-8") as f:
                json.dump(result, f, ensure_ascii=False)
            os.replace(tmp, path)
        return result


class Handler(BaseHTTPRequestHandler):
    def _send(self, code: int, payload: dict):
        body = json.dumps(payload, ensure_ascii=False).encode()
        self.send_response(code)
        self.send_header("Content-Type", "application/json; charset=utf-8")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def do_GET(self):
        parsed = urllib.parse.urlparse(self.path)
        if parsed.path != "/keys":
            self._send(404, {"ok": False, "error": "not_found"})
            return

        q = urllib.parse.parse_qs(parsed.query)
        token = (q.get("token") or [""])[0]
        device = (q.get("device") or [""])[0].strip()
        build = (q.get("buildid") or [""])[0].strip()
        version = (q.get("version") or [""])[0].strip()

        try:
            with open(TOKEN_FILE, encoding="utf-8") as f:
                expected = f.read().strip()
        except Exception:
            self._send(500, {"ok": False, "error": "token_missing"})
            return

        if not expected or token != expected:
            self._send(403, {"ok": False, "error": "forbidden"})
            return
        if not device or not build or len(device) > 32 or len(build) > 16:
            self._send(400, {"ok": False, "error": "bad_params"})
            return

        try:
            self._send(200, get_or_fetch(device, build, version))
        except Exception as ex:
            self._send(500, {"ok": False, "error": "internal", "detail": str(ex)[:200]})

    def log_message(self, fmt, *args):
        sys.stderr.write("%s - %s\n" % (self.address_string(), fmt % args))


def main():
    os.makedirs(CACHE_DIR, exist_ok=True)
    server = ThreadingHTTPServer(("172.17.0.1", PORT), Handler)
    print(f"fwkeysd listening on 172.17.0.1:{PORT}, cache={CACHE_DIR}", flush=True)
    server.serve_forever()


if __name__ == "__main__":
    main()
