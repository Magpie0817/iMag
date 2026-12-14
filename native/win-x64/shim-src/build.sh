#!/bin/sh
# 重建三个导出转发层（imobiledevice.dll / plist.dll / usbmuxd.dll）
#
# 前置：
#   1. MSYS2 mingw64 工具链（gcc / ld / dlltool）。默认取 C:/msys64/mingw64/bin，可用 GCC_DIR 覆盖。
#   2. Python 3（脚本里用到 gen_thunks.py / pexp.py）。
#   3. 上一层目录（native/win-x64）里已经有 libimobiledevice-1.0.dll / libplist-2.0.dll / libusbmuxd-2.0.dll。
#
# 为什么在临时目录里编译：
#   本仓库路径含中文（桌面），gcc 传给 ld 的路径会按 ANSI 解释、找不到文件。
#   所以先拷到 %TEMP% 下的纯 ASCII 目录再编，编完只把 3 个 DLL 拷回来。
#
# 用法：  sh build.sh
set -e

GCC_DIR="${GCC_DIR:-C:/msys64/mingw64/bin}"
export PATH="$GCC_DIR:$PATH"

HERE=$(cd "$(dirname "$0")" && pwd)
NB=$(cd "$HERE/.." && pwd)

WORK=$(mktemp -d)
trap 'rm -rf "$WORK"' EXIT

cp "$HERE"/*.py "$HERE"/*.c "$HERE"/*.S "$HERE"/*.def "$WORK"/
cp "$NB/libimobiledevice-1.0.dll" "$NB/libplist-2.0.dll" "$NB/libusbmuxd-2.0.dll" "$WORK"/
cd "$WORK"
export PYTHONPATH="$WORK"

# ---- 1. 生成 thunk 汇编 + 绑定表 + .def ----
# 参数：<真实库> <输出目录> <模块名> <宿主 DLL> <本层自己实现的导出...>
python gen_thunks.py libimobiledevice-1.0.dll . imobiledevice libimobiledevice-1.0.dll \
    pinvoke_get_string_length pinvoke_free_string \
    idevice_set_debug_callback idevice_set_socket_type idevice_get_socket_type \
    idevice_set_tcp_endpoint idevice_get_tcp_endpoint screenshotr_screenshot_free

python gen_thunks.py libplist-2.0.dll . plist libplist-2.0.dll \
    plist_dict_insert_item plist_to_xml_free plist_to_bin_free

python gen_thunks.py libusbmuxd-2.0.dll . usbmuxd libusbmuxd-2.0.dll \
    usbmuxd_set_socket_type usbmuxd_get_socket_type \
    usbmuxd_set_tcp_endpoint usbmuxd_get_tcp_endpoint

# ---- 2. 编译 ----
# 直接把真实 DLL 当输入喂给 ld：它会自动生成导入表项，
# 真实库因此成为本 DLL 的静态依赖（OS 在跑我们的 DllMain 之前就会加载它）。
gcc -shared -O2 -o imobiledevice.dll imobiledevice_thunk.S imobiledevice_slot.c \
    imobiledevice_shim.c imobiledevice.def ./libimobiledevice-1.0.dll -static-libgcc
gcc -shared -O2 -o plist.dll plist_thunk.S plist_slot.c \
    plist_shim.c plist.def ./libplist-2.0.dll -static-libgcc
gcc -shared -O2 -o usbmuxd.dll usbmuxd_thunk.S usbmuxd_slot.c \
    usbmuxd_shim.c usbmuxd.def ./libusbmuxd-2.0.dll -static-libgcc

# ---- 3. 拷回项目 ----
cp imobiledevice.dll plist.dll usbmuxd.dll "$NB/"

echo
echo "完成："
ls -l "$NB/imobiledevice.dll" "$NB/plist.dll" "$NB/usbmuxd.dll"
