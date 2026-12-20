<?php
if (session_status() === PHP_SESSION_NONE) session_start();
require_once __DIR__ . '/../lib/db.php';
require_once __DIR__ . '/../lib/auth.php';
auth_require_login();

// 基带对照以 JSON 文件形式持久化（与客户端 /api/baseband 读取的是同一文件）。
// 路径由 config.php 的 BASEBANDS_FILE 决定（默认 php/basebands.json，可用 IMAG_BASEBANDS_FILE 覆盖）。
// 重要：该文件必须对 Web 服务进程（如 www-data）可写；否则请改用可写目录或在 config.php 设置 IMAG_BASEBANDS_FILE。
$path = BASEBANDS_FILE;

// ------------------------------------------------------------------ 工具函数

/** 读取对照文件为 key => value 数组（文件缺失 / 非法 JSON 均返回空数组）。 */
function bb_load(string $path): array
{
    if (!is_file($path)) return [];
    $dec = json_decode((string)file_get_contents($path), true);
    if (!is_array($dec)) return [];
    $out = [];
    foreach ($dec as $k => $v) {
        if (is_string($k) && is_string($v) && $v !== '') $out[$k] = $v;
    }
    return $out;
}

/** 把 key 拆成 [ProductType, iOS, Build]（后两段可能为空）。 */
function bb_parse_key(string $key): array
{
    $parts = explode('|', $key);
    return [
        $parts[0] ?? '',
        $parts[1] ?? '',
        $parts[2] ?? '',
    ];
}

function bb_key(string $pt, string $ios, string $build): string
{
    $key = $pt;
    if ($ios !== '') $key .= '|' . $ios;
    if ($ios !== '' && $build !== '') $key .= '|' . $build;
    return $key;
}

/** 校验单条记录，返回错误说明（空串表示合法）。 */
function bb_validate(string $pt, string $ios, string $build, string $bb): string
{
    if ($pt === '') return '型号为空';
    if (!preg_match('/^[A-Za-z][A-Za-z0-9]*\d+,\d+$/', $pt)) return '型号格式不对（应形如 iPhone4,1 / iPad13,4）';
    if ($ios !== '' && !preg_match('/^\d+(\.\d+){0,2}$/', $ios)) return 'iOS 版本格式不对（应形如 9.3.2）';
    if ($build !== '' && !preg_match('/^\d+[A-Za-z]\d+[a-z]?$/', $build)) return '构建号格式不对（应形如 13F69 / 11B554a）';
    if ($build !== '' && $ios === '') return '填了构建号就必须填 iOS 版本';
    if ($bb === '') return '基带版本为空';
    if (!preg_match('/^\d+(\.\d+){1,3}$/', $bb)) return '基带版本格式不对（应形如 1.0.11 / 6.7.00）';
    return '';
}

/** 发布前备份现有文件，返回备份文件名（失败返回 null）。保留最近 30 份。 */
function bb_backup(string $path): ?string
{
    if (!is_file($path)) return null;
    $dir = dirname($path) . '/backups';
    if (!is_dir($dir) && !@mkdir($dir, 0755, true)) return null;
    if (!is_writable($dir)) return null;

    $name = 'basebands-' . date('Ymd-His') . '.json';
    if (!@copy($path, $dir . '/' . $name)) return null;

    $files = glob($dir . '/basebands-*.json') ?: [];
    // 只认自动备份的命名（basebands-YYYYMMDD-HHMMSS.json）：手工放进来的快照不出现在回滚列表里，
    // 避免点下去才报「备份文件不存在或名称不合法」。
    $files = array_values(array_filter($files, static fn($f) => (bool)preg_match('/^basebands-\d{8}-\d{6}\.json$/', basename($f))));
    if (count($files) > 30) {
        sort($files);
        foreach (array_slice($files, 0, count($files) - 30) as $f) @unlink($f);
    }
    return $name;
}

