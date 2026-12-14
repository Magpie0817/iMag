<?php
/**
 * 服务器配置。
 * 优先级：环境变量 > 本文件里的默认值。
 * - Docker 部署：在 docker-compose.yml 的 environment 里设置环境变量即可。
 * - 裸 PHP 服务器：直接在下面把默认值改掉，或设置系统/php.ini 环境变量。
 */
// 统一使用中国时区，使接口返回的发布时间/检查时间符合用户本地时间（而非容器默认的 UTC）。
date_default_timezone_set('Asia/Shanghai');

function imag_env(string $key, string $default): string
{
    $v = getenv($key);
    if ($v === false || $v === '') {
        // 部分环境 getenv 取不到，再试 $_ENV / $_SERVER
        $v = $_ENV[$key] ?? $_SERVER[$key] ?? '';
    }
    return $v === '' ? $default : $v;
}

// 裸机 / 宝塔部署没有名为 db 的主机，默认值用本机；
// Docker 部署由 docker-compose 的 environment 覆盖为 db，两条路都不受影响。
// （若这里仍是 'db'，裸机上 PHP 会去解析不存在的主机名，每次请求都卡到超时 —— 表现就是“响应时间太长”。）
define('DB_HOST', imag_env('DB_HOST', '127.0.0.1'));
define('DB_NAME', imag_env('DB_NAME', 'imag_server'));
define('DB_USER', imag_env('DB_USER', 'imag'));
define('DB_PASS', imag_env('DB_PASS', 'imag_pass'));
define('ADMIN_PASSWORD', imag_env('ADMIN_PASSWORD', 'changeme'));
define('BASE_URL', imag_env('BASE_URL', ''));

// ---- Apple ID 免费证书申请（/api/sign）----
// 上游签名服务地址：一台能跑 anisette + SRP + 开发者后台 API 的主机，
// 按 api/sign.php 文件头写明的 JSON 契约收发。留空 = 客户端会明确提示「未配置」，
// 而不是让用户对着 404 猜。详见 Server/php/api/sign.php。
define('SIGN_SERVICE_URL', imag_env('IMAG_SIGN_SERVICE', ''));
define('SIGN_SERVICE_TOKEN', imag_env('IMAG_SIGN_SERVICE_TOKEN', ''));
// ---- 专业验机：激活锁（FMI）查询 ----
// 上游按次计费，密钥填在环境变量 IMAG_FMI_KEY 里（裸机也可直接改下面的默认值）。
// 留空时接口仍能返回缓存结果，只是不会向上游下单 —— 界面上会明确提示未配置，
// 而不是让人对着「未知」猜。
define('FMI_API_KEY', imag_env('IMAG_FMI_KEY', ''));
// 果查查开放接口：POST 表单，api_id 固定为 8 = 苹果·ID激活锁（0.13 元/次）。
// 换服务商时 URL 与 api_id 一起改，api/fmi.php 里的字段映射也要跟着对。
define('FMI_API_URL', imag_env('IMAG_FMI_URL', 'https://open-api.51gcc.com'));
define('FMI_API_ID', imag_env('IMAG_FMI_API_ID', '8'));
// 缓存有效期：同一个标识在 48 小时内只向上游下单一次（重复查询不计费）。
define('FMI_CACHE_SECONDS', max(1, (int)imag_env('IMAG_FMI_CACHE_HOURS', '48')) * 3600);
// 单个账号每天的「真实查询」上限（缓存命中不计数），防止密钥被刷穿。
define('FMI_DAILY_LIMIT', max(1, (int)imag_env('IMAG_FMI_DAILY_LIMIT', '300')));

// 基带对照 JSON 文件路径（后台「基带管理」一键发布写入，/api/baseband 读取）。
// 解析逻辑见 imag_basebands_path()：优先 IMAG_BASEBANDS_FILE，否则依次尝试 php/ 内（docroot 内）、
// 系统临时目录，取第一个「所在目录可写」的路径，确保裸 PHP 部署下也能落到可写位置。api 与 admin 共用，结果一致。
// 想放到文档根之外（更安全）可设置 IMAG_BASEBANDS_FILE，但须确保该目录可写且未被 open_basedir / SELinux 拦截。
function imag_basebands_path(): string
{
    $env = imag_env('IMAG_BASEBANDS_FILE', '');
    $candidates = [];
    if ($env !== '') $candidates[] = $env;
    $candidates[] = __DIR__ . '/basebands.json';
    $candidates[] = sys_get_temp_dir() . '/imag_basebands.json';
    foreach ($candidates as $p) {
        $dir = dirname($p);
        if (is_dir($dir) && is_writable($dir)) return $p;
        if (!is_dir($dir)) { @mkdir($dir, 0755, true); if (is_dir($dir) && is_writable($dir)) return $p; }
    }
    return $candidates[0];
}
define('BASEBANDS_FILE', imag_basebands_path());
