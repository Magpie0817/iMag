"""开发者门户调用：把已登录的会话换成「证书 + AppID + 描述文件」。

这一步是自签的最后一环。前面 `local_login.py` 解决「我是谁」（adsid + Xcode apptoken），
这一步解决「Apple 给我签什么」（开发者证书、AppID、绑了这台设备的描述文件），
拿到 p12 + mobileprovision 之后交给 iMag 的签名内核（Services/Signing/IpaSigner）。

前置：先跑 `local_login.py <apple_id>` 生成会话
（`%LOCALAPPDATA%\\iMagSign\\session-<账号哈希>.json`）。本脚本**不碰密码**。

用法：
    python developer.py <apple_id> --teams
    python developer.py <apple_id> --probe
    python developer.py <apple_id> --provision --udid <UDID> --bundle-id com.demo.app --name Demo
        可选：--out <目录>  --team <teamId>  --insecure  --no-chain

协议要点（都是对着 Apple 的 Xcode 客户端行为来的）：
  · 基址 https://developerservices2.apple.com/services/QH65B2/{tag}{action}.action?clientId=XABBG36SBA
  · 身份只认两个头：X-Apple-I-Identity-Id(adsid) + X-Apple-GS-Token(xcode apptoken)
  · 请求体是 XML plist，响应也是 XML plist；错误看 resultCode / resultString / userString
  · listTeams 不带 tag，其余都带 ios/

为什么先做成脚本而不是直接写进 C#：
  Apple 这几个接口的字段名换过几轮（certRequest / certificate / encodedProfile…），
  登录会话也只有真账号能拿到。先用脚本把真实响应抓下来（`raw/` 目录），
  字段确定后再照着搬到 Services/Signing/，免得在 C# 里反复猜。
"""

from __future__ import annotations

import argparse
import datetime as _dt
import json
import os
import plistlib
import socket
import sys
import uuid
from pathlib import Path

import requests

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))

SERVICES = "https://developerservices2.apple.com/services/QH65B2/"
CLIENT_ID = "XABBG36SBA"
LOCK_DIR = Path(os.environ.get("LOCALAPPDATA") or os.path.expanduser("~")) / "iMagSign"

# 证书链：不装中间证书的话，Windows 侧校验 CMS 会缺一环，装到设备上也可能被判无效。
WWDR_G3 = "https://www.apple.com/certificateauthority/AppleWWDRCAG3.cer"


class PortalError(RuntimeError):
    """带 Apple 原始错误码的失败。resultCode 为 0 表示是本地问题。"""

    def __init__(self, message: str, code: int = 0, raw: dict | None = None) -> None:
        super().__init__(message)
        self.code = code
        self.raw = raw or {}


def _account_key(account: str) -> str:
    import hashlib

    return hashlib.sha256((account or "").strip().lower().encode("utf-8")).hexdigest()[:12]


def load_session(apple_id: str) -> dict:
    path = LOCK_DIR / f"session-{_account_key(apple_id)}.json"
    if not path.is_file():
        raise SystemExit(f"没有找到登录会话：{path}\n先跑：python local_login.py {apple_id}")
    data = json.loads(path.read_text("utf-8"))
    for key in ("adsid", "token"):
        if not data.get(key):
            raise SystemExit(f"会话文件缺少 {key}，重新登录一次：python local_login.py {apple_id}")
    return data


