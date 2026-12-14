# iMag

iMag 是一款面向 Windows 的 iOS 设备管理与越狱工具箱，使用 WinUI 3 与 .NET 8 构建。它可以查看和管理连接的 iPhone、iPad 与 iPod touch，并提供固件下载、刷机以及面向 32 位老设备的越狱与维护工具。

## 功能概览

- **设备信息与验机**：查看机型、系统版本、序列号、ECID、电池健康、存储容量与基带信息；支持生成身份快照并与历史记录比对。
- **固件与刷机**：浏览和下载 IPSW 固件，通过 idevicerestore 完成刷机与恢复。
- **应用与工具**：应用管理、IPA 签名、实时屏幕、系统日志等。
- **老设备工具箱**（iPhone 5c 及更早、iPad 4 及更早（含 iPad mini）、iPod touch 5 及更早）：
  - SSH ramdisk、挂载与文件管理、越狱插件管理
  - PwnDFU（A4 limera1n、A6 / A6X checkm8）
  - 屏蔽 / 还原基带、读屏锁版本、修补 SHSH
- **插件**：在「设置 → 插件」中查看已安装插件的来源、作者、版本，并可卸载。

## 构建

- Visual Studio 2022（安装「Windows 应用开发」工作负载）
- .NET 8、Windows App SDK 1.5
- 平台选择 **x64**，打包为 MSIX
- 不要启用 IL 裁剪（会导致 `XamlParseException 0x802B000A`）
- 安装驱动、越狱工具等功能需要管理员权限

### 说明

- `native/AppleADI/` 为 Apple 专有运行时组件，未随仓库分发；不需要相关功能时，按 `iMag.csproj` 保留空目录即可编译其余模块。
- xHCI 内核驱动源码单独维护在 [Magpie0817/imagxhci](https://github.com/Magpie0817/imagxhci)，运行所需的二进制包已内置在 `Tools/imagxhci/`。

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
