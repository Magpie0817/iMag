"""从 anisette 服务取一次性设备证明头。

Apple 的登录请求必须带一组 X-Apple-I-MD* 头，其中 X-Apple-I-MD 是一次性 OTP
（每次请求都要换新的）。这些值由 anisette 服务算出来 —— 它模拟 iOS/macOS 的
设备身份（ADP / ADI 协议）。

本模块认两种接口：

  GET <base>/                  → anisette-v1，直接返回一整套头
  GET <base>/v3/client_info    → 服务自报的 client_info / user_agent

**2026 年 10 月 12 日起，Apple 开始校验「声明的客户端身份」与「anisette
数据的来源设备」是否一致**，不一致会在密码校验之前就返回 -80045
（"This action cannot be completed at this time."）。
所以发往 Apple 的 `X-MMe-Client-Info` 和 `User-Agent` 必须**原样使用
服务端 /v3/client_info 报出来的值**，不能自己编（例如硬写 "Xcode"）。

默认连本机自建的 anisette-v3-server（127.0.0.1:6969）；没有自建时用
环境变量 ANISETTE_URL 指定，例如 https://ani.sidestore.io/。
"""

import os
import time

import requests

DEFAULT_URL = "http://127.0.0.1:6969/"

# 服务没报 user_agent 时的兜底（macOS 13 的 akd）
_FALLBACK_UA = "akd/1.0 CFNetwork/808.1.4"

# 公共实例的 X-MMe-Client-Info 是 macOS 的；用 Xcode 身份登录时保持一致即可。
_FALLBACK_CLIENT_INFO = "<MacBookPro13,2> <macOS;13.1;22C65> <com.apple.AuthKit/1 (com.apple.akd/1.0)>"


class AnisetteError(RuntimeError):
    pass


class Anisette:
    def __init__(self, base_url: str | None = None, timeout: int = 20) -> None:
        self.base_url = (base_url or os.environ.get("ANISETTE_URL") or DEFAULT_URL).strip()
        if not self.base_url.endswith("/"):
            self.base_url += "/"
        self.timeout = timeout
        self._session = requests.Session()

    def fetch(self) -> dict:
        """取一套新的头。每次调用都是一次性 OTP，不能复用。"""
        try:
            r = self._session.get(self.base_url, timeout=self.timeout)
        except Exception as exc:  # noqa: BLE001 - 网络异常统一翻译
            raise AnisetteError(f"连接 anisette 服务失败（{self.base_url}）：{exc}") from exc

        if r.status_code != 200:
            raise AnisetteError(f"anisette 服务返回 {r.status_code}：{r.text[:200]}")

        try:
            data = r.json()
        except ValueError as exc:
            raise AnisetteError(f"anisette 服务返回的不是 JSON：{r.text[:200]}") from exc

        missing = [k for k in ("X-Apple-I-MD", "X-Apple-I-MD-M") if not data.get(k)]
        if missing:
            raise AnisetteError("anisette 服务缺少必要字段：" + ", ".join(missing))

        data.setdefault("X-Apple-I-Client-Time", time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime()))
        data.setdefault("X-Apple-I-MD-RINFO", "17106176")
        data.setdefault("X-Apple-I-SRL-NO", "0")
        data.setdefault("X-Apple-I-TimeZone", "UTC")
        data.setdefault("X-Apple-Locale", "en_US")
        data.setdefault("X-MMe-Client-Info", _FALLBACK_CLIENT_INFO)
        return data

    def device_id(self) -> str:
        """稳定的设备 UUID。登录和后续开发者 API 要用同一个。"""
        d = self.fetch()
        return d.get("X-Mme-Device-Id") or d.get("X-Apple-I-MD-LU") or ""

    def client_info(self) -> tuple[str, str]:
        """服务自报的 (client_info, user_agent)。必须原样发往 Apple。

        老版本的 anisette-v1 服务没有这个端点，退回它返回头里的
        X-MMe-Client-Info + 一个保守的 akd UA。
        """
        try:
            r = self._session.get(self.base_url + "v3/client_info", timeout=self.timeout)
            if r.status_code == 200:
                info = r.json()
                ci = (info.get("client_info") or "").strip()
                ua = (info.get("user_agent") or "").strip()
                if ci and ua:
                    return ci, ua
        except Exception:  # noqa: BLE001 - 老服务没有这个端点，属正常
            pass

        d = self.fetch()
        return d.get("X-MMe-Client-Info", ""), _FALLBACK_UA
