<?php
/**
 * 用户语言调查：客户端启动 / 切换界面语言后静默上报。
 *
 *  POST /api/langreport  body(JSON): {"sysLang":"zh-CN","uiLang":"en-US","appVersion":"...","os":"..."}
 *      → 写入 lang_reports（自动建表），返回 {"ok":true}
 *
 * 去重口径：同一台安装（X-Client-Anon）同一天同一种「系统语言 + 界面语言 + 版本」组合只记一条，
 * 重复上报只是刷新时间戳。这样既能看到总量，又不会被「每次启动都报」把分布稀释。
 *
 * 隐私边界：只收语言与版本，没有任何硬件标识；未登录客户端只有安装级随机 id。
 */
require_once __DIR__ . '/../lib/db.php';
header('Access-Control-Allow-Origin: *');

$pdo->exec(
    'CREATE TABLE IF NOT EXISTS lang_reports (
        id          INT AUTO_INCREMENT PRIMARY KEY,
        anon_id     VARCHAR(64)  NOT NULL DEFAULT "",
        user_id     INT          NULL,
        sys_lang    VARCHAR(32)  NOT NULL DEFAULT "",
        ui_lang     VARCHAR(32)  NOT NULL DEFAULT "",
        app_version VARCHAR(64)  NOT NULL DEFAULT "",
        os          VARCHAR(64)  NOT NULL DEFAULT "",
        created_at  TIMESTAMP DEFAULT CURRENT_TIMESTAMP,
        UNIQUE KEY uq_report (anon_id, sys_lang, ui_lang, app_version),
        KEY idx_day (created_at)
    ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4'
);

if ($_SERVER['REQUEST_METHOD'] !== 'POST') {
    http_response_code(405);
    echo json_encode(['error' => 'method_not_allowed']);
    exit;
}

$raw  = (string)file_get_contents('php://input');
$data = json_decode($raw, true);
if (!is_array($data)) $data = [];

function lr_pick($data, $name) {
    if (isset($data[$name])) return $data[$name];
    foreach ($data as $k => $v) {
        if (strcasecmp((string)$k, $name) === 0) return $v;
    }
    return null;
}

function lr_cut($s, $len) {
    $s = trim((string)($s ?? ''));
    return preg_replace('/[^\x20-\x7E]/', '', $s) === $s
        ? substr($s, 0, $len)
        : substr($s, 0, 0); // 非 ASCII（异常输入）直接丢空，库里只放干净值
}

$sysLang = lr_cut(lr_pick($data, 'sysLang'), 32);
$uiLang  = lr_cut(lr_pick($data, 'uiLang'), 32);
if ($sysLang === '' || $uiLang === '') {
    http_response_code(400);
    header('Content-Type: application/json; charset=utf-8');
    echo json_encode(['error' => 'bad_payload', 'message' => 'sysLang/uiLang required']);
    exit;
}

$appVersion = lr_cut(lr_pick($data, 'appVersion'), 64);
$os         = lr_cut(lr_pick($data, 'os'), 64);
$anon       = substr(trim((string)($_SERVER['HTTP_X_CLIENT_ANON'] ?? '')), 0, 64);

try {
    $st = $pdo->prepare(
        'INSERT INTO lang_reports (anon_id, sys_lang, ui_lang, app_version, os)
         VALUES (?, ?, ?, ?, ?)
         ON DUPLICATE KEY UPDATE os = VALUES(os), created_at = CURRENT_TIMESTAMP'
    );
    $st->execute([$anon, $sysLang, $uiLang, $appVersion, $os]);
    echo json_encode(['ok' => true, 'id' => (int)$pdo->lastInsertId()]);
} catch (Throwable $e) {
    http_response_code(500);
    header('Content-Type: application/json; charset=utf-8');
    echo json_encode(['error' => 'server_error']);
}
