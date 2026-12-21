using System;
using System.Collections.Generic;

namespace iMag.Services;

/// <summary>
/// 工具箱里一个工具的静态描述。PageType 为该工具点开后进入的页面（必须是 Page 子类）。
/// Glyph 为 Segoe MDL2 Assets 字形的转义字符串（如 "\uE8A9"）。
/// </summary>
public sealed class ToolDef
{
    public string Id { get; }
    public string Title { get; }
    public string Glyph { get; }
    public string Description { get; }
    public Type PageType { get; }

    /// <summary>是否出现在「工具箱」列表里。false 表示只能从多任务 / 边栏入口打开。</summary>
    public bool ShowInToolbox { get; }

    /// <summary>仅开发者可用：未登录 / 令牌失效 / 后台未授权时不出现在工具箱。</summary>
    public bool DeveloperOnly { get; }

    /// <summary>第三方插件注册的工具：插件 id（内置工具为 null）。</summary>
    public string? PluginId { get; }

    public ToolDef(string id, string title, string glyph, string description, Type pageType,
        bool showInToolbox = true, bool developerOnly = false, string? pluginId = null)
    {
        Id = id;
        Title = title;
        Glyph = glyph;
        Description = description;
        PageType = pageType;
        ShowInToolbox = showInToolbox;
        DeveloperOnly = developerOnly;
        PluginId = pluginId;
    }
}

