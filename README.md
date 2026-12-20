# iMag

iMag 是一款面向 Windows 的 iOS 设备管理与越狱工具箱，使用 WinUI 3 与 .NET 8 构建。它可以查看和管理连接的 iPhone、iPad 与 iPod touch，并提供固件下载、刷机以及面向 32 位老设备的越狱与维护工具。

## 功能概览

- **设备信息与验机**：查看机型、系统版本、序列号、ECID、电池健康、存储容量与基带信息；支持生成身份快照并与历史记录比对。
  设备信息页会先显示设备列表已给出的基础信息，再异步补齐电池、存储和诊断数据；
  超过 60 秒仍未完成的字段显示「数据无法读取」或「未知」。
  没有设备时，“连接设备以继续”直接作为设备信息页的空状态展示，不再覆盖整个窗口；
  USB 设备变更会立即触发插拔检测，拔线后快速回到该空状态；恢复 / DFU 模式拔线时会先确认
  USB 上是否还有 Apple 设备，直接跳过 irecovery 的反复等待。恢复类精简模式保留工具箱 / 多任务入口；
  恢复 / DFU 状态还有 150ms 的 USB 看门狗直接检查物理设备；Pwn / Ramdisk 等会主动让设备重枚举的操作
  会临时占用操作锁，沿用原来的 3 次 irecovery 容错。
- **固件与刷机**：浏览和下载 IPSW 固件，通过 idevicerestore 完成刷机与恢复。
- **应用与工具**：应用管理、IPA 签名、实时屏幕、系统日志等。
- **恢复 / DFU 识别**：内置 libirecovery 的 CPID + BDID 全量板型表，覆盖全部 iPhone / iPad / iPod；
  DFU 页显示设备型号、产品类型、ECID 和对应机型的退出按键步骤；恢复页显示设备型号、
  产品类型、序列号、ECID、iBoot 版本，并可直接退出恢复或去刷机。
- **老设备工具箱**（iPhone 5c 及更早、iPad 4 及更早（含 iPad mini）、iPod touch 5 及更早）：
  - SSH ramdisk、挂载与文件管理、越狱插件管理
  - PwnDFU（A4 limera1n、A6 / A6X checkm8）
  - 屏蔽 / 还原基带、读屏锁版本
  - 获取 SHSH：32 位老设备使用 Cydia 优先 + i4tools 兜底并本地补全；64 位仅支持 A7~A11
    （最高 iPhone 8 / iPhone X 这一代），只保存爱思原始 SHSH，不修补，只保留含 generator 的记录；
    A12 及以上不开放。
    连接受支持设备时直接使用当前设备，连接其它设备或未连接时也可手动输入 ECID。
    手动选择时先选 iPhone / iPad / iPod touch，再按标识符选择型号；选完型号后判断走 32 位还是 64 位。
    下载位置由用户选择。iPhone1,1 / iPod1,1 没有 SHSH 验证机制，
    iPhone1,2 / iPod2,1 无需 SHSH 即可刷机，也不在支持范围
- **插件**：在「设置 → 插件」中查看已安装插件的来源、作者、版本，并可卸载。

## 构建

- Visual Studio 2022 或 2026（安装「Windows 应用开发」工作负载）
- .NET 8、Windows App SDK 1.5
- 平台选择 **x64**，打包为 MSIX
- 不要启用 IL 裁剪（会导致 `XamlParseException 0x802B000A`）
- 安装驱动、越狱工具等功能需要管理员权限

### 说明

- `native/AppleADI/` 为 Apple 专有运行时组件，未随仓库分发；不需要相关功能时，按 `iMag.csproj` 保留空目录即可编译其余模块。
- xHCI 内核驱动源码单独维护在 [Magpie0817/imagxhci](https://github.com/Magpie0817/imagxhci)，运行所需的二进制包已内置在 `Tools/imagxhci/`。
- 「获取 SHSH」使用 Cydia 与 i4tools；iOS 4 的补票使用 iFaith 1.5.9 的 BuildManifest 模板，
  不调用 Apple TSS。

## 服务端

云验机、固件密钥、组件下载等云端功能需要一个兼容的服务端，地址可自行配置：

- **应用内**：「设置 → 关于」连点版本号 7 次打开「开发人员选项」→ 修改「服务器地址」（留空表示完全离线）。
- **代码内**：修改 `Services/AppSettings.cs` 中的默认地址。
- **自行部署**：`Server/` 附带一份 PHP + MySQL 的服务端示例，可用 `docker compose` 一键启动，详见 [`Server/README.md`](Server/README.md)。

## 许可证

本项目以 [GPL-3.0](LICENSE) 发布。

随应用分发或依赖的第三方组件遵循各自许可证，主要包括：libimobiledevice / libplist / libusbmuxd / libirecovery（LGPL-2.1）、OpenSSL（Apache-2.0）、.NET 与 Windows App SDK（MIT）、ipatool（MIT）、unicorn（GPL-2.0）以及其他开源命令行工具。

## 免责声明

本项目仅供学习研究及自有设备维护使用。刷机、越狱与修改系统分区存在风险，操作前请备份数据；请遵守当地法律法规，勿用于未经授权的设备。
