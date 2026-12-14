<?php
/**
 * 应用市场的「今日降价 / 限免」。
 *
 * 榜单接口本身不带历史价格，所以服务端自己攒：每天把付费榜的价格存一份快照，
 * 与上一次快照比较：
 *   · 之前有价、现在 0 元 → 限免
 *   · 现在比之前便宜但仍收费 → 降价
 *
 * 为什么要扫这么大一片
 * --------------------
 * 只盯总榜前 100 名，一天能看出变化的通常只有个位数 —— 限免的多是不温不火的付费
 * 应用，它们根本挤不进总榜。所以这里做三件事把覆盖面拉开：
 *
 *   1) 总榜 + 14 个分类付费榜（游戏/工具/摄影/效率/教育/健康/财务/设计/音乐/娱乐/
 *      生活/商务/图书/天气/导航），每榜 100~200 名，一轮下来上千个付费应用；
 *   2) 掉榜复查：昨天在付费榜、今天不在的，多半是降到 0 元被付费榜剔除了 ——
 *      立刻用 lookup 复查一遍，当天就能确认，不用等第二天；
 *   3) 池子轮检：历史上见过、但最近没上榜的应用，按「最久没查过」排队，
 *      每次请求复查一批，把长尾也慢慢覆盖掉。
 *
 * 这三条都只花 Apple 的公开接口，不依赖任何第三方「限免 API」——
 * 那类服务（AppShopper 等）近年陆续停服，剩下的多是人工整理，接进来反而更不稳。
 *
 * GET /api/store?action=deals
 *   → { ok:true, updatedAt:秒, scanned:{feeds,apps,rechecked}, items:[...] }
 *   item: { appId,name,artist,icon,url,price,prevPrice,currency,kind }
 *   kind: free（限免）/ drop（降价）
 *
 * GET /api/store?action=refresh&key=xxx
 *   → 供定时任务调用的全量扫描（key 在后台 app_settings.store_cron_key 里配）。
 */
@ini_set('display_errors', '0');
@ini_set('html_errors', '0');
@ini_set('memory_limit', '128M');
ob_start();
// 一轮扫描要发十来个小请求；给足时间，但绝不能无限挂着把 Web 进程占死
@set_time_limit(29);

require_once __DIR__ . '/../lib/db.php';
require_once __DIR__ . '/../lib/settings.php';
require_once __DIR__ . '/../lib/activity.php';

const STORE_HOST          = 'https://itunes.apple.com';
const STORE_COUNTRY       = 'cn';
const STORE_DEAL_MAX      = 120;      // 一次最多下发多少条
const STORE_LOOKUP_BATCH  = 100;      // lookup 一次最多查多少个 id（再多会被截断）
const STORE_RECHECK_MAX   = 300;      // 单个请求最多复查多少个池子里的应用
const STORE_GENRE_PER_RUN = 5;        // 每轮抓几个分类榜（总榜另算）
const STORE_SOFT_SECONDS  = 20;       // 抓取阶段最多花这么久，超了就收手

function store_out(int $code, array $data): void
{
    while (ob_get_level() > 0) ob_end_clean();
    http_response_code($code);
    header('Content-Type: application/json; charset=utf-8');
    header('Access-Control-Allow-Origin: *');
    echo json_encode($data, JSON_UNESCAPED_UNICODE);
    exit;
}

// ---------------------------------------------------------------- 表结构

