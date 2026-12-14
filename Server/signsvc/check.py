#!/usr/bin/env python3
"""快速体检：不输密码，只验证 anisette 身份能不能过 Apple 的第一关。

init 阶段与密码无关（A2k 是纯随机数），所以用假密码跑也是安全的：
  - 打印 anisette 服务地址、它自报的身份
  - 发一次 init
  - 如果被拒，直接显示中文原因

用法：
    python3 check.py                # 用默认账号
    python3 check.py someone@x.com
"""

import sys

from imag_sign.anisette import Anisette
from imag_sign.appleauth import AppleAuth

APPLE_ID = (sys.argv[1] if len(sys.argv) > 1 else "s_z_z@126.com").strip().lower()


def main() -> int:
    anisette = Anisette()
    print(f"anisette 服务 : {anisette.base_url}")

    try:
        info = anisette.fetch()
    except Exception as exc:  # noqa: BLE001
        print(f"取头失败      : {exc}")
        return 1

    ci, ua = anisette.client_info()
    print(f"client_info  : {ci}")
    print(f"user_agent   : {ua}")
    print(f"machine (MD-M): {str(info.get('X-Apple-I-MD-M', ''))[:24]}…")
    print(f"rinfo        : {info.get('X-Apple-I-MD-RINFO')}")
    print(f"Apple ID     : {APPLE_ID}")
    print("\n发送 init（这一步与密码无关）…\n")

    auth = AppleAuth(APPLE_ID, "not-a-real-password", anisette=anisette)
    state = auth.begin()

    if state.ok:
        print("✅ 通过第一关（但用假密码能成功说明 SRP 有问题，请检查）")
        return 0
    if state.need_2fa:
        print("✅ 通过第一关！Apple 要求两步验证 —— 这就是正常流程")
        print(f"   提示：{state.message}")
        return 0

    print(f"❌ 被拦在外面：{state.message}")
    print("\n（错误发生在密码校验之前，所以与账号密码无关）")
    return 2


if __name__ == "__main__":
    raise SystemExit(main())