/// <summary>
/// 工具箱注册表：内置工具写死在 <see cref="BuiltIn"/>，第三方插件注册的小工具由
/// <see cref="RefreshPluginTools"/> 从 PluginManager 合并进来（点开统一进 PluginToolPage）。
/// </summary>
public static class ToolRegistry
{
    private static readonly List<ToolDef> BuiltIn = new()
    {
        new ToolDef(
            id: "syslog",
            title: "实时设备日志",
            glyph: "\uE8A9",                                   // Document
            description: "实时查看设备系统日志（idevicesyslog），带时间戳，支持查找 / 暂停 / 复制 / 清屏",
            pageType: typeof(iMag.Pages.SyslogToolPage)),
        new ToolDef(
            id: "battery",
            title: "设备电池信息",
            glyph: "\uE83F",                                   // Battery
            description: "读取 AppleSmartBattery / AppleARMPMUCharger 诊断信息：设计容量、满充容量、电流、电压、温度、循环次数等，支持自动刷新",
            pageType: typeof(iMag.Pages.BatteryInfoToolPage)),
        new ToolDef(
            id: "jailbreak-plugins",
            title: "越狱插件管理",
            glyph: "\uE7B8",                                   // Package
            description: "查看设备上已安装的越狱插件（dpkg 包），批量卸载，把本机 deb 上传到指定目录并自动安装，还可查看、导出安装记录与缓存的 deb。需要设备已越狱；安装与卸载还需要 OpenSSH",
            pageType: typeof(iMag.Pages.JailbreakPluginPage)),
        new ToolDef(
            id: "screen-mirror",
            title: "实时屏幕",
            glyph: "\uE7F4",                                   // TVMonitor
            description: "把连接设备的画面实时投到电脑上，可暂停与保存画面。第一次点会先下载一个约 3 MB 的独立程序；默认走截图服务，需要设备挂载与系统版本一致的开发者镜像，通常 6 到 12 fps。设备越狱后装 VNC 插件可升到 20 到 30 fps，并能用鼠标与键盘反向操作",
            pageType: typeof(iMag.Pages.MirrorLaunchPage)),
        new ToolDef(
            id: "driver-repair",
            title: "驱动修复",
            glyph: "\uE90F",                                   // Repair
            description: "检查连接设备所需的 Apple 组件（应用程序支持、设备支持、设备服务）是否完整，缺失时一键下载安装",
            pageType: typeof(iMag.Pages.DriverRepairToolPage)),
        new ToolDef(
            id: "recovery",
            title: "进入恢复模式",
            glyph: "\uE777",                                   // UpdateRestore
            description: "把设备重启到恢复模式（不清数据），之后可以重刷固件，或在恢复模式页退出",
            pageType: typeof(iMag.Pages.EnterRecoveryToolPage)),
        new ToolDef(
            id: "native-os-check",
            title: "原生系统检测",
            glyph: "\uE8FB",                                   // Accept
            description: "正常模式读取 iOS 版本，再让设备重启进入恢复模式读取本地 iBoot，校验两者是否对应；匹配可能是原生，不匹配则为非原生，直接进入 DFU 可能是不完美降级",
            pageType: typeof(iMag.Pages.NativeOsCheckPage)),
        new ToolDef(
            id: "firmware",
            title: "固件下载",
            glyph: "\uE896",                                   // Download
            description: "按设备类型与型号浏览所有 IPSW 固件（含 beta / 签名状态），一键下载",
            pageType: typeof(iMag.Pages.FirmwareBrowserPage)),
        new ToolDef(
            id: "ipa-sign",
            title: "IPA 签名",
            glyph: "\uE70F",                                   // Edit（签名 = 落笔）
            description: "用证书或 Apple ID 免费证书给 IPA 重签名，签完自动进下载，可直接安装",
            pageType: typeof(iMag.Pages.IpaSignPage),
            developerOnly: true),
        new ToolDef(
            id: "cloud-check",
            title: "云验机",
            glyph: "\uE753",                                   // Cloud
            description: "上传设备信息、验机报告与最多 8 张图片，生成 6 位查看码；也可输入查看码查看他人的验机数据",
            pageType: typeof(iMag.Pages.CloudCheckPage)),
        // 专业验机：按次向上游付费查询激活锁，只对开发者开放（服务端同样校验 can_developer）
        new ToolDef(
            id: "pro-inspection",
            title: "专业验机",
            glyph: "\uE73E",                                   // CheckMark
            description: "批量查询激活锁（FMI）状态：序列号与 IMEI 可混填，48 小时内同一标识直接复用结果",
            pageType: typeof(iMag.Pages.ProInspectionPage),
            developerOnly: true),
        // 下载任务列表不在工具箱展示，只能从边栏「下载」入口 / 多任务里打开
        new ToolDef(
            id: "download",
            title: "下载任务",
            glyph: "\uE896",                                   // Download
            description: "查看所有 IPSW 下载任务的实时进度与速度，支持暂停 / 继续 / 停止 / 清空",
            pageType: typeof(iMag.Pages.DownloadManagerPage),
            showInToolbox: false),
        new ToolDef(
            id: "pwndfu",
            title: "PwnDFU",
            glyph: "\uE7BA",                                   // Warning / 漏洞利用
            description: "把设备从 DFU 送进 pwned DFU（漏洞利用后的状态）。支持 A4 与 A6、A6X 机型",
            pageType: typeof(iMag.Pages.PwnDfuToolPage)),
        new ToolDef(
            id: "ssh-ramdisk",
            title: "SSH ramdisk",
            glyph: "\uEDA2",                                   // HardDrive
            description: "用漏洞引导一个只存在于内存里的系统，通过 SSH 直接读写设备的文件系统，不改动设备上的数据，拔线重启即恢复。支持 iPhone 3GS / 4、iPod touch 4、iPad 1、iPhone 5 / 5c、iPad 4",
            pageType: typeof(iMag.Pages.RamdiskToolPage)),
        new ToolDef(
            id: "shsh-request",
            title: "获取 SHSH",
            glyph: "\uE896",                                   // Download
            description: "为 32 位老设备和 A7~A11 的 64 位设备获取 SHSH：32 位 Cydia 优先并自动补全；64 位只保存爱思原始 SHSH（不修补，只保留含 generator 的记录），A12 及以上不开放；正常模式、恢复模式、DFU 下连接受支持设备时自动带入 ECID，也可手动输入",
            pageType: typeof(iMag.Pages.ShshRequestToolPage)),
        new ToolDef(
            id: "baseband-switch",
            title: "屏蔽 / 还原基带",
            glyph: "\uE90F",                                   // Repair
            description: "把基带固件目录在 Baseband 与 Baseband2 之间改名。需要设备已建立 SSH 连接（SSH ramdisk 或越狱 OpenSSH）",
            pageType: typeof(iMag.Pages.BasebandToolPage)),
        new ToolDef(
            id: "lock-version",
            title: "读屏锁版本",
            glyph: "\uE72E",                                   // Lock
            description: "读取屏幕锁设备的系统版本与构建号。需要设备已建立 SSH 连接（SSH ramdisk 或越狱 OpenSSH）",
            pageType: typeof(iMag.Pages.LockVersionToolPage)),
        // 更多工具在此追加，例如：
        // new ToolDef("reboot", "重启设备", "\uE777", "...", typeof(iMag.Pages.RebootToolPage)),
    };

    private static IReadOnlyList<ToolDef> _all = BuildAll();

    /// <summary>内置工具 + 已安装插件注册的工具。</summary>
    public static IReadOnlyList<ToolDef> All => _all;

    private static IReadOnlyList<ToolDef> BuildAll()
    {
        var list = new List<ToolDef>(BuiltIn);
        try
        {
            foreach (var t in PluginManager.GetPluginTools())
            {
                list.Add(new ToolDef(
                    id: "plugin:" + t.PluginId,
                    title: string.IsNullOrWhiteSpace(t.Title) ? t.PluginName : t.Title,
                    glyph: string.IsNullOrWhiteSpace(t.Glyph) ? "\uE8A9" : t.Glyph,
                    description: t.Description,
                    pageType: typeof(iMag.Pages.PluginToolPage),
                    showInToolbox: t.ShowInToolbox,
                    developerOnly: false,
                    pluginId: t.PluginId));
            }
        }
        catch (Exception ex)
        {
            DiagTracer.Trace("Tool", "加载插件工具失败: " + ex.Message);
        }
        return list;
    }

    /// <summary>插件安装 / 卸载 / 更新后刷新工具列表（工具箱页每次进入时调用一次即可）。</summary>
    public static void RefreshPluginTools()
    {
        try { _all = BuildAll(); } catch { }
    }
}
