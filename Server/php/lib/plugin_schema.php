<?php
/**
 * 插件平台公共：建表 / 取包路径。
 * 被 api/plugins.php、dev/*.php、admin/plugins.php 引用。
 *
 * 状态约定：
 *   plugin_versions.status  0=待审核 1=已上架 2=已拒绝 3=已下架
 *   plugins.status          1=正常  0=隐藏（整插件下架）
 */

function plugin_ensure_schema(PDO $pdo): void
{
    $pdo->exec(
        'CREATE TABLE IF NOT EXISTS plugins (
            id             VARCHAR(80)  NOT NULL PRIMARY KEY,
            name           VARCHAR(100) NOT NULL DEFAULT \'\',
            summary        VARCHAR(255) NOT NULL DEFAULT \'\',
            description    MEDIUMTEXT   NULL,
            category       VARCHAR(32)  NOT NULL DEFAULT \'other\',
            author_user_id INT          NOT NULL DEFAULT 0,
            author_name    VARCHAR(64)  NOT NULL DEFAULT \'\',
            homepage       VARCHAR(255) NOT NULL DEFAULT \'\',
            downloads      INT          NOT NULL DEFAULT 0,
            status         TINYINT      NOT NULL DEFAULT 1,
            status_note    VARCHAR(255) NOT NULL DEFAULT \'\',
            created_at     DATETIME     NOT NULL,
            updated_at     DATETIME     NOT NULL,
            KEY idx_author (author_user_id)
        ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4'
    );
    $pdo->exec(
        'CREATE TABLE IF NOT EXISTS plugin_versions (
            id              INT AUTO_INCREMENT PRIMARY KEY,
            plugin_id       VARCHAR(80)  NOT NULL,
            version         VARCHAR(32)  NOT NULL,
            name            VARCHAR(100) NOT NULL DEFAULT \'\',
            summary         VARCHAR(255) NOT NULL DEFAULT \'\',
            description     MEDIUMTEXT   NULL,
            category        VARCHAR(32)  NOT NULL DEFAULT \'other\',
            min_app_version VARCHAR(32)  NOT NULL DEFAULT \'\',
            permissions     VARCHAR(255) NOT NULL DEFAULT \'\',
            manifest_json   MEDIUMTEXT   NULL,
            tool_json       TEXT         NULL,
            page_entry      VARCHAR(190) NOT NULL DEFAULT \'\',
            readme          MEDIUMTEXT   NULL,
            changelog       TEXT         NULL,
            file_name       VARCHAR(160) NOT NULL DEFAULT \'\',
            file_size       BIGINT       NOT NULL DEFAULT 0,
            sha256          CHAR(64)     NOT NULL DEFAULT \'\',
            sig             VARCHAR(160) NOT NULL DEFAULT \'\',
            status          TINYINT      NOT NULL DEFAULT 0,
            review_note     VARCHAR(500) NOT NULL DEFAULT \'\',
            created_at      DATETIME     NOT NULL,
            reviewed_at     DATETIME     NULL,
            reviewed_by     VARCHAR(64)  NULL,
            UNIQUE KEY uk_plugin_version (plugin_id, version),
            KEY idx_status (status),
            KEY idx_plugin (plugin_id)
        ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4'
    );
    $pdo->exec(
        'CREATE TABLE IF NOT EXISTS plugin_reports (
            id          INT AUTO_INCREMENT PRIMARY KEY,
            plugin_id   VARCHAR(80)  NOT NULL,
            version     VARCHAR(32)  NOT NULL DEFAULT \'\',
            user_id     INT          NOT NULL DEFAULT 0,
            username    VARCHAR(64)  NOT NULL DEFAULT \'\',
            reason      VARCHAR(32)  NOT NULL DEFAULT \'other\',
            detail      VARCHAR(600) NOT NULL DEFAULT \'\',
            status      TINYINT      NOT NULL DEFAULT 0,
            created_at  DATETIME     NOT NULL,
            handled_at  DATETIME     NULL,
            handled_by  VARCHAR(64)  NULL,
            KEY idx_plugin (plugin_id),
            KEY idx_status (status)
        ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4'
    );

    // 旧库补列（已存在时 ALTER 抛错，忽略）
    try { $pdo->exec('ALTER TABLE users ADD COLUMN is_plugin_dev TINYINT NOT NULL DEFAULT 0'); } catch (Throwable $e) { }
    try { $pdo->exec('ALTER TABLE users ADD COLUMN title VARCHAR(32) NULL'); } catch (Throwable $e) { }
    try { $pdo->exec("ALTER TABLE users ADD COLUMN title_color VARCHAR(16) NOT NULL DEFAULT 'gold'"); } catch (Throwable $e) { }
    try { $pdo->exec("ALTER TABLE users ADD COLUMN display_name VARCHAR(64) NOT NULL DEFAULT ''"); } catch (Throwable $e) { }
    try { $pdo->exec('ALTER TABLE plugins ADD COLUMN homepage VARCHAR(255) NOT NULL DEFAULT \'\''); } catch (Throwable $e) { }
    try { $pdo->exec('ALTER TABLE plugins ADD COLUMN status_note VARCHAR(255) NOT NULL DEFAULT \'\''); } catch (Throwable $e) { }
    try { $pdo->exec('ALTER TABLE plugin_versions ADD COLUMN sig VARCHAR(160) NOT NULL DEFAULT \'\''); } catch (Throwable $e) { }
}