function store_table(PDO $pdo): void
{
    $pdo->exec(
        'CREATE TABLE IF NOT EXISTS store_prices (
            app_id      VARCHAR(24) NOT NULL PRIMARY KEY,
            name        VARCHAR(200) NOT NULL DEFAULT \'\',
            artist      VARCHAR(200) NOT NULL DEFAULT \'\',
            icon        VARCHAR(500) NOT NULL DEFAULT \'\',
            url         VARCHAR(300) NOT NULL DEFAULT \'\',
            price       DECIMAL(10,2) NOT NULL DEFAULT 0,
            currency    VARCHAR(8) NOT NULL DEFAULT \'CNY\',
            chart       VARCHAR(8) NOT NULL DEFAULT \'\',
            genre       VARCHAR(8) NOT NULL DEFAULT \'\',
            first_seen  DATE NULL,
            on_paid_at  DATE NULL,
            last_check  DATE NULL,
            alive       TINYINT NOT NULL DEFAULT 1,
            updated_at  DATETIME NOT NULL
        ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4'
    );
    $pdo->exec(
        'CREATE TABLE IF NOT EXISTS store_price_log (
            app_id    VARCHAR(24) NOT NULL,
            day       DATE NOT NULL,
            price     DECIMAL(10,2) NOT NULL DEFAULT 0,
            currency  VARCHAR(8) NOT NULL DEFAULT \'CNY\',
            PRIMARY KEY (app_id, day),
            KEY idx_day (day)
        ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4'
    );
    $pdo->exec(
        'CREATE TABLE IF NOT EXISTS store_scan_state (
            k VARCHAR(32)  NOT NULL PRIMARY KEY,
            v VARCHAR(200) NOT NULL DEFAULT \'\'
        ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4'
    );

    // 老库补列：第一版只有 app_id/name/artist/icon/url/price/currency/chart/updated_at
    $cols = [];
    foreach ($pdo->query('SHOW COLUMNS FROM store_prices') as $c) {
        $cols[(string)$c['Field']] = true;
    }
    $add = [
        'genre'      => 'ALTER TABLE store_prices ADD COLUMN genre VARCHAR(8) NOT NULL DEFAULT \'\'',
        'first_seen' => 'ALTER TABLE store_prices ADD COLUMN first_seen DATE NULL',
        'on_paid_at' => 'ALTER TABLE store_prices ADD COLUMN on_paid_at DATE NULL',
        'last_check' => 'ALTER TABLE store_prices ADD COLUMN last_check DATE NULL',
        'alive'      => 'ALTER TABLE store_prices ADD COLUMN alive TINYINT NOT NULL DEFAULT 1',
    ];
    foreach ($add as $col => $sql) {
        if (!isset($cols[$col])) $pdo->exec($sql);
    }
    // 复查队列靠它排序：老库这两列刚补上时全是 NULL，先按 updated_at 兜个底
    try {
        $pdo->exec('ALTER TABLE store_prices ADD KEY idx_check (alive, last_check)');
    } catch (Throwable $e) {
        // 索引已存在时 MySQL 报 1061，忽略
    }
}

function store_state_get(PDO $pdo, string $key, string $default = ''): string
{
    try {
        $st = $pdo->prepare('SELECT v FROM store_scan_state WHERE k = ?');
        $st->execute([$key]);
        $v = $st->fetchColumn();
        return $v === false ? $default : (string)$v;
    } catch (Throwable $e) {
        return $default;
    }
}

function store_state_set(PDO $pdo, string $key, string $value): void
{
    try {
        $pdo->prepare(
            'INSERT INTO store_scan_state (k, v) VALUES (?, ?) ON DUPLICATE KEY UPDATE v = VALUES(v)'
        )->execute([$key, $value]);
    } catch (Throwable $e) {
    }
}

// ---------------------------------------------------------------- 抓取

/**
 * 付费榜清单。总榜单独抓（掉榜检测要用它），分类榜按游标轮转。
 * genre id 用 Apple 自己的分类编号。
 */
function store_feed_list(): array
{
    return [
        'top'    => STORE_HOST . '/' . STORE_COUNTRY . '/rss/toppaidapplications/limit=200/json',
        'genres' => [
            '6014' => 'games',        // 游戏
            '6002' => 'utilities',    // 工具
            '6009' => 'photo',        // 摄影与录像
            '6007' => 'productivity', // 效率
            '6017' => 'education',    // 教育
            '6013' => 'health',       // 健康健美
            '6015' => 'finance',      // 财务
            '6004' => 'design',       // 图形和设计
            '6012' => 'music',        // 音乐
            '6010' => 'entertain',    // 娱乐
            '6018' => 'lifestyle',    // 生活
            '6022' => 'business',     // 商务
            '6023' => 'books',        // 图书
            '6024' => 'weather',      // 天气
            '6021' => 'navigation',   // 导航
        ],
    ];
}

