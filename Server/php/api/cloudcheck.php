<?php
/**
 * 云验机：把一台设备的基础信息 + 验机报告 + 最多 8 张图片上传，换取一个 6 位码；
 * 任何人输入这个码即可查看，到期后记录自动从数据库删除。
 *
 *  POST /api/cloudcheck
 *      body: {
 *        "device":  { "model": "iPhone SE (第 1 代)", "color": "银色", ... },
 *        "items":   [ { "label":"整机序列号", "read":"F17R...", "result":"一致" } ],
 *        "images":  [ "data:image/jpeg;base64,....", ... ],   // 最多 8 张，单张 ≤ 2 MB
 *        "ttlSeconds": 604800                                  // 3600 ~ 15552000
 *      }
 *      → { "code": "K7M2QP", "expiresAt": 1763... }
 *
 *  GET /api/cloudcheck?code=K7M2QP
 *      → { "code":..., "device":..., "items":..., "images":[...], "expiresAt":..., "remainingSeconds":... }
 *      → 404 not_found（码不存在或已过期清理）
 *
 * 过期删除：每次请求先做一次 DELETE（表很小，代价可忽略），
 * 因此不依赖 cron 也会在下次访问时清干净。
 */
require_once __DIR__ . '/../lib/db.php';
require_once __DIR__ . '/../lib/api.php';
header('Access-Control-Allow-Origin: *');

// 图片按二进制原样输出，任何一行 PHP 提示混进去都会把图弄坏
@ini_set('display_errors', '0');

const CLOUD_MIN_TTL = 3600;          // 1 小时
const CLOUD_MAX_TTL = 15552000;      // 180 天
const CLOUD_MAX_IMAGES = 8;
const CLOUD_MAX_IMAGE_BYTES = 2 * 1024 * 1024;    // 单张解码后 2 MB
const CLOUD_MAX_TOTAL_BYTES = 16 * 1024 * 1024;   // 8 张合计上限
const CLOUD_MAX_BODY_BYTES = 32 * 1024 * 1024;    // base64 膨胀后的请求体上限
const CLOUD_ALPHABET = '23456789ABCDEFGHJKLMNPQRSTUVWXYZ';   // 去掉 0 O 1 I L

$pdo->exec(
    'CREATE TABLE IF NOT EXISTS cloud_checks (
        code        CHAR(6)      PRIMARY KEY,
        device      JSON         NOT NULL,
        items       JSON         NOT NULL,
        images      LONGTEXT     NOT NULL,
        summary     VARCHAR(160) NOT NULL DEFAULT \'\',
        image_count TINYINT      NOT NULL DEFAULT 0,
        owner_id    INT          NULL,
        created_at  DATETIME     NOT NULL,
        expires_at  DATETIME     NOT NULL,
        ip          VARCHAR(45)  NULL,
        KEY idx_expires (expires_at),
        KEY idx_ip (ip, created_at),
        KEY idx_owner (owner_id, created_at)
    ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4'
);

/**
 * 老库补列 + 把 images 从 MEDIUMTEXT 换成 LONGTEXT。
 * 只在缺列 / 类型不对时 ALTER，避免每个请求都去抢元数据锁。
 */
function cloud_ensure_schema(PDO $pdo): void
{
    $cols = [];
    foreach ($pdo->query('SHOW COLUMNS FROM cloud_checks') as $c) {
        $cols[(string)$c['Field']] = strtolower((string)$c['Type']);
    }
    if (isset($cols['images']) && strpos($cols['images'], 'longtext') === false) {
        $pdo->exec('ALTER TABLE cloud_checks MODIFY images LONGTEXT NOT NULL');
    }
    if (!isset($cols['summary'])) {
        $pdo->exec("ALTER TABLE cloud_checks ADD COLUMN summary VARCHAR(160) NOT NULL DEFAULT ''");
    }
    if (!isset($cols['image_count'])) {
        $pdo->exec('ALTER TABLE cloud_checks ADD COLUMN image_count TINYINT NOT NULL DEFAULT 0');
    }
    if (!isset($cols['owner_id'])) {
        $pdo->exec('ALTER TABLE cloud_checks ADD COLUMN owner_id INT NULL');
        $pdo->exec('ALTER TABLE cloud_checks ADD KEY idx_owner (owner_id, created_at)');
    }
}
/**
 * 图片单独一张表，一图一行。
 *
 * 原来 8 张图都塞进 cloud_checks.images 这一个 LONGTEXT 里，整包 JSON 能到 20 MB：
 * 一旦插入被 MySQL 的 max_allowed_packet 或列长度截断，json_decode 就返回 null，
 * 报告照常能看、图片却整段消失（而且不报错）。改成一行一张，单行最大 2 MB，
 * 既能正常存下，取的时候也能一张一张按需加载。
 */
