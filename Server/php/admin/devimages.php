<?php
/**
 * 开发者镜像管理。
 *
 * 目录规范（nginx 的 root 是 php/）：
 *     dl/devimages/iOS8/8.0.zip
 *     dl/devimages/iOS8/8.3.zip
 *     dl/devimages/iOS14/14.6.zip
 * 每个 zip 里是一个同名目录，目录里是 DeveloperDiskImage.dmg 与 .signature。
 *
 * 本页扫描这些 zip，自动从「包内目录名 / 文件名」识别 iOS 版本，人工可以逐行纠正，
 * 点保存后写 dl/devimages/index.json —— 客户端按这个文件挑版本下载。
 * 人工纠正的值存在 dl/devimages/overrides.json，下次扫描仍然生效。
 */
if (session_status() === PHP_SESSION_NONE) session_start();
require_once __DIR__ . '/../lib/db.php';
require_once __DIR__ . '/../lib/auth.php';
auth_require_login();

const DV_MAX_SCAN = 400;        // 目录里最多认这么多个包，防止误放到一个几万文件的目录里把页面拖死
const DV_CD_LIMIT = 2097152;    // 中央目录最多读 2 MB（正常只有几 KB）

function dv_dir(): string
{
    return realpath(__DIR__ . '/../dl/devimages') ?: (__DIR__ . '/../dl/devimages');
}

function dv_index_path(): string { return dv_dir() . '/index.json'; }
function dv_override_path(): string { return dv_dir() . '/overrides.json'; }

/** 读一个 JSON 文件成数组，坏了就当空。 */
function dv_read_json(string $path): array
{
    if (!is_file($path)) return [];
    $dec = json_decode((string)@file_get_contents($path), true);
    return is_array($dec) ? $dec : [];
}

/**
 * 读 zip 的文件名清单（只解析中央目录，不解压）。
 * 没有 ZipArchive 扩展也能用；顺便避开「扩展没装」这种部署差异。
 */
function dv_zip_names(string $path): ?array
{
    $fh = @fopen($path, 'rb');
    if (!$fh) return null;

    $size = filesize($path);
    if ($size === false || $size < 22) { fclose($fh); return null; }

    // EOCD 在文件尾部，最多再带 64 KB 注释
    $tailLen = (int)min($size, 66000);
    fseek($fh, $size - $tailLen);
    $tail = fread($fh, $tailLen);
    $pos = strrpos($tail, "PK\x05\x06");
    if ($pos === false || $pos + 22 > strlen($tail)) { fclose($fh); return null; }

    $eocd = unpack('vdisk/vcddisk/vcount/vtotal/Vcdsize/Vcdoffset/vcomment', substr($tail, $pos + 4, 18));
    if ($eocd['cdsize'] <= 0 || $eocd['cdoffset'] <= 0) { fclose($fh); return null; }

    fseek($fh, $eocd['cdoffset']);
    $cd = fread($fh, (int)min($eocd['cdsize'], DV_CD_LIMIT));
    fclose($fh);
    if ($cd === false || $cd === '') return null;

    $names = [];
    $i = 0;
    $len = strlen($cd);
    while ($i + 46 <= $len && substr($cd, $i, 4) === "PK\x01\x02") {
        $h = unpack(
            'vver/vneed/vflags/vmethod/vtime/vdate/Vcrc/Vcsize/Vusize/vnamelen/vextralen/vcommentlen/vdisk/vint/Vext/Voffset',
            substr($cd, $i + 4, 42)
        );
        $names[] = substr($cd, $i + 46, $h['namelen']);
        $i += 46 + $h['namelen'] + $h['extralen'] + $h['commentlen'];
        if (count($names) > 5000) break;
    }
    return $names;
}

/**
 * 从字符串里抽 iOS 版本号，抽不到返回 null。
 * "8.3" / "iPhoneOS8.3.zip" / "iOS 14.7.1" / "13.3(17C54)" 都认。
 *
 * 构建号要带上：iOS 13.3 有 17C50 与 17C54 两个构建（后者随 iPhone 11 系列补发），
 * 两者的开发者镜像不是同一个文件。只写 13.3 会把两份包压成同一个版本，后传的那份覆盖前一份。
 */
