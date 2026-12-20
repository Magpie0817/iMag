<?php
/** 开发者门户 · 登录（用 iMag 账号：用户名或邮箱 + 密码） */
require_once __DIR__ . '/common.php';

if (dev_user($pdo)) { header('Location: index.php'); exit; }

$err = '';
$login = '';
if ($_SERVER['REQUEST_METHOD'] === 'POST') {
    if (!dev_csrf_ok()) {
        $err = '页面已过期，请重试。';
    } else {
        $login = trim((string)($_POST['login'] ?? ''));
        $pwd = (string)($_POST['password'] ?? '');
        if ($login === '' || $pwd === '') {
            $err = '请输入账号和密码。';
        } else {
            try {
                $st = $pdo->prepare('SELECT * FROM users WHERE username = ? OR email = ? LIMIT 1');
                $st->execute([$login, $login]);
                $u = $st->fetch();
                if (!$u || !password_verify($pwd, (string)$u['password_hash'])) {
                    $err = '账号或密码错误。';
                } elseif ((int)$u['status'] !== 1) {
                    $err = '该账号已被封禁，无法登录开发者门户。';
                } else {
                    $_SESSION['dev_uid'] = (int)$u['id'];
                    // 已被后台授予开发者权限（can_developer / 管理员）的账号直接视为开发者，无需再注册
                    dev_sync_developer($pdo, $u);
                    try {
                        $pdo->prepare('UPDATE users SET last_login_at = NOW(), last_login_ip = ? WHERE id = ?')
                            ->execute([substr((string)($_SERVER['REMOTE_ADDR'] ?? ''), 0, 45), (int)$u['id']]);
                    } catch (Throwable $e) { }
                    header('Location: index.php');
                    exit;
                }
            } catch (Throwable $e) {
                $err = '数据库暂时不可用。';
            }
        }
    }
}

dev_header($pdo, '登录');
?>
<div class="card" style="max-width:420px;margin:30px auto;">
  <h1>登录开发者门户</h1>
  <p class="muted">用 iMag 账号登录；不是开发者也可以先登录，再到概览页注册成为「社区开发者」。</p>
  <?php if ($err !== ''): ?><div class="msg err"><?php echo dev_h($err); ?></div><?php endif; ?>
  <form method="post">
    <input type="hidden" name="csrf" value="<?php echo dev_h(dev_csrf()); ?>">
    <div class="field"><label>用户名或邮箱</label>
      <input type="text" name="login" value="<?php echo dev_h($login); ?>" required autofocus></div>
    <div class="field"><label>密码</label>
      <input type="password" name="password" required></div>
    <button type="submit" class="btn primary" style="width:100%;">登录</button>
  </form>
  <p class="muted" style="margin-top:14px;text-align:center;">还没有 iMag 账号？<a href="register.php">注册并成为社区开发者</a></p>
</div>
<?php dev_footer(); ?>
