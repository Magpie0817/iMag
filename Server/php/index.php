<?php
/**
 * 服务状态页（根路径 /）。
 *
 * 作用：Apache 的目录浏览默认关闭，/var/www/html 下若没有 index 文件，
 * 访问根路径就会返回 403 Forbidden —— 看起来像"服务挂了"，实则只是没有首页。
 * 这里给一个只读的 JSON 状态页，方便快速自检。
 */
header('Content-Type: application/json; charset=utf-8');
header('Access-Control-Allow-Origin: *');

$checks = [];

// 数据库连通性
try {
    require_once __DIR__ . '/lib/db.php';        // 连不上会直接 500 + db_unavailable
    $checks['database'] = 'ok';

    try {
        $n = (int)$pdo->query('SELECT COUNT(*) FROM releases')->fetchColumn();
        $checks['releases_rows'] = $n;
    } catch (Throwable $e) {
        $checks['releases_rows'] = 'table_missing';
    }
} catch (Throwable $e) {
    // db.php 内部已经输出并 exit，这里只是兜底
    $checks['database'] = 'fail';
}

// 基带对照文件（与后台「基带管理」、/api/baseband 使用同一路径，见 config.php 的 imag_basebands_path）
$baseband = BASEBANDS_FILE;
$checks['basebands_path'] = $baseband;
$checks['basebands_file'] = is_file($baseband)
    ? (filesize($baseband) . ' bytes' . (is_writable($baseband) ? ', writable' : ', readonly'))
    : 'missing';

echo json_encode([
    'service'   => 'iMag API',
    'status'    => 'ok',
    'time'      => date('c'),
    'php'       => PHP_VERSION,
    'checks'    => $checks,
    'endpoints' => [
        'GET  /api/update?current=<版本>',
        'GET  /api/devices',
        'GET  /api/baseband',
        'GET  /api/inspection?ecid=<ECID>',
        'POST /api/inspection',
        'POST /api/crash',
        'POST /api/sign   （Apple ID 证书代办，需配置 IMAG_SIGN_SERVICE）',
        'GET  /admin/  （后台，需登录）',
    ],
], JSON_UNESCAPED_UNICODE | JSON_PRETTY_PRINT);