/** 备份文件列表（新→旧）。 */
function bb_backups(string $path): array
{
    $dir = dirname($path) . '/backups';
    $files = glob($dir . '/basebands-*.json') ?: [];
    $files = array_values(array_filter($files, static fn($f) => (bool)preg_match('/^basebands-\d{8}-\d{6}\.json$/', basename($f))));
    rsort($files);
    $out = [];
    foreach ($files as $f) {
        $out[] = [
            'name' => basename($f),
            'time' => date('Y-m-d H:i:s', (int)filemtime($f)),
            'size' => filesize($f),
        ];
    }
    return $out;
}

/** 解析后端传入的条目列表（JSON），返回 [entries, errors]。 */
function bb_parse_entries(string $json): array
{
    $list = json_decode($json, true);
    if (!is_array($list)) return [[], ['提交的数据不是合法 JSON']];

    $entries = [];
    $errors = [];
    $seen = [];
    foreach ($list as $i => $e) {
        if (!is_array($e)) continue;
        $pt = trim((string)($e['pt'] ?? ''));
        $ios = trim((string)($e['ios'] ?? ''));
        $build = trim((string)($e['build'] ?? ''));
        $bb = trim((string)($e['bb'] ?? ''));
        $err = bb_validate($pt, $ios, $build, $bb);
        if ($err !== '') {
            $errors[] = '第 ' . ($i + 1) . ' 条：' . $err . '（' . $pt . ' / ' . $ios . ' / ' . $bb . '）';
            continue;
        }
        $key = bb_key($pt, $ios, $build);
        if (isset($seen[$key])) {
            $errors[] = '第 ' . ($i + 1) . ' 条：key 与前面的条目重复（' . $key . '）';
            continue;
        }
        $seen[$key] = true;
        $entries[$key] = $bb;
    }
    return [$entries, $errors];
}

/** 统计：条目数 / 机型数 / 各级粒度 / 冲突（同型号同版本、不同基带、且没有构建号）。 */
function bb_stats(array $map): array
{
    $byPt = [];
    $buildLevel = 0;
    $versionLevel = 0;
    $deviceLevel = 0;
    $byVersion = [];
    foreach ($map as $key => $bb) {
        [$pt, $ios, $build] = bb_parse_key($key);
        $byPt[$pt] = ($byPt[$pt] ?? 0) + 1;
        if ($build !== '') $buildLevel++;
        elseif ($ios !== '') $versionLevel++;
        else $deviceLevel++;
        // 冲突只针对「没有构建号的版本级条目」：同一版本写了两个不同基带，客户端无法判断该用哪个。
        // 带构建号的条目本来就是用来区分同版本不同固件的，不算冲突。
        if ($ios !== '' && $build === '') $byVersion[$pt . '|' . $ios][$bb] = true;
    }
    $conflicts = 0;
    foreach ($byVersion as $k => $bbs) if (count($bbs) > 1) $conflicts++;
    return [
        'total' => count($map),
        'devices' => count($byPt),
        'build' => $buildLevel,
        'version' => $versionLevel,
        'device' => $deviceLevel,
        'conflicts' => $conflicts,
        'byPt' => $byPt,
    ];
}

/** 机型模板（可选，用于一键填充官方对照表）。 */
function bb_presets(): array
{
    $f = __DIR__ . '/baseband_presets.json';
    if (!is_file($f)) return [];
    $dec = json_decode((string)file_get_contents($f), true);
    return is_array($dec) ? $dec : [];
}

// ------------------------------------------------------------------ 动作处理

$map = bb_load($path);
$errors = [];
$notice = '';
$noticeKind = 'ok';

$action = (string)($_GET['action'] ?? '');

// 导出 CSV（UTF-8 BOM，Excel 直接打开）
if ($action === 'export') {
    header('Content-Type: text/csv; charset=utf-8');
    header('Content-Disposition: attachment; filename="basebands-' . date('Ymd-His') . '.csv"');
    echo "\xEF\xBB\xBF";
    $out = fopen('php://output', 'w');
    fputcsv($out, ['ProductType', 'iOS', 'Build', 'Baseband', 'Key']);
    ksort($map);
    foreach ($map as $key => $bb) {
        [$pt, $ios, $build] = bb_parse_key($key);
        fputcsv($out, [$pt, $ios, $build, $bb, $key]);
    }
    fclose($out);
    exit;
}

