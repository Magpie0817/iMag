#!/usr/bin/env bash
# ---------------------------------------------------------------------------
# iMag 服务端数据库自动备份
#
# 支持两种部署形态，脚本自动识别：
#   1) Docker（docker-compose）：MySQL 在容器里 —— 用 docker exec 里的 mysqldump
#   2) 裸机 MySQL：用本机 mysqldump + 凭据文件
#
# 用法：
#   sudo cp Server/backup-mysql.sh /opt/imag/backup/backup-mysql.sh
#   sudo chmod +x /opt/imag/backup/backup-mysql.sh
#   sudo /opt/imag/backup/backup-mysql.sh          # 先手动跑一次看结果
#
# 加定时任务（每天 3:30）：
#   ( sudo crontab -l 2>/dev/null; echo "30 3 * * * /opt/imag/backup/backup-mysql.sh >/dev/null 2>&1" ) | sudo crontab -
#
# 恢复：
#   # Docker 部署
#   gunzip < /opt/imag/backup/imag-2026-11-03_033000.sql.gz | docker exec -i server-db-1 mysql -uroot -prootpass
#   # 裸机部署
#   gunzip < /opt/imag/backup/imag-2026-11-03_033000.sql.gz | mysql --defaults-extra-file=/opt/imag/backup/.my.cnf
# ---------------------------------------------------------------------------
set -uo pipefail

BACKUP_DIR="${IMAG_BACKUP_DIR:-/opt/imag/backup}"
KEEP_DAYS="${IMAG_BACKUP_KEEP_DAYS:-14}"
DB_NAME="${IMAG_DB_NAME:-imag_server}"

# Docker 模式参数（与 docker-compose.yml 一致；改过密码就同步改这里）
DB_CONTAINER="${IMAG_DB_CONTAINER:-server-db-1}"
DB_ROOT_PASS="${IMAG_DB_ROOT_PASS:-rootpass}"

# 裸机模式凭据文件
CNF="${IMAG_MYSQL_CNF:-$BACKUP_DIR/.my.cnf}"

LOG="$BACKUP_DIR/backup.log"
mkdir -p "$BACKUP_DIR"
chmod 700 "$BACKUP_DIR" 2>/dev/null || true

STAMP="$(date '+%F_%H%M%S')"
OUT="$BACKUP_DIR/imag-$STAMP.sql.gz"

# ---- 自动识别部署形态 ----
MODE="bare"
if command -v docker >/dev/null 2>&1 && docker ps --format '{{.Names}}' 2>/dev/null | grep -qx "$DB_CONTAINER"; then
    MODE="docker"
fi

if [ "$MODE" = "docker" ]; then
    # --single-transaction：InnoDB 下不锁表，线上服务不受影响
    if docker exec "$DB_CONTAINER" mysqldump \
            -uroot -p"$DB_ROOT_PASS" \
            --single-transaction --quick --no-tablespaces \
            --default-character-set=utf8mb4 \
            --databases "$DB_NAME" 2>>"$LOG" | gzip -9 > "$OUT"; then
        :
    else
        echo "[$(date '+%F %T')] FAIL（docker 模式）mysqldump 失败，详见上方错误" >> "$LOG"
        rm -f "$OUT"
        exit 1
    fi
else
    if [ ! -f "$CNF" ]; then
        echo "[$(date '+%F %T')] 缺少数据库凭据文件：$CNF" | tee -a "$LOG" >&2
        echo "  内容应为：[client] / host=127.0.0.1 / user=imag / password=xxx，并 chmod 600" | tee -a "$LOG" >&2
        exit 1
    fi
    if mysqldump --defaults-extra-file="$CNF" \
            --single-transaction --quick --no-tablespaces \
            --default-character-set=utf8mb4 \
            --databases "$DB_NAME" 2>>"$LOG" | gzip -9 > "$OUT"; then
        :
    else
        echo "[$(date '+%F %T')] FAIL（裸机模式）mysqldump 失败，详见上方错误" >> "$LOG"
        rm -f "$OUT"
        exit 1
    fi
fi

# ---- 校验 + 清理 ----
if [ -s "$OUT" ]; then
    echo "[$(date '+%F %T')] OK  [$MODE]  $(du -h "$OUT" | cut -f1)  $OUT" >> "$LOG"
else
    echo "[$(date '+%F %T')] FAIL 备份文件为空（[$MODE] 数据库不存在或无权限？）" >> "$LOG"
    rm -f "$OUT"
    exit 1
fi

find "$BACKUP_DIR" -maxdepth 1 -name 'imag-*.sql.gz' -mtime +"$KEEP_DAYS" -delete 2>/dev/null || true

exit 0
