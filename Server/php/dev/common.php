<?php
/**
 * 开发者门户公共：会话、鉴权、CSRF、页面外壳。
 * 账号复用 iMag 账号（users / user_sessions 同一张表）。
 */
if (session_status() === PHP_SESSION_NONE) session_start();
require_once __DIR__ . '/../lib/db.php';
require_once __DIR__ . '/../lib/plugin_schema.php';

plugin_ensure_schema($pdo);

function dev_h($s): string
{
    return htmlspecialchars((string)$s, ENT_QUOTES, 'UTF-8');
}

/** 当前登录的开发者账号（未登录 / 被封禁返回 null）。 */
function dev_user(PDO $pdo): ?array
{
    static $cache = false;
    if ($cache !== false) return $cache;
    $cache = null;
    $uid = (int)($_SESSION['dev_uid'] ?? 0);
    if ($uid <= 0) return null;
    try {
        $st = $pdo->prepare('SELECT * FROM users WHERE id = ? AND status = 1 LIMIT 1');
        $st->execute([$uid]);
        $u = $st->fetch();
        if ($u) $cache = $u;
    } catch (Throwable $e) { }
    return $cache;
}

function dev_require_login(PDO $pdo): array
{
    $u = dev_user($pdo);
    if (!$u) {
        header('Location: login.php');
        exit;
    }
    return $u;
}

function dev_csrf(): string
{
    if (empty($_SESSION['dev_csrf'])) $_SESSION['dev_csrf'] = bin2hex(random_bytes(16));
    return $_SESSION['dev_csrf'];
}

function dev_csrf_ok(): bool
{
    return isset($_POST['csrf']) && hash_equals((string)($_SESSION['dev_csrf'] ?? ''), (string)$_POST['csrf']);
}

/** 成为社区开发者：置 is_plugin_dev，并在头衔为空时授予「社区开发者」（不覆盖管理员已有头衔）。 */
function dev_grant_developer(PDO $pdo, int $uid): void
{
    $pdo->prepare(
        "UPDATE users SET is_plugin_dev = 1,
                title_color = IF(title IS NULL OR title = '', 'green', title_color),
                title = IF(title IS NULL OR title = '', '社区开发者', title)
         WHERE id = ?"
    )->execute([$uid]);
}

function dev_strlen(string $s): int
{
    return function_exists('mb_strlen') ? mb_strlen($s, 'UTF-8') : strlen($s);
}

/** 按字符截断（不依赖 mbstring）。 */
function dev_cut(string $s, int $chars): string
{
    if ($chars <= 0) return '';
    if (function_exists('mb_substr')) return mb_substr($s, 0, $chars, 'UTF-8');
    if (preg_match_all('/./us', $s, $m)) return count($m[0]) > $chars ? implode('', array_slice($m[0], 0, $chars)) : $s;
    return substr($s, 0, $chars);
}

/** 是否已具备开发者身份：社区开发者 / 后台授予的开发者权限（can_developer）/ 管理员。 */
function dev_has_permission(array $u): bool
{
    return (int)($u['is_plugin_dev'] ?? 0) === 1
        || (int)($u['can_developer'] ?? 0) === 1
        || (int)($u['is_admin'] ?? 0) === 1;
}

/**
 * 后台已经标记为开发者（can_developer / 管理员）的账号，进开发者门户时自动补上
 * is_plugin_dev 与「社区开发者」头衔（头衔为空时才写），不需要再点「注册成为社区开发者」。
 * 返回最新的用户行。
 */
function dev_sync_developer(PDO $pdo, array $u): array
{
    if (!dev_has_permission($u) || (int)($u['is_plugin_dev'] ?? 0) === 1) return $u;
    try {
        dev_grant_developer($pdo, (int)$u['id']);
        $st = $pdo->prepare('SELECT * FROM users WHERE id = ? LIMIT 1');
        $st->execute([(int)$u['id']]);
        $fresh = $st->fetch();
        return $fresh ?: $u;
    } catch (Throwable $e) {
        return $u;
    }
}

function dev_display_name(array $u): string
{
    $d = trim((string)($u['display_name'] ?? ''));
    return $d !== '' ? $d : (string)$u['username'];
}

