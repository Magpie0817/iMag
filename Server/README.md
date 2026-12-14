# iMag 后台服务（更新检测 + 设备配置下发）

为 iMag 桌面端提供两个能力：

1. **更新检测**：客户端启动时调用 `/api/update` 获取最新「已发布」版本，与本地版本比对，提示更新。
2. **设备配置下发**：客户端启动时调用 `/api/devices` 拉取最新设备映射（机型名 / 图片 key / 配色），
   合并进内置映射表。苹果发布新设备后，直接在后台追加即可，旧版本客户端无需发版即可识别新机型。

技术栈：PHP 8.2 + MySQL 8，可纯 Docker 一键起，也可直接放到你已有的 PHP 服务器。

---

## 一、Docker 一键部署

```bash
cd Server
# 修改 docker-compose.yml 里的 ADMIN_PASSWORD（务必改成强密码）
docker compose up -d --build
```

- 后台地址：`http://localhost:8090/admin/login.php`
- 公开接口：`http://localhost:8090/api/update` 、`http://localhost:8090/api/devices`
  （端口即 `docker-compose.yml` 中 `web` 服务的宿主机端口，默认 8090，可按需修改避免冲突）

首次启动会自动执行 `sql/init.sql` 建表，并写入一条空的 `device_config`（id=1）。

## 二、裸 PHP 服务器部署

1. 把 `php/` 目录整体放到网站根目录（如 `/var/www/html/imag/`）。
2. 创建数据库并执行 `sql/init.sql`。
3. 编辑 `php/config.php` 里 `imag_env('DB_HOST', 'db')` 的默认值，或设置对应环境变量
   （`DB_HOST` / `DB_NAME` / `DB_USER` / `DB_PASS` / `ADMIN_PASSWORD`）。
4. 访问 `/admin/login.php` 登录后台。

> 依赖：`pdo` + `pdo_mysql` 扩展（Docker 镜像已包含）。

### 静态下载目录

`php/` 下有两棵纯静态目录，客户端按路径直接 GET，nginx 不需额外配置：

| 目录 | 用途 | 清单 |
| --- | --- | --- |
| `dl/mirror/` | 实时屏幕的独立程序（`iMag.Mirror-<版本>.zip`） | `manifest.json`，由 `tools/pack_mirror.py` 生成 |
| `dl/devimages/` | 开发者镜像，按 `iOS<大版本>/<小版本>.zip` 存放 | `index.json`，由后台「开发者镜像」页扫描生成 |

`dl/devimages/` 需要 Web 进程可写，否则后台保存会报错：

```bash
chown -R www-data:www-data php/dl/devimages && chmod -R 775 php/dl/devimages
```

上传新镜像后必须进后台「开发者镜像」点一次「保存并生成 index.json」，否则客户端读到的还是旧清单。

---

## 三、后台使用

登录后两张卡片：

- **版本发布**：填版本号 / 下载地址 / 更新日志，勾选「已发布」后保存。
  客户端启动时拿本地版本比对 `version_compare`，发现更高版本就弹更新提示。
- **设备配置**：左侧「快速添加」填一行新设备，点「保存设备配置」即写入。
  也可直接编辑右侧 JSON（结构见下）。`seed_devices.json` 是可参考的样例。
- **插件拦截位置**（同一页下方，2026-11-19 新增）：一行一个设备绝对路径，写进 `bbver.paths`。
  客户端连上已越狱设备后会把那里面的 bbver 插件改成 `.bak`（该插件会篡改基带版本号，
  让非原生系统显示成原系统）。目录会扫里面名字含 bbver 的文件，具体文件则直接改名。
  留空表示只用客户端内置的插件目录。