/**
 * 并发抓多个地址。
 *
 * 必须显式给 CURLOPT_ENCODING：这几台主机统一强制 gzip，不声明压缩支持的话
 * 拿到的是二进制，json_decode 直接失败（而且不报错，只是「没有数据」）。
 */
function store_fetch_many(array $urls): array
{
    if (count($urls) === 0) return [];

    $mh = curl_multi_init();
    $handles = [];
    foreach ($urls as $key => $url) {
        $ch = curl_init($url);
        curl_setopt_array($ch, [
            CURLOPT_RETURNTRANSFER => true,
            CURLOPT_FOLLOWLOCATION => true,
            CURLOPT_MAXREDIRS      => 3,
            CURLOPT_POSTREDIR      => 3,
            CURLOPT_ENCODING       => '',
            CURLOPT_CONNECTTIMEOUT => 5,
            CURLOPT_TIMEOUT        => 12,
            CURLOPT_USERAGENT      => 'iMag/1.0 (store price snapshot)',
            CURLOPT_HTTPHEADER     => ['Accept: application/json, text/javascript, */*'],
        ]);
        curl_multi_add_handle($mh, $ch);
        $handles[$key] = $ch;
    }

    $running = null;
    do {
        $status = curl_multi_exec($mh, $running);
        if ($status !== CURLM_OK) break;
        if ($running > 0) curl_multi_select($mh, 0.4);
    } while ($running > 0);

    $out = [];
    foreach ($handles as $key => $ch) {
        $body = curl_multi_getcontent($ch);
        $code = (int)curl_getinfo($ch, CURLINFO_HTTP_CODE);
        curl_multi_remove_handle($mh, $ch);
        curl_close($ch);

        if (is_string($body) && $code === 200 && $body !== '') {
            $json = json_decode($body, true);
            if (is_array($json)) $out[$key] = $json;
        }
    }
    curl_multi_close($mh);
    return $out;
}

/** 从一页榜单里取出 [{id,name,artist,icon,url,price,currency}]。 */
function store_parse_feed(array $json): array
{
    $out = [];
    $entries = $json['feed']['entry'] ?? null;
    if (!is_array($entries)) return $out;
    // 只有一条时 Apple 返回对象而不是数组
    if (isset($entries['id'])) $entries = [$entries];

    foreach ($entries as $e) {
        if (!is_array($e)) continue;

        $id = (string)($e['id']['attributes']['im:id'] ?? '');
        if ($id === '') continue;

        $price = null;
        $currency = 'CNY';
        if (isset($e['im:price']['attributes']) && is_array($e['im:price']['attributes'])) {
            $amount = $e['im:price']['attributes']['amount'] ?? null;
            if ($amount !== null && is_numeric($amount)) $price = (float)$amount;
            $cur = $e['im:price']['attributes']['currency'] ?? '';
            if (is_string($cur) && $cur !== '') $currency = substr($cur, 0, 8);
        }
        // 价格是这套对比的唯一依据，取不到就跳过，宁可少一条也不写错一条
        if ($price === null) continue;

        $images = $e['im:image'] ?? null;
        $icon = '';
        if (is_array($images)) {
            $last = end($images);
            if (is_array($last) && isset($last['label'])) $icon = (string)$last['label'];
        }
        $icon = str_replace('100x100bb', '600x600bb', $icon);

        $out[] = [
            'id'       => $id,
            'name'     => (string)($e['im:name']['label'] ?? ''),
            'artist'   => (string)($e['im:artist']['label'] ?? ''),
            'icon'     => $icon,
            'url'      => (string)($e['link']['attributes']['href'] ?? ''),
            'price'    => $price,
            'currency' => $currency,
        ];
    }
    return $out;
}

