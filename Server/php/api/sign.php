<?php
/**
 * POST /api/sign —— Apple ID 免费开发者证书申请（服务端代办）
 *
 * 为什么必须有这一层：
 *   Apple 的登录接口要 anisette 设备数据（X-Apple-I-MD 等）和 SRP-6a 握手，
 *   二次验证还要 trust token。这一整套放进客户端，一旦设备指纹算错，
 *   Apple 会直接判定账号异常并**锁定**（连错几次就锁）。所以只能由服务器
 *   统一持有一套 anisette，客户端只过 HTTPS 拿 p12 + 描述文件。
 *
 * 本文件只做「转发 + 兜底」，真正的 Apple 登录不在这里实现：
 *   Apple 侧的东西（anisette / SRP / 开发者后台 API）需要一台能跑
 *   签名服务的主机，服务器只负责鉴权、限流、错误码归一。
 *
 * 配置（config.php / 环境变量）：
 *   IMAG_SIGN_SERVICE        上游签名服务地址（POST JSON，契约见下），未配置 = 功能关闭
 *   IMAG_SIGN_SERVICE_TOKEN  可选，转发时放在 Authorization: Bearer <token>
 *
 * 与客户端的契约（见 Services/Signing/AppleIdSignService.cs）：
 *   { action:"status" }                                   → { ok:true, configured:true|false }
 *   { action:"start",  apple_id, password }               → { ok:true, need_2fa, ticket }
 *   { action:"verify", ticket, code }                     → { ok:true, ticket }
 *   { action:"cert",   ticket, udid, device_name, bundle_id, app_name }
 *        → { ok:true, p12:"base64", p12_password, mobileprovision:"base64", team_id, expires_at }
 *   失败一律 { ok:false, error:"<code>", message:"<中文原因>" }
 *   错误码由客户端翻译（invalid_credentials / cert_limit / device_limit / …）。
 *
 * 安全说明：
 *   · 只接受 POST + JSON，只放行 status / start / verify / cert 四个 action；
 *   · 按 IP 限流，防止有人拿这个接口当密码喷洒的跳板；
 *   · 请求体里有密码，**不写任何日志**，也不回显。
 */
require_once __DIR__ . '/../config.php';

header('Content-Type: application/json; charset=utf-8');
header('Access-Control-Allow-Origin: *');
header('Cache-Control: no-store');

function imag_sign_json(array $data, int $code = 200): void
{
    http_response_code($code);
    echo json_encode($data, JSON_UNESCAPED_UNICODE | JSON_UNESCAPED_SLASHES);
    exit;
}

if (($_SERVER['REQUEST_METHOD'] ?? '') !== 'POST') {
    imag_sign_json(['ok' => false, 'error' => 'method_not_allowed', 'message' => '只接受 POST'], 405);
}

$raw = file_get_contents('php://input');
$in  = json_decode($raw === false ? '' : $raw, true);
if (!is_array($in)) {
    imag_sign_json(['ok' => false, 'error' => 'bad_request', 'message' => '请求体不是合法 JSON'], 400);
}

$action   = (string)($in['action'] ?? '');
$upstream = trim(SIGN_SERVICE_URL);
$configured = $upstream !== '';

// ---- status：让客户端在点按钮之前就知道「这功能到底开没开」 ----
// 以前没这个 action，客户端只能靠 404 猜，于是不管什么原因都显示「未开通」。
if ($action === 'status') {
    imag_sign_json([
        'ok'         => true,
        'configured' => $configured,
        'provider'   => $configured ? (parse_url($upstream, PHP_URL_HOST) ?: 'configured') : null,
        'message'    => $configured
            ? '服务端已配置 Apple ID 签名服务'
            : '服务端还没有配置 Apple ID 签名服务（IMAG_SIGN_SERVICE 为空）',
    ]);
}

if (!$configured) {
    imag_sign_json([
        'ok'      => false,
        'error'   => 'not_configured',
        'message' => '当前服务器不支持 Apple ID 签名。'
                   . '可以改用"使用证书签名"导入 .p12 与描述文件。',
    ]);
}

