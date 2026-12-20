<?php
/**
 * 后台 · 概览
 *
 * 一眼能看完的运营面板：活跃（月/周/日/在线）、规模（注册/设备/封禁）、
 * 趋势、设备分布、待处理事项。
 *
 * 活跃口径：
 *   - `user_activity_days` 每个账号每天记一行，鉴权通过时写入 —— 这是「真的用过」，
 *     比客户端心跳可靠；但它是新表，上线前的历史补不回来。
 *   - 表还是空的时候（第一天），回落到 `users.last_active`（客户端上报的最后活跃时间），
 *     页面上会注明这是估算值。
 *
 * 所有查询都包了 try/catch：任何一张表不存在，页面也只是少一块，不会整页白屏。
 */
if (session_status() === PHP_SESSION_NONE) session_start();
require_once __DIR__ . '/../lib/db.php';
require_once __DIR__ . '/../lib/auth.php';
require_once __DIR__ . '/../lib/activity.php';
auth_require_login();

function ov_num(PDO $pdo, string $sql, array $args = []): int
{
    try {
        $st = $pdo->prepare($sql);
        $st->execute($args);
        return (int)$st->fetchColumn();
    } catch (Throwable $e) {
        return 0;
    }
}

function ov_rows(PDO $pdo, string $sql, array $args = []): array
{
    try {
        $st = $pdo->prepare($sql);
        $st->execute($args);
        return $st->fetchAll();
    } catch (Throwable $e) {
        return [];
    }
}

function ov_pct(int $part, int $total): string
{
    if ($total <= 0) return '—';
    return round($part * 100 / $total) . '%';
}

imag_activity_ensure($pdo);

// ---------------------------------------------------------------- 活跃
// 只有表里出现了「今天以前」的记录，才说明活跃统计已经跑满一整天、口径可信；
// 否则（刚上线、今天才建表）先按 users.last_active 估算，避免数字第一天先掉一大截。
$byDays = ov_num($pdo, 'SELECT COUNT(*) FROM user_activity_days WHERE day < CURDATE()') > 0;

