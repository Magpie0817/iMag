<?php
/**
 * 后台 · 插件审核
 *
 * 查看开发者提交的插件版本（待审核 / 已上架 / 已拒绝 / 已下架），
 * 通过 / 拒绝 / 下架由 plugin_action.php 处理；待审包可点「下载检查」直接取 zip。
 */
if (session_status() === PHP_SESSION_NONE) session_start();
require_once __DIR__ . '/../lib/db.php';
require_once __DIR__ . '/../lib/auth.php';
require_once __DIR__ . '/../lib/plugin_schema.php';
auth_require_login();
plugin_ensure_schema($pdo);

// 管理员直接下载任意状态的包用于审核
if (isset($_GET['download'])) {
    $pid = (string)$_GET['download'];
    $ver = (string)($_GET['version'] ?? '');
    if (preg_match('/^[a-z0-9][a-z0-9._-]{2,63}$/', $pid) &&
        preg_match('/^[0-9A-Za-z][0-9A-Za-z.+_-]{0,31}$/', $ver)) {
        $path = plugin_zip_path($pid, $ver);
        if (is_file($path)) {
            while (ob_get_level() > 0) ob_end_clean();
            header('Content-Type: application/zip');
            header('Content-Length: ' . filesize($path));
            header('Content-Disposition: attachment; filename="' . $pid . '-' . $ver . '.zip"');
            readfile($path);
            exit;
        }
    }
    header('Location: plugins.php?err=' . rawurlencode('文件不存在'));
    exit;
}

$q = trim((string)($_GET['q'] ?? ''));
$statusFilter = isset($_GET['status']) && $_GET['status'] !== '' ? (int)$_GET['status'] : -1;

$where = [];
$args = [];
if ($q !== '') {
    $where[] = '(v.plugin_id LIKE ? OR v.name LIKE ? OR v.summary LIKE ? OR u.username LIKE ? OR u.display_name LIKE ?)';
    $like = '%' . $q . '%';
    array_push($args, $like, $like, $like, $like, $like);
}
if ($statusFilter >= 0 && $statusFilter <= 3) {
    $where[] = 'v.status = ?';
    $args[] = $statusFilter;
}
$sql = 'SELECT v.*, p.author_user_id, p.author_name, p.downloads, p.status AS plugin_status, p.status_note,
               u.username, u.display_name, u.title AS author_title
        FROM plugin_versions v
        JOIN plugins p ON p.id = v.plugin_id
        LEFT JOIN users u ON u.id = p.author_user_id'
     . ($where ? ' WHERE ' . implode(' AND ', $where) : '')
     . ' ORDER BY (v.status = 0) DESC, v.id DESC LIMIT 300';
$st = $pdo->prepare($sql);
$st->execute($args);
$rows = $st->fetchAll();

$counts = [0 => 0, 1 => 0, 2 => 0, 3 => 0];
try {
    foreach ($pdo->query('SELECT status, COUNT(*) c FROM plugin_versions GROUP BY status') as $r) {
        $counts[(int)$r['status']] = (int)$r['c'];
    }
} catch (Throwable $e) { }

// 举报列表（待处理优先）
$reports = [];
$openReports = 0;
try {
    $reports = $pdo->query(
        'SELECT r.*, p.name AS plugin_name FROM plugin_reports r
         LEFT JOIN plugins p ON p.id = r.plugin_id
         ORDER BY (r.status = 0) DESC, r.id DESC LIMIT 60'
    )->fetchAll();
    foreach ($reports as $rp) { if ((int)$rp['status'] === 0) $openReports++; }
} catch (Throwable $e) { }
$REASONS = plugin_report_reasons();

