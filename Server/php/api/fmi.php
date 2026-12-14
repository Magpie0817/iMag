<?php
/**
 * 专业验机：按序列号 / IMEI 查询激活锁（Find My iPhone）状态。
 *
 * 为什么必须缓存：上游按次计费（0.13 元/次）。同一台机器被反复查是常态
 * （换行重查、点两次按钮、换台电脑再查），48 小时内直接复用上次结果，
 * 既不向上游下单，也不占每日额度。
 *
 * 鉴权：仅开发者（users.can_developer = 1，或 is_admin = 1）。这是一条花钱的接口，
 * 不能靠「界面上不显示入口」来当权限 —— 入口只是壳，服务端必须自己判。
 *
 * POST /api/fmi
 *   body: { "items": ["F17R...", "3569..."], "token": "..." }
 *   → { "ok": true, "items": [ {...}, ... ],
 *       "quota": { "used": 3, "limit": 300, "remain": 297 }, "cacheHours": 48 }
 *
 * GET /api/fmi?limit=100&token=...
 *   → { "ok": true, "items": [ ... ] }        // 最近查过的记录（按查询时间倒序）
 *
 * items 单条字段：
 *   sn         规范化后的标识（大写、去掉符号）
 *   fmi        on / off / unknown
 *   statusText 开启 / 关闭 / 未知
 *   model      机型（上游能返回时才有）
 *   imei / imei2 / meid / eid
 *   cached     是否来自 48 小时缓存
 *   checkedAt  该结果的实际查询时间（Unix 秒）
 *   ageSeconds 距今多少秒（缓存项才有意义）
 *   error      失败原因（失败时才有，此时 fmi = unknown）
 */
// 响应必须是纯 JSON。任何一行 PHP 提示、任何一个文件开头的 BOM 排在 JSON 前面，
// 客户端解析就会直接失败，且报出来的是一句跟业务毫无关系的话。
// 关掉错误显示、开一层缓冲，最后交给 api_out() 统一清干净。
@ini_set('display_errors', '0');
if (ob_get_level() === 0) ob_start();

require_once __DIR__ . '/../lib/db.php';
require_once __DIR__ . '/../lib/api.php';
require_once __DIR__ . '/../lib/settings.php';

// 上游是同步查询：一批给太多会顶到 PHP / nginx 的超时（nginx 这里配的是 120s）
const FMI_BATCH_MAX   = 20;
const FMI_MIN_LEN     = 8;      // 最短的 iPod / Watch 序列号也在 10 位以上，8 位是兜底
const FMI_MAX_LEN     = 20;     // IMEI 15 位、序列号 12 位，留足余量
const FMI_HISTORY_MAX = 200;

// 批量逐个下单，默认 30 秒的 max_execution_time 不够
@set_time_limit(180);

$pdo->exec(
    'CREATE TABLE IF NOT EXISTS fmi_cache (
        sn         VARCHAR(24) PRIMARY KEY,
        fmi        VARCHAR(8)  NOT NULL DEFAULT \'unknown\',
        model      VARCHAR(96) NOT NULL DEFAULT \'\',
        payload    TEXT        NOT NULL,
        checked_at DATETIME    NOT NULL,
        hits       INT         NOT NULL DEFAULT 0,
        KEY idx_checked (checked_at)
    ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4'
);

// 每次查询（含缓存命中）都记一笔：额度按 cached = 0 AND ok = 1 统计，
// 出问题时也能从上表对出「到底向上游下了多少单」。
$pdo->exec(
    'CREATE TABLE IF NOT EXISTS fmi_logs (
        id         INT AUTO_INCREMENT PRIMARY KEY,
        user_id    INT NOT NULL,
        sn         VARCHAR(24) NOT NULL,
        fmi        VARCHAR(8)  NOT NULL DEFAULT \'\',
        cached     TINYINT NOT NULL DEFAULT 0,
        ok         TINYINT NOT NULL DEFAULT 1,
        note       VARCHAR(255) NOT NULL DEFAULT \'\',
        created_at TIMESTAMP DEFAULT CURRENT_TIMESTAMP,
        KEY idx_user_day (user_id, created_at)
    ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4'
);

