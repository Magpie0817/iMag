<?php
/** 后台 · 插件审核动作（POST only，需后台登录态）：
 *  approve / reject / remove（下架版本）/ block（整插件下架）/ unblock（恢复整插件）/ report_resolve / report_ignore
 */
if (session_status() === PHP_SESSION_NONE) session_start();
require_once __DIR__ . '/../lib/db.php';
require_once __DIR__ . '/../lib/auth.php';
require_once __DIR__ . '/../lib/plugin_schema.php';
auth_require_login();
plugin_ensure_schema($pdo);

function pv_back(string $query): void
{
    header('Location: plugins.php' . ($query !== '' ? '?' . $query : ''));
    exit;
}

if ($_SERVER['REQUEST_METHOD'] !== 'POST') pv_back('');

$do     = (string)($_POST['do'] ?? '');
$note   = trim((string)($_POST['note'] ?? ''));
if (function_exists('mb_substr')) $note = mb_substr($note, 0, 400, 'UTF-8'); else $note = substr($note, 0, 400);

// 举报处理（不需要 id / version）
if ($do === 'report_resolve' || $do === 'report_ignore') {
    $rid = (int)($_POST['report_id'] ?? 0);
    try {
        $pdo->prepare('UPDATE plugin_reports SET status = ?, handled_at = ?, handled_by = ? WHERE id = ?')
            ->execute([$do === 'report_resolve' ? 1 : 2, date('Y-m-d H:i:s'), 'admin', $rid]);
        pv_back('msg=' . rawurlencode('举报已处理'));
    } catch (Throwable $e) {
        pv_back('err=' . rawurlencode('操作失败：' . $e->getMessage()));
    }
}

$pid    = (string)($_POST['id'] ?? '');
$ver    = (string)($_POST['version'] ?? '');
if (!preg_match('/^[a-z0-9][a-z0-9._-]{2,63}$/', $pid) ||
    ($do !== 'block' && $do !== 'unblock' && !preg_match('/^[0-9A-Za-z][0-9A-Za-z.+_-]{0,31}$/', $ver))) {
    pv_back('err=' . rawurlencode('参数不合法'));
}

try {
    $now = date('Y-m-d H:i:s');

    if ($do === 'block') {
        $pdo->prepare('UPDATE plugins SET status = 0, status_note = ?, updated_at = ? WHERE id = ?')
            ->execute([$note !== '' ? $note : '管理员下架', $now, $pid]);
        pv_back('msg=' . rawurlencode("已整插件下架：{$pid}（客户端同步后会自动卸载）"));
    }
    if ($do === 'unblock') {
        $pdo->prepare("UPDATE plugins SET status = 1, status_note = '', updated_at = ? WHERE id = ?")->execute([$now, $pid]);
        pv_back('msg=' . rawurlencode("已恢复上架：$pid"));
    }

    $st = $pdo->prepare('SELECT * FROM plugin_versions WHERE plugin_id = ? AND version = ? LIMIT 1');
    $st->execute([$pid, $ver]);
    $v = $st->fetch();
    if (!$v) pv_back('err=' . rawurlencode('找不到该版本'));

    switch ($do) {
        case 'approve':
            // 通过时由平台用私钥签名（id|version|sha256|size）；签名失败就不放行
            $sig = plugin_sign_version_values($pid, $ver, (string)$v['sha256'], (int)$v['file_size']);
            if ($sig === '') {
                pv_back('err=' . rawurlencode('平台签名失败：请检查服务器 OpenSSL 与签名密钥'));
            }
            $pdo->prepare('UPDATE plugin_versions SET status = 1, sig = ?, review_note = ?, reviewed_at = ?, reviewed_by = ? WHERE id = ?')
                ->execute([$sig, $note, $now, 'admin', (int)$v['id']]);
            // 把该版本的展示信息同步到插件主记录
            $pdo->prepare(
                'UPDATE plugins SET name = ?, summary = ?, description = ?, category = ?, status = 1, updated_at = ? WHERE id = ?'
            )->execute([
                (string)$v['name'], (string)$v['summary'], (string)($v['description'] ?? ''),
                (string)$v['category'], $now, $pid,
            ]);
            pv_back('msg=' . rawurlencode("已通过并签名：$pid v$ver"));

        case 'reject':
            if ($note === '') $note = '未通过审核';
            $pdo->prepare('UPDATE plugin_versions SET status = 2, review_note = ?, reviewed_at = ?, reviewed_by = ? WHERE id = ?')
                ->execute([$note, $now, 'admin', (int)$v['id']]);
            pv_back('msg=' . rawurlencode("已拒绝：$pid v$ver"));

        case 'remove':
            $pdo->prepare('UPDATE plugin_versions SET status = 3, review_note = ?, reviewed_at = ?, reviewed_by = ? WHERE id = ?')
                ->execute([$note !== '' ? $note : '管理员下架', $now, 'admin', (int)$v['id']]);
            $pdo->prepare('UPDATE plugins SET updated_at = ? WHERE id = ?')->execute([$now, $pid]);
            pv_back('msg=' . rawurlencode("已下架：$pid v$ver"));

        default:
            pv_back('err=' . rawurlencode('未知操作'));
    }
} catch (Throwable $e) {
    pv_back('err=' . rawurlencode('操作失败：' . $e->getMessage()));
}
