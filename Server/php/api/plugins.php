<?php
/**
 * 插件平台公开 API（第三方插件索引 / 列表 / 详情 / 下载）。
 *
 *   GET /api/plugins?action=index
 *       → { ok:true, plugins:[ {id,name,version,minAppVersion,size,sha256,url,summary,author,changelog,permissions,tool,...} ] }
 *         每个插件只返回最新一个「已上架」版本，客户端用来检查更新 / 安装。
 *
 *   GET /api/plugins?action=list&q=&category=&limit=&offset=
 *       → { ok:true, total, items:[...] }（插件市场列表用，字段同 index + description/downloads）
 *
 *   GET /api/plugins?action=detail&id=com.example.hello
 *       → { ok:true, plugin:{...}, versions:[{version,minAppVersion,size,sha256,changelog,readme,...}] }
 *
 *   GET /api/plugins?action=download&id=..&version=..
 *       → 直接输出 zip（只允许已上架版本），响应头带 X-Content-Sha256
 *
 *   POST /api/plugins  {action:"report", token, id, version, reason, detail}
 *       → { ok:true, duplicate:false }（需 iMag 账号登录态；同一账号对同一插件 24 小时内只记一次）
 *
 * index 响应额外带 revoked / blocked：
 *   revoked: [{id, version, reason, at}]  该版本被下架，客户端应禁用对应已安装版本
 *   blocked: [{id, reason, at}]           整插件下架/封禁，客户端应自动卸载
 *
 * 开发者上传 / 审核不在这里，走后台开发者门户（/dev/）与管理员后台（/admin/plugins.php）。
 */
require_once __DIR__ . '/../lib/db.php';
require_once __DIR__ . '/../lib/api.php';
require_once __DIR__ . '/../lib/plugin_schema.php';
header('Content-Type: application/json; charset=utf-8');
header('Access-Control-Allow-Origin: *');
header('Access-Control-Allow-Headers: Content-Type, Authorization');

plugin_ensure_schema($pdo);

$rawBody = null;
$action = (string)($_GET['action'] ?? '');
if ($action === '' && ($_SERVER['REQUEST_METHOD'] ?? '') === 'POST') {
    $rawBody = (string)file_get_contents('php://input');
    $jb = json_decode($rawBody, true);
    if (is_array($jb) && isset($jb['action'])) $action = (string)$jb['action'];
}
if ($action === '') $action = 'index';

function plugin_row_to_item(array $r, bool $withDetail = false): array
{
    $perms = [];
    if (!empty($r['permissions'])) {
        $d = json_decode((string)$r['permissions'], true);
        if (is_array($d)) $perms = $d;
    }
    $tool = null;
    if (!empty($r['tool_json'])) {
        $d = json_decode((string)$r['tool_json'], true);
        if (is_array($d)) $tool = $d;
    }
    $item = [
        'id'            => (string)$r['id'],
        'name'          => (string)$r['name'],
        'summary'       => (string)($r['summary'] ?? ''),
        'description'   => (string)($r['description'] ?? ''),
        'category'      => (string)($r['category'] ?? 'other'),
        'author'        => (string)($r['author_name'] ?? ''),
        'version'       => (string)$r['version'],
        'minAppVersion' => (string)($r['min_app_version'] ?? ''),
        'size'          => (int)$r['file_size'],
        'sha256'        => (string)$r['sha256'],
        'sig'           => (string)($r['sig'] ?? ''),
        'sigAlg'        => 'ecdsa-p256-sha256',
        'url'           => '/api/plugins.php?action=download&id=' . rawurlencode((string)$r['id'])
                         . '&version=' . rawurlencode((string)$r['version']),
        'changelog'     => (string)($r['changelog'] ?? ''),
        'permissions'   => $perms,
        'tool'          => $tool,
        'pageEntry'     => (string)($r['page_entry'] ?? ''),
        'downloads'     => (int)($r['downloads'] ?? 0),
        'publishedAt'   => $r['published_at'] ?? ($r['reviewed_at'] ?? null),
    ];
    if ($withDetail) {
        $item['readme'] = (string)($r['readme'] ?? '');
        $item['homepage'] = (string)($r['homepage'] ?? '');
        $item['versions'] = [];
    }
    return $item;
}

/** 已上架插件 + 各自最新已上架版本。 */
function plugin_latest_rows(PDO $pdo, string $where = '', array $args = [], string $order = 'p.updated_at DESC, p.id ASC', int $limit = 200, int $offset = 0): array
{
    $sql = 'SELECT p.id, p.name, p.summary, p.description, p.category, p.author_name, p.homepage,
                   p.downloads, p.updated_at, p.created_at,
                   v.version, v.min_app_version, v.permissions, v.tool_json, v.page_entry,
                   v.changelog, v.readme, v.file_size, v.sha256, v.sig, v.reviewed_at AS published_at
            FROM plugins p
            JOIN plugin_versions v ON v.plugin_id = p.id AND v.status = 1
            WHERE p.status = 1
              AND v.id = (SELECT MAX(v2.id) FROM plugin_versions v2
                          WHERE v2.plugin_id = p.id AND v2.status = 1) '
         . ($where !== '' ? ' AND ' . $where . ' ' : '')
         . ' ORDER BY ' . $order . ' LIMIT ' . (int)$limit . ' OFFSET ' . (int)$offset;
    $st = $pdo->prepare($sql);
    $st->execute($args);
    return $st->fetchAll();
}

