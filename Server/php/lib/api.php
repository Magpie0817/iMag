<?php
/**
 * API 公共工具：输出、鉴权、表结构自愈。
 * 供 api/account.php 使用；api/auth.php 保持自己的一份实现（互不影响）。
 */
require_once __DIR__ . '/../config.php';
require_once __DIR__ . '/activity.php';

const ACCOUNT_SESSION_DAYS = 90;

function api_out(int $code, array $data): void
{
    // 输出前清空所有缓冲：任何一个 include 文件的 BOM、一行 PHP 提示、
    // 一段调试用的 var_dump，都会排在 JSON 前面。客户端拿到的第一个字符
    // 不是 '{' 就直接解析失败（报 '<' is an invalid start of a value），
    // 表现为「接口明明跑通了，客户端却全部报连接失败」。
    while (ob_get_level() > 0) ob_end_clean();

    http_response_code($code);
    header('Content-Type: application/json; charset=utf-8');
    echo json_encode($data, JSON_UNESCAPED_UNICODE);
    exit;
}

function api_ip(): string
{
    return substr((string)($_SERVER['REMOTE_ADDR'] ?? ''), 0, 45);
}

/**
 * 按「字符」截断文本。
 *
 * PHP 的 substr() 是字节级操作：对一个汉字会切在 3 字节中间，留下半截 UTF-8。
 * 这样的字符串写进 utf8mb4 列时，MySQL 会连同破损的尾巴一起丢掉 —— 表现就是
 * 「多行简介保存后只剩第一行，后面是空白」。所以凡是要落库的用户文本，
 * 都必须走这里，而不是 substr()。
 *
 * 优先 mbstring；裸 PHP 部署没装时用正则按 UTF-8 字符切；正则也失败（真的是
 * 非法字节流）时退回字节截断，但会退到最后一个完整字符的边界。
 */
function api_cut_text(string $s, int $chars): string
{
    if ($chars <= 0 || $s === '') return '';
    if (function_exists('mb_substr')) return mb_substr($s, 0, $chars, 'UTF-8');

    if (preg_match_all('/./us', $s, $m) && is_array($m[0])) {
        return count($m[0]) > $chars ? implode('', array_slice($m[0], 0, $chars)) : $s;
    }

    $cut = substr($s, 0, $chars);
    // 0x80-0xBF 是 UTF-8 的续字节：落在末尾说明切开了字符，往回退到边界
    while ($cut !== '' && preg_match('/[\x80-\xBF]$/', $cut)) $cut = substr($cut, 0, -1);
    return $cut;
}

/** 文本的字符数（与 api_cut_text 的口径一致）。 */
function api_text_len(string $s): int
{
    if ($s === '') return 0;
    if (function_exists('mb_strlen')) return mb_strlen($s, 'UTF-8');
    if (preg_match_all('/./us', $s, $m) && is_array($m[0])) return count($m[0]);
    return strlen($s);
}

/**
 * 统一多行文本的换行符。
 * WinUI 的 TextBox 会吐出单独的 \r，网页端习惯 \r\n，数据库里存 \n ——
 * 混着存会让不同端的显示/再次编辑出现空行错位。
 */
function api_normalize_newlines(string $s): string
{
    return str_replace(["\r\n", "\r"], "\n", $s);
}

function api_bearer(): string
{
    $h = $_SERVER['HTTP_AUTHORIZATION'] ?? '';
    if (stripos($h, 'Bearer ') === 0) return trim(substr($h, 7));
    return trim((string)($_GET['token'] ?? ''));
}

/** 校验 token 取用户（不管 status，用于区分「token 失效」与「账号被封禁」）。无效返回 null。 */
function api_user_by_token_any(PDO $pdo, string $token): ?array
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

/** 校验 token 取用户；无效返回 null。 */
function api_user_by_token(PDO $pdo, string $token): ?array
{
    $row = api_user_by_token_any($pdo, $token);
    if (!$row || (int)$row['status'] !== 1) return null;

    $pdo->prepare('UPDATE user_sessions SET last_seen = NOW() WHERE token = ?')->execute([$token]);
    imag_touch_activity($pdo, (int)$row['id']);
    api_track_client_version($pdo, $row);
    return $row;
}

