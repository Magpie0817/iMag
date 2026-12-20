<?php
/**
 * 封禁申诉：被封禁账号在客户端「已封禁」页提交，管理员在这里查看 / 标记已处理。
 * 表由 api/api_ensure_schema 自动创建，这里再兜一次，兼容只跑了后台的旧库。
 */
if (session_status() === PHP_SESSION_NONE) session_start();
require_once __DIR__ . '/../lib/db.php';
require_once __DIR__ . '/../lib/auth.php';
auth_require_login();

$pdo->exec(
    'CREATE TABLE IF NOT EXISTS account_appeals (
        id         INT AUTO_INCREMENT PRIMARY KEY,
        user_id    INT NOT NULL,
        username   VARCHAR(32)  NOT NULL,
        reason     VARCHAR(600) NOT NULL DEFAULT \'\',
        status     TINYINT      NOT NULL DEFAULT 0,
        created_at TIMESTAMP    DEFAULT CURRENT_TIMESTAMP,
        handled_at DATETIME     NULL,
        KEY idx_status (status),
        KEY idx_user (user_id)
    ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4'
);

$msg = '';
if ($_SERVER['REQUEST_METHOD'] === 'POST') {
    $id = (int)($_POST['id'] ?? 0);
    $do = (string)($_POST['do'] ?? '');
    if ($id > 0 && $do === 'resolve') {
        $pdo->prepare('UPDATE account_appeals SET status = 1, handled_at = NOW() WHERE id = ?')->execute([$id]);
        $msg = '已标记为处理完毕。';
    }
    if ($id > 0 && $do === 'reopen') {
        $pdo->prepare('UPDATE account_appeals SET status = 0, handled_at = NULL WHERE id = ?')->execute([$id]);
        $msg = '已重新置为待处理。';
    }
}

$rows = $pdo->query(
    'SELECT a.*, u.status AS user_status
     FROM account_appeals a LEFT JOIN users u ON u.id = a.user_id
     ORDER BY a.status ASC, a.id DESC LIMIT 200'
)->fetchAll();

$pending = 0;
foreach ($rows as $r) if ((int)$r['status'] === 0) $pending++;
?>
<!doctype html>
<html lang="zh-CN">
<head>
  <meta charset="utf-8">
  <meta name="viewport" content="width=device-width, initial-scale=1">
  <title>iMag 后台 · 封禁申诉</title>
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
      <a href="appeals.php" class="active">封禁申诉</a>
      <a href="langs.php">语言调查</a>
      <a href="stats.php">数据看板</a>
      <a href="announcements.php">公告</a>
      <a href="feedback.php">反馈工单</a>
    </nav>
    <a class="btn-ghost" href="logout.php">退出登录</a>
  </header>

  <main class="wrap">
    <h2>封禁申诉 <span class="badge">待处理 <?php echo $pending; ?> 条</span></h2>
    <p class="muted">被封禁账号在客户端点「向管理员申诉」后，说明会记录在这里。处理完请到「账号管理」里启用账号，客户端点「重新检查状态」即可恢复。</p>

    <?php if ($msg): ?><div class="alert ok"><?php echo htmlspecialchars($msg); ?></div><?php endif; ?>

    <table>
      <thead><tr><th>#</th><th>账号</th><th>申诉说明</th><th>提交时间</th><th>当前状态</th><th>操作</th></tr></thead>
      <tbody>
        <?php if (!$rows): ?>
          <tr><td colspan="6" class="muted">暂无申诉记录。</td></tr>
        <?php endif; ?>
        <?php foreach ($rows as $r): ?>
          <tr>
            <td><?php echo (int)$r['id']; ?></td>
            <td><?php echo htmlspecialchars($r['username']); ?>
              <span class="muted">(<?php echo ((int)$r['user_status'] === 1) ? '已启用' : '已封禁'; ?>)</span>
            </td>
            <td><?php echo nl2br(htmlspecialchars($r['reason'])); ?></td>
            <td><?php echo htmlspecialchars($r['created_at']); ?></td>
            <td><?php echo ((int)$r['status'] === 0) ? '待处理' : '已处理'; ?></td>
            <td>
              <form method="post" style="display:inline">
                <input type="hidden" name="id" value="<?php echo (int)$r['id']; ?>">
                <?php if ((int)$r['status'] === 0): ?>
                  <input type="hidden" name="do" value="resolve">
                  <button type="submit" class="btn">标记已处理</button>
                <?php else: ?>
                  <input type="hidden" name="do" value="reopen">
                  <button type="submit" class="btn-ghost">重新打开</button>
                <?php endif; ?>
              </form>
              <a class="btn-ghost" href="users.php?q=<?php echo urlencode($r['username']); ?>">查看账号</a>
            </td>
          </tr>
        <?php endforeach; ?>
      </tbody>
    </table>
  </main>
</body>
</html>
