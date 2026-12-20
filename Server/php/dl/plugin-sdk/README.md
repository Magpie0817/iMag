# iMag 插件开发指南（模板）

第三方插件 = 一个 zip 包：根目录放 `plugin.json`，页面用 **HTML / CSS / JS** 写，需要原生能力时由宿主按清单启动插件自带的 `exe / ps1 / bat`（`dll` 只能作为自己 exe 的依赖，宿主不会把它加载进主程序）。

> 规则红线：插件不能动态注入或篡改 iMag 主程序；页面只能通过宿主注入的 `window.imag` 拿数据、跑动作。

## 1. 最小目录结构

```
plugin.json           清单（必需）
index.html            工具页面（page.entry 指向的文件）
actions/hello.ps1     可选：动作脚本 / exe
assets/               可选：图片、样式等
sdk/                  本地预览用（宿主会自动注入标准控件套件，打包时可不带）
```

打包：把 `plugin.json`、`index.html` 等直接选中压缩成 zip（根目录就是这些文件；也可以多套一层总目录）。单包 ≤ 20MB。

## 2. plugin.json（schema 2）

| 字段 | 说明 |
|---|---|
| `schema` | 固定 `2` |
| `id` | 反向域名风格，3–64 位小写字母/数字/`._-`，如 `com.example.hello`；**全平台唯一且不可改**；`imagxhci` 为保留 id |
| `name` / `version` / `author` | 名称（≤64 字符）、版本（如 `1.0.0`）、作者 `{name, contact}` |
| `description` / `category` | 简介（≤300 字符）、分类（如 tool/device/backup/other） |
| `minAppVersion` | 可选，最低 iMag 版本，低于它安装会被拒绝 |
| `permissions` | 权限声明（告知用户+审核参考）：`device.read`、`exec`、`elevate`、`network`、`filesystem` |
| `tool` | 注册到工具箱的入口：`{title, glyph, description, showInToolbox}`；`glyph` 是 Segoe MDL2 的 4 位十六进制码（如 `E8A9`）或单个字符 |
| `page` | `{type:"html", entry:"index.html"}`，目前只支持 html |
| `actions` | 宿主可执行的动作数组，见第 5 节 |
| `files` | 可选：`[{path, size, sha256}]`，写了就逐文件校验，建议发布时用工具生成 |

## 3. 页面（HTML / CSS / JS）

- 宿主在 `https://plugin.imag.local/` 虚拟域名下加载 `page.entry`，只能用**相对路径**引用包内资源；**外部链接跳转会取消**，也不能 `window.open`。
- **标准控件套件**由宿主自动注入（`imag-plugin.css` + `window.imag`），不用手动引用；本地浏览器预览时把 `sdk/` 目录带上并用 `<link>/<script>` 引用。
- 图片等只能用包内相对路径（`imag.ui.image` 会拒绝 `http(s)://`）。

### 可用的类名（节选）

`imag-page`、`imag-page is-narrow`、`imag-title`、`imag-subtitle`、`imag-section`、
`imag-card`、`imag-card is-flat`、`imag-actions`、
`imag-btn`、`imag-btn is-primary|is-danger|is-ghost|is-small`、
`imag-field`、`imag-label`、`imag-input`、`imag-select`、`imag-textarea`、`imag-row`、
`imag-info`（`<dl class="imag-info"><div><dt>键</dt><dd>值</dd></div></dl>`）、
`imag-badge is-ok|is-warn|is-err|is-info`、`imag-banner is-info|is-ok|is-warn|is-err`、
`imag-log`、`imag-progress`、`imag-spinner`、`imag-img`、`imag-empty`、`imag-divider`、`imag-muted`、`imag-small`、`imag-mono`

### `imag.ui` 助手（生成上面的标准 DOM）

```js
imag.ui.button(target, { label:'开始', kind:'primary', small:true, onClick: fn })
imag.ui.card(target, '标题')                     // 返回卡片元素，可继续 append
imag.ui.info(target, { '设备型号':'iPhone 5s', 'iOS':'12.5.7' })   // 也支持 [[k,v],...]
imag.ui.image(target, 'assets/shot.png', { alt:'截图', width: 320 })
imag.ui.banner(target, '提示文字', 'info')        // info | ok | warn | err
imag.ui.badge(target, '已连接', 'ok')
var log = imag.ui.log(target, { title:'输出' }); log.append('一行'); log.clear();
var p = imag.ui.progress(target); p.set(60); p.busy();
imag.ui.spinner(target); imag.ui.empty(target, '暂无内容');
imag.ui.field(target, '名称', imag.ui.input({ placeholder:'…' }))
imag.ui.toast('已保存')
```

## 4. `window.imag` 桥接 API（宿主只提供这些合法能力）

```js
const ctx = await imag.getContext();
// { app:{version}, plugin:{id,name,version,dir,dataDir},
//   device: { udid,name,productType,model,iosVersion,serial,batteryPercent,connection,isWireless } | null }

imag.onDeviceChange(device => { /* 插拔 / 切换 / 刷新时推送，无设备为 null */ });

const res = await imag.run('actionId', args);
// args：数组按位置追加到动作参数；对象展开为 --key=value
// res: { code, stdout, stderr, timedOut, error }
```

没有 `chrome.webview`（本地浏览器预览）时 `getContext/run` 会 reject，`imag.ui` 仍可使用。

## 5. 动作（actions）

```json
{ "id": "ping", "label": "执行", "run": "actions/hello.ps1",
  "args": ["--json"], "elevated": false, "timeoutSec": 30 }
```

- `run` 必须是插件目录内的相对路径，支持 `.exe`、`.ps1`（宿主用 `powershell -NoProfile -ExecutionPolicy Bypass -File`）、`.bat/.cmd`；
- 工作目录 = 插件目录；环境变量注入：`IMAG_PLUGIN_ID`、`IMAG_PLUGIN_DIR`、`IMAG_PLUGIN_VERSION`、`IMAG_DATA_DIR`（可写数据目录）、`IMAG_APP_VERSION`、`IMAG_DEVICE_JSON`（当前设备 JSON 或 `null`）；
- 输出按 **UTF-8** 读回（`[Console]::OutputEncoding = UTF8` 或 C# 设置控制台输出编码），单次最多显示 512KB；
- `elevated: true` 会弹 UAC；提权进程无法重定向输出，且不注入上面的环境变量；
- 超时默认 120 秒，超时/取消会杀掉整棵进程树；`timeoutSec` 可在清单里覆盖（最大 3600）。

## 6. 本地调试

1. 把模板文件夹打包成 zip（根目录放 `plugin.json` 和 `index.html`）；
2. iMag → 设置 → 插件 → 「安装本地插件…」选择 zip；安装成功后工具箱会出现「Hello 设备」；
3. 修改后重新打包再安装即可覆盖升级；可点「卸载」重来；
4. 纯预览界面：直接用浏览器打开 `index.html`（sdk 已在同目录），但读设备 / 跑动作需要在 iMag 内。

## 7. 发布到插件平台

1. 打开服务器后台的开发者入口（`/dev/`），用 **iMag 账号**登录或注册；注册成为开发者后账号会带上「社区开发者」头衔；
2. 在开发者后台上传 zip、填写版本/简介/更新说明，并粘贴 `plugin.json` 内容；提交后进入审核；
3. 平台管理员在后台审核通过后即上架；客户端会在启动 / 打开插件页时通过插件索引检查更新。

审核要求：不篡改主程序、不捆绑无关程序、动作与实际功能一致、权限声明完整、页面与说明真实。
