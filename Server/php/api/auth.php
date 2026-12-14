<?php
/**
 * iMarth Passport 账号 API
 *
 *   POST /api/auth   {"action":"register", "username":"...", "password":"...", "email":"..."}
 *   POST /api/auth   {"action":"login",    "login":"邮箱/用户名/用户 ID", "password":"..."}
 *   POST /api/auth   {"action":"logout",   "token":"..."}
 *   POST /api/auth   {"action":"change_password", "token":"...", "oldPassword":"...", "newPassword":"..."}
 *   GET  /api/auth?action=me&token=...             （也支持 Authorization: Bearer <token>）
 *
 * 客户端按 /api/auth 调用（Apache rewrite 会补 .php），与 /api/update 等既有约定一致。
 * 密码用 password_hash()（bcrypt）存储；登录签发 64 位十六进制 token，默认 90 天有效。
 */
require_once __DIR__ . '/../lib/db.php';
require_once __DIR__ . '/../lib/activity.php';
header('Content-Type: application/json; charset=utf-8');
header('Access-Control-Allow-Origin: *');
header('Access-Control-Allow-Headers: Content-Type, Authorization');

// ---------- 自动建表（兼容已初始化的旧库，无需重跑 init.sql） ----------
$pdo->exec(
    'CREATE TABLE IF NOT EXISTS users (
        id              INT AUTO_INCREMENT PRIMARY KEY,
        username        VARCHAR(32)  NOT NULL UNIQUE,
        email           VARCHAR(190) NULL,
        display_name    VARCHAR(64)  NOT NULL DEFAULT \'\',
        password_hash   VARCHAR(255) NOT NULL,
        status          TINYINT      NOT NULL DEFAULT 1,
        failed_attempts INT          NOT NULL DEFAULT 0,
        locked_until    DATETIME     NULL,
        created_at      TIMESTAMP    DEFAULT CURRENT_TIMESTAMP,
        last_login_at   DATETIME     NULL,
        last_login_ip   VARCHAR(45)  NULL,
        exp             INT          NOT NULL DEFAULT 0,
        bio             VARCHAR(200) NOT NULL DEFAULT \'\',
        title           VARCHAR(32)  NULL,
        title_color     VARCHAR(16)  NOT NULL DEFAULT \'gold\'
    ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4'
);
$pdo->exec(
    'CREATE TABLE IF NOT EXISTS user_sessions (
        token       CHAR(64)    PRIMARY KEY,
        user_id     INT         NOT NULL,
        created_at  TIMESTAMP   DEFAULT CURRENT_TIMESTAMP,
        expires_at  DATETIME    NOT NULL,
        last_seen   DATETIME    NULL,
        ip          VARCHAR(45) NULL,
        ua          VARCHAR(190) NULL,
        KEY idx_user (user_id)
    ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4'
);

// 旧库补列（重复执行会抛错，忽略）
try { $pdo->exec('ALTER TABLE users ADD COLUMN exp INT NOT NULL DEFAULT 0'); } catch (Throwable $e) { }
try { $pdo->exec("ALTER TABLE users ADD COLUMN bio VARCHAR(200) NOT NULL DEFAULT ''"); } catch (Throwable $e) { }
try { $pdo->exec('ALTER TABLE users ADD COLUMN title VARCHAR(32) NULL'); } catch (Throwable $e) { }
try { $pdo->exec("ALTER TABLE users ADD COLUMN title_color VARCHAR(16) NOT NULL DEFAULT 'gold'"); } catch (Throwable $e) { }
// 先补 is_admin（下面给管理员默认授权时要用到），再补开发者权限
try { $pdo->exec('ALTER TABLE users ADD COLUMN is_admin TINYINT NOT NULL DEFAULT 0'); } catch (Throwable $e) { }
// 开发者权限（后台按用户单独授权后才能自行打开「开发人员模式」）；首次加列时管理员默认可用
try {
    $pdo->exec('ALTER TABLE users ADD COLUMN can_developer TINYINT NOT NULL DEFAULT 0');
    $pdo->exec('UPDATE users SET can_developer = 1 WHERE is_admin = 1');
} catch (Throwable $e) { }
// 客户端版本：请求头 X-Client-Version，登录时记一次；其余接口由 lib/api.php 统一维护
try { $pdo->exec('ALTER TABLE users ADD COLUMN client_version VARCHAR(32) NULL'); } catch (Throwable $e) { }
try { $pdo->exec('ALTER TABLE users ADD COLUMN client_version_at DATETIME NULL'); } catch (Throwable $e) { }

