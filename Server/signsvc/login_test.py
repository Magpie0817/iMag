#!/usr/bin/env python3
"""登录自检：只验证「Apple ID + 密码 + 两步验证」能不能通过，不申请任何证书。

用法（在服务器上）：
    cd /opt/imag-sign
    python3 login_test.py                 # 交互输入账号密码
    python3 login_test.py you@example.com # 指定账号，密码仍然交互输入

密码用 getpass 读取，不回显、不落盘、不进日志。
成功后会打印 adsid 的前几位和 token 长度 —— 这两样足以证明整条链路通了。
"""

import getpass
import sys

from imag_sign.anisette import Anisette, AnisetteError
from imag_sign.appleauth import AppleAuth


def mask(value: str, keep: int = 6) -> str:
    if not value:
        return "(空)"
    if len(value) <= keep * 2:
        return value[:2] + "…"
    return f"{value[:keep]}…{value[-4:]}"


def main() -> int:
    apple_id = sys.argv[1] if len(sys.argv) > 1 else input("Apple ID: ").strip()
    if not apple_id:
        print("没有输入 Apple ID")
        return 2

    password = getpass.getpass("密码（不会显示）: ")
    if not password:
        print("没有输入密码")
        return 2

    try:
        anisette = Anisette()
        probe = anisette.fetch()
        print(f"[1/3] anisette 正常，设备 ID {mask(probe.get('X-Mme-Device-Id', ''))}")
    except AnisetteError as exc:
        print(f"[1/3] anisette 不可用：{exc}")
        return 3

    auth = AppleAuth(apple_id, password, anisette)

    print("[2/3] 正在登录 Apple…")
    state = auth.begin()

    if state.need_2fa:
        print("      需要两步验证。正在请求验证码…")
        print("      " + auth.send_code())
        code = input("      验证码（6 位）: ").strip()
        if not code:
            print("没有输入验证码")
            return 4
        print("[3/3] 正在提交验证码并重新登录…")
        state = auth.submit_code(code)

    if not state.ok or not state.session:
        print(f"\n失败：{state.message}")
        return 1

    s = state.session
    print("\n成功。")
    print(f"  Apple ID : {s.apple_id}")
    print(f"  adsid    : {mask(s.adsid)}")
    print(f"  token    : 长度 {len(s.token)}（{mask(s.token)}）")
    print(f"  设备 ID  : {mask(s.device_id)}")
    print("\n这条链路已经通了，接下来才能申请开发者证书。")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
