<?php
/**
 * 账号扩展 API：经验值 / 设备记录 / 排行榜 / 忘记密码
 *
 *   POST /api/account  {action:"device",  token, udid, serial, iosVersion, productType, capacity}
 *   POST /api/account  {action:"exp",     token, event, ref}
 *   POST /api/account  {action:"set_privacy", token, devicePublic}
 *   GET  /api/account?action=profile&token=...
 *   GET  /api/account?action=leaderboard&limit=50
 *   GET  /api/account?action=search&q=xxx          搜索用户（用户 ID / 昵称）
 *   GET  /api/account?action=user&name=xxx         查看他人公开主页（设备只给卡片级字段）
 *   POST /api/account  {action:"forgot_challenge", username}
 *   POST /api/account  {action:"forgot_reset", username, answers:[{idx,serial}], newPassword}
 *
 * 经验规则见 $EVENT_RULES。除 device_connect（每次物理连接都算）外，
 * 同一个 (账号, 事件, 目标, 日期) 只加一次，靠 exp_logs.uniq_key 去重。
 */
require_once __DIR__ . '/../lib/db.php';
require_once __DIR__ . '/../lib/api.php';

header('Content-Type: application/json; charset=utf-8');
header('Access-Control-Allow-Origin: *');
header('Access-Control-Allow-Headers: Content-Type, Authorization');

api_ensure_schema($pdo);

/**
 * 是否 32 位机型（iPhone 5s 及更早、iPad 4 及更早）。
 *
 * 这代机器的序列号能直接反查保修与激活状态，属于可被滥用的信息：
 * 好友主页的设备卡片 / 详情对它们一律不下发 serial（客户端也会隐藏，这里是服务端兜底，
 * 防止改过的客户端绕过 UI 直接读接口）。
 */
function account_is_32bit(?string $productType): bool
{
    if (!$productType) return false;
    if (preg_match('/^iPhone(\d+),(\d+)$/i', trim($productType), $m)) {
        $major = (int)$m[1];
        $minor = (int)$m[2];
        return $major < 6 || ($major === 6 && $minor <= 2);   // iPhone6,1 / 6,2 = iPhone 5s
    }
    if (preg_match('/^iPad(\d+),/i', trim($productType), $m)) {
        return (int)$m[1] <= 4;
    }
    return false;
}

/** 事件 → [经验值, 每天最多加几次] */
$EVENT_RULES = [
    'device_connect'  => [10, 20],   // 每次物理连接（断开重连也算，每天最多 20 次）
    'flash'           => [50, 5],    // 完成一次刷机
    'inspection_view' => [5,  1],    // 查看一次验机报告
    'baseband_view'   => [3,  1],    // 查看一次基带信息
];