function dv_version_in(string $text): ?string
{
    // 后面紧跟字母的数字（12F69 这类构建号）不算版本号
    if (!preg_match('/(?<![\d.])(\d{1,2}\.\d{1,2}(?:\.\d{1,2})?)(?![\d.])(?![A-Za-z])/', $text, $m)) {
        return null;
    }

    $version = $m[1];
    if (preg_match('/(?<![0-9A-Za-z])(\d{1,2}[A-Z]\d{1,4}[a-z]?)(?![0-9A-Za-z])/', $text, $b)) {
        $version .= '(' . $b[1] . ')';
    }
    return $version;
}

/**
 * 识别一个包对应的 iOS 版本。
 * 先看包内 dmg 所在的目录名（最准，能对上用户手动改过名的文件），再看文件名。
 */
function dv_detect_version(string $path, array $names): array
{
    $hasDmg = false;
    $hasSig = false;
    $dirVersion = null;

    foreach ($names as $name) {
        $lower = strtolower($name);
        if (substr($lower, -4) === '.dmg') {
            $hasDmg = true;
            $dir = trim(str_replace('\\', '/', dirname($name)), './');
            if ($dirVersion === null && $dir !== '' && $dir !== '.') {
                $first = explode('/', $dir)[0];
                $dirVersion = dv_version_in($first);
            }
        }
        if (substr($lower, -10) === '.signature') {
            $hasSig = true;
        }
    }

    $fileVersion = dv_version_in(pathinfo($path, PATHINFO_FILENAME));
    $version = $dirVersion ?: $fileVersion;

    // 包内目录常常只写 13.3，构建号只挂在压缩包名上（13.3(17C54).zip）。
    // 这两处分别给了版本号和构建号时拼起来，否则 17C50 与 17C54 会挤成同一个 13.3。
    if ($dirVersion && $fileVersion
        && strpos($dirVersion, '(') === false && strpos($fileVersion, '(') !== false) {
        $version = $dirVersion . substr($fileVersion, strpos($fileVersion, '('));
    }

    return [
        'version' => $version,
        'source' => $dirVersion ? '包内目录' : ($fileVersion ? '文件名' : ''),
        'has_dmg' => $hasDmg,
        'has_sig' => $hasSig,
    ];
}

/** 扫描目录，返回按路径排序的条目列表。 */
function dv_scan(): array
{
    $root = dv_dir();
    if (!is_dir($root)) return [];

    $files = [];
    // iOS8 是规范写法；顺带认小写的 ios8，免得在 Linux 上因为大小写白忙一场
    $patterns = [$root . '/iOS*/*.zip', $root . '/ios*/*.zip', $root . '/*.zip', $root . '/*.ZIP'];
    foreach ($patterns as $pattern) {
        foreach ((array)(glob($pattern) ?: []) as $file) {
            if (is_string($file) && is_file($file)) $files[$file] = true;
        }
    }

    ksort($files);
    $items = [];
    foreach (array_slice(array_keys($files), 0, DV_MAX_SCAN) as $file) {
        $rel = str_replace('\\', '/', substr($file, strlen($root) + 1));
        $names = dv_zip_names($file);
        $info = $names === null
            ? ['version' => dv_version_in(pathinfo($file, PATHINFO_FILENAME)), 'source' => '文件名', 'has_dmg' => false, 'has_sig' => false]
            : dv_detect_version($file, $names);

        $items[] = [
            'file' => $rel,
            'version' => $info['version'],
            'source' => $info['source'],
            'size' => (int)@filesize($file),
            'has_dmg' => $info['has_dmg'],
            'has_sig' => $info['has_sig'],
            'zip_ok' => $names !== null,
        ];
    }
    return $items;
}

