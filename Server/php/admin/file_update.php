<?php
/**
 * 后台 · 后端文件更新
 *
 * 直接在后台把 php / js / css / json / html / txt / md 上传覆盖到 web 根目录（/var/www/html，
 * 宿主即 /opt/imag/Server/php），用于不登 SSH 快速更新后端接口与页面。
 *
 * 安全措施：
 *   · 仅后台登录后可用，带 CSRF token；
 *   · 目标路径只允许 web 根目录内的相对路径，禁止 .. / 绝对路径；扩展名白名单；
 *   · 覆盖前先把旧文件备份到 /var/lib/imag-data/backups/backend/{时间-随机id}/{原相对路径}
 *     （宿主路径：/opt/imag/Server/data/backups/backend/...），带 manifest.json 记录；
 *   · 上传 .php 先跑 `php -l`，语法错误直接拒绝，不会覆盖线上文件；
 *   · 写入用临时文件 + rename 原子替换；
 *   · 页面提供「最近备份」列表与一键恢复（恢复前也会先备份当前文件）。
 *
 * SSH 手动恢复示例：
 *   cp /opt/imag/Server/data/backups/backend/{备份id}/{相对路径} /opt/imag/Server/php/{相对路径}
 */
if (session_status() === PHP_SESSION_NONE) session_start();
require_once __DIR__ . '/../lib/db.php';
require_once __DIR__ . '/../lib/auth.php';
auth_require_login();

const FU_MAX_FILE = 5242880; // 5 MB
const FU_KEEP_BACKUPS = 80;

if (empty($_SESSION['admin_csrf'])) $_SESSION['admin_csrf'] = bin2hex(random_bytes(16));

$DOCROOT = realpath(__DIR__ . '/..');
$DATA_DIR = getenv('IMAG_DATA_DIR');
if ($DATA_DIR === false || $DATA_DIR === '') $DATA_DIR = '/var/lib/imag-data';
$BKROOT = rtrim($DATA_DIR, '/') . '/backups/backend';
if (!is_dir($BKROOT)) @mkdir($BKROOT, 0755, true);

function fu_h($s): string { return htmlspecialchars((string)$s, ENT_QUOTES, 'UTF-8'); }

function fu_flash(array $add = null): array
{
    if ($add !== null) {
        if (!isset($_SESSION['fu_flash'])) $_SESSION['fu_flash'] = [];
        $_SESSION['fu_flash'] = array_merge($_SESSION['fu_flash'], $add);
        return [];
    }
    $old = $_SESSION['fu_flash'] ?? [];
    unset($_SESSION['fu_flash']);
    return $old;
}

function fu_redirect(): void
{
    header('Location: file_update.php');
    exit;
}

/** 相对路径清洗：只允许 docroot 下的相对路径，字母数字 _ . - / 组成，不能有 .. 或空段。 */
function fu_clean_rel(string $rel): ?string
{
    $rel = str_replace('\\', '/', trim($rel));
    $rel = ltrim($rel, '/');
    if ($rel === '' || strpos($rel, "\0") !== false) return null;
    $parts = explode('/', $rel);
    foreach ($parts as $p) {
        if ($p === '' || $p === '.' || $p === '..') return null;
        if (!preg_match('/^[A-Za-z0-9_.\-]+$/', $p)) return null;
    }
    return implode('/', $parts);
}

function fu_ext_ok(string $rel): bool
{
    $base = basename($rel);
    if ($base === '.htaccess') return true;
    if ($base === '' || $base[0] === '.') return false;
    $ext = strtolower(pathinfo($base, PATHINFO_EXTENSION));
    return in_array($ext, ['php', 'js', 'css', 'json', 'html', 'htm', 'txt', 'md'], true);
}

function fu_bkroot(): string
{
    global $BKROOT;
    return $BKROOT;
}

/** 新建一个备份会话目录，返回 [id, dir]。 */
function fu_new_backup(string $note): array
{
    $id = date('Ymd-His') . '-' . bin2hex(random_bytes(3));
    $dir = fu_bkroot() . '/' . $id;
    @mkdir($dir, 0755, true);
    $manifest = ['id' => $id, 'time' => date('Y-m-d H:i:s'), 'note' => $note, 'items' => []];
    @file_put_contents($dir . '/manifest.json', json_encode($manifest, JSON_UNESCAPED_UNICODE | JSON_PRETTY_PRINT));
    return [$id, $dir];
}