/**
 * 所有账号接口的统一鉴权：
 *  - token 无效            → 401 invalid_token
 *  - token 有效但账号被封禁 → 403 account_disabled（客户端据此立刻进入「已封禁」）
 * 封禁时**不再**返回 401，否则客户端只会当成「登录过期 / 连不上服务器」。
 */
function api_require_active_user(PDO $pdo, ?string $token = null): array
{
    $token = trim((string)($token ?? api_bearer()));
    $u = api_user_by_token_any($pdo, $token);
    if ($u === null) api_out(401, ['error' => 'invalid_token', 'message' => '登录状态已失效，请重新登录']);
    if ((int)$u['status'] !== 1) {
        api_out(403, [
            'error'   => 'account_disabled',
            'message' => '该账号已被封禁，所有在线功能已暂停',
            'banned'  => true,
        ]);
    }
    $pdo->prepare('UPDATE user_sessions SET last_seen = NOW() WHERE token = ?')->execute([$token]);
    imag_touch_activity($pdo, (int)$u['id']);
    api_track_client_version($pdo, $u);
    return $u;
}

/**
 * 记录调用方使用的客户端版本（请求头 X-Client-Version）。
 *
 * 只在版本与库里不同时写一次：客户端会按秒级频率轮询若干接口，
 * 每次都 UPDATE users 会把这张表打成写入热点。
 */
function api_track_client_version(PDO $pdo, array $u): void
{
    $ver = trim((string)($_SERVER['HTTP_X_CLIENT_VERSION'] ?? ''));
    if ($ver === '') return;
    $ver = function_exists('mb_substr') ? mb_substr($ver, 0, 32) : substr($ver, 0, 32);

    if ((string)($u['client_version'] ?? '') === $ver) return;

    try {
        $pdo->prepare('UPDATE users SET client_version = ?, client_version_at = NOW() WHERE id = ?')
            ->execute([$ver, (int)$u['id']]);
    } catch (Throwable $e) { }
}

/**
 * 用户对外可见字段。
 * $forOthers = true 时用于「别人看我的主页」：去掉邮箱与任何可用于定位设备的信息。
 */
function api_public_user(array $u, bool $forOthers = false): array
{
    $exp = (int)($u['exp'] ?? 0);
    $data = [
        'id'          => (int)$u['id'],
        'username'    => $u['username'],
        'displayName' => ($u['display_name'] ?? '') !== '' ? $u['display_name'] : $u['username'],
        'exp'         => $exp,
        'level'       => intdiv($exp, 100) + 1,
        'bio'         => (string)($u['bio'] ?? ''),
        'title'       => (string)($u['title'] ?? ''),
        'titleColor'  => (string)($u['title_color'] ?? 'gold'),
        'createdAt'   => $u['created_at'] ?? null,
        'devicePublic' => (int)($u['device_public'] ?? 1) === 1,
        'avatar'      => (string)($u['avatar'] ?? ''),
        'lastActive'  => ($u['last_active'] ?? null),
        // Unix 时间戳：客户端按本地时区渲染，避免服务器时区与客户端不一致时差几个小时
        'lastActiveTs' => !empty($u['last_active']) ? strtotime((string)$u['last_active']) : null,
        'allowFriendRequests' => (int)($u['allow_friend_requests'] ?? 1) === 1,
        'isAdmin'     => (int)($u['is_admin'] ?? 0) === 1,
        // 该用户最近一次请求携带的客户端版本（供排查「是不是旧版本导致的问题」）
        'clientVersion' => (string)($u['client_version'] ?? ''),
    ];
    if (!$forOthers) {
        $data['email'] = $u['email'];
        $data['clientVersionAt'] = $u['client_version_at'] ?? null;
        // 是否允许该用户自行打开「开发人员模式」（后台按用户单独授权）；只回给自己，不对外泄露
        $data['canDeveloper'] = (int)($u['can_developer'] ?? 0) === 1;
    }
    return $data;
}

/** 加入天数（按自然日计算，注册当天算 1 天）。 */
function api_joined_days(?string $createdAt): int
{
    if (!$createdAt) return 0;
    $t = strtotime($createdAt);
    if ($t === false) return 0;
    $days = (int)floor((time() - $t) / 86400) + 1;
    return max(1, $days);
}