if ($action === 'index' || $action === 'list') {
    $q = trim((string)($_GET['q'] ?? ''));
    $cat = trim((string)($_GET['category'] ?? ''));
    $where = [];
    $args = [];
    if ($q !== '') {
        $where[] = '(p.name LIKE ? OR p.summary LIKE ? OR p.author_name LIKE ? OR p.id LIKE ?)';
        $like = '%' . $q . '%';
        array_push($args, $like, $like, $like, $like);
    }
    if ($cat !== '' && $cat !== 'all') {
        $where[] = 'p.category = ?';
        $args[] = $cat;
    }
    $whereSql = implode(' AND ', $where);
    $limit = min(200, max(1, (int)($_GET['limit'] ?? 100)));
    $offset = max(0, (int)($_GET['offset'] ?? 0));
    $rows = plugin_latest_rows($pdo, $whereSql, $args, 'p.updated_at DESC, p.id ASC', $limit, $offset);

    $items = [];
    foreach ($rows as $r) $items[] = plugin_row_to_item($r, $action === 'list');

    if ($action === 'index') {
        // 撤回信息：客户端据此禁用被下架的版本 / 自动卸载被整插件封禁的插件
        $revoked = [];
        try {
            $rs = $pdo->query('SELECT plugin_id, version, review_note, reviewed_at FROM plugin_versions WHERE status = 3 ORDER BY reviewed_at DESC, id DESC LIMIT 500');
            foreach ($rs->fetchAll() as $r) {
                $revoked[] = [
                    'id'      => (string)$r['plugin_id'],
                    'version' => (string)$r['version'],
                    'reason'  => (string)($r['review_note'] ?? ''),
                    'at'      => $r['reviewed_at'] ?? null,
                ];
            }
        } catch (Throwable $e) { }
        $blocked = [];
        try {
            $bs = $pdo->query('SELECT id, status_note, updated_at FROM plugins WHERE status = 0');
            foreach ($bs->fetchAll() as $r) {
                $blocked[] = [
                    'id'     => (string)$r['id'],
                    'reason' => (string)($r['status_note'] ?? ''),
                    'at'     => $r['updated_at'] ?? null,
                ];
            }
        } catch (Throwable $e) { }
        echo json_encode(['ok' => true, 'updatedAt' => date('c'), 'plugins' => $items, 'revoked' => $revoked, 'blocked' => $blocked], JSON_UNESCAPED_UNICODE);
        exit;
    }

    $total = count($items);
    try {
        $cntSql = 'SELECT COUNT(*) FROM plugins p WHERE p.status = 1 AND EXISTS (SELECT 1 FROM plugin_versions v WHERE v.plugin_id = p.id AND v.status = 1)'
                . ($whereSql !== '' ? ' AND ' . $whereSql : '');
        $st = $pdo->prepare($cntSql);
        $st->execute($args);
        $total = (int)$st->fetchColumn();
    } catch (Throwable $e) { }
    echo json_encode(['ok' => true, 'total' => $total, 'items' => $items], JSON_UNESCAPED_UNICODE);
    exit;
}

if ($action === 'detail') {
    $id = (string)($_GET['id'] ?? '');
    if (!preg_match('/^[a-z0-9][a-z0-9._-]{2,63}$/', $id)) {
        http_response_code(400);
        echo json_encode(['ok' => false, 'error' => 'bad_id']);
        exit;
    }
    $rows = plugin_latest_rows($pdo, 'p.id = ?', [$id], 'p.updated_at DESC', 1);
    if (empty($rows)) {
        http_response_code(404);
        echo json_encode(['ok' => false, 'error' => 'not_found']);
        exit;
    }
    $item = plugin_row_to_item($rows[0], true);
    unset($item['versions']);
    // 已上架版本历史
    $st = $pdo->prepare(
        'SELECT version, min_app_version, changelog, readme, permissions, tool_json, page_entry,
                file_size, sha256, sig, reviewed_at AS published_at
         FROM plugin_versions WHERE plugin_id = ? AND status = 1 ORDER BY id DESC LIMIT 50'
    );
    $st->execute([$id]);
    $vers = [];
    foreach ($st->fetchAll() as $v) {
        $vers[] = [
            'version'       => (string)$v['version'],
            'minAppVersion' => (string)$v['min_app_version'],
            'size'          => (int)$v['file_size'],
            'sha256'        => (string)$v['sha256'],
            'sig'           => (string)($v['sig'] ?? ''),
            'changelog'     => (string)($v['changelog'] ?? ''),
            'permissions'   => json_decode((string)$v['permissions'], true) ?: [],
            'publishedAt'   => $v['published_at'],
        ];
    }
    $item['versions'] = $vers;
    echo json_encode(['ok' => true, 'plugin' => $item], JSON_UNESCAPED_UNICODE);
    exit;
}

