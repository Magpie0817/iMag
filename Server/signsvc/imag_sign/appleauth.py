"""Apple ID 登录（GSA / GrandSlam 协议），拿到开发者门户要用的 adsid + token。

流程（全部走 XML plist，参考 Sideloader 的 appleaccount.d）：

  1. GET  https://gsa.apple.com/grandslam/GsService2/lookup   → URL bag
  2. POST urls["gsService"]  { o:"init",     u, A2k, cpd, ps }
                                → { i, s, sp, c, B }
  3. 本地算 M1
  4. POST urls["gsService"]  { o:"complete", u, M1, c, cpd }
                                → { spd(密文), M2, Status{hsc} }
  5. 用 K 解 spd → { GsIdmsToken, adsid, sk, c }
  6. hsc == 409 → 需要二次验证（走 2FA 分支）
  7. POST { o:"apptokens", u:adsid, app:[...], c, t, checksum, cpd }
                                → { et } → AES-GCM 解出 { t: { appId: { token } } }

拿到 token 之后，开发者门户的每个请求都带
  X-Apple-I-Identity-Id: adsid
  X-Apple-GS-Token:      token
"""

import base64
import hashlib
import hmac
import json
import os
import plistlib
import time
from dataclasses import dataclass, field
from pathlib import Path

import requests

from .anisette import Anisette, AnisetteError
from .srp import AppleSrp

GSA_LOOKUP = "https://gsa.apple.com/grandslam/GsService2/lookup"

# Apple 的 X-Mme-Device-Id 本该「一台设备一个、永不变」。
# 但 Anisette.exe 每次启动都随机生成一个，Apple 会看到同一身份不停换设备。
# 所以这里首次取到就落盘，以后永远用同一个。
_DEVICE_ID_FILE = Path(
    os.environ.get("LOCALAPPDATA") or Path.home()
) / "iMagSign" / "device.json"


def reset_device_id() -> str | None:
    """丢掉固定的设备身份，下次登录会生成一个新的。

    什么时候该换：同一个 device.json 连续两次撞到 -36607（Apple 对「这台设备」
    的登录风控），说明这个 UUID 已经被标记，继续用它只会一直撞墙。
    轮换有代价 —— 频繁换设备本身就是风控特征，所以只在明确被拦时用。
    返回被删掉的旧身份，没有则返回 None。
    """
    try:
        if not _DEVICE_ID_FILE.is_file():
            return None
        old = json.loads(_DEVICE_ID_FILE.read_text("utf-8")).get("device_id")
        _DEVICE_ID_FILE.unlink()
        return old
    except Exception:  # noqa: BLE001
        return None


def _pinned_device_id(fresh: str) -> str:
    try:
        if _DEVICE_ID_FILE.is_file():
            saved = json.loads(_DEVICE_ID_FILE.read_text("utf-8")).get("device_id")
            if saved:
                return saved
    except Exception:  # noqa: BLE001
        pass
    if not fresh:
        return fresh
    try:
        _DEVICE_ID_FILE.parent.mkdir(parents=True, exist_ok=True)
        _DEVICE_ID_FILE.write_text(
            json.dumps({"device_id": fresh, "created": _now()}),
            "utf-8",
        )
    except Exception:  # noqa: BLE001
        pass
    return fresh

# Xcode 的身份：开发者门户只认这个 clientId
APP_NAME = "Xcode"
APP_ID = "com.apple.gs.xcode.auth"

# 注意：X-Apple-App-Info / X-Xcode-Version 这两个头现在**不能**随便发。
# Apple 会拿它和 anisette 数据的来源设备比对，声明 Xcode 但 anisette 是
# akd 身份 → 直接 503。所以请求头一律用服务端 /v3/client_info 报的值，
# 只在 apptokens 的 app 字段里指定 com.apple.gs.xcode.auth 就够。

# Apple 的登录错误码，翻成人话（客户端那边还有一层中文映射）
ERR_LOCKED = -20209
ERR_BAD_CODE = -21669
ERR_BAD_PASSWORD = -22406
ERR_CANNOT_SIGN_IN = -36607
ERR_ANISETTE_MACHINE = -80043   # anisette 机器身份被拒
ERR_ANISETTE_MISMATCH = -80045  # 客户端身份与 anisette 数据不匹配

