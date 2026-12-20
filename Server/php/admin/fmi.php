<?php
/**
 * 后台 · 激活锁查询（专业验机）配置。
 *
 * 这里填的密钥会存进 app_settings 表，api/fmi.php 每次请求都先读库、读不到才回落到
 * config.php 的 IMAG_FMI_KEY。改完立即生效，不用改文件、不用重启 PHP。
 */
if (session_status() === PHP_SESSION_NONE) session_start();
require_once __DIR__ . '/../lib/db.php';
require_once __DIR__ . '/../lib/auth.php';
require_once __DIR__ . '/../lib/settings.php';
auth_require_login();

/**
 * 上游连通性探测：用 api_test=1 走一次「模拟查询」，不产生费用。
 *
 * 排查「上游后台显示查询成功、这边全是失败」时，第一步要看的就是这一段：
 * HTTP 码、Content-Type、返回体的开头。拿到的是 HTML 就说明请求在半路被网关
 * 拦下了（或者地址指到了别的页面），而不是密钥或序列号的问题。
 */
function fmi_admin_probe(string $url, string $apiId, string $key): array
{
    if ($key === '')  return ['ok' => false, 'text' => '尚未配置密钥：先在上面填一个并保存，再点测试。'];
    if ($url === '')  return ['ok' => false, 'text' => '上游地址是空的。'];
    if (!function_exists('curl_init')) return ['ok' => false, 'text' => '这台服务器没有安装 PHP curl 扩展。'];

    $ch = curl_init($url);
    curl_setopt_array($ch, [
        CURLOPT_POST           => true,
        CURLOPT_POSTFIELDS     => http_build_query([
            'sn'       => 'F17RG2V8G5MN',   // api_test=1 时上游不查库，序列号只要格式合法
            'api_id'   => $apiId,
            'api_test' => '1',
            'api_key'  => $key,
        ]),
        CURLOPT_RETURNTRANSFER => true,
        CURLOPT_CONNECTTIMEOUT => 8,
        CURLOPT_TIMEOUT        => 20,
        CURLOPT_FOLLOWLOCATION => true,
        CURLOPT_MAXREDIRS      => 3,
        CURLOPT_POSTREDIR      => 3,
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

    if ($raw === false) return ['ok' => false, 'text' => '连接失败：' . $err];

    $body   = trim((string)$raw);
    $isJson = $body !== '' && ($body[0] === '{' || $body[0] === '[');
    $head = implode(' · ', [
        'HTTP ' . $http,
        'Content-Type ' . ($type === '' ? '（无）' : $type),
        '长度 ' . strlen($body) . ' 字节',
        $isJson ? 'JSON' : '非 JSON',
    ]);
    return [
        'ok'   => $http === 200 && $isJson,
        'text' => $head . "\n" . (function_exists('mb_substr')
            ? mb_substr($body, 0, 600, 'UTF-8')
            : substr($body, 0, 600)),
    ];
}

// ---- 保存 ----
if ($_SERVER['REQUEST_METHOD'] === 'POST' && ($_POST['action'] ?? '') === 'save') {
    $key = trim((string)($_POST['api_key'] ?? ''));

    if (isset($_POST['clear_key'])) {
        imag_setting_set($pdo, 'fmi_api_key', '');          // 清空 = 回到 config.php 的默认值
    } elseif ($key !== '') {
        imag_setting_set($pdo, 'fmi_api_key', $key);        // 留空表示不修改
    }

    imag_setting_set($pdo, 'fmi_api_url', trim((string)($_POST['api_url'] ?? '')));
    imag_setting_set($pdo, 'fmi_api_id', trim((string)($_POST['api_id'] ?? '')));

    $limit = (int)($_POST['daily_limit'] ?? 0);
    imag_setting_set($pdo, 'fmi_daily_limit', $limit > 0 ? (string)$limit : '');

    $hours = (int)($_POST['cache_hours'] ?? 0);
    imag_setting_set($pdo, 'fmi_cache_hours', $hours > 0 ? (string)$hours : '');

    header('Location: fmi.php?ok=1');
    exit;
}

// ---- 当前生效值（库 > config.php）----
$dbKey     = imag_setting($pdo, 'fmi_api_key', '');
$effKey    = trim(imag_setting($pdo, 'fmi_api_key', FMI_API_KEY));
$effUrl    = trim(imag_setting($pdo, 'fmi_api_url', FMI_API_URL));
if ($effUrl === '') $effUrl = FMI_API_URL;
$effApiId  = trim(imag_setting($pdo, 'fmi_api_id', FMI_API_ID));
if ($effApiId === '') $effApiId = FMI_API_ID;
$effLimit  = (int)imag_setting($pdo, 'fmi_daily_limit', (string)FMI_DAILY_LIMIT);
if ($effLimit < 1) $effLimit = FMI_DAILY_LIMIT;
$effHours  = (int)imag_setting($pdo, 'fmi_cache_hours', (string)(int)(FMI_CACHE_SECONDS / 3600));
if ($effHours < 1) $effHours = (int)(FMI_CACHE_SECONDS / 3600);
if ($effHours < 1) $effHours = 1;

// ---- 上游探测（只在点按钮时跑一次，走模拟查询，不产生费用）----
$probe = null;
if ($_SERVER['REQUEST_METHOD'] === 'POST' && ($_POST['action'] ?? '') === 'probe') {
    $probe = fmi_admin_probe($effUrl, $effApiId, $effKey);
}

// ---- 用量统计（表可能还没建，全部吞掉）----
// 旧库没有 note 列时先补上：这一列存的是失败诊断，后台要能看到，
// 否则「上游后台说成功、这边全是失败」就只能靠猜。
try { $pdo->exec("ALTER TABLE fmi_logs ADD COLUMN note VARCHAR(255) NOT NULL DEFAULT ''"); } catch (Throwable $e) { }

$today = ['n' => 0, 'real' => 0, 'cached' => 0, 'fail' => 0];
$cache = ['n' => 0, 'a' => null, 'b' => null];
$logs  = [];
try {
    $row = $pdo->query(
        'SELECT COUNT(*) AS n,
                COALESCE(SUM(cached = 0 AND ok = 1), 0) AS real,
                COALESCE(SUM(cached = 1), 0) AS cached,
                COALESCE(SUM(ok = 0), 0) AS fail
         FROM fmi_logs WHERE created_at >= CURDATE()'
    )->fetch();
    if ($row) $today = array_map('intval', $row);

    $row = $pdo->query('SELECT COUNT(*) AS n, MIN(checked_at) AS a, MAX(checked_at) AS b FROM fmi_cache')->fetch();
    if ($row) $cache = $row;
} catch (Throwable $e) { }

// ---- 缓存自检：同一台设备重复下单时，一眼看出是表写不进去还是时间对不上 ----
$diag = [
    'err'      => '',
    'cols'     => [],
    'missing'  => [],
    'rows'     => null,
    'recent'   => [],
    'mysqlNow' => '',
    'phpNow'   => date('Y-m-d H:i:s'),
    'phpTz'    => date_default_timezone_get(),
];
try {
    $diag['cols'] = $pdo->query('SHOW COLUMNS FROM fmi_cache')->fetchAll();

    $r = $pdo->query('SELECT COUNT(*) AS n FROM fmi_cache')->fetch();
    $diag['rows'] = (int)($r['n'] ?? 0);

    $diag['recent'] = $pdo->query(
        'SELECT sn, fmi, checked_at, TIME_TO_SEC(TIMEDIFF(NOW(), checked_at)) AS age
         FROM fmi_cache ORDER BY checked_at DESC LIMIT 5'
    )->fetchAll();

    $r = $pdo->query('SELECT NOW() AS n')->fetch();
    $diag['mysqlNow'] = (string)($r['n'] ?? '');
} catch (Throwable $e) {
    $diag['err'] = $e->getMessage();
}

$fmiExpect = ['sn', 'fmi', 'model', 'payload', 'checked_at', 'hits'];
$fmiGot    = array_map(static fn($c) => (string)($c['Field'] ?? ''), $diag['cols']);
$diag['missing'] = array_values(array_diff($fmiExpect, $fmiGot));

try {
    $logs = $pdo->query(
        'SELECT l.created_at, l.sn, l.fmi, l.cached, l.ok, l.note, l.user_id, u.username
         FROM fmi_logs l LEFT JOIN users u ON u.id = l.user_id
         ORDER BY l.id DESC LIMIT 30'
    )->fetchAll();
} catch (Throwable $e) { }

function fmi_mask_sn(string $sn): string
{
    $sn = trim($sn);
    if (strlen($sn) <= 8) return $sn;
    return substr($sn, 0, 4) . '…' . substr($sn, -4);
}

$cost = (int)$today['real'] * 0.13;
$msg  = isset($_GET['ok']) ? '设置已保存，下一次查询立即生效。' : '';
?>
<!doctype html>
<html lang="zh-CN">
<head>
  <meta charset="utf-8">
  <meta name="viewport" content="width=device-width, initial-scale=1">
  <title>iMag 后台 · 激活锁查询</title>
  <link rel="stylesheet" href="style.css">
</head>
<body>
  <header class="topbar">
    <div class="brand">iMag 后台控制台</div>
    <nav class="nav">
      <a href="overview.php">概览</a>
      <a href="dashboard.php">版本 / 设备</a>
      <a href="baseband.php">基带管理</a>
      <a href="devimages.php">开发者镜像</a>
      <a href="fmi.php" class="active">激活锁查询</a>
<a href="iboot.php">iBoot 对照</a>
      <a href="plugins.php">插件审核</a>
      <a href="file_update.php">后端更新</a>
      <a href="crashes.php">崩溃日志</a>
      <a href="users.php">账号管理</a>
      <a href="appeals.php">封禁申诉</a>
      <a href="langs.php">语言调查</a>
      <a href="stats.php">数据看板</a>
      <a href="announcements.php">公告</a>
      <a href="feedback.php">反馈工单</a>
    </nav>
    <a class="btn-ghost" href="logout.php">退出登录</a>
  </header>

  <main class="wrap">
    <?php if ($msg): ?><div class="alert ok"><?php echo htmlspecialchars($msg); ?></div><?php endif; ?>

    <section class="card">
      <h2>今日用量</h2>
      <p class="muted">
        真实下单才计费；缓存命中与失败（上游退费）不花钱。单价按 0.13 元/次估算。
      </p>
      <table>
        <thead>
          <tr><th>查询次数</th><th>真实下单</th><th>缓存命中</th><th>失败</th><th>预计费用</th><th>每日上限</th></tr>
        </thead>
        <tbody>
          <tr>
            <td><?php echo (int)$today['n']; ?></td>
            <td><?php echo (int)$today['real']; ?></td>
            <td><?php echo (int)$today['cached']; ?></td>
            <td><?php echo (int)$today['fail']; ?></td>
            <td>¥<?php echo number_format($cost, 2); ?></td>
            <td><?php echo (int)$effLimit; ?> 次/账号</td>
          </tr>
        </tbody>
      </table>
      <p class="muted">
        缓存条目：<?php echo (int)$cache['n']; ?> 条
        <?php if (!empty($cache['b'])): ?>
          · 最近写入 <?php echo htmlspecialchars((string)$cache['b']); ?>
        <?php endif; ?>
        · 有效期 <?php echo (int)$effHours; ?> 小时
      </p>
    </section>

    <section class="card">
      <h2>缓存自检</h2>
      <p class="muted">
        同一台设备在有效期内只该向上游下一次单。若条目数长期为 0，说明写缓存失败，
        请查 PHP 错误日志里的 <code>fmi cache write:</code>；若「距今」是负数或几万秒，
        说明 PHP 与 MySQL 时区不一致（现已改用 MySQL 自己算时间差）。
      </p>
      <?php if ($diag['err'] !== ''): ?>
        <div class="alert">读取 fmi_cache 失败：<?php echo htmlspecialchars($diag['err']); ?></div>
      <?php else: ?>
        <?php if ($diag['missing']): ?>
          <div class="alert">缓存表缺少列：<?php echo htmlspecialchars(implode('、', $diag['missing'])); ?></div>
        <?php endif; ?>
        <p class="muted">
          条目 <?php echo (int)$diag['rows']; ?> 条
          · 列 <?php echo htmlspecialchars(implode(' / ', $fmiGot)); ?>
          <br>
          PHP <?php echo htmlspecialchars($diag['phpNow'] . '（' . $diag['phpTz'] . '）'); ?>
          · MySQL <?php echo htmlspecialchars($diag['mysqlNow']); ?>
        </p>
        <table>
          <thead><tr><th>标识</th><th>结果</th><th>写入时间</th><th>距今</th></tr></thead>
          <tbody>
            <?php foreach ($diag['recent'] as $r): ?>
            <tr>
              <td><?php echo htmlspecialchars(fmi_mask_sn((string)$r['sn'])); ?></td>
              <td>
                <?php
                  if ($r['fmi'] === 'on') echo '开启';
                  elseif ($r['fmi'] === 'off') echo '关闭';
                  else echo '失败';
                ?>
              </td>
              <td><?php echo htmlspecialchars((string)$r['checked_at']); ?></td>
              <td><?php echo (int)$r['age']; ?> 秒</td>
            </tr>
            <?php endforeach; ?>
            <?php if (empty($diag['recent'])): ?><tr><td colspan="4" class="muted">暂无缓存</td></tr><?php endif; ?>
          </tbody>
        </table>
      <?php endif; ?>
    </section>

    <section class="card">
      <h2>查询密钥 <span class="badge"><?php echo $effKey !== '' ? '已配置' : '未配置'; ?></span></h2>
      <p class="muted">
        当前密钥：<code><?php echo $effKey === '' ? '（空）' : htmlspecialchars(imag_mask_secret($effKey)); ?></code>
        · 来源：<?php echo $dbKey !== '' ? '后台设置' : 'config.php / 环境变量'; ?>
        <br>
        密钥只写入数据库，页面上不会再以明文回显；留空提交表示不修改，勾选「清空密钥」则回落到 config.php 的值。
      </p>

      <form method="post" class="form-grid">
        <input type="hidden" name="action" value="save">

        <label>API 密钥（api_key）</label>
        <input name="api_key" type="password" autocomplete="new-password" spellcheck="false" placeholder="留空表示不修改">

        <label class="chk"><input type="checkbox" name="clear_key"> 清空后台保存的密钥（回落到 config.php）</label>

        <label>上游地址</label>
        <input name="api_url" value="<?php echo htmlspecialchars($effUrl); ?>" spellcheck="false">

        <label>接口编号（api_id）</label>
        <input name="api_id" value="<?php echo htmlspecialchars($effApiId); ?>">

        <label>每个账号每日真实查询上限</label>
        <input name="daily_limit" type="number" min="1" max="100000" value="<?php echo (int)$effLimit; ?>">

        <label>结果缓存时长（小时）</label>
        <input name="cache_hours" type="number" min="1" max="720" value="<?php echo (int)$effHours; ?>">

        <div class="form-actions"><button type="submit" class="btn primary">保存设置</button></div>
      </form>

      <form method="post" style="margin-top:12px">
        <input type="hidden" name="action" value="probe">
        <div style="display:flex;align-items:center;gap:12px;flex-wrap:wrap">
          <button type="submit" class="btn">测试上游连通性</button>
          <span class="muted">走一次模拟查询，不产生费用。改了密钥请先保存再测。</span>
        </div>
      </form>

      <?php if ($probe !== null): ?>
        <div class="alert <?php echo $probe['ok'] ? 'ok' : ''; ?>" style="margin-top:14px">
          <strong><?php echo $probe['ok'] ? '上游可用，返回的是 JSON。' : '上游返回的内容不可用，看下面这段原文。'; ?></strong>
          <pre style="white-space:pre-wrap;word-break:break-all;margin:8px 0 0;font-size:12px;line-height:1.5"><?php echo htmlspecialchars($probe['text']); ?></pre>
        </div>
      <?php endif; ?>
    </section>

    <section class="card">
      <h2>最近查询</h2>
      <p class="muted">序列号做了掩码，只用于核对调用量与计费，不用于定位具体设备。诊断列只在失败时有内容。</p>
      <table>
        <thead><tr><th>时间</th><th>账号</th><th>标识</th><th>结果</th><th>来源</th><th>诊断</th></tr></thead>
        <tbody>
          <?php foreach ($logs as $l): ?>
          <tr>
            <td><?php echo htmlspecialchars((string)$l['created_at']); ?></td>
            <td><?php echo htmlspecialchars((string)($l['username'] ?? ('#' . $l['user_id']))); ?></td>
            <td><?php echo htmlspecialchars(fmi_mask_sn((string)$l['sn'])); ?></td>
            <td>
              <?php
                if (!(int)$l['ok']) echo '失败';
                elseif ($l['fmi'] === 'on') echo '开启';
                elseif ($l['fmi'] === 'off') echo '关闭';
                else echo '未知';
              ?>
            </td>
            <td><?php echo (int)$l['cached'] ? '缓存' : '上游'; ?></td>
            <td class="break"><?php echo htmlspecialchars((string)($l['note'] ?? '')); ?></td>
          </tr>
          <?php endforeach; ?>
          <?php if (empty($logs)): ?><tr><td colspan="6" class="muted">暂无记录</td></tr><?php endif; ?>
        </tbody>
      </table>
    </section>
  </main>
</body>
</html>
