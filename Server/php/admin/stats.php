<?php
/**
 * 后台 · 数据看板
 *
 * 三块内容：
 *  1. 验机趋势：每日验机次数 / 新增设备 / 累计设备（inspections + inspections_history）
 *  2. 换件分析：同一台设备多次验机时字段值变化的 TOP（inspections_history 对比）
 *  3. 工具使用：各工具打开次数 TOP 与近 14 天趋势（tool_events）
 *
 * 全部查询包 try/catch，表不存在时页面只是少一块。
 */
if (session_status() === PHP_SESSION_NONE) session_start();
require_once __DIR__ . '/../lib/db.php';
require_once __DIR__ . '/../lib/auth.php';
auth_require_login();

function st_num(PDO $pdo, string $sql, array $args = []): int
{
    try {
        $st = $pdo->prepare($sql);
        $st->execute($args);
        return (int)$st->fetchColumn();
    } catch (Throwable $e) {
        return 0;
    }
}

function st_rows(PDO $pdo, string $sql, array $args = []): array
{
    try {
        $st = $pdo->prepare($sql);
        $st->execute($args);
        return $st->fetchAll();
    } catch (Throwable $e) {
        return [];
    }
}

// 自动建表（兼容旧库）
try {
    $pdo->exec(
        'CREATE TABLE IF NOT EXISTS inspections_history (
            id          INT AUTO_INCREMENT PRIMARY KEY,
            ecid        VARCHAR(64) NOT NULL,
            data        JSON        NOT NULL,
            recorded_at TIMESTAMP DEFAULT CURRENT_TIMESTAMP,
            KEY idx_ecid (ecid),
            KEY idx_day (recorded_at)
        ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4'
    );
    $pdo->exec(
        'CREATE TABLE IF NOT EXISTS tool_events (
            id         INT AUTO_INCREMENT PRIMARY KEY,
            anon_id    VARCHAR(64) NOT NULL DEFAULT "",
            tool       VARCHAR(64) NOT NULL DEFAULT "",
            created_at TIMESTAMP DEFAULT CURRENT_TIMESTAMP,
            KEY idx_tool (tool),
            KEY idx_day (created_at)
        ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4'
    );
} catch (Throwable $e) {
}

// ---------------------------------------------------------------- 验机
$inspTotal = st_num($pdo, 'SELECT COUNT(*) FROM inspections');
$inspToday = st_num($pdo, 'SELECT COUNT(*) FROM inspections WHERE received_at >= CURDATE()');
$inspWeek  = st_num($pdo, 'SELECT COUNT(*) FROM inspections WHERE received_at >= CURDATE() - INTERVAL 6 DAY');
$inspHist  = st_num($pdo, 'SELECT COUNT(*) FROM inspections_history');

