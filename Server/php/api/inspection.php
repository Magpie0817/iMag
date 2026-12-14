<?php
/**
 * 验机数据上传 / 下载（以 ECID 为主键区分设备）。
 *
 *  GET  /api/inspection?ecid=XXXX  返回该设备历史验机记录（无记录 → 404）
 *  POST /api/inspection  body: {"ecid":"...","data":{...}}  存入 inspections 表（按 ECID 覆盖更新）
 *
 * 数据落在 MySQL（与设备配置 / 发布记录同一库）。客户端每次连接设备时：
 * 先 GET 取历史基线 → 比对当前快照 → 再 POST 上传当前快照。
 */
require_once __DIR__ . '/../lib/db.php';
header('Access-Control-Allow-Origin: *');

// 确保表存在（兼容已初始化的旧库，无需重新跑 init.sql）
$pdo->exec(
    'CREATE TABLE IF NOT EXISTS inspections (
        ecid        VARCHAR(64)  PRIMARY KEY,
        data        JSON         NOT NULL,
        received_at TIMESTAMP DEFAULT CURRENT_TIMESTAMP ON UPDATE CURRENT_TIMESTAMP
    ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4'
);

function safe_ecid($e) {
    $e = preg_replace('/[^A-Za-z0-9]/', '', (string)($e ?? ''));
    return $e === '' ? null : substr($e, 0, 64);
}

if ($_SERVER['REQUEST_METHOD'] === 'GET') {
    $ecid = safe_ecid($_GET['ecid'] ?? '');
    if ($ecid === null) {
        http_response_code(400);
        echo json_encode(['error' => 'bad_ecid']);
        exit;
    }
    $stmt = $pdo->prepare('SELECT data, received_at FROM inspections WHERE ecid = ?');
    $stmt->execute([$ecid]);
    $row = $stmt->fetch();
    if (!$row) {
        http_response_code(404);
        echo json_encode(['error' => 'not_found']);
        exit;
    }
    $dataObj = json_decode($row['data']);
    if (!is_object($dataObj)) $dataObj = new stdClass();
    header('Content-Type: application/json; charset=utf-8');
    echo json_encode([
        'ecid'       => $ecid,
        'data'       => $dataObj,
        'receivedAt' => $row['received_at'],
    ], JSON_UNESCAPED_UNICODE);
    exit;
}

if ($_SERVER['REQUEST_METHOD'] === 'POST') {
    $raw = (string)file_get_contents('php://input');
    $data = json_decode($raw, true);
    if (!is_array($data) || empty($data['ecid']) || !isset($data['data']) || !is_array($data['data'])) {
        http_response_code(400);
        echo json_encode(['error' => 'bad_payload']);
        exit;
    }
    $ecid = safe_ecid($data['ecid']);
    if ($ecid === null) {
        http_response_code(400);
        echo json_encode(['error' => 'bad_ecid']);
        exit;
    }
    $json = json_encode($data['data'], JSON_UNESCAPED_UNICODE);

    // 换件分析数据源：每次覆盖前，把旧的快照搬进历史表。
    // 后台「数据看板」据此统计哪些字段最常变化（同机多次验机、字段值变了 = 疑似换件/重刷）。
    try {
        $pdo->exec(
            'CREATE TABLE IF NOT EXISTS inspections_history (
                id          INT AUTO_INCREMENT PRIMARY KEY,
                ecid        VARCHAR(64) NOT NULL,
                data        JSON        NOT NULL,
                recorded_at TIMESTAMP DEFAULT CURRENT_TIMESTAMP,
                KEY idx_ecid (ecid),
                KEY idx_day (recorded_at)
            ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4'
        );
        $st = $pdo->prepare('SELECT 1 FROM inspections WHERE ecid = ?');
        $st->execute([$ecid]);
        if ($st->fetch()) {
            $pdo->prepare(
                'INSERT INTO inspections_history (ecid, data)
                 SELECT ecid, data FROM inspections WHERE ecid = ?'
            )->execute([$ecid]);
        }
    } catch (Throwable $e) {
        // 历史表失败不能影响主流程：验机本身必须继续
    }

    $pdo->prepare(
        'INSERT INTO inspections (ecid, data, received_at) VALUES (?, ?, NOW())
         ON DUPLICATE KEY UPDATE data = VALUES(data), received_at = NOW()'
    )->execute([$ecid, $json]);
    header('Content-Type: application/json; charset=utf-8');
    echo json_encode(['ok' => true, 'ecid' => $ecid]);
    exit;
}

http_response_code(405);
echo json_encode(['error' => 'method_not_allowed']);