// ---------- 工具 ----------
const SESSION_DAYS   = 90;
const MAX_FAILED     = 8;      // 连续失败 8 次
const LOCK_MINUTES   = 15;     // 锁定 15 分钟

function out(int $code, array $data): void
{
    http_response_code($code);
    echo json_encode($data, JSON_UNESCAPED_UNICODE);
    exit;
}

function client_ip(): string
{
    return substr((string)($_SERVER['REMOTE_ADDR'] ?? ''), 0, 45);
}

/** 用户名：3–32 位，字母/数字/下划线/点/短横线。 */
function valid_username(string $u): bool
{
    return (bool)preg_match('/^[A-Za-z0-9_.\-]{3,32}$/', $u);
}

function valid_password(string $p): bool
{
    return strlen($p) >= 8 && strlen($p) <= 128;
}

function bearer_token(): string
{
    $h = $_SERVER['HTTP_AUTHORIZATION'] ?? '';
    if (stripos($h, 'Bearer ') === 0) return trim(substr($h, 7));
    return trim((string)($_GET['token'] ?? ''));
}

/** 校验 token 取用户（不看 status，用于区分「token 失效」与「账号被封禁」）。 */
function user_by_token_any(PDO $pdo, string $token): ?array
{
    if ($token === '' || strlen($token) < 32) return null;
    $stmt = $pdo->prepare(
        'SELECT u.* FROM user_sessions s JOIN users u ON u.id = s.user_id
         WHERE s.token = ? AND s.expires_at > NOW() LIMIT 1'
    );
    $stmt->execute([$token]);
    $row = $stmt->fetch();
    return $row ?: null;
}

/** 带 token 的请求统一鉴权：封禁回 403，客户端据此进入「已封禁」界面。 */
function require_active_user(PDO $pdo, string $token): array
{
    $u = user_by_token_any($pdo, $token);
    if ($u === null) out(401, ['error' => 'invalid_token', 'message' => '登录状态已失效，请重新登录']);
    if ((int)$u['status'] !== 1) {
        out(403, [
            'error'   => 'account_disabled',
            'message' => '该账号已被封禁，所有在线功能已暂停',
            'banned'  => true,
        ]);
    }
    $pdo->prepare('UPDATE user_sessions SET last_seen = NOW() WHERE token = ?')->execute([$token]);
    imag_touch_activity($pdo, (int)$u['id']);
    return $u;
}

/** 校验 token，返回用户行；无效返回 null。 */
function user_by_token(PDO $pdo, string $token): ?array
{
    if ($token === '' || strlen($token) < 32) return null;

    $stmt = $pdo->prepare(
        'SELECT u.* FROM user_sessions s
         JOIN users u ON u.id = s.user_id
         WHERE s.token = ? AND s.expires_at > NOW() LIMIT 1'
    );
    $stmt->execute([$token]);
    $row = $stmt->fetch();
    if (!$row) return null;

    if ((int)$row['status'] !== 1) return null;   // 已禁用

    $pdo->prepare('UPDATE user_sessions SET last_seen = NOW() WHERE token = ?')->execute([$token]);
    imag_touch_activity($pdo, (int)$row['id']);
    return $row;
}

function public_user(array $u): array
{
    $exp = (int)($u['exp'] ?? 0);
    return [
        'id'          => (int)$u['id'],
        'username'    => $u['username'],
        'displayName' => $u['display_name'] !== '' ? $u['display_name'] : $u['username'],
        'email'       => $u['email'],
        'exp'         => $exp,
        'level'       => intdiv($exp, 100) + 1,
        'bio'         => (string)($u['bio'] ?? ''),
        'title'       => (string)($u['title'] ?? ''),
        'titleColor'  => (string)($u['title_color'] ?? 'gold'),
        'createdAt'   => $u['created_at'] ?? null,
        'avatar'      => (string)($u['avatar'] ?? ''),
        'isAdmin'     => (int)($u['is_admin'] ?? 0) === 1,
        // 后台单独授权的「开发人员模式」开关；未授权时客户端不允许打开开发者模式
        'canDeveloper' => (int)($u['can_developer'] ?? 0) === 1,
    ];
}

