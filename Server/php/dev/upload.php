<?php
/** 开发者门户 · 上传插件版本（zip + plugin.json 内容）→ 进入待审核队列 */
require_once __DIR__ . '/common.php';

$u = dev_require_login($pdo);
$u = dev_sync_developer($pdo, $u);

$err = '';
$form = [
    'plugin_id' => '', 'version' => '', 'name' => '', 'summary' => '',
    'category' => 'tool', 'readme' => '', 'changelog' => '', 'manifest_json' => '',
];

$CATS = ['tool' => '工具', 'device' => '设备', 'backup' => '备份', 'firmware' => '固件', 'other' => '其他'];
$MAX_ZIP = 20 * 1024 * 1024;

if ($_SERVER['REQUEST_METHOD'] === 'POST') {
    if (!dev_has_permission($u)) {
        $err = '请先在概览页注册成为「社区开发者」。';
    } elseif (!dev_csrf_ok()) {
        $err = '页面已过期，请重试。';
    } else {
        foreach ($form as $k => $_) {
            $form[$k] = trim((string)($_POST[$k] ?? ''));
        }
        $pid = $form['plugin_id'];
        $ver = $form['version'];
        $name = $form['name'];
        $summary = $form['summary'];
        $cat = $form['category'];
        $readme = (string)($_POST['readme'] ?? '');
        $changelog = trim((string)($_POST['changelog'] ?? ''));
        $manifestRaw = (string)($_POST['manifest_json'] ?? '');

        $m = json_decode($manifestRaw, true);
        if (!preg_match('/^[a-z0-9][a-z0-9._-]{2,63}$/', $pid)) $err = '插件 ID 不合法（3–64 位小写字母/数字/._-，如 com.example.mytool）。';
        elseif ($pid === 'imagxhci') $err = 'imagxhci 是保留 ID，不能使用。';
        elseif (!preg_match('/^[0-9A-Za-z][0-9A-Za-z.+_-]{0,31}$/', $ver)) $err = '版本号不合法（如 1.0.0）。';
        elseif ($name === '' || dev_strlen($name) > 64) $err = '名称不能为空，且不超过 64 个字符。';
        elseif (dev_strlen($summary) > 200) $err = '简介不超过 200 个字符。';
        elseif (!isset($CATS[$cat])) $err = '分类不合法。';
        elseif (!is_array($m)) $err = 'plugin.json 内容不是合法的 JSON。';
        elseif ((int)($m['schema'] ?? 0) !== 2) $err = 'plugin.json 需要 "schema": 2。';
        elseif ((string)($m['id'] ?? '') !== $pid) $err = 'plugin.json 里的 id 与填写的插件 ID 不一致。';
        elseif ((string)($m['version'] ?? '') !== $ver) $err = 'plugin.json 里的 version 与填写的版本号不一致。';
        elseif (!isset($_FILES['zip']) || !is_array($_FILES['zip']) || (int)$_FILES['zip']['error'] !== UPLOAD_ERR_OK) $err = '请选择插件 zip 包（或上传失败：错误码 ' . (int)($_FILES['zip']['error'] ?? -1) . '，包上限 20MB）。';
        elseif ((int)$_FILES['zip']['size'] <= 0 || (int)$_FILES['zip']['size'] > $MAX_ZIP) $err = '插件包大小需在 20MB 以内。';

        if ($err === '') {
            $tmp = (string)$_FILES['zip']['tmp_name'];
            $fh = @fopen($tmp, 'rb');
            $magic = $fh ? fread($fh, 4) : '';
            if ($fh) fclose($fh);
            if ($magic !== "PK\x03\x04") $err = '上传的文件不是有效的 zip 包。';
        }

        if ($err === '') {
            try {
                // 插件归属检查
                $st = $pdo->prepare('SELECT * FROM plugins WHERE id = ? LIMIT 1');
                $st->execute([$pid]);
                $plugin = $st->fetch();
                if ($plugin && (int)$plugin['author_user_id'] !== (int)$u['id']) {
                    $err = '该插件 ID 已被其他开发者占用。';
                }
                if ($err === '') {
                    $st = $pdo->prepare('SELECT id FROM plugin_versions WHERE plugin_id = ? AND version = ? LIMIT 1');
                    $st->execute([$pid, $ver]);
                    if ($st->fetch()) $err = '这个版本号已经提交过了，请换一个新版本号。';
                }

                if ($err === '') {
                    $permissions = [];
                    if (isset($m['permissions']) && is_array($m['permissions'])) {
                        foreach ($m['permissions'] as $p) {
                            if (is_string($p) && $p !== '') $permissions[] = substr($p, 0, 32);
                        }
                    }
                    $toolJson = isset($m['tool']) && is_array($m['tool']) ? json_encode($m['tool'], JSON_UNESCAPED_UNICODE) : null;
                    $pageEntry = '';
                    if (isset($m['page']['entry']) && is_string($m['page']['entry'])) {
                        $e = str_replace('\\', '/', trim($m['page']['entry']));
                        if (preg_match('#^[A-Za-z0-9_\-./]+\.html?$#i', $e) && strpos($e, '..') === false) $pageEntry = substr($e, 0, 190);
                    }
                    $minApp = isset($m['minAppVersion']) && is_string($m['minAppVersion']) ? substr($m['minAppVersion'], 0, 32) : '';
                    $desc = isset($m['description']) && is_string($m['description']) ? $m['description'] : '';

                    $now = date('Y-m-d H:i:s');
                    if (!$plugin) {
                        $pdo->prepare(
                            'INSERT INTO plugins (id, name, summary, description, category, author_user_id, author_name, created_at, updated_at)
                             VALUES (?,?,?,?,?,?,?,?,?)'
                        )->execute([$pid, $name, $summary, $desc, $cat, (int)$u['id'], dev_display_name($u), $now, $now]);
                    }

                    $dst = plugin_zip_path($pid, $ver);
                    if (!is_dir(dirname($dst))) @mkdir(dirname($dst), 0775, true);
                    if (!move_uploaded_file($tmp, $dst)) {
                        $err = '保存插件包失败（目录不可写）。';
                    } else {
                        @chmod($dst, 0644);
                        $size = (int)filesize($dst);
                        $sha = hash_file('sha256', $dst);
                        try {
                            $pdo->prepare(
                                'INSERT INTO plugin_versions
                                 (plugin_id, version, name, summary, description, category, min_app_version, permissions,
                                  manifest_json, tool_json, page_entry, readme, changelog, file_name, file_size, sha256,
                                  status, created_at)
                                 VALUES (?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,0,?)'
                            )->execute([
                                $pid, $ver, $name, $summary, $desc, $cat, $minApp, json_encode($permissions, JSON_UNESCAPED_UNICODE),
                                $manifestRaw, $toolJson, $pageEntry, $readme, $changelog, $pid . '-' . $ver . '.zip', $size, $sha, $now,
                            ]);
                            header('Location: index.php?uploaded=1');
                            exit;
                        } catch (Throwable $e) {
                            @unlink($dst);
                            $err = '写入数据库失败：' . $e->getMessage();
                        }
                    }
                }
            } catch (Throwable $e) {
                $err = '上传失败：' . $e->getMessage();
            }
        }
    }
}