/** 批量写库：一条 SQL 顶几百次 execute，慢查询日志里也只留一行。 */
function store_store_apps(PDO $pdo, array $apps, string $chart, string $genre): int
{
    if (count($apps) === 0) return 0;

    $valueGroups = [];
    $args = [];
    foreach ($apps as $a) {
        $valueGroups[] = '(?,?,?,?,?,?,?,?,?,CURDATE(),CURDATE(),CURDATE(),1,NOW())';
        array_push(
            $args,
            $a['id'], $a['name'], $a['artist'], $a['icon'], $a['url'],
            $a['price'], $a['currency'], $chart, $genre
        );
    }

    $sql = 'INSERT INTO store_prices
                (app_id, name, artist, icon, url, price, currency, chart, genre,
                 first_seen, on_paid_at, last_check, alive, updated_at)
            VALUES ' . implode(',', $valueGroups) . '
            ON DUPLICATE KEY UPDATE
                name = VALUES(name), artist = VALUES(artist), icon = VALUES(icon),
                url = VALUES(url), price = VALUES(price), currency = VALUES(currency),
                chart = VALUES(chart), genre = VALUES(genre),
                on_paid_at = CURDATE(), last_check = CURDATE(),
                alive = 1, updated_at = NOW()';
    $pdo->prepare($sql)->execute($args);

    // 当日快照：主键 (app_id, day)，同一天多轮扫描只保留最新价格
    $logGroups = [];
    $logArgs = [];
    foreach ($apps as $a) {
        $logGroups[] = '(?,CURDATE(),?,?)';
        array_push($logArgs, $a['id'], $a['price'], $a['currency']);
    }
    $pdo->prepare(
        'INSERT INTO store_price_log (app_id, day, price, currency) VALUES '
        . implode(',', $logGroups)
        . ' ON DUPLICATE KEY UPDATE price = VALUES(price), currency = VALUES(currency)'
    )->execute($logArgs);

    return count($apps);
}

/**
 * 用 lookup 复查一批已知 id 的当前价格。
 *
 * lookup 是唯一能「按 id 精确问价」的公开接口：一次最多带 100 个 id，
 * 返回里只有还活着的应用，缺谁就是下架了。
 */
function store_lookup(PDO $pdo, array $ids): array
{
    $ids = array_values(array_unique(array_filter($ids, function ($v) {
        return $v !== '' && ctype_digit((string)$v);
    })));
    if (count($ids) === 0) return [];

    $rows = [];
    foreach (array_chunk($ids, STORE_LOOKUP_BATCH) as $chunk) {
        $url = STORE_HOST . '/lookup?id=' . implode(',', $chunk)
             . '&country=' . STORE_COUNTRY . '&entity=software';
        $res = store_fetch_many(['q' => $url]);
        $json = $res['q'] ?? null;
        if ($json === null) continue;

        foreach (($json['results'] ?? []) as $r) {
            if (!is_array($r)) continue;
            $id = (string)($r['trackId'] ?? '');
            if ($id === '') continue;
            $rows[] = [
                'id'       => $id,
                'name'     => (string)($r['trackName'] ?? ''),
                'artist'   => (string)($r['artistName'] ?? ''),
                'icon'     => (string)($r['artworkUrl512'] ?? $r['artworkUrl100'] ?? ''),
                'url'      => (string)($r['trackViewUrl'] ?? ''),
                'price'    => isset($r['price']) && is_numeric($r['price']) ? (float)$r['price'] : null,
                'currency' => (string)($r['currency'] ?? 'CNY'),
            ];
        }
    }
    return $rows;
}

/**
 * 把 lookup 的结果写回：价格变了才写一条当日价格，没变只更新复查时间。
 * 返回真正发生变化的条数。
 */