if ($byDays) {
    $mau = ov_num($pdo, 'SELECT COUNT(DISTINCT user_id) FROM user_activity_days
                         WHERE day >= CURDATE() - INTERVAL 29 DAY');
    $wau = ov_num($pdo, 'SELECT COUNT(DISTINCT user_id) FROM user_activity_days
                         WHERE day >= CURDATE() - INTERVAL 6 DAY');
    $dau = ov_num($pdo, 'SELECT COUNT(DISTINCT user_id) FROM user_activity_days WHERE day = CURDATE()');
} else {
    $mau = ov_num($pdo, 'SELECT COUNT(*) FROM users WHERE status = 1 AND last_active >= NOW() - INTERVAL 30 DAY');
    $wau = ov_num($pdo, 'SELECT COUNT(*) FROM users WHERE status = 1 AND last_active >= NOW() - INTERVAL 7 DAY');
    $dau = ov_num($pdo, 'SELECT COUNT(*) FROM users WHERE status = 1 AND last_active >= CURDATE()');
}

// 在线：客户端每分钟上报一次活跃，5 分钟窗口足够容下一次丢包
$online = ov_num($pdo, 'SELECT COUNT(*) FROM users
                        WHERE status = 1 AND last_active >= NOW() - INTERVAL 5 MINUTE');

// 游客：未登录客户端也会带安装级随机 id（X-Client-Anon），单独一张表。
// 与登录用户是两套口径 —— 同一台机器可能既登录过、也留下过游客记录，
// 所以这两个数字**不能相加**，页面上分开列。
imag_guest_ensure($pdo);
$guestMau = ov_num($pdo, 'SELECT COUNT(DISTINCT anon_id) FROM guest_activity_days
                          WHERE day >= CURDATE() - INTERVAL 29 DAY');
$guestDau = ov_num($pdo, 'SELECT COUNT(DISTINCT anon_id) FROM guest_activity_days
                          WHERE day = CURDATE()');
$guestAll = ov_num($pdo, 'SELECT COUNT(DISTINCT anon_id) FROM guest_activity_days');

// ---------------------------------------------------------------- 规模
$usersTotal  = ov_num($pdo, 'SELECT COUNT(*) FROM users');
$usersToday  = ov_num($pdo, 'SELECT COUNT(*) FROM users WHERE created_at >= CURDATE()');
// 本月：用 DATE_FORMAT 取月初。内层单引号转义，别依赖 MySQL 有没有开 ANSI_QUOTES
$usersMonth  = ov_num($pdo, 'SELECT COUNT(*) FROM users
                             WHERE created_at >= DATE_FORMAT(CURDATE(), \'%Y-%m-01\')');
$banned      = ov_num($pdo, 'SELECT COUNT(*) FROM users WHERE status <> 1');
$developers  = ov_num($pdo, 'SELECT COUNT(*) FROM users WHERE can_developer = 1 OR is_admin = 1');

$devTotal = ov_num($pdo, 'SELECT COUNT(DISTINCT udid) FROM user_devices');
$devToday = ov_num($pdo, 'SELECT COUNT(DISTINCT udid) FROM user_devices WHERE last_seen >= CURDATE()');
$devNew   = ov_num($pdo, 'SELECT COUNT(DISTINCT udid) FROM user_devices WHERE first_seen >= CURDATE()');

// ---------------------------------------------------------------- 待处理
$pendAppeal = ov_num($pdo, 'SELECT COUNT(*) FROM account_appeals WHERE status = 0');
$pendReset  = ov_num($pdo, 'SELECT COUNT(*) FROM password_reset_requests WHERE status = 0');
$crashToday = ov_num($pdo, 'SELECT COUNT(*) FROM crashes WHERE received_at >= CURDATE()');

// 激活锁：真实下单才花钱，缓存命中与失败都不计费
$fmiToday = ov_num($pdo, 'SELECT COUNT(*) FROM fmi_logs WHERE created_at >= CURDATE()');
$fmiReal  = ov_num($pdo, 'SELECT COUNT(*) FROM fmi_logs
                          WHERE created_at >= CURDATE() AND cached = 0 AND ok = 1');

// ---------------------------------------------------------------- 趋势
$days  = 14;
$trend = [];

if ($byDays) {
    $rows = ov_rows($pdo, 'SELECT day, COUNT(*) AS n FROM user_activity_days
                           WHERE day >= CURDATE() - INTERVAL ' . ($days - 1) . ' DAY
                           GROUP BY day');
} else {
    // 活跃表还没有数据时，用「新增注册」顶一下，至少能看出量级变化
    $rows = ov_rows($pdo, 'SELECT DATE(created_at) AS day, COUNT(*) AS n FROM users
                           WHERE created_at >= CURDATE() - INTERVAL ' . ($days - 1) . ' DAY
                           GROUP BY DATE(created_at)');
}
foreach ($rows as $r) $trend[(string)$r['day']] = (int)$r['n'];

$series = [];
for ($i = $days - 1; $i >= 0; $i--) {
    $d = date('Y-m-d', strtotime('-' . $i . ' day'));
    $series[] = ['day' => $d, 'n' => $trend[$d] ?? 0];
}
$trendMax = 1;
foreach ($series as $s) if ($s['n'] > $trendMax) $trendMax = $s['n'];

// ---------------------------------------------------------------- 分布
$iosDist = ov_rows($pdo, "SELECT ios_version AS k, COUNT(DISTINCT udid) AS n
                           FROM user_devices
                           WHERE ios_version IS NOT NULL AND ios_version <> ''
                           GROUP BY ios_version ORDER BY n DESC LIMIT 8");

$modelDist = ov_rows($pdo, "SELECT product_type AS k, COUNT(DISTINCT udid) AS n
                            FROM user_devices
                            WHERE product_type IS NOT NULL AND product_type <> ''
                            GROUP BY product_type ORDER BY n DESC LIMIT 8");

$verDist = ov_rows($pdo, "SELECT client_version AS k, COUNT(*) AS n
                          FROM users
                          WHERE client_version IS NOT NULL AND client_version <> ''
                          GROUP BY client_version ORDER BY n DESC LIMIT 5");

// 界面语言分布（客户端静默上报；表可能还没有数据）
$langDist = ov_rows($pdo, "SELECT ui_lang AS k, COUNT(DISTINCT anon_id) AS n
                            FROM lang_reports
                            GROUP BY ui_lang ORDER BY n DESC LIMIT 5");
$langNames = [
    'zh-CN' => '简体中文', 'zh-HK' => '繁体中文（香港）', 'zh-MO' => '繁体中文（澳门）',
    'zh-TW' => '繁体中文（台湾）', 'en-US' => '英语', 'ja-JP' => '日语', 'ko-KR' => '韩语',
    'es-ES' => '西班牙语', 'fr-FR' => '法语', 'de-DE' => '德语', 'pt-BR' => '葡萄牙语（巴西）',
    'ru-RU' => '俄语', 'it-IT' => '意大利语', 'vi-VN' => '越南语', 'id-ID' => '印尼语',
];

// ---------------------------------------------------------------- 基带对照
// 与 admin/baseband.php、api/baseband.php 读同一份文件；这里只做只读统计，不改数据。
$bbFile = BASEBANDS_FILE;
$bbMap = [];
if (is_file($bbFile)) {
    $dec = json_decode((string)file_get_contents($bbFile), true);
    if (is_array($dec)) {
        foreach ($dec as $k => $v) {
            if (is_string($k) && is_string($v) && $v !== '') $bbMap[$k] = $v;
        }
    }
}
$bbDevices = [];
$bbBuild = 0;
$bbVersion = 0;
$bbDevice = 0;
$bbByVersion = [];
foreach ($bbMap as $k => $v) {
    $seg = explode('|', (string)$k);
    $pt = $seg[0] ?? '';
    $ios = $seg[1] ?? '';
    $build = $seg[2] ?? '';
    $bbDevices[$pt] = true;
    if ($build !== '') {
        $bbBuild++;
    } elseif ($ios !== '') {
        $bbVersion++;
        $bbByVersion[$pt . '|' . $ios][$v] = true;
    } else {
        $bbDevice++;
    }
}
$bbConflict = 0;
foreach ($bbByVersion as $bbs) if (count($bbs) > 1) $bbConflict++;
$bbUpdated = is_file($bbFile) ? date('Y-m-d H:i', (int)filemtime($bbFile)) : '—';
$bbWritable = is_file($bbFile) ? is_writable($bbFile) : (is_dir(dirname($bbFile)) && is_writable(dirname($bbFile)));

// ---------------------------------------------------------------- 最近注册
$recentUsers = ov_rows($pdo, 'SELECT id, username, display_name, status, created_at, last_active
                              FROM users ORDER BY id DESC LIMIT 8');
?>
<!doctype html>
<html lang="zh-CN">
<head>
  <meta charset="utf-8">
  <meta name="viewport" content="width=device-width, initial-scale=1">
  <title>iMag 后台 · 概览</title>
  <link rel="stylesheet" href="style.css">
</head>
<body>
  <header class="topbar">
    <div class="brand">iMag 后台控制台</div>
    <nav class="nav">
      <a href="overview.php" class="active">概览</a>
      <a href="dashboard.php">版本 / 设备</a>
      <a href="baseband.php">基带管理</a>
      <a href="devimages.php">开发者镜像</a>
      <a href="fmi.php">激活锁查询</a>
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

    <!-- ============ 活跃 ============ -->
    <section class="card">
      <h2>用户活跃</h2>
      <p class="muted">
        <?php if ($byDays): ?>
          口径：统计期内有过任意一次接口请求的去重账号。在线＝5 分钟内客户端上报过活跃。
        <?php else: ?>
          活跃明细从今天开始逐日累积，当前数字按客户端上报的最后活跃时间估算，明天起转为精确统计。
        <?php endif; ?>
      </p>
      <div class="stat-grid">
        <div class="stat">
          <div class="stat-k">月活（30 天）</div>
          <div class="stat-v"><?php echo $mau; ?></div>
          <div class="stat-s">占注册 <?php echo ov_pct($mau, $usersTotal); ?></div>
        </div>
        <div class="stat">
          <div class="stat-k">周活（7 天）</div>
          <div class="stat-v"><?php echo $wau; ?></div>
          <div class="stat-s">占月活 <?php echo ov_pct($wau, $mau); ?></div>
        </div>
        <div class="stat">
          <div class="stat-k">今日活跃</div>
          <div class="stat-v"><?php echo $dau; ?></div>
          <div class="stat-s">占周活 <?php echo ov_pct($dau, $wau); ?></div>
        </div>
        <div class="stat">
          <div class="stat-k">当前在线</div>
          <div class="stat-v"><?php echo $online; ?></div>
          <div class="stat-s">5 分钟内有心跳</div>
        </div>
        <div class="stat">
          <div class="stat-k">游客 · 今日</div>
          <div class="stat-v"><?php echo $guestDau; ?></div>
          <div class="stat-s">未登录的设备</div>
        </div>
        <div class="stat">
          <div class="stat-k">游客 · 30 天</div>
          <div class="stat-v"><?php echo $guestMau; ?></div>
          <div class="stat-s">与月活是两套口径</div>
        </div>
        <div class="stat">
          <div class="stat-k">游客 · 累计设备</div>
          <div class="stat-v"><?php echo $guestAll; ?></div>
          <div class="stat-s">随机安装 id 数</div>
        </div>
      </div>
      <p class="muted" style="margin-top:10px">
        游客按安装级随机 id 去重，不含任何硬件信息，卸载重装即换新的。
        同一台机器可能既贡献过游客数、也贡献过登录数，<strong>两组数字不能相加</strong>。
      </p>
    </section>

    <!-- ============ 趋势 ============ -->
    <section class="card">
      <h2>近 14 天<?php echo $byDays ? '活跃用户' : '新增注册'; ?></h2>
      <p class="muted">峰值 <?php echo $trendMax; ?> 人。</p>
      <div class="bars">
        <?php foreach ($series as $s): ?>
          <div class="bar">
            <div class="bar-v"><?php echo $s['n']; ?></div>
            <div class="bar-body">
              <div class="bar-fill" style="height:<?php echo max(2, (int)round($s['n'] * 100 / $trendMax)); ?>%"></div>
            </div>
            <div class="bar-l"><?php echo htmlspecialchars(date('m-d', strtotime($s['day']))); ?></div>
          </div>
        <?php endforeach; ?>
      </div>
    </section>

    <!-- ============ 规模 ============ -->
    <section class="card">
      <h2>规模与设备</h2>
      <div class="stat-grid">
        <div class="stat">
          <div class="stat-k">注册账号</div>
          <div class="stat-v"><?php echo $usersTotal; ?></div>
          <div class="stat-s">今日 +<?php echo $usersToday; ?> · 本月 +<?php echo $usersMonth; ?></div>
        </div>
        <div class="stat">
          <div class="stat-k">连接过的设备</div>
          <div class="stat-v"><?php echo $devTotal; ?></div>
          <div class="stat-s">今日活跃 <?php echo $devToday; ?> 台 · 新增 <?php echo $devNew; ?> 台</div>
        </div>
        <div class="stat">
          <div class="stat-k">开发者权限</div>
          <div class="stat-v"><?php echo $developers; ?></div>
          <div class="stat-s">可打开开发人员模式</div>
        </div>
        <div class="stat">
          <div class="stat-k">封禁账号</div>
          <div class="stat-v"><?php echo $banned; ?></div>
          <div class="stat-s">占注册 <?php echo ov_pct($banned, $usersTotal); ?></div>
        </div>
      </div>
    </section>

    <!-- ============ 基带对照 ============ -->
    <section class="card">
      <h2>基带对照 <span class="badge"><?php echo count($bbMap); ?> 条</span></h2>
      <p class="muted">
        客户端「基带检查」的数据来源。发布后客户端下次检查即生效。
        <?php if (!$bbWritable): ?><span class="danger">当前文件不可写：请在「基带管理」页发布一次以查看诊断。</span><?php endif; ?>
      </p>
      <div class="stat-grid">
        <div class="stat">
          <div class="stat-k">覆盖机型</div>
          <div class="stat-v"><?php echo count($bbDevices); ?></div>
          <div class="stat-s">构建级 <?php echo $bbBuild; ?> · 版本级 <?php echo $bbVersion; ?> · 机型级 <?php echo $bbDevice; ?></div>
        </div>
        <div class="stat">
          <div class="stat-k">同版本多基带</div>
          <div class="stat-v"<?php echo $bbConflict ? ' style="color:var(--danger)"' : ''; ?>><?php echo $bbConflict; ?></div>
          <div class="stat-s">未填构建号时会无法判定</div>
        </div>
        <div class="stat">
          <div class="stat-k">最近更新</div>
          <div class="stat-v" style="font-size:16px"><?php echo htmlspecialchars($bbUpdated); ?></div>
          <div class="stat-s">文件修改时间</div>
        </div>
      </div>
      <div class="form-actions" style="margin-top:14px">
        <a class="btn small" href="baseband.php">前往维护</a>
      </div>
    </section>

    <!-- ============ 分布 ============ -->
    <section class="card">
      <h2>设备与客户端分布</h2>
      <p class="muted">按最近一次上报的信息统计，同一台设备只算一次。</p>
      <div class="split">
        <div>
          <h3>iOS 版本</h3>
          <table>
            <thead><tr><th>版本</th><th>设备数</th></tr></thead>
            <tbody>
              <?php foreach ($iosDist as $r): ?>
                <tr><td><?php echo htmlspecialchars((string)$r['k']); ?></td><td><?php echo (int)$r['n']; ?></td></tr>
              <?php endforeach; ?>
              <?php if (empty($iosDist)): ?><tr><td colspan="2" class="muted">暂无数据</td></tr><?php endif; ?>
            </tbody>
          </table>
        </div>
        <div>
          <h3>机型</h3>
          <table>
            <thead><tr><th>ProductType</th><th>设备数</th></tr></thead>
            <tbody>
              <?php foreach ($modelDist as $r): ?>
                <tr><td><?php echo htmlspecialchars((string)$r['k']); ?></td><td><?php echo (int)$r['n']; ?></td></tr>
              <?php endforeach; ?>
              <?php if (empty($modelDist)): ?><tr><td colspan="2" class="muted">暂无数据</td></tr><?php endif; ?>
            </tbody>
          </table>
        </div>
      </div>

      <h3>客户端版本</h3>
      <table>
        <thead><tr><th>版本</th><th>账号数</th></tr></thead>
        <tbody>
          <?php foreach ($verDist as $r): ?>
            <tr><td><?php echo htmlspecialchars((string)$r['k']); ?></td><td><?php echo (int)$r['n']; ?></td></tr>
          <?php endforeach; ?>
          <?php if (empty($verDist)): ?><tr><td colspan="2" class="muted">暂无数据</td></tr><?php endif; ?>
        </tbody>
      </table>

      <h3>界面语言 <a class="btn-sm" href="langs.php">查看全部</a></h3>
      <table>
        <thead><tr><th>语言</th><th>安装数</th></tr></thead>
        <tbody>
          <?php foreach ($langDist as $r): ?>
            <tr>
              <td><?php echo htmlspecialchars(($langNames[(string)$r['k']] ?? (string)$r['k']) . '（' . $r['k'] . '）'); ?></td>
              <td><?php echo (int)$r['n']; ?></td>
            </tr>
          <?php endforeach; ?>
          <?php if (empty($langDist)): ?><tr><td colspan="2" class="muted">暂无数据（客户端升级后开始上报）</td></tr><?php endif; ?>
        </tbody>
      </table>
    </section>

    <!-- ============ 待处理 ============ -->
    <section class="card">
      <h2>待处理</h2>
      <p class="muted">数字不为 0 时点进去处理。</p>
      <div class="stat-grid">
        <a class="stat stat-link" href="appeals.php">
          <div class="stat-k">封禁申诉</div>
          <div class="stat-v"><?php echo $pendAppeal; ?></div>
          <div class="stat-s">等待处理</div>
        </a>
        <a class="stat stat-link" href="users.php">
          <div class="stat-k">密码重置申请</div>
          <div class="stat-v"><?php echo $pendReset; ?></div>
          <div class="stat-s">等待处理</div>
        </a>
        <a class="stat stat-link" href="crashes.php">
          <div class="stat-k">今日崩溃</div>
          <div class="stat-v"><?php echo $crashToday; ?></div>
          <div class="stat-s">客户端上报</div>
        </a>
        <a class="stat stat-link" href="fmi.php">
          <div class="stat-k">今日激活锁查询</div>
          <div class="stat-v"><?php echo $fmiToday; ?></div>
          <div class="stat-s">真实下单 <?php echo $fmiReal; ?> 次</div>
        </a>
      </div>
    </section>

    <!-- ============ 最近注册 ============ -->
    <section class="card">
      <h2>最近注册</h2>
      <table>
        <thead><tr><th>账号</th><th>显示名</th><th>状态</th><th>注册时间</th><th>最后活跃</th></tr></thead>
        <tbody>
          <?php foreach ($recentUsers as $u): ?>
            <tr>
              <td><?php echo htmlspecialchars((string)$u['username']); ?></td>
              <td><?php echo htmlspecialchars((string)($u['display_name'] !== '' ? $u['display_name'] : '—')); ?></td>
              <td><?php echo (int)$u['status'] === 1 ? '正常' : '<span class="danger">已封禁</span>'; ?></td>
              <td><?php echo htmlspecialchars((string)$u['created_at']); ?></td>
              <td><?php echo htmlspecialchars((string)($u['last_active'] ?: '—')); ?></td>
            </tr>
          <?php endforeach; ?>
          <?php if (empty($recentUsers)): ?><tr><td colspan="5" class="muted">暂无账号</td></tr><?php endif; ?>
        </tbody>
      </table>
    </section>

  </main>
</body>
</html>
