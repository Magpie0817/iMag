<?php
if (session_status() === PHP_SESSION_NONE) session_start();
require_once __DIR__ . '/../lib/db.php';
require_once __DIR__ . '/../lib/auth.php';
auth_require_login();

/**
 * 插件拦截位置的本地校验，与客户端 Services/BbverGuard.cs 用同一套规则：
 * 只放行「插件注入目录」，系统分区与用户数据区一律拒绝 —— 那里被误改可能白苹果或丢数据。
 *
 * 为什么服务端也要拦：这些路径最终会在设备上执行 mv，后台填错一次就是批量事故；
 * 客户端另有独立的一道闸，两边都不依赖对方。
 *
 * 返回 null 表示可以执行，否则返回拒绝原因。
 */
function imag_plugin_path_reason(string $path): ?string
{
    // iOS 上 /var、/etc、/tmp 都是指向 /private/... 的符号链接，先统一写法
    $canon = $path;
    if ($canon === '/var' || strpos($canon, '/var/') === 0) $canon = '/private' . $canon;
    elseif ($canon === '/etc' || strpos($canon, '/etc/') === 0) $canon = '/private' . $canon;
    elseif ($canon === '/tmp' || strpos($canon, '/tmp/') === 0) $canon = '/private/var' . $canon;

    $low = strtolower($canon);
    $under = function (string $root) use ($low): bool {
        return $low === $root || strpos($low, $root . '/') === 0;
    };

    // /usr 整体算系统分区，唯一例外是传统越狱的注入目录
    if ($under('/usr/lib/tweakinject')) return null;

    $systemRoots = ['/system', '/private/preboot', '/bin', '/sbin', '/usr', '/private/etc',
        '/applications', '/developer', '/cores', '/appleinternal',
        '/private/var/staged_system_apps', '/dev', '/proc', '/sys'];
    foreach ($systemRoots as $root) {
        if ($under($root)) return '位于系统分区';
    }

    $userDataRoots = ['/private/var/mobile', '/private/var/root', '/private/var/keychains',
        '/private/var/containers', '/private/var/db', '/private/var/preferences',
        '/private/var/protected', '/private/var/managed preferences',
        '/private/var/stash', '/private/var/backups'];
    $tweakHostRoots = ['/private/var/containers/bundle/tweaksupport'];
    $inTweakHost = false;
    foreach ($tweakHostRoots as $root) {
        if ($under($root)) { $inTweakHost = true; break; }
    }
    if (!$inTweakHost) {
        foreach ($userDataRoots as $root) {
            if ($under($root)) return '位于用户数据区';
        }
    }

    // 只看结尾：rootless 在 /var/jb 下、roothide 在容器区，目录结构都是这三套之一
    foreach (['/library/mobilesubstrate/dynamiclibraries', '/library/tweakinject', '/usr/lib/tweakinject'] as $suffix) {
        if (substr($low, -strlen($suffix)) === $suffix) return null;
        if (strpos($low, $suffix . '/') !== false) return null;
    }

    return '不在插件注入目录内';
}

if ($_SERVER['REQUEST_METHOD'] === 'POST') {
    $raw = (string)($_POST['payload'] ?? '');
    $data = json_decode($raw, true);

    if (!is_array($data) || !isset($data['images']) || !isset($data['models'])) {
        header('Location: dashboard.php?derr=1');
        exit;
    }

    // 插件拦截位置会被拼进设备上的 shell 脚本，入库前过滤：
    // ① 语法：绝对路径、无引号 / $ / 反引号 / 反斜杠 / 通配符 / 命令分隔符 / 路径穿越；
    // ② 位置：只留插件注入目录，系统分区与用户数据区一律拒收。
    $blocked = 0;
    if (isset($data['bbver']['paths']) && is_array($data['bbver']['paths'])) {
        $clean = [];
        foreach ($data['bbver']['paths'] as $p) {
            if (!is_string($p)) continue;
            $p = trim($p);
            if ($p === '' || $p[0] !== '/' || strlen($p) > 400) { $blocked++; continue; }

            $unsafe = ["\"", "'", '`', '$', '\\', '*', '?', '[', ']', '{', '}', '(', ')',
                       '<', '>', ';', '|', '&', '!', '#', "\n", "\r", "\t"];
            $hit = false;
            foreach ($unsafe as $ch) {
                if (strpos($p, $ch) !== false) { $hit = true; break; }
            }
            if ($hit) { $blocked++; continue; }

            if (preg_match('#(^|/)\.\.?(/|$)#', $p)) { $blocked++; continue; }

            $reason = imag_plugin_path_reason($p);
            if ($reason !== null) { $blocked++; continue; }

            if (!in_array($p, $clean, true)) $clean[] = $p;
        }
        if ($clean) {
            $data['bbver']['paths'] = $clean;
        } else {
            unset($data['bbver']['paths']);
            if (empty($data['bbver'])) unset($data['bbver']);
        }
    }

    $json = json_encode($data, JSON_UNESCAPED_UNICODE | JSON_PRETTY_PRINT);
    $pdo->prepare(
        'INSERT INTO device_config (id, payload, updated_at)
         VALUES (1, ?, NOW())
         ON DUPLICATE KEY UPDATE payload = VALUES(payload), updated_at = NOW()'
    )->execute([$json]);

    header('Location: dashboard.php?ok=1' . ($blocked > 0 ? '&blk=' . $blocked : ''));
    exit;
}

header('Location: dashboard.php');