function dev_header(PDO $pdo, string $title, string $active = ''): void
{
    $u = dev_user($pdo);
    $name = $u ? dev_display_name($u) : '';
    $titleBadge = ($u && trim((string)($u['title'] ?? '')) !== '') ? (string)$u['title'] : '';
    ?>
<!doctype html>
<html lang="zh-CN">
<head>
  <meta charset="utf-8">
  <meta name="viewport" content="width=device-width, initial-scale=1">
  <title>iMag 开发者门户 · <?php echo dev_h($title); ?></title>
  <style>
    :root { --bg:#f5f6f8; --card:#fff; --text:#1c1c22; --muted:#666a76; --border:#dfe1e8; --accent:#0f6cbd; --ok:#0f7b0f; --warn:#9d5d00; --err:#c42b1c; }
    @media (prefers-color-scheme: dark) { :root { --bg:#1d1e22; --card:#292a30; --text:#f0f0f4; --muted:#a7a9b6; --border:#3c3d47; --accent:#60cdff; --ok:#6ccb5f; --warn:#f2b84b; --err:#ff7a70; } }
    * { box-sizing:border-box; }
    body { margin:0; background:var(--bg); color:var(--text); font:14px/1.6 "Segoe UI","Microsoft YaHei UI","Microsoft YaHei",sans-serif; }
    a { color:var(--accent); text-decoration:none; }
    .top { background:var(--card); border-bottom:1px solid var(--border); }
    .top-in { max-width:980px; margin:0 auto; padding:12px 20px; display:flex; align-items:center; gap:18px; flex-wrap:wrap; }
    .brand { font-weight:600; font-size:16px; }
    .nav { display:flex; gap:4px; flex:1; flex-wrap:wrap; }
    .nav a { padding:5px 10px; border-radius:6px; color:var(--muted); }
    .nav a:hover { background:rgba(127,127,127,.12); color:var(--text); }
    .nav a.on { background:rgba(15,108,189,.14); color:var(--accent); font-weight:500; }
    .who { color:var(--muted); font-size:13px; display:flex; align-items:center; gap:8px; }
    .tbadge { display:inline-block; padding:0 8px; border-radius:999px; font-size:11px; border:1px solid currentColor; color:var(--ok); }
    .wrap { max-width:980px; margin:0 auto; padding:20px; }
    .card { background:var(--card); border:1px solid var(--border); border-radius:12px; padding:18px 20px; margin-bottom:16px; }
    h1 { font-size:20px; margin:0 0 6px; font-weight:600; }
    h2 { font-size:16px; margin:0 0 10px; font-weight:600; }
    .muted { color:var(--muted); font-size:13px; }
    .row { display:flex; gap:12px; flex-wrap:wrap; }
    .field { display:flex; flex-direction:column; gap:4px; margin-bottom:12px; }
    .field label { font-size:12px; color:var(--muted); font-weight:500; }
    input[type=text], input[type=password], input[type=email], select, textarea {
      width:100%; padding:7px 10px; font:inherit; color:var(--text); background:var(--bg);
      border:1px solid var(--border); border-radius:6px; outline:none;
    }
    textarea { font-family:Consolas,"Cascadia Mono",monospace; font-size:12px; resize:vertical; }
    input:focus, select:focus, textarea:focus { border-color:var(--accent); }
    .btn { display:inline-flex; align-items:center; justify-content:center; min-height:32px; padding:5px 14px; border-radius:6px; font:inherit; font-size:13px; font-weight:500; cursor:pointer; border:1px solid var(--border); background:var(--bg); color:var(--text); }
    .btn.primary { background:var(--accent); border-color:var(--accent); color:#fff; }
    @media (prefers-color-scheme: dark) { .btn.primary { color:#0a1a24; } }
    .btn.danger { color:var(--err); }
    .msg { padding:9px 12px; border-radius:8px; border:1px solid var(--border); margin-bottom:14px; font-size:13px; }
    .msg.ok { border-color:var(--ok); color:var(--ok); }
    .msg.err { border-color:var(--err); color:var(--err); }
    .msg.warn { border-color:var(--warn); color:var(--warn); }
    table { width:100%; border-collapse:collapse; font-size:13px; }
    th, td { text-align:left; padding:8px 6px; border-bottom:1px solid var(--border); vertical-align:top; }
    th { color:var(--muted); font-weight:500; font-size:12px; }
    .badge { display:inline-block; padding:1px 8px; border-radius:999px; font-size:11px; border:1px solid var(--border); color:var(--muted); white-space:nowrap; }
    .badge.ok { color:var(--ok); border-color:currentColor; }
    .badge.warn { color:var(--warn); border-color:currentColor; }
    .badge.err { color:var(--err); border-color:currentColor; }
    .badge.info { color:var(--accent); border-color:currentColor; }
    code { font-family:Consolas,"Cascadia Mono",monospace; font-size:12px; background:rgba(127,127,127,.14); padding:1px 5px; border-radius:4px; }
    pre.code { background:rgba(127,127,127,.12); padding:10px 12px; border-radius:8px; overflow:auto; font-size:12px; font-family:Consolas,"Cascadia Mono",monospace; }
    details summary { cursor:pointer; color:var(--muted); }
    h3 { font-size:14px; margin:18px 0 8px; font-weight:600; }
    ul, ol { padding-left:22px; margin:8px 0; }
    li { margin:4px 0; }
    .steps li { margin:8px 0; }
    .dl-row { display:flex; gap:10px; flex-wrap:wrap; margin:12px 0 4px; }
    .dl-btn { display:inline-flex; flex-direction:column; gap:2px; padding:10px 14px; border:1px solid var(--border); border-radius:10px; background:var(--bg); color:var(--text); }
    .dl-btn strong { color:var(--accent); font-size:14px; }
    .dl-btn span { font-size:12px; color:var(--muted); }
    .toc { display:flex; flex-wrap:wrap; gap:6px 12px; font-size:13px; margin:8px 0 0; }
    .anchor { scroll-margin-top:14px; }
    .kv-note { font-size:12px; color:var(--muted); }
  </style>
</head>
<body>
  <header class="top">
    <div class="top-in">
      <div class="brand">iMag 插件开发者门户</div>
      <nav class="nav">
        <?php if ($u): ?>
        <a href="index.php" class="<?php echo $active === 'home' ? 'on' : ''; ?>">概览</a>
        <a href="upload.php" class="<?php echo $active === 'upload' ? 'on' : ''; ?>">上传插件</a>
        <?php endif; ?>
        <a href="guide.php" class="<?php echo $active === 'guide' ? 'on' : ''; ?>">快速入门</a>
      </nav>
      <?php if ($u): ?>
      <div class="who">
        <span><?php echo dev_h($name); ?></span>
        <?php if ($titleBadge !== ''): ?><span class="tbadge"><?php echo dev_h($titleBadge); ?></span><?php endif; ?>
        <a href="logout.php">退出</a>
      </div>
      <?php else: ?>
      <div class="who">
        <a href="login.php">登录</a>
        <a href="register.php">注册</a>
      </div>
      <?php endif; ?>
    </div>
  </header>
  <main class="wrap">
<?php
}

function dev_footer(): void
{
    ?>
  </main>
</body>
</html>
<?php
}
