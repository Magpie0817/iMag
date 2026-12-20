<?php
if (session_status() === PHP_SESSION_NONE) session_start();
require_once __DIR__ . '/../lib/db.php';
require_once __DIR__ . '/../lib/auth.php';
auth_require_login();

// 自动建表（兼容未跑 init.sql 的旧库）
$pdo->exec(
    'CREATE TABLE IF NOT EXISTS crashes (
        id          INT AUTO_INCREMENT PRIMARY KEY,
        app_version VARCHAR(64),
        kind        VARCHAR(32),
        os          VARCHAR(128),
        detail      MEDIUMTEXT,
        received_at TIMESTAMP DEFAULT CURRENT_TIMESTAMP
    ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4'
);

// ---------------------------------------------------------------- 删除 / 清理
$notice = '';
if ($_SERVER['REQUEST_METHOD'] === 'POST') {
    $act = (string)($_POST['action'] ?? '');
    if ($act === 'delete') {
        $id = (int)($_POST['id'] ?? 0);
        if ($id > 0) {
            $st = $pdo->prepare('DELETE FROM crashes WHERE id = ?');
            $st->execute([$id]);
            $notice = '已删除 #' . $id . '。';
        }
    } elseif ($act === 'purge') {
        $days = max(1, (int)($_POST['days'] ?? 30));
        $before = date('Y-m-d H:i:s', strtotime('-' . $days . ' days'));
        $st = $pdo->prepare('DELETE FROM crashes WHERE received_at < ?');
        $st->execute([$before]);
        $notice = '已清理 ' . $days . ' 天前的 ' . $st->rowCount() . ' 条记录。';
    }
}

// ---------------------------------------------------------------- 筛选
$allowed = ['native', 'appdomain', 'task', 'ui', 'init', 'launch'];
$kindFilter = $_GET['kind'] ?? '';
if ($kindFilter !== '' && !in_array($kindFilter, $allowed, true)) $kindFilter = '';

$q = trim((string)($_GET['q'] ?? ''));
$days = (int)($_GET['days'] ?? 0);
if (!in_array($days, [0, 1, 7, 30, 90], true)) $days = 0;

$page = max(1, (int)($_GET['page'] ?? 1));
$perPage = 50;

$conds = [];
$args = [];
if ($kindFilter !== '') {
    $conds[] = 'kind = ?';
    $args[] = $kindFilter;
}
if ($q !== '') {
    $conds[] = '(app_version LIKE ? OR os LIKE ? OR detail LIKE ?)';
    $like = '%' . $q . '%';
    $args[] = $like;
    $args[] = $like;
    $args[] = $like;
}
if ($days > 0) {
    $conds[] = 'received_at >= ?';
    $args[] = date('Y-m-d H:i:s', strtotime('-' . $days . ' days'));
}
$where = $conds ? (' WHERE ' . implode(' AND ', $conds)) : '';

$st = $pdo->prepare('SELECT COUNT(*) FROM crashes' . $where);
$st->execute($args);
$filtered = (int)$st->fetchColumn();

$pages = max(1, (int)ceil($filtered / $perPage));
if ($page > $pages) $page = $pages;
$offset = ($page - 1) * $perPage;

$st = $pdo->prepare(
    'SELECT id, app_version, kind, os, detail, received_at
     FROM crashes' . $where . ' ORDER BY id DESC LIMIT ' . $perPage . ' OFFSET ' . $offset
);
$st->execute($args);
$rows = $st->fetchAll();

// 统计各类型数量（全量，便于看整体分布）
$stats = $pdo->query('SELECT kind, COUNT(*) AS c FROM crashes GROUP BY kind')->fetchAll();
$statMap = [];
foreach ($stats as $s) $statMap[$s['kind']] = (int)$s['c'];
$total = array_sum($statMap);

