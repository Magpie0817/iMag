<?php
/**
 * iBoot 版本 ↔ iOS 版本 对照表（全用户共建）。
 *
 * 背景：恢复 / DFU 模式下 libirecovery 能读到 SRTG（iBoot 版本），但读不到 iOS 版本；
 * 正常模式反过来，iBoot 与 iOS 都能读到（lockdown 的 FirmwareVersion）。
 * 客户端每次以正常模式连上设备都会上报一条，汇总成这张表后：
 *   · 某台设备以前正常模式连过（且 iBoot 一致）→ 直接用那台机器的 iOS 版本；
 *   · 没连过 → 按当前 iBoot 反查：只命中一个版本就显示该版本，命中多个就显示区间。
 *
 * POST /api/iboot   body: {productType, ios, build, iboot}
 *                   或   {items:[{productType, ios, build, iboot}, ...]}（一次最多 50 条）
 *   → {ok:true, accepted:N, skipped:M}
 *
 * GET /api/iboot?iboot=iBoot-2817.1.1.0.1&product=iPhone5,4
 *   → {ok:true, found:true, iboot:"iBoot-2817.1.1.0.1", exact:"10.3.3"|null,
 *      min:"10.2.2", max:"10.3.3", versions:[{ios,hits,devices}], scope:"device"|"static"|"all"}
 *
 * 反查优先级：指定机型的用户上报（最准）→ 静态对照表 dl/iboot_map.json
 * （theapplewiki《IBoot (Bootloader)》整理，客户端启动时也会直接拉这份表做本地反查）
 * → 全机型用户上报（备选）。客户端上报照常入库，作为静态表没覆盖到的兜底。
 */
require_once __DIR__ . '/../lib/db.php';
header('Content-Type: application/json; charset=utf-8');
header('Access-Control-Allow-Origin: *');

const IBOOT_BATCH_MAX = 50;

try {
    $pdo->exec(
        'CREATE TABLE IF NOT EXISTS iboot_map (
            id            INT AUTO_INCREMENT PRIMARY KEY,
            iboot         VARCHAR(64) NOT NULL,
            product_type  VARCHAR(32) NOT NULL DEFAULT \'\',
            ios_version   VARCHAR(24) NOT NULL,
            build_version VARCHAR(24) NOT NULL DEFAULT \'\',
            hits          INT NOT NULL DEFAULT 1,
            first_seen    DATETIME NOT NULL,
            last_seen     DATETIME NOT NULL,
            UNIQUE KEY uk_iboot (iboot, product_type, ios_version),
            KEY idx_iboot (iboot)
        ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4'
    );
} catch (Throwable $e) {
    error_log('iboot table: ' . $e->getMessage());
}

/** 统一成 iBoot-1.2.3 的形式；认不出返回空串（宁可不记，也不要污染对照表）。 */
function iboot_norm($raw): string
{
    if (!is_string($raw) && !is_numeric($raw)) return '';
    $s = trim((string)$raw);
    if ($s === '') return '';
    if (preg_match('/iBoot[-\s_]?([0-9A-Za-z][0-9A-Za-z.]{1,40})/i', $s, $m)) {
        return 'iBoot-' . rtrim($m[1], '.');
    }
    return '';
}

function iboot_product($raw): string
{
    if (!is_string($raw) && !is_numeric($raw)) return '';
    $s = trim((string)$raw);
    return preg_match('/^[A-Za-z]{2,10}\d{1,3},\d{1,3}$/', $s) ? $s : '';
}

function iboot_ios($raw): string
{
    if (!is_string($raw) && !is_numeric($raw)) return '';
    $s = trim((string)$raw);
    return preg_match('/^\d{1,2}(\.\d{1,2}){0,2}$/', $s) ? $s : '';
}

function iboot_build($raw): string
{
    if (!is_string($raw) && !is_numeric($raw)) return '';
    $s = trim((string)$raw);
    return preg_match('/^[0-9]{2}[A-Z][0-9A-Za-z]{1,6}$/', $s) ? $s : '';
}

