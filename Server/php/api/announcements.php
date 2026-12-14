<?php
/**
 * 公告：客户端启动时拉取，后台 admin/announcements.php 发布。
 *
 *  GET /api/announcements?lang=zh-CN&version=25.11.14
 *      → 返回对「该语言 + 该版本及以上」生效、且处于启用状态的公告：
 *        [{"id":1,"title":"...","body":"...","createdAt":"..."}]
 *
 *  规则：
 *   - lang 为空 = 面向所有语言；否则必须与客户端界面语言一致
 *   - min_version 为空 = 不限制；否则客户端版本必须 >= min_version（按数字段比较）
 *   - 一次最多返回最近 10 条；客户端自己记住已读 id，重复拉取不重复弹
 */
require_once __DIR__ . '/../lib/db.php';
header('Access-Control-Allow-Origin: *');

$pdo->exec(
    'CREATE TABLE IF NOT EXISTS announcements (
        id          INT AUTO_INCREMENT PRIMARY KEY,
        title       VARCHAR(200) NOT NULL DEFAULT "",
        body        TEXT,
        lang        VARCHAR(16)  NOT NULL DEFAULT "",
        min_version VARCHAR(32)  NOT NULL DEFAULT "",
        active      TINYINT      NOT NULL DEFAULT 1,
        created_at  TIMESTAMP DEFAULT CURRENT_TIMESTAMP
    ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4'
);

if ($_SERVER['REQUEST_METHOD'] !== 'GET') {
    http_response_code(405);
    echo json_encode(['error' => 'method_not_allowed']);
    exit;
}

$lang    = trim((string)($_GET['lang'] ?? ''));
$version = trim((string)($_GET['version'] ?? ''));
if (strlen($lang) > 16) $lang = substr($lang, 0, 16);
if (strlen($version) > 32) $version = substr($version, 0, 32);

// 服务端先按启用状态 + 语言粗筛，版本逐条用 version_compare 精筛
$st = $pdo->prepare(
    "SELECT id, title, body, lang, min_version, created_at
     FROM announcements
     WHERE active = 1 AND (lang = '' OR lang = ?)
     ORDER BY id DESC LIMIT 20"
);
$st->execute([$lang]);
$rows = $st->fetchAll();

$out = [];
foreach ($rows as $r) {
    $min = trim((string)$r['min_version']);
    if ($min !== '' && $version !== '' && version_compare($version, $min, '<')) {
        continue; // 这条公告要求更高的客户端版本
    }
    if ($min !== '' && $version === '') {
        // 没带版本号的旧客户端：只给它不限版本的公告
        continue;
    }
    $out[] = [
        'id'        => (int)$r['id'],
        'title'     => (string)$r['title'],
        'body'      => (string)($r['body'] ?? ''),
        'createdAt' => (string)$r['created_at'],
    ];
    if (count($out) >= 10) break;
}

header('Content-Type: application/json; charset=utf-8');
echo json_encode($out, JSON_UNESCAPED_UNICODE);
