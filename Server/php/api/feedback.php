<?php
/**
 * 意见反馈工单：客户端「帮助与反馈」提交，后台 admin/feedback.php 处理。
 *
 *  POST /api/feedback  body(JSON): {"category":"bug|suggest|other","contact":"...","content":"..."}
 *      → 写入 feedback_tickets（自动建表），返回 {"ok":true,"id":N}
 *
 *  GET /api/feedback → 返回当前安装（X-Client-Anon）提交过的工单与管理员回复：
 *      [{"id":N,"category":"bug","status":0,"reply":"...","createdAt":"..."}]
 *
 *  status：0 待处理 / 1 处理中 / 2 已解决（管理员回复时客户端下次启动即可看到）。
 */
require_once __DIR__ . '/../lib/db.php';
require_once __DIR__ . '/../lib/api.php';
header('Access-Control-Allow-Origin: *');

$pdo->exec(
    'CREATE TABLE IF NOT EXISTS feedback_tickets (
        id         INT AUTO_INCREMENT PRIMARY KEY,
        anon_id    VARCHAR(64)  NOT NULL DEFAULT "",
        user_id    INT          NULL,
        category   VARCHAR(16)  NOT NULL DEFAULT "other",
        contact    VARCHAR(200) NOT NULL DEFAULT "",
        content    TEXT,
        status     TINYINT      NOT NULL DEFAULT 0,
        reply      TEXT         NULL,
        created_at TIMESTAMP DEFAULT CURRENT_TIMESTAMP,
        KEY idx_status (status),
        KEY idx_anon (anon_id)
    ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4'
);

$anon = substr(trim((string)($_SERVER['HTTP_X_CLIENT_ANON'] ?? '')), 0, 64);

// ---------------------------------------------------------------- 查询自己的工单
if ($_SERVER['REQUEST_METHOD'] === 'GET') {
    if ($anon === '') {
        header('Content-Type: application/json; charset=utf-8');
        echo json_encode([]);
        exit;
    }
    $st = $pdo->prepare(
        'SELECT id, category, status, reply, content, created_at
         FROM feedback_tickets WHERE anon_id = ? ORDER BY id DESC LIMIT 20'
    );
    $st->execute([$anon]);
    $rows = $st->fetchAll();
    $out = [];
    foreach ($rows as $r) {
        $out[] = [
            'id'        => (int)$r['id'],
            'category'  => (string)$r['category'],
            'status'    => (int)$r['status'],
            'content'   => (string)($r['content'] ?? ''),
            'reply'     => (string)($r['reply'] ?? ''),
            'createdAt' => (string)$r['created_at'],
        ];
    }
    header('Content-Type: application/json; charset=utf-8');
    echo json_encode($out, JSON_UNESCAPED_UNICODE);
    exit;
}

if ($_SERVER['REQUEST_METHOD'] !== 'POST') {
    http_response_code(405);
    echo json_encode(['error' => 'method_not_allowed']);
    exit;
}

$raw  = (string)file_get_contents('php://input');
$data = json_decode($raw, true);
if (!is_array($data)) $data = [];

function fb_pick($data, $name) {
    if (isset($data[$name])) return $data[$name];
    foreach ($data as $k => $v) {
        if (strcasecmp((string)$k, $name) === 0) return $v;
    }
    return null;
}

$category = (string)(fb_pick($data, 'category') ?? 'other');
if (!in_array($category, ['bug', 'suggest', 'other'], true)) $category = 'other';

$content = api_normalize_newlines(api_cut_text(trim((string)(fb_pick($data, 'content') ?? '')), 4000));
if ($content === '') {
    http_response_code(400);
    header('Content-Type: application/json; charset=utf-8');
    echo json_encode(['error' => 'bad_payload', 'message' => 'content is empty']);
    exit;
}

$contact = api_cut_text(trim((string)(fb_pick($data, 'contact') ?? '')), 200);

try {
    $st = $pdo->prepare(
        'INSERT INTO feedback_tickets (anon_id, category, contact, content) VALUES (?, ?, ?, ?)'
    );
    $st->execute([$anon, $category, $contact, $content]);
    echo json_encode(['ok' => true, 'id' => (int)$pdo->lastInsertId()]);
} catch (Throwable $e) {
    http_response_code(500);
    header('Content-Type: application/json; charset=utf-8');
    echo json_encode(['error' => 'server_error']);
}