$msg = (string)($_GET['msg'] ?? '');
$err = (string)($_GET['err'] ?? '');
?>
<!doctype html>
<html lang="zh-CN">
<head>
  <meta charset="utf-8">
  <meta name="viewport" content="width=device-width, initial-scale=1">
  <title>iMag 后台 · 插件审核</title>
  <link rel="stylesheet" href="style.css">
  <style>
    .pv-detail { margin-top:6px; font-size:12px; }
    .pv-detail pre { max-height:180px; overflow:auto; background:rgba(127,127,127,.12); padding:8px; border-radius:6px; }
    .pv-actions { display:flex; gap:6px; flex-wrap:wrap; align-items:center; margin-top:6px; }
    .pv-actions input[type=text] { width:170px; }
    .st-0 { color:#9d5d00; } .st-1 { color:#0f7b0f; } .st-2 { color:#c42b1c; } .st-3 { opacity:.7; }
    .pill { display:inline-block; padding:1px 8px; border-radius:999px; border:1px solid currentColor; font-size:11px; }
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
      <a href="plugins.php" class="active">插件审核</a>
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
      <h2>插件审核 <span class="badge">待审 <?php echo $counts[0]; ?></span>
        <span class="badge">已上架 <?php echo $counts[1]; ?></span>
        <span class="badge">已拒绝 <?php echo $counts[2]; ?></span>
        <span class="badge">已下架 <?php echo $counts[3]; ?></span>
        <span class="badge">举报待处理 <?php echo $openReports; ?></span>
      </h2>
      <p class="muted">
        开发者通过门户（/dev/）上传插件 zip 与 plugin.json；这里审核通过时由平台私钥为该版本签名（ECDSA P-256），
        客户端只安装签名有效的包（用户可在 设置 → 隐私 开启「允许安装未签名插件」绕过）。
        审核要点：页面/动作与说明一致、没有篡改主程序或注入行为、不捆绑无关程序、权限声明完整。
        「下架」只撤回该版本并让已安装的客户端禁用该版本；「整插件下架」会让所有客户端自动卸载该插件。
      </p>
      <?php if ($msg !== ''): ?><div class="alert ok"><?php echo htmlspecialchars($msg); ?></div><?php endif; ?>
      <?php if ($err !== ''): ?><div class="alert"><?php echo htmlspecialchars($err); ?></div><?php endif; ?>

      <form method="get" class="quick-add">
        <input name="q" value="<?php echo htmlspecialchars($q); ?>" placeholder="搜索插件 ID / 名称 / 开发者">
        <select name="status">
          <option value="" <?php echo $statusFilter < 0 ? 'selected' : ''; ?>>全部状态</option>
          <option value="0" <?php echo $statusFilter === 0 ? 'selected' : ''; ?>>待审核</option>
          <option value="1" <?php echo $statusFilter === 1 ? 'selected' : ''; ?>>已上架</option>
          <option value="2" <?php echo $statusFilter === 2 ? 'selected' : ''; ?>>已拒绝</option>
          <option value="3" <?php echo $statusFilter === 3 ? 'selected' : ''; ?>>已下架</option>
        </select>
        <button type="submit" class="btn">筛选</button>
      </form>

      <table>
        <thead>
          <tr><th>状态</th><th>插件 / 版本</th><th>开发者</th><th>包</th><th>提交时间</th><th>操作</th></tr>
        </thead>
        <tbody>
        <?php if (!$rows): ?>
          <tr><td colspan="6" class="muted">没有记录。</td></tr>
        <?php endif; ?>
        <?php foreach ($rows as $v):
            $sv = (int)$v['status'];
            $pid = (string)$v['plugin_id'];
            $ver = (string)$v['version'];
            $pblocked = ((int)($v['plugin_status'] ?? 1)) === 0;
            $author = trim((string)($v['display_name'] ?? '')) !== '' ? (string)$v['display_name'] : (string)($v['username'] ?? $v['author_name'] ?? '');
        ?>
          <tr>
            <td class="st-<?php echo $sv; ?>"><span class="pill"><?php echo htmlspecialchars(plugin_version_status_text($sv)); ?></span>
              <?php if ($pblocked): ?><div class="st-2"><span class="pill">整插件下架</span></div><?php endif; ?>
            </td>
            <td>
              <strong><?php echo htmlspecialchars((string)$v['name']); ?></strong>
              <div><code><?php echo htmlspecialchars($pid); ?></code> v<?php echo htmlspecialchars($ver); ?>
                <span class="muted">· <?php echo htmlspecialchars((string)$v['category']); ?></span></div>
              <?php if ($pblocked && (string)($v['status_note'] ?? '') !== ''): ?><div class="st-2">下架原因：<?php echo htmlspecialchars((string)$v['status_note']); ?></div><?php endif; ?>
              <?php if ($v['summary'] !== ''): ?><div class="muted"><?php echo htmlspecialchars((string)$v['summary']); ?></div><?php endif; ?>
              <?php if ($sv === 2 && $v['review_note'] !== ''): ?><div class="muted">拒绝原因：<?php echo htmlspecialchars((string)$v['review_note']); ?></div><?php endif; ?>
              <details class="pv-detail">
                <summary>详情 / plugin.json / 更新说明</summary>
                <?php if ($v['changelog'] !== ''): ?><div><b>更新说明：</b><?php echo nl2br(htmlspecialchars((string)$v['changelog'])); ?></div><?php endif; ?>
                <?php if ($v['readme'] !== ''): ?><div><b>说明文档：</b><pre><?php echo htmlspecialchars((string)$v['readme']); ?></pre></div><?php endif; ?>
                <pre><?php echo htmlspecialchars((string)$v['manifest_json']); ?></pre>
              </details>
            </td>
            <td><?php echo htmlspecialchars($author); ?><div class="muted">@<?php echo htmlspecialchars((string)($v['username'] ?? '')); ?></div></td>
            <td><?php echo number_format((int)$v['file_size'] / 1024, 1); ?> KB
              <div><a href="plugins.php?download=<?php echo rawurlencode($pid); ?>&amp;version=<?php echo rawurlencode($ver); ?>">下载检查</a></div>
              <div class="muted" title="<?php echo htmlspecialchars((string)$v['sha256']); ?>">sha256 <?php echo htmlspecialchars(substr((string)$v['sha256'], 0, 10)); ?>…</div>
              <?php if ((string)($v['sig'] ?? '') !== ''): ?>
                <div class="st-1" title="<?php echo htmlspecialchars((string)$v['sig']); ?>">已签名</div>
              <?php elseif ($sv === 1): ?>
                <div class="st-2">未签名</div>
              <?php endif; ?>
            </td>
            <td class="muted"><?php echo htmlspecialchars((string)$v['created_at']); ?></td>
            <td>
              <?php if ($sv === 0): ?>
                <form method="post" action="plugin_action.php" class="pv-actions">
                  <input type="hidden" name="id" value="<?php echo htmlspecialchars($pid); ?>">
                  <input type="hidden" name="version" value="<?php echo htmlspecialchars($ver); ?>">
                  <input type="hidden" name="do" value="approve">
                  <button type="submit" class="btn">通过上架</button>
                </form>
                <form method="post" action="plugin_action.php" class="pv-actions">
                  <input type="hidden" name="id" value="<?php echo htmlspecialchars($pid); ?>">
                  <input type="hidden" name="version" value="<?php echo htmlspecialchars($ver); ?>">
                  <input type="hidden" name="do" value="reject">
                  <input type="text" name="note" placeholder="拒绝原因（必填）" required>
                  <button type="submit" class="btn">拒绝</button>
                </form>
              <?php elseif ($sv === 1): ?>
                <form method="post" action="plugin_action.php" class="pv-actions">
                  <input type="hidden" name="id" value="<?php echo htmlspecialchars($pid); ?>">
                  <input type="hidden" name="version" value="<?php echo htmlspecialchars($ver); ?>">
                  <input type="hidden" name="do" value="remove">
                  <input type="text" name="note" placeholder="下架原因（可选）">
                  <button type="submit" class="btn">下架</button>
                </form>
              <?php elseif ($sv === 2 || $sv === 3): ?>
                <form method="post" action="plugin_action.php" class="pv-actions">
                  <input type="hidden" name="id" value="<?php echo htmlspecialchars($pid); ?>">
                  <input type="hidden" name="version" value="<?php echo htmlspecialchars($ver); ?>">
                  <input type="hidden" name="do" value="approve">
                  <button type="submit" class="btn"><?php echo $sv === 3 ? '重新上架（重新签名）' : '重新通过'; ?></button>
                </form>
              <?php endif; ?>

              <?php if ($pblocked): ?>
                <form method="post" action="plugin_action.php" class="pv-actions">
                  <input type="hidden" name="id" value="<?php echo htmlspecialchars($pid); ?>">
                  <input type="hidden" name="do" value="unblock">
                  <button type="submit" class="btn">恢复整插件</button>
                </form>
              <?php elseif ($sv === 1 || $sv === 0): ?>
                <form method="post" action="plugin_action.php" class="pv-actions">
                  <input type="hidden" name="id" value="<?php echo htmlspecialchars($pid); ?>">
                  <input type="hidden" name="do" value="block">
                  <input type="text" name="note" placeholder="整插件下架原因">
                  <button type="submit" class="btn">整插件下架</button>
                </form>
              <?php endif; ?>
            </td>
          </tr>
        <?php endforeach; ?>
        </tbody>
      </table>
    </section>

    <section class="card">
      <h2>用户举报 <span class="badge">待处理 <?php echo $openReports; ?></span></h2>
      <p class="muted">客户端「设置 → 插件」与插件市场详情里的「举报」会提交到这里。核实后可直接到上方对相应版本「下架」或「整插件下架」。</p>
      <?php if (!$reports): ?>
        <p class="muted">暂无举报。</p>
      <?php else: ?>
      <table>
        <thead><tr><th>状态</th><th>插件 / 版本</th><th>举报人</th><th>理由</th><th>说明</th><th>时间</th><th>操作</th></tr></thead>
        <tbody>
        <?php foreach ($reports as $rp):
            $rst = (int)$rp['status'];
            $rid = (int)$rp['id'];
        ?>
          <tr>
            <td><?php if ($rst === 0): ?><span class="pill st-0">待处理</span><?php elseif ($rst === 1): ?><span class="pill st-1">已处理</span><?php else: ?><span class="pill st-3">已忽略</span><?php endif; ?></td>
            <td><code><?php echo htmlspecialchars((string)$rp['plugin_id']); ?></code>
              <?php if ((string)$rp['version'] !== ''): ?> v<?php echo htmlspecialchars((string)$rp['version']); ?><?php endif; ?>
              <?php if (!empty($rp['plugin_name'])): ?><div class="muted"><?php echo htmlspecialchars((string)$rp['plugin_name']); ?></div><?php endif; ?>
            </td>
            <td><?php echo htmlspecialchars((string)($rp['username'] ?: ('#' . $rp['user_id']))); ?></td>
            <td><?php echo htmlspecialchars($REASONS[(string)$rp['reason']] ?? (string)$rp['reason']); ?></td>
            <td class="muted"><?php echo nl2br(htmlspecialchars((string)$rp['detail'])); ?></td>
            <td class="muted"><?php echo htmlspecialchars((string)$rp['created_at']); ?></td>
            <td>
              <?php if ($rst === 0): ?>
                <form method="post" action="plugin_action.php" class="pv-actions">
                  <input type="hidden" name="do" value="report_resolve">
                  <input type="hidden" name="report_id" value="<?php echo $rid; ?>">
                  <button type="submit" class="btn">已处理</button>
                </form>
                <form method="post" action="plugin_action.php" class="pv-actions">
                  <input type="hidden" name="do" value="report_ignore">
                  <input type="hidden" name="report_id" value="<?php echo $rid; ?>">
                  <button type="submit" class="btn">忽略</button>
                </form>
              <?php else: ?><span class="muted">—</span><?php endif; ?>
            </td>
          </tr>
        <?php endforeach; ?>
        </tbody>
      </table>
      <?php endif; ?>
    </section>
  </main>
</body>
</html>
