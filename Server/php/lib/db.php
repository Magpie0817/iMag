<?php
/**
 * 数据库连接（PDO + MySQL）。连接失败时直接返回 500 JSON，避免把错误栈暴露给桌面客户端。
 */
require_once __DIR__ . '/../config.php';

try {
    $pdo = new PDO(
        'mysql:host=' . DB_HOST . ';dbname=' . DB_NAME . ';charset=utf8mb4',
        DB_USER,
        DB_PASS,
        [
            PDO::ATTR_ERRMODE => PDO::ERRMODE_EXCEPTION,
            PDO::ATTR_DEFAULT_FETCH_MODE => PDO::FETCH_ASSOC,
            // 连接超时 5 秒：默认要等 socket 超时（60 秒），主机会被拖到客户端先超时。
            // 主机名写错（例如裸机上仍写 db）时会立刻失败，便于定位。
            PDO::ATTR_TIMEOUT => 5,
        ]
    );
} catch (Throwable $e) {
    http_response_code(500);
    header('Content-Type: application/json; charset=utf-8');
    // 顺带把用的主机与失败原因带出来：不含密码，但足以判断是「主机名写错」还是「账号/库不对」。
    echo json_encode([
        'error'  => 'db_unavailable',
        'host'   => DB_HOST,
        'dbname' => DB_NAME,
        'detail' => $e->getMessage(),
    ], JSON_UNESCAPED_UNICODE);
    exit;
}

// 让 MySQL 以中国时区（+08:00）返回 TIMESTAMP 列（如 created_at），与 PHP 时区保持一致，
// 这样接口下发的“发布时间”符合用户本地时间，而非容器默认的 UTC。
try { $pdo->exec("SET time_zone = '+08:00'"); } catch (Throwable $e) { /* 个别 MySQL 不支持也不影响主流程 */ }

// 游客足迹。
//
// 挂在这里而不是各个接口里：db.php 是所有接口（含后台）唯一的必经之路，
// 放这里才能一次覆盖「查 iBoot 对照表」「看云验机报告」「逛商店」这些
// 完全不需要登录的请求 —— 而这些恰好是游客流量的主体。
//
// 只认客户端自带的随机 id（X-Client-Anon），没有这个头就什么也不做。
require_once __DIR__ . '/activity.php';
try {
    imag_touch_guest($pdo, (string)($_SERVER['HTTP_X_CLIENT_ANON'] ?? ''));
} catch (Throwable $e) {
    // 统计永远不能影响业务
}