/** 插件文件存储目录（容器内 /var/lib/imag-data/plugins；宿主 ./data/plugins）。 */
function plugin_data_dir(): string
{
    $base = getenv('IMAG_DATA_DIR');
    if ($base === false || $base === '') $base = '/var/lib/imag-data';
    $dir = rtrim($base, '/') . '/plugins';
    if (!is_dir($dir)) @mkdir($dir, 0775, true);
    return $dir;
}

/** 某个插件版本 zip 的落盘路径（id/version 必须已校验过）。 */
function plugin_zip_path(string $id, string $version): string
{
    return plugin_data_dir() . '/' . $id . '/' . $version . '.zip';
}

/** 状态文案。 */
function plugin_version_status_text(int $st): string
{
    return [0 => '待审核', 1 => '已上架', 2 => '已拒绝', 3 => '已下架'][$st] ?? '未知';
}

/** 举报理由。 */
function plugin_report_reasons(): array
{
    return [
        'malware'    => '恶意软件 / 窃取数据',
        'privacy'    => '隐私问题',
        'broken'     => '无法使用 / 严重故障',
        'misleading' => '描述与功能不符',
        'other'      => '其他',
    ];
}

// ============================================================ 平台签名（ECDSA P-256 / SHA-256）

/** 签名密钥目录（在数据卷里，不在 web 根，无法从公网直接访问）。 */
function plugin_key_dir(): string
{
    $base = getenv('IMAG_DATA_DIR');
    if ($base === false || $base === '') $base = '/var/lib/imag-data';
    $dir = rtrim($base, '/') . '/keys';
    if (!is_dir($dir)) @mkdir($dir, 0700, true);
    return $dir;
}

function plugin_sign_private_key_path(): string
{
    return plugin_key_dir() . '/plugin_sign_ec_private.pem';
}

function plugin_sign_public_key_path(): string
{
    return plugin_key_dir() . '/plugin_sign_ec_public.pem';
}

/**
 * 确保平台签名密钥存在（P-256）；不存在就生成一对并落盘。
 * 返回 [私钥 PEM, 公钥 PEM]；OpenSSL 不可用或读写出错返回 null。
 */
function plugin_ensure_signing_keys(): ?array
{
    $privPath = plugin_sign_private_key_path();
    $pubPath  = plugin_sign_public_key_path();
    if (is_file($privPath) && is_file($pubPath)) {
        $priv = @file_get_contents($privPath);
        $pub  = @file_get_contents($pubPath);
        if ($priv && $pub) return [$priv, $pub];
    }
    if (!function_exists('openssl_pkey_new')) return null;
    $key = @openssl_pkey_new(['private_key_type' => OPENSSL_KEYTYPE_EC, 'curve_name' => 'prime256v1']);
    if (!$key) return null;
    $privPem = '';
    if (!@openssl_pkey_export($key, $privPem) || $privPem === '') return null;
    $d = @openssl_pkey_get_details($key);
    if (!$d || empty($d['key'])) return null;
    @file_put_contents($privPath, $privPem);
    @chmod($privPath, 0600);
    @file_put_contents($pubPath, $d['key']);
    @chmod($pubPath, 0644);
    return [$privPem, $d['key']];
}

/**
 * 签名覆盖的规范化串：imag-plugin-v1|{id}|{version}|{sha256小写}|{size}
 * 客户端（PluginManager.StoreSignPayload）与这里的格式必须完全一致。
 */
function plugin_sign_payload(string $id, string $version, string $sha256, int $size): string
{
    return 'imag-plugin-v1|' . $id . '|' . $version . '|' . strtolower($sha256) . '|' . $size;
}

/** 对某个版本的 zip 元数据签名（ECDSA P-256 / SHA-256，ASN.1 DER，base64）。失败返回 ''。 */
function plugin_sign_version_values(string $id, string $version, string $sha256, int $size): string
{
    $keys = plugin_ensure_signing_keys();
    if (!$keys) return '';
    $key = @openssl_pkey_get_private($keys[0]);
    if (!$key) return '';
    $sig = '';
    if (!@openssl_sign(plugin_sign_payload($id, $version, $sha256, $size), $sig, $key, OPENSSL_ALGO_SHA256)) return '';
    return base64_encode($sig);
}

/** 给某版本签名并把 sig 写进库；返回 ['ok'=>bool,'sig'=>string,'error'=>string]。 */
function plugin_sign_and_store(PDO $pdo, string $id, string $version): array
{
    $st = $pdo->prepare('SELECT sha256, file_size FROM plugin_versions WHERE plugin_id = ? AND version = ? LIMIT 1');
    $st->execute([$id, $version]);
    $row = $st->fetch();
    if (!$row) return ['ok' => false, 'sig' => '', 'error' => '版本不存在'];
    $sig = plugin_sign_version_values($id, $version, (string)$row['sha256'], (int)$row['file_size']);
    if ($sig === '') return ['ok' => false, 'sig' => '', 'error' => '平台签名失败（OpenSSL 不可用或签名密钥无法读取）'];
    $pdo->prepare('UPDATE plugin_versions SET sig = ? WHERE plugin_id = ? AND version = ?')->execute([$sig, $id, $version]);
    return ['ok' => true, 'sig' => $sig, 'error' => ''];
}

/** 公钥（SPKI DER 的 base64 单行；客户端内置同一份用于验签）。 */
function plugin_public_key_b64(): string
{
    $keys = plugin_ensure_signing_keys();
    if (!$keys) return '';
    $b64 = '';
    foreach (preg_split('/\r?\n/', $keys[1]) as $line) {
        $line = trim($line);
        if ($line === '' || strncmp($line, '-----', 5) === 0) continue;
        $b64 .= $line;
    }
    return $b64;
}
