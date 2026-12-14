<?php
/**
 * 每日活跃记录。
 *
 * `users.last_active` 只留「最后一次」时间：能算出此刻的月活/日活，但算不出
 * 「昨天有多少人用过」—— 而没有这个，概览页就只剩一个孤零零的数字，看不出走势。
 *
 * 这里按 (user_id, day) 记一行，主键天然去重，概览页的日活曲线直接查这张表。
 * 写入用 INSERT IGNORE：撞主键就什么也不做，单次成本只有一次唯一索引查找。
 */

function imag_activity_ensure(PDO $pdo): void
{
    static $done = false;
    if ($done) return;
    $done = true;
    try {
        $pdo->exec(
            'CREATE TABLE IF NOT EXISTS user_activity_days (
                user_id INT  NOT NULL,
                day     DATE NOT NULL,
                PRIMARY KEY (user_id, day),
                KEY idx_day (day)
            ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4'
        );
    } catch (Throwable $e) {
        error_log('activity ensure: ' . $e->getMessage());
    }
}

/**
 * 记一次「今天来过」。每个请求最多写一次（同一用户在同一请求里多次鉴权只算一次）。
 * 鉴权失败、账号封禁的情况不会走到这里。
 */
function imag_touch_activity(PDO $pdo, int $userId): void
{
    if ($userId <= 0) return;

    static $touched = [];
    if (isset($touched[$userId])) return;
    $touched[$userId] = true;

    try {
        imag_activity_ensure($pdo);
        $pdo->prepare('INSERT IGNORE INTO user_activity_days (user_id, day) VALUES (?, CURDATE())')
            ->execute([$userId]);
    } catch (Throwable $e) {
        // 活跃统计失败绝不能让正常请求失败
    }
}

// ---------------------------------------------------------------- 游客

/**
 * 游客活跃。
 *
 * 只统计登录用户的话，月活会明显偏低：大量用户只是连一下设备、看看商店、
 * 打开一个验机码，全程不登录。客户端为每个安装生成一个随机 32 位 id
 * （X-Client-Anon 头），这里按 (anon_id, day) 记一行。
 *
 * 不收集任何硬件信息：这个 id 是随机 GUID，卸载重装就换一个，
 * 只能回答「今天有多少台设备来过」，不能把行为串成同一个人的历史。
 */
function imag_guest_ensure(PDO $pdo): void
{
    static $done = false;
    if ($done) return;
    $done = true;
    try {
        $pdo->exec(
            'CREATE TABLE IF NOT EXISTS guest_activity_days (
                anon_id CHAR(32) NOT NULL,
                day     DATE     NOT NULL,
                PRIMARY KEY (anon_id, day),
                KEY idx_day (day)
            ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4'
        );
    } catch (Throwable $e) {
        error_log('guest activity ensure: ' . $e->getMessage());
    }
}

/**
 * 记一次游客足迹。id 格式不对直接忽略 —— 这个头是客户端自己生成的，
 * 但也不能让任意字符串进库（主键 32 字符，超长会截断成同一个值）。
 */
function imag_touch_guest(PDO $pdo, string $anon): void
{
    $anon = strtolower(trim($anon));
    if ($anon === '' || strlen($anon) !== 32 || !preg_match('/^[0-9a-f]{32}$/', $anon)) return;

    static $done = false;
    if ($done) return;
    $done = true;

    try {
        imag_guest_ensure($pdo);
        $pdo->prepare('INSERT IGNORE INTO guest_activity_days (anon_id, day) VALUES (?, CURDATE())')
            ->execute([$anon]);
    } catch (Throwable $e) {
        // 同上：统计失败不影响业务
    }
}