> ⚠️ **系统分区与用户数据区改不了，填了也不会执行。**
> 这类路径被误改可能白苹果或丢数据，所以服务端入库前和客户端执行前各拦一次（两套规则独立，互不依赖）：
>
> - **只放行插件注入目录**：`…/Library/MobileSubstrate/DynamicLibraries`、`…/Library/TweakInject`、
>   `…/usr/lib/TweakInject`（前面可以是 `/var/jb`、roothide 的容器区等任意前缀）。
> - **系统分区一律拒绝**：`/System`、`/bin`、`/sbin`、`/usr`（TweakInject 除外）、`/etc`、`/private/preboot`、
>   `/Applications`、`/dev`、`/proc`、`/sys`、`/Developer`、`/cores`、`/private/var/staged_system_apps`。
> - **用户数据区一律拒绝**：`/var/mobile`、`/var/root`、`/var/Keychains`、`/var/containers`（roothide 的
>   `Bundle/tweaksupport` 除外）、`/var/db`、`/var/preferences`、`/var/protected`、`/var/stash`、`/var/Backups`。
> - **语法**：必须是绝对路径，带引号 / `$` / 反引号 / 反斜杠 / 通配符（`* ? [ ] { }`）/ 命令分隔符
>   （`; | & < >`）/ `..` 的一律丢弃。`*` 能让整个目录被改名，所以通配符与服务端同样禁止。
> - 被拦下的条目在保存时会提示「N 条插件位置被拦截」，不会写进配置；客户端另外会记一条
>   「已拦截服务器下发的位置：…（原因）」到诊断日志。设备端脚本里还有第三道 `__ok` 闸。

### 设备配置 JSON 结构

```json
{
  "images": {
    "<ProductType>": { "key": "<appledb 主标识/imageKey>", "color": "<配色 key>", "img": true }
  },
  "models": {
    "<ProductType>": { "name": "<市场名>", "cpu": "<芯片>" }
  },
  "bbver": {
    "paths": ["/Library/MobileSubstrate/DynamicLibraries/bbver.dylib", "/var/jb/usr/lib/TweakInject"]
  }
}
```

- `images.key`：appledb 存图主标识（同代副标识复用主标识，例如 iPhone10,4 → iPhone10,1）。
- `images.color`：appledb 配色 key（美式拼写，如 `Blue` / `Space Gray`）。
- `img=false` 表示 CDN 暂无图，客户端会回退到图标。
- `bbver.paths`：服务器推送的插件本体位置（也可用顶层 `pluginPaths` 数组，两种写法客户端都认）。
  只接受以 `/` 开头的绝对路径，且必须落在插件注入目录里；系统分区、用户数据区、带引号 / `$` /
  反引号 / 反斜杠 / 通配符 / `..` 的一律丢弃（这些路径会拼进设备上的 shell 脚本）。详见上文「插件拦截位置」的警告。
  客户端启动时随设备配置一起拉取并缓存，断网时用上一次的清单。

---

## 四、客户端对接（iMag WinUI）

`Services/RemoteConfig.cs` 负责：

- `SyncDeviceConfigAsync()`：先读本地缓存（离线可用），再联网拉 `/api/devices`，
  解析后调用 `DeviceImageMap.MergeImages` / `DeviceModelMap.MergeModels` 合并到内置映射。
- `CheckUpdateAsync(currentVersion)`：拉 `/api/update`，返回 `UpdateCheckSummary`（含 `Status`：UpdateAvailable/UpToDate/Offline/Error；可用时带 `UpdateInfo`，含版本 / 日志 / 下载链接 / 是否强制 / 发布日期）。

在 `MainWindow` 激活后「一次性」触发（见 `StartupTasksAsync`），仅在
`AppSettings.AutoSyncDeviceConfig` / `AppSettings.AutoCheckUpdate` 开启且已填写服务器地址时执行。
服务器地址在「设置 → 开发人员选项 → 服务器地址」中配置，留空则完全离线。

### 接口契约

`GET /api/update?current=26.10.23(88)`
```json
{ "update": true, "version": "26.10.23(89)", "changelog": "...", "downloadUrl": "https://...", "mandatory": false, "releaseDate": "2026-10-23 14:50:30", "checkedAt": "2026-10-23T..." }
```
> 版本号遵循 iMag 格式 `yy.MM.dd(构建次数)`；是否更新以**括号里的构建次数**为准（服务器次数 > 本地次数即推送更新）。

`GET /api/devices`
```json
{ "images": { "...": { "key": "...", "color": "...", "img": true } }, "models": { "...": { "name": "...", "cpu": "..." } }, "updatedAt": "..." }
```