$days = 14;
$trend = [];
$rows = st_rows($pdo, 'SELECT DATE(received_at) AS day, COUNT(*) AS n
                        FROM inspections
                        WHERE received_at >= CURDATE() - INTERVAL ' . ($days - 1) . ' DAY
                        GROUP BY DATE(received_at)');
foreach ($rows as $r) $trend[(string)$r['day']] = (int)$r['n'];
$series = [];
for ($i = $days - 1; $i >= 0; $i--) {
    $d = date('Y-m-d', strtotime('-' . $i . ' day'));
    $series[] = ['day' => $d, 'n' => $trend[$d] ?? 0];
}
$trendMax = 1;
foreach ($series as $s) if ($s['n'] > $trendMax) $trendMax = $s['n'];

// ---------------------------------------------------------------- 换件分析
// 每台验过 >=2 次的设备，逐条对比最新快照与最早快照的字段值，统计变化过的字段次数。
$fieldStats = [];
$devicesChanged = 0;
$multiDevices = st_num($pdo, 'SELECT COUNT(*) FROM (
                                SELECT ecid FROM inspections_history GROUP BY ecid
                              ) t');
try {
    $ecids = st_rows($pdo, 'SELECT ecid FROM inspections_history GROUP BY ecid LIMIT 2000');
    foreach ($ecids as $e) {
        $ecid = (string)$e['ecid'];
        $h = st_rows($pdo, 'SELECT data FROM inspections_history WHERE ecid = ?
                            ORDER BY id DESC LIMIT 1', [$ecid]);
        $cur = st_rows($pdo, 'SELECT data FROM inspections WHERE ecid = ?', [$ecid]);
        if (!$h || !$cur) continue;
        $old = json_decode((string)$h[0]['data'], true);
        $new = json_decode((string)$cur[0]['data'], true);
        if (!is_array($old) || !is_array($new)) continue;
        $changed = false;
        foreach ($new as $k => $v) {
            $ov = $old[$k] ?? null;
            if ($ov !== $v && !(($ov === null || $ov === '') && ($v === null || $v === ''))) {
                $fieldStats[$k] = ($fieldStats[$k] ?? 0) + 1;
                $changed = true;
            }
        }
        if ($changed) $devicesChanged++;
    }
    arsort($fieldStats);
    $fieldStats = array_slice($fieldStats, 0, 15, true);
} catch (Throwable $e) {
    $fieldStats = [];
}

// 中文协议名映射（客户端上传的字段 key）
$fieldNames = [
    'MarketingName' => '设备型号', 'DeviceColor' => '设备颜色', 'TotalBytes' => '硬盘容量',
    'ModelNumber' => '销售型号', 'Region' => '销售地区', 'DeviceModelNumber' => '监管型号',
    'BluetoothAddress' => '蓝牙地址', 'Imei' => '蜂窝地址', 'WiFiAddress' => 'Wi-Fi 地址',
    'SerialNumber' => '整机序列号', 'BatterySerial' => '电池序列号',
];

// ---------------------------------------------------------------- 工具使用
$toolDist = st_rows($pdo, 'SELECT tool AS k, COUNT(*) AS n FROM tool_events GROUP BY tool ORDER BY n DESC LIMIT 20');
$toolTotal = st_num($pdo, 'SELECT COUNT(*) FROM tool_events');

$ttrend = [];
$trows = st_rows($pdo, 'SELECT DATE(created_at) AS day, COUNT(*) AS n
                         FROM tool_events
                         WHERE created_at >= CURDATE() - INTERVAL ' . ($days - 1) . ' DAY
                         GROUP BY DATE(created_at)');
foreach ($trows as $r) $ttrend[(string)$r['day']] = (int)$r['n'];
$tseries = [];
for ($i = $days - 1; $i >= 0; $i--) {
    $d = date('Y-m-d', strtotime('-' . $i . ' day'));
    $tseries[] = ['day' => $d, 'n' => $ttrend[$d] ?? 0];
}
$trendMax2 = 1;
foreach ($tseries as $s) if ($s['n'] > $trendMax2) $trendMax2 = $s['n'];

function st_bar(array $series, int $max): void
{
    foreach ($series as $s) {
        $h = max(2, (int)round($s['n'] * 100 / $max));
        echo '<div class="bar"><div class="bar-v">' . $s['n'] . '</div>'
           . '<div class="bar-body"><div class="bar-fill" style="height:' . $h . '%"></div></div>'
           . '<div class="bar-l">' . htmlspecialchars(date('m-d', strtotime($s['day']))) . '</div></div>';
    }
}
?>
<!doctype html>
<html lang="zh-CN">
<head>
  <meta charset="utf-8">
  <meta name="viewport" content="width=device-width, initial-scale=1">
  <title>iMag 后台 · 数据看板</title>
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
      <a href="fmi.php">激活锁查询</a>
<a href="iboot.php">iBoot 对照</a>
      <a href="plugins.php">插件审核</a>
      <a href="file_update.php">后端更新</a>
      <a href="crashes.php">崩溃日志</a>
      <a href="users.php">账号管理</a>
      <a href="appeals.php">封禁申诉</a>
      <a href="langs.php">语言调查</a>
      <a href="stats.php" class="active">数据看板</a>
      <a href="announcements.php">公告</a>
      <a href="feedback.php">反馈工单</a>
    </nav>
    <a class="btn-ghost" href="logout.php">退出登录</a>
  </header>

  <main class="wrap">

    <section class="card">
      <h2>验机</h2>
      <div class="stat-grid">
        <div class="stat">
          <div class="stat-k">累计验机设备</div>
          <div class="stat-v"><?php echo $inspTotal; ?></div>
          <div class="stat-s">按 ECID 一台一条</div>
        </div>
        <div class="stat">
          <div class="stat-k">今日验机</div>
          <div class="stat-v"><?php echo $inspToday; ?></div>
          <div class="stat-s">近 7 天 <?php echo $inspWeek; ?> 次</div>
        </div>
        <div class="stat">
          <div class="stat-k">历史快照</div>
          <div class="stat-v"><?php echo $inspHist; ?></div>
          <div class="stat-s">换件分析数据源</div>
        </div>
      </div>
    </section>

    <section class="card">
      <h2>近 <?php echo $days; ?> 天验机次数</h2>
      <div class="bars"><?php st_bar($series, $trendMax); ?></div>
    </section>

    <section class="card">
      <h2>换件分析</h2>
      <p class="muted">
        同一台设备多次验机时，最新快照与最早快照的字段对比（历史表上线后开始累积）。
        变化过字段的设备 <?php echo $devicesChanged; ?> 台 / 参与分析的设备 <?php echo $multiDevices; ?> 台。
      </p>
      <table>
        <thead><tr><th>字段</th><th>含义</th><th>变化次数</th></tr></thead>
        <tbody>
          <?php foreach ($fieldStats as $k => $n): ?>
            <tr>
              <td><?php echo htmlspecialchars((string)$k); ?></td>
              <td class="muted"><?php echo htmlspecialchars($fieldNames[$k] ?? ''); ?></td>
              <td><?php echo (int)$n; ?></td>
            </tr>
          <?php endforeach; ?>
          <?php if (empty($fieldStats)): ?>
            <tr><td colspan="3" class="muted">暂无数据（需要同一台设备验机两次以上才会出现）</td></tr>
          <?php endif; ?>
        </tbody>
      </table>
    </section>

    <section class="card">
      <h2>工具使用</h2>
      <p class="muted">累计 <?php echo $toolTotal; ?> 次打开。</p>
      <div class="split">
        <div>
          <h3>工具排行</h3>
          <table>
            <thead><tr><th>工具</th><th>次数</th></tr></thead>
            <tbody>
              <?php foreach ($toolDist as $r): ?>
                <tr><td><?php echo htmlspecialchars((string)$r['k']); ?></td><td><?php echo (int)$r['n']; ?></td></tr>
              <?php endforeach; ?>
              <?php if (empty($toolDist)): ?><tr><td colspan="2" class="muted">暂无数据</td></tr><?php endif; ?>
            </tbody>
          </table>
        </div>
        <div>
          <h3>近 <?php echo $days; ?> 天趋势</h3>
          <div class="bars"><?php st_bar($tseries, $trendMax2); ?></div>
        </div>
      </div>
    </section>

  </main>
</body>
</html>
