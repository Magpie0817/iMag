<?php
/**
 * 后台 · 语言调查
 *
 * 数据来自客户端启动 / 切换语言时的静默上报（api/langreport.php）。
 * 口径：同一安装（匿名 id）+ 同一「系统语言 × 界面语言 × 版本」组合每天一条，
 * 这里按组合的最新状态统计（同一台机器反复切语言，旧组合仍保留，可看出切换轨迹）。
 */
if (session_status() === PHP_SESSION_NONE) session_start();
require_once __DIR__ . '/../lib/db.php';
require_once __DIR__ . '/../lib/auth.php';
auth_require_login();

function lg_num(PDO $pdo, string $sql, array $args = []): int
{
    try {
        $st = $pdo->prepare($sql);
        $st->execute($args);
        return (int)$st->fetchColumn();
    } catch (Throwable $e) {
        return 0;
    }
}

function lg_rows(PDO $pdo, string $sql, array $args = []): array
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
        'CREATE TABLE IF NOT EXISTS lang_reports (
            id          INT AUTO_INCREMENT PRIMARY KEY,
            anon_id     VARCHAR(64)  NOT NULL DEFAULT "",
            user_id     INT          NULL,
            sys_lang    VARCHAR(32)  NOT NULL DEFAULT "",
            ui_lang     VARCHAR(32)  NOT NULL DEFAULT "",
            app_version VARCHAR(64)  NOT NULL DEFAULT "",
            os          VARCHAR(64)  NOT NULL DEFAULT "",
            created_at  TIMESTAMP DEFAULT CURRENT_TIMESTAMP,
            UNIQUE KEY uq_report (anon_id, sys_lang, ui_lang, app_version),
            KEY idx_day (created_at)
        ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4'
    );
} catch (Throwable $e) {
}

$installs = lg_num($pdo, 'SELECT COUNT(DISTINCT anon_id) FROM lang_reports');
$today    = lg_num($pdo, 'SELECT COUNT(DISTINCT anon_id) FROM lang_reports WHERE created_at >= CURDATE()');

// 各语言上报总量（按组合条目数）
$uiDist = lg_rows($pdo, 'SELECT ui_lang AS k, COUNT(*) AS n FROM lang_reports GROUP BY ui_lang ORDER BY n DESC LIMIT 20');
$sysDist = lg_rows($pdo, 'SELECT sys_lang AS k, COUNT(*) AS n FROM lang_reports GROUP BY sys_lang ORDER BY n DESC LIMIT 20');
$verDist = lg_rows($pdo, 'SELECT app_version AS k, COUNT(DISTINCT anon_id) AS n FROM lang_reports GROUP BY app_version ORDER BY n DESC LIMIT 8');