`GET /api/policy?doc=privacy|terms`
```json
{ "ok": true, "doc": "privacy", "title": "iMag 隐私政策", "version": "2026-11-08", "updated": "2026-11-08",
  "blocks": [ { "k": "h", "t": "1. 我们处理的信息" }, { "k": "l", "t": "..." } ],
  "source": "github", "fetchedAt": "2026-11-07T18:20:00+08:00" }
```
> 政策正文的**源文件**在 GitHub 仓库 `Magpie0817/imag-privacy`（`policy/privacy.json`、`policy/terms.json`），
> 本接口从 `raw.githubusercontent.com` 转存一份到服务器缓存（默认 10 分钟），客户端只找服务器要 ——
> 国内网络不需要能打开 GitHub。拉取失败时依次回落到旧缓存、`php/policy/<doc>.json` 兜底副本。
> 改完政策想立刻生效：`/api/policy?doc=privacy&refresh=1&key=<ADMIN_PASSWORD>`。
> **注意：把 `version` 改大等于要求所有用户重新同意。** 客户端在更新后的首次启动会整页展示新版本，
> 勾选「同意并继续」才恢复设备读取与联网；不同意会退出应用。改版本前请先把正文同步到 GitHub 与本目录。
> `k` 只有 `h`（小标题）/ `p`（段落）/ `l`（列表项）三种，客户端按纯文本渲染。

---

## 五、基带对照管理（增强基带检查）

基带对照由「自有服务器」下发给客户端，客户端做基带检查时**只以服务器下发的对照表为唯一权威数据源**（不再依赖 theapplewiki 等在线抓取，避免 403 / 站点改版导致的不稳定），命中即比对；服务器无记录时再退到客户端内置的离线兜底库。提供两种录入方式，结果合并进同一张对照表。

### 方式一：后台「基带管理」页（推荐）

后台 `admin/baseband.php` 支持：

- **单条添加**：型号 / iOS 版本 / 构建号 / 基带版本 → 添加条目 → **一键发布**，客户端下次基带检查即生效。
- **批量粘贴**：从 Excel 直接复制 `iOS 版本 / 构建号 / 基带版本` 三列（或含型号的四列）整块粘贴导入；勾选「基带留空时沿用上一条」后，空单元格按上一版继承（对应 Excel 里「该版本没有更新基带」的写法）。
- **机型模板**：内置已整理的官方对照表（当前含 iPhone 4S 全量 44 个固件），一键套用后再核对。
- **筛选 / 搜索 / 排序 / 统计**：分别统计构建级、版本级、机型级条目；同一版本写了多个不同基带、又没有构建号时会标红（客户端无法判断该用哪个）。
- **发布与回滚**：每次发布前自动备份（最多保留 30 份），页面可直接回滚；支持导出 CSV（Excel 可直接打开）。
- **待补机型**：按客户端上报的设备表列出还没有基带对照的机型，点一下即可把型号填进导入框。

key 格式与匹配顺序（越靠前越精确）：

| key | 含义 | 优先级 |
| --- | --- | --- |
| `机型\|iOS\|构建号` | 精确到固件，如 `iPhone4,1\|5.0.1\|9A406` | 最高 |
| `机型\|iOS` | 该版本，如 `iPhone4,1\|9.3.2` | 次之 |
| `机型\|主版本号` | 如 `iPhone4,1\|9` | 再次 |
| `机型` | 全版本通用 | 最低 |

- 只填主版本号也能覆盖 9.x 全系（旧数据向后兼容）；填 `15.4` 可正确覆盖 15.4.x，比只填 `15` 精确。
- 同一 iOS 版本有多个固件、且基带不同时（如 5.0.1 的 9A405 / 9A406，基带分别是 1.0.13 / 1.0.14），**必须填构建号**；此时后台不会写版本级条目，避免把另一台误判成非原生。
- 命中后直接比对设备报告基带；服务器无记录时，客户端退到内置离线兜底库，仍无则判定 Unknown。客户端诊断日志会记录「从服务器 GET 到的原始对照」「尝试的候选键」「命中键」「最终结果」。
- 内置兜底库与服务器同一套 key 规则，当前收录 iPhone 4S 全量数据（`Services/BasebandFallbackData.cs`，由 `docs/build_baseband_map.py` 从 `docs/BasebandMapping.csv` 生成）。

