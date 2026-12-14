<?php
/**
 * GET /api/update?current=26.10.23(88)
 * 返回最新「已发布」版本信息；客户端用它和本地版本比较，决定是否提示更新。
 *
 * 版本号遵循 iMag 自身格式：yy.MM.dd(构建次数)，例如 26.10.23(88)。
 * 是否更新的判定以「括号里的构建次数」为准：服务器次数 > 本地次数 即视为有新版本。
 * 兼容旧式 x.y.z 版本号（无括号时回退到 version_compare 字符串比较）。
 */
require_once __DIR__ . '/../lib/db.php';

header('Content-Type: application/json; charset=utf-8');
header('Access-Control-Allow-Origin: *');

/**
 * 从版本串中提取「构建次数」（括号里的整数）。例如 26.10.23(88) → 88。
 * 无括号则返回 null，调用方自行回退到其他比较方式。
 */
function imag_build_number(string $v): ?int
{
    $v = trim($v);
    if (preg_match('/\((\d+)\)\s*$/u', $v, $m)) {
        return (int)$m[1];
    }
    return null;
}

$current = (string)($_GET['current'] ?? '');

$stmt = $pdo->query(
    'SELECT version, changelog, download_url, mandatory, created_at
     FROM releases WHERE published = 1 ORDER BY id DESC'
);
$rows = $stmt->fetchAll();

if (empty($rows)) {
    echo json_encode(['update' => false, 'checkedAt' => date('c')], JSON_UNESCAPED_UNICODE);
    exit;
}

// 默认取“最近发布”的一条；但若存在构建次数更大的版本（如后来又补发旧版本），则改取次数最大的。
$best = $rows[0];
$bestBuild = imag_build_number((string)$best['version']);
foreach ($rows as $r) {
    $b = imag_build_number((string)$r['version']);
    if ($b !== null && ($bestBuild === null || $b > $bestBuild)) {
        $best = $r;
        $bestBuild = $b;
    }
}
$row = $best;

$latest = (string)$row['version'];

// 判定是否有更新：新格式比括号里的构建次数；旧格式（无括号）回退 version_compare。
$curBuild = imag_build_number($current);
if ($bestBuild !== null && $curBuild !== null) {
    $hasUpdate = $bestBuild > $curBuild;
} else {
    $hasUpdate = version_compare($latest, $current, '>');
}

echo json_encode([
    'update'      => $hasUpdate,
    'version'     => $latest,
    'changelog'   => $row['changelog'] ?? '',
    'downloadUrl' => $row['download_url'] ?? '',
    'mandatory'   => (bool)($row['mandatory'] ?? 0),
    'releaseDate' => $row['created_at'] ?? '',
    'checkedAt'   => date('c'),
], JSON_UNESCAPED_UNICODE);