$pdo->exec(
    'CREATE TABLE IF NOT EXISTS cloud_images (
        code  CHAR(6)     NOT NULL,
        seq   TINYINT     NOT NULL,
        mime  VARCHAR(32) NOT NULL,
        bytes MEDIUMBLOB  NOT NULL,
        PRIMARY KEY (code, seq)
    ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4'
);

cloud_ensure_schema($pdo);

// 过期清理只在「报告本体」请求里做：一份报告最多带 8 个取图请求，
// 每个都跑全表 DELETE 没必要（取图本身已经按 expires_at 过滤）。
if (!isset($_GET['image'])) {
    try { $pdo->exec('DELETE FROM cloud_checks WHERE expires_at < NOW()'); } catch (Throwable $e) { }
    // 再清掉没有主记录的孤儿图片
    try {
        $pdo->exec(
            'DELETE i FROM cloud_images i LEFT JOIN cloud_checks c ON c.code = i.code
             WHERE c.code IS NULL'
        );
    } catch (Throwable $e) { }
}

// ===== 单张图片：GET /api/cloudcheck?code=K7M2QP&image=0 =====
// 码本身就是凭证，不再要求登录；过期记录一并视为不存在。
if ($_SERVER['REQUEST_METHOD'] === 'GET' && isset($_GET['image'])) {
    $code = cloud_norm_code($_GET['code'] ?? '');
    $seq  = (int)$_GET['image'];
    if ($code === null || $seq < 0 || $seq >= CLOUD_MAX_IMAGES) { http_response_code(400); exit; }

    $stmt = $pdo->prepare(
        'SELECT i.mime, i.bytes FROM cloud_images i
         JOIN cloud_checks c ON c.code = i.code
         WHERE i.code = ? AND i.seq = ? AND c.expires_at > NOW()'
    );
    $stmt->execute([$code, $seq]);
    $row = $stmt->fetch();
    if (!$row) { http_response_code(404); exit; }

    $bin = (string)$row['bytes'];
    // 之前若有残留的 PHP 提示排在缓冲里，先清干净再出图
    while (ob_get_level() > 0) { ob_end_clean(); }
    header('Content-Type: ' . $row['mime']);
    header('Content-Length: ' . strlen($bin));
    header('Cache-Control: private, max-age=600');
    header('X-Content-Type-Options: nosniff');
    echo $bin;
    exit;
}

/** 生成一个未被占用的 6 位码。 */
function cloud_new_code(PDO $pdo): string
{
    $chars = CLOUD_ALPHABET;
    $max = strlen($chars) - 1;
    for ($attempt = 0; $attempt < 12; $attempt++) {
        $code = '';
        for ($i = 0; $i < 6; $i++) $code .= $chars[random_int(0, $max)];
        $stmt = $pdo->prepare('SELECT 1 FROM cloud_checks WHERE code = ?');
        $stmt->execute([$code]);
        if (!$stmt->fetch()) return $code;
    }
    // 极小概率连续撞码：直接报错让客户端重试，绝不覆盖别人的记录
    api_out(503, ['error' => 'code_exhausted', 'message' => '生成查看码失败，请重试']);
    return '';
}

/** 规范化 6 位码：只保留字母数字并转大写。 */
function cloud_norm_code($raw): ?string
{
    $code = strtoupper(preg_replace('/[^A-Za-z0-9]/', '', (string)$raw));
    return strlen($code) === 6 ? $code : null;
}