### 方式二：设备配置 JSON（兼容旧用法）

也可在「设备配置」JSON 里加 `basebands` 段（结构同上），后台直接编辑保存即可。两种方式任选其一。

```json
{
  "images":   { "...": { "key": "...", "color": "...", "img": true } },
  "models":   { "...": { "name": "...", "cpu": "..." } },
  "basebands": {
    "iPhone15,2|17": "3.00.00",
    "iPad13,18|18":  "4.02.05"
  }
}
```

### 基带文件路径与写权限（重要）

基带 JSON 的路径由 `php/config.php` 的 `imag_basebands_path()` 决定，按顺序取第一个「所在目录可写」的：

1. 环境变量 `IMAG_BASEBANDS_FILE`（**推荐**，docker-compose 里已设为 `/var/lib/imag-data/basebands.json`）；
2. `php/basebands.json`（docroot 内）；
3. 系统临时目录的 `imag_basebands.json`。

> ⚠️ **第三档是陷阱**：容器里 www-data 通常对挂载进来的 docroot 不可写，于是会静默落到 `/tmp/imag_basebands.json` ——
> 后台发布"成功"、接口也读得到，但**容器一重建数据就全没了**（本项目就踩过：一条 iPhone8,4 的记录只存在容器可写层里）。
>
> 因此 compose 单独挂了数据目录，并把宿主机目录交给容器内的 www-data（Debian 镜像里 uid 33）：
>
> ```yaml
> environment:
>   IMAG_BASEBANDS_FILE: /var/lib/imag-data/basebands.json
> volumes:
>   - ./php:/var/www/html
>   - ./data:/var/lib/imag-data
> ```
>
> ```bash
> mkdir -p ./data && chown 33:33 ./data
> docker compose up -d --force-recreate web
> ```
>
> 部署后确认（根路径 `/` 的自检 JSON 也会显示路径与可写性）：
>
> ```bash
> docker exec server-web-1 php -r 'require "/var/www/html/config.php"; echo BASEBANDS_FILE, PHP_EOL;'
> curl -s http://127.0.0.1:8090/ | grep basebands
> ```

`GET /api/baseband`、后台「基带管理」、根路径自检读的都是**同一文件**。

> ⚠️ **裸 PHP 部署（不用 docker）**要自己把该文件或其所在目录授权给 web 服务进程可写，否则一键发布会报「无法写入基带文件」的友好提示（不会白屏）。常见修复：
>
> ```bash
> # 1) 先确认你的 web 用户（通常是 www-data / apache / nginx / _www）
> ps aux | grep -E 'apache2|httpd|nginx|php-fpm' | grep -v grep
> # 或看网站根目录属主：  ls -ld /var/www/html
> # 2) 把基带文件交给该用户（www-data 换成上一步看到的用户）
> sudo chown www-data:www-data /var/www/html/basebands.json 2>/dev/null || sudo chown -R www-data:www-data /var/www/html
> ```
> 若仍失败，检查是否有 `open_basedir` 限制（日志会出现路径被禁的提示）或 SELinux（CentOS/RHEL 需 `chcon -R -t httpd_sys_rw_content_t /var/www/html`，或临时 `setenforce 0` 验证）。

### 排障清单（一键发布仍报「无法写入」时）

1. **先看当前生效的路径**：根路径 `/` 的自检 JSON 里有 `basebands_path` 与 `basebands_file`（含 `writable` / `readonly` / `missing`）。
   - 路径显示 `/tmp/imag_basebands.json`：说明目标目录不可写，数据只是在容器可写层里（重建即丢）——按上一节改挂载与 `IMAG_BASEBANDS_FILE`。
   - 路径正确但仍写入失败：按第 4 步验证 uid 与目录权限。