/** 版本排序用：8.3 / 14.7.1 / 13.3(17C54) → [8,3,0] + 构建号。带构建号的同版本排在后面，稳定一点。 */
function dv_sort_key(?string $version): array
{
    if (!$version) return [9999, 9999, 9999, '~'];

    $build = '';
    if (preg_match('/\(([^)]+)\)/', $version, $m)) {
        $build = $m[1];
        $version = str_replace($m[0], '', $version);   // 去掉括号再按点拆
    }

    $parts = explode('.', $version);
    $out = [];
    for ($i = 0; $i < 3; $i++) $out[] = isset($parts[$i]) ? (int)$parts[$i] : 0;
    $out[] = $build;
    return $out;
}

$items = dv_scan();
$overrides = dv_read_json(dv_override_path());
$oldIndex = dv_read_json(dv_index_path());

$msg = '';
$msgKind = 'ok';

if ($_SERVER['REQUEST_METHOD'] === 'POST') {
    // 不能用文件路径当表单键：PHP 会把键名里的点号换成下划线（8.3.zip → 8_3_zip），
    // 所以按行编号传，file 与 version 各自成对。
    $rows = $_POST['rows'] ?? [];
    if (!is_array($rows)) $rows = [];

    // 只保留当前还存在的文件的人工设定，删掉的包不再留记录
    $kept = [];
    $byFile = [];
    foreach ($items as $item) $byFile[$item['file']] = $item;

    foreach ($rows as $row) {
        if (!is_array($row)) continue;
        $rel = trim((string)($row['file'] ?? ''));
        $manual = trim((string)($row['version'] ?? ''));
        if ($rel === '' || $manual === '' || !isset($byFile[$rel])) continue;

        // 人工填的形如 8.3 或 13.3(17C54)，别的一律不写
        if (!preg_match('/^\d{1,2}(\.\d{1,2}){0,2}(\(\d{1,2}[A-Z]\d{1,4}[a-z]?\))?$/', $manual)) continue;
        if ($manual === (string)$byFile[$rel]['version']) continue;   // 和自动识别一样就不必存
        $kept[$rel] = $manual;
    }

    $dir = dv_dir();
    $errors = [];

    $ovJson = json_encode($kept, JSON_UNESCAPED_UNICODE | JSON_UNESCAPED_SLASHES | JSON_PRETTY_PRINT);
    if (@file_put_contents(dv_override_path(), $ovJson) === false) {
        $errors[] = '写入 overrides.json 失败（目录不可写？）：' . $dir;
    }

    // 用人工值重新算一遍，再生成 index.json
    $images = [];
    foreach ($items as $item) {
        $rel = $item['file'];
        $version = $kept[$rel] ?? $item['version'];
        if (!$version) continue;
        if (!$item['has_dmg'] || !$item['has_sig']) continue;   // 缺文件的不发布，客户端下下来也挂不上
        $images[$version] = [
            'version' => $version,
            'file' => $rel,
            'size' => $item['size'],
        ];
    }

    $list = array_values($images);
    usort($list, function ($a, $b) {
        $ka = dv_sort_key($a['version']);
        $kb = dv_sort_key($b['version']);
        // 前三项是版本号，第四项是构建号（13.3 与 13.3(17C54) 靠它分开）
        for ($i = 0; $i < 4; $i++) {
            if ($ka[$i] !== $kb[$i]) return $ka[$i] <=> $kb[$i];
        }
        return 0;
    });

    $payload = [
        'updated' => date('Y-m-d H:i:s'),
        'count' => count($list),
        'images' => $list,
    ];
    $indexJson = json_encode($payload, JSON_UNESCAPED_UNICODE | JSON_UNESCAPED_SLASHES | JSON_PRETTY_PRINT);
    if (@file_put_contents(dv_index_path(), $indexJson) === false) {
        $errors[] = '写入 index.json 失败（目录不可写？）：' . dv_index_path();
    }

    if ($errors) {
        $msg = implode('；', $errors) . '。请让 Web 进程用户对该目录有写权限（chown -R www-data:www-data 或 chmod 775）。';
        $msgKind = 'err';
    } else {
        $skipped = count(array_filter($items, function ($i) { return !$i['has_dmg'] || !$i['has_sig'] || !$i['version']; }));
        $msg = '已发布 ' . count($list) . ' 个版本到 index.json，客户端下次取镜像即按此清单匹配。'
             . ($skipped > 0 ? '另有 ' . $skipped . ' 个包因缺 dmg / 缺签名 / 版本认不出没有发布。' : '');
    }

    // 重新读一遍，页面上显示的就是刚落盘的状态
    $items = dv_scan();
    $overrides = dv_read_json(dv_override_path());
    $oldIndex = dv_read_json(dv_index_path());
}

