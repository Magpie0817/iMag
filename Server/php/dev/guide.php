<?php
/**
 * 开发者门户 · 快速入门
 * 零基础开发者看这一页就能做一个插件：直接下载 SDK 模板、照抄改 id 与页面、打包上传。
 * 页面本身不依赖额外容器/静态站：直接由现有 web 容器渲染，SDK 文件放在 /dl/plugin-sdk/。
 */
require_once __DIR__ . '/common.php';
dev_header($pdo, '快速入门', 'guide');

function gcode(string $text): string
{
    return '<pre class="code">' . dev_h(trim($text, "\r\n")) . '</pre>';
}
?>
<div class="card">
  <h1>开发者快速入门</h1>
  <p class="muted">
    做一个 iMag 插件不需要装 Visual Studio，也不需要会 C#：会写 <b>HTML / CSS / JS</b> 就够了。
    一个插件就是一个 zip：里面的 <code>plugin.json</code> 告诉 iMag 叫什么、页面在哪、能不能在工具箱出现；
    页面用网页写，由 iMag 内嵌浏览器打开；需要读写设备/跑程序时，调用我们提供的 <code>window.imag</code> 接口即可。
    全程只能通过官方接口拿数据，<b>不能注入或修改 iMag 主程序</b>。
  </p>
  <div class="dl-row">
    <a class="dl-btn" href="/dl/plugin-sdk/imag-plugin-sdk.zip" download>
      <strong>下载 SDK 模板包（.zip）</strong><span>完整示例插件 + 标准控件套件 + 开发文档，解压即可改</span></a>
    <a class="dl-btn" href="/dl/plugin-sdk/README.md" download>
      <strong>下载开发文档（README.md）</strong><span>字段表 / API / 动作说明</span></a>
    <a class="dl-btn" href="/dl/plugin-sdk/imag-plugin.css" download>
      <strong>imag-plugin.css</strong><span>标准控件样式（iMag 也会自动注入）</span></a>
    <a class="dl-btn" href="/dl/plugin-sdk/imag-plugin.js" download>
      <strong>imag-plugin.js</strong><span>window.imag 桥接 + imag.ui 控件助手</span></a>
  </div>
  <p class="kv-note">提示：宿主打开插件时会自动注入样式和 SDK，正常插件页面不需要自己引用；下载这两个文件只是为了本地浏览器预览方便。</p>
  <div class="toc">
    <a href="#g-what">插件长什么样</a>
    <a href="#g-3steps">三步做出第一个插件</a>
    <a href="#g-manifest">plugin.json 字段</a>
    <a href="#g-page">页面与标准控件</a>
    <a href="#g-api">window.imag 接口</a>
    <a href="#g-actions">动作（exe/脚本）</a>
    <a href="#g-debug">本地调试</a>
    <a href="#g-publish">上传与审核</a>
    <a href="#g-rules">规则与常见问题</a>
  </div>
</div>

