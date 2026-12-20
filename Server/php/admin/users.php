<?php
/**
 * 后台 · 账号管理
 *
 * 只做管理动作（列表 / 搜索 / 启用禁用 / 重置密码 / 删除 / 新建），
 * 真正的登录鉴权走 api/auth.php，两者共用 users / user_sessions 表。
 */
if (session_status() === PHP_SESSION_NONE) session_start();
require_once __DIR__ . '/../lib/db.php';
require_once __DIR__ . '/../lib/auth.php';
auth_require_login();

// 表不存在时自动创建（旧库首次打开本页也能用）
$pdo->exec(
    'CREATE TABLE IF NOT EXISTS users (
        id              INT AUTO_INCREMENT PRIMARY KEY,
        username        VARCHAR(32)  NOT NULL UNIQUE,
        email           VARCHAR(190) NULL,
        display_name    VARCHAR(64)  NOT NULL DEFAULT \'\',
        password_hash   VARCHAR(255) NOT NULL,
        status          TINYINT      NOT NULL DEFAULT 1,
        failed_attempts INT          NOT NULL DEFAULT 0,
        locked_until    DATETIME     NULL,
        created_at      TIMESTAMP    DEFAULT CURRENT_TIMESTAMP,
        last_login_at   DATETIME     NULL,
        last_login_ip   VARCHAR(45)  NULL
    ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4'
);

// 忘记密码申请单（旧库首次打开本页也能用）
$pdo->exec(
    'CREATE TABLE IF NOT EXISTS password_reset_requests (
        id         INT AUTO_INCREMENT PRIMARY KEY,
        username   VARCHAR(32)  NOT NULL,
        contact    VARCHAR(190) NOT NULL,
        message    VARCHAR(500) NULL,
        status     TINYINT      NOT NULL DEFAULT 0,
        created_at TIMESTAMP    DEFAULT CURRENT_TIMESTAMP,
        ip         VARCHAR(45)  NULL,
        KEY idx_status (status)
    ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4'
);

// 旧库补 exp 列（重复执行会抛错，忽略即可）
try { $pdo->exec('ALTER TABLE users ADD COLUMN exp INT NOT NULL DEFAULT 0'); } catch (Throwable $e) { }

// 旧库补 is_admin 列（管理员：可接收普通用户私信、主页不展示设备）
try { $pdo->exec('ALTER TABLE users ADD COLUMN is_admin TINYINT NOT NULL DEFAULT 0'); } catch (Throwable $e) { }
// 旧库补 can_developer 列（是否允许自行打开「开发人员模式」）
try { $pdo->exec('ALTER TABLE users ADD COLUMN can_developer TINYINT NOT NULL DEFAULT 0'); } catch (Throwable $e) { }

$q = trim((string)($_GET['q'] ?? ''));

if ($q !== '') {
    $stmt = $pdo->prepare(
        'SELECT * FROM users WHERE username LIKE ? OR email LIKE ? ORDER BY id DESC LIMIT 500'
    );
    $like = '%' . $q . '%';
    $stmt->execute([$like, $like]);
} else {
    $stmt = $pdo->query('SELECT * FROM users ORDER BY id DESC LIMIT 500');
}
$users = $stmt->fetchAll();

$total   = (int)$pdo->query('SELECT COUNT(*) FROM users')->fetchColumn();
$enabled = (int)$pdo->query('SELECT COUNT(*) FROM users WHERE status = 1')->fetchColumn();
$sessions = 0;
try {
    $sessions = (int)$pdo->query('SELECT COUNT(*) FROM user_sessions WHERE expires_at > NOW()')->fetchColumn();
} catch (Throwable $e) { /* 表还没建 */ }

// 头衔颜色
$TITLE_COLORS = ['gold' => '#f5c518', 'blue' => '#4cc2ff', 'silver' => '#c0c6d0', 'red' => '#ff6b6b', 'green' => '#43d17a'];