// 旧库补列：失败时的诊断信息（HTTP 码、上游返回了哪一段）只有管理员能看到，
// 用于区分「确实是序列号无效」和「上游回了别的页面、我们压根没解析到」。
try { $pdo->exec("ALTER TABLE fmi_logs ADD COLUMN note VARCHAR(255) NOT NULL DEFAULT ''"); } catch (Throwable $e) { }

// ---------------------------------------------------------------- 运行时配置
// 后台「激活锁查询」页保存的值优先，没保存过才用 config.php / 环境变量的默认值。
// 这样换密钥、调额度都不需要改文件、不需要重启 PHP。
$fmiKey     = trim(imag_setting($pdo, 'fmi_api_key', FMI_API_KEY));
$fmiUrl     = trim(imag_setting($pdo, 'fmi_api_url', FMI_API_URL));
if ($fmiUrl === '') $fmiUrl = FMI_API_URL;
$fmiApiId   = trim(imag_setting($pdo, 'fmi_api_id', FMI_API_ID));
if ($fmiApiId === '') $fmiApiId = FMI_API_ID;
$fmiCacheHours = (int)imag_setting($pdo, 'fmi_cache_hours', (string)(int)(FMI_CACHE_SECONDS / 3600));
if ($fmiCacheHours < 1)   $fmiCacheHours = (int)(FMI_CACHE_SECONDS / 3600);
if ($fmiCacheHours < 1)   $fmiCacheHours = 1;
$fmiCacheSeconds = $fmiCacheHours * 3600;
$fmiDailyLimit = (int)imag_setting($pdo, 'fmi_daily_limit', (string)FMI_DAILY_LIMIT);
if ($fmiDailyLimit < 1) $fmiDailyLimit = FMI_DAILY_LIMIT;

/** 规范化标识：大写、去掉空格与符号。长度不合规返回 null（别拿去浪费一次付费调用）。 */
function fmi_norm($raw): ?string
{
    $sn = preg_replace('/[^A-Za-z0-9]/', '', (string)$raw);
    if (!is_string($sn)) return null;
    $sn = strtoupper($sn);
    $len = strlen($sn);
    if ($len < FMI_MIN_LEN || $len > FMI_MAX_LEN) return null;
    return $sn;
}

/**
 * 判断某个字段是不是激活锁状态。
 *
 * 上游的写法不统一，实测见过：
 *   find_my / find_my_iphone / find_my_ipad / lock_find_my / activation_lock / icloud_lock
 * 所以只能按「包含」认，不能按前缀 —— 按前缀的话 `lock_find_my` 会被判成
 * 「无激活锁字段」，整次查询白下一单还报失败（后台诊断里那行
 * `code=200 但无激活锁字段，result keys=…,lock_find_my` 就是它）。
 */
function fmi_key_is_lock(string $key): bool
{
    $k = strtolower(preg_replace('/[^A-Za-z0-9]/', '', $key) ?? '');
    if ($k === '') return false;
    if (strpos($k, 'findmy') !== false) return true;
    if (strpos($k, 'activationlock') !== false) return true;
    if (strpos($k, 'icloudlock') !== false) return true;
    return $k === 'fmi';
}

/** 上游把激活锁状态写在中文里（开启 / 关闭），也兼容 ON/OFF、true/false 这类写法。 */
function fmi_status_of(string $v): string
{
    $raw = trim($v);
    if ($raw === '') return 'unknown';

    // ★ 单字要先判：上游对 iPad 的激活锁就回一个「否」，走下面的包含判断
    //   一个分支都命中不了，结果永远是「未知」。
    if ($raw === '是' || $raw === '有' || $raw === '开') return 'on';
    if ($raw === '否' || $raw === '无' || $raw === '关') return 'off';

    // 再判「未开启 / 关闭 / 已解锁」：字符串里同样含「开启」「锁定」这些字，
    // 顺序反了会把关闭读成开启
    if (strpos($raw, '未开启') !== false || strpos($raw, '关闭') !== false
        || strpos($raw, '未锁定') !== false || strpos($raw, '已解锁') !== false
        || strpos($raw, '不存在') !== false || strpos($raw, '正常') !== false) return 'off';
    if (strpos($raw, '开启') !== false || strpos($raw, '已锁定') !== false
        || strpos($raw, '丢失模式') !== false || strpos($raw, '存在') !== false) return 'on';

    // 英文可能带后缀（"ON (Lost Mode)"），取第一段字母
    $low = strtolower($raw);
    if (preg_match('/^[a-z0-9]+/', $low, $m)) {
        $t = $m[0];
        if ($t === 'on' || $t === 'true' || $t === '1' || $t === 'yes' || $t === 'locked') return 'on';
        if ($t === 'off' || $t === 'false' || $t === '0' || $t === 'no' || $t === 'unlocked') return 'off';
    }
    return 'unknown';
}