// ---- 只放行约定的 action ----
$allowed = ['start', 'verify', 'cert'];
if (!in_array($action, $allowed, true)) {
    imag_sign_json(['ok' => false, 'error' => 'bad_request', 'message' => '不支持的 action：' . $action], 400);
}

// ---- 限流：同 IP 10 分钟内最多 30 次（登录 + 验证码 + 申请都算） ----
if (!imag_sign_throttle(30, 600)) {
    imag_sign_json([
        'ok'      => false,
        'error'   => 'rate_limited',
        'message' => '操作太频繁，请等几分钟再试',
    ], 429);
}

if (!function_exists('curl_init')) {
    imag_sign_json([
        'ok'      => false,
        'error'   => 'server_error',
        'message' => '服务器缺少 php-curl 扩展，无法转发签名请求',
    ], 500);
}

// ---- 转发 ----
$headers = ['Content-Type: application/json', 'Accept: application/json'];
if (SIGN_SERVICE_TOKEN !== '') {
    $headers[] = 'Authorization: Bearer ' . SIGN_SERVICE_TOKEN;
}
$headers[] = 'X-Imag-Action: ' . $action;

$ch = curl_init(rtrim($upstream, '/'));
curl_setopt_array($ch, [
    CURLOPT_POST           => true,
    CURLOPT_POSTFIELDS     => $raw,          // 原样转发，不在中间层解析密码
    CURLOPT_HTTPHEADER     => $headers,
    CURLOPT_RETURNTRANSFER => true,
    CURLOPT_CONNECTTIMEOUT => 10,
    CURLOPT_TIMEOUT        => 90,            // 申请证书要注册设备 / 建证书 / 生成描述文件，慢
    CURLOPT_FOLLOWLOCATION => false,
]);
$body = curl_exec($ch);
$err  = curl_error($ch);
$code = (int)curl_getinfo($ch, CURLINFO_HTTP_CODE);
curl_close($ch);

if ($body === false) {
    error_log('[sign] upstream error: ' . $err);
    imag_sign_json([
        'ok'      => false,
        'error'   => 'upstream_unreachable',
        'message' => '签名服务连接失败，请稍后重试',
    ], 502);
}

$json = json_decode($body, true);
if (!is_array($json)) {
    error_log('[sign] upstream bad response: HTTP ' . $code);
    imag_sign_json([
        'ok'      => false,
        'error'   => 'upstream_bad_response',
        'message' => '签名服务返回了无法识别的内容（HTTP ' . $code . '）',
    ], 502);
}

// 上游自己带了错误码就照原样回；只补齐 HTTP 状态，方便排查。
http_response_code($code >= 400 && $code < 600 ? $code : 200);
echo json_encode($json, JSON_UNESCAPED_UNICODE | JSON_UNESCAPED_SLASHES);
exit;

/**
 * 简易 IP 限流（文件计数，不依赖数据库）。
 * 返回 false 表示超限。
 */
function imag_sign_throttle(int $limit, int $window): bool
{
    $ip = $_SERVER['HTTP_X_FORWARDED_FOR'] ?? $_SERVER['REMOTE_ADDR'] ?? '0.0.0.0';
    $ip = trim(explode(',', $ip)[0]);
    if ($ip === '') $ip = '0.0.0.0';

    $dir = rtrim(sys_get_temp_dir(), '/\\') . '/imag_sign_rl';
    if (!is_dir($dir)) @mkdir($dir, 0700, true);
    if (!is_dir($dir) || !is_writable($dir)) return true;   // 目录不可写就放行，宁可少一层保护也不误伤

    $file = $dir . '/' . sha1($ip) . '.json';
    $now  = time();
    $data = ['start' => $now, 'count' => 0];
    if (is_file($file)) {
        $prev = json_decode((string)@file_get_contents($file), true);
        if (is_array($prev) && isset($prev['start'], $prev['count'])) {
            $data = ['start' => (int)$prev['start'], 'count' => (int)$prev['count']];
        }
    }
    if ($now - $data['start'] > $window) {
        $data = ['start' => $now, 'count' => 0];
    }
    $data['count']++;
    @file_put_contents($file, json_encode($data), LOCK_EX);

    return $data['count'] <= $limit;
}