$requests = [];
try {
    $requests = $pdo->query(
        'SELECT * FROM password_reset_requests WHERE status = 0 ORDER BY id DESC LIMIT 50'
    )->fetchAll();
} catch (Throwable $e) { }

$msg = '';
$err = '';
if (isset($_GET['ok']))  $msg = (string)$_GET['ok'];
if (isset($_GET['err'])) $err = (string)$_GET['err'];
$newPwd = (string)($_GET['newpwd'] ?? '');
$newUser = (string)($_GET['newuser'] ?? '');
?>
<!doctype html>
<html lang="zh-CN">
<head>
  <meta charset="utf-8">
  <meta name="viewport" content="width=device-width, initial-scale=1">
  <title>iMag 后台 · 账号管理</title>
  <link rel="stylesheet" href="style.css">
</head>
<body>
  <header class="topbar">
    <div class="brand">iMag 后台控制台</div>
    <nav class="nav">
      <a href="overview.php">概览</a>
      <a href="dashboard.php">版本 / 设备</a>
      <a href="baseband.php">基带管理</a>
      <a href="devimages.php">开发者镜像</a>
      <a href="fmi.php">激活锁查询</a>
<a href="iboot.php">iBoot 对照</a>
      <a href="plugins.php">插件审核</a>
      <a href="file_update.php">后端更新</a>
      <a href="crashes.php">崩溃日志</a>
      <a href="users.php" class="active">账号管理</a>
      <a href="appeals.php">封禁申诉</a>
      <a href="langs.php">语言调查</a>
      <a href="stats.php">数据看板</a>
      <a href="announcements.php">公告</a>
      <a href="feedback.php">反馈工单</a>
    </nav>
    <a class="btn-ghost" href="logout.php">退出登录</a>
  </header>

  <main class="wrap">
    <?php if ($msg): ?><div class="alert ok"><?php echo htmlspecialchars($msg); ?></div><?php endif; ?>
    <?php if ($err): ?><div class="alert err"><?php echo htmlspecialchars($err); ?></div><?php endif; ?>

    <?php if ($newUser !== '' && $newPwd !== ''): ?>
      <div class="alert ok">
        已创建账号 <b><?php echo htmlspecialchars($newUser); ?></b>，初始密码：
        <code><?php echo htmlspecialchars($newPwd); ?></code>（请立即告知用户，本页刷新后不再显示）
      </div>
    <?php elseif ($newPwd !== ''): ?>
      <div class="alert ok">
        新密码：<code><?php echo htmlspecialchars($newPwd); ?></code>（请复制保存，本页刷新后不再显示）
      </div>
    <?php endif; ?>

    <!-- 概览 -->
    <section class="card">
      <h2>账号概览</h2>
      <p class="muted">
        共 <b><?php echo $total; ?></b> 个账号，其中正常 <b><?php echo $enabled; ?></b> 个、禁用
        <b><?php echo max(0, $total - $enabled); ?></b> 个；当前有效登录会话 <b><?php echo $sessions; ?></b> 个。
      </p>
      <p class="muted">
        客户端通过 <code>POST /api/auth</code> 注册与登录；登录成功后拿到 64 位 token，默认 90 天有效。<br>
        经验值由 <code>POST /api/account</code> 上报：连接设备 +10、完成刷机 +50、查看验机报告 +5、查看基带 +3
        （每账号每天有次数上限，服务端去重）。满 100 经验升 1 级。
      </p>
    </section>

    <!-- 忘记密码申请 -->
    <section class="card">
      <h2>密码重置申请</h2>
      <p class="muted">用户在「忘记密码」里因设备记录不足无法自助找回时，可以留下联系方式提交申请，出现在这里。</p>
      <?php if (count($requests) === 0): ?>
        <p class="muted">暂无待处理的申请。</p>
      <?php else: ?>
      <table>
        <thead>
          <tr>
            <th style="width:60px">ID</th>
            <th style="width:160px">用户名</th>
            <th>联系方式</th>
            <th>备注</th>
            <th style="width:160px">提交时间</th>
            <th style="width:120px">操作</th>
          </tr>
        </thead>
        <tbody>
        <?php foreach ($requests as $r): ?>
          <tr>
            <td><?php echo (int)$r['id']; ?></td>
            <td><b><?php echo htmlspecialchars($r['username']); ?></b></td>
            <td class="break"><?php echo htmlspecialchars($r['contact']); ?></td>
            <td class="muted break"><?php echo htmlspecialchars((string)($r['message'] ?? '')); ?></td>
            <td class="muted"><?php echo htmlspecialchars((string)$r['created_at']); ?></td>
            <td>
              <form method="post" action="user_action.php" style="display:inline"
                    onsubmit="return confirm('标记为已处理？');">
                <input type="hidden" name="do" value="resolve_request">
                <input type="hidden" name="id" value="<?php echo (int)$r['id']; ?>">
                <button class="btn-sm" type="submit">标记已处理</button>
              </form>
            </td>
          </tr>
        <?php endforeach; ?>
        </tbody>
      </table>
      <?php endif; ?>
    </section>

    <!-- 新建账号 -->
    <section class="card">
      <h2>新建账号</h2>
      <p class="muted">用于手工开通账号（一般让用户在客户端自行注册即可）。密码留空会自动生成。</p>
      <form method="post" action="user_action.php" class="form-grid">
        <input type="hidden" name="do" value="create">
          <label>用户 ID（注册后锁定）</label>
          <input name="username" required placeholder="3–32 位，字母/数字/_ . -">
        <label>邮箱（可选）</label>
        <input name="email" placeholder="user@example.com">
        <label>初始密码（留空自动生成）</label>
        <input name="password" placeholder="至少 8 位">
        <div class="form-actions"><button type="submit" class="btn">创建账号</button></div>
      </form>
    </section>

    <!-- 账号列表 -->
    <section class="card">
      <h2>账号列表</h2>

      <form method="get" action="users.php" class="form-grid" style="margin-bottom:12px">
        <input name="q" value="<?php echo htmlspecialchars($q); ?>" placeholder="按用户 ID / 用户名 / 邮箱搜索">
        <div class="form-actions">
          <button type="submit" class="btn">搜索</button>
          <a class="btn-ghost" href="users.php">清空</a>
        </div>
      </form>

      <?php if (count($users) === 0): ?>
        <p class="muted">还没有账号。</p>
      <?php else: ?>
      <table>
        <thead>
          <tr>
            <th style="width:60px">ID</th>
            <th>用户 ID / 用户名</th>
            <th>邮箱</th>
            <th style="width:80px">状态</th>
            <th style="width:80px">经验</th>
            <th style="width:200px">头衔</th>
            <th style="width:160px">注册时间</th>
            <th style="width:160px">最后登录</th>
            <th style="width:160px">最后活跃</th>
            <th style="width:90px">操作</th>
          </tr>
        </thead>
        <tbody>
        <?php foreach ($users as $u): ?>
          <tr>
            <td><?php echo (int)$u['id']; ?></td>
            <td>
              <b><?php echo htmlspecialchars($u['username']); ?></b>
              <?php if (!empty($u['display_name']) && $u['display_name'] !== $u['username']): ?>
                <span class="muted">（<?php echo htmlspecialchars($u['display_name']); ?>）</span>
              <?php endif; ?>
              <?php if (!empty($u['title'])): ?>
                <?php $tc = $TITLE_COLORS[$u['title_color'] ?? 'gold'] ?? '#f5c518'; ?>
                <span style="color:<?php echo $tc; ?>;border:1px solid <?php echo $tc; ?>66;
                             border-radius:6px;padding:1px 6px;font-size:11px;margin-left:6px;">
                  <?php echo htmlspecialchars($u['title']); ?>
                </span>
              <?php endif; ?>
              <?php if (!empty($u['locked_until']) && strtotime($u['locked_until']) > time()): ?>
                <span class="muted">· 锁定至 <?php echo htmlspecialchars($u['locked_until']); ?></span>
              <?php endif; ?>
              <?php if (!empty($u['is_admin'])): ?>
                <span style="color:#4cc2ff;border:1px solid #4cc2ff66;
                             border-radius:6px;padding:1px 6px;font-size:11px;margin-left:6px;">
                  管理员
                </span>
              <?php endif; ?>
              <?php if (!empty($u['can_developer'])): ?>
                <span style="color:#c58af9;border:1px solid #c58af966;
                             border-radius:6px;padding:1px 6px;font-size:11px;margin-left:6px;">
                  开发者
                </span>
              <?php endif; ?>
            </td>
            <td class="muted"><?php echo htmlspecialchars((string)($u['email'] ?? '—')); ?></td>
            <td>
              <?php if ((int)$u['status'] === 1): ?>
                <span style="color:#2ea043">正常</span>
              <?php else: ?>
                <span style="color:#d9534f">已禁用</span>
              <?php endif; ?>
            </td>
            <td><?php echo (int)($u['exp'] ?? 0); ?></td>
            <td>
              <?php if (!empty($u['title'])): ?>
                <?php $tcv = $TITLE_COLORS[$u['title_color'] ?? 'gold'] ?? '#f5c518'; ?>
                <span style="color:<?php echo $tcv; ?>;border:1px solid <?php echo $tcv; ?>66;
                             border-radius:6px;padding:1px 6px;font-size:11px;">
                  <?php echo htmlspecialchars($u['title']); ?>
                </span>
              <?php else: ?>
                <span class="muted">—</span>
              <?php endif; ?>
            </td>
            <td class="muted"><?php echo htmlspecialchars((string)($u['created_at'] ?? '—')); ?></td>
            <td class="muted"><?php echo htmlspecialchars((string)($u['last_login_at'] ?? '从未登录')); ?></td>
            <td class="muted">
              <?php
                // 「最后登录」只记登录动作；这里是在线心跳（users.last_active），
                // 排查「好友看到的上线时间」时以这一列为准。
                $la = (string)($u['last_active'] ?? '');
                if ($la === '') {
                    echo '—';
                } elseif (time() - strtotime($la) < 90) {
                    echo '<span style="color:#2ea043">在线</span>';
                } else {
                    echo htmlspecialchars($la);
                }
              ?>
            </td>
            <td class="ops">
              <!-- 所有行内动作收进一个「操作」按钮的二级菜单，避免一排按钮把表格挤爆 -->
              <details class="opmenu">
                <summary>操作<span class="caret">▾</span></summary>
                <div class="opmenu-panel">

                  <div class="oprow">
                    <form method="post" action="user_action.php">
                      <input type="hidden" name="do" value="<?php echo ((int)$u['status'] === 1) ? 'disable' : 'enable'; ?>">
                      <input type="hidden" name="id" value="<?php echo (int)$u['id']; ?>">
                      <button class="btn-sm" type="submit"><?php echo ((int)$u['status'] === 1) ? '禁用账号' : '启用账号'; ?></button>
                    </form>
                    <form method="post" action="user_action.php"
                          onsubmit="var v=prompt('输入新的用户 ID（3–32 位，仅字母/数字/_ . -）','<?php echo htmlspecialchars($u['username'], ENT_QUOTES); ?>'); if(!v||v==='<?php echo htmlspecialchars($u['username'], ENT_QUOTES); ?>') return false; this.newid.value=v; return true;">
                      <input type="hidden" name="do" value="rename">
                      <input type="hidden" name="id" value="<?php echo (int)$u['id']; ?>">
                      <input type="hidden" name="newid" value="">
                      <button class="btn-sm" type="submit">修改 ID</button>
                    </form>
                  </div>

                  <form method="post" action="user_action.php"
                        onsubmit="return confirm('重置该账号密码？原密码将失效，所有已登录设备会被踢下线。');">
                    <input type="hidden" name="do" value="reset_password">
                    <input type="hidden" name="id" value="<?php echo (int)$u['id']; ?>">
                    <button class="btn-sm" type="submit">重置密码</button>
                  </form>

                  <div class="op-sep"></div>
                  <div class="op-label">头衔（显示在用户名旁）</div>
                  <form method="post" action="user_action.php" class="op-title">
                    <input type="hidden" name="do" value="set_title">
                    <input type="hidden" name="id" value="<?php echo (int)$u['id']; ?>">
                    <input name="title" value="<?php echo htmlspecialchars((string)($u['title'] ?? '')); ?>"
                           placeholder="头衔" maxlength="32">
                    <select name="color">
                      <?php foreach ($TITLE_COLORS as $ck => $cc): ?>
                        <option value="<?php echo $ck; ?>"
                          <?php echo ($u['title_color'] ?? 'gold') === $ck ? 'selected' : ''; ?>>
                          <?php echo ['gold'=>'金','blue'=>'蓝','silver'=>'银','red'=>'红','green'=>'绿'][$ck]; ?>
                        </option>
                      <?php endforeach; ?>
                    </select>
                    <button class="btn-sm" type="submit">保存</button>
                  </form>

                  <div class="op-sep"></div>
                  <div class="oprow">
                    <?php if (!empty($u['is_admin'])): ?>
                      <form method="post" action="user_action.php"
                            onsubmit="return confirm('取消该用户的管理员权限？');">
                        <input type="hidden" name="do" value="unset_admin">
                        <input type="hidden" name="id" value="<?php echo (int)$u['id']; ?>">
                        <button class="btn-sm" type="submit">取消管理员</button>
                      </form>
                    <?php else: ?>
                      <form method="post" action="user_action.php"
                            onsubmit="return confirm('赋予该用户管理员权限？管理员可接收普通用户私信且不展示自己的设备。');">
                        <input type="hidden" name="do" value="set_admin">
                        <input type="hidden" name="id" value="<?php echo (int)$u['id']; ?>">
                        <button class="btn-sm" type="submit">设管理员</button>
                      </form>
                    <?php endif; ?>

                    <?php if (!empty($u['can_developer'])): ?>
                      <form method="post" action="user_action.php"
                            onsubmit="return confirm('关闭该用户的开发者权限？关闭后对方登录后不再自动开启全部功能。');">
                        <input type="hidden" name="do" value="unset_developer">
                        <input type="hidden" name="id" value="<?php echo (int)$u['id']; ?>">
                        <button class="btn-sm" type="submit">取消开发者</button>
                      </form>
                    <?php else: ?>
                      <form method="post" action="user_action.php"
                            onsubmit="return confirm('允许该用户登录后自动开启全部功能（含未完成的功能）？');">
                        <input type="hidden" name="do" value="set_developer">
                        <input type="hidden" name="id" value="<?php echo (int)$u['id']; ?>">
                        <button class="btn-sm" type="submit">给开发者权限</button>
                      </form>
                    <?php endif; ?>
                  </div>

                  <div class="op-sep"></div>
                  <form method="post" action="user_action.php"
                        onsubmit="return confirm('删除账号后不可恢复，确定删除？');">
                    <input type="hidden" name="do" value="delete">
                    <input type="hidden" name="id" value="<?php echo (int)$u['id']; ?>">
                    <button class="btn-sm btn-danger" type="submit">删除账号</button>
                  </form>

                </div>
              </details>
            </td>
          </tr>
        <?php endforeach; ?>
        </tbody>
      </table>
      <?php endif; ?>
    </section>
  </main>

  <script>
    // 「操作」二级菜单：同时只展开一个；点页面空白处或按 Esc 自动收起
    document.addEventListener('click', function (e) {
      var open = document.querySelectorAll('details.opmenu[open]');
      for (var i = 0; i < open.length; i++) {
        if (!open[i].contains(e.target)) open[i].open = false;
      }
    });
    document.addEventListener('keydown', function (e) {
      if (e.key !== 'Escape') return;
      document.querySelectorAll('details.opmenu[open]').forEach(function (d) { d.open = false; });
    });
  </script>
</body>
</html>
