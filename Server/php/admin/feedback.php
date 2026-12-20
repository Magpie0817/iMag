<?php
/**
 * 后台 · 反馈工单
 *
 * 客户端「帮助与反馈」提交的工单：状态流转（待处理 → 处理中 → 已解决）+ 回复。
 * 回复会出现在客户端该页面的工单历史里。
 */
if (session_status() === PHP_SESSION_NONE) session_start();
require_once __DIR__ . '/../lib/db.php';
require_once __DIR__ . '/../lib/auth.php';
require_once __DIR__ . '/../lib/api.php';
auth_require_login();

try {
    $pdo->exec(
        'CREATE TABLE IF NOT EXISTS feedback_tickets (
            id         INT AUTO_INCREMENT PRIMARY KEY,
            anon_id    VARCHAR(64)  NOT NULL DEFAULT "",
            user_id    INT          NULL,
            category   VARCHAR(16)  NOT NULL DEFAULT "other",
            contact    VARCHAR(200) NOT NULL DEFAULT "",
            content    TEXT,
            status     TINYINT      NOT NULL DEFAULT 0,
            reply      TEXT         NULL,
            created_at TIMESTAMP DEFAULT CURRENT_TIMESTAMP,
            KEY idx_status (status),
            KEY idx_anon (anon_id)
        ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4'
    );
} catch (Throwable $e) {
}

$notice = '';

if ($_SERVER['REQUEST_METHOD'] === 'POST') {
    $act = (string)($_POST['action'] ?? '');
    $id  = (int)($_POST['id'] ?? 0);
    if ($act === 'status' && $id > 0) {
        $status = (int)($_POST['status'] ?? 0);
        if (!in_array($status, [0, 1, 2], true)) $status = 0;
        $st = $pdo->prepare('UPDATE feedback_tickets SET status = ? WHERE id = ?');
        $st->execute([$status, $id]);
        $notice = '已更新工单 #' . $id . ' 状态。';
    } elseif ($act === 'reply' && $id > 0) {
        $reply = api_normalize_newlines(api_cut_text(trim((string)($_POST['reply'] ?? '')), 4000));
        $st = $pdo->prepare('UPDATE feedback_tickets SET reply = ?, status = 2 WHERE id = ?');
        $st->execute([$reply, $id]);
        $notice = '已回复工单 #' . $id . '（状态 → 已解决）。';
    } elseif ($act === 'delete' && $id > 0) {
        $st = $pdo->prepare('DELETE FROM feedback_tickets WHERE id = ?');
        $st->execute([$id]);
        $notice = '已删除工单 #' . $id . '。';
    }
}

$statusFilter = (int)($_GET['status'] ?? -1);
if (!in_array($statusFilter, [-1, 0, 1, 2], true)) $statusFilter = -1;

$cond = $statusFilter >= 0 ? ' WHERE status = ' . $statusFilter : '';
$rows = $pdo->query('SELECT * FROM feedback_tickets' . $cond . ' ORDER BY id DESC LIMIT 200')->fetchAll();

$catNames = ['bug' => '问题反馈', 'suggest' => '功能建议', 'other' => '其它'];
$statusNames = [0 => '待处理', 1 => '处理中', 2 => '已解决'];