// 合并出最终展示值：人工值优先
foreach ($items as &$item) {
    $rel = $item['file'];
    $item['manual'] = $overrides[$rel] ?? '';
    $item['final'] = $item['manual'] !== '' ? $item['manual'] : $item['version'];
    $item['ok'] = $item['final'] && $item['has_dmg'] && $item['has_sig'];
    $item['mb'] = $item['size'] > 0 ? number_format($item['size'] / 1048576, 1) : '0';
}
unset($item);

// 目录里有还没写进 index.json 的包：刚传完新文件，或者上次没点保存。
// 不自动写盘 —— 人工纠正的值要等运维确认后再生效。
$publishedFiles = [];
foreach ((array)($oldIndex['images'] ?? []) as $img) {
    if (is_array($img) && isset($img['file'])) $publishedFiles[(string)$img['file']] = true;
}
$pending = [];
foreach ($items as $item) {
    if (!$item['ok']) continue;
    if (!isset($publishedFiles[$item['file']])) $pending[] = $item['file'];
}

$published = isset($oldIndex['images']) && is_array($oldIndex['images']) ? count($oldIndex['images']) : 0;
$updatedAt = $oldIndex['updated'] ?? '从未生成';

// 后台导航用同一套链接，改菜单时记得同步其它页面
$navItems = [
    'overview.php'    => '概览',
    'dashboard.php'   => '版本 / 设备',
    'baseband.php'    => '基带管理',
    'devimages.php'   => '开发者镜像',
    'fmi.php'         => '激活锁查询',
    'iboot.php'       => 'iBoot 对照',
    'crashes.php'     => '崩溃日志',
    'users.php'       => '账号管理',
    'appeals.php'     => '封禁申诉',
];
?>
<!doctype html>
<html lang="zh-CN">
<head>
  <meta charset="utf-8">
  <meta name="viewport" content="width=device-width, initial-scale=1">
  <title>iMag 后台 · 开发者镜像</title>
  <link rel="stylesheet" href="style.css">