if ($_SERVER['REQUEST_METHOD'] === 'GET') {
    $code = cloud_norm_code($_GET['code'] ?? '');
    if ($code === null) api_out(400, ['error' => 'bad_code', 'message' => '请输入 6 位查看码']);

    $stmt = $pdo->prepare(
        'SELECT device, items, images, created_at, expires_at,
                TIMESTAMPDIFF(SECOND, NOW(), expires_at) AS remain
         FROM cloud_checks WHERE code = ?'
    );
    $stmt->execute([$code]);
    $row = $stmt->fetch();
    if (!$row || (int)$row['remain'] <= 0) {
        // 过期与不存在统一回 404：不给「这个码曾经存在」的额外信息
        api_out(404, ['error' => 'not_found', 'message' => '查看码不存在或已过期']);
    }

    // 图片：新客户端带 img=url，只拿地址、按需一张张取；
    // 老客户端不带这个参数，仍旧返回内嵌 data URL —— 否则服务器一升级，旧版本就看不到图了。
    $wantUrls = isset($_GET['img']) && (string)$_GET['img'] === 'url';

    $images = [];
    try {
        $stmt = $pdo->prepare(
            $wantUrls
                ? 'SELECT seq FROM cloud_images WHERE code = ? ORDER BY seq'
                : 'SELECT seq, mime, bytes FROM cloud_images WHERE code = ? ORDER BY seq'
        );
        $stmt->execute([$code]);
        foreach ($stmt->fetchAll() as $r) {
            if ($wantUrls) {
                // 相对路径：服务器挂在子目录下时也不会拼错
                $images[] = 'api/cloudcheck?code=' . $code . '&image=' . (int)$r['seq'];
            } else {
                $images[] = 'data:' . $r['mime'] . ';base64,' . base64_encode((string)$r['bytes']);
            }
        }
    } catch (Throwable $e) { }

    if (count($images) === 0) {
        $legacy = json_decode((string)$row['images'], true);
        if (is_array($legacy)) {
            foreach ($legacy as $d) {
                if (is_string($d) && $d !== '') $images[] = $d;
            }
        }
    }

    api_out(200, [
        'code'             => $code,
        'device'           => json_decode($row['device'], true) ?: new stdClass(),
        'items'            => json_decode($row['items'], true) ?: [],
        'images'           => $images,
        'imageCount'       => count($images),
        'expiresAt'        => strtotime((string)$row['expires_at']),
        'remainingSeconds' => max(0, (int)$row['remain']),
    ]);
}

if ($_SERVER['REQUEST_METHOD'] !== 'POST') {
    api_out(405, ['error' => 'method_not_allowed']);
}

$raw = (string)file_get_contents('php://input');
if (strlen($raw) > CLOUD_MAX_BODY_BYTES) api_out(413, ['error' => 'too_large', 'message' => '内容过大']);

$body = json_decode($raw, true);
if (!is_array($body)) api_out(400, ['error' => 'bad_json']);

