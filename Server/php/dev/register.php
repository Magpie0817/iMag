<?php
/**
 * 开发者门户 · 注册（复用 iMag Passport 账号体系，同一张 users 表）
 * 注册完成即成为「社区开发者」：users.is_plugin_dev=1，头衔为空时授予「社区开发者」。
 */
require_once __DIR__ . '/common.php';

if (dev_user($pdo)) { header('Location: index.php'); exit; }

$err = '';
$old = ['username' => '', 'email' => '', 'display_name' => ''];

if ($_SERVER['REQUEST_METHOD'] === 'POST') {
    if (!dev_csrf_ok()) {
        $err = '页面已过期，请重试。';
    } else {
        $username = trim((string)($_POST['username'] ?? ''));
        $email    = trim((string)($_POST['email'] ?? ''));
        $display  = trim((string)($_POST['display_name'] ?? ''));
        $pwd      = (string)($_POST['password'] ?? '');
        $pwd2     = (string)($_POST['password2'] ?? '');
        $old = ['username' => $username, 'email' => $email, 'display_name' => $display];

        if (!preg_match('/^[A-Za-z0-9_.\-]{3,32}$/', $username)) $err = '用户名需为 3–32 位字母、数字、下划线、点或短横线。';
        elseif ($email !== '' && !filter_var($email, FILTER_VALIDATE_EMAIL)) $err = '邮箱格式不正确。';
        elseif (strlen($pwd) < 8 || strlen($pwd) > 128) $err = '密码长度需为 8–128 位。';
        elseif ($pwd !== $pwd2) $err = '两次输入的密码不一致。';
        else {
            try {
                $st = $pdo->prepare('SELECT id FROM users WHERE username = ? LIMIT 1');
                $st->execute([$username]);
                if ($st->fetch()) $err = '该用户名已被注册，请换一个或直接登录。';
            } catch (Throwable $e) { $err = '数据库暂时不可用。'; }
        }

        if ($err === '') {
            try {
                $hash = password_hash($pwd, PASSWORD_DEFAULT);
                $st = $pdo->prepare(
                    'INSERT INTO users (username, email, display_name, password_hash, status, created_at)
                     VALUES (?, ?, ?, ?, 1, NOW())'
                );
                $st->execute([$username, $email !== '' ? $email : null, $display, $hash]);
                $uid = (int)$pdo->lastInsertId();
                dev_grant_developer($pdo, $uid);
                $_SESSION['dev_uid'] = $uid;
                header('Location: index.php?welcome=1');
                exit;
            } catch (Throwable $e) {
                $err = '注册失败：' . $e->getMessage();
            }
        }
    }
}

dev_header($pdo, '注册');
?>
<div class="card" style="max-width:460px;margin:30px auto;">
  <h1>注册开发者账号</h1>
  <p class="muted">使用 iMag 账号体系（iMag Passport）注册，注册完成后自动获得「社区开发者」头衔，可在本后台上传插件、查看审核进度。</p>
  <?php if ($err !== ''): ?><div class="msg err"><?php echo dev_h($err); ?></div><?php endif; ?>
  <form method="post">
    <input type="hidden" name="csrf" value="<?php echo dev_h(dev_csrf()); ?>">
    <div class="field"><label>用户名 *（登录用，3–32 位字母/数字/._-）</label>
      <input type="text" name="username" value="<?php echo dev_h($old['username']); ?>" required maxlength="32" autofocus></div>
    <div class="field"><label>显示名称（可选）</label>
      <input type="text" name="display_name" value="<?php echo dev_h($old['display_name']); ?>" maxlength="32"></div>
    <div class="field"><label>邮箱（可选）</label>
      <input type="email" name="email" value="<?php echo dev_h($old['email']); ?>" maxlength="190"></div>
    <div class="field"><label>密码 *（至少 8 位）</label>
      <input type="password" name="password" required minlength="8" maxlength="128"></div>
    <div class="field"><label>确认密码 *</label>
      <input type="password" name="password2" required minlength="8" maxlength="128"></div>
    <button type="submit" class="btn primary" style="width:100%;">注册并成为社区开发者</button>
  </form>
  <p class="muted" style="margin-top:14px;text-align:center;">已有 iMag 账号？<a href="login.php">直接登录</a></p>
</div>
<?php dev_footer(); ?>
