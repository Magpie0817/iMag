<?php
/**
 * 工具使用统计：客户端打开某个工具箱工具时静默上报。
 *
 *  POST /api/toolstats  body(JSON): {"tool":"CloudCheck"}
 *      → 写入 tool_events（自动建表），返回 {"ok":true}
 *
 * 只记「工具 id + 时间 + 安装级匿名 id」，用来回答「哪些功能没人用、哪些该优化」。
 */
require_once __DIR__ . '/../lib/db.php';
header('Access-Control-Allow-Origin: *');

$pdo->exec(
    'CREATE TABLE IF NOT EXISTS tool_events (
        id         INT AUTO_INCREMENT PRIMARY KEY,
        anon_id    VARCHAR(64) NOT NULL DEFAULT "",
        tool       VARCHAR(64) NOT NULL DEFAULT "",
        created_at TIMESTAMP DEFAULT CURRENT_TIMESTAMP,
        KEY idx_tool (tool),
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

$tool = '';
if (isset($data['tool'])) $tool = $data['tool'];
else {
    foreach ($data as $k => $v) {
        if (strcasecmp((string)$k, 'tool') === 0) { $tool = $v; break; }
    }
}
$tool = trim((string)($tool ?? ''));
if ($tool === '' || strlen($tool) > 64 || preg_match('/[^\x20-\x7E]/', $tool)) {
    http_response_code(400);
    header('Content-Type: application/json; charset=utf-8');
    echo json_encode(['error' => 'bad_payload', 'message' => 'tool required (ascii, <=64)']);
    exit;
}

$anon = substr(trim((string)($_SERVER['HTTP_X_CLIENT_ANON'] ?? '')), 0, 64);

try {
    $st = $pdo->prepare('INSERT INTO tool_events (anon_id, tool) VALUES (?, ?)');
    $st->execute([$anon, $tool]);
    echo json_encode(['ok' => true, 'id' => (int)$pdo->lastInsertId()]);
} catch (Throwable $e) {
    http_response_code(500);
    header('Content-Type: application/json; charset=utf-8');
    echo json_encode(['error' => 'server_error']);
}