/** 表结构自愈：在旧库上补列 / 建表。失败静默（列已存在时 ALTER 会抛错）。 */
function api_ensure_schema(PDO $pdo): void
{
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
            last_login_ip   VARCHAR(45)  NULL
        ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4'
    );

    // 经验值列（旧库没有就补上）
    try { $pdo->exec('ALTER TABLE users ADD COLUMN exp INT NOT NULL DEFAULT 0'); } catch (Throwable $e) { }

    // 客户端版本：每次请求带 X-Client-Version，服务端只在变化时更新
    try { $pdo->exec('ALTER TABLE users ADD COLUMN client_version VARCHAR(32) NULL'); } catch (Throwable $e) { }
    try { $pdo->exec('ALTER TABLE users ADD COLUMN client_version_at DATETIME NULL'); } catch (Throwable $e) { }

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

    // 账号下连接过的设备（用于「忘记密码」验证与统计）
    $pdo->exec(
        'CREATE TABLE IF NOT EXISTS user_devices (
            id           INT AUTO_INCREMENT PRIMARY KEY,
            user_id      INT NOT NULL,
            udid         VARCHAR(64)  NOT NULL,
            serial       VARCHAR(64)  NULL,
            ios_version  VARCHAR(32)  NULL,
            product_type VARCHAR(32)  NULL,
            first_seen   DATETIME     DEFAULT CURRENT_TIMESTAMP,
            last_seen    DATETIME     DEFAULT CURRENT_TIMESTAMP,
            UNIQUE KEY uniq_user_udid (user_id, udid),
            KEY idx_user (user_id)
        ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4'
    );

    // 个人简介 / 头衔（头衔由管理员在后台授予，颜色 gold|blue|silver|red|green）
    try { $pdo->exec("ALTER TABLE users ADD COLUMN bio VARCHAR(200) NOT NULL DEFAULT ''"); } catch (Throwable $e) { }
    try { $pdo->exec("ALTER TABLE users ADD COLUMN title VARCHAR(32) NULL"); } catch (Throwable $e) { }
    try { $pdo->exec("ALTER TABLE users ADD COLUMN title_color VARCHAR(16) NOT NULL DEFAULT 'gold'"); } catch (Throwable $e) { }
    // 对外展示开关：1 = 别人查看我的主页时能看到我的设备卡片；0 = 隐藏
    try { $pdo->exec('ALTER TABLE users ADD COLUMN device_public TINYINT NOT NULL DEFAULT 1'); } catch (Throwable $e) { }

    // 设备连接次数（「我的设备」展示用：至少连接过 3 次）
    try { $pdo->exec('ALTER TABLE user_devices ADD COLUMN connect_count INT NOT NULL DEFAULT 0'); } catch (Throwable $e) { }
    // ECID（设备详情弹窗展示）
    try { $pdo->exec('ALTER TABLE user_devices ADD COLUMN ecid VARCHAR(32) NULL'); } catch (Throwable $e) { }
    // 存储容量（如 16GB / 128GB / 1TB，账号「我的设备」展示）
    try { $pdo->exec('ALTER TABLE user_devices ADD COLUMN capacity VARCHAR(16) NULL'); } catch (Throwable $e) { }
    // 单台设备是否对外隐藏：1 = 别人（包括好友）看不到这一台，自己仍然能看到
    try { $pdo->exec('ALTER TABLE user_devices ADD COLUMN is_hidden TINYINT NOT NULL DEFAULT 0'); } catch (Throwable $e) { }

    // 忘记密码申请单（设备不足时由用户提交联系方式，管理员后台处理）
    $pdo->exec(
        'CREATE TABLE IF NOT EXISTS password_reset_requests (
            id         INT AUTO_INCREMENT PRIMARY KEY,
            username   VARCHAR(32)  NOT NULL,
            contact    VARCHAR(190) NOT NULL,
            message    VARCHAR(500) NULL,
            status     TINYINT      NOT NULL DEFAULT 0,
            created_at TIMESTAMP    DEFAULT CURRENT_TIMESTAMP,
            ip         VARCHAR(45)  NULL,
            KEY idx_status (status)
        ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4'
    );

    // 封禁申诉单：被封禁账号仍可提交（这是唯一保留的在线入口），管理员在后台处理
    $pdo->exec(
        'CREATE TABLE IF NOT EXISTS account_appeals (
            id         INT AUTO_INCREMENT PRIMARY KEY,
            user_id    INT NOT NULL,
            username   VARCHAR(32)  NOT NULL,
            reason     VARCHAR(600) NOT NULL DEFAULT \'\',
            status     TINYINT      NOT NULL DEFAULT 0,
            created_at TIMESTAMP    DEFAULT CURRENT_TIMESTAMP,
            handled_at DATETIME     NULL,
            KEY idx_status (status),
            KEY idx_user (user_id)
        ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4'
    );

    // 经验流水（同一天同一事件同一目标只记一次，靠 uniq_key 去重）
    $pdo->exec(
        'CREATE TABLE IF NOT EXISTS exp_logs (
            id         INT AUTO_INCREMENT PRIMARY KEY,
            user_id    INT NOT NULL,
            event      VARCHAR(32) NOT NULL,
            amount     INT NOT NULL,
            ref        VARCHAR(64) NOT NULL DEFAULT \'\',
            uniq_key   VARCHAR(140) NOT NULL,
            created_at TIMESTAMP DEFAULT CURRENT_TIMESTAMP,
            UNIQUE KEY uniq_key (uniq_key),
            KEY idx_user (user_id)
        ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4'
    );

    // ===== 社交功能所需字段与表（头像 / 好友 / 通知 / 活跃时间） =====

    // 头像文件名（不带路径，客户端用 {ApiRoot}/uploads/avatars/<file> 拼完整地址）。
    // 空 = 使用默认头像。
    try { $pdo->exec('ALTER TABLE users ADD COLUMN avatar VARCHAR(64) NULL'); } catch (Throwable $e) { }
    // 是否允许别人向自己发好友申请（1 = 允许，0 = 关闭）。默认允许。
    try { $pdo->exec('ALTER TABLE users ADD COLUMN allow_friend_requests TINYINT NOT NULL DEFAULT 1'); } catch (Throwable $e) { }
    // 最后活跃时间（客户端每分钟上报一次）。好友之间互相可见对方该值。
    try { $pdo->exec('ALTER TABLE users ADD COLUMN last_active DATETIME NULL'); } catch (Throwable $e) { }

    // 好友关系（双向，规范化成 user_a < user_b 存储一条）。
    $pdo->exec(
        'CREATE TABLE IF NOT EXISTS friends (
            user_a         INT NOT NULL,
            user_b         INT NOT NULL,
            created_at     TIMESTAMP DEFAULT CURRENT_TIMESTAMP,
            last_active_a  DATETIME NULL,
            last_active_b  DATETIME NULL,
            PRIMARY KEY (user_a, user_b),
            KEY idx_a (user_a),
            KEY idx_b (user_b)
        ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4'
    );

    // 好友申请：status 0=待处理 1=已接受 2=已拒绝 3=已屏蔽。
    // 同一对 (from,to) 只保留一条待处理申请，避免重复刷屏。
    $pdo->exec(
        'CREATE TABLE IF NOT EXISTS friend_requests (
            id         INT AUTO_INCREMENT PRIMARY KEY,
            from_user  INT NOT NULL,
            to_user    INT NOT NULL,
            message    VARCHAR(200) NOT NULL DEFAULT \'\',
            status     TINYINT NOT NULL DEFAULT 0,
            created_at TIMESTAMP DEFAULT CURRENT_TIMESTAMP,
            handled_at DATETIME NULL,
            UNIQUE KEY uniq_pair (from_user, to_user),
            KEY idx_to (to_user, status)
        ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4'
    );

    // 屏蔽：blocker 屏蔽了 blocked。被屏蔽者永远无法再向 blocker 发好友申请。
    $pdo->exec(
        'CREATE TABLE IF NOT EXISTS blocks (
            blocker    INT NOT NULL,
            blocked    INT NOT NULL,
            created_at TIMESTAMP DEFAULT CURRENT_TIMESTAMP,
            PRIMARY KEY (blocker, blocked),
            KEY idx_blocked (blocked)
        ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4'
    );

    // 通知：user_id 为接收者。type 目前用于好友申请 / 申请结果。
    $pdo->exec(
        'CREATE TABLE IF NOT EXISTS notifications (
            id         INT AUTO_INCREMENT PRIMARY KEY,
            user_id    INT NOT NULL,
            type       VARCHAR(32) NOT NULL,
            payload    TEXT NULL,
            is_read    TINYINT NOT NULL DEFAULT 0,
            created_at TIMESTAMP DEFAULT CURRENT_TIMESTAMP,
            KEY idx_user (user_id, is_read)
        ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4'
    );

    // 管理员标记：被赋予管理员的账号可接收普通用户直接发来的私信（无需加好友）。
    try { $pdo->exec('ALTER TABLE users ADD COLUMN is_admin TINYINT NOT NULL DEFAULT 0'); } catch (Throwable $e) { }

    // 开发者权限：只有后台单独授权的账号才能自行打开「开发人员模式」（显示未完成功能）。
    // 首次加列时把管理员一并设为可用，避免升级后连管理员都打不开开发者模式。
    try {
        $pdo->exec('ALTER TABLE users ADD COLUMN can_developer TINYINT NOT NULL DEFAULT 0');
        $pdo->exec('UPDATE users SET can_developer = 1 WHERE is_admin = 1');
    } catch (Throwable $e) { }

    // 私信：from_user 发送者，to_user 接收管理员。content 为消息正文。
    $pdo->exec(
        'CREATE TABLE IF NOT EXISTS messages (
            id         INT AUTO_INCREMENT PRIMARY KEY,
            from_user  INT NOT NULL,
            to_user    INT NOT NULL,
            content    TEXT NOT NULL,
            is_read    TINYINT NOT NULL DEFAULT 0,
            created_at TIMESTAMP DEFAULT CURRENT_TIMESTAMP,
            KEY idx_to (to_user, is_read),
            KEY idx_from (from_user)
        ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4'
    );
}

