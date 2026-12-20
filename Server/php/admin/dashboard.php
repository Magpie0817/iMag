<?php
if (session_status() === PHP_SESSION_NONE) session_start();
require_once __DIR__ . '/../lib/db.php';
require_once __DIR__ . '/../lib/auth.php';
auth_require_login();

// 读取已有发布记录
$releases = $pdo->query('SELECT id, version, changelog, download_url, mandatory, published, created_at
                         FROM releases ORDER BY id DESC')->fetchAll();

// 读取当前设备配置（用于回显到编辑器）
$row = $pdo->query('SELECT payload FROM device_config WHERE id = 1')->fetch();
$payload = $row ? $row['payload'] : '{"images":{},"models":{}}';
$decoded = json_decode($payload, true);
$imgCount = is_array($decoded) && isset($decoded['images']) ? count($decoded['images']) : 0;
$modCount = is_array($decoded) && isset($decoded['models']) ? count($decoded['models']) : 0;

// 插件拦截位置（越狱设备上 bbver 的本体位置，客户端连上后按这份清单改名）
$pluginPaths = [];
if (is_array($decoded) && isset($decoded['bbver']['paths']) && is_array($decoded['bbver']['paths'])) {
    foreach ($decoded['bbver']['paths'] as $p) {
        if (is_string($p) && trim($p) !== '') $pluginPaths[] = trim($p);
    }
}
$pathCount = count($pluginPaths);

$pretty = json_encode(json_decode($payload), JSON_UNESCAPED_UNICODE | JSON_PRETTY_PRINT);

$msg = '';
$msgClass = 'ok';
if (isset($_GET['ok']))  $msg = '保存成功。';
if (isset($_GET['err'])) { $msg = '版本号不能为空。'; $msgClass = ''; }
if (isset($_GET['derr'])) { $msg = '设备配置 JSON 格式不合法（需包含 images 与 models）。'; $msgClass = ''; }
if (isset($_GET['blk']) && (int)$_GET['blk'] > 0) {
    $msg = '已保存，但有 ' . (int)$_GET['blk'] . ' 条插件位置被拦截：系统分区 / 用户数据区 / 不在插件注入目录，'
         . '这类位置改了可能白苹果或丢数据，服务端与客户端都不会执行。';
    $msgClass = '';
}
?>
<!doctype html>
<html lang="zh-CN">
<head>
  <meta charset="utf-8">
  <meta name="viewport" content="width=device-width, initial-scale=1">
  <title>iMag 后台 · 控制台</title>
  <link rel="stylesheet" href="style.css">
</head>
<body>
  <header class="topbar">
    <div class="brand">iMag 后台控制台</div>
    <nav class="nav">
      <a href="overview.php">概览</a>
      <a href="dashboard.php" class="active">版本 / 设备</a>
      <a href="baseband.php">基带管理</a>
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
    <?php if ($msg): ?><div class="alert <?php echo $msgClass; ?>"><?php echo htmlspecialchars($msg); ?></div><?php endif; ?>

    <!-- ============ 版本发布 ============ -->
    <section class="card">
      <h2>版本发布</h2>
      <p class="muted">新增一条「已发布」版本后，客户端启动时会自动比对并提示更新。</p>
      <form method="post" action="release_save.php" class="form-grid">
        <label>版本号（如 26.10.23(89)，括号里填构建次数）</label>
        <input name="version" required placeholder="26.10.23(89)">
        <label>下载地址</label>
        <input name="download_url" placeholder="https://.../iMag_setup.exe">
        <label>更新日志（支持换行）</label>
        <textarea name="changelog" rows="4" placeholder="1. 修复 xxx&#10;2. 新增 yyy"></textarea>
        <label class="chk"><input type="checkbox" name="mandatory"> 强制更新</label>
        <label class="chk"><input type="checkbox" name="published" checked> 已发布（客户端可见）</label>
        <div class="form-actions"><button type="submit" class="btn">发布新版本</button></div>
      </form>

      <h3>历史发布</h3>
      <table>
        <thead><tr><th>版本</th><th>下载</th><th>强制</th><th>已发布</th><th>创建时间</th><th></th></tr></thead>
        <tbody>
          <?php foreach ($releases as $r): ?>
          <tr>
            <td><?php echo htmlspecialchars($r['version']); ?></td>
            <td class="break"><?php echo htmlspecialchars($r['download_url']); ?></td>
            <td><?php echo $r['mandatory'] ? '是' : '否'; ?></td>
            <td><?php echo $r['published'] ? '是' : '否'; ?></td>
            <td><?php echo htmlspecialchars($r['created_at']); ?></td>
            <td><a class="danger" href="release_save.php?delete=<?php echo $r['id']; ?>"
                   onclick="return confirm('确定删除该版本？');">删除</a></td>
          </tr>
          <?php endforeach; ?>
          <?php if (empty($releases)): ?><tr><td colspan="6" class="muted">暂无记录</td></tr><?php endif; ?>
        </tbody>
      </table>
    </section>

    <!-- ============ 设备配置 ============ -->
    <section class="card">
      <h2>设备配置 <span class="badge"><?php echo $imgCount; ?> 图片 / <?php echo $modCount; ?> 机型</span></h2>
      <p class="muted">
        客户端启动时会拉取这里的配置并合并到内置映射表。苹果发布新设备后，直接在此追加即可让旧版本程序也识别。
        字段说明：images 的 key 用 appledb 主标识（imageKey），color 用配色 key；models 的 name 为市场名、cpu 为芯片。
      </p>

      <div class="quick-add">
        <input id="pt"  placeholder="ProductType（如 iPhone16,1）">
        <input id="ik"  placeholder="ImageKey（同代主标识）">
        <input id="cl"  placeholder="Color（如 Blue）">
        <label class="chk"><input type="checkbox" id="hi" checked> 有图</label>
        <input id="nm"  placeholder="市场名（如 iPhone 16 Pro）">
        <input id="cp"  placeholder="芯片（如 A18 Pro）">
        <button type="button" class="btn" onclick="addDevice()">快速添加</button>
      </div>

      <form method="post" action="device_save.php" onsubmit="return syncPluginPaths()">
        <textarea name="payload" id="deviceJson" rows="18" spellcheck="false"><?php echo htmlspecialchars($pretty); ?></textarea>
        <div class="form-actions">
          <button type="submit" class="btn primary">保存设备配置</button>
          <span class="muted">保存后客户端下次启动即生效（已联网的客户端会在启动时自动拉取）。</span>
        </div>
      </form>
    </section>

    <!-- ============ 插件拦截位置 ============ -->
    <section class="card">
      <h2>插件拦截位置 <span class="badge"><?php echo $pathCount; ?> 个</span></h2>
      <p class="muted">
        越狱设备连上后，客户端会在这些位置把 bbver 插件改成 .bak（该插件会篡改基带版本号，让非原生系统显示成原系统）。
        一行一个位置：<b>目录</b>会扫描里面名字含 bbver 的文件，<b>具体文件</b>则直接改名。留空表示只用客户端内置的插件目录。
        必须是以 / 开头的设备绝对路径，例如 <code>/Library/MobileSubstrate/DynamicLibraries/bbver.dylib</code>。
        改完点下面按钮写进设备配置，再点上面的「保存设备配置」。
      </p>
      <p class="muted">
        <b>只接受插件注入目录</b>（…/Library/MobileSubstrate/DynamicLibraries、…/Library/TweakInject、…/usr/lib/TweakInject）。
        系统分区（/System、/usr、/bin、/etc、/private/preboot 等）与用户数据区（/var/mobile、/var/Keychains、
        /var/containers 等）即使填了也不会执行——那里改错会白苹果或丢数据，服务端与客户端各拦一次。
      </p>
      <textarea id="pluginPaths" rows="6" spellcheck="false" placeholder="/Library/MobileSubstrate/DynamicLibraries/bbver.dylib"><?php echo htmlspecialchars(implode("\n", $pluginPaths)); ?></textarea>
      <div class="form-actions">
        <button type="button" class="btn" onclick="writePluginPaths()">写入设备配置</button>
        <span class="muted">保存在 device_config 的 bbver.paths 字段，客户端启动时随设备配置一起拉取。</span>
      </div>
    </section>
  </main>

  <script>
    function addDevice() {
      const ta = document.getElementById('deviceJson');
      let cfg;
      try { cfg = JSON.parse(ta.value); } catch (e) { alert('当前 JSON 无法解析，请先修正'); return; }
      cfg.images = cfg.images || {};
      cfg.models = cfg.models || {};

      const pt = document.getElementById('pt').value.trim();
      const ik = document.getElementById('ik').value.trim() || pt;
      const cl = document.getElementById('cl').value.trim() || 'Blue';
      const hi = document.getElementById('hi').checked;
      const nm = document.getElementById('nm').value.trim() || pt;
      const cp = document.getElementById('cp').value.trim() || '—';
      if (!pt) { alert('请填写 ProductType'); return; }

      cfg.images[pt] = { key: ik, color: cl, img: hi };
      cfg.models[pt] = { name: nm, cpu: cp };

      ta.value = JSON.stringify(cfg, null, 2);
      ['pt','ik','cl','nm','cp'].forEach(id => document.getElementById(id).value = '');
      alert('已添加到编辑器，记得点「保存设备配置」。');
    }

    // 把「插件拦截位置」文本域同步进设备配置 JSON（保存表单时自动调用）
    function syncPluginPaths() {
      const ta = document.getElementById('deviceJson');
      const box = document.getElementById('pluginPaths');
      if (!ta || !box) return true;

      let cfg;
      try { cfg = JSON.parse(ta.value); } catch (e) { return true; }   // JSON 有问题时交给后端报错

      const paths = box.value.split('\n').map(s => s.trim()).filter(s => s !== '');
      if (paths.length) {
        cfg.bbver = cfg.bbver || {};
        cfg.bbver.paths = paths;
      } else if (cfg.bbver) {
        delete cfg.bbver.paths;
        if (Object.keys(cfg.bbver).length === 0) delete cfg.bbver;
      }

      ta.value = JSON.stringify(cfg, null, 2);
      return true;
    }

    function writePluginPaths() {
      syncPluginPaths();
      alert('已写入编辑器，记得点「保存设备配置」。');
    }
  </script>
</body>
</html>