// 发布（覆盖写入 + 自动备份）
if ($_SERVER['REQUEST_METHOD'] === 'POST' && $action === 'publish') {
    [$entries, $errs] = bb_parse_entries((string)($_POST['entries'] ?? ''));
    if ($errs) {
        $errors = array_slice($errs, 0, 12);
        if (count($errs) > 12) $errors[] = '……另有 ' . (count($errs) - 12) . ' 条错误未显示';
    } else {
        $dir = dirname($path);
        if (!is_dir($dir)) @mkdir($dir, 0755, true);
        $backup = bb_backup($path);
        $ok = @file_put_contents($path, json_encode($entries, JSON_UNESCAPED_UNICODE | JSON_PRETTY_PRINT));
        if ($ok === false) {
            $e = error_get_last();
            $uid = function_exists('posix_getuid') ? posix_getuid() : 'n/a';
            $diag = sprintf(
                "[%s] publish failed\npath=%s\nuid=%s\ndir_exists=%s\ndir_writable=%s\nopen_basedir=%s\nerror=%s\n",
                date('c'), $path, $uid,
                is_dir($dir) ? 'yes' : 'no',
                (is_dir($dir) && is_writable($dir)) ? 'yes' : 'no',
                ini_get('open_basedir') ?: 'none',
                $e['message'] ?? 'unknown'
            );
            @file_put_contents(__DIR__ . '/../imag_baseband_debug.log', $diag, FILE_APPEND);
            $errors[] = '发布失败：无法写入 ' . $path . '（详见服务器 imag_baseband_debug.log）';
        } else {
            header('Location: baseband.php?ok=1&n=' . count($entries) . ($backup ? '&bak=' . urlencode($backup) : ''));
            exit;
        }
    }
}

// 回滚到指定备份（回滚前也备份当前内容，避免回滚本身丢数据）
if ($_SERVER['REQUEST_METHOD'] === 'POST' && $action === 'rollback') {
    $file = basename((string)($_POST['file'] ?? ''));
    $src = dirname($path) . '/backups/' . $file;
    if (!preg_match('/^basebands-\d{8}-\d{6}\.json$/', $file) || !is_file($src)) {
        $errors[] = '回滚失败：备份文件不存在或名称不合法。';
    } else {
        $backup = bb_backup($path);
        if (@copy($src, $path)) {
            header('Location: baseband.php?ok=rollback&bak=' . urlencode($backup ?: $file));
            exit;
        }
        $errors[] = '回滚失败：无法写入 ' . $path;
    }
}

$map = bb_load($path);
$stats = bb_stats($map);
$backups = bb_backups($path);
$presets = bb_presets();

// 缺口：客户端上报过的机型里，还没有任何基带对照的（按设备数排序，最多 24 个）
$missing = [];
try {
    $covered = [];
    foreach (array_keys($map) as $k) $covered[explode('|', (string)$k)[0]] = true;
    $rows = $pdo->query(
        "SELECT product_type, COUNT(DISTINCT udid) AS n FROM user_devices
         WHERE product_type IS NOT NULL AND product_type <> ''
         GROUP BY product_type ORDER BY n DESC LIMIT 300"
    )->fetchAll();
    foreach ($rows as $r) {
        if (!isset($covered[$r['product_type']])) $missing[] = ['pt' => $r['product_type'], 'n' => (int)$r['n']];
    }
} catch (Throwable $e) {
    $missing = [];
}
$missingTotal = count($missing);
$missing = array_slice($missing, 0, 24);

if (isset($_GET['ok'])) {
    if ($_GET['ok'] === 'rollback') {
        $notice = '已回滚到备份 ' . (string)($_GET['bak'] ?? '') . '，客户端下次基带检查即生效。';
    } else {
        $notice = '已发布 ' . (int)($_GET['n'] ?? 0) . ' 条基带对照'
                . (!empty($_GET['bak']) ? '（发布前已备份为 ' . (string)$_GET['bak'] . '）' : '')
                . '，客户端下次基带检查即生效。';
    }
}