function fmi_status_text(string $fmi): string
{
    if ($fmi === 'on') return '开启';
    if ($fmi === 'off') return '关闭';
    return '未知';
}

/** 解析上游 data.result[]：取出激活锁、机型与几个标识。 */
function fmi_parse(array $rows): array
{
    $fmi = 'unknown';
    $model = '';
    $ids = ['imei' => '', 'imei2' => '', 'meid' => '', 'eid' => ''];

    foreach ($rows as $row) {
        if (!is_array($row)) continue;
        $key  = strtolower(trim((string)($row['key'] ?? '')));
        $text = strtolower(trim((string)($row['text'] ?? '')));

        // 布尔型的 value 不能走字符串判空：false 会被当成空值直接丢掉，
        // 结果就是「明明查到了关闭，却报未取到」
        $val = $row['value'] ?? '';
        if (is_array($val) || is_object($val)) continue;
        if (is_bool($val)) {
            $val = $val ? 'on' : 'off';
        } else {
            $val = trim((string)$val);
        }
        if ($val === '') continue;

        // 字段名有 find_my / find_my_iphone 等多种写法，中文值也可能出现在 text 列
        if (fmi_key_is_lock($key)
            || strpos($text, '激活锁') !== false
            || strpos($text, '查找我的') !== false
            || $text === 'find my' || $text === 'find my iphone' || $text === 'fmi') {
            $fmi = fmi_status_of($val);
        } elseif ($key === 'model' || strpos($key, 'model') === 0) {
            $model = api_cut_text($val, 90);
        } elseif ($key === 'imei') {
            $ids['imei'] = $val;
        } elseif ($key === 'imei2') {
            $ids['imei2'] = $val;
        } elseif ($key === 'meid_number' || $key === 'meid') {
            $ids['meid'] = $val;
        } elseif ($key === 'eid_number' || $key === 'eid') {
            $ids['eid'] = $val;
        }
    }

    return ['fmi' => $fmi, 'model' => $model, 'ids' => $ids];
}

/** 拼一条给客户端的结果。 */
function fmi_item(string $sn, string $fmi, string $model, array $ids,
                  bool $cached, int $checkedAt, int $age): array
{
    return [
        'sn'         => $sn,
        'fmi'        => $fmi,
        'statusText' => fmi_status_text($fmi),
        'model'      => $model,
        'imei'       => (string)($ids['imei'] ?? ''),
        'imei2'      => (string)($ids['imei2'] ?? ''),
        'meid'       => (string)($ids['meid'] ?? ''),
        'eid'        => (string)($ids['eid'] ?? ''),
        'cached'     => $cached,
        'checkedAt'  => $checkedAt,
        'ageSeconds' => max(0, $age),
    ];
}

function fmi_error_item(string $sn, string $message): array
{
    return [
        'sn'         => $sn,
        'fmi'        => 'unknown',
        'statusText' => '未知',
        'model'      => '',
        'imei'       => '',
        'imei2'      => '',
        'meid'       => '',
        'eid'        => '',
        'cached'     => false,
        'checkedAt'  => 0,
        'ageSeconds' => 0,
        'error'      => $message,
    ];
}

function fmi_log(PDO $pdo, int $userId, string $sn, string $fmi, bool $cached, bool $ok,
                 string $note = ''): void
{
    try {
        $pdo->prepare('INSERT INTO fmi_logs (user_id, sn, fmi, cached, ok, note) VALUES (?,?,?,?,?,?)')
            ->execute([$userId, $sn, $fmi, $cached ? 1 : 0, $ok ? 1 : 0, api_cut_text($note, 240)]);
    } catch (Throwable $e) { }
}

