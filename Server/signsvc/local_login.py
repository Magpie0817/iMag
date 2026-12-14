"""本机 ADI 完整登录：全程不经过任何服务器。

用法：
    python local_login.py s_z_z@126.com
    python local_login.py s_z_z@126.com "C:\\Program Files (x86)\\i4Tools7\\iCloudDll"
    python local_login.py s_z_z@126.com --new-device     # 换一个设备身份（撞到 -36607 时用）

密码用 getpass 输入，只在本进程内存里，不写文件、不发往除 Apple 以外的任何地址。

原理：Windows 版 Apple 官方运行时（CoreADI.dll）能为本机生成 ADI 设备身份，
再由 AOSKit.dll 出 anisette 头。这套是 Apple 自己发的运行时，2026-10 那轮
封杀针对的是开源 anisette 的伪造算法，不针对它（已实测 lookup 200 + init ec=0）。
"""

from __future__ import annotations

import getpass
import json
import os
import subprocess
import sys
import time

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))

from imag_sign.anisette import AnisetteError  # noqa: E402
from imag_sign.appleauth import AppleAuth, check_lockout, reset_device_id  # noqa: E402

DEFAULT_DIR = r"C:\Program Files (x86)\i4Tools7\iCloudDll"
CLIENT_INFO = "<PC> <Windows;6.2(0,0);9200> <com.apple.AuthKitWin/1 (com.apple.iCloud/7.17)>"
USER_AGENT = "com.apple.AuthKitWin/1 (com.apple.iCloud/7.17)"


class LocalAnisette:
    """把 Anisette.exe 包成 AppleAuth 期望的 anisette 服务接口。"""

    def __init__(self, dll_dir: str = DEFAULT_DIR) -> None:
        self.dir = dll_dir
        self.exe = os.path.join(dll_dir, "Anisette.exe")
        if not os.path.isfile(self.exe):
            raise SystemExit(f"找不到 {self.exe}")
        self._ci = ""
        self._ua = ""
        self._cache: dict = {}
        self._cache_at = 0.0

    def fetch(self) -> dict:
        """20 秒内复用同一次输出，避免一个登录里反复 spawn（Apple 侧会看成刷接口）。"""
        if self._cache and (time.time() - self._cache_at) < 20:
            return self._cache
        try:
            r = subprocess.run([self.exe], cwd=self.dir, capture_output=True, timeout=90)
        except Exception as exc:  # noqa: BLE001
            raise AnisetteError(f"调用 Anisette.exe 失败：{exc}") from exc

        txt = r.stdout.decode("utf-8", "ignore").strip()
        if not txt.startswith("{"):
            err = r.stderr.decode("utf-8", "ignore")[:300]
            raise AnisetteError(f"Anisette.exe 输出异常：{txt[:200]} {err}")
        self._cache = json.loads(txt)
        self._cache_at = time.time()
        return self._cache

    def client_info(self) -> tuple[str, str]:
        if not self._ci:
            a = self.fetch()
            self._ci = a.get("X-MMe-Client-Info") or CLIENT_INFO
            self._ua = USER_AGENT
        return self._ci, self._ua


def main() -> None:
    args = [a for a in sys.argv[1:] if not a.startswith("--")]
    force = "--force" in sys.argv
    new_device = "--new-device" in sys.argv
    if not args:
        print(__doc__)
        raise SystemExit(2)

    account = args[0].strip()
    dll_dir = args[1] if len(args) > 1 else DEFAULT_DIR

    print(f"账号 : {account}")
    print(f"运行时 : {dll_dir}")

    if new_device:
        old = reset_device_id()
        if old:
            print(f"设备身份 : 换新（旧的 {old[:24]}… 已丢弃）")
        else:
            print("设备身份 : 原本就没有固定身份，本次会新建一个")

    # 被 -20209 锁过就自己拦下：重试只会重置 Apple 的 8 小时计时
    blocked = check_lockout(account)
    if blocked and not force:
        print(f"\n[STOP] {blocked}")
        print("       现在重试只会把锁定计时重新拉满，Apple 不会因此提前放行。")
        print("       两个选择：① 等够时间再来；② 去 https://iforgot.apple.com 走一次解锁，")
        print("       通过双重验证后通常能立即解除。")
        print("       确认要硬试就加 --force。")
        return
    if sys.stdin.isatty():
        password = getpass.getpass("密码（不回显）: ")
    else:
        print("密码（从 stdin 读取）: ", end="", flush=True)
        password = sys.stdin.readline().strip()
    if not password:
        raise SystemExit("密码为空")

    auth = AppleAuth(account, password, anisette=LocalAnisette(dll_dir))
    # 本机有 MITM 中间证书 + 系统代理，这里绕开；只影响这条连接的校验与路由
    auth.http.trust_env = False
    auth.http.verify = False

    print("\n[1/3] lookup + 取 anisette 身份…")
    state = auth.begin()
    # 503 已定位并修掉（连接复用，见 appleauth._base_headers 的 Connection: close）。
    # 这里保留一层保险：万一是真的被限流，退避重试两次，别让用户手动连点。
    waits = [60, 120]
    for i, wait in enumerate(waits, 1):
        if not state.retryable:
            break
        print(f"      被 Apple 边缘拦下：{state.message}")
        print(f"      等 {wait // 60} 分钟后自动重试（{i}/{len(waits)}）—— 这期间不要再手动运行",
              flush=True)
        time.sleep(wait)
        state = auth.begin()

    if state.need_2fa:
        print("[2/3] 需要两步验证")
        print("      " + auth.send_code())
        code = input("验证码: ").strip()
        state = auth.submit_code(code)

    if state.ok and state.session:
        s = state.session
        print("\n[PASS] 登录成功（全程本机，未经过任何服务器）")
        print(f"      adsid = {s.adsid}")
        print(f"      token = {s.token[:24]}…（长度 {len(s.token)}）")
        print(f"      设备  = {s.device_id}")
        if auth.spd_dump_path:
            print(f"      spd   = {auth.spd_dump_path}")
        print(f"      存档  = {os.path.join(os.environ.get('LOCALAPPDATA') or '', 'iMagSign')}")
        print("\n下一步：python developer.py " + account + " --teams     # 列团队")
        print("      python developer.py " + account + " --provision --udid <UDID> "
              "--bundle-id com.demo.app      # 出 p12 + 描述文件")
    else:
        print(f"\n[FAIL] {state.message}")
        if auth.spd_dump_path:
            print(f"      spd 已解开并存档：{auth.spd_dump_path}")
        if state.code == -36607:
            print("\n      这一步还没验密码 —— Apple 在 init 阶段就按设备身份拒了。")
            print("      现在要停手，然后按这个顺序试（每一步只跑一次）：")
            print("        1) 换出口 IP：插手机热点，别用现在这条宽带")
            print("        2) 换设备身份：python local_login.py " + account + " --new-device")
            print("        3) 两次之间至少隔 24 小时，连点会把 24 小时重新拉满")
            print("      1+2 都做了仍然是 -36607，说明被标记的是 ADI 机器身份")
            print("      （i4Tools 自带的 adi/*.pb），不再是设备 UUID。那种情况先换账号")
            print("      验证链路，别继续消耗主号。")
        if state.retryable:
            print("      这是 Apple 边缘节点的短时拦截，不是账号、密码或设备的问题。")
            print("      现在停手，隔 10 分钟以上再跑一次；连点只会把窗口顶得更长。")


if __name__ == "__main__":
    main()