class DeveloperPortal:
    """一个已登录会话能做的事。所有请求都单独建连接（Apple 边缘节点对复用连接会拦）。"""

    def __init__(self, adsid: str, token: str, out_dir: Path, insecure: bool = False) -> None:
        self.adsid = adsid
        self.token = token
        self.out = out_dir
        self.raw_dir = out_dir / "raw"
        self.raw_dir.mkdir(parents=True, exist_ok=True)
        self.http = requests.Session()
        if insecure:
            # 本机有 MITM 代理时（系统代理回 502、直连证书被替换）只能放行校验，
            # 仅用于本地调试，正常路径永远走系统 CA。
            self.http.trust_env = False
            self.http.verify = False
        self._seen: list[str] = []

    # ---- 传输 ----------------------------------------------------------

    def _headers(self) -> dict:
        return {
            "Content-Type": "text/x-xml-plist",
            "Accept": "text/x-xml-plist",
            "User-Agent": "Xcode 14.2 (14C18)",
            "X-Xcode-Version": "14.2 (14C18)",
            "Accept-Language": "en-us",
            "X-Apple-I-Identity-Id": self.adsid,
            "X-Apple-GS-Token": self.token,
            # 与 GSA 一致：复用 keep-alive 连接会被 Akamai 直接 503
            "Connection": "close",
        }

    def post(self, action: str, params: dict, tag: str = "ios/") -> dict:
        url = f"{SERVICES}{tag}{action}.action?clientId={CLIENT_ID}"
        body = plistlib.dumps(params, fmt=plistlib.FMT_XML)
        r = self.http.post(url, data=body, headers=self._headers(), timeout=45)

        self._dump(action, r.content if isinstance(r.content, bytes) else r.text.encode())

        if r.status_code >= 500:
            snippet = r.text[:200].replace("\n", " ").strip()
            raise PortalError(f"Apple 返回 HTTP {r.status_code}：{snippet}", r.status_code)
        if r.status_code != 200:
            snippet = r.text[:300].replace("\n", " ").strip()
            raise PortalError(f"Apple 返回 HTTP {r.status_code}：{snippet}", r.status_code)

        try:
            data = plistlib.loads(r.content)
        except Exception as exc:  # noqa: BLE001
            raise PortalError(f"响应不是合法 plist（{exc}）：{r.text[:200]}") from exc

        code = int(data.get("resultCode") or 0)
        if code != 0:
            reason = data.get("userString") or data.get("resultString") or f"resultCode={code}"
            raise PortalError(str(reason), code, data)
        return data

    def _dump(self, action: str, payload: bytes) -> None:
        """原始响应落盘：字段名不对时直接看这个，别猜。"""
        name = action.replace("/", "_")
        try:
            (self.raw_dir / f"{name}.plist").write_bytes(payload)
        except Exception:  # noqa: BLE001
            pass
        self._seen.append(name)

    # ---- 接口 ----------------------------------------------------------

    def list_teams(self) -> list[dict]:
        data = self.post("listTeams", {}, tag="")
        teams = data.get("teams") or data.get("Teams") or []
        return [t for t in teams if isinstance(t, dict)]

    def list_devices(self, team_id: str) -> list[dict]:
        data = self.post("listDevices", {"teamId": team_id})
        return [d for d in (data.get("devices") or []) if isinstance(d, dict)]

    def add_device(self, team_id: str, udid: str, name: str) -> str:
        data = self.post("addDevice", {"teamId": team_id, "deviceNumber": udid, "name": name})
        device_id = data.get("deviceId") or (data.get("device") or {}).get("deviceId")
        if not device_id:
            raise PortalError("addDevice 没返回 deviceId", 0, data)
        return str(device_id)

    def fetch_certificates(self, team_id: str) -> list[dict]:
        data = self.post("fetchCertificates", {"teamId": team_id})
        return [c for c in (data.get("certificates") or []) if isinstance(c, dict)]

    def submit_csr(self, team_id: str, csr_b64: str, machine_name: str) -> dict:
        """提交 CSR，换回开发者证书。返回 {certificateId, certificate(base64 DER), expirationDate}。"""
        data = self.post("submitDevelopmentCSR", {
            "teamId": team_id,
            "csrContent": csr_b64,
            "machineId": str(uuid.uuid4()).upper(),
            "machineName": machine_name,
        })

        # 字段名在不同版本里出现过三种形态，按可能性依次取
        req = data.get("certRequest") or {}
        if not req and isinstance(data.get("certRequests"), list) and data["certRequests"]:
            req = data["certRequests"][0]
        if not req:
            raise PortalError("submitDevelopmentCSR 没返回 certRequest", 0, data)

        cert = req.get("certificate")
        if isinstance(cert, dict):          # {"certificate": {"certificate": "base64"}}
            cert = cert.get("certificate")
        if not cert:
            raise PortalError("certRequest 里没有 certificate", 0, req)

        return {
            "certificateId": req.get("certificateId") or req.get("certificateID") or "",
            "certificate": cert if isinstance(cert, str) else str(cert),
            "expirationDate": req.get("expirationDate") or req.get("expiration_date") or "",
        }

    def list_app_ids(self, team_id: str) -> list[dict]:
        data = self.post("listAppIds", {"teamId": team_id})
        return [a for a in (data.get("appIds") or []) if isinstance(a, dict)]

    def add_app_id(self, team_id: str, identifier: str, name: str) -> str:
        data = self.post("addAppId", {
            "teamId": team_id,
            "identifier": identifier,
            "name": name,
            # 免费账号不给推送；features 留空 = 不要额外能力，能过就过
            "enablePush": False,
            "enablePushForAllAppIds": False,
            "features": {},
        })
        app_id = data.get("appIdId") or (data.get("appId") or {}).get("appIdId")
        if not app_id:
            raise PortalError("addAppId 没返回 appIdId", 0, data)
        return str(app_id)

    def download_profile(self, team_id: str, app_id_id: str) -> bytes:
        data = self.post("downloadTeamProvisioningProfile", {
            "teamId": team_id,
            "appIdId": app_id_id,
            "sub": False,
        })
        encoded = data.get("encodedProfile")
        if isinstance(encoded, dict):
            encoded = encoded.get("encodedProfile") or encoded.get("data")
        if not encoded:
            raise PortalError("downloadTeamProvisioningProfile 没返回 encodedProfile", 0, data)
        import base64

        return base64.b64decode(encoded if isinstance(encoded, str) else str(encoded))