/** 头像存储目录（位于 docroot 内，web 可直接访问）。*/
function api_avatar_dir(): string
{
    // 本文件在 Server/php/lib，uploads 放在 Server/php/uploads
    return dirname(__DIR__) . '/uploads/avatars';
}

/** 把存储的头像文件名拼成完整可访问 URL（无头像时返回空串）。*/
function api_avatar_url(?string $filename): string
{
    if (!$filename) return '';
    $base = rtrim(BASE_URL !== '' ? BASE_URL : '', '/');
    return $base . '/uploads/avatars/' . rawurlencode($filename);
}

/**
 * 计算当前用户与目标用户的好友关系。
 * 返回 friends / pending_out(我发出的待处理) / pending_in(我收到的待处理) /
 *       blocked(我把对方屏蔽了) / blocked_by(对方把我屏蔽了) / none。
 */
function api_friend_status(PDO $pdo, int $meId, int $otherId): string
{
    $stmt = $pdo->prepare('SELECT 1 FROM friends WHERE user_a = ? AND user_b = ?');
    $lo = min($meId, $otherId);
    $hi = max($meId, $otherId);
    $stmt->execute([$lo, $hi]);
    if ($stmt->fetch()) return 'friends';

    $stmt = $pdo->prepare('SELECT status FROM friend_requests WHERE from_user = ? AND to_user = ? ORDER BY id DESC LIMIT 1');
    $stmt->execute([$meId, $otherId]);
    if ($r = $stmt->fetch()) {
        if ((int)$r['status'] === 0) return 'pending_out';
        if ((int)$r['status'] === 3) return 'blocked_by';   // 对方曾把我屏蔽
    }

    $stmt = $pdo->prepare('SELECT status FROM friend_requests WHERE from_user = ? AND to_user = ? ORDER BY id DESC LIMIT 1');
    $stmt->execute([$otherId, $meId]);
    if ($r = $stmt->fetch()) {
        if ((int)$r['status'] === 0) return 'pending_in';
    }

    $stmt = $pdo->prepare('SELECT 1 FROM blocks WHERE blocker = ? AND blocked = ?');
    $stmt->execute([$meId, $otherId]);
    if ($stmt->fetch()) return 'blocked';

    $stmt = $pdo->prepare('SELECT 1 FROM blocks WHERE blocker = ? AND blocked = ?');
    $stmt->execute([$otherId, $meId]);
    if ($stmt->fetch()) return 'blocked_by';

    return 'none';
}