/** 一条上报：合法才入库；同键只累加次数，不增加行数。 */
function iboot_upsert(PDO $pdo, array $it): bool
{
    $iboot = iboot_norm($it['iboot'] ?? '');
    $ios   = iboot_ios($it['ios'] ?? '');
    if ($iboot === '' || $ios === '') return false;

    $product = iboot_product($it['productType'] ?? '');
    $build   = iboot_build($it['build'] ?? '');

    try {
        $pdo->prepare(
            'INSERT INTO iboot_map (iboot, product_type, ios_version, build_version, hits, first_seen, last_seen)
             VALUES (?,?,?,?,1,NOW(),NOW())
             ON DUPLICATE KEY UPDATE
                hits = hits + 1,
                build_version = IF(VALUES(build_version) <> \'\', VALUES(build_version), build_version),
                last_seen = NOW()'
        )->execute([$iboot, $product, $ios, $build]);
        return true;
    } catch (Throwable $e) {
        error_log('iboot upsert: ' . $e->getMessage());
        return false;
    }
}

// ---------------------------------------------------------------- 上报

if ($_SERVER['REQUEST_METHOD'] === 'POST') {
    $body = json_decode((string)file_get_contents('php://input'), true);
    if (!is_array($body)) {
        http_response_code(400);
        echo json_encode(['error' => 'bad_payload']);
        exit;
    }

    $items = $body['items'] ?? [$body];
    if (!is_array($items)) $items = [];

    $accepted = 0;
    $skipped  = 0;
    foreach (array_slice($items, 0, IBOOT_BATCH_MAX) as $it) {
        if (!is_array($it)) { $skipped++; continue; }
        if (iboot_upsert($pdo, $it)) $accepted++; else $skipped++;
    }

    echo json_encode(['ok' => true, 'accepted' => $accepted, 'skipped' => $skipped]);
    exit;
}

if ($_SERVER['REQUEST_METHOD'] !== 'GET') {
    http_response_code(405);
    echo json_encode(['error' => 'method_not_allowed']);
    exit;
}

// ---------------------------------------------------------------- 反查

$iboot = iboot_norm($_GET['iboot'] ?? '');
if ($iboot === '') {
    http_response_code(400);
    echo json_encode(['error' => 'bad_iboot']);
    exit;
}
$product = iboot_product($_GET['product'] ?? '');

/** 按 iBoot（可选机型）汇总出「iOS 版本 → 次数」。 */
function iboot_query(PDO $pdo, string $iboot, string $product): array
{
    $sql = 'SELECT ios_version,
                   SUM(hits) AS hits,
                   COUNT(DISTINCT product_type) AS devices,
                   MAX(last_seen) AS last_seen
            FROM iboot_map WHERE iboot = ?';
    $args = [$iboot];
    if ($product !== '') { $sql .= ' AND product_type = ?'; $args[] = $product; }
    $sql .= ' GROUP BY ios_version ORDER BY hits DESC LIMIT 24';

    try {
        $stmt = $pdo->prepare($sql);
        $stmt->execute($args);
        return $stmt->fetchAll();
    } catch (Throwable $e) {
        error_log('iboot query: ' . $e->getMessage());
        return [];
    }
}

/**
 * 静态对照表（dl/iboot_map.json，由 Server/tools/build_iboot_map.py 生成）按 iBoot 反查。
 * 返回已按版本号排好序的 iOS 版本数组；没有命中返回空数组。
 */
function iboot_static(string $iboot): array
{
    static $doc = null;
    if ($doc === null) {
        $raw = @file_get_contents(__DIR__ . '/../dl/iboot_map.json');
        $d = $raw ? json_decode($raw, true) : null;
        $doc = is_array($d) ? $d : [];
    }
    foreach (['map', 'pre'] as $sec) {
        $list = $doc[$sec][$iboot] ?? null;
        if (!is_array($list)) continue;
        $out = [];
        foreach ($list as $v) {
            if (is_string($v) && $v !== '') $out[] = $v;
        }
        if (!empty($out)) return $out;
    }
    return [];
}

$scope = 'all';
$rows  = $product !== '' ? iboot_query($pdo, $iboot, $product) : [];
if (!empty($rows) && $product !== '') $scope = 'device';

// 该机型没有单独记录：先用静态对照表（theapplewiki 全量数据），再退到全机型上报
if (empty($rows)) {
    $static = iboot_static($iboot);
    if (!empty($static)) {
        $sv = [];
        foreach ($static as $v) {
            $sv[] = ['ios' => $v, 'hits' => 0, 'devices' => 0, 'lastSeen' => null];
        }
        echo json_encode([
            'ok'       => true,
            'found'    => true,
            'iboot'    => $iboot,
            'exact'    => count($static) === 1 ? $static[0] : null,
            'min'      => $static[0],
            'max'      => $static[count($static) - 1],
            'count'    => count($static),
            'versions' => $sv,
            'hits'     => 0,
            'scope'    => 'static',
        ], JSON_UNESCAPED_UNICODE);
        exit;
    }
    $rows  = $product !== '' ? iboot_query($pdo, $iboot, '') : [];
    $scope = 'all';
}

if (empty($rows)) {
    echo json_encode(['ok' => true, 'found' => false, 'iboot' => $iboot]);
    exit;
}

$versions = [];
$total    = 0;
foreach ($rows as $r) {
    $v = (string)$r['ios_version'];
    $h = (int)$r['hits'];
    $total += $h;
    $versions[] = [
        'ios'     => $v,
        'hits'    => $h,
        'devices' => (int)$r['devices'],
        'lastSeen'=> $r['last_seen'] ?? null,
    ];
}

$list = array_column($versions, 'ios');
usort($list, 'version_compare');
$min = $list[0];
$max = $list[count($list) - 1];

echo json_encode([
    'ok'       => true,
    'found'    => true,
    'iboot'    => $iboot,
    'exact'    => count($list) === 1 ? $min : null,
    'min'      => $min,
    'max'      => $max,
    'count'    => count($list),
    'versions' => $versions,
    'hits'     => $total,
    'scope'    => $scope,
], JSON_UNESCAPED_UNICODE);
