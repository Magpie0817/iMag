<?php
/** 开发者门户 · 概览：账号 / 社区开发者 / 我的插件 */
require_once __DIR__ . '/common.php';

$u = dev_require_login($pdo);

if ($_SERVER['REQUEST_METHOD'] === 'POST' && ($_POST['do'] ?? '') === 'apply_dev') {
    if (!dev_csrf_ok()) { header('Location: index.php?err=' . rawurlencode('页面已过期，请重试')); exit; }
    try {
        dev_grant_developer($pdo, (int)$u['id']);
        header('Location: index.php?dev=1');
        exit;
    } catch (Throwable $e) {
        header('Location: index.php?err=' . rawurlencode('操作失败：' . $e->getMessage()));
        exit;
    }
}

// 头衔 / 开发者状态可能在本次请求中被更新，重新读一次
$st = $pdo->prepare('SELECT * FROM users WHERE id = ? LIMIT 1');
$st->execute([(int)$u['id']]);
$u = $st->fetch() ?: $u;
$u = dev_sync_developer($pdo, $u);
$isDev = dev_has_permission($u);
$title = trim((string)($u['title'] ?? ''));

$myPlugins = [];
$myVersions = [];
try {
    $st = $pdo->prepare('SELECT * FROM plugins WHERE author_user_id = ? ORDER BY updated_at DESC');
    $st->execute([(int)$u['id']]);
    $myPlugins = $st->fetchAll();
    if ($myPlugins) {
        $ids = array_column($myPlugins, 'id');
        $in = implode(',', array_fill(0, count($ids), '?'));
        $st = $pdo->prepare("SELECT * FROM plugin_versions WHERE plugin_id IN ($in) ORDER BY id DESC");
        $st->execute($ids);
        foreach ($st->fetchAll() as $v) $myVersions[$v['plugin_id']][] = $v;
    }
} catch (Throwable $e) { }

dev_header($pdo, '概览', 'home');
?>
<?php if (isset($_GET['welcome'])): ?>
  <div class="msg ok">注册成功，已自动成为「社区开发者」。可以开始上传插件了。</div>
<?php endif; ?>
<?php if (isset($_GET['dev'])): ?>
  <div class="msg ok">已注册成为「社区开发者」，现在可以上传插件。</div>
<?php endif; ?>
<?php if (isset($_GET['uploaded'])): ?>
  <div class="msg ok">插件已提交，等待平台审核。审核通过后会自动上架。</div>
<?php endif; ?>
<?php if (isset($_GET['err'])): ?>
  <div class="msg err"><?php echo dev_h($_GET['err']); ?></div>
<?php endif; ?>

<div class="card">
  <h1>开发者概览</h1>
  <div class="row" style="margin-top:10px;">
    <div style="flex:1 1 220px;"><div class="muted">iMag 账号</div><div><?php echo dev_h(dev_display_name($u)); ?> <span class="muted">@<?php echo dev_h($u['username']); ?></span></div></div>
    <div style="flex:1 1 160px;"><div class="muted">头衔</div>
      <div><?php echo $title !== '' ? '<span class="tbadge">' . dev_h($title) . '</span>' : '<span class="muted">—</span>'; ?></div></div>
    <div style="flex:1 1 160px;"><div class="muted">开发者状态</div>
      <div><?php echo $isDev ? '<span class="badge ok">社区开发者</span>' : '<span class="badge warn">尚未注册</span>'; ?></div></div>
  </div>
  <?php if (!$isDev): ?>
    <hr style="border:0;border-top:1px solid var(--border);margin:14px 0;">
    <p class="muted">用现有 iMag 账号一键注册成为开发者后，账号会带上「社区开发者」头衔，并可以上传插件（每个版本都由平台审核后上架）。</p>
    <form method="post" style="margin-top:8px;">
      <input type="hidden" name="csrf" value="<?php echo dev_h(dev_csrf()); ?>">
      <input type="hidden" name="do" value="apply_dev">
      <button type="submit" class="btn primary">注册成为社区开发者</button>
    </form>
  <?php else: ?>
    <div style="margin-top:14px;display:flex;gap:10px;flex-wrap:wrap;">
      <a class="btn primary" href="upload.php">上传新插件 / 新版本</a>
      <a class="btn" href="guide.php">快速入门 / SDK 下载</a>
    </div>
  <?php endif; ?>
</div>

<div class="card">
  <h2>我的插件 <span class="muted" style="font-weight:400;">（<?php echo count($myPlugins); ?>）</span></h2>
  <?php if (!$myPlugins): ?>
    <p class="muted">还没有上传过插件。<?php echo $isDev ? '点上方「上传新插件 / 新版本」开始，插件包结构参考 <code>Tools/PluginTemplate</code>。' : ''; ?></p>
  <?php else: ?>
    <?php foreach ($myPlugins as $p): $vers = $myVersions[$p['id']] ?? []; ?>
      <div style="border:1px solid var(--border);border-radius:10px;padding:12px 14px;margin-bottom:12px;">
        <div style="display:flex;gap:10px;align-items:baseline;flex-wrap:wrap;">
          <strong><?php echo dev_h($p['name'] ?: $p['id']); ?></strong>
          <code><?php echo dev_h($p['id']); ?></code>
          <span class="muted">下载 <?php echo (int)$p['downloads']; ?></span>
          <span class="muted"><?php echo dev_h($p['category']); ?></span>
        </div>
        <?php if ($p['summary'] !== ''): ?><div class="muted" style="margin:4px 0 8px;"><?php echo dev_h($p['summary']); ?></div><?php endif; ?>
        <table>
          <thead><tr><th>版本</th><th>状态</th><th>大小</th><th>提交时间</th><th>说明</th></tr></thead>
          <tbody>
          <?php foreach ($vers as $v):
              $sv = (int)$v['status'];
              $cls = [0 => 'warn', 1 => 'ok', 2 => 'err', 3 => ''][$sv] ?? '';
          ?>
            <tr>
              <td><?php echo dev_h($v['version']); ?></td>
              <td><span class="badge <?php echo $cls; ?>"><?php echo dev_h(plugin_version_status_text($sv)); ?></span></td>
              <td><?php echo number_format((int)$v['file_size'] / 1024, 1); ?> KB</td>
              <td><?php echo dev_h($v['created_at']); ?></td>
              <td class="muted"><?php echo $sv === 2 ? dev_h($v['review_note'] ?: '未通过审核') : dev_h(dev_cut((string)($v['changelog'] ?? ''), 60)); ?></td>
            </tr>
          <?php endforeach; ?>
          </tbody>
        </table>
      </div>
    <?php endforeach; ?>
  <?php endif; ?>
</div>
<?php dev_footer(); ?>
