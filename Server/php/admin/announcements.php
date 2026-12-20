<?php
/**
 * 后台 · 公告管理
 *
 * 发布 / 停用 / 删除公告。客户端启动时拉取（api/announcements.php），
 * 每条公告只弹一次（客户端记住已读 id）。
 *
 *   lang       为空 = 所有语言；指定后只对该语言用户可见
 *   min_version 为空 = 不限制；指定后只有该版本及以上的客户端可见
 */
if (session_status() === PHP_SESSION_NONE) session_start();
require_once __DIR__ . '/../lib/db.php';
require_once __DIR__ . '/../lib/auth.php';
require_once __DIR__ . '/../lib/api.php';
auth_require_login();

try {
    $pdo->exec(
        'CREATE TABLE IF NOT EXISTS announcements (
            id          INT AUTO_INCREMENT PRIMARY KEY,
            title       VARCHAR(200) NOT NULL DEFAULT "",
            body        TEXT,
            lang        VARCHAR(16)  NOT NULL DEFAULT "",
            min_version VARCHAR(32)  NOT NULL DEFAULT "",
            active      TINYINT      NOT NULL DEFAULT 1,
            created_at  TIMESTAMP DEFAULT CURRENT_TIMESTAMP
        ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4'
    );
} catch (Throwable $e) {
}

$notice = '';
$error = '';

if ($_SERVER['REQUEST_METHOD'] === 'POST') {
    $act = (string)($_POST['action'] ?? '');
    if ($act === 'create') {
        $title = api_cut_text(trim((string)($_POST['title'] ?? '')), 200);
        $body  = api_normalize_newlines(api_cut_text(trim((string)($_POST['body'] ?? '')), 4000));
        $lang  = trim((string)($_POST['lang'] ?? ''));
        $minv  = trim((string)($_POST['min_version'] ?? ''));
        if (strlen($lang) > 16) $lang = substr($lang, 0, 16);
        if (strlen($minv) > 32) $minv = substr($minv, 0, 32);
        if ($title === '') {
            $error = '标题不能为空。';
        } else {
            $st = $pdo->prepare(
                'INSERT INTO announcements (title, body, lang, min_version, active) VALUES (?, ?, ?, ?, 1)'
            );
            $st->execute([$title, $body, $lang, $minv]);
            $notice = '已发布公告 #' . (int)$pdo->lastInsertId() . '。';
        }
    } elseif ($act === 'toggle') {
        $id = (int)($_POST['id'] ?? 0);
        $st = $pdo->prepare('UPDATE announcements SET active = 1 - active WHERE id = ?');
        $st->execute([$id]);
        $notice = '已切换公告 #' . $id . ' 状态。';
    } elseif ($act === 'delete') {
        $id = (int)($_POST['id'] ?? 0);
        $st = $pdo->prepare('DELETE FROM announcements WHERE id = ?');
        $st->execute([$id]);
        $notice = '已删除公告 #' . $id . '。';
    }
}

$rows = $pdo->query('SELECT * FROM announcements ORDER BY id DESC LIMIT 100')->fetchAll();