/** 往备份会话 manifest 追加一条记录。 */
function fu_backup_record(string $bkdir, array $item): void
{
    $mp = $bkdir . '/manifest.json';
    $m = [];
    if (is_file($mp)) {
        $d = json_decode((string)file_get_contents($mp), true);
        if (is_array($d)) $m = $d;
    }
    if (!isset($m['items']) || !is_array($m['items'])) $m['items'] = [];
    $m['items'][] = $item;
    @file_put_contents($mp, json_encode($m, JSON_UNESCAPED_UNICODE | JSON_PRETTY_PRINT));
}

function fu_log(string $line): void
{
    global $BKROOT;
    $entry = date('Y-m-d H:i:s') . ' ' . ($_SERVER['REMOTE_ADDR'] ?? '-') . ' ' . $line . "\n";
    @file_put_contents($BKROOT . '/upload_log.jsonl', $entry, FILE_APPEND | LOCK_EX);
}

/** 清理旧备份目录，只保留最近 FU_KEEP_BACKUPS 个。 */
function fu_prune(): void
{
    $dirs = glob(fu_bkroot() . '/*', GLOB_ONLYDIR) ?: [];
    rsort($dirs);
    foreach (array_slice($dirs, FU_KEEP_BACKUPS) as $d) {
        $it = new RecursiveIteratorIterator(
            new RecursiveDirectoryIterator($d, FilesystemIterator::SKIP_DOTS),
            RecursiveIteratorIterator::CHILD_FIRST
        );
        foreach ($it as $f) {
            if ($f->isDir()) @rmdir($f->getPathname()); else @unlink($f->getPathname());
        }
        @rmdir($d);
    }
}

function fu_lint_php(string $path): ?string
{
    if (!function_exists('exec')) return null;
    $out = [];
    $rc = 0;
    @exec('php -l ' . escapeshellarg($path) . ' 2>&1', $out, $rc);
    if ($rc === 0) return null;
    $msg = trim(implode("\n", $out));
    if (function_exists('mb_substr')) $msg = mb_substr($msg, 0, 500);
    else $msg = substr($msg, 0, 500);
    return $msg !== '' ? $msg : 'php -l 返回非 0';
}

/** 把源文件写入目标：备份旧文件 → 原子替换 → 记录。返回 null 表示成功，否则错误文案。 */
function fu_install(string $docroot, string $rel, string $srcPath, string $origName, string $note, ?string &$bkId, ?string &$bkDir): ?string
{
    if (!fu_ext_ok($rel)) return '不允许的文件类型（只支持 php / js / css / json / html / htm / txt / md / .htaccess）';
    if (!is_file($srcPath)) return '找不到上传的临时文件';
    $size = (int)filesize($srcPath);
    if ($size <= 0) return '文件为空';
    if ($size > FU_MAX_FILE) return '文件超过 5MB 上限';

    $ext = strtolower(pathinfo($rel, PATHINFO_EXTENSION));
    if ($ext === 'php') {
        $lint = fu_lint_php($srcPath);
        if ($lint !== null) return 'PHP 语法检查未通过，未覆盖：' . $lint;
    }

    $target = $docroot . '/' . $rel;
    $dir = dirname($target);
    if (!is_dir($dir) && !@mkdir($dir, 0755, true)) return '无法创建目标目录';
    $realDir = realpath($dir);
    if ($realDir === false || strpos($realDir, $docroot) !== 0) return '目标路径越界';

    $existed = is_file($target);
    if ($existed) {
        if ($bkDir === null) {
            [$bkId, $bkDir] = fu_new_backup($note);
        }
        $bkFile = $bkDir . '/' . $rel;
        @mkdir(dirname($bkFile), 0755, true);
        if (!@copy($target, $bkFile)) return '备份原文件失败，已取消';
    }

    $tmpInDir = $target . '.imag_up_' . bin2hex(random_bytes(4));
    $ok = @move_uploaded_file_safe($srcPath, $tmpInDir);
    if (!$ok) {
        // restore 等非上传场景：copy
        $ok = @copy($srcPath, $tmpInDir);
    }
    if (!$ok) return '写入临时文件失败（目录可能不可写）';
    if (!@rename($tmpInDir, $target)) {
        @unlink($tmpInDir);
        return '替换目标文件失败';
    }
    @chmod($target, 0644);

    if ($bkDir !== null) {
        fu_backup_record($bkDir, [
            'path' => $rel,
            'action' => $existed ? 'update' : 'create',
            'existed' => $existed,
            'backup' => $existed ? $rel : '',
            'size' => $size,
            'sha256' => hash_file('sha256', $target),
            'time' => date('Y-m-d H:i:s'),
        ]);
    }
    fu_log(($existed ? 'UPDATE ' : 'CREATE ') . $rel . ' size=' . $size . ' backup=' . ($bkId ?? '-') . ' note=' . str_replace("\n", ' ', $note));
    return null;
}

