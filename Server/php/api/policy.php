<?php
/**
 * GET /api/policy?doc=privacy|terms
 *
 * 政策正文（隐私政策 / 用户协议）的统一出口。
 *
 * 为什么不在客户端直连 GitHub：
 *   国内访问 raw.githubusercontent.com 经常超时，而我们的服务器又只有 IP、没有域名，
 *   没法把正文直接托管在服务器之外的稳定地址上。所以：
 *       GitHub 仓库（Magpie0817/imag-privacy）→ 本接口转存 + 缓存 → 客户端拉取。
 *
 * 缓存策略：
 *   · 默认 10 分钟内直接用缓存，不重复打 GitHub；
 *   · 缓存过期或不存在时才去拉，拉失败仍然返回旧缓存（有 cache 就永远有正文）；
 *   · 再没有就退回随服务器一起部署的 policy/<doc>.json。
 *
 * 手动刷新（后台改完政策想立刻生效）：
 *   /api/policy?doc=privacy&refresh=1&key=<ADMIN_PASSWORD>
 *
 * 可选环境变量：
 *   IMAG_POLICY_REMOTE  GitHub raw 的目录地址（默认见下方默认值）
 *   IMAG_POLICY_CACHE   缓存目录（默认系统临时目录，不可写时退回 php/policy_cache）
 *   IMAG_POLICY_TTL     缓存秒数（默认 600）
 *
 * 返回：{ ok, doc, title, version, updated, blocks:[{k,t}], source, fetchedAt }
 *   blocks 里 k = h(小标题) / p(段落) / l(列表项)，t = 文本
 *   客户端也支持 ?version=2026-11-07 这种「我已有这一版」的短路：内容一致时只回 { ok, changed:false }
 */
require_once __DIR__ . '/../config.php';

header('Content-Type: application/json; charset=utf-8');
header('Access-Control-Allow-Origin: *');
header('Cache-Control: public, max-age=600');

define('IMAG_POLICY_DEFAULT_REMOTE', 'https://raw.githubusercontent.com/Magpie0817/imag-privacy/main/policy');

function imag_policy_json(array $data, int $code = 200): void
{
    http_response_code($code);
    echo json_encode($data, JSON_UNESCAPED_UNICODE | JSON_UNESCAPED_SLASHES);
    exit;
}

/** 缓存目录：优先环境变量，其次系统临时目录，最后 php/policy_cache。 */
function imag_policy_cache_dir(): string
{
    $env = imag_env('IMAG_POLICY_CACHE', '');
    $candidates = [];
    if ($env !== '') $candidates[] = $env;
    $candidates[] = rtrim(sys_get_temp_dir(), '/\\') . '/imag_policy';
    $candidates[] = __DIR__ . '/../policy_cache';

    foreach ($candidates as $dir) {
        if (!is_dir($dir)) @mkdir($dir, 0755, true);
        if (is_dir($dir) && is_writable($dir)) return rtrim($dir, '/\\');
    }
    return rtrim($candidates[count($candidates) - 1], '/\\');
}

/** 取一个 URL 的正文；curl 不可用时退回 file_get_contents。失败返回 null。 */
function imag_policy_http_get(string $url, int $timeout = 6): ?string
{
    if (function_exists('curl_init')) {
        $ch = curl_init($url);
        curl_setopt_array($ch, [
            CURLOPT_RETURNTRANSFER => true,
            CURLOPT_FOLLOWLOCATION => true,
            CURLOPT_MAXREDIRS      => 3,
            CURLOPT_TIMEOUT        => $timeout,
            CURLOPT_CONNECTTIMEOUT => $timeout,
            CURLOPT_USERAGENT      => 'iMag-Server/1.0 (+policy sync)',
            CURLOPT_SSL_VERIFYPEER => true,
        ]);
        $body = curl_exec($ch);
        $code = (int)curl_getinfo($ch, CURLINFO_HTTP_CODE);
        curl_close($ch);
        if (is_string($body) && $body !== '' && $code >= 200 && $code < 300) return $body;
        return null;
    }

    $ctx = stream_context_create([
        'http'  => ['timeout' => $timeout, 'user_agent' => 'iMag-Server/1.0 (+policy sync)'],
        'https' => ['timeout' => $timeout],
    ]);
    $body = @file_get_contents($url, false, $ctx);
    return is_string($body) && $body !== '' ? $body : null;
}

