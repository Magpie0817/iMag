<?php
if (session_status() === PHP_SESSION_NONE) session_start();
require_once __DIR__ . '/../config.php';
require_once __DIR__ . '/../lib/auth.php';

if (auth_logged_in()) {
    header('Location: overview.php');
    exit;
}

$error = '';
if ($_SERVER['REQUEST_METHOD'] === 'POST') {
    $pw = (string)($_POST['password'] ?? '');
    if ($pw !== '' && hash_equals((string)ADMIN_PASSWORD, $pw)) {
        $_SESSION['admin'] = true;
        header('Location: overview.php');
        exit;
    }
    $error = '密码错误';
}
?>
<!doctype html>
<html lang="zh-CN">
<head>
  <meta charset="utf-8">
  <meta name="viewport" content="width=device-width, initial-scale=1">
  <title>iMag 后台 · 登录</title>
  <link rel="stylesheet" href="style.css">
</head>
<body class="login-page">
  <form class="card login-card" method="post">
    <h1>iMag 后台</h1>
    <p class="muted">设备管理后台 · 发布更新 / 维护设备配置</p>
    <?php if ($error): ?><div class="alert"><?php echo htmlspecialchars($error); ?></div><?php endif; ?>
    <label>管理员密码</label>
    <input type="password" name="password" autofocus required>
    <button type="submit">登录</button>
  </form>
</body>
</html>