# ---- 证书 / 密钥 -------------------------------------------------------

def build_csr(machine_name: str, team_id: str, team_name: str):
    """生成 P-256 密钥 + PKCS#10 CSR（DER，base64）。返回 (key, csr_b64)。"""
    from cryptography import x509
    from cryptography.hazmat.primitives import hashes, serialization
    from cryptography.hazmat.primitives.asymmetric import ec
    from cryptography.x509.oid import NameOID

    key = ec.generate_private_key(ec.SECP256R1())

    attrs = [x509.NameAttribute(NameOID.COMMON_NAME, machine_name)]
    if team_id:
        attrs.append(x509.NameAttribute(NameOID.ORGANIZATIONAL_UNIT_NAME, team_id))
    if team_name:
        attrs.append(x509.NameAttribute(NameOID.ORGANIZATION_NAME, team_name))
    attrs.append(x509.NameAttribute(NameOID.COUNTRY_NAME, "US"))

    csr = (
        x509.CertificateSigningRequestBuilder()
        .subject_name(x509.Name(attrs))
        .sign(key, hashes.SHA256())
    )
    der = csr.public_bytes(serialization.Encoding.DER)
    import base64

    return key, base64.b64encode(der).decode("ascii")


def fetch_wwdr_chain(insecure: bool) -> list:
    """取 Apple WWDR G3 中间证书；拿不到就算了（签名不看它，但装到设备上用它更稳）。"""
    try:
        r = requests.get(WWDR_G3, timeout=20, verify=not insecure,
                         proxies={} if insecure else None)
        if r.status_code != 200 or not r.content:
            return []
        from cryptography import x509

        return [x509.load_der_x509_certificate(r.content)]
    except Exception as exc:  # noqa: BLE001
        print(f"  [提示] 取 WWDR 中间证书失败（忽略）：{exc}")
        return []


def write_p12(key, cert_der_b64: str, chain: list, out: Path, password: str) -> Path:
    import base64

    from cryptography import x509
    from cryptography.hazmat.primitives.serialization import BestAvailableEncryption, pkcs12

    leaf = x509.load_der_x509_certificate(base64.b64decode(cert_der_b64))
    blob = pkcs12.serialize_key_and_certificates(
        name=b"iMag Apple ID",
        key=key,
        cert=leaf,
        cas=chain or None,
        encryption_algorithm=BestAvailableEncryption(password.encode()),
    )
    path = out / "appleid.p12"
    path.write_bytes(blob)
    return path


def new_password(n: int = 20) -> str:
    import secrets
    import string

    alphabet = string.ascii_letters + string.digits
    return "".join(secrets.choice(alphabet) for _ in range(n))


# ---- 流程 --------------------------------------------------------------

def pick_team(teams: list[dict], wanted: str = "") -> dict:
    if not teams:
        raise SystemExit("这个 Apple ID 没有任何开发者团队（需要先在 Xcode 或开发者网站同意协议）")

    if wanted:
        for t in teams:
            if str(t.get("teamId")) == wanted:
                return t
        raise SystemExit(f"找不到团队 {wanted}，可选：{', '.join(str(t.get('teamId')) for t in teams)}")

    # 免费账号通常只有一个个人团队
    return teams[0]


def ensure_device(portal: DeveloperPortal, team_id: str, udid: str, name: str) -> str:
    for d in portal.list_devices(team_id):
        if str(d.get("deviceNumber", "")).upper() == udid.upper():
            print(f"  设备已注册：{d.get('name')}（{d.get('deviceId')}）")
            return str(d.get("deviceId") or "")
    print(f"  注册设备 {udid} …")
    device_id = portal.add_device(team_id, udid, name)
    print(f"  已注册，deviceId={device_id}")
    return device_id