/** move_uploaded_file 的安全封装：文件不是 HTTP 上传（如内部调用）时返回 false 交由 copy 兜底。 */
function move_uploaded_file_safe(string $tmp, string $dst): bool
{
    if (is_uploaded_file($tmp)) return @move_uploaded_file($tmp, $dst);
    return false;
}

function fu_err_text(int $code): string
{
    $map = [
        UPLOAD_ERR_INI_SIZE => '文件超过服务器上传大小限制',
        UPLOAD_ERR_FORM_SIZE => '文件超过表单大小限制',
        UPLOAD_ERR_PARTIAL => '文件只上传了一部分',
        UPLOAD_ERR_NO_FILE => '没有选择文件',
        UPLOAD_ERR_NO_TMP_DIR => '服务器缺少临时目录',
        UPLOAD_ERR_CANT_WRITE => '服务器写入临时文件失败',
        UPLOAD_ERR_EXTENSION => '上传被 PHP 扩展中断',
    ];
    return $map[$code] ?? ('上传失败（错误码 ' . $code . '）');
}

// ------------------------------------------------------------------ POST 处理

if ($_SERVER['REQUEST_METHOD'] === 'POST') {
    $msgs = [];
    if (!isset($_POST['csrf']) || !hash_equals($_SESSION['admin_csrf'], (string)$_POST['csrf'])) {
        fu_flash(['页面已过期，请重试。']);
        fu_redirect();
    }
    $do = (string)($_POST['do'] ?? '');

    if ($do === 'restore') {
        $bid = (string)($_POST['backup_id'] ?? '');
        $rel = fu_clean_rel((string)($_POST['rel'] ?? ''));
        if (!preg_match('/^\d{8}-\d{6}-[0-9a-f]{6}$/', $bid) || $rel === null) {
            fu_flash(['恢复参数不合法。']);
            fu_redirect();
        }
        $src = $BKROOT . '/' . $bid . '/' . $rel;
        $realSrc = realpath($src);
        if ($realSrc === false || strpos($realSrc, realpath($BKROOT)) !== 0 || !is_file($realSrc)) {
            fu_flash(['备份文件不存在：' . $bid . ' / ' . $rel]);
            fu_redirect();
        }
        $ext = strtolower(pathinfo($rel, PATHINFO_EXTENSION));
        if ($ext === 'php') {
            $lint = fu_lint_php($realSrc);
            if ($lint !== null) {
                fu_flash(['备份文件 PHP 语法校验未通过，已取消恢复：' . $lint]);
                fu_redirect();
            }
        }
        // 恢复前先把当前文件再备份一份
        $bkId = null; $bkDir = null;
        $tmp = sys_get_temp_dir() . '/imag_restore_' . bin2hex(random_bytes(4));
        if (!@copy($realSrc, $tmp)) {
            fu_flash(['读取备份文件失败。']);
            fu_redirect();
        }
        $note = '恢复前自动备份（恢复自 ' . $bid . '）';
        $err = fu_install($DOCROOT, $rel, $tmp, basename($rel), $note, $bkId, $bkDir);
        @unlink($tmp);
        if ($err !== null) fu_flash(['恢复失败：' . $err]);
        else fu_flash(['已恢复 ' . $rel . '（来自备份 ' . $bid . '）' . ($bkId ? '，恢复前版本已备份为 ' . $bkId : '')]);
        fu_prune();
        fu_redirect();
    }

    if ($do === 'single') {
        $rel = fu_clean_rel((string)($_POST['target'] ?? ''));
        $note = trim((string)($_POST['note'] ?? ''));
        if ($rel === null) {
            fu_flash(['目标路径不合法（示例：api/plugins.php 或 admin/foo.js）。']);
            fu_redirect();
        }
        if (!isset($_FILES['file']) || !is_array($_FILES['file']) || (int)$_FILES['file']['error'] !== UPLOAD_ERR_OK) {
            $code = (int)($_FILES['file']['error'] ?? UPLOAD_ERR_NO_FILE);
            fu_flash(['上传失败：' . fu_err_text($code)]);
            fu_redirect();
        }
        $bkId = null; $bkDir = null;
        $err = fu_install($DOCROOT, $rel, (string)$_FILES['file']['tmp_name'], (string)$_FILES['file']['name'], $note, $bkId, $bkDir);
        if ($err !== null) fu_flash(['上传失败（' . $rel . '）：' . $err]);
        else fu_flash(['已更新 ' . $rel . '（' . number_format((int)$_FILES['file']['size'] / 1024, 1) . ' KB）'
                     . ($bkId ? '，旧文件已备份为 ' . $bkId : '，新文件')]);
        fu_prune();
        fu_redirect();
    }

    if ($do === 'batch') {
        $dirRaw = trim((string)($_POST['dir'] ?? ''));
        $note = trim((string)($_POST['note'] ?? ''));
        $dir = '';
        if ($dirRaw !== '') {
            $dir = fu_clean_rel($dirRaw);
            if ($dir === null) {
                fu_flash(['目标目录不合法。']);
                fu_redirect();
            }
        }
        $files = $_FILES['files'] ?? null;
        if (!is_array($files) || !isset($files['name']) || !is_array($files['name'])) {
            fu_flash(['请选择要上传的文件。']);
            fu_redirect();
        }
        $bkId = null; $bkDir = null;
        $okCount = 0;
        $errs = [];
        foreach ($files['name'] as $i => $origName) {
            $origName = (string)$origName;
            if ($origName === '') continue;
            if ((int)$files['error'][$i] !== UPLOAD_ERR_OK) {
                $errs[] = $origName . '：' . fu_err_text((int)$files['error'][$i]);
                continue;
            }
            $base = basename(str_replace('\\', '/', $origName));
            if (!preg_match('/^[A-Za-z0-9_.\-]+$/', $base)) {
                $errs[] = $origName . '：文件名不合法';
                continue;
            }
            $rel = ($dir !== '' ? $dir . '/' : '') . $base;
            $err = fu_install($DOCROOT, $rel, (string)$files['tmp_name'][$i], $origName, $note, $bkId, $bkDir);
            if ($err !== null) $errs[] = $rel . '：' . $err;
            else $okCount++;
        }
        $msgs = [];
        if ($okCount > 0) $msgs[] = "已更新 {$okCount} 个文件" . ($bkId ? "，旧文件已备份为 {$bkId}" : '');
        foreach ($errs as $e) $msgs[] = '失败 ' . $e;
        if (!$msgs) $msgs[] = '没有可上传的文件';
        fu_flash($msgs);
        fu_prune();
        fu_redirect();
    }

    fu_flash(['未知操作。']);
    fu_redirect();
}

