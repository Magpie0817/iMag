<?php
/**
 * GET /api/changelog?version=26.11.05(200)
 *
 * 返回【指定版本】的更新日志 —— 不是最新版本的。
 * 客户端「关于 → 更新日志」用它展示"我这个版本改了什么"。
 *
 * 匹配顺序：
 *   1. releases.version 与请求版本完全一致；
 *   2. 否则取括号里的构建次数相同的记录（例如 26.11.01(200) 与 26.11.05(200) 视为同一构建）；
 *   3. 都没有 → changelog 为空字符串（客户端显示"暂无"）。
 *
 * 返回：{ ok, version, matched, changelog, releaseDate }
 */
require_once __DIR__ . '/../lib/db.php';

header('Content-Type: application/json; charset=utf-8');
header('Access-Control-Allow-Origin: *');

/** 取版本串括号里的构建次数：26.11.05(200) → 200；没有括号返回 null。 */
function imag_cl_build(string $v): ?int
{
    if (preg_match('/\((\d+)\)\s*$/u', trim($v), $m)) return (int)$m[1];
    return null;
}

$version = trim((string)($_GET['version'] ?? ''));

try {
    $row = null;

    if ($version !== '') {
        // 1) 完全一致
        $stmt = $pdo->prepare('SELECT version, changelog, created_at FROM releases WHERE version = ? LIMIT 1');
        $stmt->execute([$version]);
        $row = $stmt->fetch() ?: null;

        // 2) 按构建次数匹配
        if (!$row) {
            $want = imag_cl_build($version);
            if ($want !== null) {
                foreach ($pdo->query('SELECT version, changelog, created_at FROM releases ORDER BY id DESC')->fetchAll() as $r) {
                    if (imag_cl_build((string)$r['version']) === $want) { $row = $r; break; }
                }
            }
        }
    }
} catch (Throwable $e) {
    echo json_encode(['ok' => false, 'error' => 'db_error', 'message' => $e->getMessage()], JSON_UNESCAPED_UNICODE);
    exit;
}

$changelog = $row ? trim((string)($row['changelog'] ?? '')) : '';

echo json_encode([
    'ok'          => true,
    'version'     => $version,
    'matched'     => $row ? (string)$row['version'] : '',
    'changelog'   => $changelog,
    'releaseDate' => $row ? (string)($row['created_at'] ?? '') : '',
    'checkedAt'   => date('c'),
], JSON_UNESCAPED_UNICODE);