// 转成前端友好的条目列表 {pt, ios, build, bb}
$entries = [];
foreach ($map as $k => $v) {
    [$pt, $ios, $build] = bb_parse_key((string)$k);
    $entries[] = ['pt' => $pt, 'ios' => $ios, 'build' => $build, 'bb' => $v];
}
$entriesJson = json_encode($entries, JSON_UNESCAPED_UNICODE | JSON_HEX_TAG | JSON_HEX_AMP | JSON_HEX_APOS | JSON_HEX_QUOT);
$presetsJson = json_encode($presets, JSON_UNESCAPED_UNICODE | JSON_HEX_TAG | JSON_HEX_AMP | JSON_HEX_APOS | JSON_HEX_QUOT);
$statsJson = json_encode($stats, JSON_UNESCAPED_UNICODE);
?>
<!doctype html>
<html lang="zh-CN">
<head>
  <meta charset="utf-8">
  <meta name="viewport" content="width=device-width, initial-scale=1">
  <title>iMag 后台 · 基带管理</title>
  <link rel="stylesheet" href="style.css">
  <style>
    .bb-stats { display: grid; grid-template-columns: repeat(auto-fit, minmax(120px, 1fr)); gap: 10px; margin: 14px 0 4px; }
    .bb-stats .stat { padding: 10px 12px; }
    .bb-stats .stat-v { font-size: 20px; }
    .toolbar { display: flex; flex-wrap: wrap; gap: 8px; align-items: center; margin: 14px 0 8px; }
    .toolbar select, .toolbar input {
      width: auto; padding: 7px 10px; font-size: 13px;
      background: var(--panel-2); border: 1px solid var(--line); color: var(--text); border-radius: 8px;
    }
    .toolbar input[type=search] { flex: 1 1 180px; min-width: 140px; }
    .toolbar .muted { margin-left: auto; }
    .bb-table td { vertical-align: middle; }
    .bb-table tr.hidden { display: none; }
    .bb-table .kv { color: var(--muted); font-size: 11px; }
    .bb-table tr.conflict td { background: rgba(255,107,107,.06); }
    .import-box { margin-top: 10px; }
    .import-box textarea { min-height: 92px; }
    .import-hint { margin: 6px 0 0; }
    .split-2 { display: grid; grid-template-columns: 1.4fr 1fr; gap: 20px; }
    @media (max-width: 860px) { .split-2 { grid-template-columns: 1fr; } }
    .bak-list { margin: 8px 0 0; padding: 0; list-style: none; display: grid; gap: 6px; }
    .bak-list li { display: flex; align-items: center; gap: 8px; font-size: 12px; color: var(--muted); }
    .bak-list li form { margin: 0 0 0 auto; }
    .level { font-size: 11px; color: var(--muted); border: 1px solid var(--line); border-radius: 999px; padding: 1px 7px; }
    .chips { display: flex; flex-wrap: wrap; gap: 8px; margin-top: 10px; }
    .chip {
      display: inline-flex; align-items: baseline; gap: 6px; font-size: 12px; text-decoration: none;
      color: var(--text); background: var(--panel-2); border: 1px solid var(--line);
      border-radius: 999px; padding: 5px 12px;
    }
    .chip:hover { border-color: var(--accent); }
    .chip span { color: var(--muted); font-size: 11px; }
  </style>
</head>
<body>
  <header class="topbar">
    <div class="brand">iMag 后台控制台</div>
    <nav class="nav">
      <a href="overview.php">概览</a>
      <a href="dashboard.php">版本 / 设备</a>
      <a href="baseband.php" class="active">基带管理</a>
      <a href="devimages.php">开发者镜像</a>
      <a href="fmi.php">激活锁查询</a>