// ---------------- GET ----------------
if ($_SERVER['REQUEST_METHOD'] === 'GET') {
    $action = (string)($_GET['action'] ?? 'profile');

    if ($action === 'leaderboard') {
        $limit = (int)($_GET['limit'] ?? 50);
        $limit = max(1, min(100, $limit));

        $rows = $pdo->query(
            "SELECT username, display_name, exp, title, title_color FROM users
             WHERE status = 1 ORDER BY exp DESC, id ASC LIMIT $limit"
        )->fetchAll();

        $list = [];
        $rank = 0;
        foreach ($rows as $r) {
            $rank++;
            $list[] = [
                'rank'        => $rank,
                'username'    => $r['username'],
                'displayName' => $r['display_name'] !== '' ? $r['display_name'] : $r['username'],
                'exp'         => (int)$r['exp'],
                'level'       => intdiv((int)$r['exp'], 100) + 1,
                'title'       => (string)($r['title'] ?? ''),
                'titleColor'  => (string)($r['title_color'] ?? 'gold'),
            ];
        }
        api_out(200, ['ok' => true, 'items' => $list]);
    }

    // ===== 搜索其他用户（用户 ID 或昵称模糊匹配） =====
    if ($action === 'search') {
        $q = trim((string)($_GET['q'] ?? ''));
        if ($q === '') api_out(200, ['ok' => true, 'items' => []]);

        $like = '%' . $q . '%';
        $stmt = $pdo->prepare(
            "SELECT username, display_name, exp, title, title_color, bio
             FROM users
             WHERE status = 1 AND (username LIKE ? OR display_name LIKE ?)
             ORDER BY exp DESC, id ASC LIMIT 20"
        );
        $stmt->execute([$like, $like]);

        $items = [];
        foreach ($stmt->fetchAll() as $r) {
            $exp = (int)$r['exp'];
            $items[] = [
                'username'    => $r['username'],
                'displayName' => $r['display_name'] !== '' ? $r['display_name'] : $r['username'],
                'exp'         => $exp,
                'level'       => intdiv($exp, 100) + 1,
                'bio'         => (string)($r['bio'] ?? ''),
                'title'       => (string)($r['title'] ?? ''),
                'titleColor'  => (string)($r['title_color'] ?? 'gold'),
            ];
        }
        api_out(200, ['ok' => true, 'items' => $items]);
    }

    // ===== 查看其他用户的公开主页 =====
    if ($action === 'user') {
        $name = trim((string)($_GET['name'] ?? ''));
        if ($name === '') api_out(400, ['error' => 'bad_name']);

        // 允许用用户 ID 或昵称定位（ID 优先）
        $stmt = $pdo->prepare('SELECT * FROM users WHERE username = ? AND status = 1 LIMIT 1');
        $stmt->execute([$name]);
        $u = $stmt->fetch();
        if (!$u) {
            $stmt = $pdo->prepare('SELECT * FROM users WHERE display_name = ? AND status = 1 LIMIT 1');
            $stmt->execute([$name]);
            $u = $stmt->fetch();
        }
        if (!$u) api_out(404, ['error' => 'user_not_found', 'message' => '没有找到这个用户']);

        $stmt = $pdo->prepare('SELECT COUNT(*) FROM user_devices WHERE user_id = ?');
        $stmt->execute([$u['id']]);
        $deviceCount = (int)$stmt->fetchColumn();

        $stmt = $pdo->prepare('SELECT COUNT(*) + 1 FROM users WHERE status = 1 AND exp > ?');
        $stmt->execute([(int)$u['exp']]);
        $rank = (int)$stmt->fetchColumn();

        $public = api_public_user($u, true);

        // 若带了有效 token，告知客户端当前用户与此人的好友关系（用于主页按钮态）。
        $friendStatus = 'none';
        if (isset($_GET['token'])) {
            $me = api_user_by_token_any($pdo, trim((string)$_GET['token']));
            if ($me && (int)$me['status'] === 1)
                $friendStatus = api_friend_status($pdo, (int)$me['id'], (int)$u['id']);
        }

        $devicePublic = (int)($u['device_public'] ?? 1) === 1;

        // 设备卡片：
        //  - 互为好友：返回完整字段（含 udid / serial / ecid / firstSeen），好友在 TA 主页点设备即可看详情。
        //  - 非好友：仅当对方允许对外展示时返回卡片级字段（机型 / iOS / 连接次数），绝不返回序列号/ECID/UDID。
        $devices = [];
        if ($friendStatus === 'friends') {
            $stmt = $pdo->prepare(
                'SELECT udid, serial, ios_version, product_type, ecid, capacity, connect_count, first_seen, last_seen
                 FROM user_devices WHERE user_id = ? AND is_hidden = 0
                 ORDER BY last_seen DESC LIMIT 100'
            );
            $stmt->execute([$u['id']]);
            foreach ($stmt->fetchAll() as $d) {
                $devices[] = [
                    'udid'         => $d['udid'],
                    // 32 位机型的 serial 不对好友下发（可反查保修），其余照常
                    'serial'       => account_is_32bit($d['product_type'] ?? null) ? null : $d['serial'],
                    'iosVersion'   => $d['ios_version'],
                    'productType'  => $d['product_type'],
                    'ecid'         => $d['ecid'],
                    'capacity'     => $d['capacity'],
                    'connectCount' => (int)$d['connect_count'],
                    'firstSeen'    => $d['first_seen'],
                    'lastSeen'     => $d['last_seen'],
                ];
            }
        } elseif ($devicePublic) {
            $stmt = $pdo->prepare(
                'SELECT product_type, ios_version, capacity, connect_count, last_seen
                 FROM user_devices WHERE user_id = ? AND connect_count >= 3 AND is_hidden = 0
                 ORDER BY last_seen DESC LIMIT 100'
            );
            $stmt->execute([$u['id']]);
            foreach ($stmt->fetchAll() as $d) {
                $devices[] = [
                    'productType'  => $d['product_type'],
                    'iosVersion'   => $d['ios_version'],
                    'capacity'     => $d['capacity'],
                    'connectCount' => (int)$d['connect_count'],
                    'lastSeen'     => $d['last_seen'],
                ];
            }
        }

        // 管理员与普通用户一致：只要 device_public = 1 就对外展示连接过的设备
        // （旧版本这里会把管理员的设备强制清空，已按需求去掉）

        api_out(200, [
            'ok'           => true,
            'user'         => $public,
            'devices'      => $deviceCount,
            'rank'         => $rank,
            'joinedDays'   => api_joined_days($u['created_at'] ?? null),
            'devicePublic' => $devicePublic,
            'publicDevices' => $devices,
            'allowFriendRequests' => (int)($u['allow_friend_requests'] ?? 1) === 1,
            'friendStatus' => $friendStatus,
        ]);
    }

    // ===== 好友列表（含对方在我视角下的最后活跃时间） =====
    if ($action === 'friends') {
        $u = api_require_active_user($pdo);
        // 活跃时间统一取 users.last_active —— 必须和「好友主页」同源。
        // 旧实现读 friends.last_active_a/b，而这两列在建立好友关系时被写成 NOW()，
        // 于是一个几天没上线的人刚被加为好友就显示「刚刚在线」，主页却是几天前。
        $stmt = $pdo->prepare(
            'SELECT u.username, u.display_name, u.avatar, u.is_admin, u.last_active, f.created_at
             FROM friends f
             JOIN users u ON u.id = IF(f.user_a = ?, f.user_b, f.user_a)
             WHERE f.user_a = ? OR f.user_b = ?
             ORDER BY f.created_at DESC'
        );
        $stmt->execute([$u['id'], $u['id'], $u['id']]);
        $list = [];
        foreach ($stmt->fetchAll() as $o) {
            $list[] = [
                'username'    => $o['username'],
                'displayName' => $o['display_name'] !== '' ? $o['display_name'] : $o['username'],
                'avatar'      => (string)($o['avatar'] ?? ''),
                'lastActive'   => $o['last_active'],
                // Unix 时间戳：客户端按本地时区渲染，避免服务器时区与客户端不一致
                'lastActiveTs' => !empty($o['last_active']) ? strtotime((string)$o['last_active']) : null,
                'friendSince'  => $o['created_at'],
            ];
        }
        api_out(200, ['ok' => true, 'items' => $list]);
    }

    // ===== 我收到的待处理好友申请 =====
    if ($action === 'friend_requests') {
        $u = api_require_active_user($pdo);
        $stmt = $pdo->prepare(
            'SELECT r.id, r.message, r.created_at, u.username, u.display_name, u.avatar
             FROM friend_requests r JOIN users u ON u.id = r.from_user
             WHERE r.to_user = ? AND r.status = 0 ORDER BY r.created_at DESC'
        );
        $stmt->execute([$u['id']]);
        $items = [];
        foreach ($stmt->fetchAll() as $r) {
            $items[] = [
                'id'          => (int)$r['id'],
                'username'    => $r['username'],
                'displayName' => $r['display_name'] !== '' ? $r['display_name'] : $r['username'],
                'avatar'      => (string)($r['avatar'] ?? ''),
                'message'     => (string)$r['message'],
                'createdAt'   => $r['created_at'],
            ];
        }
        api_out(200, ['ok' => true, 'items' => $items]);
    }

    // ===== 我屏蔽的用户列表 =====
    if ($action === 'blocks') {
        $u = api_require_active_user($pdo);
        $stmt = $pdo->prepare(
            'SELECT u.username, u.display_name, u.avatar FROM blocks b
             JOIN users u ON u.id = b.blocked WHERE b.blocker = ? ORDER BY b.created_at DESC'
        );
        $stmt->execute([$u['id']]);
        $items = [];
        foreach ($stmt->fetchAll() as $r) {
            $items[] = [
                'username'    => $r['username'],
                'displayName' => $r['display_name'] !== '' ? $r['display_name'] : $r['username'],
                'avatar'      => (string)($r['avatar'] ?? ''),
            ];
        }
        api_out(200, ['ok' => true, 'items' => $items]);
    }

    // ===== 我的通知 =====
    if ($action === 'notifications') {
        $u = api_require_active_user($pdo);
        $stmt = $pdo->prepare(
            'SELECT id, type, payload, is_read, created_at FROM notifications
             WHERE user_id = ? ORDER BY id DESC LIMIT 50'
        );
        $stmt->execute([$u['id']]);
        $items = [];
        foreach ($stmt->fetchAll() as $r) {
            $items[] = [
                'id'        => (int)$r['id'],
                'type'      => $r['type'],
                'payload'   => $r['payload'] ? json_decode($r['payload'], true) : null,
                'read'      => (int)$r['is_read'] === 1,
                'createdAt' => $r['created_at'],
            ];
        }
        api_out(200, ['ok' => true, 'items' => $items]);
    }

    // ===== 好友的完整设备信息（仅互为好友可见，含 UDID / 序列号 / ECID） =====
    if ($action === 'friend_devices') {
        $u = api_require_active_user($pdo);
        $name = trim((string)($_GET['name'] ?? ''));
        $stmt = $pdo->prepare('SELECT * FROM users WHERE username = ? AND status = 1 LIMIT 1');
        $stmt->execute([$name]);
        $o = $stmt->fetch();
        if (!$o) api_out(404, ['error' => 'user_not_found', 'message' => '没有找到这个用户']);
        if (api_friend_status($pdo, (int)$u['id'], (int)$o['id']) !== 'friends')
            api_out(403, ['error' => 'not_friend', 'message' => '只有互为好友才能查看完整设备信息']);

        $stmt = $pdo->prepare(
            'SELECT udid, serial, ios_version, product_type, ecid, capacity, connect_count, first_seen, last_seen
             FROM user_devices WHERE user_id = ? AND is_hidden = 0
             ORDER BY last_seen DESC LIMIT 100'
        );
        $stmt->execute([$o['id']]);
        $devices = [];
        foreach ($stmt->fetchAll() as $d) {
            $devices[] = [
                'udid'         => $d['udid'],
                'serial'       => account_is_32bit($d['product_type'] ?? null) ? null : $d['serial'],
                'iosVersion'   => $d['ios_version'],
                'productType'  => $d['product_type'],
                'ecid'         => $d['ecid'],
                'capacity'     => $d['capacity'],
                'connectCount' => (int)$d['connect_count'],
                'firstSeen'    => $d['first_seen'],
                'lastSeen'     => $d['last_seen'],
            ];
        }
        api_out(200, ['ok' => true, 'devices' => $devices]);
    }

    // ===== 管理员列表（普通用户可据此向管理员发起私信，管理员也可给任意用户发私信） =====
    if ($action === 'admins') {
        api_require_active_user($pdo);
        $stmt = $pdo->prepare(
            'SELECT username, display_name, avatar, last_active
             FROM users WHERE is_admin = 1 AND status = 1 ORDER BY display_name'
        );
        $stmt->execute();
        $items = [];
        foreach ($stmt->fetchAll() as $r) {
            $items[] = [
                'username'    => $r['username'],
                'displayName' => $r['display_name'] !== '' ? $r['display_name'] : $r['username'],
                'avatar'      => (string)($r['avatar'] ?? ''),
                'lastActive'   => $r['last_active'],
                'lastActiveTs' => !empty($r['last_active']) ? strtotime((string)$r['last_active']) : null,
            ];
        }
        api_out(200, ['ok' => true, 'items' => $items]);
    }

    // ===== 客户端版本（仅管理员）：谁在用哪个版本，排查「旧版本才有这个问题」时用 =====
    if ($action === 'client_versions') {
        $u = api_require_active_user($pdo);
        if ((int)($u['is_admin'] ?? 0) !== 1) {
            api_out(403, ['error' => 'forbidden', 'message' => '需要管理员权限']);
        }

        // 版本分布：只统计近 30 天活跃过的账号，长期不用的旧版本不参与
        $distribution = [];
        $stmt = $pdo->query(
            "SELECT COALESCE(NULLIF(client_version, ''), 'unknown') AS ver, COUNT(*) AS n
             FROM users
             WHERE status = 1 AND last_active >= DATE_SUB(NOW(), INTERVAL 30 DAY)
             GROUP BY ver ORDER BY n DESC"
        );
        foreach ($stmt->fetchAll() as $r) {
            $distribution[] = ['version' => (string)$r['ver'], 'count' => (int)$r['n']];
        }

        // 明细：最近活跃的 200 个账号
        $items = [];
        $stmt = $pdo->query(
            'SELECT username, display_name, client_version, client_version_at, last_active
             FROM users WHERE status = 1 ORDER BY last_active DESC LIMIT 200'
        );
        foreach ($stmt->fetchAll() as $r) {
            $items[] = [
                'username'        => $r['username'],
                'displayName'     => $r['display_name'] !== '' ? $r['display_name'] : $r['username'],
                'clientVersion'   => (string)($r['client_version'] ?? ''),
                'clientVersionAt' => $r['client_version_at'] ?? null,
                'lastActive'      => $r['last_active'],
            ];
        }

        api_out(200, ['ok' => true, 'distribution' => $distribution, 'items' => $items]);
    }

    // ===== 私信收件箱（所有登录用户都能看自己收到的消息；管理员看到的就是用户提问） =====
    if ($action === 'messages') {
        $u = api_require_active_user($pdo);
        $stmt = $pdo->prepare(
            'SELECT m.id, m.content, m.is_read, m.created_at,
                    u.username, u.display_name, u.avatar, u.is_admin
             FROM messages m JOIN users u ON u.id = m.from_user
             WHERE m.to_user = ? ORDER BY m.id DESC LIMIT 200'
        );
        $stmt->execute([$u['id']]);
        $items = [];
        foreach ($stmt->fetchAll() as $r) {
            $items[] = [
                'id'        => (int)$r['id'],
                'fromUser'  => $r['username'],
                'fromName'  => $r['display_name'] !== '' ? $r['display_name'] : $r['username'],
                'avatar'    => (string)($r['avatar'] ?? ''),
                'fromAdmin' => (int)($r['is_admin'] ?? 0) === 1,
                'content'   => $r['content'],
                'read'      => (int)$r['is_read'] === 1,
                'createdAt' => $r['created_at'],
            ];
        }
        api_out(200, ['ok' => true, 'items' => $items]);
    }

    // ===== 与某个用户的完整对话（双向，按时间正序；进来时把对方发来的未读标记已读） =====
    if ($action === 'thread') {
        $u = api_require_active_user($pdo);
        $with = trim((string)($_GET['with'] ?? ''));
        if ($with === '') api_out(400, ['error' => 'bad_target', 'message' => '请指定对话用户']);
        $stmt = $pdo->prepare('SELECT id, username, display_name, avatar, is_admin, last_active FROM users WHERE username = ? LIMIT 1');
        $stmt->execute([$with]);
        $peer = $stmt->fetch();
        if (!$peer) api_out(404, ['error' => 'user_not_found', 'message' => '用户不存在']);

        $pid = (int)$peer['id'];
        $stmt = $pdo->prepare(
            'SELECT id, from_user, content, is_read, created_at
             FROM messages
             WHERE (from_user = ? AND to_user = ?) OR (from_user = ? AND to_user = ?)
             ORDER BY id ASC LIMIT 300'
        );
        $stmt->execute([$u['id'], $pid, $pid, $u['id']]);
        $items = [];
        foreach ($stmt->fetchAll() as $r) {
            $items[] = [
                'id'        => (int)$r['id'],
                'outgoing'  => (int)$r['from_user'] === (int)$u['id'],
                'content'   => $r['content'],
                'read'      => (int)$r['is_read'] === 1,
                'createdAt' => $r['created_at'],
            ];
        }

        // 打开对话即把对方发给我的未读消息标记已读
        $pdo->prepare('UPDATE messages SET is_read = 1 WHERE from_user = ? AND to_user = ? AND is_read = 0')
            ->execute([$pid, $u['id']]);

        api_out(200, [
            'ok'   => true,
            'peer' => [
                'username'    => $peer['username'],
                'displayName' => $peer['display_name'] !== '' ? $peer['display_name'] : $peer['username'],
                'avatar'      => (string)($peer['avatar'] ?? ''),
                'isAdmin'      => (int)($peer['is_admin'] ?? 0) === 1,
                'lastActive'   => $peer['last_active'],
                'lastActiveTs' => !empty($peer['last_active']) ? strtotime((string)$peer['last_active']) : null,
            ],
            'items' => $items,
        ]);
    }

    // 默认 profile
    // 封禁时统一回 403 account_disabled，客户端据此立刻切到「已封禁」界面
    $u = api_require_active_user($pdo);

    // 设备数 / 经验明细 / 排名
    $stmt = $pdo->prepare('SELECT COUNT(*) FROM user_devices WHERE user_id = ?');
    $stmt->execute([$u['id']]);
    $deviceCount = (int)$stmt->fetchColumn();

    // 累计连接次数：推荐图要展示「连过多少次设备」
    $stmt = $pdo->prepare('SELECT COALESCE(SUM(connect_count), 0) FROM user_devices WHERE user_id = ?');
    $stmt->execute([$u['id']]);
    $connectTotal = (int)$stmt->fetchColumn();

    $stmt = $pdo->prepare(
        'SELECT event, COUNT(*) AS times, SUM(amount) AS total
         FROM exp_logs WHERE user_id = ? GROUP BY event'
    );
    $stmt->execute([$u['id']]);
    $breakdown = [];
    foreach ($stmt->fetchAll() as $b) {
        $breakdown[$b['event']] = ['times' => (int)$b['times'], 'total' => (int)$b['total']];
    }

    $stmt = $pdo->prepare('SELECT COUNT(*) + 1 FROM users WHERE status = 1 AND exp > ?');
    $stmt->execute([(int)$u['exp']]);
    $rank = (int)$stmt->fetchColumn();

    // 「我的设备」：连接过至少 3 次的设备（按最近使用排序）
    $stmt = $pdo->prepare(
        'SELECT udid, serial, ios_version, product_type, ecid, capacity, connect_count, first_seen, last_seen, is_hidden
         FROM user_devices WHERE user_id = ? AND connect_count >= 3
         ORDER BY last_seen DESC LIMIT 100'
    );
    $stmt->execute([$u['id']]);
    $myDevices = [];
    foreach ($stmt->fetchAll() as $d) {
        $myDevices[] = [
            'udid'         => $d['udid'],
            'serial'       => $d['serial'],
            'iosVersion'   => $d['ios_version'],
            'productType'  => $d['product_type'],
            'ecid'         => $d['ecid'],
            'capacity'     => $d['capacity'],
            'connectCount' => (int)$d['connect_count'],
            'firstSeen'    => $d['first_seen'],
            'lastSeen'     => $d['last_seen'],
            'isHidden'     => (int)($d['is_hidden'] ?? 0) === 1,
        ];
    }

    api_out(200, [
        'ok'         => true,
        'user'       => api_public_user($u),
        'devices'    => $deviceCount,
        'connects'   => $connectTotal,
        'rank'       => $rank,
        'breakdown'  => $breakdown,
        'myDevices'  => $myDevices,
        'joinedDays' => api_joined_days($u['created_at'] ?? null),
    ]);
}