/** 今天真实向上游下过多少单（缓存命中不算，失败不算 —— 失败上游会退费）。 */
function fmi_used_today(PDO $pdo, int $userId): int
{
    $stmt = $pdo->prepare(
        'SELECT COUNT(*) AS n FROM fmi_logs
         WHERE user_id = ? AND cached = 0 AND ok = 1 AND created_at >= CURDATE()'
    );
    $stmt->execute([$userId]);
    $row = $stmt->fetch();
    return (int)($row['n'] ?? 0);
}

/**
 * 从响应体里取出 JSON 对象。
 *
 * 正常情况是纯 JSON；但网关或 WAF 拦截时给的是 HTML（开头就是 '<'），
 * 也有的会在 JSON 前面插一段注释。这里先剥 BOM 与空白，再从第一个 '{' 兜底截取。
 * 取不到返回 null —— 调用方据此判定「这不是有效响应」，而不是当成「未取到数据」。
 */
function fmi_json_body(string $raw): ?array
{
    $raw = ltrim($raw, "\xEF\xBB\xBF \t\r\n");
    if ($raw === '') return null;

    $try = json_decode($raw, true);
    if (is_array($try)) return $try;

    $pos = strpos($raw, '{');
    if ($pos !== false && $pos > 0) {
        $try = json_decode(substr($raw, $pos), true);
        if (is_array($try)) return $try;
    }
    return null;
}

/**
 * 向上游下单。返回：
 *   ok      是否拿到有效结果
 *   fmi / model / ids / payload
 *   message 给客户端的原因 —— 只有通用说法，不含任何上游实现细节
 *   note    诊断原文（HTTP 码、上游回了什么），只进错误日志与后台
 */