// ---------- GET：查询当前账号 ----------
if ($_SERVER['REQUEST_METHOD'] === 'GET') {
    $action = (string)($_GET['action'] ?? 'me');
    if ($action !== 'me') out(400, ['error' => 'bad_action']);

    // 启动时客户端靠 /me 判断账号状态：封禁必须回 403，不能混成 401「登录过期」
    $u = require_active_user($pdo, bearer_token());
    out(200, ['ok' => true] + public_user($u));
}

if ($_SERVER['REQUEST_METHOD'] !== 'POST') out(405, ['error' => 'method_not_allowed']);

// ---------- POST ----------
$raw  = (string)file_get_contents('php://input');
$body = json_decode($raw, true);
if (!is_array($body)) out(400, ['error' => 'bad_payload']);

$action = (string)($body['action'] ?? '');

switch ($action) {

    // ===== 注册 =====
    case 'register': {
        // 两个独立字段：
        //   username     = 用户 ID（登录名 / 主页 @ 显示），注册后不可自行更改，仅管理员可改
        //   displayName  = 用户名（昵称），用户可在「我的账户」里随时自助修改
        // 旧客户端只传 username 时 display_name 回退成 username，保持兼容。
        $username    = trim((string)($body['username'] ?? ''));
        $displayName = trim((string)($body['displayName'] ?? ''));
        $password    = (string)($body['password'] ?? '');
        $email       = trim((string)($body['email'] ?? ''));

        if (!valid_username($username)) out(400, ['error' => 'bad_username', 'message' => '用户 ID 需 3–32 位，仅字母/数字/_ . -']);
        if ($displayName === '') $displayName = $username;
        // display_name 是 VARCHAR(64)（按字符计）。不依赖 mbstring，按字节做宽松兜底：
        // 正常输入已由客户端限制在 32 字符内；这里只拦明显恶意的超长串。
        if (strlen($displayName) > 256) out(400, ['error' => 'bad_display_name', 'message' => '用户名太长了']);
        if (!valid_password($password)) out(400, ['error' => 'bad_password', 'message' => '密码至少 8 位']);
        if ($email !== '' && !filter_var($email, FILTER_VALIDATE_EMAIL)) out(400, ['error' => 'bad_email', 'message' => '邮箱格式不正确']);

        $stmt = $pdo->prepare('SELECT id FROM users WHERE username = ? LIMIT 1');
        $stmt->execute([$username]);
        if ($stmt->fetch()) out(409, ['error' => 'username_taken', 'message' => '该用户 ID 已被占用']);

        // 用户 ID、昵称、邮箱三者都唯一，避免账号混淆 / 撞号
        $stmt = $pdo->prepare('SELECT id FROM users WHERE display_name = ? LIMIT 1');
        $stmt->execute([$displayName]);
        if ($stmt->fetch()) out(409, ['error' => 'display_name_taken', 'message' => '该昵称已被占用，请换一个']);

        if ($email !== '') {
            $stmt = $pdo->prepare('SELECT id FROM users WHERE email = ? LIMIT 1');
            $stmt->execute([$email]);
            if ($stmt->fetch()) out(409, ['error' => 'email_taken', 'message' => '该邮箱已被注册，请直接登录']);
        }

        $hash = password_hash($password, PASSWORD_DEFAULT);
        $pdo->prepare(
            'INSERT INTO users (username, email, display_name, password_hash) VALUES (?, ?, ?, ?)'
        )->execute([$username, $email !== '' ? $email : null, $displayName, $hash]);

        out(200, [
            'ok'          => true,
            'id'          => (int)$pdo->lastInsertId(),
            'username'    => $username,
            'displayName' => $displayName,
        ]);
    }

    // ===== 登录：邮箱 / 用户名(display_name) / 用户 ID(username) 都可以 =====
    case 'login': {
        // 新客户端传 login，旧客户端仍传 username，两者都兼容。
        $identifier = trim((string)($body['login'] ?? $body['username'] ?? ''));
        $password   = (string)($body['password'] ?? '');

        if ($identifier === '' || $password === '') out(400, ['error' => 'bad_payload', 'message' => '请填写账号与密码']);

        // 优先级：用户 ID > 邮箱 > 用户名。昵称允许重复，取 id 最小的那个账号。
        // 列名来自下面的白名单常量，绝不拼接用户输入，避免 SQL 注入。
        $u = null;
        foreach (['username', 'email', 'display_name'] as $col) {
            $stmt = $pdo->prepare('SELECT * FROM users WHERE ' . $col . ' = ? ORDER BY id ASC LIMIT 1');
            $stmt->execute([$identifier]);
            $row = $stmt->fetch();
            if ($row) { $u = $row; break; }
        }

        // 统一错误信息，避免暴露"用户是否存在"
        if (!$u) out(401, ['error' => 'bad_credentials', 'message' => '账号或密码不正确']);

        if ((int)$u['status'] !== 1) {
            out(403, [
                'error'   => 'account_disabled',
                'message' => '该账号已被封禁，所有在线功能已暂停',
                'banned'  => true,
            ]);
        }

        if (!empty($u['locked_until']) && strtotime($u['locked_until']) > time()) {
            out(429, ['error' => 'too_many_attempts', 'message' => '尝试次数过多，请稍后再试']);
        }

        if (!password_verify($password, $u['password_hash'])) {
            $failed = (int)$u['failed_attempts'] + 1;
            if ($failed >= MAX_FAILED) {
                $pdo->prepare('UPDATE users SET failed_attempts = 0, locked_until = DATE_ADD(NOW(), INTERVAL ? MINUTE) WHERE id = ?')
                    ->execute([LOCK_MINUTES, $u['id']]);
            } else {
                $pdo->prepare('UPDATE users SET failed_attempts = ? WHERE id = ?')->execute([$failed, $u['id']]);
            }
            out(401, ['error' => 'bad_credentials', 'message' => '账号或密码不正确']);
        }

        // 登录成功：清失败计数、签发 token
        $token = bin2hex(random_bytes(32));
        $pdo->prepare('UPDATE users SET failed_attempts = 0, locked_until = NULL, last_login_at = NOW(), last_login_ip = ? WHERE id = ?')
            ->execute([client_ip(), $u['id']]);

        // 顺带记下这次登录用的客户端版本（旧版本出问题时能直接看出是谁在用）
        $clientVer = trim((string)($_SERVER['HTTP_X_CLIENT_VERSION'] ?? ''));
        if ($clientVer !== '') {
            $clientVer = substr($clientVer, 0, 32);
            $pdo->prepare('UPDATE users SET client_version = ?, client_version_at = NOW() WHERE id = ?')
                ->execute([$clientVer, $u['id']]);
        }

        $pdo->prepare('DELETE FROM user_sessions WHERE user_id = ? AND expires_at < NOW()')->execute([$u['id']]);
        $pdo->prepare('INSERT INTO user_sessions (token, user_id, expires_at, last_seen, ip, ua) VALUES (?, ?, DATE_ADD(NOW(), INTERVAL ? DAY), NOW(), ?, ?)')
            ->execute([$token, $u['id'], SESSION_DAYS, client_ip(), substr((string)($_SERVER['HTTP_USER_AGENT'] ?? ''), 0, 190)]);

        out(200, ['ok' => true, 'token' => $token, 'expiresInDays' => SESSION_DAYS] + public_user($u));
    }

    // ===== 注销 =====
    case 'logout': {
        $token = trim((string)($body['token'] ?? bearer_token()));
        if ($token !== '') $pdo->prepare('DELETE FROM user_sessions WHERE token = ?')->execute([$token]);
        out(200, ['ok' => true]);
    }

    // ===== 改密码 =====
    case 'change_password': {
        $u = require_active_user($pdo, trim((string)($body['token'] ?? bearer_token())));

        $old = (string)($body['oldPassword'] ?? '');
        $new = (string)($body['newPassword'] ?? '');
        if (!password_verify($old, $u['password_hash'])) out(401, ['error' => 'bad_old_password', 'message' => '原密码不正确']);
        if (!valid_password($new)) out(400, ['error' => 'bad_password', 'message' => '新密码至少 8 位']);

        $pdo->prepare('UPDATE users SET password_hash = ? WHERE id = ?')
            ->execute([password_hash($new, PASSWORD_DEFAULT), $u['id']]);

        // 改密后让其它设备的会话失效
        $pdo->prepare('DELETE FROM user_sessions WHERE user_id = ?')->execute([$u['id']]);
        out(200, ['ok' => true, 'message' => '密码已更新，请重新登录']);
    }

    default:
        out(400, ['error' => 'unknown_action']);
}