/** 在当前筛选条件下保留 kind，拼出链接。 */
function crash_url(array $override = []): string
{
    $params = array_merge([
        'kind' => (string)($_GET['kind'] ?? ''),
        'q'    => (string)($_GET['q'] ?? ''),
        'days' => (string)($_GET['days'] ?? ''),
        'page' => (string)($_GET['page'] ?? ''),
    ], $override);
    $params = array_filter($params, static fn($v) => $v !== '' && $v !== '0' && $v !== null);
    return 'crashes.php' . ($params ? ('?' . http_build_query($params)) : '');
}

function sel($k, $cur) { return $k === $cur ? ' class="active"' : ''; }
?>
<!doctype html>
<html lang="zh-CN">
<head>
  <meta charset="utf-8">
  <meta name="viewport" content="width=device-width, initial-scale=1">
  <title>iMag 后台 · 崩溃日志</title>
  <link rel="stylesheet" href="style.css">
  <style>
    .crash-tools { display: flex; flex-wrap: wrap; gap: 8px; align-items: center; margin: 12px 0 4px; }
    .crash-tools input[type=search], .crash-tools select {
      width: auto; padding: 7px 10px; font-size: 13px;
      background: var(--panel-2); border: 1px solid var(--line); color: var(--text); border-radius: 8px;
    }
    .crash-tools input[type=search] { flex: 1 1 220px; }
    .pager { display: flex; flex-wrap: wrap; gap: 6px; align-items: center; margin: 14px 0 4px; font-size: 13px; color: var(--muted); }
    .pager a, .pager span.cur {
      display: inline-block; padding: 4px 10px; border-radius: 6px; border: 1px solid var(--line);
      color: var(--muted); text-decoration: none; font-variant-numeric: tabular-nums;
    }
    .pager a:hover { border-color: var(--accent); color: var(--text); }
    .pager span.cur { background: var(--accent); border-color: var(--accent); color: #06121f; font-weight: 600; }
    td.ops form { display: inline; }
  </style>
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
      <a href="crashes.php" class="active">崩溃日志</a>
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
    <?php if ($notice): ?><div class="alert ok"><?php echo htmlspecialchars($notice); ?></div><?php endif; ?>

    <h2>崩溃日志 <span class="badge">共 <?php echo $total; ?> 条</span></h2>
    <p class="muted">客户端崩溃时自动上报（含原生崩溃 / 未处理异常 / 启动失败等）。支持按类型、时间与关键词筛选。</p>

    <div class="filters">
      <a href="<?php echo htmlspecialchars(crash_url(['kind' => '', 'page' => ''])); ?>"<?php echo sel('', $kindFilter); ?>>全部 (<?php echo $total; ?>)</a>
      <?php foreach ($allowed as $k): ?>
        <a href="<?php echo htmlspecialchars(crash_url(['kind' => $k, 'page' => ''])); ?>"<?php echo sel($k, $kindFilter); ?>>
          <?php echo htmlspecialchars($k); ?> (<?php echo $statMap[$k] ?? 0; ?>)
        </a>
      <?php endforeach; ?>
    </div>

    <form class="crash-tools" method="get" action="crashes.php">
      <?php if ($kindFilter !== ''): ?><input type="hidden" name="kind" value="<?php echo htmlspecialchars($kindFilter); ?>"><?php endif; ?>
      <input type="search" name="q" value="<?php echo htmlspecialchars($q); ?>" placeholder="搜索版本 / 系统 / 堆栈关键词">
      <select name="days">
        <?php foreach ([0 => '全部时间', 1 => '今天', 7 => '近 7 天', 30 => '近 30 天', 90 => '近 90 天'] as $d => $label): ?>
          <option value="<?php echo $d; ?>"<?php echo $days === $d ? ' selected' : ''; ?>><?php echo $label; ?></option>
        <?php endforeach; ?>
      </select>
      <button type="submit" class="btn small">筛选</button>
      <?php if ($q !== '' || $days > 0): ?>
        <a class="btn small" href="<?php echo htmlspecialchars(crash_url(['q' => '', 'days' => '', 'page' => ''])); ?>">清除</a>
      <?php endif; ?>
      <span class="muted" style="margin-left:auto">当前筛选 <?php echo $filtered; ?> 条</span>
    </form>

    <table>
      <thead><tr><th>#</th><th>时间</th><th>类型</th><th>版本</th><th>系统</th><th></th></tr></thead>
      <tbody>
        <?php foreach ($rows as $r): ?>
        <tr>
          <td><?php echo (int)$r['id']; ?></td>
          <td class="nowrap"><?php echo htmlspecialchars($r['received_at']); ?></td>
          <td><span class="tag"><?php echo htmlspecialchars($r['kind']); ?></span></td>
          <td><?php echo htmlspecialchars($r['app_version'] ?? ''); ?></td>
          <td class="break"><?php echo htmlspecialchars($r['os'] ?? ''); ?></td>
          <td class="ops nowrap">
            <button type="button" class="btn small" onclick="toggle(<?php echo (int)$r['id']; ?>)">详情</button>
            <form method="post" onsubmit="return confirm('删除这条崩溃记录？')">
              <input type="hidden" name="action" value="delete">
              <input type="hidden" name="id" value="<?php echo (int)$r['id']; ?>">
              <button type="submit" class="btn-sm btn-danger">删除</button>
            </form>
          </td>
        </tr>
        <tr id="d<?php echo (int)$r['id']; ?>" style="display:none">
          <td colspan="6">
            <pre class="crash-detail"><?php echo htmlspecialchars($r['detail'] ?? ''); ?></pre>
          </td>
        </tr>
        <?php endforeach; ?>
        <?php if (empty($rows)): ?><tr><td colspan="6" class="muted">暂无记录</td></tr><?php endif; ?>
      </tbody>
    </table>

    <?php if ($pages > 1): ?>
      <div class="pager">
        <?php if ($page > 1): ?><a href="<?php echo htmlspecialchars(crash_url(['page' => (string)($page - 1)])); ?>">上一页</a><?php endif; ?>
        <?php
          $from = max(1, $page - 3);
          $to = min($pages, $page + 3);
          if ($from > 1) echo '<a href="' . htmlspecialchars(crash_url(['page' => '1'])) . '">1</a>' . ($from > 2 ? '<span>…</span>' : '');
          for ($i = $from; $i <= $to; $i++) {
              if ($i === $page) echo '<span class="cur">' . $i . '</span>';
              else echo '<a href="' . htmlspecialchars(crash_url(['page' => (string)$i])) . '">' . $i . '</a>';
          }
          if ($to < $pages) echo ($to < $pages - 1 ? '<span>…</span>' : '') . '<a href="' . htmlspecialchars(crash_url(['page' => (string)$pages])) . '">' . $pages . '</a>';
        ?>
        <?php if ($page < $pages): ?><a href="<?php echo htmlspecialchars(crash_url(['page' => (string)($page + 1)])); ?>">下一页</a><?php endif; ?>
        <span>第 <?php echo $page; ?> / <?php echo $pages; ?> 页 · 每页 <?php echo $perPage; ?> 条</span>
      </div>
    <?php endif; ?>

    <section class="card" style="margin-top:20px">
      <h2>清理</h2>
      <p class="muted">按时间批量删除历史崩溃记录，避免表无限增长。操作不可撤销。</p>
      <form method="post" onsubmit="return confirm('确定清理该时间之前的全部崩溃记录？')" class="form-actions" style="margin-top:10px">
        <input type="hidden" name="action" value="purge">
        <select name="days" style="width:auto;padding:8px;border-radius:8px;background:var(--panel-2);border:1px solid var(--line);color:var(--text)">
          <option value="30">清理 30 天前</option>
          <option value="90">清理 90 天前</option>
          <option value="180">清理 180 天前</option>
        </select>
        <button type="submit" class="btn">执行清理</button>
      </form>
    </section>
  </main>

  <script>
    function toggle(id) {
      const el = document.getElementById('d' + id);
      if (!el) return;
      el.style.display = el.style.display === 'none' ? 'table-row' : 'none';
    }
  </script>
</body>
</html>
