<?php
/**
 * 后台 · iBoot 对照表（只读）。
 *
 * 数据来自客户端正常模式连接时的上报（api/iboot.php）。这里只做查看与核对：
 * 哪台机型在哪个 iOS 版本上的 iBoot 是多少、有多少台设备报过。
 * 恢复模式反查时就是用这张表给出版本或版本区间。
 */
if (session_status() === PHP_SESSION_NONE) session_start();
require_once __DIR__ . '/../lib/db.php';
require_once __DIR__ . '/../lib/auth.php';
auth_require_login();

$kw = $_GET['q'] ?? '';
$kw = is_string($kw) ? trim($kw) : '';

$rows = [];
$total = ['n' => 0, 'iboots' => 0, 'ios' => 0];
try {
    $where = '';
    $args = [];
    if ($kw !== '') {
        $where = ' WHERE iboot LIKE ? OR product_type LIKE ? OR ios_version LIKE ? ';
        $like = '%' . $kw . '%';
        $args = [$like, $like, $like];
    }

    $stmt = $pdo->prepare(
        'SELECT iboot, product_type, ios_version, build_version, hits, last_seen
         FROM iboot_map' . $where . '
         ORDER BY last_seen DESC, iboot, ios_version LIMIT 300'
    );
    $stmt->execute($args);
    $rows = $stmt->fetchAll();

    $t = $pdo->query(
        'SELECT COUNT(*) AS n, COUNT(DISTINCT iboot) AS iboots, COUNT(DISTINCT ios_version) AS ios
         FROM iboot_map'
    )->fetch();
    if ($t) $total = $t;
} catch (Throwable $e) {
    // 表还没建：保持空列表即可
}
?>
<!doctype html>
<html lang="zh-CN">
<head>
  <meta charset="utf-8">
  <meta name="viewport" content="width=device-width, initial-scale=1">
  <title>iMag 后台 · iBoot 对照</title>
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
<a href="iboot.php" class="active">iBoot 对照</a>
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
    <section class="card">
      <h2>iBoot 对照表 <span class="badge"><?php echo (int)$total['n']; ?> 条</span></h2>
      <p class="muted">
        客户端正常模式连上设备时上报，用于恢复 / DFU 模式下按 SRTG 反查 iOS 版本：
        只命中一个版本显示确切版本，命中多个显示区间（如 10.2.2-10.3.3）。
        共 <?php echo (int)$total['iboots']; ?> 个 iBoot、<?php echo (int)$total['ios']; ?> 个 iOS 版本。
      </p>

      <form method="get" class="quick-add">
        <input name="q" value="<?php echo htmlspecialchars($kw); ?>" placeholder="搜索 iBoot / 机型 / iOS 版本">
        <button type="submit" class="btn">搜索</button>
      </form>

      <table>
        <thead>
          <tr><th>iBoot 版本</th><th>机型</th><th>iOS</th><th>Build</th><th>上报次数</th><th>最近上报</th></tr>
        </thead>
        <tbody>
          <?php foreach ($rows as $r): ?>
          <tr>
            <td><?php echo htmlspecialchars((string)$r['iboot']); ?></td>
            <td><?php echo htmlspecialchars((string)($r['product_type'] !== '' ? $r['product_type'] : '（未上报）')); ?></td>
            <td><?php echo htmlspecialchars((string)$r['ios_version']); ?></td>
            <td><?php echo htmlspecialchars((string)$r['build_version']); ?></td>
            <td><?php echo (int)$r['hits']; ?></td>
            <td><?php echo htmlspecialchars((string)$r['last_seen']); ?></td>
          </tr>
          <?php endforeach; ?>
          <?php if (empty($rows)): ?>
            <tr><td colspan="6" class="muted">暂无数据。客户端以正常模式连接设备后会自动上报。</td></tr>
          <?php endif; ?>
        </tbody>
      </table>
      <p class="muted">最多显示最近 300 条；同一 iBoot + 机型 + iOS 只占一行，上报次数累加。</p>
    </section>
  </main>
</body>
</html>