function store_apply_recheck(PDO $pdo, array $rows): int
{
    if (count($rows) === 0) return 0;

    $prev = [];
    $ids = array_column($rows, 'id');
    foreach (array_chunk($ids, 500) as $chunk) {
        $ph = implode(',', array_fill(0, count($chunk), '?'));
        $st = $pdo->prepare("SELECT app_id, price FROM store_prices WHERE app_id IN ($ph)");
        $st->execute($chunk);
        foreach ($st->fetchAll() as $r) {
            $prev[(string)$r['app_id']] = (float)$r['price'];
        }
    }

    $changed = [];
    $touched = [];
    foreach ($rows as $r) {
        if ($r['price'] === null) continue;
        $old = $prev[$r['id']] ?? null;
        if ($old === null || abs($old - $r['price']) > 0.001) {
            $changed[] = $r;
        } else {
            $touched[] = $r['id'];
        }
    }

    if (count($touched) > 0) {
        foreach (array_chunk($touched, 500) as $chunk) {
            $ph = implode(',', array_fill(0, count($chunk), '?'));
            $pdo->prepare("UPDATE store_prices SET last_check = CURDATE() WHERE app_id IN ($ph)")
                ->execute($chunk);
        }
    }

    if (count($changed) > 0) {
        // 价格变了：刷新详情、写当日价格（不写的话明天会比到更早的价格上）
        $valueGroups = [];
        $args = [];
        foreach ($changed as $a) {
            $valueGroups[] = '(?,?,?,?,?,?,?,CURDATE(),CURDATE(),1,NOW())';
            array_push($args, $a['id'], $a['name'], $a['artist'], $a['icon'], $a['url'], $a['price'], $a['currency']);
        }
        $pdo->prepare(
            'INSERT INTO store_prices (app_id, name, artist, icon, url, price, currency, first_seen, last_check, alive, updated_at)
             VALUES ' . implode(',', $valueGroups) . '
             ON DUPLICATE KEY UPDATE
                name = VALUES(name), artist = VALUES(artist), icon = VALUES(icon), url = VALUES(url),
                price = VALUES(price), currency = VALUES(currency),
                last_check = CURDATE(), alive = 1, updated_at = NOW()'
        )->execute($args);

        $logGroups = [];
        $logArgs = [];
        foreach ($changed as $a) {
            $logGroups[] = '(?,CURDATE(),?,?)';
            array_push($logArgs, $a['id'], $a['price'], $a['currency']);
        }
        $pdo->prepare(
            'INSERT INTO store_price_log (app_id, day, price, currency) VALUES '
            . implode(',', $logGroups) . '
            ON DUPLICATE KEY UPDATE price = VALUES(price), currency = VALUES(currency)'
        )->execute($logArgs);
    }

    return count($changed);
}

/** 查不到的应用 = 已下架，标掉，别再浪费复查额度。 */
function store_mark_dead(PDO $pdo, array $asked, array $found): void
{
    $missing = array_values(array_diff(array_map('strval', $asked), array_map('strval', $found)));
    if (count($missing) === 0) return;

    foreach (array_chunk($missing, 500) as $chunk) {
        $ph = implode(',', array_fill(0, count($chunk), '?'));
        try {
            $pdo->prepare("UPDATE store_prices SET alive = 0, last_check = CURDATE() WHERE app_id IN ($ph)")
                ->execute($chunk);
        } catch (Throwable $e) {
        }
    }
}

// ---------------------------------------------------------------- 扫描

/**
 * 跑一轮扫描：总榜（顺带掉榜复查）+ N 个分类榜 + 池子复查。
 * 返回本轮实际抓到的数据量，供接口回显「这次扫了多少」。
 */
