#!/usr/bin/env python3
"""
把独立投屏程序打成服务端分发包。

用法：
    python Server/tools/pack_mirror.py 1.0.0

做的事：
  1. 调 dotnet publish 出 Release 版本（net48，产物在 MirrorApp/bin/Release/net48/publish）
  2. 去掉 .pdb，压成 iMag.Mirror-<版本>.zip
  3. 算出大小与 sha256，写 manifest.json

产物落在 Server/php/dl/mirror/，整个目录原样传到服务器即可
（nginx 的 root 就是 Server/php，所以对外地址是 /dl/mirror/...）。
"""

import hashlib
import json
import shutil
import subprocess
import sys
import zipfile
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
PROJECT = ROOT / "MirrorApp" / "iMag.Mirror.csproj"
OUT_DIR = ROOT / "Server" / "php" / "dl" / "mirror"

# 主程序校验的就是这几个名字，少一个都起不来
REQUIRED = ["iMag.Mirror.exe", "iMobileDevice-net.dll", "imobiledevice.dll", "plist.dll", "usbmuxd.dll"]


def run(cmd):
    print("> " + " ".join(str(c) for c in cmd))
    result = subprocess.run(cmd, cwd=str(ROOT), text=True, capture_output=True)
    if result.returncode != 0:
        print(result.stdout)
        print(result.stderr)
        raise SystemExit("命令失败")


def main():
    version = sys.argv[1] if len(sys.argv) > 1 else "1.0.0"
    notes = sys.argv[2] if len(sys.argv) > 2 else ""

    run(["dotnet", "publish", str(PROJECT), "-c", "Release", "-p:Version=" + version, "-v:q", "-nologo"])

    # 目标框架可能变（net472 / net48），按实际产物找，不写死
    candidates = sorted((ROOT / "MirrorApp" / "bin" / "Release").glob("net*/publish"))
    if not candidates:
        raise SystemExit("没有找到发布目录，先确认 dotnet publish 成功")
    publish = candidates[0]

    missing = [name for name in REQUIRED if not (publish / name).exists()]
    if missing:
        raise SystemExit("发布目录缺少文件：" + ", ".join(missing))

    OUT_DIR.mkdir(parents=True, exist_ok=True)
    zip_path = OUT_DIR / ("iMag.Mirror-" + version + ".zip")

    # 每次都是全量打一个新的：同一个版本号重打时旧包会被覆盖，避免留着两个内容不同的同名包
    if zip_path.exists():
        zip_path.unlink()

    with zipfile.ZipFile(zip_path, "w", zipfile.ZIP_DEFLATED, compresslevel=9) as zf:
        for item in sorted(publish.iterdir()):
            if item.is_dir():
                continue
            if item.suffix.lower() in (".pdb", ".xml"):
                continue
            zf.write(item, item.name)

    data = zip_path.read_bytes()
    digest = hashlib.sha256(data).hexdigest()

    manifest = {
        "version": version,
        "file": zip_path.name,
        "size": len(data),
        "sha256": digest,
        "notes": notes,
    }
    (OUT_DIR / "manifest.json").write_text(
        json.dumps(manifest, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")

    print()
    print("打包完成")
    print("  文件   : " + str(zip_path))
    print("  大小   : %.2f MB" % (len(data) / 1024 / 1024))
    print("  sha256 : " + digest)
    print("  清单   : " + str(OUT_DIR / "manifest.json"))
    print()
    print("上传提醒：zip 和 manifest.json 必须一起传。清单里写的是这一包的大小和 sha256，")
    print("          只换 zip 不换清单，客户端会按旧清单校验失败。")
    print("          已经装过同版本的客户端不会更新，发新版请把版本号往上加。")


if __name__ == "__main__":
    main()