$langNames = [
    '' => '所有语言', 'zh-CN' => '简体中文', 'zh-HK' => '繁体中文（香港）', 'zh-MO' => '繁体中文（澳门）',
    'zh-TW' => '繁体中文（台湾）', 'en-US' => '英语', 'ja-JP' => '日语', 'ko-KR' => '韩语',
    'es-ES' => '西班牙语', 'fr-FR' => '法语', 'de-DE' => '德语', 'pt-BR' => '葡萄牙语（巴西）',
    'ru-RU' => '俄语', 'it-IT' => '意大利语', 'vi-VN' => '越南语', 'id-ID' => '印尼语',
    'th-TH' => '泰语', 'tr-TR' => '土耳其语', 'nl-NL' => '荷兰语', 'pl-PL' => '波兰语',
    'uk-UA' => '乌克兰语', 'sv-SE' => '瑞典语',
];
?>
<!doctype html>
<html lang="zh-CN">
<head>
  <meta charset="utf-8">
  <meta name="viewport" content="width=device-width, initial-scale=1">
  <title>iMag 后台 · 公告</title>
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
      <a href="announcements.php" class="active">公告</a>
      <a href="feedback.php">反馈工单</a>
    </nav>
    <a class="btn-ghost" href="logout.php">退出登录</a>
  </header>

  <main class="wrap">

    <section class="card">
      <h2>发布公告</h2>
      <?php if ($notice): ?><div class="alert ok"><?php echo htmlspecialchars($notice); ?></div><?php endif; ?>
      <?php if ($error): ?><div class="alert"><?php echo htmlspecialchars($error); ?></div><?php endif; ?>
      <form method="post">
        <input type="hidden" name="action" value="create">
        <div class="form-grid">
          <label>标题（200 字内）
            <input type="text" name="title" maxlength="200" required placeholder="如：iMag 1.0 发布啦">
          </label>
          <label>面向语言
            <select name="lang">
              <?php foreach ($langNames as $code => $name): ?>
                <option value="<?php echo htmlspecialchars($code); ?>"><?php echo htmlspecialchars($name); ?></option>
              <?php endforeach; ?>
            </select>
          </label>
          <label>最低客户端版本（留空 = 不限）
            <input type="text" name="min_version" maxlength="32" placeholder="如 25.11.21">
          </label>
        </div>
        <label>正文（支持换行，4000 字内）
          <textarea name="body" rows="5" maxlength="4000"></textarea>
        </label>
        <div class="form-actions">
          <button type="submit" class="btn">发布</button>
        </div>
      </form>
    </section>

    <section class="card">
      <h2>公告列表</h2>
      <table>
        <thead><tr><th>#</th><th>标题</th><th>语言</th><th>最低版本</th><th>状态</th><th>发布时间</th><th>操作</th></tr></thead>
        <tbody>
          <?php foreach ($rows as $r): ?>
            <tr>
              <td><?php echo (int)$r['id']; ?></td>
              <td>
                <?php echo htmlspecialchars((string)$r['title']); ?>
                <?php if (trim((string)$r['body']) !== ''): ?>
                  <div class="muted break" style="max-width:420px"><?php echo nl2br(htmlspecialchars((string)$r['body'])); ?></div>
                <?php endif; ?>
              </td>
              <td><?php echo htmlspecialchars($langNames[(string)$r['lang']] ?? (string)$r['lang']); ?></td>
              <td><?php echo $r['min_version'] !== '' ? htmlspecialchars((string)$r['min_version']) : '<span class="muted">不限</span>'; ?></td>
              <td>
                <?php if ((int)$r['active'] === 1): ?>
                  <span class="tag">启用中</span>
                <?php else: ?>
                  <span class="tag muted">已停用</span>
                <?php endif; ?>
              </td>
              <td><?php echo htmlspecialchars((string)$r['created_at']); ?></td>
              <td class="nowrap">
                <form method="post" style="display:inline">
                  <input type="hidden" name="action" value="toggle">
                  <input type="hidden" name="id" value="<?php echo (int)$r['id']; ?>">
                  <button type="submit" class="btn-sm"><?php echo (int)$r['active'] === 1 ? '停用' : '启用'; ?></button>
                </form>
                <form method="post" style="display:inline" onsubmit="return confirm('确定删除这条公告？已读记录不受影响。');">
                  <input type="hidden" name="action" value="delete">
                  <input type="hidden" name="id" value="<?php echo (int)$r['id']; ?>">
                  <button type="submit" class="btn-sm btn-danger">删除</button>
                </form>
              </td>
            </tr>
          <?php endforeach; ?>
          <?php if (empty($rows)): ?><tr><td colspan="7" class="muted">还没有公告</td></tr><?php endif; ?>
        </tbody>
      </table>
    </section>

  </main>
</body>
</html>
