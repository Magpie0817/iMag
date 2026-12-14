<?php
/**
 * 后台可编辑的运行时设置。
 *
 * 存 MySQL 的 app_settings（key/value），空白时回落到 config.php 里的常量：
 * 这样密钥之类的配置可以直接在后台页面上改，不用再动文件、也不用重启 PHP。
 * 读失败（表不存在 / 权限不足）时静默回落，接口不会因此 500。
 */

function imag_settings_ensure(PDO $pdo): void
{
    static $done = false;
    if ($done) return;
    $done = true;
    try {
        $pdo->exec(
            'CREATE TABLE IF NOT EXISTS app_settings (
                k          VARCHAR(64) PRIMARY KEY,
                v          TEXT        NOT NULL,
                updated_at TIMESTAMP DEFAULT CURRENT_TIMESTAMP ON UPDATE CURRENT_TIMESTAMP
            ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4'
        );
    } catch (Throwable $e) {
        error_log('settings ensure: ' . $e->getMessage());
    }
}

/** 读一个设置项；库里没有（或为空）时返回 $default。 */
function imag_setting(PDO $pdo, string $key, string $default = ''): string
{
    imag_settings_ensure($pdo);
    try {
        $stmt = $pdo->prepare('SELECT v FROM app_settings WHERE k = ?');
        $stmt->execute([$key]);
        $row = $stmt->fetch();
        if ($row && trim((string)$row['v']) !== '') return (string)$row['v'];
    } catch (Throwable $e) {
        error_log('settings read: ' . $e->getMessage());
    }
    return $default;
}

/** 写一个设置项；$value 为空表示删除该键（回到 config.php 的默认值）。 */
function imag_setting_set(PDO $pdo, string $key, string $value): void
{
    imag_settings_ensure($pdo);
    try {
        if (trim($value) === '') {
            $pdo->prepare('DELETE FROM app_settings WHERE k = ?')->execute([$key]);
            return;
        }
        $pdo->prepare(
            'INSERT INTO app_settings (k, v, updated_at) VALUES (?, ?, NOW())
             ON DUPLICATE KEY UPDATE v = VALUES(v), updated_at = NOW()'
        )->execute([$key, $value]);
    } catch (Throwable $e) {
        error_log('settings write: ' . $e->getMessage());
    }
}

/** 密钥掩码：只露头尾各 4 位，后台页面用来回显「已经填过了」。 */
function imag_mask_secret(string $s): string
{
    $s = trim($s);
    $len = strlen($s);
    if ($len === 0) return '';
    if ($len <= 8) return str_repeat('*', $len);
    return substr($s, 0, 4) . str_repeat('*', min(12, $len - 8)) . substr($s, -4);
}