2. **页面自带诊断**：失败后页面会直接显示「路径 / 目录是否存在 / 目录是否可写 / open_basedir」四项，无需 SSH 即可看出原因。
3. **调试日志**：每次失败还会追加写入 `php/imag_baseband_debug.log`（含 uid、目录可写性、open_basedir、PHP 原始错误信息），在服务器上 `cat php/imag_baseband_debug.log` 查看。
4. **在服务器上手动抓日志 / 验证写权限**：
   ```bash
   # PHP 错误日志位置（看最后一次真实报错）
   php -i | grep -i error_log
   sudo tail -n 50 /var/log/php/php-fpm.log /var/log/apache2/error.log /var/log/nginx/error.log 2>/dev/null

   # open_basedir 是否限制
   php -i | grep -i open_basedir

   # 让 web 用户实际测试能否写网站目录（www-data 换成你的 web 用户）
   sudo -u www-data test -w /var/www/html && echo "DIR WRITABLE" || echo "DIR NOT WRITABLE"
   sudo -u www-data touch /var/www/html/basebands.json 2>&1 && echo "FILE CREATE OK" || echo "FILE CREATE FAILED"

   # SELinux 状态与目录上下文
   getenforce
   ls -Z /var/www/html

   # 目录属主与 web 用户
   ls -la /var/www/html/ | head
   id www-data
   ```
5. **兜底**：把 `IMAG_BASEBANDS_FILE` 指到一个确定可写的绝对路径（如 `/srv/imag/basebands.json`），`chown` 给 web 用户；docker 部署则挂一个数据卷（本项目是 `./data:/var/lib/imag-data`）。

---

## 六、验机数据上传与异常比对

客户端在**每次连接设备**并读取到详情后，自动把该设备的「身份快照」上传到服务器，
并以 **ECID** 为主键区分不同设备（ECID 缺失时回退 UDID）。下次再连同一台设备时，
会先从服务器取回上一次的记录逐字段比对，**任一字段前后不一致即报「数据异常」**。

> 验机记录存于 MySQL `inspections` 表（按 ECID 主键，覆盖更新）。接口首次调用会自动建表，
> 因此即使数据库此前已初始化也无需重新执行 `init.sql`。

### 接口

`GET  /api/inspection?ecid=XXXX` —— 返回该设备历史验机记录（无记录 → 404）

`POST /api/inspection`
```json
{ "ecid": "8C1F...", "data": { "SerialNumber": "...", "BasebandVersion": "7.00.00", "...": "..." } }
```
—— 以 ecid 为主键写入 / 覆盖 `inspections` 表。

### 比对范围

仅追踪稳定的身份字段（ECID / UDID / 序列号 / IMEI / 机型 / iOS 版本 / Build / 基带版本 /
硬件型号 / 芯片 ID / 各部件序列号等），**不**包含电量、充电功率、可用空间等易变量。
只有「前后都非空且不一致」的字段才会被记为异常，避免读数缺失造成误报。

### 客户端开关

「设置 → 开发人员选项 → 远程服务」中的 **「连接后自动上传验机数据并比对异常」**（默认开）。
关闭则不上传、不比对。未填写服务器地址时完全离线、不触发。

结果通过设备信息页顶部的提示条展示：异常（黄）、一致（绿，已上传）、首次记录（蓝）。

---

## 七、Apple ID 证书代办（`POST /api/sign`）

客户端「工具箱 → IPA 签名 → 使用 Apple ID 签名」不直接连 Apple：Apple 的登录要 anisette 设备数据
和 SRP-6a 握手，二次验证还要 trust token，放在客户端里容易被判账号异常并锁定。
所以这里只做**转发 + 限流 + 错误码归一**，真正的 Apple 登录由上游签名服务完成。

配置（环境变量，或直接改 `php/config.php`）：

| 变量 | 说明 |
| --- | --- |
| `IMAG_SIGN_SERVICE` | 上游签名服务地址，按 JSON 契约收发；留空 = 功能关闭（客户端会明确提示「未配置」） |
| `IMAG_SIGN_SERVICE_TOKEN` | 可选，转发时附加 `Authorization: Bearer <token>` |

契约（客户端 `Services/Signing/AppleIdSignService.cs` 同款）：