function fb_stat(PDO $pdo, int $status): int
{
    try {
        $st = $pdo->prepare('SELECT COUNT(*) FROM feedback_tickets WHERE status = ?');
        $st->execute([$status]);
        return (int)$st->fetchColumn();
    } catch (Throwable $e) {
        return 0;
    }
}
?>
<!doctype html>
<html lang="zh-CN">
<head>
  <meta charset="utf-8">
  <meta name="viewport" content="width=device-width, initial-scale=1">
  <title>iMag 后台 · 反馈工单</title>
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
      <a href="stats.php">数据看板</a>
      <a href="announcements.php">公告</a>
      <a href="feedback.php" class="active">反馈工单</a>
    </nav>
    <a class="btn-ghost" href="logout.php">退出登录</a>
  </header>

  <main class="wrap">

    <section class="card">
      <h2>工单概览</h2>
      <?php if ($notice): ?><div class="alert ok"><?php echo htmlspecialchars($notice); ?></div><?php endif; ?>
      <div class="filters">
        <a class="btn-sm<?php echo $statusFilter === -1 ? ' primary' : ''; ?>" href="feedback.php">全部（<?php echo fb_stat($pdo, 0) + fb_stat($pdo, 1) + fb_stat($pdo, 2); ?>）</a>
        <a class="btn-sm<?php echo $statusFilter === 0 ? ' primary' : ''; ?>" href="feedback.php?status=0">待处理（<?php echo fb_stat($pdo, 0); ?>）</a>
        <a class="btn-sm<?php echo $statusFilter === 1 ? ' primary' : ''; ?>" href="feedback.php?status=1">处理中（<?php echo fb_stat($pdo, 1); ?>）</a>
        <a class="btn-sm<?php echo $statusFilter === 2 ? ' primary' : ''; ?>" href="feedback.php?status=2">已解决（<?php echo fb_stat($pdo, 2); ?>）</a>
      </div>
    </section>

    <section class="card">
      <h2>工单列表</h2>
      <table>
        <thead><tr><th>#</th><th>类型</th><th>内容</th><th>联系</th><th>状态</th><th>提交时间</th><th>操作</th></tr></thead>
        <tbody>
          <?php foreach ($rows as $r): ?>
            <tr>
              <td><?php echo (int)$r['id']; ?></td>
              <td><?php echo htmlspecialchars($catNames[(string)$r['category']] ?? (string)$r['category']); ?></td>
              <td>
                <div class="break" style="max-width:360px"><?php echo nl2br(htmlspecialchars((string)$r['content'])); ?></div>
                <?php if (trim((string)($r['reply'] ?? '')) !== ''): ?>
                  <div class="muted break" style="max-width:360px;margin-top:6px">
                    回复：<?php echo nl2br(htmlspecialchars((string)$r['reply'])); ?>
                  </div>
                <?php endif; ?>
              </td>
              <td><?php echo htmlspecialchars((string)$r['contact']); ?></td>
              <td>
                <?php if ((int)$r['status'] === 0): ?><span class="tag">待处理</span>
                <?php elseif ((int)$r['status'] === 1): ?><span class="tag muted">处理中</span>
                <?php else: ?><span class="tag ok">已解决</span><?php endif; ?>
              </td>
              <td><?php echo htmlspecialchars((string)$r['created_at']); ?></td>
              <td class="nowrap">
                <details>
                  <summary class="btn-sm">处理</summary>
                  <div class="opmenu" style="position:static;display:block;margin-top:6px">
                    <form method="post">
                      <input type="hidden" name="action" value="status">
                      <input type="hidden" name="id" value="<?php echo (int)$r['id']; ?>">
                      <select name="status">
                        <?php foreach ($statusNames as $code => $name): ?>
                          <option value="<?php echo $code; ?>"<?php echo (int)$r['status'] === $code ? ' selected' : ''; ?>><?php echo htmlspecialchars($name); ?></option>
                        <?php endforeach; ?>
                      </select>
                      <button type="submit" class="btn-sm">更新状态</button>
                    </form>
                    <form method="post" style="margin-top:6px">
                      <input type="hidden" name="action" value="reply">
                      <input type="hidden" name="id" value="<?php echo (int)$r['id']; ?>">
                      <textarea name="reply" rows="3" placeholder="回复内容（保存后状态自动变为已解决）"></textarea>
                      <button type="submit" class="btn-sm">回复并解决</button>
                    </form>
                    <form method="post" style="margin-top:6px" onsubmit="return confirm('确定删除？');">
                      <input type="hidden" name="action" value="delete">
                      <input type="hidden" name="id" value="<?php echo (int)$r['id']; ?>">
                      <button type="submit" class="btn-sm btn-danger">删除</button>
                    </form>
                  </div>
                </details>
              </td>
            </tr>
          <?php endforeach; ?>
          <?php if (empty($rows)): ?><tr><td colspan="7" class="muted">暂无工单</td></tr><?php endif; ?>
        </tbody>
      </table>
    </section>

  </main>
</body>
</html>
