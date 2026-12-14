<?php
/**
 * 固件解密密钥中转：客户端制作 SSH ramdisk 时取 IV/Key。
 *
 *  GET /api/fwkeys?device=iPhone3,1&buildid=11D257&version=7.1.2
 *      → {"ok":true,"keys":{"iBSS":{"iv":"...","key":"..."},...}}
 *
 * 数据来源：theapplewiki 有 Cloudflare JS 挑战，本容器没有 Python/Chromium，
 * 所以抓取在宿主机的 fwkeysd 守护进程里做（172.17.0.1:8788，token 校验），
 * 结果落 /var/lib/imag-data/fwkeys/{device}__{build}.json（同一个挂载卷）。
 * 命中缓存直接读文件，不碰网络；密钥是永久静态数据，抓一次终身有效。
 */
header('Access-Control-Allow-Origin: *');
header('Content-Type: application/json; charset=utf-8');
set_time_limit(200);

const DATA_DIR = '/var/lib/imag-data';
// docker compose 网络 server_default 的网关（容器 → 宿主机）；换 compose 项目名时按
// `docker inspect server-web-1 --format '{{range .NetworkSettings.Networks}}{{.Gateway}}{{end}}'` 改
const DAEMON   = 'http://172.20.0.1:8788/keys';

function respond(int $code, array $payload): void
{
    http_response_code($code);
    echo json_encode($payload, JSON_UNESCAPED_UNICODE);
    exit;
}

if (($_SERVER['REQUEST_METHOD'] ?? 'GET') !== 'GET') {
    respond(405, ['ok' => false, 'error' => 'method_not_allowed']);
}

$device  = trim((string)($_GET['device'] ?? ''));
$buildid = trim((string)($_GET['buildid'] ?? ''));
$version = trim((string)($_GET['version'] ?? ''));

if ($device === '' || $buildid === '' ||
    strlen($device) > 32 || strlen($buildid) > 16 ||
    !preg_match('/^[A-Za-z0-9,]+$/', $device) ||
    !preg_match('/^[A-Za-z0-9]+$/', $buildid) ||
    !preg_match('/^[0-9.]*$/', $version)) {
    respond(400, ['ok' => false, 'error' => 'bad_params']);
}

$safe = static fn(string $s): string => preg_replace('/[^A-Za-z0-9,_]/', '', $s);
$cacheFile = DATA_DIR . '/fwkeys/' . $safe($device) . '__' . $safe($buildid) . '.json';

// ---- 1) 缓存文件（守护进程抓过就有）
$cached = null;
if (is_file($cacheFile)) {
    $cached = json_decode((string)@file_get_contents($cacheFile), true);
    if (is_array($cached) && !empty($cached['ok']) && !empty($cached['keys'])) {
        respond(200, ['ok' => true, 'keys' => $cached['keys'], 'cached' => true]);
    }
    if (is_array($cached) && ($cached['error'] ?? '') === 'not_listed') {
        respond(404, ['ok' => false, 'error' => 'not_listed']);
    }
}

// ---- 2) 让宿主机守护进程抓（约 10-40 秒，含 Cloudflare 挑战）
$token = @trim((string)@file_get_contents(DATA_DIR . '/fwkeys.token'));
if ($token === '') {
    respond(503, ['ok' => false, 'error' => 'fetcher_unconfigured']);
}

$url = DAEMON . '?' . http_build_query([
    'token'   => $token,
    'device'  => $device,
    'buildid' => $buildid,
    'version' => $version,
]);

$raw = false;
if (function_exists('curl_init')) {
    $ch = curl_init($url);
    curl_setopt_array($ch, [
        CURLOPT_RETURNTRANSFER => true,
        CURLOPT_CONNECTTIMEOUT => 5,
        CURLOPT_TIMEOUT        => 180,
    ]);
    $raw = curl_exec($ch);
    $code = curl_getinfo($ch, CURLINFO_HTTP_CODE);
    curl_close($ch);
    if ($raw === false || $code >= 500) {
        respond(503, ['ok' => false, 'error' => 'fetcher_unavailable']);
    }
} else {
    $ctx = stream_context_create(['http' => ['timeout' => 180, 'ignore_errors' => true]]);
    $raw = @file_get_contents($url, false, $ctx);
    if ($raw === false) {
        respond(503, ['ok' => false, 'error' => 'fetcher_unavailable']);
    }
}

$data = json_decode((string)$raw, true);
if (!is_array($data)) {
    respond(502, ['ok' => false, 'error' => 'fetcher_bad_response']);
}
if (empty($data['ok']) || empty($data['keys']) || !is_array($data['keys'])) {
    respond(404, ['ok' => false, 'error' => $data['error'] ?? 'keys_not_found']);
}

// 归一化 + 过滤格式不对的条目
$keys = [];
foreach ($data['keys'] as $component => $kv) {
    if (!is_array($kv)) continue;
    $iv  = strtolower(trim((string)($kv['iv'] ?? '')));
    $key = strtolower(trim((string)($kv['key'] ?? '')));
    if (strlen($iv) !== 32 || strlen($key) !== 64) continue;
    if (!ctype_xdigit($iv) || !ctype_xdigit($key)) continue;
    $keys[(string)$component] = ['iv' => $iv, 'key' => $key];
}
if (!$keys) {
    respond(404, ['ok' => false, 'error' => 'keys_invalid']);
}

respond(200, ['ok' => true, 'keys' => $keys, 'cached' => false]);