```jsonc
// 1. 探测
{ "action": "status" }                          → { "ok": true, "configured": true }
// 2. 登录
{ "action": "start", "apple_id": "...", "password": "..." }
                                                → { "ok": true, "need_2fa": true, "ticket": "..." }
// 3. 二次验证
{ "action": "verify", "ticket": "...", "code": "123456" }  → { "ok": true, "ticket": "..." }
// 4. 申请证书
{ "action": "cert", "ticket": "...", "udid": "...", "device_name": "...",
  "bundle_id": "com.x.y", "app_name": "..." }
   → { "ok": true, "p12": "<base64>", "p12_password": "...",
       "mobileprovision": "<base64>", "team_id": "ABCDE12345", "expires_at": "2026-11-16" }
// 失败统一
{ "ok": false, "error": "invalid_credentials", "message": "可选的中文原因" }
```

错误码由客户端翻译成中文，已覆盖：`invalid_credentials` / `account_locked` / `invalid_code` /
`device_limit`（一年 10 台）/ `cert_limit`（最多 2 个证书）/ `app_limit`（10 个 App ID）/
`not_developer` / `rate_limited` / `session_expired` / `not_configured` / `upstream_unreachable`。

> 限流：同 IP 10 分钟 30 次，请求体含密码，服务端**不记录日志**。

---

## 八、激活锁（FMI）查询（`POST /api/fmi`）

客户端「工具箱 → 专业验机」走服务端中转，密钥不下发到客户端。上游按次计费，
**同一标识 48 小时内只下单一次**（存 `fmi_cache`），缓存命中不计每日额度。

**密钥直接在后台页面填**：`/admin/fmi.php`（后台导航「激活锁查询」）。保存后写入
`app_settings` 表，下一次查询立即生效，不需要改文件、不需要重启 PHP；页面上也能看到
今日真实下单数、缓存命中数与预计费用。留空提交表示不修改，勾选「清空后台保存的密钥」
则回落到下面的环境变量 / `config.php` 默认值。

| 变量 | 说明 |
| --- | --- |
| `IMAG_FMI_KEY` | 果查查开放平台的 `api_key`；留空 = 只读缓存，新查询会提示「未配置查询密钥」 |
| `IMAG_FMI_URL` | 默认 `https://open-api.51gcc.com`；换服务商时连 `api_id` 一起改 |
| `IMAG_FMI_API_ID` | 默认 `8`（苹果·ID激活锁，0.13 元/次） |
| `IMAG_FMI_CACHE_HOURS` | 缓存小时数，默认 `48` |
| `IMAG_FMI_DAILY_LIMIT` | 单账号每日真实查询上限，默认 `300`（缓存命中不计数） |

鉴权：仅 `users.can_developer = 1` 或 `is_admin = 1`，其他账号 403（入口在客户端也隐藏）。
两张表由接口首次调用时自动创建，不需要手动迁移。

---

## 八之二、iBoot 对照表（`POST /api/iboot`、`GET /api/iboot`）

客户端每次以正常模式连上已信任设备，都会把「机型 / iOS 版本 / Build / iBoot 版本」上报一条
（同一设备同一组合 12 小时内只报一次），汇总成 `iboot_map`。

恢复 / DFU 模式下读不到 iOS 版本，只能拿到 SRTG（就是 iBoot 版本），接口按它反查：

- 只命中一个版本 → `exact`，客户端显示该版本；
- 命中多个版本（同一 iBoot 对应多个小版本）→ 客户端显示区间，如 `10.2.2-10.3.3`；
- 该机型没数据时自动放宽到全表；完全没数据 → `found:false`，客户端保持「—」。

客户端优先使用「这台设备自己上次正常连接时记下的 iOS 版本」，但要求当时的 iBoot 与当前
SRTG 一致（不一致说明刷过机，旧记录作废），此时显示的是确切版本。

后台「iBoot 对照」页（`/admin/iboot.php`）可以查看这张表的实际内容：哪些机型、哪些 iOS 版本、
上报过多少次，便于确认客户端上报是否正常。

---

## 九、安全提示

- 公开 API 当前允许跨域（`Access-Control-Allow-Origin: *`）并仅做读操作，生产可按需收紧。
- 后台仅单密码登录、session 鉴权；如对外暴露，请务必：改强密码、加 HTTPS、限制 `/admin` 访问来源（WAF / 反向代理白名单）。
- 数据库请定期备份 `releases` 与 `device_config` 两张表。