// ===== 账号侧操作：列出我上传的记录 / 改可见期 / 删除 =====
$action = (string)($body['action'] ?? '');
if ($action === 'list' || $action === 'update_ttl' || $action === 'delete') {
    $token = trim((string)($body['token'] ?? api_bearer()));
    $user = api_require_active_user($pdo, $token);

    if ($action === 'list') {
        $stmt = $pdo->prepare(
            'SELECT code, summary, image_count, created_at, expires_at, device,
                    TIMESTAMPDIFF(SECOND, NOW(), expires_at) AS remain
             FROM cloud_checks
             WHERE owner_id = ? AND expires_at > NOW()
             ORDER BY created_at DESC LIMIT 50'
        );
        $stmt->execute([(int)$user['id']]);
        $items = [];
        foreach ($stmt->fetchAll() as $r) {
            // 机型与产品类型供客户端画分享图（中间的设备渲染图靠 productType 取）
            $dev = json_decode((string)$r['device'], true);
            $pType = is_array($dev) && isset($dev['productType']) ? (string)$dev['productType'] : '';
            $model = is_array($dev) && isset($dev['model']) ? (string)$dev['model'] : '';

            $items[] = [
                'code'             => $r['code'],
                'summary'          => (string)$r['summary'],
                'productType'      => $pType,
                'model'            => $model,
                'imageCount'       => (int)$r['image_count'],
                'createdAt'        => strtotime((string)$r['created_at']),
                'expiresAt'        => strtotime((string)$r['expires_at']),
                'remainingSeconds' => max(0, (int)$r['remain']),
            ];
        }
        api_out(200, ['items' => $items]);
    }

    $code = cloud_norm_code($body['code'] ?? '');
    if ($code === null) api_out(400, ['error' => 'bad_code', 'message' => '查看码不正确']);

    // 只能操作自己的记录：不区分「不存在」与「不是你的」
    $stmt = $pdo->prepare('SELECT 1 FROM cloud_checks WHERE code = ? AND owner_id = ?');
    $stmt->execute([$code, (int)$user['id']]);
    if (!$stmt->fetch()) api_out(404, ['error' => 'not_found', 'message' => '记录不存在或不属于当前账号']);

    if ($action === 'delete') {
        $pdo->prepare('DELETE FROM cloud_images WHERE code = ?')->execute([$code]);
        $pdo->prepare('DELETE FROM cloud_checks WHERE code = ?')->execute([$code]);
        api_out(200, ['ok' => true]);
    }

    // update_ttl：新的到期时间从「现在」重新算
    $ttl = (int)($body['ttlSeconds'] ?? 0);
    $ttl = max(CLOUD_MIN_TTL, min(CLOUD_MAX_TTL, $ttl));
    $expiresAt = date('Y-m-d H:i:s', time() + $ttl);
    $pdo->prepare('UPDATE cloud_checks SET expires_at = ? WHERE code = ?')->execute([$expiresAt, $code]);
    api_out(200, ['ok' => true, 'expiresAt' => strtotime($expiresAt), 'ttlSeconds' => $ttl]);
}

// 上传必须登录。
//
// 以前 token 是可选的：带了就挂到账号下，不带也能生成一个码。结果是一堆没有归属的
// 报告 —— 用户自己都找不回来，删不掉、也改不了可见期；服务器还要替匿名请求扛存储。
// 现在统一要求登录：查看端完全不设限（码就是凭证），只有「产生内容」这一侧需要身份。
$uploadToken = trim((string)($body['token'] ?? api_bearer()));
if ($uploadToken === '') {
    api_out(401, ['error' => 'login_required', 'message' => '请先登录再上传']);
}
$owner = api_require_active_user($pdo, $uploadToken);   // 无效 token / 封禁都在里面处理
$ownerId = (int)$owner['id'];

$device = $body['device'] ?? null;
$items  = $body['items'] ?? null;
if (!is_array($device) || !is_array($items) || count($items) === 0) {
    api_out(400, ['error' => 'bad_payload', 'message' => '缺少设备信息或验机报告']);
}
if (count($items) > 60) $items = array_slice($items, 0, 60);

// TTL：限制在 1 小时 ~ 180 天
$ttl = (int)($body['ttlSeconds'] ?? 0);
if ($ttl <= 0) $ttl = 7 * 86400;
$ttl = max(CLOUD_MIN_TTL, min(CLOUD_MAX_TTL, $ttl));

// 限流：同一 IP 10 分钟内最多 10 次上传，避免被刷成图床
$ip = api_ip();
$stmt = $pdo->prepare('SELECT COUNT(*) AS n FROM cloud_checks WHERE ip = ? AND created_at > NOW() - INTERVAL 10 MINUTE');
$stmt->execute([$ip]);
if ((int)($stmt->fetch()['n'] ?? 0) >= 10) {
    api_out(429, ['error' => 'rate_limited', 'message' => '上传过于频繁，请稍后再试']);
}