function store_scan(PDO $pdo, bool $force = false): array
{
    $started = microtime(true);
    $stat = ['feeds' => 0, 'apps' => 0, 'rechecked' => 0, 'dropped' => 0, 'skipped' => false];

    // 节流：一轮扫描要发十来个请求，几秒钟。商店页一天会被打开很多次，
    // 不能每次都重扫 —— 半小时内重复打开直接给上次的结果。
    $now = 0;
    try { $now = (int)$pdo->query('SELECT UNIX_TIMESTAMP(NOW())')->fetchColumn(); } catch (Throwable $e) { }
    $last = (int)store_state_get($pdo, 'last_round_ts', '0');
    if (!$force && $last > 0 && $now > 0 && ($now - $last) < 1800) {
        $stat['skipped'] = true;
        return $stat;
    }
    if ($now > 0) store_state_set($pdo, 'last_round_ts', (string)$now);

    $feeds = store_feed_list();

    // 游标：分类榜一轮一轮往下走，不会每次都只扫前几个
    $cursor = (int)store_state_get($pdo, 'genre_cursor', '0');
    $keys = array_keys($feeds['genres']);
    $total = count($keys);
    if ($cursor < 0 || $cursor >= $total) $cursor = 0;

    $urls = ['top' => $feeds['top']];
    $picked = [];
    for ($i = 0; $i < STORE_GENRE_PER_RUN && $i < $total; $i++) {
        $gk = $keys[($cursor + $i) % $total];
        $urls['g' . $gk] = STORE_HOST . '/' . STORE_COUNTRY
            . '/rss/toppaidapplications/limit=100/genre=' . $gk . '/json';
        $picked[] = $gk;
    }
    store_state_set($pdo, 'genre_cursor', (string)(($cursor + count($picked)) % max(1, $total)));

    // 掉榜名单必须在写入「今天在榜」之前取出来
    $yesterdayOnPaid = [];
    try {
        $st = $pdo->query('SELECT app_id FROM store_prices WHERE on_paid_at = CURDATE() - INTERVAL 1 DAY');
        foreach ($st->fetchAll() as $r) $yesterdayOnPaid[(string)$r['app_id']] = true;
    } catch (Throwable $e) {
    }

    $fetched = store_fetch_many($urls);
    $stat['feeds'] = count($fetched);

    $onChart = [];
    foreach ($fetched as $key => $json) {
        $apps = store_parse_feed($json);
        if (count($apps) === 0) continue;

        $isTop = ($key === 'top');
        $genre = $isTop ? '' : substr($key, 1);
        try {
            $stat['apps'] += store_store_apps($pdo, $apps, $isTop ? 'paid' : ('g' . $genre), $genre);
        } catch (Throwable $e) {
            continue;
        }
        if ($isTop) {
            foreach ($apps as $a) $onChart[(string)$a['id']] = true;
        }
    }

    // 掉榜复查：昨天在总榜、今天不在的，很可能就是刚降到 0 元被付费榜剔掉的
    if (count($onChart) > 0 && count($yesterdayOnPaid) > 0) {
        $dropped = [];
        foreach ($yesterdayOnPaid as $id => $_) {
            if (!isset($onChart[$id])) $dropped[] = $id;
        }
        $stat['dropped'] = count($dropped);

        // 一次 lookup 批量查（最多 100 个），不要一个个查 —— 掉榜的常常上百个
        $queue = array_slice($dropped, 0, STORE_LOOKUP_BATCH);
        foreach (array_chunk($queue, STORE_LOOKUP_BATCH) as $chunk) {
            if (microtime(true) - $started > STORE_SOFT_SECONDS) break;
            $rows = store_lookup($pdo, $chunk);
            store_apply_recheck($pdo, $rows);
            store_mark_dead($pdo, $chunk, array_column($rows, 'id'));
        }
    }

    // 池子轮检：最久没查过的先查，每次请求推进一批
    if ($force || microtime(true) - $started < STORE_SOFT_SECONDS) {
        try {
            $st = $pdo->prepare(
                'SELECT app_id FROM store_prices
                  WHERE alive = 1 AND (last_check IS NULL OR last_check < CURDATE())
                  ORDER BY last_check IS NULL DESC, last_check ASC
                  LIMIT ' . (int)STORE_RECHECK_MAX
            );
            $st->execute();
            $ids = array_map('strval', array_column($st->fetchAll(), 'app_id'));

            foreach (array_chunk($ids, STORE_LOOKUP_BATCH) as $chunk) {
                if (!$force && microtime(true) - $started > STORE_SOFT_SECONDS) break;
                $rows = store_lookup($pdo, $chunk);
                $stat['rechecked'] += store_apply_recheck($pdo, $rows);
                store_mark_dead($pdo, $chunk, array_column($rows, 'id'));
            }
        } catch (Throwable $e) {
        }
    }

    return $stat;
}

