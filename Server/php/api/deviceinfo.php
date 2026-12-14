<?php
/**
 * 按序列号 / ECID 查设备信息（恢复模式下用）。
 *
 *   GET /api/deviceinfo?serial=F78LXRNXFR8F
 *   GET /api/deviceinfo?ecid=4159610569672
 *   → {ok:true, found:true, productType:"iPhone5,4", productVersion:"10.3.3", marketingName:"...", buildVersion:"...", serial:"...", lastSeen:"..."}
 *
 * 数据来自客户端正常模式上传的验机快照（inspections 表，data 为 JSON）。
 * 恢复模式下 irecovery 只能拿到 CPID/BDID/ECID/SRNM/MODE，没有 PRODUCT（机型），
 * 所以拿序列号回服务器查是最可靠的方式。
 */
require_once __DIR__ . '/../lib/db.php';
header('Content-Type: application/json; charset=utf-8');
header('Access-Control-Allow-Origin: *');

function out(int $code, array $data): void
{
    http_response_code($code);
    echo json_encode($data, JSON_UNESCAPED_UNICODE);
    exit;
}

$serial = strtoupper(trim((string)($_GET['serial'] ?? '')));
$ecid   = trim((string)($_GET['ecid'] ?? ''));

if ($serial === '' && $ecid === '') out(400, ['error' => 'bad_params']);

// 表可能还没建（全新部署）
try {
    $pdo->query('SELECT 1 FROM inspections LIMIT 1');
} catch (Throwable $e) {
    out(200, ['ok' => true, 'found' => false]);
}

$row = null;

if ($serial !== '') {
    // 序列号：忽略大小写与空格
    $stmt = $pdo->prepare(
        "SELECT data, received_at FROM inspections
         WHERE UPPER(TRIM(JSON_UNQUOTE(JSON_EXTRACT(data, '$.SerialNumber')))) = ?
         ORDER BY received_at DESC LIMIT 1"
    );
    $stmt->execute([$serial]);
    $row = $stmt->fetch();
}

if (!$row && $ecid !== '') {
    // ECID：库里可能存成 0x... 或纯十进制，统一按十进制/十六进制各试一次
    $candidates = [$ecid];
    if (stripos($ecid, '0x') === 0) {
        $hex = substr($ecid, 2);
        if (ctype_xdigit($hex)) $candidates[] = (string)hexdec($hex);
    } else {
        $candidates[] = '0x' . strtoupper(dechex((int)$ecid));
        $candidates[] = '0x' . strtoupper(dechex((int)$ecid));
    }
    foreach (array_unique($candidates) as $c) {
        $stmt = $pdo->prepare(
            "SELECT data, received_at FROM inspections
             WHERE UPPER(TRIM(JSON_UNQUOTE(JSON_EXTRACT(data, '$.Ecid')))) = UPPER(TRIM(?))
             ORDER BY received_at DESC LIMIT 1"
        );
        $stmt->execute([$c]);
        $row = $stmt->fetch();
        if ($row) break;
    }
}

if (!$row) out(200, ['ok' => true, 'found' => false]);

$data = json_decode($row['data'], true);
if (!is_array($data)) out(200, ['ok' => true, 'found' => false]);

out(200, [
    'ok'            => true,
    'found'         => true,
    'productType'   => $data['ProductType']   ?? null,
    'productVersion'=> $data['ProductVersion'] ?? null,
    'buildVersion'  => $data['BuildVersion']  ?? null,
    // 上次正常模式连接时读到的 iBoot 版本。客户端拿它和当前 SRTG 比对：
    // 一致才说明这期间没刷过机，productVersion 才可信。
    'firmwareVersion' => $data['FirmwareVersion'] ?? ($data['Srtg'] ?? null),
    'marketingName' => $data['MarketingName'] ?? null,
    'serial'        => $data['SerialNumber']  ?? null,
    'ecid'          => $data['Ecid']          ?? null,
    'lastSeen'      => $row['received_at']    ?? null,
]);