/** 解析并校验政策 JSON；不合格返回 null（避免把半截/错误页面当成政策发出去）。 */
function imag_policy_parse(?string $json): ?array
{
    if (!is_string($json) || $json === '') return null;

    // 个别静态托管会带 UTF-8 BOM，json_decode 遇到 BOM 会直接失败
    $json = ltrim($json, "\xEF\xBB\xBF");

    $data = json_decode($json, true);
    if (!is_array($data)) return null;
    if (!isset($data['version']) || !is_string($data['version']) || $data['version'] === '') return null;
    if (!isset($data['blocks']) || !is_array($data['blocks']) || count($data['blocks']) === 0) return null;

    $blocks = [];
    foreach ($data['blocks'] as $b) {
        if (!is_array($b)) continue;
        $t = isset($b['t']) && is_string($b['t']) ? trim($b['t']) : '';
        if ($t === '') continue;
        $k = isset($b['k']) && is_string($b['k']) ? $b['k'] : 'p';
        if (!in_array($k, ['h', 'p', 'l'], true)) $k = 'p';
        $blocks[] = ['k' => $k, 't' => $t];
    }
    if (count($blocks) === 0) return null;

    return [
        'doc'     => isset($data['doc']) && is_string($data['doc']) ? $data['doc'] : '',
        'title'   => isset($data['title']) && is_string($data['title']) && $data['title'] !== ''
            ? $data['title'] : 'iMag 政策',
        'version' => $data['version'],
        'updated' => isset($data['updated']) && is_string($data['updated']) && $data['updated'] !== ''
            ? $data['updated'] : $data['version'],
        'blocks'  => $blocks,
    ];
}

// ---- 入参 ----

$doc = isset($_GET['doc']) ? strtolower(trim((string)$_GET['doc'])) : 'privacy';
if (!in_array($doc, ['privacy', 'terms'], true)) {
    imag_policy_json(['ok' => false, 'error' => 'bad_doc', 'message' => 'doc 只能是 privacy 或 terms'], 400);
}

$wantVersion = isset($_GET['version']) ? trim((string)$_GET['version']) : '';

$remoteBase = rtrim(imag_env('IMAG_POLICY_REMOTE', IMAG_POLICY_DEFAULT_REMOTE), '/');
$ttl        = (int)imag_env('IMAG_POLICY_TTL', '600');
if ($ttl <= 0) $ttl = 600;

$cacheDir  = imag_policy_cache_dir();
$cacheFile = $cacheDir . '/policy_' . $doc . '.json';
$bundled   = __DIR__ . '/../policy/' . $doc . '.json';

// 手动刷新要带后台密码，避免被人反复触发放大请求
$force = isset($_GET['refresh']) && (string)($_GET['refresh']) !== '' && (string)$_GET['refresh'] !== '0'
    && hash_equals(ADMIN_PASSWORD, isset($_GET['key']) ? (string)$_GET['key'] : '');

$cached = null;
$cachedAt = 0;
if (is_file($cacheFile)) {
    $cachedAt = (int)@filemtime($cacheFile);
    $cached = imag_policy_parse((string)@file_get_contents($cacheFile));
}

// ---- 需要时向 GitHub 拉一次 ----

$stale = $cached === null || (time() - $cachedAt) > $ttl;
if ($stale || $force) {
    $remoteUrl = $remoteBase . '/' . $doc . '.json';
    // 强制刷新时加一个查询串，绕开 GitHub 前端的缓存
    $body = imag_policy_http_get($force ? $remoteUrl . '?t=' . time() : $remoteUrl);
    $fresh = imag_policy_parse($body);

    if ($fresh !== null) {
        $fresh['doc'] = $doc;
        @file_put_contents($cacheFile, json_encode($fresh, JSON_UNESCAPED_UNICODE | JSON_UNESCAPED_SLASHES), LOCK_EX);
        $cached = $fresh;
        $cachedAt = time();
        $source = 'github';
    } else {
        // 拉不到就继续用旧缓存，行为对客户端完全透明
        $source = $cached !== null ? 'cache' : '';
    }
} else {
    $source = 'cache';
}

if ($cached === null && is_file($bundled)) {
    $cached = imag_policy_parse((string)@file_get_contents($bundled));
    $source = 'bundled';
}

if ($cached === null) {
    imag_policy_json([
        'ok'      => false,
        'error'   => 'unavailable',
        'message' => '暂时取不到政策正文，客户端请使用内置文本',
    ], 503);
}

// ---- 输出 ----

header('X-Policy-Source: ' . ($source === '' ? 'unknown' : $source));

if ($wantVersion !== '' && $wantVersion === (string)$cached['version']) {
    imag_policy_json([
        'ok'      => true,
        'doc'     => $doc,
        'version' => $cached['version'],
        'changed' => false,
    ]);
}

imag_policy_json([
    'ok'        => true,
    'doc'       => $doc,
    'title'     => $cached['title'],
    'version'   => $cached['version'],
    'updated'   => $cached['updated'],
    'blocks'    => $cached['blocks'],
    'source'    => $source,
    'fetchedAt' => date('c', $cachedAt > 0 ? $cachedAt : time()),
]);
