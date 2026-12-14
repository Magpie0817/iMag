<?php
/**
 * 后台 · 账号管理动作
 *
 * POST only，需后台登录态。处理完重定向回 users.php，并把结果放在查询串里
 * （新建/重置的密码用 newuser / newpwd 带回，只在本次跳转显示一次）。
 */
if (session_status() === PHP_SESSION_NONE) session_start();
require_once __DIR__ . '/../lib/db.php';
require_once __DIR__ . '/../lib/auth.php';
auth_require_login();

if ($_SERVER['REQUEST_METHOD'] !== 'POST') {
    header('Location: users.php');
    exit;
}

function back(string $query): void
{
    header('Location: users.php' . ($query !== '' ? '?' . $query : ''));
    exit;
}

function rand_password(int $len = 12): string
{
    // 去掉容易混淆的 0/O/1/l/I
    $alphabet = 'ABCDEFGHJKMNPQRSTUVWXYZabcdefghijkmnpqrstuvwxyz23456789';
    $out = '';
    $max = strlen($alphabet) - 1;
    for ($i = 0; $i < $len; $i++) $out .= $alphabet[random_int(0, $max)];
    return $out;
}

$do = (string)($_POST['do'] ?? '');
$id = (int)($_POST['id'] ?? 0);

try {
    switch ($do) {

        case 'create': {
            $username = trim((string)($_POST['username'] ?? ''));
            $email    = trim((string)($_POST['email'] ?? ''));
            $password = (string)($_POST['password'] ?? '');

            if (!preg_match('/^[A-Za-z0-9_.\-]{3,32}$/', $username)) {
                back('err=' . urlencode('用户名需 3–32 位，仅字母/数字/_ . -'));
            }
            if ($password === '') $password = rand_password();
            if (strlen($password) < 8) {
                back('err=' . urlencode('密码至少 8 位'));
            }
            if ($email !== '' && !filter_var($email, FILTER_VALIDATE_EMAIL)) {
                back('err=' . urlencode('邮箱格式不正确'));
            }

            $stmt = $pdo->prepare('SELECT id FROM users WHERE username = ? LIMIT 1');
            $stmt->execute([$username]);
            if ($stmt->fetch()) back('err=' . urlencode('该用户名已存在'));

            $pdo->prepare(
                'INSERT INTO users (username, email, display_name, password_hash) VALUES (?, ?, ?, ?)'
            )->execute([$username, $email !== '' ? $email : null, $username,
                        password_hash($password, PASSWORD_DEFAULT)]);

            back('newuser=' . urlencode($username) . '&newpwd=' . urlencode($password));
        }

        case 'disable':
        case 'enable': {
            if ($id <= 0) back('err=' . urlencode('参数错误'));
            $status = $do === 'enable' ? 1 : 0;
            $pdo->prepare('UPDATE users SET status = ? WHERE id = ?')->execute([$status, $id]);

            // ★ 不要删除会话：客户端靠 token 反查到「账号已被禁用」才能立刻切到
            //   「已封禁」界面。删了会话只会得到 401 invalid_token，客户端会误判成
            //   「登录过期 / 连不上服务器」。所有接口在 api_require_active_user /
            //   require_active_user 里已经统一拦截 status != 1，留着会话没有安全风险。
            back('ok=' . urlencode($status === 1 ? '已启用该账号' : '已禁用该账号'));
        }

        case 'set_title': {
            if ($id <= 0) back('err=' . urlencode('参数错误'));

            $title = trim((string)($_POST['title'] ?? ''));
            $color = (string)($_POST['color'] ?? 'gold');
            if (!in_array($color, ['gold', 'blue', 'silver', 'red', 'green'], true)) $color = 'gold';
            if (strlen($title) > 48) back('err=' . urlencode('头衔最长 16 个汉字（48 字节）'));

            $pdo->prepare('UPDATE users SET title = ?, title_color = ? WHERE id = ?')
                ->execute([$title !== '' ? $title : null, $color, $id]);

            back('ok=' . urlencode($title === '' ? '已清除头衔' : '头衔已设为 ' . $title));
        }

        case 'rename': {
            if ($id <= 0) back('err=' . urlencode('参数错误'));

            $newId = trim((string)($_POST['newid'] ?? ''));
            if (!preg_match('/^[A-Za-z0-9_.\-]{3,32}$/', $newId)) {
                back('err=' . urlencode('新用户 ID 需 3–32 位，仅字母/数字/_ . -'));
            }

            $stmt = $pdo->prepare('SELECT id, username, display_name FROM users WHERE id = ? LIMIT 1');
            $stmt->execute([$id]);
            $u = $stmt->fetch();
            if (!$u) back('err=' . urlencode('账号不存在'));

            if ($newId === $u['username']) back('err=' . urlencode('新旧 ID 相同'));

            $stmt = $pdo->prepare('SELECT id FROM users WHERE username = ? AND id <> ? LIMIT 1');
            $stmt->execute([$newId, $id]);
            if ($stmt->fetch()) back('err=' . urlencode('该用户 ID 已被占用'));

            // 用户名(display_name) 是用户自助维护的独立字段：管理员改用户 ID 时
            // 只动 username，不要顺带把用户名一起改掉。
            $pdo->prepare('UPDATE users SET username = ? WHERE id = ?')->execute([$newId, $id]);

            back('ok=' . urlencode('用户 ID 已改为 ' . $newId));
        }

        case 'reset_password': {
            if ($id <= 0) back('err=' . urlencode('参数错误'));

            $stmt = $pdo->prepare('SELECT username FROM users WHERE id = ? LIMIT 1');
            $stmt->execute([$id]);
            $u = $stmt->fetch();
            if (!$u) back('err=' . urlencode('账号不存在'));

            $pwd = rand_password();
            $pdo->prepare('UPDATE users SET password_hash = ?, failed_attempts = 0, locked_until = NULL WHERE id = ?')
                ->execute([password_hash($pwd, PASSWORD_DEFAULT), $id]);

            // 重置密码后踢掉所有会话
            $pdo->prepare('DELETE FROM user_sessions WHERE user_id = ?')->execute([$id]);

            back('newpwd=' . urlencode($pwd) . '&ok=' . urlencode('已重置 ' . $u['username'] . ' 的密码'));
        }

        case 'delete': {
            if ($id <= 0) back('err=' . urlencode('参数错误'));
            $pdo->prepare('DELETE FROM user_sessions WHERE user_id = ?')->execute([$id]);
            $pdo->prepare('DELETE FROM users WHERE id = ?')->execute([$id]);
            back('ok=' . urlencode('账号已删除'));
        }

        case 'resolve_request': {
            if ($id <= 0) back('err=' . urlencode('参数错误'));
            $pdo->prepare('UPDATE password_reset_requests SET status = 1 WHERE id = ?')->execute([$id]);
            back('ok=' . urlencode('已标记为处理完成'));
        }

        // ===== 设为 / 取消管理员 =====
        // 管理员可直接接收任意普通用户发来的私信（无需加好友），且主页不展示其连接过的设备。
        case 'set_admin':
        case 'unset_admin': {
            if ($id <= 0) back('err=' . urlencode('参数错误'));
            $flag = $do === 'set_admin' ? 1 : 0;
            $pdo->prepare('UPDATE users SET is_admin = ? WHERE id = ?')->execute([$flag, $id]);
            back('ok=' . urlencode($flag === 1 ? '已赋予管理员权限' : '已取消管理员权限'));
        }

        // ===== 设为 / 取消开发者权限 =====
        // 只有被授权的账号才能在客户端打开「开发人员模式」（看到未完成的功能）。
        case 'set_developer':
        case 'unset_developer': {
            if ($id <= 0) back('err=' . urlencode('参数错误'));
            try { $pdo->exec('ALTER TABLE users ADD COLUMN can_developer TINYINT NOT NULL DEFAULT 0'); } catch (Throwable $e) { }
            $flag = $do === 'set_developer' ? 1 : 0;
            $pdo->prepare('UPDATE users SET can_developer = ? WHERE id = ?')->execute([$flag, $id]);
            back('ok=' . urlencode($flag === 1 ? '已允许该用户打开开发者模式' : '已关闭该用户的开发者权限'));
        }

        default:
            back('err=' . urlencode('未知操作'));
    }
} catch (Throwable $e) {
    back('err=' . urlencode('操作失败：' . $e->getMessage()));
}