function fmi_upstream(string $sn, string $apiKey, string $apiUrl, string $apiId): array
{
    if ($apiKey === '') {
        return ['ok' => false, 'message' => '查询失败，请稍后重试。', 'note' => 'api_key 为空'];
    }
    if (!function_exists('curl_init')) {
        error_log('fmi upstream: curl extension missing');
        return ['ok' => false, 'message' => '查询失败，请稍后重试。', 'note' => 'PHP 未安装 curl 扩展'];
    }

    // ★ 上游偶发「连上了但一个字都不回」，25 秒后 curl 报
    //   `Operation timed out after 25002 milliseconds with 0 bytes received`，
    //   用户看到的就是「查询失败」。这种是瞬时的，重试一次基本就通了；
    //   已经拿到 HTTP 响应（哪怕是 4xx/5xx）就不重试 —— 那是上游的业务答复，再发一遍也一样。
    $raw = false;
    $err = '';
    $http = 0;
    $type = '';
    for ($attempt = 1; $attempt <= 2; $attempt++) {
        $ch = curl_init($apiUrl);
        curl_setopt_array($ch, [
            CURLOPT_POST           => true,
            CURLOPT_POSTFIELDS     => http_build_query([
                'sn'       => $sn,
                'api_id'   => $apiId,
                'api_test' => '0',
                'api_key'  => $apiKey,
            ]),
            CURLOPT_RETURNTRANSFER => true,
            CURLOPT_CONNECTTIMEOUT => 8,
            CURLOPT_TIMEOUT        => 20,
            // 上游可能 301 到带路径的地址。不跟随就只能拿到一段跳转页（HTML）；
            // 跟随了也必须保住 POST 与表单体，否则 302 之后参数会一起丢掉。
            CURLOPT_FOLLOWLOCATION => true,
            CURLOPT_MAXREDIRS      => 3,
            CURLOPT_POSTREDIR      => 3,
            // 部分主机无视 Accept-Encoding 直接 gzip 输出。不声明就拿到二进制，
            // json_decode 必然失败 —— 表现就是「上游明明查成功了，这边全是格式异常」。
            CURLOPT_ENCODING       => 'gzip, deflate',
            CURLOPT_USERAGENT      => 'iMag/1.0',
            CURLOPT_HTTPHEADER     => [
                'Content-Type: application/x-www-form-urlencoded',
                'Accept: application/json, text/plain, */*',
            ],
        ]);

        $raw  = curl_exec($ch);
        $err  = (string)curl_error($ch);
        $http = (int)curl_getinfo($ch, CURLINFO_HTTP_CODE);
        $type = (string)curl_getinfo($ch, CURLINFO_CONTENT_TYPE);
        curl_close($ch);

        if ($raw !== false) break;
        if ($attempt < 2) {
            error_log('fmi upstream retry (attempt ' . $attempt . '): ' . $err);
            usleep(400000);
        }
    }

    if ($raw === false) {
        error_log('fmi upstream curl: ' . $err);
        return [
            'ok'      => false,
            'message' => '查询服务暂时没有响应，请稍后重试。',
            'note'    => 'curl: ' . $err,
        ];
    }

    $body = fmi_json_body((string)$raw);
    if ($body === null) {
        // 只留 120 字：够看出是「HTML 拦截页」还是「空响应」，又不至于把整页塞进库
        $snippet = api_cut_text(preg_replace('/\s+/u', ' ', (string)$raw) ?? '', 120);
        error_log('fmi upstream non-json http=' . $http . ' ct=' . $type . ' body=' . $snippet);
        return [
            'ok'      => false,
            'message' => '查询服务返回异常，请稍后重试。',
            'note'    => 'http=' . $http . ' ct=' . $type . ' len=' . strlen((string)$raw) . ' body=' . $snippet,
        ];
    }

    $code = (int)($body['code'] ?? 0);
    if ($code === 200) {
        $result = $body['data']['result'] ?? [];
        if (!is_array($result)) $result = [];

        // 少数返回是 {"imei":"...","find_my_iphone":"ON"} 这种键值映射而不是行数组，
        // 先归一成 [['key'=>..,'value'=>..]] 再解析，否则一行都进不了循环
        if ($result !== [] && array_keys($result) !== range(0, count($result) - 1)) {
            $rows = [];
            foreach ($result as $k => $v) $rows[] = ['key' => (string)$k, 'value' => $v];
            $result = $rows;
        }

        $parsed = fmi_parse($result);
        if ($parsed['fmi'] === 'unknown') {
            // 拿到了响应但没有激活锁字段：多半是序列号无效，别把「未知」写进缓存。
            // 诊断里带上字段名；若字段名认出来了但值读不懂，把原值也留一份。
            $keys = [];
            $lock = [];
            foreach ($result as $row) {
                if (!is_array($row) || !isset($row['key'])) continue;
                $keys[] = (string)$row['key'];
                if (fmi_key_is_lock((string)$row['key'])) {
                    $v = $row['value'] ?? '';
                    if (is_bool($v)) $v = $v ? 'true' : 'false';
                    $lock[] = (string)$row['key'] . '=' . api_cut_text(is_scalar($v) ? (string)$v : gettype($v), 24);
                }
            }
            return [
                'ok'      => false,
                'message' => '未查询到该设备的信息，请确认序列号或 IMEI。',
                'note'    => 'code=200 但无激活锁字段，result keys='
                             . implode(',', array_slice($keys, 0, 12))
                             . ($lock ? '; lock ' . implode(',', $lock) : ''),
            ];
        }
        return [
            'ok'      => true,
            'fmi'     => $parsed['fmi'],
            'model'   => $parsed['model'],
            'ids'     => $parsed['ids'],
            'payload' => $result,
            'note'    => '',
        ];
    }

    // 具体状态码对应的含义只进 note：接口响应本身不能出现「密钥无效」「余额不足」
    // 这类描述，那等于把服务端的配置状态告诉任何一个抓到包的人。
    $msg = (string)($body['msg'] ?? '');
    error_log('fmi upstream code ' . $code . ' http ' . $http . ' msg ' . $msg);
    return [
        'ok'      => false,
        'message' => '查询失败，请稍后重试。',
        'note'    => 'code=' . $code . ' http=' . $http . ' msg=' . api_cut_text($msg, 60),
    ];
}

/** 开发者鉴权：入口只在工具箱里对开发者显示，但服务端必须自己再判一次。 */
function fmi_require_dev(PDO $pdo, ?string $token = null): array
{
    $u = api_require_active_user($pdo, $token);
    $dev = (int)($u['can_developer'] ?? 0) === 1 || (int)($u['is_admin'] ?? 0) === 1;
    if (!$dev) {
        api_out(403, ['error' => 'forbidden', 'message' => '该功能仅对开发者开放']);
    }
    return $u;
}

// ---------------------------------------------------------------- 历史记录