// 图片：只收 data URL，逐张校验；被挡下的要如实回报，不能悄悄丢掉
$imagesIn = $body['images'] ?? [];
if (!is_array($imagesIn)) $imagesIn = [];
$accepted = [];      // [{ mime, bytes }]
$rejected = [];      // [{ index, reason }]
$totalBytes = 0;
$index = 0;
foreach ($imagesIn as $dataUrl) {
    $i = $index++;
    if (count($accepted) >= CLOUD_MAX_IMAGES) {
        $rejected[] = ['index' => $i, 'reason' => 'too_many'];
        continue;
    }
    if (!is_string($dataUrl) || !preg_match('#^data:image/(jpeg|jpg|png|webp);base64,#i', $dataUrl, $m)) {
        $rejected[] = ['index' => $i, 'reason' => 'unsupported'];
        continue;
    }

    $bin = base64_decode(substr($dataUrl, strlen($m[0])), true);
    if ($bin === false || $bin === '') {
        $rejected[] = ['index' => $i, 'reason' => 'invalid'];
        continue;
    }
    if (strlen($bin) > CLOUD_MAX_IMAGE_BYTES) {
        $rejected[] = ['index' => $i, 'reason' => 'too_large'];
        continue;
    }
    $totalBytes += strlen($bin);
    if ($totalBytes > CLOUD_MAX_TOTAL_BYTES) {
        $rejected[] = ['index' => $i, 'reason' => 'total_too_large'];
        continue;
    }

    $accepted[] = [
        'mime'  => 'image/' . strtolower($m[1] === 'jpg' ? 'jpeg' : $m[1]),
        'bytes' => $bin,
    ];
}

$code = cloud_new_code($pdo);
$expiresAt = date('Y-m-d H:i:s', time() + $ttl);

// 列表里显示的一行摘要：机型 + 容量 + 颜色，例如「iPhone SE (第 1 代) 64 GB 银色」
$summaryParts = [];
foreach (['model', 'capacity', 'color'] as $k) {
    $v = $device[$k] ?? '';
    if (is_string($v) && trim($v) !== '' && trim($v) !== '—') $summaryParts[] = trim($v);
}
$summary = api_cut_text(implode(' ', $summaryParts), 160);

$stmt = $pdo->prepare(
    'INSERT INTO cloud_checks (code, device, items, images, summary, image_count, owner_id, created_at, expires_at, ip)
     VALUES (?, ?, ?, ?, ?, ?, ?, NOW(), ?, ?)'
);
$stmt->execute([
    $code,
    json_encode($device, JSON_UNESCAPED_UNICODE),
    json_encode($items, JSON_UNESCAPED_UNICODE),
    // 新记录图片走 cloud_images，这一列留空数组（老记录仍靠它读图）
    '[]',
    $summary,
    count($accepted),
    $ownerId,
    $expiresAt,
    $ip,
]);

// 一图一行写入；单张插入失败不能连累整份报告，最后按实际入库数回报
$stored = 0;
if (count($accepted) > 0) {
    try {
        $ins = $pdo->prepare('INSERT INTO cloud_images (code, seq, mime, bytes) VALUES (?, ?, ?, ?)');
        foreach ($accepted as $seq => $img) {
            $ins->bindValue(1, $code, PDO::PARAM_STR);
            $ins->bindValue(2, (int)$seq, PDO::PARAM_INT);
            $ins->bindValue(3, $img['mime'], PDO::PARAM_STR);
            $ins->bindValue(4, $img['bytes'], PDO::PARAM_LOB);
            $ins->execute();
            $stored++;
        }
    } catch (Throwable $e) {
        error_log('cloudcheck image insert: ' . $e->getMessage());
    }
    if ($stored !== count($accepted)) {
        try {
            $pdo->prepare('UPDATE cloud_checks SET image_count = ? WHERE code = ?')
                ->execute([$stored, $code]);
        } catch (Throwable $e) { }
    }
}

api_out(200, [
    'ok'             => true,
    'code'           => $code,
    'expiresAt'      => strtotime($expiresAt),
    'ttlSeconds'     => $ttl,
    'imageCount'     => $stored,
    'imagesRejected' => $rejected,
]);