</head>
<body>
  <header class="topbar">
    <div class="brand">iMag 后台控制台</div>
    <nav class="nav">
      <?php foreach ($navItems as $href => $label): ?>
        <a href="<?php echo $href; ?>"<?php echo $href === 'devimages.php' ? ' class="active"' : ''; ?>><?php echo $label; ?></a>
      <?php endforeach; ?>
      <a href="langs.php">语言调查</a>
      <a href="stats.php">数据看板</a>
      <a href="announcements.php">公告</a>
      <a href="feedback.php">反馈工单</a>
    </nav>
    <a class="btn-ghost" href="logout.php">退出登录</a>
  </header>

  <main class="wrap">
    <?php if ($msg): ?><div class="alert <?php echo $msgKind === 'err' ? '' : 'ok'; ?>"><?php echo htmlspecialchars($msg); ?></div><?php endif; ?>
    <?php if ($pending): ?>
      <div class="alert ok">
        有 <?php echo count($pending); ?> 个包还没写进 index.json（
        <?php echo htmlspecialchars(implode('、', array_slice($pending, 0, 6))); ?><?php echo count($pending) > 6 ? ' 等' : ''; ?>
        ），确认版本无误后点下面的保存。
      </div>
    <?php endif; ?>

    <section class="card">
      <h2>开发者镜像 <span class="badge"><?php echo count($items); ?> 个包</span></h2>
      <p class="muted">
        存放规范：<code>dl/devimages/iOS8/8.0.zip</code>、<code>dl/devimages/iOS8/8.3.zip</code>、<code>dl/devimages/iOS14/14.6.zip</code>。
        每个压缩包里放一个同名目录，目录里是 <code>DeveloperDiskImage.dmg</code> 与 <code>DeveloperDiskImage.dmg.signature</code>。
        版本号默认从包内目录名识别，识别不对可以直接在下面改；改完点保存会重新生成 <code>index.json</code>。<br>
        同一系统版本有多个构建时，文件名和目录名要带上构建号，比如 <code>13.3(17C54).zip</code>：
        13.3 的 17C50 与 17C54 是两份不同的镜像，不带构建号会被当成同一个版本互相覆盖。
        客户端拉镜像时按 index.json 匹配，设备版本不存在时自动取同一大版本里最近的更低版本。
      </p>
      <p class="muted">
        当前 index.json：<strong><?php echo $published; ?></strong> 个版本，更新时间 <strong><?php echo htmlspecialchars($updatedAt); ?></strong>。
        缺 dmg 或缺签名的包不会被发布。
      </p>

      <?php if (!$items): ?>
        <p class="muted">目录里还没有压缩包。把 <code>8.3.zip</code> 之类的文件放到 <code>dl/devimages/iOS&lt;大版本&gt;/</code> 下面，刷新本页即可看到。</p>
      <?php else: ?>
      <form method="post" action="devimages.php">
        <table>
          <thead>
            <tr>
              <th>文件</th>
              <th>大小</th>
              <th>iOS 版本</th>
              <th>识别来源</th>
              <th>状态</th>
            </tr>
          </thead>
          <tbody>
            <?php foreach ($items as $idx => $item): ?>
            <tr>
              <td>
                <code><?php echo htmlspecialchars($item['file']); ?></code>
                <input type="hidden" name="rows[<?php echo $idx; ?>][file]" value="<?php echo htmlspecialchars($item['file']); ?>">
              </td>
              <td class="muted"><?php echo $item['mb']; ?> MB</td>
              <td>
                <input name="rows[<?php echo $idx; ?>][version]"
                       value="<?php echo htmlspecialchars($item['final'] ?? ''); ?>"
                       placeholder="如 8.3 或 13.3(17C54)" style="width:150px">
              </td>
              <td class="muted">
                <?php if ($item['manual'] !== ''): ?>人工指定
                <?php elseif ($item['source'] !== ''): ?><?php echo htmlspecialchars($item['source']); ?>
                <?php else: ?>认不出<?php endif; ?>
              </td>
              <td>
                <?php if (!$item['zip_ok']): ?>
                  <span class="badge" style="color:var(--danger)">包打不开</span>
                <?php elseif (!$item['has_dmg']): ?>
                  <span class="badge" style="color:var(--danger)">缺 dmg</span>
                <?php elseif (!$item['has_sig']): ?>
                  <span class="badge" style="color:var(--danger)">缺签名</span>
                <?php elseif (!$item['final']): ?>
                  <span class="badge" style="color:var(--danger)">版本认不出</span>
                <?php else: ?>
                  <span class="badge">可发布</span>
                <?php endif; ?>
              </td>
            </tr>
            <?php endforeach; ?>
          </tbody>
        </table>

        <div class="form-actions">
          <button type="submit" class="btn primary">保存并生成 index.json</button>
          <button type="button" class="btn" onclick="location.reload()">重新扫描</button>
          <span class="muted">版本号留空表示按自动识别；填了就以你填的为准。</span>
        </div>
      </form>
      <?php endif; ?>
    </section>

    <section class="card">
      <h3>客户端匹配规则</h3>
      <p class="muted">
        设备报 14.5.1：优先找 14.5.1，其次 14.5，都没有就取 14.4、14.3 里的最高版本。<br>
        设备报 14.7：没有 14.7 就取 14.6。<br>
        只往低取，不往高取：旧系统挂不上新系统的镜像，取高的只会换来 ImageMountFailed。<br>
        大版本不同（设备 8.3、服务器只有 14.x）一律不匹配。
      </p>
    </section>
  </main>
</body>
</html>