dev_header($pdo, '上传插件', 'upload');
?>
<div class="card">
  <h1>上传插件</h1>
  <div class="msg">第一次写插件？看 <a href="guide.php"><b>快速入门</b></a>，或直接下载 <a href="/dl/plugin-sdk/imag-plugin-sdk.zip"><b>SDK 模板包</b></a>（含示例插件与标准控件套件）。</div>
  <p class="muted">提交后进入待审核队列，平台管理员通过后上架；客户端会通过插件索引自动获取更新。包内需要根目录有 <code>plugin.json</code>（schema 2）；页面用 HTML/CSS/JS，宿主自动注入标准控件套件与 <code>window.imag</code> 桥接。</p>
  <p class="muted">插件包结构、清单字段、SDK 用法见客户端仓库 <code>Tools/PluginTemplate/README.md</code> 与同名目录下的示例插件。</p>

  <?php if (!dev_has_permission($u)): ?>
    <div class="msg warn">你还不是「社区开发者」。请先到 <a href="index.php">概览</a> 注册。</div>
  <?php else: ?>
    <?php if ($err !== ''): ?><div class="msg err"><?php echo dev_h($err); ?></div><?php endif; ?>
    <form method="post" enctype="multipart/form-data" style="margin-top:14px;">
      <input type="hidden" name="csrf" value="<?php echo dev_h(dev_csrf()); ?>">
      <div class="row">
        <div class="field" style="flex:1 1 260px;"><label>插件 ID *</label>
          <input type="text" name="plugin_id" value="<?php echo dev_h($form['plugin_id']); ?>" placeholder="com.example.mytool" required maxlength="64"></div>
        <div class="field" style="flex:1 1 140px;"><label>版本 *</label>
          <input type="text" name="version" value="<?php echo dev_h($form['version']); ?>" placeholder="1.0.0" required maxlength="32"></div>
        <div class="field" style="flex:1 1 160px;"><label>分类 *</label>
          <select name="category">
            <?php foreach ($CATS as $k => $label): ?>
              <option value="<?php echo dev_h($k); ?>" <?php echo $form['category'] === $k ? 'selected' : ''; ?>><?php echo dev_h($label); ?></option>
            <?php endforeach; ?>
          </select></div>
      </div>
      <div class="row">
        <div class="field" style="flex:1 1 260px;"><label>名称 *</label>
          <input type="text" name="name" value="<?php echo dev_h($form['name']); ?>" placeholder="显示在插件列表 / 工具箱的名字" required maxlength="64"></div>
        <div class="field" style="flex:2 1 360px;"><label>一句话简介</label>
          <input type="text" name="summary" value="<?php echo dev_h($form['summary']); ?>" placeholder="列表里显示的一句话" maxlength="200"></div>
      </div>
      <div class="field"><label>本次更新说明（changelog）</label>
        <textarea name="changelog" rows="3" placeholder="这个版本改了什么"><?php echo dev_h($form['changelog']); ?></textarea></div>
      <div class="field"><label>详细说明 / 使用文档（readme，可选，支持 Markdown 文本）</label>
        <textarea name="readme" rows="6"><?php echo dev_h($form['readme']); ?></textarea></div>
      <div class="field"><label>plugin.json 内容 *（把包里的 plugin.json 原样粘贴，服务端会校验 schema / id / version，并展示给审核员）</label>
        <textarea name="manifest_json" rows="10" required placeholder='{"schema":2,"id":"com.example.mytool","name":"...","version":"1.0.0",...}'><?php echo dev_h($form['manifest_json']); ?></textarea></div>
      <div class="field"><label>插件 zip 包 *（根目录含 plugin.json；上限 20MB）</label>
        <input type="file" name="zip" accept=".zip" required></div>
      <button type="submit" class="btn primary">提交审核</button>
    </form>
  <?php endif; ?>
</div>
<?php dev_footer(); ?>
