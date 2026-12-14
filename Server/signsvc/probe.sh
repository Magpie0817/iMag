#!/usr/bin/env bash
# ============================================================================
# iMag Apple ID 签名服务 · 环境探测（只读，不安装、不修改任何东西）
#
# 用法：
#   bash probe.sh
#   或：curl -fsSL <你的地址>/probe.sh | bash
#
# 把输出整段贴回来即可。里面不含任何密码 / 证书 / 数据库口令。
# ============================================================================
set -u

echo "================ 系统 ================"
cat /etc/os-release 2>/dev/null | grep -E "^(PRETTY_NAME|VERSION_ID)=" || echo "(无 /etc/os-release)"
echo "arch: $(uname -m)   kernel: $(uname -r)"

echo
echo "================ 资源 ================"
free -m 2>/dev/null | head -2 || echo "(无 free)"
echo "磁盘 /：$(df -h / 2>/dev/null | tail -1)"
echo "CPU 核数：$(nproc 2>/dev/null || echo '?')"

echo
echo "================ 运行时 ================"
check() {
    local name="$1" cmd="$2"
    printf "%-12s " "$name"
    if command -v "$cmd" >/dev/null 2>&1; then
        # 有些程序 --version 会返回非 0，加 || true
        ( "$cmd" --version 2>&1 || "$cmd" version 2>&1 ) | head -1 || echo "(已安装)"
    else
        echo "（未安装）"
    fi
}
check docker   docker
check podman   podman
check python3  python3
check pip3     pip3
check git      git
check curl     curl
check openssl  openssl
check gcc      gcc
check ldc2     ldc2
check dub      dub

echo
echo "Python 版本：$(python3 -V 2>&1 || echo '无')"
python3 -c "import ssl,sqlite3,json,hashlib;print('标准库 ssl/sqlite3/json/hashlib 正常')" 2>&1 | head -2

echo
echo "================ 容器 / 服务 ================"
if command -v systemctl >/dev/null 2>&1; then
    systemctl is-system-running 2>&1 | head -1
    for u in docker apache2 nginx; do
        printf "%-10s %s\n" "$u" "$(systemctl is-active $u 2>/dev/null || echo '-')"
    done
else
    echo "(无 systemd)"
fi

echo
echo "================ 监听端口 ================"
(ss -lntp 2>/dev/null || netstat -lntp 2>/dev/null) | awk 'NR==1 || /LISTEN/' | head -20

echo
echo "================ 身份 / 权限 ================"
id
echo "sudo：$(command -v sudo >/dev/null && echo 有 || echo 无)"

echo
echo "================ Web 根目录 ================"
ls -d /var/www/* 2>/dev/null | head -10
echo "Apache 站点："
ls /etc/apache2/sites-enabled/ 2>/dev/null | head -10

echo
echo "================ 内网 / 出网 ================"
echo -n "到 Apple 的连通性："
curl -s -o /dev/null -m 8 -w "idmsa.apple.com %{http_code} (%{time_total}s)\n" https://idmsa.apple.com/ 2>&1 || echo "失败"
echo -n "公共 anisette（ani.sidestore.io）："
curl -s -o /dev/null -m 8 -w "%{http_code} (%{time_total}s)\n" https://ani.sidestore.io/ 2>&1 || echo "失败"

echo
echo "================ 完成 ================"
