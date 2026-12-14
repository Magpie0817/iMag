<?php
/**
 * 崩溃日志接收端。
 *
 *  POST /api/crash  body(JSON): {"version":"1","appVersion":"...","timestamp":"...","kind":"ui","os":"...","detail":"..."}
 *      → 写入 crashes 表（自动建表，兼容已初始化的旧库），返回 {"ok":true,"id":N}
 *
 * 设计说明：
 *  - 与验机接口一致，采用开放 POST + CORS *，便于 WinUI 客户端直连；生产环境建议收紧 CORS 来源。
 *  - detail 截断到 60000 字符（MEDIUMTEXT 上限内），避免单条过大撑爆表。
 *  - 所有异常统一 500 JSON，不向桌面端暴露服务器细节。
 */
require_once __DIR__ . '/../lib/db.php';
header('Access-Control-Allow-Origin: *');

// 确保表存在（兼容已初始化的旧库，无需重新跑 init.sql）
$pdo->exec(
    'CREATE TABLE IF NOT EXISTS crashes (
        id          INT AUTO_INCREMENT PRIMARY KEY,
        app_version VARCHAR(64),
        kind        VARCHAR(32),
        os          VARCHAR(128),
        detail      MEDIUMTEXT,
        received_at TIMESTAMP DEFAULT CURRENT_TIMESTAMP
    ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4'
);

if ($_SERVER['REQUEST_METHOD'] !== 'POST') {
    http_response_code(405);
    echo json_encode(['error' => 'method_not_allowed']);
    exit;
}

$raw = (string)file_get_contents('php://input');
$data = json_decode($raw, true);
if (!is_array($data)) $data = [];

/**
 * 取字段：同时容忍小驼峰与大驼峰。
 * 早期客户端用 .NET 默认序列化（Detail / AppVersion），现在统一成 detail / appVersion，
 * 这里两种都认，避免任何一端先/后升级时又返回 400。
 */
function pick($data, $name) {
    if (isset($data[$name])) return $data[$name];
    $cap = ucfirst($name);
    if (isset($data[$cap])) return $data[$cap];
    foreach ($data as $k => $v) {
        if (strcasecmp((string)$k, $name) === 0) return $v;
    }
    return null;
}

$detailRaw = trim((string)(pick($data, 'detail') ?? ''));
if ($detailRaw === '') {
    http_response_code(400);
    header('Content-Type: application/json; charset=utf-8');
    echo json_encode(['error' => 'bad_payload', 'message' => 'detail is empty']);
    exit;
}

function clean_str($v, $len) {
    $v = (string)($v ?? '');
    if (function_exists('mb_strlen')) {
        if (mb_strlen($v) > $len) $v = mb_substr($v, 0, $len);
    } elseif (strlen($v) > $len) {
        $v = substr($v, 0, $len);
    }
    return $v;
}

$appVersion = clean_str(pick($data, 'appVersion') ?? '', 64);
$kind       = clean_str(pick($data, 'kind')       ?? 'unknown', 32);
$os         = clean_str(pick($data, 'os')         ?? '', 128);
$detail     = clean_str($detailRaw, 60000);

try {
    $stmt = $pdo->prepare(
        'INSERT INTO crashes (app_version, kind, os, detail, received_at) VALUES (?, ?, ?, ?, NOW())'
    );
    $stmt->execute([$appVersion, $kind, $os, $detail]);
    $id = $pdo->lastInsertId();
    header('Content-Type: application/json; charset=utf-8');
    echo json_encode(['ok' => true, 'id' => (int)$id]);
} catch (Throwable $e) {
    http_response_code(500);
    header('Content-Type: application/json; charset=utf-8');
    echo json_encode(['error' => 'db_error']);
}