def ensure_app_id(portal: DeveloperPortal, team_id: str, bundle_id: str, app_name: str) -> str:
    for a in portal.list_app_ids(team_id):
        if str(a.get("identifier", "")).lower() == bundle_id.lower():
            print(f"  AppID 已存在：{a.get('name')}（{a.get('appIdId')}）")
            return str(a.get("appIdId") or "")
    print(f"  创建 AppID {bundle_id} …")
    app_id = portal.add_app_id(team_id, bundle_id, app_name)
    print(f"  已创建，appIdId={app_id}")
    return app_id


def selftest() -> int:
    """不碰账号的自检：CSR 能不能生成并验签、p12 能不能回读、错误码解析对不对。

    Apple 那几个接口只有真账号能调，所以把「本地能验的部分」全部在这里验掉，
    真跑的时候一旦失败，就能确定问题在协议字段而不是本地密码学。
    """
    import base64
    import tempfile

    from cryptography import x509
    from cryptography.hazmat.primitives.serialization import pkcs12

    print("1) CSR")
    key, csr_b64 = build_csr("iMag-Selftest", "ABCDE12345", "iMag Team")
    der = base64.b64decode(csr_b64)
    csr = x509.load_der_x509_csr(der)
    assert csr.is_signature_valid, "CSR 自签验签失败"
    cn = csr.subject.get_attributes_for_oid(x509.oid.NameOID.COMMON_NAME)[0].value
    print(f"   DER {len(der)} 字节，subject CN={cn}，验签通过")

    print("2) p12（用自签证书模拟 Apple 发回来的那张）")
    import datetime

    from cryptography.hazmat.primitives import hashes
    now = datetime.datetime.now(datetime.timezone.utc)
    leaf = (
        x509.CertificateBuilder()
        .subject_name(csr.subject)
        .issuer_name(csr.subject)
        .public_key(key.public_key())
        .serial_number(x509.random_serial_number())
        .not_valid_before(now)
        .not_valid_after(now + datetime.timedelta(days=7))
        .sign(key, hashes.SHA256())
    )
    leaf_b64 = base64.b64encode(leaf.public_bytes(__import__("cryptography").hazmat.primitives.serialization.Encoding.DER)).decode()

    pw = new_password()
    with tempfile.TemporaryDirectory() as tmp:
        path = write_p12(key, leaf_b64, [], Path(tmp), pw)
        blob = path.read_bytes()
        k, c, cas = pkcs12.load_key_and_certificates(blob, pw.encode())
        assert c is not None and k is not None, "p12 回读失败"
        print(f"   {len(blob)} 字节，回读成功，主题 {c.subject.rfc4514_string()}")

    print("3) 请求体 / 错误码")
    body = plistlib.dumps({"teamId": "ABCDE12345", "clientId": CLIENT_ID}, fmt=plistlib.FMT_XML)
    assert plistlib.loads(body)["teamId"] == "ABCDE12345"
    fake = plistlib.dumps({"resultCode": 9601, "userString": "Your session has expired."},
                          fmt=plistlib.FMT_XML)
    parsed = plistlib.loads(fake)
    assert int(parsed["resultCode"]) == 9601 and parsed["userString"]
    print("   plist 往返正常，resultCode/userString 取得出来")

    print("\n自检通过（本地密码学与协议封装没问题，剩下的是真账号联调）")
    return 0