$flashes = fu_flash();

// 最近备份列表
$backups = [];
foreach (glob($BKROOT . '/*', GLOB_ONLYDIR) ?: [] as $d) {
    $mp = $d . '/manifest.json';
    if (!is_file($mp)) continue;
    $m = json_decode((string)file_get_contents($mp), true);
    if (is_array($m)) $backups[] = $m;
}
usort($backups, function ($a, $b) { return strcmp((string)($b['id'] ?? ''), (string)($a['id'] ?? '')); });
$backups = array_slice($backups, 0, 40);

$logLines = [];
$lp = $BKROOT . '/upload_log.jsonl';
if (is_file($lp)) {
    $all = file($lp, FILE_IGNORE_NEW_LINES | FILE_SKIP_EMPTY_LINES) ?: [];
    $logLines = array_reverse(array_slice($all, -20));
}
?>
<!doctype html>
<html lang="zh-CN">
<head>
  <meta charset="utf-8">
  <meta name="viewport" content="width=device-width, initial-scale=1">
  <title>iMag 后台 · 后端更新</title>
  <link rel="stylesheet" href="style.css">
  <style>
    .fu-grid { display:flex; gap:16px; flex-wrap:wrap; }
    .fu-grid > form { flex:1 1 320px; border:1px solid rgba(127,127,127,.25); border-radius:10px; padding:14px; }
    .fu-grid h3 { margin:0 0 8px; font-size:14px; }
    .fu-bk { border:1px solid rgba(127,127,127,.22); border-radius:10px; padding:10px 12px; margin-bottom:10px; }
    .fu-bk .meta { font-size:12px; opacity:.75; }
    .fu-bk code { font-size:12px; }
    .fu-msg { margin-bottom:10px; }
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
      <a href="file_update.php" class="active">后端更新</a>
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
      <h2>后端文件更新</h2>
      <p class="muted">
        直接上传覆盖 web 根目录下的文件（<code>/var/www/html</code>，宿主路径 <code>/opt/imag/Server/php</code>）。
        支持 <code>php / js / css / json / html / htm / txt / md / .htaccess</code>，单文件上限 5MB。
        覆盖前会自动备份旧文件到 <code>/opt/imag/Server/data/backups/backend/</code>（容器内 <code>/var/lib/imag-data/backups/backend/</code>）；
        PHP 文件会先做 <code>php -l</code> 语法检查，不通过不会覆盖；更新坏了可在下方备份列表一键恢复，或 SSH 手动恢复：
        <code>cp /opt/imag/Server/data/backups/backend/&lt;备份id&gt;/&lt;相对路径&gt; /opt/imag/Server/php/&lt;相对路径&gt;</code>
      </p>

      <?php foreach ($flashes as $f): ?>
        <div class="alert fu-msg"><?php echo fu_h($f); ?></div>
      <?php endforeach; ?>

      <div class="fu-grid">
        <form method="post" enctype="multipart/form-data">
          <h3>单个文件（指定目标路径）</h3>
          <input type="hidden" name="csrf" value="<?php echo fu_h($_SESSION['admin_csrf']); ?>">
          <input type="hidden" name="do" value="single">
          <p><label>目标路径（相对 web 根，如 <code>api/plugins.php</code>、<code>admin/foo.js</code>）</label><br>
            <input type="text" name="target" placeholder="api/example.php" required style="width:100%;" autocomplete="off"></p>
          <p><label>选择文件（上传后覆盖目标路径）</label><br>
            <input type="file" name="file" required></p>
          <p><label>备注（可选，写入备份记录）</label><br>
            <input type="text" name="note" maxlength="200" placeholder="例如：修复插件审核提示" style="width:100%;"></p>
          <button type="submit" class="btn">上传并替换</button>
        </form>

        <form method="post" enctype="multipart/form-data">
          <h3>批量上传（放到指定目录，按原文件名）</h3>
          <input type="hidden" name="csrf" value="<?php echo fu_h($_SESSION['admin_csrf']); ?>">
          <input type="hidden" name="do" value="batch">
          <p><label>目标目录（相对 web 根，留空 = 根目录；如 <code>admin</code>）</label><br>
            <input type="text" name="dir" placeholder="admin" style="width:100%;" autocomplete="off"></p>
          <p><label>选择多个文件（同名覆盖）</label><br>
            <input type="file" name="files[]" multiple required></p>
          <p><label>备注（可选）</label><br>
            <input type="text" name="note" maxlength="200" style="width:100%;"></p>
          <button type="submit" class="btn">批量上传并替换</button>
        </form>
      </div>
    </section>

    <section class="card">
      <h2>最近备份 <span class="badge"><?php echo count($backups); ?></span></h2>
      <?php if (!$backups): ?>
        <p class="muted">还没有备份记录。第一次覆盖已有文件时会自动创建。</p>
      <?php endif; ?>
      <?php foreach ($backups as $bk): $bid = (string)($bk['id'] ?? ''); ?>
        <div class="fu-bk">
          <div class="meta">
            <strong><?php echo fu_h($bid); ?></strong> · <?php echo fu_h($bk['time'] ?? ''); ?>
            <?php if (!empty($bk['note'])): ?> · <?php echo fu_h($bk['note']); ?><?php endif; ?>
          </div>
          <?php foreach (($bk['items'] ?? []) as $it): ?>
            <div style="display:flex;gap:10px;align-items:center;flex-wrap:wrap;margin-top:6px;">
              <code><?php echo fu_h($it['path'] ?? ''); ?></code>
              <span class="muted"><?php echo ($it['action'] ?? '') === 'create' ? '新增' : '覆盖'; ?>
                · <?php echo number_format(((int)($it['size'] ?? 0)) / 1024, 1); ?> KB
                · <?php echo fu_h($it['time'] ?? ''); ?></span>
              <?php if (!empty($it['existed']) && ($it['backup'] ?? '') !== ''): ?>
                <form method="post" style="display:inline;" onsubmit="return confirm('把 <?php echo fu_h($it['path']); ?> 恢复为备份 <?php echo fu_h($bid); ?> 的版本？当前文件会先自动再备份一份。');">
                  <input type="hidden" name="csrf" value="<?php echo fu_h($_SESSION['admin_csrf']); ?>">
                  <input type="hidden" name="do" value="restore">
                  <input type="hidden" name="backup_id" value="<?php echo fu_h($bid); ?>">
                  <input type="hidden" name="rel" value="<?php echo fu_h($it['backup']); ?>">
                  <button type="submit" class="btn">恢复此版本</button>
                </form>
              <?php endif; ?>
            </div>
          <?php endforeach; ?>
        </div>
      <?php endforeach; ?>

      <?php if ($logLines): ?>
        <details style="margin-top:12px;">
          <summary>最近操作日志</summary>
          <pre style="font-size:12px;white-space:pre-wrap;"><?php echo fu_h(implode("\n", $logLines)); ?></pre>
        </details>
      <?php endif; ?>
    </section>
  </main>
</body>
</html>