<div class="card anchor" id="g-what">
  <h2>插件长什么样</h2>
  <p>一个插件包（zip）解压后通常是这样：</p>
  <?php echo gcode('
my-plugin.zip
├─ plugin.json          清单（必须，放在 zip 根目录）
├─ index.html           工具页面（HTML/CSS/JS，随便写）
├─ actions/hello.ps1    可选：插件动作（exe / ps1 / bat）
└─ assets/              可选：图片、样式等');
  ?>
  <ul>
    <li><b>页面</b>：显示在 iMag 的「多任务 / 工具箱小工具」里，本质是一个本地网页；</li>
    <li><b>动作</b>：页面里 <code>imag.run('动作id')</code> 时，由 iMag 起一个子进程执行插件自带的 <code>exe / ps1 / bat</code>，把输出原样回传给页面；</li>
    <li><b>dll</b>：可以作为你自己 exe 的依赖一起放在包里，但 iMag <b>不会</b>把它加载进主进程；</li>
    <li><b>数据</b>：读取当前设备信息、监听设备变化，只能通过 <code>window.imag</code> 接口；插件自己的配置可存浏览器 localStorage 或通过 <code>IMAG_DATA_DIR</code> 存到自己的数据目录。</li>
  </ul>
</div>

<div class="card anchor" id="g-3steps">
  <h2>三步做出第一个插件</h2>
  <ol class="steps">
    <li><b>下载并解压 <a href="/dl/plugin-sdk/imag-plugin-sdk.zip">SDK 模板包</a></b>，得到 <code>plugin.json</code>、<code>index.html</code>、<code>actions/hello.ps1</code>、<code>sdk/</code>。</li>
    <li><b>改两个地方</b>：
      <ul>
        <li><code>plugin.json</code> 里的 <code>"id"</code> 换成你自己的（反向域名风格，如 <code>com.yourname.firsttool</code>，全局唯一且上架后不要改）；<code>"name"</code>、<code>"version"</code>、<code>"author"</code> 改成你的；</li>
        <li>打开 <code>index.html</code>，改标题文字、按钮、布局；用 Notepad 或 VS Code 都行。</li>
      </ul>
    </li>
    <li><b>打包成 zip 上传</b>：选中 <code>plugin.json</code>、<code>index.html</code> 等文件（根目录就是这些文件），压缩成 zip →
      在 iMag「设置 → 插件 → 安装本地插件…」选它，立刻出现在工具箱里；调试满意后到门户 <a href="upload.php">上传插件</a> 提交审核。</li>
  </ol>
  <p class="kv-note">模板自带的 <code>com.example.hello</code> 可以直接跑通，先看到效果再改成你自己的内容最省事。</p>
</div>

<div class="card anchor" id="g-manifest">
  <h2>plugin.json 字段（schema 2）</h2>
  <?php echo gcode('
{
  "schema": 2,
  "id": "com.example.hello",
  "name": "Hello 设备信息",
  "version": "1.0.0",
  "author": { "name": "你的名字", "contact": "you@example.com" },
  "description": "一句话介绍插件",
  "category": "tool",
  "minAppVersion": "1.0.9.4",
  "permissions": ["device.read", "exec"],
  "tool": { "title": "Hello 设备", "glyph": "E8A9", "description": "工具箱里显示的说明", "showInToolbox": true },
  "page": { "type": "html", "entry": "index.html" },
  "actions": [
    { "id": "ping", "label": "执行示例动作", "run": "actions/hello.ps1", "args": [], "elevated": false, "timeoutSec": 30 }
  ],
  "files": []
}');
  ?>
  <table>
    <thead><tr><th>字段</th><th>说明</th></tr></thead>
    <tbody>
      <tr><td><code>schema</code></td><td>固定写 <code>2</code>。</td></tr>
      <tr><td><code>id</code></td><td>插件唯一标识：3–64 位小写字母/数字/<code>.</code><code>_</code><code>-</code>，反向域名风格；<code>imagxhci</code> 为保留 id；上架后不能改。</td></tr>
      <tr><td><code>name</code> / <code>version</code></td><td>显示名称（≤64 字）；版本号如 <code>1.0.0</code>，每次上传新版本要递增。</td></tr>
      <tr><td><code>author</code></td><td>作者信息 <code>{name, contact}</code>。</td></tr>
      <tr><td><code>description</code> / <code>category</code></td><td>简介（≤300 字）；分类如 tool / device / backup / firmware / other。</td></tr>
      <tr><td><code>minAppVersion</code></td><td>可选，最低 iMag 版本；比它低的客户端会拒绝安装。</td></tr>
      <tr><td><code>permissions</code></td><td>权限声明（安装提示 + 审核参考）：<code>device.read</code>、<code>exec</code>、<code>elevate</code>、<code>network</code>、<code>filesystem</code>。</td></tr>
      <tr><td><code>tool</code></td><td>注册到「工具箱 / 小工具」的入口；<code>glyph</code> 是 Segoe MDL2 的 4 位十六进制码（如 <code>E8A9</code>）或单个字符；<code>showInToolbox:false</code> 可只保留页面不显示磁贴。</td></tr>
      <tr><td><code>page</code></td><td>必填（工具页）：<code>{"type":"html","entry":"index.html"}</code>，相对路径，必须是包内的 .html 文件。</td></tr>
      <tr><td><code>actions</code></td><td>可被 <code>imag.run()</code> 调用的动作，见下文。</td></tr>
      <tr><td><code>files</code></td><td>可选：<code>[{path,size,sha256}]</code>，写了就逐文件校验（大小写/哈希不符会安装失败）。</td></tr>
    </tbody>
  </table>
</div>

<div class="card anchor" id="g-page">
  <h2>页面与标准控件</h2>
  <p>页面就是普通网页，宿主打开时自动注入 <code>imag-plugin.css</code>（标准控件样式）和 <code>window.imag</code>（SDK）。推荐直接套用标准类名，界面就会和 iMag 风格一致、自动跟随亮/暗色：</p>
  <ul>
    <li>布局：<code>imag-page</code>（可加 <code>is-narrow</code>）、<code>imag-title</code>、<code>imag-subtitle</code>、<code>imag-section</code>、<code>imag-card</code>、<code>imag-actions</code>、<code>imag-row</code></li>
    <li>按钮：<code>imag-btn</code>，可加 <code>is-primary</code> / <code>is-danger</code> / <code>is-ghost</code> / <code>is-small</code></li>
    <li>表单：<code>imag-field</code>、<code>imag-label</code>、<code>imag-input</code>、<code>imag-select</code>、<code>imag-textarea</code></li>
    <li>信息展示：<code>imag-info</code>（键值列表）、<code>imag-badge</code>、<code>imag-banner</code>、<code>imag-log</code>、<code>imag-progress</code>、<code>imag-spinner</code>、<code>imag-img</code>、<code>imag-empty</code>、<code>imag-muted</code>、<code>imag-small</code>、<code>imag-mono</code></li>
  </ul>
  <p>也可以用 JS 助手直接生成这些标准控件（<code>imag.ui</code>），不用记类名：</p>
  <?php echo gcode('
<div class="imag-page is-narrow">
  <h1 class="imag-title">我的工具</h1>
  <div id="info"></div>
  <div class="imag-actions">
    <button class="imag-btn is-primary" id="btnRun">运行动作</button>
  </div>
  <pre class="imag-log" id="log"></pre>
</div>
<script>
  // 读取当前设备信息并渲染成标准信息列表
  imag.getContext().then(function (ctx) {
    imag.ui.info("#info", {
      "设备名称": ctx.device ? ctx.device.name : "未连接",
      "机型": ctx.device ? (ctx.device.model || ctx.device.productType) : "—",
      "iOS 版本": ctx.device ? ctx.device.iosVersion : "—"
    });
  });

  document.getElementById("btnRun").onclick = async function () {
    var res = await imag.run("ping", { from: "guide" });
    document.getElementById("log").textContent = res.stdout || res.error || ("退出码 " + res.code);
    imag.ui.toast(res.code === 0 ? "完成" : "执行结束");
  };

  // 设备插拔 / 切换时宿主会推送
  imag.onDeviceChange(function (device) {
    imag.ui.toast(device ? "设备已连接：" + device.name : "设备已断开");
  });
</script>');
  ?>
  <p class="kv-note">页面只能用相对路径引用包内文件；外部链接跳转、<code>window.open</code> 会被宿主拦截；图片请用包内相对路径。</p>
</div>

<div class="card anchor" id="g-api">
  <h2>window.imag 接口</h2>
  <table>
    <thead><tr><th>接口</th><th>说明</th></tr></thead>
    <tbody>
      <tr><td><code>await imag.getContext()</code></td><td>返回 <code>{app:{version}, plugin:{id,name,version,dir,dataDir}, device}</code>。device 为当前选中设备的只读快照：<code>udid, name, productType, model, iosVersion, serial, batteryPercent, connection, isWireless</code>；没连接设备时为 <code>null</code>。</td></tr>
      <tr><td><code>imag.onDeviceChange(fn)</code></td><td>设备插拔 / 切换 / 刷新时回调，参数是新的 device 快照（或 null）。</td></tr>
      <tr><td><code>await imag.run(actionId, args)</code></td><td>执行清单 <code>actions</code> 里声明的动作。args 传数组按位置追加；传对象会展开成 <code>--key=value</code> 追加。返回 <code>{code, stdout, stderr, timedOut, error}</code>。</td></tr>
      <tr><td><code>imag.ui.*</code></td><td>标准控件助手：<code>button / card / info / image / log / banner / badge / progress / spinner / field / input / select / empty / toast</code>。</td></tr>
    </tbody>
  </table>
  <p class="kv-note">没有 <code>chrome.webview</code>（本地浏览器直接预览）时，<code>getContext / run</code> 会报错提示，<code>imag.ui.*</code> 仍可用于调界面。</p>
</div>

<div class="card anchor" id="g-actions">
  <h2>动作：让插件执行 exe / 脚本</h2>
  <p>在 <code>plugin.json</code> 的 <code>actions</code> 里声明，页面里用 <code>imag.run(动作id)</code> 触发。宿主会起一个子进程，工作目录是插件目录：</p>
  <table>
    <thead><tr><th>字段</th><th>说明</th></tr></thead>
    <tbody>
      <tr><td><code>id</code></td><td>动作标识（字母数字 <code>_ . -</code>，≤32 位），页面里 <code>imag.run(id)</code> 用。</td></tr>
      <tr><td><code>run</code></td><td>插件目录内的相对路径：支持 <code>.exe</code>、<code>.ps1</code>（自动用 powershell 执行并绕过执行策略）、<code>.bat/.cmd</code>。</td></tr>
      <tr><td><code>args</code></td><td>固定参数数组（可选），页面传入的 args 会追加在后面。</td></tr>
      <tr><td><code>elevated</code></td><td><code>true</code> 时弹 UAC 以管理员运行；注意提权进程拿不到环境变量，也无法重定向输出。</td></tr>
      <tr><td><code>timeoutSec</code></td><td>超时秒数（默认 120，最大 3600）；超时或取消会杀整个进程树。输出最多回传 512KB。</td></tr>
    </tbody>
  </table>
  <p>宿主给动作注入的环境变量：</p>
  <table>
    <thead><tr><th>环境变量</th><th>内容</th></tr></thead>
    <tbody>
      <tr><td><code>IMAG_PLUGIN_ID</code> / <code>IMAG_PLUGIN_DIR</code> / <code>IMAG_PLUGIN_VERSION</code></td><td>插件标识 / 插件目录 / 版本</td></tr>
      <tr><td><code>IMAG_DATA_DIR</code></td><td>这个插件自己的可写数据目录（可用来存配置、日志、导出文件）</td></tr>
      <tr><td><code>IMAG_APP_VERSION</code></td><td>当前 iMag 版本</td></tr>
      <tr><td><code>IMAG_DEVICE_JSON</code></td><td>当前设备快照 JSON（无设备时是 <code>null</code>），和自己的 exe 配合非常方便</td></tr>
    </tbody>
  </table>
  <p>动作输出请用 <b>UTF-8</b>（PowerShell 在脚本开头加 <code>[Console]::OutputEncoding = [System.Text.Encoding]::UTF8</code>），示例见模板里的 <code>actions/hello.ps1</code>。</p>
</div>

<div class="card anchor" id="g-debug">
  <h2>本地调试</h2>
  <ol class="steps">
    <li>改完文件重新压缩成 zip；</li>
    <li>先到 iMag「设置 → 隐私」打开「允许安装未签名插件」（本地 zip 没有平台签名，默认会被拒绝）；再回到 设置 → 插件 →「安装本地插件…」选择 zip：同 id 再装一次就是覆盖升级，不需要先卸载；</li>
    <li>打开工具箱里的插件磁贴，页面会加载最新版本（开发者模式下 WebView2 调试工具可用）；</li>
    <li>只调界面：直接用浏览器打开 <code>index.html</code> 即可（模板的 <code>sdk/</code> 目录自带样式和 JS）。</li>
  </ol>
</div>

<div class="card anchor" id="g-publish">
  <h2>上传与审核</h2>
  <ol class="steps">
    <li>用 iMag 账号 <a href="login.php">登录</a> / <a href="register.php">注册</a> 本门户（已有后台开发者权限的账号登录即自动成为社区开发者）；</li>
    <li>到 <a href="upload.php">上传插件</a>：填插件 ID、版本、分类、名称、简介、更新说明，粘贴 <code>plugin.json</code> 原文，并上传 zip（≤20MB）；</li>
    <li>提交后在概览页看审核状态：平台管理员通过后自动上架，客户端启动 / 打开插件页时会通过插件索引检查更新；被拒绝会显示原因，改完换一个版本号重新提交即可。</li>
  </ol>
  <p class="kv-note">同一个插件 ID 只有作者本人能继续发新版本；不同插件 ID 可以分别上架。</p>
  <h3 style="margin-top:12px">平台签名</h3>
  <ul>
    <li>审核通过时平台会用私钥（ECDSA P-256 / SHA-256）为该版本签名，签名覆盖 <code>imag-plugin-v1|插件ID|版本|zip 的 sha256 小写|zip 字节数</code>；</li>
    <li>客户端安装 / 更新时先校验 zip 的 sha256，再验签；签名无效默认拒绝安装（用户可在「设置 → 隐私 → 允许安装未签名插件」放宽）；</li>
    <li>公钥：<a href="/dl/plugins_signing_public_key.pem">/dl/plugins_signing_public_key.pem</a>（PEM，SPKI）；索引 / 详情接口里每个版本都有 <code>sig</code> 字段（base64，ASN.1 DER），可自行离线验证；</li>
    <li>已上架的版本被下架后：已安装该版本的客户端会禁用该插件；整插件下架时客户端会自动卸载。用户可在客户端「设置 → 插件」里举报滥用或恶意插件。</li>
  </ul>
</div>

<div class="card anchor" id="g-rules">
  <h2>规则与常见问题</h2>
  <ul>
    <li><b>硬性规则</b>：不修改 / 注入 / 钩住 iMag 主程序；只通过 <code>window.imag</code> 与自带动作进程工作；不捆绑与功能无关的程序；不搞恶意行为。</li>
    <li><b>审核看什么</b>：页面与说明是否一致、动作权限是否声明完整、是否夹带无关文件、<code>plugin.json</code> 与上传信息是否一致。</li>
    <li><b>为什么 dll 不能直接加载？</b>为了主程序稳定与安全，插件 dll 不加载进 iMag 进程；请把它作为自己 exe 的依赖，或在 exe 里用 <code>Assembly.LoadFrom</code> 自己加载。</li>
    <li><b>为什么我的图片没显示？</b>图片只能放插件包里用相对路径引用；<code>http(s)://</code> 外链图片会被拒绝。</li>
    <li><b>为什么动作输出是乱码？</b>exe/脚本请按 UTF-8 输出；PowerShell 注意设置 <code>OutputEncoding</code>。</li>
    <li><b>版本号怎么填？</b>每次更新版本号要更大（如 1.0.0 → 1.0.1）；同版本号不能重复提交。</li>
    <li><b>下载后打不开页面 / 提示 WebView2？</b>插件页依赖系统里的 Microsoft Edge WebView2 运行时，Win10/11 通常自带，缺失时页面会给出下载按钮。</li>
  </ul>
  <p class="kv-note">遇到问题可以在门户 <a href="index.php">概览</a> 里看审核备注，或到 iMag 的仓库提 issue。</p>
</div>
<?php dev_footer(); ?>