// 中文系统 + 界面语言矩阵：看有多少中文用户主动切到了别的界面语言
$matrix = lg_rows($pdo, 'SELECT sys_lang, ui_lang, COUNT(DISTINCT anon_id) AS n
                          FROM lang_reports GROUP BY sys_lang, ui_lang ORDER BY n DESC LIMIT 30');

// 近 14 天趋势（按新安装去重：该 anon 首次上报日期）
$days = 14;
$trend = [];
$rows = lg_rows($pdo, 'SELECT DATE(created_at) AS day, COUNT(DISTINCT anon_id) AS n
                        FROM lang_reports
                        WHERE created_at >= CURDATE() - INTERVAL ' . ($days - 1) . ' DAY
                        GROUP BY DATE(created_at)');
foreach ($rows as $r) $trend[(string)$r['day']] = (int)$r['n'];
$series = [];
for ($i = $days - 1; $i >= 0; $i--) {
    $d = date('Y-m-d', strtotime('-' . $i . ' day'));
    $series[] = ['day' => $d, 'n' => $trend[$d] ?? 0];
}
$trendMax = 1;
foreach ($series as $s) if ($s['n'] > $trendMax) $trendMax = $s['n'];

$langNames = [
    'zh-CN' => '简体中文', 'zh-HK' => '繁体中文（香港）', 'zh-MO' => '繁体中文（澳门）',
    'zh-TW' => '繁体中文（台湾）', 'en-US' => '英语', 'ja-JP' => '日语', 'ko-KR' => '韩语',
    'es-ES' => '西班牙语', 'fr-FR' => '法语', 'de-DE' => '德语', 'pt-BR' => '葡萄牙语（巴西）',
    'ru-RU' => '俄语', 'it-IT' => '意大利语', 'vi-VN' => '越南语', 'id-ID' => '印尼语',
    'th-TH' => '泰语', 'tr-TR' => '土耳其语', 'nl-NL' => '荷兰语', 'pl-PL' => '波兰语',
    'uk-UA' => '乌克兰语', 'sv-SE' => '瑞典语',
];
function lg_name(string $code): string
{
    global $langNames;
    return $langNames[$code] ?? $code;
}
?>
<!doctype html>
<html lang="zh-CN">
<head>
  <meta charset="utf-8">
  <meta name="viewport" content="width=device-width, initial-scale=1">
  <title>iMag 后台 · 语言调查</title>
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
      <a href="langs.php" class="active">语言调查</a>
      <a href="stats.php">数据看板</a>
      <a href="announcements.php">公告</a>
      <a href="feedback.php">反馈工单</a>
    </nav>
    <a class="btn-ghost" href="logout.php">退出登录</a>
  </header>

  <main class="wrap">

    <section class="card">
      <h2>语言覆盖</h2>
      <p class="muted">客户端启动或切换界面语言时静默上报（隐私政策同意后）。安装数按匿名 id 去重。</p>
      <div class="stat-grid">
        <div class="stat">
          <div class="stat-k">上报过的安装</div>
          <div class="stat-v"><?php echo $installs; ?></div>
          <div class="stat-s">今日 <?php echo $today; ?> 台</div>
        </div>
        <div class="stat">
          <div class="stat-k">界面语言种类</div>
          <div class="stat-v"><?php echo count($uiDist); ?></div>
          <div class="stat-s">已被用户主动选择</div>
        </div>
        <div class="stat">
          <div class="stat-k">系统语言种类</div>
          <div class="stat-v"><?php echo count($sysDist); ?></div>
          <div class="stat-s">用户的 Windows 语言</div>
        </div>
      </div>
    </section>

    <section class="card">
      <h2>近 <?php echo $days; ?> 天上报安装数</h2>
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

    <section class="card">
      <h2>界面语言分布</h2>
      <p class="muted">用户最终选择的界面语言（含切换后的结果），决定翻译优先级。</p>
      <table>
        <thead><tr><th>语言</th><th>上报条数</th></tr></thead>
        <tbody>
          <?php foreach ($uiDist as $r): ?>
            <tr>
              <td><?php echo htmlspecialchars(lg_name((string)$r['k']) . '（' . $r['k'] . '）'); ?></td>
              <td><?php echo (int)$r['n']; ?></td>
            </tr>
          <?php endforeach; ?>
          <?php if (empty($uiDist)): ?><tr><td colspan="2" class="muted">暂无数据</td></tr><?php endif; ?>
        </tbody>
      </table>
    </section>

    <section class="card">
      <h2>系统语言 × 界面语言</h2>
      <p class="muted">系统语言是中文、界面切成别的语言 = 主动换语言的人；反过来 = 非中文用户用了中文界面。</p>
      <table>
        <thead><tr><th>系统语言</th><th>界面语言</th><th>安装数</th></tr></thead>
        <tbody>
          <?php foreach ($matrix as $r): ?>
            <tr>
              <td><?php echo htmlspecialchars(lg_name((string)$r['sys_lang'])); ?></td>
              <td><?php echo htmlspecialchars(lg_name((string)$r['ui_lang'])); ?></td>
              <td><?php echo (int)$r['n']; ?></td>
            </tr>
          <?php endforeach; ?>
          <?php if (empty($matrix)): ?><tr><td colspan="3" class="muted">暂无数据</td></tr><?php endif; ?>
        </tbody>
      </table>
    </section>

    <section class="card">
      <h2>客户端版本分布</h2>
      <table>
        <thead><tr><th>版本</th><th>安装数</th></tr></thead>
        <tbody>
          <?php foreach ($verDist as $r): ?>
            <tr><td><?php echo htmlspecialchars((string)$r['k']); ?></td><td><?php echo (int)$r['n']; ?></td></tr>
          <?php endforeach; ?>
          <?php if (empty($verDist)): ?><tr><td colspan="2" class="muted">暂无数据</td></tr><?php endif; ?>
        </tbody>
      </table>
    </section>

  </main>
</body>
</html>
