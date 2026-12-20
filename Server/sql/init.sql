-- iMag 后台数据库初始化
CREATE TABLE IF NOT EXISTS releases (
  id           INT AUTO_INCREMENT PRIMARY KEY,
  version      VARCHAR(32)  NOT NULL,
  changelog    TEXT,
  download_url VARCHAR(512),
  mandatory    TINYINT DEFAULT 0,
  published    TINYINT DEFAULT 1,
  created_at   TIMESTAMP DEFAULT CURRENT_TIMESTAMP
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;

CREATE TABLE IF NOT EXISTS device_config (
  id         INT PRIMARY KEY,
  payload    JSON NOT NULL,
  updated_at TIMESTAMP DEFAULT CURRENT_TIMESTAMP ON UPDATE CURRENT_TIMESTAMP
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;

-- 初始化设备配置行（id 固定为 1，客户端拉取的就是这一行）
INSERT INTO device_config (id, payload)
VALUES (1, '{"images":{},"models":{}}')
ON DUPLICATE KEY UPDATE id = id;

-- 可选：预置一条示例发布记录（上线前可自行删除）
INSERT INTO releases (version, changelog, download_url, mandatory, published)
VALUES ('1.0.0', '初始版本', '', 0, 1);

-- 崩溃日志表：客户端崩溃时上报，供后台排查（api/crash.php 也会自动建表，这里一并纳入初始化脚本）
CREATE TABLE IF NOT EXISTS crashes (
  id          INT AUTO_INCREMENT PRIMARY KEY,
  app_version VARCHAR(64),
  kind        VARCHAR(32),
  os          VARCHAR(128),
  detail      MEDIUMTEXT,
  received_at TIMESTAMP DEFAULT CURRENT_TIMESTAMP
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;

-- ============================================================
-- 账号系统（iMarth Passport）
-- api/auth.php 也会自动建表，这里一并纳入初始化脚本，
-- 保证新建库 / 重新初始化时结构一致。
-- ============================================================
CREATE TABLE IF NOT EXISTS users (
  id              INT AUTO_INCREMENT PRIMARY KEY,
  username        VARCHAR(32)  NOT NULL UNIQUE,
  email           VARCHAR(190) NULL,
  display_name    VARCHAR(64)  NOT NULL DEFAULT '',
  password_hash   VARCHAR(255) NOT NULL,
  status          TINYINT      NOT NULL DEFAULT 1,   -- 1=正常 0=已禁用
  failed_attempts INT          NOT NULL DEFAULT 0,
  locked_until    DATETIME     NULL,
  created_at      TIMESTAMP    DEFAULT CURRENT_TIMESTAMP,
  last_login_at   DATETIME     NULL,
  last_login_ip   VARCHAR(45)  NULL
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;

CREATE TABLE IF NOT EXISTS user_sessions (
  token       CHAR(64)    PRIMARY KEY,
  user_id     INT         NOT NULL,
  created_at  TIMESTAMP   DEFAULT CURRENT_TIMESTAMP,
  expires_at  DATETIME    NOT NULL,
  last_seen   DATETIME    NULL,
  ip          VARCHAR(45) NULL,
  ua          VARCHAR(190) NULL,
  KEY idx_user (user_id),
  CONSTRAINT fk_session_user FOREIGN KEY (user_id) REFERENCES users(id) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;

-- ============================================================
-- 经验值 / 设备记录 / 排行榜
-- api/account.php 也会自动建表与补列，这里纳入初始化脚本保持一致。
-- ============================================================
ALTER TABLE users ADD COLUMN exp INT NOT NULL DEFAULT 0;

CREATE TABLE IF NOT EXISTS user_devices (
  id           INT AUTO_INCREMENT PRIMARY KEY,
  user_id      INT NOT NULL,
  udid         VARCHAR(64)  NOT NULL,
  serial       VARCHAR(64)  NULL,
  ios_version  VARCHAR(32)  NULL,
  product_type VARCHAR(32)  NULL,
  capacity     VARCHAR(16)  NULL,
  first_seen   DATETIME     DEFAULT CURRENT_TIMESTAMP,
  last_seen    DATETIME     DEFAULT CURRENT_TIMESTAMP,
  UNIQUE KEY uniq_user_udid (user_id, udid),
  KEY idx_user (user_id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;

CREATE TABLE IF NOT EXISTS exp_logs (
  id         INT AUTO_INCREMENT PRIMARY KEY,
  user_id    INT NOT NULL,
  event      VARCHAR(32) NOT NULL,
  amount     INT NOT NULL,
  ref        VARCHAR(64) NOT NULL DEFAULT '',
  uniq_key   VARCHAR(140) NOT NULL,
  created_at TIMESTAMP DEFAULT CURRENT_TIMESTAMP,
  UNIQUE KEY uniq_key (uniq_key),
  KEY idx_user (user_id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;

-- 个人简介 / 头衔（api/auth.php 与 api/account.php 也会自动补列）
ALTER TABLE users ADD COLUMN bio VARCHAR(200) NOT NULL DEFAULT '';
ALTER TABLE users ADD COLUMN title VARCHAR(32) NULL;
ALTER TABLE users ADD COLUMN title_color VARCHAR(16) NOT NULL DEFAULT 'gold';

-- 隐私：是否对外展示自己的设备（1 = 展示，0 = 别人看不到）
ALTER TABLE users ADD COLUMN device_public TINYINT NOT NULL DEFAULT 1;

-- 管理员（可接收普通用户私信、主页不展示设备）/ 开发者权限（可自行打开「开发人员模式」）
ALTER TABLE users ADD COLUMN is_admin TINYINT NOT NULL DEFAULT 0;
ALTER TABLE users ADD COLUMN can_developer TINYINT NOT NULL DEFAULT 0;

-- 封禁申诉单（被封禁账号唯一保留的在线入口；api_ensure_schema 也会自动建表）
CREATE TABLE IF NOT EXISTS account_appeals (
  id         INT AUTO_INCREMENT PRIMARY KEY,
  user_id    INT NOT NULL,
  username   VARCHAR(32)  NOT NULL,
  reason     VARCHAR(600) NOT NULL DEFAULT '',
  status     TINYINT      NOT NULL DEFAULT 0,
  created_at TIMESTAMP    DEFAULT CURRENT_TIMESTAMP,
  handled_at DATETIME     NULL,
  KEY idx_status (status),
  KEY idx_user (user_id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;

-- ============================================================
-- 激活锁查询（专业验机）与 iBoot 对照表
-- api/fmi.php、api/iboot.php 也会自动建表，这里一并纳入初始化脚本。
-- ============================================================

-- 后台可编辑的运行时设置（后台「激活锁查询」页写入，api/fmi.php 读取；
-- 写入的键优先于 config.php 里的常量，改完立即生效）
CREATE TABLE IF NOT EXISTS app_settings (
  k          VARCHAR(64) PRIMARY KEY,
  v          TEXT        NOT NULL,
  updated_at TIMESTAMP DEFAULT CURRENT_TIMESTAMP ON UPDATE CURRENT_TIMESTAMP
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;

-- iBoot 版本 ↔ iOS 版本 对照表：客户端正常模式每次连接上报一条，
-- 恢复 / DFU 模式用 SRTG 反查；同一 iBoot 对应多个版本时客户端显示区间。
CREATE TABLE IF NOT EXISTS iboot_map (
  id            INT AUTO_INCREMENT PRIMARY KEY,
  iboot         VARCHAR(64) NOT NULL,
  product_type  VARCHAR(32) NOT NULL DEFAULT '',
  ios_version   VARCHAR(24) NOT NULL,
  build_version VARCHAR(24) NOT NULL DEFAULT '',
  hits          INT NOT NULL DEFAULT 1,
  first_seen    DATETIME NOT NULL,
  last_seen     DATETIME NOT NULL,
  UNIQUE KEY uk_iboot (iboot, product_type, ios_version),
  KEY idx_iboot (iboot)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;

-- 激活锁查询缓存与调用日志（api/fmi.php 也会自建，结构必须一致）。
-- 同一标识 48 小时内复用；失败结果只压 10 分钟，避免连点重复下单。
CREATE TABLE IF NOT EXISTS fmi_cache (
  sn         VARCHAR(24) PRIMARY KEY,
  fmi        VARCHAR(8)  NOT NULL DEFAULT 'unknown',
  model      VARCHAR(96) NOT NULL DEFAULT '',
  payload    TEXT        NOT NULL,
  checked_at DATETIME    NOT NULL,
  hits       INT         NOT NULL DEFAULT 0,
  KEY idx_checked (checked_at)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;

CREATE TABLE IF NOT EXISTS fmi_logs (
  id         INT AUTO_INCREMENT PRIMARY KEY,
  user_id    INT NOT NULL,
  sn         VARCHAR(24) NOT NULL,
  fmi        VARCHAR(8)  NOT NULL DEFAULT '',
  cached     TINYINT NOT NULL DEFAULT 0,
  ok         TINYINT NOT NULL DEFAULT 1,
  note       VARCHAR(255) NOT NULL DEFAULT '',
  created_at TIMESTAMP DEFAULT CURRENT_TIMESTAMP,
  KEY idx_user_day (user_id, created_at)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;

-- 每日活跃：鉴权通过时按 (user_id, day) 记一行，主键去重。
-- 概览页的月活/周活/日活与 14 天曲线都查这张表；users.last_active 只有最后一次，
-- 算得出当下，算不出昨天。
CREATE TABLE IF NOT EXISTS user_activity_days (
  user_id INT  NOT NULL,
  day     DATE NOT NULL,
  PRIMARY KEY (user_id, day),
  KEY idx_day (day)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;

-- 云验机图片：一图一行（原来 8 张塞进一个 LONGTEXT，整包 JSON 能到 20 MB，
-- 一旦被 max_allowed_packet / 列长度截断，报告能看、图片整段消失且不报错）。
-- cloud_checks 也由 api/cloudcheck.php 自动创建，这里一并列出。
CREATE TABLE IF NOT EXISTS cloud_checks (
  code        CHAR(6)      PRIMARY KEY,
  device      JSON         NOT NULL,
  items       JSON         NOT NULL,
  images      LONGTEXT     NOT NULL,
  summary     VARCHAR(160) NOT NULL DEFAULT '',
  image_count TINYINT      NOT NULL DEFAULT 0,
  owner_id    INT          NULL,
  created_at  DATETIME     NOT NULL,
  expires_at  DATETIME     NOT NULL,
  ip          VARCHAR(45)  NULL,
  KEY idx_expires (expires_at),
  KEY idx_ip (ip, created_at),
  KEY idx_owner (owner_id, created_at)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;

CREATE TABLE IF NOT EXISTS cloud_images (
  code  CHAR(6)     NOT NULL,
  seq   TINYINT     NOT NULL,
  mime  VARCHAR(32) NOT NULL,
  bytes MEDIUMBLOB  NOT NULL,
  PRIMARY KEY (code, seq)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;

-- 应用市场：每天一份榜单价格快照，用于算「今日降价 / 限免」。
-- store_prices 存每个应用最近一次抓到的价格与展示信息；
-- store_price_log 一天一行，比较今天与上一次快照才知道是涨价、降价还是限免。
CREATE TABLE IF NOT EXISTS store_prices (
  app_id     VARCHAR(24)  NOT NULL PRIMARY KEY,
  name       VARCHAR(200) NOT NULL DEFAULT '',
  artist     VARCHAR(200) NOT NULL DEFAULT '',
  icon       VARCHAR(500) NOT NULL DEFAULT '',
  url        VARCHAR(300) NOT NULL DEFAULT '',
  price      DECIMAL(10,2) NOT NULL DEFAULT 0,
  currency   VARCHAR(8)   NOT NULL DEFAULT 'CNY',
  chart      VARCHAR(8)   NOT NULL DEFAULT '',
  genre      VARCHAR(8)   NOT NULL DEFAULT '',
  first_seen DATE NULL,
  on_paid_at DATE NULL,
  last_check DATE NULL,
  alive      TINYINT     NOT NULL DEFAULT 1,
  updated_at DATETIME     NOT NULL,
  KEY idx_check (alive, last_check)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;

CREATE TABLE IF NOT EXISTS store_price_log (
  app_id   VARCHAR(24) NOT NULL,
  day      DATE        NOT NULL,
  price    DECIMAL(10,2) NOT NULL DEFAULT 0,
  currency VARCHAR(8)  NOT NULL DEFAULT 'CNY',
  PRIMARY KEY (app_id, day),
  KEY idx_day (day)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;

-- 扫描游标 / 节流时间戳（k-v），删了不影响正确性，只影响扫描的连续性
CREATE TABLE IF NOT EXISTS store_scan_state (
  k VARCHAR(32)  NOT NULL PRIMARY KEY,
  v VARCHAR(200) NOT NULL DEFAULT ''
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;

-- ===== 插件平台（第三方插件 / 开发者上传 / 审核）=====
ALTER TABLE users ADD COLUMN is_plugin_dev TINYINT NOT NULL DEFAULT 0;

CREATE TABLE IF NOT EXISTS plugins (
  id             VARCHAR(80)  NOT NULL PRIMARY KEY,
  name           VARCHAR(100) NOT NULL DEFAULT '',
  summary        VARCHAR(255) NOT NULL DEFAULT '',
  description    MEDIUMTEXT   NULL,
  category       VARCHAR(32)  NOT NULL DEFAULT 'other',
  author_user_id INT          NOT NULL DEFAULT 0,
  author_name    VARCHAR(64)  NOT NULL DEFAULT '',
  homepage       VARCHAR(255) NOT NULL DEFAULT '',
  downloads      INT          NOT NULL DEFAULT 0,
  status         TINYINT      NOT NULL DEFAULT 1,
  status_note    VARCHAR(255) NOT NULL DEFAULT '',
  created_at     DATETIME     NOT NULL,
  updated_at     DATETIME     NOT NULL,
  KEY idx_author (author_user_id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;

CREATE TABLE IF NOT EXISTS plugin_versions (
  id              INT AUTO_INCREMENT PRIMARY KEY,
  plugin_id       VARCHAR(80)  NOT NULL,
  version         VARCHAR(32)  NOT NULL,
  name            VARCHAR(100) NOT NULL DEFAULT '',
  summary         VARCHAR(255) NOT NULL DEFAULT '',
  description     MEDIUMTEXT   NULL,
  category        VARCHAR(32)  NOT NULL DEFAULT 'other',
  min_app_version VARCHAR(32)  NOT NULL DEFAULT '',
  permissions     VARCHAR(255) NOT NULL DEFAULT '',
  manifest_json   MEDIUMTEXT   NULL,
  tool_json       TEXT         NULL,
  page_entry      VARCHAR(190) NOT NULL DEFAULT '',
  readme          MEDIUMTEXT   NULL,
  changelog       TEXT         NULL,
  file_name       VARCHAR(160) NOT NULL DEFAULT '',
  file_size       BIGINT       NOT NULL DEFAULT 0,
  sha256          CHAR(64)     NOT NULL DEFAULT '',
  sig             VARCHAR(160) NOT NULL DEFAULT '',
  status          TINYINT      NOT NULL DEFAULT 0,
  review_note     VARCHAR(500) NOT NULL DEFAULT '',
  created_at      DATETIME     NOT NULL,
  reviewed_at     DATETIME     NULL,
  reviewed_by     VARCHAR(64)  NULL,
  UNIQUE KEY uk_plugin_version (plugin_id, version),
  KEY idx_status (status),
  KEY idx_plugin (plugin_id)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;

CREATE TABLE IF NOT EXISTS plugin_reports (
  id          INT AUTO_INCREMENT PRIMARY KEY,
  plugin_id   VARCHAR(80)  NOT NULL,
  version     VARCHAR(32)  NOT NULL DEFAULT '',
  user_id     INT          NOT NULL DEFAULT 0,
  username    VARCHAR(64)  NOT NULL DEFAULT '',
  reason      VARCHAR(32)  NOT NULL DEFAULT 'other',
  detail      VARCHAR(600) NOT NULL DEFAULT '',
  status      TINYINT      NOT NULL DEFAULT 0,
  created_at  DATETIME     NOT NULL,
  handled_at  DATETIME     NULL,
  handled_by  VARCHAR(64)  NULL,
  KEY idx_plugin (plugin_id),
  KEY idx_status (status)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;