<a href="iboot.php">iBoot 对照</a>
      <a href="plugins.php">插件审核</a>
      <a href="file_update.php">后端更新</a>
      <a href="crashes.php">崩溃日志</a>
      <a href="users.php">账号管理</a>
      <a href="appeals.php">封禁申诉</a>
      <a href="langs.php">语言调查</a>
      <a href="stats.php">数据看板</a>
      <a href="announcements.php">公告</a>
      <a href="feedback.php">反馈工单</a>
    </nav>
    <a class="btn-ghost" href="logout.php">退出登录</a>
  </header>

  <main class="wrap">
    <?php if ($notice): ?><div class="alert ok"><?php echo htmlspecialchars($notice); ?></div><?php endif; ?>
    <?php foreach ($errors as $e): ?>
      <div class="alert"><?php echo htmlspecialchars($e); ?></div>
    <?php endforeach; ?>

    <section class="card">
      <h2>基带对照管理 <span class="badge" id="count">0 条</span></h2>
      <p class="muted">
        匹配优先级：<code>型号|iOS|构建号</code> → <code>型号|iOS</code> → <code>型号|主版本号</code> → <code>型号</code>（越靠前越精确）。
        同一 iOS 版本有多个固件且基带不同时（如 5.0.1 的 9A405 / 9A406），请填构建号，否则无法区分。
      </p>

      <div class="bb-stats">
        <div class="stat"><div class="stat-k">机型</div><div class="stat-v" id="sDevices">—</div></div>
        <div class="stat"><div class="stat-k">构建级条目</div><div class="stat-v" id="sBuild">—</div></div>
        <div class="stat"><div class="stat-k">版本级条目</div><div class="stat-v" id="sVersion">—</div></div>
        <div class="stat"><div class="stat-k">机型级条目</div><div class="stat-v" id="sDevice">—</div></div>
        <div class="stat"><div class="stat-k">同版本多基带</div><div class="stat-v" id="sConflict">—</div></div>
      </div>

      <div class="toolbar">
        <select id="fPt"><option value="">全部机型</option></select>
        <input id="q" type="search" placeholder="搜索型号 / iOS / 构建号 / 基带">
        <select id="sortBy">
          <option value="pt">按型号 → 版本</option>
          <option value="bb">按基带版本</option>
          <option value="ios">按 iOS 版本</option>
        </select>
        <a class="btn small" href="baseband.php?action=export">导出 CSV</a>
        <span class="muted" id="shown"></span>
      </div>

      <table class="bb-table">
        <thead><tr><th>型号 (ProductType)</th><th>iOS</th><th>构建号</th><th>基带版本</th><th></th></tr></thead>
        <tbody id="rows"></tbody>
      </table>

      <div class="quick-add">
        <input id="pt"  placeholder="型号，如 iPhone4,1">
        <input id="ios" placeholder="iOS 版本，如 9.3.2（可留空）">
        <input id="build" placeholder="构建号，如 13F69（可留空）">
        <input id="bb"  placeholder="基带版本，如 6.0.00">
        <button type="button" class="btn" onclick="addRow()">添加条目</button>
      </div>
    </section>

    <section class="card split-2">
      <div>
        <h2>批量导入</h2>
        <p class="muted import-hint">
          从 Excel 直接复制整块粘贴即可：一行一条，列顺序为
          <code>iOS 版本 / 构建号 / 基带版本</code>（也接受带型号的 4 列，或逗号分隔）。
          基带留空时，按「沿用上一版」开关继承上一条（Excel 表里空单元格表示该版本没有更新基带）。
        </p>
        <div class="import-box">
          <label class="chk"><input type="checkbox" id="inherit" checked> 基带留空时沿用上一条</label>
          <label class="chk"><input type="checkbox" id="replacePt"> 导入前先清空该型号的现有条目</label>
          <textarea id="bulk" placeholder="9.3.2&#9;13F69&#9;6.0.00&#10;9.3.3&#9;13G34&#9;6.0.00&#10;9.3.6&#9;13G37&#9;6.7.00"></textarea>
          <div class="form-actions" style="margin-top:10px">
            <input id="bulkPt" placeholder="型号，如 iPhone4,1" style="flex:1 1 160px">
            <button type="button" class="btn" onclick="importBulk()">解析并加入列表</button>
          </div>
          <p class="muted import-hint" id="bulkMsg"></p>
        </div>
      </div>

      <div>
        <h2>机型模板</h2>
        <p class="muted">已内置的官方对照表，选中后一键加入列表（不会立即发布，可先核对）。</p>
        <div class="form-actions" style="margin-top:10px">
          <select id="preset" style="flex:1 1 auto;padding:8px;border-radius:8px;background:var(--panel-2);border:1px solid var(--line);color:var(--text)">
            <option value="">选择机型</option>
          </select>
          <button type="button" class="btn" onclick="applyPreset()">套用</button>
        </div>

        <h3>发布历史</h3>
        <p class="muted">每次发布前自动备份，最多保留 30 份。</p>
        <ul class="bak-list" id="bakList"></ul>
      </div>
    </section>

    <section class="card">
      <h2>待补机型 <span class="badge"><?php echo $missingTotal; ?> 个</span></h2>
      <p class="muted">
        客户端上报过、但还没有任何基带对照的机型（按设备数排序，下方只列前 24 个）。
        先补一条 <code>型号|主版本号</code> 就能让这些设备有判定，再按需细化到构建号。
      </p>
      <?php if (!$missing): ?>
        <p class="muted">客户端上报过的机型已全部覆盖。</p>
      <?php else: ?>
        <div class="chips">
          <?php foreach ($missing as $m): ?>
            <a class="chip" href="#" onclick="pickPt('<?php echo htmlspecialchars($m['pt'], ENT_QUOTES); ?>');return false;">
              <?php echo htmlspecialchars($m['pt']); ?><span><?php echo (int)$m['n']; ?> 台</span>
            </a>
          <?php endforeach; ?>
        </div>
      <?php endif; ?>
    </section>

    <section class="card">
      <form method="post" action="baseband.php?action=publish" onsubmit="return preparePublish()">
        <input type="hidden" name="entries" id="entries">
        <div class="form-actions" style="margin-top:0">
          <button type="submit" class="btn primary">一键发布</button>
          <button type="button" class="btn" onclick="location.reload()">放弃修改，重新加载</button>
          <span class="muted">发布即覆盖基带文件全部内容，客户端下次检查即生效。</span>
        </div>
      </form>
    </section>
  </main>

  <script>
    let rows = <?php echo $entriesJson; ?>;
    const backups = <?php echo json_encode($backups, JSON_UNESCAPED_UNICODE); ?>;
    const presets = <?php echo $presetsJson; ?>;
    const tbody = document.getElementById('rows');

    const esc = s => String(s == null ? '' : s).replace(/[&<>"]/g, c => ({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;'}[c]));
    const cmpVer = (a, b) => {
      const pa = String(a).split('.').map(Number), pb = String(b).split('.').map(Number);
      const n = Math.max(pa.length, pb.length);
      for (let i = 0; i < n; i++) {
        const d = (pa[i] || 0) - (pb[i] || 0);
        if (d) return d;
      }
      return 0;
    };

    function levelOf(r) { return r.build ? '构建' : (r.ios ? '版本' : '机型'); }

    function rebuildFilters() {
      const sel = document.getElementById('fPt');
      const cur = sel.value;
      const set = [...new Set(rows.map(r => r.pt))].sort();
      sel.innerHTML = '<option value="">全部机型（' + set.length + '）</option>' +
        set.map(pt => '<option value="' + esc(pt) + '">' + esc(pt) + '（' + rows.filter(r => r.pt === pt).length + '）</option>').join('');
      sel.value = set.includes(cur) ? cur : '';
    }

    function render() {
      const fPt = document.getElementById('fPt').value;
      const q = document.getElementById('q').value.trim().toLowerCase();
      const sortBy = document.getElementById('sortBy').value;

      // 冲突行：同型号同 iOS、不同基带、且都没有构建号 —— 这种条目会让客户端无法判断
      const multi = {};
      rows.forEach(r => {
        if (!r.ios) return;
        const k = r.pt + '|' + r.ios;
        (multi[k] = multi[k] || new Set()).add(r.bb);
      });

      const view = rows.map((r, i) => ({ r, i })).filter(({ r }) => {
        if (fPt && r.pt !== fPt) return false;
        if (!q) return true;
        return [r.pt, r.ios, r.build, r.bb].join(' ').toLowerCase().includes(q);
      });

      view.sort((a, b) => {
        if (sortBy === 'bb') return cmpVer(a.r.bb, b.r.bb) || a.r.pt.localeCompare(b.r.pt);
        if (sortBy === 'ios') return cmpVer(a.r.ios, b.r.ios) || a.r.pt.localeCompare(b.r.pt);
        return a.r.pt.localeCompare(b.r.pt) || cmpVer(a.r.ios || '0', b.r.ios || '0') ||
               String(a.r.build).localeCompare(String(b.r.build));
      });

      tbody.innerHTML = view.map(({ r, i }) => {
        const conflict = r.ios && !r.build && (multi[r.pt + '|' + r.ios] || new Set()).size > 1;
        return '<tr class="' + (conflict ? 'conflict' : '') + '">' +
          '<td>' + esc(r.pt) + '</td>' +
          '<td>' + (esc(r.ios) || '<span class="muted">（全版本）</span>') + '</td>' +
          '<td>' + (esc(r.build) || '<span class="muted">—</span>') + '</td>' +
          '<td>' + esc(r.bb) + ' <span class="level">' + levelOf(r) + '</span></td>' +
          '<td><a class="danger" href="#" onclick="delRow(' + i + ');return false;">删除</a></td>' +
        '</tr>';
      }).join('');

      document.getElementById('shown').textContent = '显示 ' + view.length + ' / ' + rows.length + ' 条';
      document.getElementById('count').textContent = rows.length + ' 条';
      renderStats();
    }

    function renderStats() {
      const pts = new Set(rows.map(r => r.pt));
      const multi = {};
      rows.forEach(r => {
        if (!r.ios) return;
        const k = r.pt + '|' + r.ios;
        (multi[k] = multi[k] || new Set()).add(r.bb);
      });
      const conflicts = Object.values(multi).filter(s => s.size > 1).length;
      document.getElementById('sDevices').textContent = pts.size;
      document.getElementById('sBuild').textContent = rows.filter(r => r.build).length;
      document.getElementById('sVersion').textContent = rows.filter(r => !r.build && r.ios).length;
      document.getElementById('sDevice').textContent = rows.filter(r => !r.ios).length;
      document.getElementById('sConflict').textContent = conflicts;
      document.getElementById('sConflict').style.color = conflicts ? 'var(--danger)' : '';
    }

    function addRow() {
      const pt = document.getElementById('pt').value.trim();
      const ios = document.getElementById('ios').value.trim();
      const build = document.getElementById('build').value.trim();
      const bb = document.getElementById('bb').value.trim();
      if (!pt || !bb) { alert('请填写型号与基带版本'); return; }
      if (build && !ios) { alert('填了构建号就必须填 iOS 版本'); return; }
      if (rows.some(r => r.pt === pt && r.ios === ios && r.build === build)) {
        if (!confirm('已存在同型号 / 同版本 / 同构建号的条目，仍要添加吗？（发布会以后一条为准）')) return;
      }
      rows.push({ pt, ios, build, bb });
      ['pt', 'ios', 'build', 'bb'].forEach(id => document.getElementById(id).value = '');
      rebuildFilters(); render();
    }

    function delRow(i) { rows.splice(i, 1); rebuildFilters(); render(); }

    function splitLine(line) {
      if (line.indexOf('\t') >= 0) return line.split('\t');
      if (line.indexOf(',') >= 0) return line.split(',');
      return line.split(/\s{2,}|\s+/);
    }

    function importBulk() {
      const pt = document.getElementById('bulkPt').value.trim();
      const text = document.getElementById('bulk').value;
      const inherit = document.getElementById('inherit').checked;
      const replacePt = document.getElementById('replacePt').checked;
      const msg = document.getElementById('bulkMsg');

      if (!pt) { msg.textContent = '请先填型号。'; return; }
      if (!text.trim()) { msg.textContent = '没有可导入的内容。'; return; }

      let last = '';
      let added = 0, skipped = 0, inherited = 0;
      if (replacePt) {
        const before = rows.length;
        rows = rows.filter(r => r.pt !== pt);
        if (before !== rows.length) { last = ''; }
      }

      text.split(/\r?\n/).forEach(line => {
        line = line.trim();
        if (!line) return;
        let cols = splitLine(line).map(s => s.trim().replace(/^"|"$/g, ''));
        // 只去掉首尾空列，保留中间的空单元格（Excel 复制时空构建号就是连续两个 tab）
        while (cols.length && cols[cols.length - 1] === '') cols.pop();
        while (cols.length && cols[0] === '') cols.shift();
        if (!cols.length) return;
        if (/^ios$/i.test(cols[0]) || /^版本$/i.test(cols[0])) return; // 表头

        let rPt = pt, ios = '', build = '', bb = '';
        if (cols.length >= 4) {
          // 型号 / iOS / 构建号 / 基带
          rPt = cols[0]; ios = cols[1]; build = cols[2]; bb = cols[3];
        } else if (cols.length === 3) {
          ios = cols[0]; build = cols[1]; bb = cols[2];
        } else if (cols.length === 2) {
          ios = cols[0]; bb = cols[1];
        } else {
          skipped++; return;
        }
        if (bb === '' && inherit) { bb = last; inherited++; }
        if (bb !== '') last = bb;
        if (!ios || !bb) { skipped++; return; }
        if (rows.some(r => r.pt === rPt && r.ios === ios && r.build === build)) { skipped++; return; }
        rows.push({ pt: rPt, ios, build, bb });
        added++;
      });

      msg.textContent = '已加入 ' + added + ' 条' + (inherited ? '（其中 ' + inherited + ' 条沿用上一版基带）' : '') +
        (skipped ? '，跳过 ' + skipped + ' 条（重复或格式不全）' : '') + '。核对后点页面底部「一键发布」。';
      rebuildFilters(); render();
    }

    function applyPreset() {
      const pt = document.getElementById('preset').value;
      if (!pt || !presets[pt]) return;
      const p = presets[pt];
      const list = p.rows || [];
      let added = 0, skipped = 0;
      list.forEach(([ios, build, bb]) => {
        if (rows.some(r => r.pt === pt && r.ios === ios && r.build === build)) { skipped++; return; }
        rows.push({ pt, ios, build, bb });
        added++;
      });
      document.getElementById('bulkMsg').textContent = '已套用模板 ' + (p.name || pt) + '：新增 ' + added + ' 条' +
        (skipped ? '，跳过已存在的 ' + skipped + ' 条' : '') + '。核对后点「一键发布」。';
      rebuildFilters(); render();
    }

    function preparePublish() {
      document.getElementById('entries').value = JSON.stringify(rows);
      return true;
    }

    function pickPt(pt) {
      document.getElementById('bulkPt').value = pt;
      document.getElementById('pt').value = pt;
      const box = document.getElementById('bulk');
      box.scrollIntoView({ behavior: 'smooth', block: 'center' });
      box.focus();
    }

    // 初始化
    (function init() {
      const sel = document.getElementById('preset');
      Object.keys(presets).sort().forEach(pt => {
        const opt = document.createElement('option');
        opt.value = pt;
        opt.textContent = pt + (presets[pt].name ? '（' + presets[pt].name + '）' : '');
        sel.appendChild(opt);
      });

      const bak = document.getElementById('bakList');
      if (!backups.length) {
        bak.innerHTML = '<li>暂无备份</li>';
      } else {
        bak.innerHTML = backups.slice(0, 8).map(b =>
          '<li><span>' + esc(b.time) + '</span><span class="kv">' + Math.round(b.size / 102.4) / 10 + ' KB</span>' +
          '<form method="post" action="baseband.php?action=rollback" onsubmit="return confirm(\'确定回滚到 ' + esc(b.name) + '？\')">' +
          '<input type="hidden" name="file" value="' + esc(b.name) + '">' +
          '<button type="submit" class="btn-sm">回滚</button></form></li>'
        ).join('');
      }

      ['fPt', 'sortBy'].forEach(id => document.getElementById(id).addEventListener('change', render));
      document.getElementById('q').addEventListener('input', render);
      document.getElementById('bulkPt').value = '<?php echo htmlspecialchars((string)($_GET["pt"] ?? "")); ?>';
      rebuildFilters(); render();
    })();
  </script>
</body>
</html>