if ($_SERVER['REQUEST_METHOD'] === 'GET') {
    fmi_require_dev($pdo);

    $limit = (int)($_GET['limit'] ?? 100);
    $limit = max(1, min(FMI_HISTORY_MAX, $limit));

    // LIMIT 不能走占位符（PDO 会当字符串），上面已经夹成整数。
    // 字符串用双引号包：里面要写 'unknown'，用单引号会把 SQL 切断成两截，
    // 整个文件在解析阶段就报 syntax error，接口直接 500 —— 客户端拿到的是
    // 一段 HTML 错误页，报出来却是「'<' is an invalid start of a value」。
    $stmt = $pdo->prepare(
        "SELECT sn, fmi, model, payload, checked_at,
                TIME_TO_SEC(TIMEDIFF(NOW(), checked_at)) AS age,
                UNIX_TIMESTAMP(checked_at) AS ts
         FROM fmi_cache WHERE fmi <> 'unknown' ORDER BY checked_at DESC LIMIT " . $limit
    );
    $stmt->execute();

    $items = [];
    foreach ($stmt->fetchAll() as $r) {
        $payload = json_decode((string)$r['payload'], true);
        $parsed = fmi_parse(is_array($payload) ? $payload : []);
        // 距今秒数与绝对时间都取 MySQL 的值：PHP 与库的时区不一致时，
        // time() - strtotime() 会算出负数，历史列表的时间就会乱。
        $age = max(0, (int)$r['age']);
        $items[] = fmi_item(
            (string)$r['sn'], (string)$r['fmi'], (string)$r['model'], $parsed['ids'],
            true, (int)($r['ts'] ?? 0), $age
        );
    }
    api_out(200, ['ok' => true, 'items' => $items, 'cacheHours' => $fmiCacheHours]);
}

if ($_SERVER['REQUEST_METHOD'] !== 'POST') {
    api_out(405, ['error' => 'method_not_allowed']);
}

// ---------------------------------------------------------------- 批量查询

$raw = (string)file_get_contents('php://input');
$body = json_decode($raw, true);
if (!is_array($body)) $body = [];

$token = trim((string)($body['token'] ?? ''));
$user = fmi_require_dev($pdo, $token === '' ? null : $token);
$userId = (int)$user['id'];

$input = $body['items'] ?? $body['sn'] ?? [];
if (is_string($input)) $input = preg_split('/[\s,;]+/', $input);
if (!is_array($input) || count($input) === 0) {
    api_out(400, ['error' => 'bad_payload', 'message' => '请提供要查询的序列号或 IMEI']);
}
$input = array_slice(array_values($input), 0, FMI_BATCH_MAX);

$used = fmi_used_today($pdo, $userId);
$items = [];
$seen = [];

