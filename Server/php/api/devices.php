<?php
/**
 * GET /api/devices
 * 返回当前设备配置（images + models）。客户端把它合并到内置映射表，
 * 这样旧版本程序在苹果发布新设备后也能拿到最新映射（无需发版）。
 */
require_once __DIR__ . '/../lib/db.php';

header('Content-Type: application/json; charset=utf-8');
header('Access-Control-Allow-Origin: *');

$stmt = $pdo->query('SELECT payload, updated_at FROM device_config WHERE id = 1');
$row = $stmt->fetch();

if (!$row) {
    http_response_code(404);
    echo json_encode(['error' => 'no_config']);
    exit;
}

$payload = json_decode($row['payload'], true);
if (!is_array($payload)) {
    http_response_code(500);
    echo json_encode(['error' => 'bad_payload']);
    exit;
}

$payload['updatedAt'] = $row['updated_at'];
echo json_encode($payload, JSON_UNESCAPED_UNICODE);