if ($_SERVER['REQUEST_METHOD'] !== 'POST') api_out(405, ['error' => 'method_not_allowed']);

// ---------------- POST ----------------
$body = json_decode((string)file_get_contents('php://input'), true);
if (!is_array($body)) api_out(400, ['error' => 'bad_payload']);
$action = (string)($body['action'] ?? '');

switch ($action) {

    // ===== 封禁申诉：被封禁账号唯一保留的在线入口 =====
    // 故意不走 api_require_active_user()：被封禁的用户必须还能把申诉递到后台。
    case 'appeal': {
        $token = trim((string)($body['token'] ?? api_bearer()));
        $u     = api_user_by_token_any($pdo, $token);

        if ($u === null) {
            // 旧版后台禁用账号时会 DELETE FROM user_sessions，或会话本身已过期，
            // 此时客户端点「申诉」必然收到 401「登录状态已失效」，唯一的出口被堵死。
            // 兜底：只要请求里的用户 ID 对应的账号「确实处于封禁态」就受理申诉。
            // 这里只 INSERT 一条 account_appeals 记录，不签发 token、不恢复任何权限，
            // 未封禁账号与陌生人无法借此刷申诉。
            $name = trim((string)($body['username'] ?? $body['userId'] ?? ''));
            if ($name !== '') {
                $st = $pdo->prepare(
                    'SELECT * FROM users WHERE username = ? AND status <> 1 LIMIT 1'
                );
                $st->execute([$name]);
                $row = $st->fetch();
                if ($row) $u = $row;
            }
        }
        if ($u === null) api_out(401, [
            'error'   => 'invalid_token',
            'message' => '无法验证账号，请重新登录后提交申诉',
        ]);

        $reason = trim((string)($body['reason'] ?? ''));
        if ($reason === '') api_out(400, ['error' => 'empty_reason', 'message' => '请填写申诉说明']);
        // 不依赖 mbstring（部分裸 PHP 部署没装），按字节截断不会超过 VARCHAR(600)
        $reason = api_cut_text(api_normalize_newlines($reason), 600);

        // 每个账号只保留一条待处理申诉，避免刷屏
        $stmt = $pdo->prepare('SELECT id FROM account_appeals WHERE user_id = ? AND status = 0 LIMIT 1');
        $stmt->execute([$u['id']]);
        if ($stmt->fetch()) {
            api_out(200, ['ok' => true, 'message' => '你已有一条待处理的申诉，请等待管理员回复']);
        }

        $pdo->prepare(
            'INSERT INTO account_appeals (user_id, username, reason, status) VALUES (?, ?, ?, 0)'
        )->execute([$u['id'], $u['username'], $reason]);

        api_out(200, ['ok' => true, 'message' => '申诉已提交，管理员会在后台查看']);
    }

    // ===== 记录账号下连接过的设备（忘记密码靠它验证） =====
    case 'device': {
        // 封禁时统一回 403 account_disabled，客户端据此立刻切到「已封禁」界面
        $u = api_require_active_user($pdo, trim((string)($body['token'] ?? api_bearer())));

        $udid   = trim((string)($body['udid'] ?? ''));
        $serial = trim((string)($body['serial'] ?? ''));
        $ios    = trim((string)($body['iosVersion'] ?? ''));
        $pt     = trim((string)($body['productType'] ?? ''));
        $ecid   = trim((string)($body['ecid'] ?? ''));
        $capacity = trim((string)($body['capacity'] ?? ''));
        // 只记录 16GB / 128GB / 1TB（或带空格）这类标称容量；格式不对按“未提供”处理，
        // 配合下面的 COALESCE 保留服务器上已有的容量，不会把旧数据清空。
        if ($capacity !== '' && !preg_match('/^[0-9]{1,4}(?:\.[0-9]{1,2})?\s?(?:GB|TB)$/i', $capacity)) {
            $capacity = '';
        }
        if ($udid === '') api_out(400, ['error' => 'bad_udid']);

        $pdo->prepare(
            'INSERT INTO user_devices (user_id, udid, serial, ios_version, product_type, ecid, capacity, connect_count)
             VALUES (?, ?, ?, ?, ?, ?, ?, 1)
             ON DUPLICATE KEY UPDATE serial = VALUES(serial), ios_version = VALUES(ios_version),
                                     product_type = VALUES(product_type),
                                     ecid = COALESCE(VALUES(ecid), ecid),
                                     capacity = COALESCE(VALUES(capacity), capacity),
                                     connect_count = connect_count + 1, last_seen = NOW()'
        )->execute([$u['id'], $udid,
                    $serial !== '' ? $serial : null,
                    $ios !== '' ? $ios : null,
                    $pt !== '' ? $pt : null,
                    $ecid !== '' ? $ecid : null,
                    $capacity !== '' ? $capacity : null]);

        api_out(200, ['ok' => true]);
    }

    // ===== 修改个人简介（自助） =====
    case 'update_profile': {
        // 封禁时统一回 403 account_disabled，客户端据此立刻切到「已封禁」界面
        $u = api_require_active_user($pdo, trim((string)($body['token'] ?? api_bearer())));

        // 只更新「显式传进来」的字段：旧客户端只传 bio，新客户端改用户名时只传 displayName。
        // 用 array_key_exists 区分「没传」和「传了空串」，避免只改名时把简介清空。
        // ★ 绝不接受 username / userid / newid 之类的字段：用户 ID 只能由管理员在后台
        //   user_action.php?do=rename 修改，客户端没有自助改 ID 的入口。
        $sets = [];
        $args = [];
        $out  = ['ok' => true, 'message' => '已保存'];

        if (array_key_exists('bio', $body)) {
            // ★ 必须按字符截断：substr 是字节级操作，多行中文简介很容易被切在
            //   汉字中间，MySQL 存 utf8mb4 时会把破损的尾巴一起丢掉 ——
            //   用户看到的就是「只剩第一行，后面全是空白」。
            $bio = api_normalize_newlines(trim((string)($body['bio'] ?? '')));
            if (api_text_len($bio) > 200) {
                api_out(400, ['error' => 'bio_too_long', 'message' => '简介太长了（最多 200 字）']);
            }
            $bio = api_cut_text($bio, 200);
            $sets[] = 'bio = ?';
            $args[] = $bio;
            $out['bio'] = $bio;
            $out['message'] = '简介已更新';
        }

        if (array_key_exists('displayName', $body)) {
            $displayName = trim((string)($body['displayName'] ?? ''));
            if ($displayName === '') api_out(400, ['error' => 'bad_display_name', 'message' => '用户名不能为空']);
            if (strlen($displayName) > 256) api_out(400, ['error' => 'bad_display_name', 'message' => '用户名太长了']);
            // 昵称全局唯一（与用户 ID、邮箱并列，避免账号混淆）
            if ($displayName !== $u['display_name']) {
                $ck = $pdo->prepare('SELECT id FROM users WHERE display_name = ? AND id <> ? LIMIT 1');
                $ck->execute([$displayName, $u['id']]);
                if ($ck->fetch()) api_out(409, ['error' => 'display_name_taken', 'message' => '该昵称已被占用，请换一个']);
            }
            $sets[] = 'display_name = ?';
            $args[] = $displayName;
            $out['displayName'] = $displayName;
            $out['message'] = '用户名已更新';
        }

        if ($sets) {
            $args[] = $u['id'];
            $pdo->prepare('UPDATE users SET ' . implode(', ', $sets) . ' WHERE id = ?')->execute($args);
        }
        api_out(200, $out);
    }

    // ===== 隐私：是否对外展示我的设备 =====
    case 'set_privacy': {
        // 封禁时统一回 403 account_disabled，客户端据此立刻切到「已封禁」界面
        $u = api_require_active_user($pdo, trim((string)($body['token'] ?? api_bearer())));

        $public = !empty($body['devicePublic']) ? 1 : 0;
        $pdo->prepare('UPDATE users SET device_public = ? WHERE id = ?')->execute([$public, $u['id']]);

        api_out(200, [
            'ok'           => true,
            'devicePublic' => $public === 1,
            'message'      => $public === 1 ? '已开启对外展示' : '已关闭对外展示，别人看不到你的设备了',
        ]);
    }

    // ===== 从「我的设备」里移除一台 =====
    case 'delete_device': {
        // 封禁时统一回 403 account_disabled，客户端据此立刻切到「已封禁」界面
        $u = api_require_active_user($pdo, trim((string)($body['token'] ?? api_bearer())));

        $udid = trim((string)($body['udid'] ?? ''));
        if ($udid === '') api_out(400, ['error' => 'bad_udid']);

        $pdo->prepare('DELETE FROM user_devices WHERE user_id = ? AND udid = ?')->execute([$u['id'], $udid]);
        api_out(200, ['ok' => true, 'message' => '已从我的设备中移除']);
    }

    // ===== 加经验 =====
    case 'exp': {
        // 封禁时统一回 403 account_disabled，客户端据此立刻切到「已封禁」界面
        $u = api_require_active_user($pdo, trim((string)($body['token'] ?? api_bearer())));

        $event = (string)($body['event'] ?? '');
        if (!isset($EVENT_RULES[$event])) api_out(400, ['error' => 'unknown_event']);

        [$amount, $dailyCap] = $EVENT_RULES[$event];
        $ref = substr(trim((string)($body['ref'] ?? '')), 0, 64);
        $day = date('Y-m-d');

        // 连接是「一次物理插拔」：断开再连必须再记一次经验，所以 device_connect
        // 不按 (设备, 日期) 去重，只靠上面的 dailyCap（每天 20 次）防刷。
        // 其它事件沿用按天去重，避免反复点同一个按钮刷分。
        if ($event === 'device_connect') {
            $uniq = $u['id'] . '|' . $event . '|' . ($ref !== '' ? $ref : '-') . '|'
                  . $day . '|' . date('His') . '|' . bin2hex(random_bytes(4));
        } else {
            $uniq = $u['id'] . '|' . $event . '|' . ($ref !== '' ? $ref : '-') . '|' . $day;
        }

        // 每日次数上限
        $stmt = $pdo->prepare('SELECT COUNT(*) FROM exp_logs WHERE user_id = ? AND event = ? AND DATE(created_at) = ?');
        $stmt->execute([$u['id'], $event, $day]);
        if ((int)$stmt->fetchColumn() >= $dailyCap) {
            api_out(200, ['ok' => true, 'granted' => 0, 'exp' => (int)$u['exp'], 'reason' => 'daily_cap']);
        }

        $ins = $pdo->prepare('INSERT IGNORE INTO exp_logs (user_id, event, amount, ref, uniq_key) VALUES (?, ?, ?, ?, ?)');
        $ins->execute([$u['id'], $event, $amount, $ref, $uniq]);

        $granted = 0;
        if ($ins->rowCount() > 0) {
            $pdo->prepare('UPDATE users SET exp = exp + ? WHERE id = ?')->execute([$amount, $u['id']]);
            $granted = $amount;
        }

        $stmt = $pdo->prepare('SELECT exp FROM users WHERE id = ?');
        $stmt->execute([$u['id']]);
        $exp = (int)$stmt->fetchColumn();

        api_out(200, ['ok' => true, 'granted' => $granted, 'exp' => $exp, 'level' => intdiv($exp, 100) + 1]);
    }

    // ===== 忘记密码：第一步，返回两台设备的 iOS 版本（不返回序列号） =====
    case 'forgot_challenge': {
        $username = trim((string)($body['username'] ?? ''));
        $stmt = $pdo->prepare('SELECT * FROM users WHERE username = ? LIMIT 1');
        $stmt->execute([$username]);
        $u = $stmt->fetch();

        // 统一提示，不暴露账号是否存在
        if (!$u) api_out(404, ['error' => 'not_enough_devices',
            'message' => '该账号没有足够的设备记录，无法通过此方式找回密码。请联系管理员重置。']);

        $stmt = $pdo->prepare(
            'SELECT id, ios_version FROM user_devices WHERE user_id = ? AND serial IS NOT NULL AND serial <> \'\'
             ORDER BY RAND() LIMIT 2'
        );
        $stmt->execute([$u['id']]);
        $devices = $stmt->fetchAll();

        if (count($devices) < 2) {
            api_out(404, ['error' => 'not_enough_devices',
                'message' => '该账号下已记录的设备不足 2 台，无法通过此方式找回密码。请联系管理员重置。']);
        }

        $challenge = [];
        foreach ($devices as $d) {
            $challenge[] = [
                'idx' => (int)$d['id'],
                'ios' => $d['ios_version'] !== null && $d['ios_version'] !== '' ? $d['ios_version'] : '未知',
            ];
        }

        api_out(200, ['ok' => true, 'username' => $u['username'], 'devices' => $challenge]);
    }

    // ===== 忘记密码：第二步，校验两台设备的序列号并改密码 =====
    case 'forgot_reset': {
        $username = trim((string)($body['username'] ?? ''));
        $answers  = $body['answers'] ?? [];
        $newPwd   = (string)($body['newPassword'] ?? '');

        if (!is_array($answers) || count($answers) < 2) api_out(400, ['error' => 'bad_answers', 'message' => '请填写两台设备的序列号']);
        if (strlen($newPwd) < 8) api_out(400, ['error' => 'bad_password', 'message' => '新密码至少 8 位']);

        $stmt = $pdo->prepare('SELECT * FROM users WHERE username = ? LIMIT 1');
        $stmt->execute([$username]);
        $u = $stmt->fetch();
        if (!$u) api_out(400, ['error' => 'verify_failed', 'message' => '验证信息不正确']);

        foreach ($answers as $ans) {
            $idx    = (int)($ans['idx'] ?? 0);
            $serial = strtoupper(trim((string)($ans['serial'] ?? '')));
            if ($idx <= 0 || $serial === '') api_out(400, ['error' => 'verify_failed', 'message' => '验证信息不正确']);

            $stmt = $pdo->prepare('SELECT serial FROM user_devices WHERE id = ? AND user_id = ? LIMIT 1');
            $stmt->execute([$idx, $u['id']]);
            $row = $stmt->fetch();
            if (!$row) api_out(400, ['error' => 'verify_failed', 'message' => '验证信息不正确']);

            if (strtoupper(trim((string)$row['serial'])) !== $serial) {
                api_out(400, ['error' => 'verify_failed', 'message' => '序列号不正确']);
            }
        }

        $pdo->prepare('UPDATE users SET password_hash = ?, failed_attempts = 0, locked_until = NULL WHERE id = ?')
            ->execute([password_hash($newPwd, PASSWORD_DEFAULT), $u['id']]);

        // 改密后所有会话失效
        $pdo->prepare('DELETE FROM user_sessions WHERE user_id = ?')->execute([$u['id']]);

        api_out(200, ['ok' => true, 'message' => '密码已重置，请用新密码登录']);
    }

    // ===== 忘记密码兜底：提交联系方式，由管理员人工处理 =====
    case 'reset_request': {
        $username = trim((string)($body['username'] ?? ''));
        $contact  = trim((string)($body['contact'] ?? ''));
        $message  = trim((string)($body['message'] ?? ''));

        if ($username === '') api_out(400, ['error' => 'bad_username', 'message' => '请填写用户名']);
        if ($contact === '')  api_out(400, ['error' => 'bad_contact', 'message' => '请填写联系方式']);

        // 同一用户名 10 分钟内只接受一次，避免刷单
        $stmt = $pdo->prepare(
            'SELECT COUNT(*) FROM password_reset_requests
             WHERE username = ? AND created_at > DATE_SUB(NOW(), INTERVAL 10 MINUTE)'
        );
        $stmt->execute([$username]);
        if ((int)$stmt->fetchColumn() > 0) {
            api_out(200, ['ok' => true, 'message' => '已收到申请，请耐心等待管理员处理（10 分钟内请勿重复提交）。']);
        }

        $pdo->prepare(
            'INSERT INTO password_reset_requests (username, contact, message, ip) VALUES (?, ?, ?, ?)'
        )->execute([$username, api_cut_text($contact, 190), api_cut_text($message, 500), api_ip()]);

        api_out(200, ['ok' => true, 'message' => '申请已提交，管理员会通过你留下的联系方式与你联系。']);
    }

    // ===== 上传头像（≤5MB，支持 JPG/PNG/GIF/WEBP） =====
    case 'avatar_upload': {
        $u = api_require_active_user($pdo, trim((string)($body['token'] ?? api_bearer())));

        $data = $body['data'] ?? '';
        if (!is_string($data) || $data === '') api_out(400, ['error' => 'empty', 'message' => '请选择一张图片']);
        $bin = base64_decode($data, true);
        if ($bin === false || $bin === '') api_out(400, ['error' => 'bad_data', 'message' => '图片数据损坏']);

        $len = strlen($bin);
        if ($len > 5 * 1024 * 1024) api_out(413, ['error' => 'too_large', 'message' => '头像大小不能超过 5MB']);

        // 凭文件头判断类型（不依赖 getimagesize / fileinfo 扩展）
        if (substr($bin, 0, 3) === "\xFF\xD8\xFF")            $ext = 'jpg';
        elseif (substr($bin, 0, 8) === "\x89PNG\r\n\x1A\n")    $ext = 'png';
        elseif (substr($bin, 0, 6) === 'GIF87a' || substr($bin, 0, 6) === 'GIF89a') $ext = 'gif';
        elseif (substr($bin, 0, 4) === 'RIFF' && substr($bin, 8, 4) === 'WEBP')     $ext = 'webp';
        else api_out(415, ['error' => 'unsupported', 'message' => '仅支持 JPG / PNG / GIF / WEBP 格式']);

        $dir = api_avatar_dir();
        if (!is_dir($dir)) @mkdir($dir, 0755, true);
        if (!is_dir($dir) || !is_writable($dir)) api_out(500, ['error' => 'dir_unwritable', 'message' => '头像目录不可写，请联系管理员']);

        // 删掉旧头像（按文件名 basename，杜绝路径穿越）
        if (!empty($u['avatar'])) {
            $old = $dir . '/' . basename($u['avatar']);
            if (is_file($old)) @unlink($old);
        }

        $file = bin2hex(random_bytes(16)) . '.' . $ext;
        if (file_put_contents($dir . '/' . $file, $bin) === false)
            api_out(500, ['error' => 'write_failed', 'message' => '头像保存失败']);

        $pdo->prepare('UPDATE users SET avatar = ? WHERE id = ?')->execute([$file, $u['id']]);
        api_out(200, ['ok' => true, 'avatar' => $file, 'filename' => $file]);
    }

    // ===== 删除头像（恢复默认） =====
    case 'avatar_delete': {
        $u = api_require_active_user($pdo, trim((string)($body['token'] ?? api_bearer())));
        if (!empty($u['avatar'])) {
            $old = api_avatar_dir() . '/' . basename($u['avatar']);
            if (is_file($old)) @unlink($old);
        }
        $pdo->prepare('UPDATE users SET avatar = NULL WHERE id = ?')->execute([$u['id']]);
        api_out(200, ['ok' => true, 'avatar' => '']);
    }

    // ===== 发起好友申请 =====
    case 'friend_request': {
        $u = api_require_active_user($pdo, trim((string)($body['token'] ?? api_bearer())));
        $toName = trim((string)($body['to'] ?? ''));
        if ($toName === '') api_out(400, ['error' => 'bad_target', 'message' => '缺少对方用户 ID']);

        $stmt = $pdo->prepare('SELECT * FROM users WHERE username = ? AND status = 1 LIMIT 1');
        $stmt->execute([$toName]);
        $to = $stmt->fetch();
        if (!$to) api_out(404, ['error' => 'user_not_found', 'message' => '没有找到这个用户']);

        $meId = (int)$u['id'];
        $toId = (int)$to['id'];
        if ($toId === $meId) api_out(400, ['error' => 'self', 'message' => '不能添加自己为好友']);
        if ((int)($to['allow_friend_requests'] ?? 1) !== 1)
            api_out(403, ['error' => 'not_accepting', 'message' => '对方已关闭好友申请']);
        if (api_friend_status($pdo, $meId, $toId) === 'friends')
            api_out(400, ['error' => 'already', 'message' => '你们已经是好友了']);

        // 我是否已屏蔽对方 / 对方是否屏蔽了我
        $stmt = $pdo->prepare('SELECT 1 FROM blocks WHERE blocker = ? AND blocked = ?');
        $stmt->execute([$toId, $meId]);
        if ($stmt->fetch()) api_out(403, ['error' => 'blocked', 'message' => '你已被对方屏蔽，无法发送申请']);
        $stmt->execute([$meId, $toId]);
        if ($stmt->fetch()) api_out(400, ['error' => 'you_blocked', 'message' => '你已屏蔽该用户，请先在隐私设置中解除']);

        $message = api_cut_text(api_normalize_newlines(trim((string)($body['message'] ?? ''))), 200);
        // 取消同对的旧待处理申请，避免重复堆积
        $pdo->prepare('DELETE FROM friend_requests WHERE from_user = ? AND to_user = ? AND status = 0')
            ->execute([$meId, $toId]);
        $pdo->prepare('INSERT INTO friend_requests (from_user, to_user, message, status) VALUES (?, ?, ?, 0)')
            ->execute([$meId, $toId, $message]);
        $reqId = (int)$pdo->lastInsertId();

        // 通知对方
        $note = json_encode([
            'requestId' => $reqId,
            'from'      => $u['username'],
            'fromName'  => $u['display_name'] !== '' ? $u['display_name'] : $u['username'],
            'message'   => $message,
        ], JSON_UNESCAPED_UNICODE);
        $pdo->prepare('INSERT INTO notifications (user_id, type, payload) VALUES (?, \'friend_request\', ?)')
            ->execute([$toId, $note]);

        api_out(200, ['ok' => true, 'message' => '好友申请已发送']);
    }

    // ===== 处理好友申请：accept / reject / block =====
    case 'friend_respond': {
        $u = api_require_active_user($pdo, trim((string)($body['token'] ?? api_bearer())));
        $reqId = (int)($body['requestId'] ?? 0);
        // 路由用 $body['action']="friend_respond"；接受/拒绝/屏蔽的子动作单独放在 $body['act']，避免与路由键冲突
        $act = trim((string)($body['act'] ?? ''));
        if (!in_array($act, ['accept', 'reject', 'block'], true)) api_out(400, ['error' => 'bad_action', 'message' => '未知操作']);

        $stmt = $pdo->prepare('SELECT * FROM friend_requests WHERE id = ? AND to_user = ? LIMIT 1');
        $stmt->execute([$reqId, $u['id']]);
        $req = $stmt->fetch();
        if (!$req) api_out(404, ['error' => 'not_found', 'message' => '申请不存在或已被处理']);
        if ((int)$req['status'] !== 0) api_out(400, ['error' => 'handled', 'message' => '该申请已处理']);

        $fromId = (int)$req['from_user'];

        if ($act === 'accept') {
            $lo = min($u['id'], $fromId);
            $hi = max($u['id'], $fromId);
            $pdo->prepare('INSERT IGNORE INTO friends (user_a, user_b, last_active_a, last_active_b) VALUES (?, ?, NOW(), NOW())')
                ->execute([$lo, $hi]);
            $pdo->prepare('UPDATE friend_requests SET status = 1, handled_at = NOW() WHERE id = ?')->execute([$reqId]);

            $note = json_encode([
                'from'     => $u['username'],
                'fromName' => $u['display_name'] !== '' ? $u['display_name'] : $u['username'],
            ], JSON_UNESCAPED_UNICODE);
            $pdo->prepare('INSERT INTO notifications (user_id, type, payload) VALUES (?, \'friend_accepted\', ?)')
                ->execute([$fromId, $note]);
            api_out(200, ['ok' => true, 'message' => '已添加为好友']);
        }

        if ($act === 'reject') {
            $pdo->prepare('UPDATE friend_requests SET status = 2, handled_at = NOW() WHERE id = ?')->execute([$reqId]);
            api_out(200, ['ok' => true, 'message' => '已拒绝该申请']);
        }

        // block：把对方加入我的黑名单（对方此后无法再向我发申请），并拒绝当前申请
        $pdo->prepare('INSERT IGNORE INTO blocks (blocker, blocked) VALUES (?, ?)')->execute([$u['id'], $fromId]);
        $pdo->prepare('UPDATE friend_requests SET status = 3, handled_at = NOW() WHERE id = ?')->execute([$reqId]);
        api_out(200, ['ok' => true, 'message' => '已屏蔽该用户，对方将无法再向你发送好友申请']);
    }

    // ===== 删除好友 =====
    case 'friend_delete': {
        $u = api_require_active_user($pdo, trim((string)($body['token'] ?? api_bearer())));
        $name = trim((string)($body['user'] ?? ''));
        $stmt = $pdo->prepare('SELECT id FROM users WHERE username = ? LIMIT 1');
        $stmt->execute([$name]);
        $o = $stmt->fetch();
        if (!$o) api_out(404, ['error' => 'user_not_found', 'message' => '没有找到这个用户']);

        $lo = min($u['id'], (int)$o['id']);
        $hi = max($u['id'], (int)$o['id']);
        $pdo->prepare('DELETE FROM friends WHERE user_a = ? AND user_b = ?')->execute([$lo, $hi]);
        api_out(200, ['ok' => true, 'message' => '已删除该好友']);
    }

    // ===== 解除屏蔽 =====
    case 'unblock': {
        $u = api_require_active_user($pdo, trim((string)($body['token'] ?? api_bearer())));
        $name = trim((string)($body['user'] ?? ''));
        $stmt = $pdo->prepare('SELECT id FROM users WHERE username = ? LIMIT 1');
        $stmt->execute([$name]);
        $o = $stmt->fetch();
        if (!$o) api_out(404, ['error' => 'user_not_found', 'message' => '没有找到这个用户']);

        $pdo->prepare('DELETE FROM blocks WHERE blocker = ? AND blocked = ?')->execute([$u['id'], (int)$o['id']]);
        api_out(200, ['ok' => true, 'message' => '已解除屏蔽']);
    }

    // ===== 隐私：是否允许别人向我发好友申请 =====
    case 'set_allow_friend': {
        $u = api_require_active_user($pdo, trim((string)($body['token'] ?? api_bearer())));
        $allow = !empty($body['allow']) ? 1 : 0;
        $pdo->prepare('UPDATE users SET allow_friend_requests = ? WHERE id = ?')->execute([$allow, $u['id']]);
        api_out(200, [
            'ok'     => true,
            'allow'  => $allow === 1,
            'message' => $allow ? '已允许他人向你发送好友申请' : '已关闭好友申请',
        ]);
    }

    // ===== 单台设备的对外展示开关（自己看得到，别人看不到这一台） =====
    case 'device_hide': {
        $u = api_require_active_user($pdo, trim((string)($body['token'] ?? api_bearer())));
        $udid = trim((string)($body['udid'] ?? ''));
        if ($udid === '') api_out(400, ['error' => 'bad_device', 'message' => '请指定设备']);
        $hidden = !empty($body['hidden']) ? 1 : 0;

        $stmt = $pdo->prepare('SELECT id FROM user_devices WHERE user_id = ? AND udid = ? LIMIT 1');
        $stmt->execute([$u['id'], $udid]);
        if (!$stmt->fetch()) api_out(404, ['error' => 'device_not_found', 'message' => '这台设备不在你的账号下']);

        $pdo->prepare('UPDATE user_devices SET is_hidden = ? WHERE user_id = ? AND udid = ?')
            ->execute([$hidden, $u['id'], $udid]);

        api_out(200, [
            'ok'      => true,
            'hidden'  => $hidden === 1,
            'message' => $hidden ? '已设为不对外展示' : '已恢复对外展示',
        ]);
    }

    // ===== 心跳：每分钟上报一次活跃，好友据此看到「最后活跃时间」 =====
    case 'ping': {
        $u = api_require_active_user($pdo, trim((string)($body['token'] ?? api_bearer())));
        $pdo->prepare('UPDATE users SET last_active = NOW() WHERE id = ?')->execute([$u['id']]);
        $pdo->prepare('UPDATE friends SET last_active_a = NOW() WHERE user_a = ?')->execute([$u['id']]);
        $pdo->prepare('UPDATE friends SET last_active_b = NOW() WHERE user_b = ?')->execute([$u['id']]);
        api_out(200, ['ok' => true]);
    }

    // ===== 私信：普通用户 → 管理员；管理员 → 任意用户（两个方向都不需要好友关系） =====
    case 'send_message': {
        $u = api_require_active_user($pdo, trim((string)($body['token'] ?? api_bearer())));
        $to = trim((string)($body['to'] ?? ''));
        $content = trim((string)($body['content'] ?? ''));
        if ($content === '') api_out(400, ['error' => 'empty', 'message' => '消息不能为空']);
        $content = api_cut_text(api_normalize_newlines($content), 3000);
        if ($to === '') api_out(400, ['error' => 'bad_target', 'message' => '请指定接收人']);
        $stmt = $pdo->prepare('SELECT * FROM users WHERE username = ? AND status = 1 LIMIT 1');
        $stmt->execute([$to]);
        $toU = $stmt->fetch();
        if (!$toU) api_out(404, ['error' => 'user_not_found', 'message' => '接收人不存在']);
        $senderIsAdmin = (int)($u['is_admin'] ?? 0) === 1;
        $targetIsAdmin = (int)($toU['is_admin'] ?? 0) === 1;
        // 普通用户只能发给管理员；管理员可以发给任何人（含回复用户的提问）
        if (!$senderIsAdmin && !$targetIsAdmin)
            api_out(403, ['error' => 'not_allowed', 'message' => '对方不是管理员，无法发送']);
        if ((int)$toU['id'] === (int)$u['id']) api_out(400, ['error' => 'self', 'message' => '不能给自己发消息']);
        $pdo->prepare('INSERT INTO messages (from_user, to_user, content) VALUES (?, ?, ?)')
            ->execute([$u['id'], $toU['id'], $content]);
        api_out(200, ['ok' => true, 'message' => $senderIsAdmin ? '已发送' : '已发送给管理员']);
    }

    // ===== 标记私信已读（id>0 单条，否则全部） =====
    case 'mark_message_read': {
        $u = api_require_active_user($pdo, trim((string)($body['token'] ?? api_bearer())));
        $id = (int)($body['id'] ?? 0);
        if ($id > 0)
            $pdo->prepare('UPDATE messages SET is_read = 1 WHERE id = ? AND to_user = ?')->execute([$id, $u['id']]);
        else
            $pdo->prepare('UPDATE messages SET is_read = 1 WHERE to_user = ?')->execute([$u['id']]);
        api_out(200, ['ok' => true]);
    }

    // ===== 删除单条私信 =====
    case 'delete_message': {
        $u = api_require_active_user($pdo, trim((string)($body['token'] ?? api_bearer())));
        $id = (int)($body['id'] ?? 0);
        if ($id <= 0) api_out(400, ['error' => 'bad_id']);
        $pdo->prepare('DELETE FROM messages WHERE id = ? AND to_user = ?')->execute([$id, $u['id']]);
        api_out(200, ['ok' => true]);
    }

    // ===== 清空自己的收件箱 =====
    case 'clear_messages': {
        $u = api_require_active_user($pdo, trim((string)($body['token'] ?? api_bearer())));
        $pdo->prepare('DELETE FROM messages WHERE to_user = ?')->execute([$u['id']]);
        api_out(200, ['ok' => true, 'message' => '收件箱已清空']);
    }

    // ===== 删除单条通知 =====
    case 'delete_notification': {
        $u = api_require_active_user($pdo, trim((string)($body['token'] ?? api_bearer())));
        $id = (int)($body['id'] ?? 0);
        if ($id <= 0) api_out(400, ['error' => 'bad_id']);
        $pdo->prepare('DELETE FROM notifications WHERE id = ? AND user_id = ?')->execute([$id, $u['id']]);
        api_out(200, ['ok' => true]);
    }

    // ===== 标记通知已读（id>0 单条，否则全部） =====
    case 'mark_notification_read': {
        $u = api_require_active_user($pdo, trim((string)($body['token'] ?? api_bearer())));
        $id = (int)($body['id'] ?? 0);
        if ($id > 0)
            $pdo->prepare('UPDATE notifications SET is_read = 1 WHERE id = ? AND user_id = ?')->execute([$id, $u['id']]);
        else
            $pdo->prepare('UPDATE notifications SET is_read = 1 WHERE user_id = ?')->execute([$u['id']]);
        api_out(200, ['ok' => true]);
    }

    // ===== 清空通知 =====
    case 'clear_notifications': {
        $u = api_require_active_user($pdo, trim((string)($body['token'] ?? api_bearer())));
        $pdo->prepare('DELETE FROM notifications WHERE user_id = ?')->execute([$u['id']]);
        api_out(200, ['ok' => true, 'message' => '通知已清空']);
    }

    default:
        api_out(400, ['error' => 'unknown_action']);
}