foreach ($input as $rawSn) {
    $sn = fmi_norm($rawSn);
    if ($sn === null) {
        $items[] = fmi_error_item(api_cut_text(trim((string)$rawSn), 24), '标识格式不正确');
        continue;
    }
    if (isset($seen[$sn])) {          // 同一批里重复填了，别再打一次上游
        $items[] = $seen[$sn];
        continue;
    }

    // 1) 缓存：48 小时内的成功结果直接复用；失败结果只压 10 分钟。
    //
    //    时间差用 MySQL 的 TIMEDIFF 算，不依赖 PHP 的 date.timezone：
    //    两边时区不一致时，time() - strtotime(checked_at) 可能得到负数或几万秒，
    //    缓存就永远不命中（表现为同一台机器反复向上游下单）。
    $stmt = $pdo->prepare(
        'SELECT fmi, model, payload,
                TIME_TO_SEC(TIMEDIFF(NOW(), checked_at)) AS age,
                UNIX_TIMESTAMP(checked_at) AS ts
         FROM fmi_cache WHERE sn = ?'
    );
    $stmt->execute([$sn]);
    $row = $stmt->fetch();
    if ($row) {
        $age = (int)$row['age'];
        $cachedFmi = (string)$row['fmi'];

        $hit = $cachedFmi === 'unknown'
            ? ($age >= 0 && $age <= 600)              // 失败只压 10 分钟
            : ($age >= 0 && $age <= $fmiCacheSeconds); // 成功走 48 小时

        if ($hit) {
            if ($cachedFmi === 'unknown') {
                // 10 分钟内的失败：直接回失败，不再向下游下单
                $item = fmi_error_item($sn, '查询失败，请稍后重试。');
                fmi_log($pdo, $userId, $sn, 'unknown', true, false);
                $items[] = $item;
                $seen[$sn] = $item;
                continue;
            }

            $payload = json_decode((string)$row['payload'], true);
            $parsed = fmi_parse(is_array($payload) ? $payload : []);
            // 时间也取 MySQL 的，不用 PHP 的 time()：两边时区不同会差出整整一个时区
            $checkedAt = (int)($row['ts'] ?? 0);
            $item = fmi_item($sn, $cachedFmi, (string)$row['model'],
                             $parsed['ids'], true, $checkedAt, $age);
            try {
                $pdo->prepare('UPDATE fmi_cache SET hits = hits + 1 WHERE sn = ?')->execute([$sn]);
            } catch (Throwable $e) { }
            fmi_log($pdo, $userId, $sn, $cachedFmi, true, true);
            $items[] = $item;
            $seen[$sn] = $item;
            continue;
        }
    }

    // 2) 额度闸门：缓存命中不占额度，只有这里要继续下单
    if ($used >= $fmiDailyLimit) {
        $items[] = fmi_error_item($sn, '今日查询额度已用完');
        continue;
    }

    // 3) 向上游下单
    $r = fmi_upstream($sn, $fmiKey, $fmiUrl, $fmiApiId);
    if (!$r['ok']) {
        fmi_log($pdo, $userId, $sn, '', false, false, (string)($r['note'] ?? ''));

        // 失败也落一条负缓存（10 分钟内不再下单）。
        // 上游按次计费，连点「重新查询」不该每次都扣钱。
        try {
            $pdo->prepare(
                'INSERT INTO fmi_cache (sn, fmi, model, payload, checked_at, hits)
                 VALUES (?,?,?,?,NOW(),0)
                 ON DUPLICATE KEY UPDATE fmi = VALUES(fmi), model = VALUES(model),
                                         payload = VALUES(payload), checked_at = NOW(), hits = 0'
            )->execute([$sn, 'unknown', '', '[]']);
        } catch (Throwable $e) {
            error_log('fmi negcache write: ' . $e->getMessage());
        }

        $items[] = fmi_error_item($sn, (string)$r['message']);
        continue;
    }

    $now = time();
    $payloadJson = json_encode($r['payload'], JSON_UNESCAPED_UNICODE);
    if (!is_string($payloadJson) || $payloadJson === '') $payloadJson = '[]';
    try {
        // checked_at 用 NOW()：与读取端的 TIMEDIFF(NOW(), checked_at) 同一个时钟，
        // 不再依赖 PHP 的时区设置。
        $pdo->prepare(
            'INSERT INTO fmi_cache (sn, fmi, model, payload, checked_at, hits)
             VALUES (?,?,?,?,NOW(),0)
             ON DUPLICATE KEY UPDATE fmi = VALUES(fmi), model = VALUES(model),
                                     payload = VALUES(payload), checked_at = NOW(), hits = 0'
        )->execute([$sn, $r['fmi'], $r['model'], $payloadJson]);
    } catch (Throwable $e) {
        error_log('fmi cache write: ' . $e->getMessage());
    }

    // 回读一次：把「写入抛异常」和「写入没报错但查不到」区分开，
    // 否则日志里只有一句没有上下文的失败，没法判断是表结构还是权限。
    try {
        $chk = $pdo->prepare('SELECT fmi FROM fmi_cache WHERE sn = ?');
        $chk->execute([$sn]);
        if (!$chk->fetch()) error_log('fmi cache verify: row missing for ' . $sn);
    } catch (Throwable $e) {
        error_log('fmi cache verify: ' . $e->getMessage());
    }

    $used++;
    fmi_log($pdo, $userId, $sn, (string)$r['fmi'], false, true);
    $item = fmi_item($sn, (string)$r['fmi'], (string)$r['model'], $r['ids'], false, $now, 0);
    $items[] = $item;
    $seen[$sn] = $item;
}

api_out(200, [
    'ok'         => true,
    'items'      => $items,
    'quota'      => [
        'used'   => $used,
        'limit'  => $fmiDailyLimit,
        'remain' => max(0, $fmiDailyLimit - $used),
    ],
    'cacheHours' => $fmiCacheHours,
]);