if ($action === 'download') {
    $id = (string)($_GET['id'] ?? '');
    $ver = (string)($_GET['version'] ?? '');
    if (!preg_match('/^[a-z0-9][a-z0-9._-]{2,63}$/', $id) ||
        !preg_match('/^[0-9A-Za-z][0-9A-Za-z.+_-]{0,31}$/', $ver)) {
        http_response_code(400);
        echo json_encode(['ok' => false, 'error' => 'bad_params']);
        exit;
    }
    $st = $pdo->prepare(
        'SELECT v.file_name, v.file_size, v.sha256
         FROM plugin_versions v JOIN plugins p ON p.id = v.plugin_id
         WHERE v.plugin_id = ? AND v.version = ? AND v.status = 1 AND p.status = 1 LIMIT 1'
    );
    $st->execute([$id, $ver]);
    $row = $st->fetch();
    if (!$row) {
        http_response_code(404);
        echo json_encode(['ok' => false, 'error' => 'not_found']);
        exit;
    }
    $path = plugin_zip_path($id, $ver);
    if (!is_file($path)) {
        http_response_code(404);
        echo json_encode(['ok' => false, 'error' => 'file_missing']);
        exit;
    }
    try { $pdo->prepare('UPDATE plugins SET downloads = downloads + 1 WHERE id = ?')->execute([$id]); } catch (Throwable $e) { }

    while (ob_get_level() > 0) ob_end_clean();
    header('Content-Type: application/zip');
    header('Content-Length: ' . filesize($path));
    header('Content-Disposition: attachment; filename="' . $id . '-' . $ver . '.zip"');
    header('X-Content-Sha256: ' . (string)$row['sha256']);
    header('Cache-Control: public, max-age=300');
    readfile($path);
    exit;
}

if ($action === 'report') {
    if (($_SERVER['REQUEST_METHOD'] ?? '') !== 'POST') {
        api_out(405, ['ok' => false, 'error' => 'method_not_allowed', 'message' => '请使用 POST 提交举报']);
    }
    if ($rawBody === null) $rawBody = (string)file_get_contents('php://input');
    $body = json_decode($rawBody, true);
    if (!is_array($body)) $body = [];
    if (empty($body)) $body = $_POST;

    $token  = trim((string)($body['token'] ?? $_GET['token'] ?? ''));
    $id     = trim((string)($body['id'] ?? ''));
    $ver    = trim((string)($body['version'] ?? ''));
    $reason = trim((string)($body['reason'] ?? 'other'));
    $detail = trim((string)($body['detail'] ?? ''));

    // 校验 token（无效时 api_require_active_user 直接输出 401/403）
    $u = api_require_active_user($pdo, $token);

    if (!preg_match('/^[a-z0-9][a-z0-9._-]{2,63}$/', $id)) {
        api_out(400, ['ok' => false, 'error' => 'bad_id', 'message' => '插件 ID 不合法']);
    }
    $reasons = plugin_report_reasons();
    if (!isset($reasons[$reason])) $reason = 'other';
    if (function_exists('mb_substr')) $detail = mb_substr($detail, 0, 500, 'UTF-8'); else $detail = substr($detail, 0, 500);
    if (strlen($ver) > 32 || !preg_match('/^[0-9A-Za-z.+_-]*$/', $ver)) $ver = '';

    // 插件必须存在（任意状态都允许举报：已下架的也可能继续被举报）
    $st = $pdo->prepare('SELECT id FROM plugins WHERE id = ? LIMIT 1');
    $st->execute([$id]);
    if (!$st->fetch()) {
        api_out(404, ['ok' => false, 'error' => 'not_found', 'message' => '插件不存在']);
    }

    $uid = (int)$u['id'];
    $uname = (string)($u['username'] ?? '');
    // 同一账号对同一插件 24 小时内只记一次
    try {
        $st = $pdo->prepare('SELECT id FROM plugin_reports WHERE plugin_id = ? AND user_id = ? AND created_at > DATE_SUB(NOW(), INTERVAL 1 DAY) LIMIT 1');
        $st->execute([$id, $uid]);
        if ($st->fetch()) {
            api_out(200, ['ok' => true, 'duplicate' => true]);
        }
    } catch (Throwable $e) { }

    try {
        $st = $pdo->prepare('INSERT INTO plugin_reports (plugin_id, version, user_id, username, reason, detail, status, created_at) VALUES (?, ?, ?, ?, ?, ?, 0, NOW())');
        $st->execute([$id, $ver, $uid, $uname, $reason, $detail]);
        api_out(200, ['ok' => true, 'duplicate' => false]);
    } catch (Throwable $e) {
        api_out(500, ['ok' => false, 'error' => 'insert_failed', 'message' => '提交举报失败，请稍后重试']);
    }
}

http_response_code(400);
echo json_encode(['ok' => false, 'error' => 'unknown_action']);