def main() -> int:
    ap = argparse.ArgumentParser(description="Apple 开发者门户：证书 + AppID + 描述文件")
    ap.add_argument("apple_id", nargs="?", default="", help="Apple ID（--selftest 时可省略）")
    ap.add_argument("--selftest", action="store_true", help="不碰账号的本地自检")
    ap.add_argument("--teams", action="store_true", help="只列团队")
    ap.add_argument("--probe", action="store_true", help="逐接口探测并落原始响应")
    ap.add_argument("--provision", action="store_true", help="完整流程：设备 → 证书 → AppID → 描述文件")
    ap.add_argument("--udid", default="", help="要注册的设备 UDID（provision 必填）")
    ap.add_argument("--bundle-id", default="", help="要签的 Bundle ID（provision 必填）")
    ap.add_argument("--name", default="iMag", help="App 名 / 设备名")
    ap.add_argument("--team", default="", help="指定 teamId（多团队时用）")
    ap.add_argument("--out", default="", help="输出目录（默认 ./out）")
    ap.add_argument("--insecure", action="store_true", help="本机有 MITM 代理时绕过证书校验")
    ap.add_argument("--no-chain", action="store_true", help="p12 里不带 WWDR 中间证书")
    args = ap.parse_args()

    if args.selftest:
        return selftest()

    if not args.apple_id:
        ap.print_help()
        return 2

    if not (args.teams or args.probe or args.provision):
        ap.print_help()
        return 2

    out = Path(args.out or "out").resolve()
    out.mkdir(parents=True, exist_ok=True)

    session = load_session(args.apple_id)
    print(f"会话：{session['apple_id']}（adsid {session['adsid'][:8]}…，token {len(session['token'])} 字）")
    portal = DeveloperPortal(session["adsid"], session["token"], out, args.insecure)

    try:
        teams = portal.list_teams()
    except PortalError as exc:
        print(f"列团队失败：{exc}（resultCode={exc.code}）")
        if exc.code in (9601, 9603):
            print("提示：这个错误通常是 apptoken 与身份不匹配 —— 登录时用的身份必须和这里的请求头同源。")
        return 1

    print(f"团队 {len(teams)} 个：")
    for t in teams:
        print(f"  · {t.get('teamId')}  {t.get('name')}  [{t.get('type')}/{t.get('status')}]")

    if args.teams:
        return 0

    team = pick_team(teams, args.team)
    team_id = str(team.get("teamId"))
    team_name = str(team.get("name") or "")

    if args.probe:
        print(f"探测团队 {team_id} 的接口：")
        for label, fn in (
            ("listDevices", lambda: portal.list_devices(team_id)),
            ("fetchCertificates", lambda: portal.fetch_certificates(team_id)),
            ("listAppIds", lambda: portal.list_app_ids(team_id)),
        ):
            try:
                items = fn()
                print(f"  {label}: {len(items)} 条")
                for it in items[:5]:
                    print(f"    {it}")
            except PortalError as exc:
                print(f"  {label}: 失败 {exc}（resultCode={exc.code}）")
        print(f"原始响应已写入 {portal.raw_dir}")
        return 0

    # ---- provision ----
    if not args.udid or not args.bundle_id:
        raise SystemExit("provision 需要 --udid 和 --bundle-id")

    udid = args.udid.strip()
    print(f"\n1/5 注册设备")
    ensure_device(portal, team_id, udid, socket.gethostname() or "Windows PC")

    print("2/5 申请开发者证书")
    machine_name = socket.gethostname() or "Windows PC"
    key, csr_b64 = build_csr(machine_name, team_id, team_name)
    cert = portal.submit_csr(team_id, csr_b64, machine_name)
    print(f"  certificateId={cert['certificateId']}  到期 {cert['expirationDate']}")

    print("3/5 准备 AppID")
    app_id_id = ensure_app_id(portal, team_id, args.bundle_id, args.name)

    print("4/5 下载描述文件")
    profile = portal.download_profile(team_id, app_id_id)
    prov_path = out / "appleid.mobileprovision"
    prov_path.write_bytes(profile)
    print(f"  已写入 {prov_path}（{len(profile)} 字节）")

    print("5/5 打包 p12")
    password = new_password()
    chain = [] if args.no_chain else fetch_wwdr_chain(args.insecure)
    p12_path = write_p12(key, cert["certificate"], chain, out, password)
    print(f"  已写入 {p12_path}（{p12_path.stat().st_size} 字节，链 {len(chain)} 环）")

    meta = {
        "apple_id": session["apple_id"],
        "team_id": team_id,
        "team_name": team_name,
        "certificate_id": cert["certificateId"],
        "cert_expires": cert["expirationDate"],
        "app_id_id": app_id_id,
        "bundle_id": args.bundle_id,
        "udid": udid,
        "p12_password": password,
        "made_at": _dt.datetime.now().strftime("%Y-%m-%d %H:%M:%S"),
    }
    (out / "meta.json").write_text(json.dumps(meta, ensure_ascii=False, indent=2), "utf-8")

    print(f"\n完成。把这三个文件交给签名页：")
    print(f"  {p12_path}")
    print(f"  {prov_path}")
    print(f"  密码：{password}（也存在 meta.json 里）")
    print(f"免费证书有效期 7 天，到期重新跑这一步即可（AppID / 设备不会重复创建）。")
    return 0


if __name__ == "__main__":
    sys.exit(main())