// ---------------------------------------------------------------- 入参

try {
    store_table($pdo);
} catch (Throwable $e) {
    store_out(500, ['ok' => false, 'error' => 'db_unavailable']);
}

$action = (string)($_GET['action'] ?? 'deals');

// 定时任务入口：把整轮扫描跑满，客户端不必等
if ($action === 'refresh') {
    $want = (string)($_GET['key'] ?? '');
    $real = '';
    try { $real = (string)imag_setting($pdo, 'store_cron_key', ''); } catch (Throwable $e) { $real = ''; }
    if ($real === '' || $want === '' || !hash_equals($real, $want)) {
        store_out(403, ['ok' => false, 'error' => 'forbidden']);
    }
    @set_time_limit(120);
    $total = ['feeds' => 0, 'apps' => 0, 'rechecked' => 0, 'dropped' => 0];
    for ($i = 0; $i < 3; $i++) {
        // 三轮都强制：定时任务本来就是来补扫描的，不该被「半小时节流」挡掉
        $one = store_scan($pdo, true);
        foreach ($one as $k => $v) {
            if (is_int($v)) $total[$k] += $v;
        }
    }
    store_out(200, ['ok' => true, 'scanned' => $total]);
}

if ($action !== 'deals') store_out(400, ['ok' => false, 'error' => 'bad_action']);

// ---------------------------------------------------------------- 出结果

try {
    $stat = store_scan($pdo);

    // 当天价格 vs 上一次价格（严格早于今天）。
    // 用派生表再过滤：直接在 HAVING 里比别名，不同 MySQL 配置下行为不一致。
    $stmt = $pdo->query(
        'SELECT * FROM (
            SELECT p.app_id AS app_id, p.name AS name, p.artist AS artist, p.icon AS icon,
                   p.url AS url, p.price AS price, p.currency AS currency, p.alive AS alive,
                   (SELECT l.price FROM store_price_log l
                     WHERE l.app_id = p.app_id AND l.day < CURDATE()
                     ORDER BY l.day DESC LIMIT 1) AS prev_price
            FROM store_prices p
         ) t
         WHERE t.prev_price IS NOT NULL AND t.price < t.prev_price
         ORDER BY (t.prev_price - t.price) DESC
         LIMIT ' . STORE_DEAL_MAX
    );

    $items = [];
    $free = 0;
    foreach ($stmt->fetchAll() as $r) {
        $now  = (float)$r['price'];
        $prev = (float)$r['prev_price'];
        if ($now <= 0) $free++;
        $items[] = [
            'appId'     => (string)$r['app_id'],
            'name'      => (string)$r['name'],
            'artist'    => (string)$r['artist'],
            'icon'      => (string)$r['icon'],
            'url'       => (string)$r['url'],
            'price'     => $now,
            'prevPrice' => $prev,
            'currency'  => (string)$r['currency'],
            'kind'      => $now <= 0 ? 'free' : 'drop',
        ];
    }

    try {
        $updatedAt = (int)$pdo->query('SELECT UNIX_TIMESTAMP(MAX(updated_at)) FROM store_prices')->fetchColumn();
    } catch (Throwable $e) {
        $updatedAt = 0;
    }

    // 限免排前面；同为限免时，原价高的排前面（用户更在意贵的那几个）
    usort($items, function ($a, $b) {
        if ($a['kind'] !== $b['kind']) return $a['kind'] === 'free' ? -1 : 1;
        if ($a['kind'] === 'free' && abs($a['prevPrice'] - $b['prevPrice']) > 0.001) {
            return $b['prevPrice'] <=> $a['prevPrice'];
        }
        return ($b['prevPrice'] - $b['price']) <=> ($a['prevPrice'] - $a['price']);
    });

    store_out(200, [
        'ok'        => true,
        'updatedAt' => $updatedAt,
        'freeCount' => $free,
        'scanned'   => $stat,
        'items'     => $items,
    ]);
} catch (Throwable $e) {
    store_out(500, ['ok' => false, 'error' => 'query_failed']);
}