_MESSAGES = {
    ERR_LOCKED: "账号被锁定，请先在 iforgot.apple.com 解锁（或等 8 小时）",
    ERR_BAD_CODE: "验证码不正确",
    ERR_BAD_PASSWORD: "Apple ID 或密码错误",
    ERR_CANNOT_SIGN_IN: (
        "这台设备的身份被 Apple 拦下了（-36607）。请求在 init 阶段就被拒，"
        "密码还没到 Apple，不是账号或密码的问题。三条应对：换出口 IP（手机热点）、"
        "用 --new-device 换一个设备身份、两次尝试至少隔 24 小时。连点会把计时重新拉满"
    ),
    ERR_ANISETTE_MISMATCH: (
        "Apple 拒绝了这个设备身份（-80045）。2026-10-12 起 Apple 会校验"
        "「声明的客户端」与「anisette 数据的来源设备」是否一致，服务端"
        "公共 anisette 的身份已被批量拉黑。需要换一个干净的身份来源重试"
    ),
    ERR_ANISETTE_MACHINE: (
        "Apple 不认这台 anisette 虚拟设备（-80043），该机器身份可能已被"
        "标记。换一个 anisette 服务或重新 provision 后再试"
    ),
}


class LoginError(RuntimeError):
    def __init__(self, code: int, message: str, retryable: bool = False) -> None:
        super().__init__(message)
        self.code = code
        self.retryable = retryable
        base = _MESSAGES.get(code, message or f"登录失败（{code}）")
        # 真实错误码永远带上 —— 文案会掩盖信息，排查时全靠这个数字
        self.message = f"{base}（ec={code}）" if code else base


# ---- 账号锁定保护 -------------------------------------------------------
# Apple 的 -20209 一般锁 8 小时，重试只会重置计时。落盘记一笔，
# 让 local_login 自己拒绝再次运行，避免手滑把锁定时间越拖越长。
LOCK_HOURS = 8
_LOCK_DIR = Path(os.environ.get("LOCALAPPDATA") or os.path.expanduser("~")) / "iMagSign"


def _account_key(account: str) -> str:
    return hashlib.sha256((account or "").strip().lower().encode("utf-8")).hexdigest()[:12]


def _lock_path(account: str) -> Path:
    return _LOCK_DIR / f"lockout-{_account_key(account)}.json"


def note_lockout(account: str, hours: int = LOCK_HOURS) -> None:
    try:
        _LOCK_DIR.mkdir(parents=True, exist_ok=True)
        _lock_path(account).write_text(
            json.dumps(
                {
                    "account": account,
                    "until": time.time() + hours * 3600,
                    "when": time.strftime("%Y-%m-%d %H:%M:%S"),
                    "hours": hours,
                }
            ),
            encoding="utf-8",
        )
    except Exception:  # noqa: BLE001
        pass


def check_lockout(account: str) -> str:
    """账号还处在锁定冷却期时返回说明文字，否则返回空串。"""
    try:
        data = json.loads(_lock_path(account).read_text(encoding="utf-8"))
        until = float(data.get("until") or 0)
    except Exception:  # noqa: BLE001
        return ""
    left = until - time.time()
    if left <= 0:
        return ""
    hours, minutes = int(left // 3600), int(left % 3600 // 60)
    return (
        f"账号在 {data.get('when', '?')} 被 Apple 临时锁定（-20209），"
        f"还需等待约 {hours} 小时 {minutes} 分钟"
    )


@dataclass
class Session:
    """登录成功后拿到的东西，开发者 API 全靠它。"""

    apple_id: str
    adsid: str
    token: str
    urls: dict = field(default_factory=dict)
    device_id: str = ""


@dataclass
class LoginState:
    ok: bool = False
    need_2fa: bool = False
    session: Session | None = None
    message: str = ""
    retryable: bool = False
    code: int = 0            # Apple 的 ec，失败时调用方按它分流


def _now() -> str:
    return time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime())


