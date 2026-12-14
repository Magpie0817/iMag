<?php
/**
 * GET /api/baseband
 *
 * 返回由运营人员维护的「基带对照表」。数据以 JSON 文本形式存放在 php/basebands.json，
 * 可手填或脚本生成（文件当前可以为空 {}，客户端会回退其它数据源）。
 *
 * 文件格式（与 /api/devices 的 basebands 契约一致）：
 * {
 *   "iPhone15,2|17": "5.03.00",     // ProductType|主版本号 → 期望基带
 *   "iPhone15,2":    "5.03.00"      // 仅 ProductType 也可（命中任一即生效）
 * }
 * value 为期望基带版本字符串；文件为空 / 不存在时返回空 basebands 对象。
 */
require_once __DIR__ . '/../config.php';
header('Content-Type: application/json; charset=utf-8');
header('Access-Control-Allow-Origin: *');

$path = BASEBANDS_FILE;
if (!is_file($path)) {
    echo json_encode(['basebands' => (object)[]], JSON_UNESCAPED_UNICODE);
    exit;
}

$raw = (string)file_get_contents($path);
$decoded = json_decode($raw, true);
if (!is_array($decoded)) {
    // 文件存在但非法 JSON：返回空，避免把错误暴露给桌面客户端
    http_response_code(500);
    echo json_encode(['error' => 'bad_baseband_file'], JSON_UNESCAPED_UNICODE);
    exit;
}

// 只保留非空字符串值，过滤误填的数字 / 对象，保持与客户端 SetServerBasebands 契约一致
$out = [];
foreach ($decoded as $k => $v) {
    if (is_string($v) && $v !== '') $out[$k] = $v;
}
echo json_encode(['basebands' => (object)$out], JSON_UNESCAPED_UNICODE);