class AppleAuth:
    def __init__(self, apple_id: str, password: str, anisette: Anisette | None = None) -> None:
        self.apple_id = apple_id.strip().lower()
        self.password = password
        self.anisette = anisette or Anisette()
        self.http = requests.Session()
        # 不预设 User-Agent：每次请求按 anisette 服务自报的身份填

        self.urls: dict = {}
        self._ci = ""            # anisette 服务自报的 client_info
        self._ua = ""            # anisette 服务自报的 user_agent
        self._identity_token = ""
        self._2fa_mode = ""      # trustedDeviceSecondaryAuth / secondaryAuth
        self._srp: AppleSrp | None = None
        self._device_id = ""
        self._stable: dict = {}  # 首次取到的不变字段（机器 ID / 设备 UUID 等）
        self._snap: dict = {}    # 最近一次 anisette 快照（见 _snapshot）
        self._snap_at = 0.0
        self._pending: tuple | None = None
        self._cookie: bytes | str = b""  # init 阶段拿到的挑战 id，spd 里没有再拿它兜底
        self.spd_dump_path: Path | None = None  # spd 落盘位置（诊断用）

    # ---- 公共入口 -------------------------------------------------------

    def begin(self) -> LoginState:
        try:
            return self._begin()
        except AnisetteError as exc:
            return LoginState(message=str(exc))
        except LoginError as exc:
            # 统一兜成状态，别把 traceback 甩给用户
            return LoginState(message=exc.message, retryable=exc.retryable, code=exc.code)
        except requests.RequestException as exc:
            return LoginState(message=f"连接 Apple 失败：{exc}")

    def send_code(self) -> str:
        """让 Apple 把验证码推到受信任设备 / 发短信。返回提示文案。"""
        if not self._2fa_mode:
            return "还没有进入两步验证流程，请先提交账号密码"
        url = self.urls.get(self._2fa_mode)
        if not url:
            return "Apple 没有返回二次验证地址"
        r = self.http.get(url, headers=self._auth_headers(), timeout=30)
        if r.status_code == 200:
            return "验证码已发送" if self._2fa_mode == "secondaryAuth" else "已向受信任设备推送验证码"
        return f"发送验证码失败（HTTP {r.status_code}）"

    def submit_code(self, code: str) -> LoginState:
        """提交验证码。成功后 Apple 要求重新走一遍登录，这里自动重登。"""
        if not self._2fa_mode:
            return LoginState(message="还没有进入两步验证流程")

        if self._2fa_mode == "trustedDeviceSecondaryAuth":
            url = self.urls.get("validateCode")
            if not url:
                return LoginState(message="Apple 没有返回验证码校验地址")
            headers = self._auth_headers()
            headers["security-code"] = code.strip()
            r = self.http.get(url, headers=headers, timeout=30)
            try:
                data = plistlib.loads(r.content)
            except Exception:  # noqa: BLE001
                return LoginState(message=f"验证码校验返回了无法解析的内容（HTTP {r.status_code}）")
            ec = (data.get("ec") or 0)
            if ec != 0:
                return LoginState(message=_MESSAGES.get(int(ec), data.get("em") or f"验证码校验失败（{ec}）"))
        else:
            r = self.http.post(
                "https://gsa.apple.com/auth/verify/phone/securitycode",
                json={"securityCode": {"code": code.strip()}, "phoneNumber": {"id": 1}, "mode": "sms"},
                headers=self._auth_headers(),
                timeout=30,
            )
            if r.status_code != 200:
                return LoginState(message=f"验证码不正确或已过期（HTTP {r.status_code}）")

        # 2FA 只是把 session 升级，真正拿 token 还得再登一次
        self._2fa_mode = ""
        return self.begin()

    # ---- 内部实现 -------------------------------------------------------

    def _begin(self) -> LoginState:
        if not self.urls:
            self._load_url_bag()

        srp = AppleSrp()
        self._srp = srp

        init = {
            "Header": {"Version": "1.0.1"},
            "Request": {
                "A2k": srp.A,
                # cpd 由 _post_plist 统一注入，保证与 HTTP 头同源
                "o": "init",
                "ps": ["s2k", "s2k_fo"],
                "u": self.apple_id,
            },
        }
        resp1 = self._post_plist(self.urls["gsService"], init)
        r1 = resp1.get("Response", {})
        self._raise_if_error(r1.get("Status"))

        iterations = int(r1.get("i") or 0)
        salt = r1.get("s") or b""
        protocol = r1.get("sp") or "s2k"
        cookie = r1.get("c") or ""
        self._cookie = cookie
        server_b = r1.get("B") or b""
        if not iterations or not salt or not server_b:
            raise LoginError(0, "Apple 的登录响应缺少 SRP 参数（可能被风控拦了）")

        m1 = srp.compute_m1(self.apple_id, self.password, server_b, salt, iterations, protocol == "s2k_fo")

        complete = {
            "Header": {"Version": "1.0.1"},
            "Request": {
                "M1": m1,
                "c": cookie,
                # cpd 由 _post_plist 统一注入，保证与 HTTP 头同源
                "o": "complete",
                "u": self.apple_id,
            },
        }
        resp2 = self._post_plist(self.urls["gsService"], complete)
        r2 = resp2.get("Response", {})
        status = r2.get("Status") or {}
        self._raise_if_error(status)

        m2 = r2.get("M2") or b""
        if m2 and not srp.verify_m2(m2):
            raise LoginError(0, "SRP 协商失败（服务器签名对不上）")

        spd = r2.get("spd") or b""
        if not spd:
            raise LoginError(0, "Apple 没有返回加密数据（spd 为空）")

        server_data = self._parse_spd(spd)
        self._save_spd(server_data)
        idms_token = str(server_data.get("GsIdmsToken") or "")
        # 老号返回 adsid，个别响应只给 DsPrsId（数值型账号 id），两个都认
        adsid = str(server_data.get("adsid") or server_data.get("DsPrsId") or "")
        if not adsid:
            raise LoginError(0, "Apple 没有返回 adsid")

        hsc = int(status.get("hsc") or 0)
        if hsc == 409:
            self._2fa_mode = str(status.get("au") or "trustedDeviceSecondaryAuth")
            self._identity_token = base64.b64encode(f"{adsid}:{idms_token}".encode()).decode()
            self._pending = (adsid, idms_token, server_data)
            return LoginState(need_2fa=True, message="需要两步验证")

        if hsc in (433, 434, 435):
            raise LoginError(0, f"Apple 要求重置 anisette 数据（hsc={hsc}），换一个 anisette 服务再试")

        return self._finish(adsid, idms_token, server_data)

    def _finish(self, adsid: str, idms_token: str, server_data: dict) -> LoginState:
        # spd 的 t 字典里有时直接带着 com.apple.gs.xcode.auth，先看一眼 ——
        # 万一 apptokens 这一步失败，也不至于白跑一趟。
        preseed = AppleAuth._find_app_token(server_data, APP_ID)

        session_key = server_data.get("sk") or b""
        c = server_data.get("c") or getattr(self, "_cookie", b"")
        if not session_key or not c:
            if preseed:
                return self._session_state(adsid, preseed)
            raise LoginError(0, "Apple 没有返回会话密钥，无法申请 apptoken")

        checksum = hmac.new(session_key, digestmod=hashlib.sha256)
        checksum.update(b"apptokens")
        checksum.update(adsid.encode())
        checksum.update(APP_ID.encode())

        req = {
            "Header": {"Version": "1.0.1"},
            "Request": {
                "u": adsid,
                "app": [APP_ID],
                "c": c,
                "t": idms_token,
                "checksum": checksum.digest(),
                # cpd 由 _post_plist 统一注入，保证与 HTTP 头同源
                "o": "apptokens",
            },
        }

        try:
            resp = self._post_plist(self.urls["gsService"], req)
            r = resp.get("Response", {})
            self._raise_if_error(r.get("Status"))

            et = r.get("et") or b""
            if len(et) < 20 or et[:3] != b"XYZ":
                raise LoginError(0, f"Apple 返回的加密 token 格式不认识（{len(et)}B，开头 {et[:8]!r}）")

            plain = self._decrypt_gcm(session_key, et)
            token_tree = self._parse_plist(plain, "et")
            token = AppleAuth._find_app_token(token_tree, APP_ID)
            if not token:
                raise LoginError(0, f"Apple 返回的 token 结构里找不到 {APP_ID}")
        except LoginError as exc:
            # Apple 明确报错（ec≠0）就老实上报；只有"解析不了"时才用 spd 里现成的兜底
            if exc.code or not preseed:
                raise
            print(f"      [提示] apptokens 这一步失败（{exc}），改用 spd 里自带的 token")
            token = preseed

        return self._session_state(adsid, token)

    def _session_state(self, adsid: str, token: str) -> LoginState:
        session = Session(
            apple_id=self.apple_id,
            adsid=adsid,
            token=str(token),
            urls=self.urls,
            device_id=self._device_id,
        )
        AppleAuth._save_session(session)
        return LoginState(ok=True, session=session)

    @staticmethod
    def _jsonable(obj, depth: int = 0):
        """把 spd 里的 bytes/datetime 转成能写 JSON 的形态。"""
        if depth > 8:
            return str(obj)
        if isinstance(obj, bytes):
            return {"__b64__": base64.b64encode(obj).decode("ascii")}
        if isinstance(obj, dict):
            return {str(k): AppleAuth._jsonable(v, depth + 1) for k, v in obj.items()}
        if isinstance(obj, (list, tuple)):
            return [AppleAuth._jsonable(v, depth + 1) for v in obj]
        if isinstance(obj, (str, int, float, bool)) or obj is None:
            return obj
        return str(obj)

    def _save_spd(self, server_data: dict) -> None:
        """spd 一解开就落盘 —— 这是最值钱的一份数据，后面哪一步崩了都不用重登。"""
        self.spd_dump_path: Path | None = None
        try:
            path = _LOCK_DIR / f"spd-{_account_key(self.apple_id)}.json"
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_text(
                json.dumps(AppleAuth._jsonable(server_data), ensure_ascii=False, indent=2),
                encoding="utf-8",
            )
            self.spd_dump_path = path
        except Exception:  # noqa: BLE001
            pass

    @staticmethod
    def _save_session(session: "Session") -> None:
        """把登录结果落盘，后续调试不用再登一次。"""
        try:
            path = _LOCK_DIR / f"session-{_account_key(session.apple_id)}.json"
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_text(
                json.dumps(
                    {
                        "apple_id": session.apple_id,
                        "adsid": session.adsid,
                        "token": session.token,
                        "device_id": session.device_id,
                        "saved_at": time.strftime("%Y-%m-%d %H:%M:%S"),
                    },
                    ensure_ascii=False,
                    indent=2,
                ),
                encoding="utf-8",
            )
        except Exception:  # noqa: BLE001
            pass

    def _identity(self) -> tuple[str, str]:
        """返回 (client_info, user_agent)。必须与 anisette 数据同源。"""
        if not self._ci:
            self._ci, self._ua = self.anisette.client_info()
        return self._ci, self._ua

    def _base_headers(self) -> dict:
        ci, ua = self._identity()
        return {
            "Content-Type": "text/x-xml-plist",
            "Accept": "text/x-xml-plist",
            "User-Agent": ua,
            "X-Mme-Client-Info": ci,
            # 必须显式关连接：Apple 边缘节点对「在已复用的 keep-alive 连接上
            # 发起的 GSA POST」直接回 503（Akamai 的 Service Temporarily Unavailable）。
            # 实测背靠背对照：复用连接 = 503，新连接 = 200，与账号和身份无关。
            "Connection": "close",
        }

    def _load_url_bag(self) -> None:
        r = self.http.get(GSA_LOOKUP, headers=self._base_headers(), timeout=30)
        if r.status_code != 200:
            raise LoginError(0, f"获取 Apple 登录端点失败（HTTP {r.status_code}）")
        bag = plistlib.loads(r.content)
        urls = bag.get("urls") or {}
        if "gsService" not in urls:
            raise LoginError(0, "Apple 的 URL bag 里没有 gsService")
        self.urls = {k: v for k, v in urls.items() if isinstance(v, str)}

    def _snapshot(self) -> dict:
        """取一套 anisette 身份，按请求粒度复用（20 秒内不重复取）。

        Apple 要求同一个请求里 HTTP 头的 X-Apple-I-MD 与 cpd 中的完全一致。
        原来每个请求会 spawn 两次 Anisette.exe（一次给头、一次给 cpd），
        既可能拿到不同 OTP，又平白多出一倍的本地设备身份调用。
        """
        now = time.time()
        if self._snap and (now - self._snap_at) < 20:
            return self._snap
        data = self.anisette.fetch()
        if not self._stable:
            self._device_id = _pinned_device_id(
                data.get("X-Mme-Device-Id") or data.get("X-Apple-I-MD-LU") or ""
            )
            self._stable = {
                k: v for k, v in data.items() if k not in ("X-Apple-I-MD", "X-Apple-I-Client-Time")
            }
            self._stable["X-Mme-Device-Id"] = self._device_id
        merged = dict(self._stable)
        merged["X-Apple-I-MD"] = data["X-Apple-I-MD"]
        merged["X-Apple-I-Client-Time"] = data.get("X-Apple-I-Client-Time") or _now()
        self._snap = merged
        self._snap_at = now
        return merged

    def _anisette_headers(self) -> dict:
        return self._snapshot()

    def _cpd(self, a: dict | None = None) -> dict:
        """clientProvidedData：Apple 用来判断「这台设备可不可信」的一组字段。"""
        a = a or self._snapshot()
        return {
            "X-Apple-I-Client-Time": a.get("X-Apple-I-Client-Time") or _now(),
            "X-Apple-I-MD": a["X-Apple-I-MD"],
            "X-Apple-I-MD-LU": a.get("X-Apple-I-MD-LU") or self._device_id,
            "X-Apple-I-MD-M": a["X-Apple-I-MD-M"],
            "X-Apple-I-MD-RINFO": a.get("X-Apple-I-MD-RINFO") or "17106176",
            "X-Apple-I-SRL-NO": a.get("X-Apple-I-SRL-NO") or "0",
            "X-Apple-I-TimeZone": a.get("X-Apple-I-TimeZone") or "UTC",
            "X-Apple-Locale": a.get("X-Apple-Locale") or "en_US",
            "X-Mme-Device-Id": a.get("X-Mme-Device-Id") or self._device_id,
            "bootstrap": True,
            "icscrec": True,
            "loc": a.get("X-Apple-Locale") or "en_US",
            "pbe": False,
            "prkgen": True,
            "svct": "iCloud",
        }

    def _auth_headers(self) -> dict:
        """2FA 阶段的头：基础身份 + anisette 头 + 身份 token。"""
        a = self._anisette_headers()
        h = {
            **self._base_headers(),
            "X-Apple-I-Client-Time": a.get("X-Apple-I-Client-Time") or _now(),
            "X-Apple-I-MD": a["X-Apple-I-MD"],
            "X-Apple-I-MD-M": a["X-Apple-I-MD-M"],
            "X-Apple-I-MD-LU": a.get("X-Apple-I-MD-LU") or self._device_id,
            "X-Apple-I-MD-RINFO": a.get("X-Apple-I-MD-RINFO") or "17106176",
            "X-Apple-I-SRL-NO": a.get("X-Apple-I-SRL-NO") or "0",
            "X-Apple-I-TimeZone": a.get("X-Apple-I-TimeZone") or "UTC",
            "X-Apple-Locale": a.get("X-Apple-Locale") or "en_US",
            "X-Mme-Device-Id": a.get("X-Mme-Device-Id") or self._device_id,
            "X-Apple-Identity-Token": self._identity_token,
        }
        return h

    def _post_plist(self, url: str, payload: dict) -> dict:
        a = self._snapshot()
        headers = {
            **self._base_headers(),
            "X-Apple-I-Client-Time": a.get("X-Apple-I-Client-Time") or _now(),
            "X-Apple-I-MD": a["X-Apple-I-MD"],
            "X-Apple-I-MD-M": a["X-Apple-I-MD-M"],
            "X-Apple-I-MD-LU": a.get("X-Apple-I-MD-LU") or self._device_id,
            "X-Apple-I-MD-RINFO": a.get("X-Apple-I-MD-RINFO") or "17106176",
            "X-Apple-I-SRL-NO": a.get("X-Apple-I-SRL-NO") or "0",
            "X-Apple-I-TimeZone": a.get("X-Apple-I-TimeZone") or "UTC",
            "X-Apple-Locale": a.get("X-Apple-Locale") or "en_US",
            "X-Mme-Device-Id": a.get("X-Mme-Device-Id") or self._device_id,
        }
        if not url:
            raise LoginError(0, "Apple 没有返回登录地址")
        # cpd 必须和 HTTP 头来自同一份 anisette 快照，否则 Apple 会当成伪造请求
        req_body = payload.get("Request")
        if isinstance(req_body, dict):
            req_body["cpd"] = self._cpd(a)
        body = plistlib.dumps(payload, fmt=plistlib.FMT_XML)
        r = self.http.post(url, data=body, headers=headers, timeout=30)
        if r.status_code >= 500:
            snippet = r.text[:180].replace("\n", " ").strip()
            raise LoginError(
                0,
                f"Apple 返回 HTTP {r.status_code}（短时限流，等几分钟再试）：{snippet}",
                retryable=True,
            )
        try:
            return self._parse_plist(r.content, "gsa-response")
        except LoginError:
            raise  # 保留带转储路径的详细诊断
        except Exception as exc:  # noqa: BLE001
            snippet = r.text[:200].replace("\n", " ")
            raise LoginError(0, f"Apple 返回了无法解析的内容（HTTP {r.status_code}）：{snippet}") from exc

    def _decrypt_spd(self, spd: bytes) -> bytes:
        """AES-256-CBC 解密 spd，返回**未去填充**的明文。"""
        from cryptography.hazmat.primitives.ciphers import Cipher, algorithms, modes

        if len(spd) % 16:
            raise LoginError(0, f"spd 长度不是 16 的整数倍（{len(spd)}B），Apple 响应异常")
        key = hmac.new(self._srp.K, b"extra data key:", hashlib.sha256).digest()
        iv = hmac.new(self._srp.K, b"extra data iv:", hashlib.sha256).digest()[:16]
        dec = Cipher(algorithms.AES(key), modes.CBC(iv)).decryptor()
        return dec.update(spd) + dec.finalize()

    @staticmethod
    def _strip_pkcs7(plain: bytes) -> bytes:
        """去掉 AES-CBC 的 PKCS#7 填充。"""
        if plain:
            pad = plain[-1]
            if 1 <= pad <= 16 and len(plain) >= pad and plain.endswith(bytes([pad]) * pad):
                return plain[:-pad]
        return plain

    @staticmethod
    def _plist_candidates(plain: bytes) -> list[bytes]:
        """把 spd 明文整理成 plistlib 能吃的形态。

        Apple 的 spd 明文经常是**不带信封的裸 XML 片段**（直接从 <dict> 开始，
        没有 <?xml?> / <!DOCTYPE> / <plist>），plistlib.loads 靠头 5 个字节
        自动识别格式，认不出就抛 InvalidFileException —— 这时解密其实是对的，
        错的只是"外壳"。所以这里补壳、砍掉尾部多余字节，逐个试。
        """
        out: list[bytes] = []
        seen: set[bytes] = set()

        def add(blob: bytes | None) -> None:
            if not blob:
                return
            blob = blob.lstrip(b"\x00 \t\r\n")
            if blob and blob not in seen:
                seen.add(blob)
                out.append(blob)

        for raw in (AppleAuth._strip_pkcs7(plain), plain):
            raw = raw.lstrip(b"\x00 \t\r\n")
            add(raw)
            # 砍掉 XML 之前的杂字节
            i = raw.find(b"<")
            if i > 0:
                raw = raw[i:]
                add(raw)

            if raw.startswith(b"<?xml") or raw.startswith(b"<plist"):
                # 砍掉 </plist> 之后的垃圾字节
                j = raw.rfind(b"</plist>")
                if j >= 0:
                    add(raw[: j + len(b"</plist>")])
                continue

            if raw.startswith(b"bplist"):
                # 二进制 plist 的尾巴是定长 trailer，可以算出真实长度
                add(AppleAuth._trim_bplist(raw))
                continue

            if raw.startswith(b"<dict") or raw.startswith(b"<array"):
                tag = b"</dict>" if raw.startswith(b"<dict") else b"</array>"
                end = raw.rfind(tag)
                frag = raw[: end + len(tag)] if end >= 0 else raw
                add(
                    b'<?xml version="1.0" encoding="UTF-8"?>\n'
                    b'<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" '
                    b'"http://www.apple.com/DTDs/PropertyList-1.0.dtd">\n'
                    b'<plist version="1.0">' + frag + b"</plist>"
                )
        return out

    @staticmethod
    def _find_app_token(tree: dict, app_id: str) -> str:
        """从 et 明文里取指定 appId 的 token。

        标准结构是 { t: { appId: { token } } }；Apple 偶尔多包一层，
        所以再按层递归兜一遍。
        """

        def walk(node, depth: int = 0) -> str:
            if depth > 4 or not isinstance(node, (dict, list)):
                return ""
            if isinstance(node, dict):
                table = node.get("t")
                if isinstance(table, dict):
                    entry = table.get(app_id)
                    if isinstance(entry, dict):
                        tok = entry.get("token")
                        if isinstance(tok, str) and tok:
                            return tok
                children = node.values()
            else:
                children = node
            for child in children:
                got = walk(child, depth + 1)
                if got:
                    return got
            return ""

        return walk(tree)

    @staticmethod
    def _trim_bplist(blob: bytes) -> bytes:
        """按尾部 trailer 算出二进制 plist 的真实长度，砍掉多余的尾巴。"""
        for extra in range(0, 33):
            end = len(blob) - extra
            if end < 40:
                break
            tr = blob[end - 32 : end]
            offset_size = tr[6]
            obj_count = int.from_bytes(tr[8:16], "big")
            table_off = int.from_bytes(tr[24:32], "big")
            if offset_size not in (1, 2, 4, 8):
                continue
            if table_off + obj_count * offset_size + 32 == end:
                return blob[:end]
        return blob

    def _parse_spd(self, spd: bytes) -> dict:
        return self._parse_plist(self._decrypt_spd(spd), "spd")

    @staticmethod
    def _parse_plist(plain: bytes, what: str = "spd") -> dict:
        """把 Apple 返回的 plist 明文解析成 dict。

        Apple 的 spd / et 明文经常**不带 <?xml / <!DOCTYPE / <plist> 信封**，
        直接从 <dict> 开始。plistlib 靠头 5 个字节自动识别格式，认不出就抛
        InvalidFileException —— 这时解密其实是对的，错的只是"外壳"。
        """
        tried: list[bytes] = []
        for blob in AppleAuth._plist_candidates(plain):
            tried.append(blob[:24])
            try:
                data = plistlib.loads(blob)
            except Exception:  # noqa: BLE001
                continue
            if isinstance(data, dict):
                return data

        # 全部失败：把原始明文落盘，方便离线分析（不要再消耗账号重试）
        dump = None
        try:
            dump_dir = Path(os.environ.get("LOCALAPPDATA") or os.path.expanduser("~")) / "iMagSign"
            dump_dir.mkdir(parents=True, exist_ok=True)
            dump = dump_dir / f"{what}-fail-{int(time.time())}.bin"
            dump.write_bytes(AppleAuth._strip_pkcs7(plain))
        except Exception:  # noqa: BLE001
            pass

        head = AppleAuth._strip_pkcs7(plain)[:48]
        raise LoginError(
            0,
            f"{what} 解密结果不是 plist（明文 {len(plain)}B，开头 {head!r}，"
            f"已尝试 {len(tried)} 种外壳）" + (f"，原文已存 {dump}" if dump else ""),
        )

    @staticmethod
    def _decrypt_gcm(key: bytes, et: bytes) -> bytes:
        from cryptography.hazmat.primitives.ciphers import Cipher, algorithms, modes

        # et = "XYZ"(3B, AAD) || iv(16B) || 密文 || tag(16B)
        aad, iv, body = et[:3], et[3:19], et[19:]
        if len(body) < 16:
            raise LoginError(0, "Apple 返回的加密 token 太短")
        ct, tag = body[:-16], body[-16:]
        d = Cipher(algorithms.AES(key), modes.GCM(iv, tag)).decryptor()
        d.authenticate_additional_data(aad)
        return d.update(ct) + d.finalize()

    def _raise_if_error(self, status) -> None:
        if not status:
            return
        try:
            ec = int(status.get("ec") or 0)
        except (TypeError, ValueError):
            ec = 0
        if ec:
            if ec == ERR_LOCKED:
                note_lockout(getattr(self, "apple_id", ""))
            raise LoginError(ec, str(status.get("em") or ""))
