using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Text.Json;
using Windows.Storage;

namespace iMag.Services;

public enum AppTheme { Light, Dark }

/// <summary>
/// 全局设置（主题 / 背景透明度 / 减弱视觉效果），持久化到 LocalSettings。
/// 属性变更通过 INotifyPropertyChanged 通知，供 MainWindow 实时应用。
/// </summary>
public sealed class AppSettings : INotifyPropertyChanged
{
    private static readonly AppSettings _instance = new();
    public static AppSettings Instance => _instance;

    // 透明度的含义：0 = 完全不透明，数值越大越通透（最大 90）
    private readonly ApplicationDataContainer? _container;

    private AppTheme _theme = AppTheme.Light;
    // 默认半透（50/90）。之前默认 0 导致启动即完全不透明，被用户报为「应用没有透明度」的 bug；
    // 已保存过设置的用户（LocalSettings 里有值）不会被这里覆盖，只有首次安装才用此默认。
    private int _transparency = 50;
    private bool _reduceEffects = false;
    private bool _developerMode = false;  // 开发人员模式：开启后边栏显示尚未完成的功能（如「刷机」），普通用户默认隐藏
    private bool _developerOptionsUnlocked = false; // 开发者选项入口解锁（设置页连点版本号 7 次）
    private bool _privacyAccepted = false;          // 首次启动是否已同意隐私政策
    private bool _startupGuideDone = false;         // 新手引导是否已看过（走完或跳过）
    private bool _passportPromptDone = false;       // 首次的 Passport 登录引导是否已处理（登录 / 注册 / 跳过）
    private bool _trayMuted = false;                // 托盘静音：连接新设备时不推送通知
    private string _policyConsentVersion = "";      // 已确认的政策版本（用户协议 + 隐私政策，取较新者）
    private string _whatsNewSeenVersion = "";       // 已经看过「本版本新功能」的版本标记（只给开发者账号看）
    private bool _closeToTray = true;               // 关闭窗口时收回到系统托盘（而不是退出）
    private string _trayIconTheme = "Auto";         // 托盘图标明暗：Auto（跟随应用主题）/ Light / Dark
    // 「设备连接通知」：默认开启。用户可以在 设置 → 托盘 里单独关掉或静音。
    private bool _deviceNotifyEnabled = true;

    // 通知开关的一次性迁移标记：老版本把它持久化成 false，改默认值对老配置不起作用。
    // 换掉这个键名 = 让所有用户重新迁移一次（只在默认值再次变更时才有必要）。
    private const string NotifyMigratedKey = "NotifyDefaultsApplied";

    // 固件下载：保存目录（空 = 自动：有 D 盘用 D，否则 C）+ 是否合并 BetaHub 的 beta 固件
    private string _firmwareDir = "";
    private bool _firmwareIncludeBetaHub = true;

    // IPA 签名：签名输出的保存目录（空 = 用户下载目录下的 iMag签名）
    private string _signedIpaFolder = "";

    // 个性化 → 边栏：顶部图标的排列顺序（NavigationViewItem 的 Tag 逗号分隔）
    private string _sidebarOrder = "";

    // 开发人员选项：以下信息现阶段无法获取，默认隐藏（false）。
    // 每一项单独控制其是否在「设备信息页 / 设备详情页 / 验机页」显示。
    private bool _showBatteryVoltage = false;
    private bool _showChargingPower = false;
    private bool _showNandInfo = false;
    private bool _showMotherboardSerial = false;
    private bool _showRearCameraSerial = false;
    private bool _showFrontCameraSerial = false;
    private bool _showDisplaySerial = false;
    private bool _showTouchIdSerial = false;

    // 隐私：关键信息掩码（序列号 / IMEI / 地址）
    private bool _hideSensitiveInfo = false;        // 验机报告里手动隐藏中间段
    private bool _hideOnScreenshot = false;         // 检测到截图动作时自动隐藏
    private bool _myDevicesCollapsed = false;       // 账号主页「我的设备」栏是否收起
    private bool _cloudCheckCollapsed = false;      // 账号主页「云验机」栏是否收起

    // 远程服务：服务器地址（留空 = 完全离线）、开关与「跳过版本」
    private string _apiBaseUrl = "http://154.12.39.49:8090";
    private bool _autoCheckUpdate = true;
    private bool _autoSyncDeviceConfig = true;
    private bool _allowUnsignedPlugins = false;     // 允许安装/运行未签名插件（设置 → 隐私 开启）
    private string _skipUpdateVersion = "";
    private bool _autoUploadInspection = true;

    // 设备连接后自动做什么（设置 → 设备连接）
    private bool _checkFmiOnConnect = true;         // 连接时检查激活锁（走服务器代查，按次计费）
    private bool _bbverGuard = true;                // 越狱设备停用 bbver 插件（保护项，只有开发者能关）

    // 越狱插件：本机 deb 上传到设备后的暂存目录（媒体区，没有根域也能写）
    private string _debImportDir = "/var/mobile/Media/iMag/debs";

    // 界面语言：auto = 跟随系统；zh-CN / en-US 强制指定
    private string _language = "auto";

    // 是否已问过「系统语言不是中文时要不要切换」（每台设备只问一次）
    private bool _languagePromptSeen;

    // 已读公告 id（逗号分隔）：启动时拉到的公告只弹未读的
    private string _announcementSeen = "";

    // 上次上报的语言组合（sysLang|uiLang|appVersion）：变了才再报，避免每次启动都打一条
    private string _lastLangReport = "";

    // 仅调试：允许把 Apple ID 密码发往 http（非 HTTPS）的服务器。
    // 默认关闭 —— 打开等于同意密码在链路上明文可见，只在内网 / 直连 IP 试跑时用。
    private bool _allowInsecureSign = false;

    // 账户：当前显示名（未登录时显示占位名 iMarth账户）。登录功能尚未开放，仅作预留。
    private string _userName = "iMarth账户";

    public AppTheme Theme
    {
        get => _theme;
        set { if (_theme != value) { _theme = value; Save(nameof(Theme), (int)value); OnChanged(nameof(Theme)); } }
    }

    public int Transparency
    {
        get => _transparency;
        set
        {
            value = Math.Clamp(value, 0, 90);
            if (_transparency != value) { _transparency = value; Save(nameof(Transparency), value); OnChanged(nameof(Transparency)); }
        }
    }

    public bool ReduceEffects
    {
        get => _reduceEffects;
        set { if (_reduceEffects != value) { _reduceEffects = value; Save(nameof(ReduceEffects), value); OnChanged(nameof(ReduceEffects)); } }
    }

    /// <summary>开发人员模式：开启后显示尚未完成的功能（刷机 / 应用市场 / 托盘通知等）。
    /// 打开方式：关于页连点版本号 7 次，或登录且后台已授权（users.can_developer=1）时自动开启；
    /// 规则实现见 Helpers/DeveloperAccess。</summary>
    public bool DeveloperMode
    {
        get => _developerMode;
        set { if (_developerMode != value) { _developerMode = value; Save(nameof(DeveloperMode), value); OnChanged(nameof(DeveloperMode)); } }
    }

    /// <summary>「开发人员选项」入口是否已解锁：在设置页连点版本号 7 次后置为 true。
    /// 解锁后设置列表才显示该入口（经典 Android 式隐藏）。</summary>
    public bool DeveloperOptionsUnlocked
    {
        get => _developerOptionsUnlocked;
        set { if (_developerOptionsUnlocked != value) { _developerOptionsUnlocked = value; Save(nameof(DeveloperOptionsUnlocked), value); OnChanged(nameof(DeveloperOptionsUnlocked)); } }
    }

    /// <summary>首次启动是否已同意隐私政策（同意后不再弹出）。</summary>
    public bool PrivacyAccepted
    {
        get => _privacyAccepted;
        set { if (_privacyAccepted != value) { _privacyAccepted = value; Save(nameof(PrivacyAccepted), value); OnChanged(nameof(PrivacyAccepted)); } }
    }

    /// <summary>
    /// 新手引导是否已看过。false 时首次启动会（在同意隐私政策之后）播放引导；
    /// 开发人员选项里的「重来一次」会把它重新置 false。
    /// </summary>
    public bool StartupGuideDone
    {
        get => _startupGuideDone;
        set { if (_startupGuideDone != value) { _startupGuideDone = value; Save(nameof(StartupGuideDone), value); OnChanged(nameof(StartupGuideDone)); } }
    }

    /// <summary>
    /// 首次的 iMag Passport 登录引导是否已处理过（登录 / 注册 / 跳过都算）。
    /// 置 true 之后启动时不再出现这一步 —— 用户仍可从右上角账户入口自行登录。
    /// </summary>
    public bool PassportPromptDone
    {
        get => _passportPromptDone;
        set { if (_passportPromptDone != value) { _passportPromptDone = value; Save(nameof(PassportPromptDone), value); OnChanged(nameof(PassportPromptDone)); } }
    }

    /// <summary>
    /// 把「新手引导 / Passport 引导」两个键显式写进设置（值不变）。
    /// 用途：刚同意隐私政策时立刻落盘一次 —— 否则这时设置里还只有 PrivacyAccepted、
    /// 没有 StartupGuideDone 键，下次启动会被「老用户迁移」误判成升级用户而跳过引导。
    /// </summary>
    public void SeedOnboardingFlags()
    {
        Save(nameof(StartupGuideDone), _startupGuideDone);
        Save(nameof(PassportPromptDone), _passportPromptDone);
    }

    /// <summary>托盘静音：开启后新设备连接不推送系统通知。</summary>
    public bool TrayMuted
    {
        get => _trayMuted;
        set { if (_trayMuted != value) { _trayMuted = value; Save(nameof(TrayMuted), value); OnChanged(nameof(TrayMuted)); } }
    }

    /// <summary>
    /// 已经确认过的《用户协议》/《隐私政策》版本（如 2026-11-08）。
    /// 政策版本更新后，启动时会整页要求重新确认；未确认前 <see cref="PolicyConsent.Blocking"/> 为 true。
    /// </summary>
    public string PolicyConsentVersion
    {
        get => _policyConsentVersion;
        set
        {
            var v = value ?? "";
            if (_policyConsentVersion == v) return;
            _policyConsentVersion = v;
            Save(nameof(PolicyConsentVersion), v);
            OnChanged(nameof(PolicyConsentVersion));
        }
    }

    /// <summary>「本版本新功能」页已经看过的版本标记（只对已登录且后台授权的开发者账号显示）。</summary>
    public string WhatsNewSeenVersion
    {
        get => _whatsNewSeenVersion;
        set
        {
            var v = value ?? "";
            if (_whatsNewSeenVersion == v) return;
            _whatsNewSeenVersion = v;
            Save(nameof(WhatsNewSeenVersion), v);
            OnChanged(nameof(WhatsNewSeenVersion));
        }
    }

    /// <summary>关闭窗口时是否收回到系统托盘（false = 直接退出程序）。</summary>
    public bool CloseToTray
    {
        get => _closeToTray;
        set { if (_closeToTray != value) { _closeToTray = value; Save(nameof(CloseToTray), value); OnChanged(nameof(CloseToTray)); } }
    }

    /// <summary>托盘图标明暗："Auto"=跟随应用主题（默认） / "Light"=始终深色图标 / "Dark"=始终浅色图标。</summary>
    public string TrayIconTheme
    {
        get => _trayIconTheme;
        set
        {
            var v = string.IsNullOrWhiteSpace(value) ? "Auto" : value;
            if (_trayIconTheme != v) { _trayIconTheme = v; Save(nameof(TrayIconTheme), v); OnChanged(nameof(TrayIconTheme)); }
        }
    }

    /// <summary>
    /// 是否推送「新设备连接」系统通知。默认开启；关掉后只在程序内提示。
    /// 系统层面关掉通知（设置 → 系统 → 通知）时仍会被 Windows 拦下，托盘页会显示当前权限状态。
    /// </summary>
    public bool DeviceNotifyEnabled
    {
        get => _deviceNotifyEnabled;
        set { if (_deviceNotifyEnabled != value) { _deviceNotifyEnabled = value; Save(nameof(DeviceNotifyEnabled), value); OnChanged(nameof(DeviceNotifyEnabled)); } }
    }

    /// <summary>
    /// 是否在 ipsw.me 之外再合并 BetaHub 的 beta 固件。
    /// BetaHub 的 beta 更新更及时，ipsw.me 有时会滞后一两天。
    /// </summary>
    public bool FirmwareIncludeBetaHub
    {
        get => _firmwareIncludeBetaHub;
        set
        {
            if (_firmwareIncludeBetaHub != value)
            {
                _firmwareIncludeBetaHub = value;
                Save(nameof(FirmwareIncludeBetaHub), value);
                OnChanged(nameof(FirmwareIncludeBetaHub));
            }
        }
    }

    /// <summary>固件保存目录。留空 = 自动（有 D 盘用 D://iMag//Firmware，否则 C://iMag//Firmware）。</summary>
    public string FirmwareDir
    {
        get => _firmwareDir;
        set
        {
            var v = value ?? "";
            if (_firmwareDir != v) { _firmwareDir = v; Save(nameof(FirmwareDir), v); OnChanged(nameof(FirmwareDir)); }
        }
    }

    /// <summary>
    /// 已签名 IPA 的保存目录。留空 = 用户「下载」目录下的 iMag签名。
    /// </summary>
    public string SignedIpaFolder
    {
        get => _signedIpaFolder;
        set
        {
            var v = value ?? "";
            if (_signedIpaFolder != v) { _signedIpaFolder = v; Save(nameof(SignedIpaFolder), v); OnChanged(nameof(SignedIpaFolder)); }
        }
    }

    /// <summary>实际可用的签名输出目录（不存在就建一个）。</summary>
    public string EffectiveSignedIpaFolder
    {
        get
        {
            var dir = string.IsNullOrWhiteSpace(_signedIpaFolder) ? DefaultSignedIpaDir : _signedIpaFolder;
            try { System.IO.Directory.CreateDirectory(dir); } catch { }
            return dir;
        }
    }

    public static string DefaultSignedIpaDir
    {
        get
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return System.IO.Path.Combine(home, "Downloads", "iMag签名");
        }
    }

    /// <summary>
    /// 边栏顶部图标的排列顺序（Tag 逗号分隔，如 "Devices,Apps,Flash,Toolbox,MultiTask"）。
    /// 空字符串 = 使用默认顺序（见 SidebarLayout.DefaultOrder）。
    /// </summary>
    public string SidebarOrder
    {
        get => _sidebarOrder;
        set
        {
            var v = value ?? "";
            if (_sidebarOrder != v) { _sidebarOrder = v; Save(nameof(SidebarOrder), v); OnChanged(nameof(SidebarOrder)); }
        }
    }

    /// <summary>托盘图标是否应该用「浅色（白色）字形」：深色主题 / 用户指定深色时。</summary>
    public bool TrayIconDark => _trayIconTheme switch
    {
        "Light" => false,   // 始终浅色主题 → 用深色图标
        "Dark" => true,     // 始终深色主题 → 用浅色图标
        _ => Theme == AppTheme.Dark
    };

    // ---- 开发人员选项：受控信息的单独显示开关（默认隐藏） ----

    public bool ShowBatteryVoltage
    {
        get => _showBatteryVoltage;
        set { if (_showBatteryVoltage != value) { _showBatteryVoltage = value; Save(nameof(ShowBatteryVoltage), value); OnChanged(nameof(ShowBatteryVoltage)); } }
    }

    public bool ShowChargingPower
    {
        get => _showChargingPower;
        set { if (_showChargingPower != value) { _showChargingPower = value; Save(nameof(ShowChargingPower), value); OnChanged(nameof(ShowChargingPower)); } }
    }

    public bool ShowNandInfo
    {
        get => _showNandInfo;
        set { if (_showNandInfo != value) { _showNandInfo = value; Save(nameof(ShowNandInfo), value); OnChanged(nameof(ShowNandInfo)); } }
    }

    public bool ShowMotherboardSerial
    {
        get => _showMotherboardSerial;
        set { if (_showMotherboardSerial != value) { _showMotherboardSerial = value; Save(nameof(ShowMotherboardSerial), value); OnChanged(nameof(ShowMotherboardSerial)); } }
    }

    public bool ShowRearCameraSerial
    {
        get => _showRearCameraSerial;
        set { if (_showRearCameraSerial != value) { _showRearCameraSerial = value; Save(nameof(ShowRearCameraSerial), value); OnChanged(nameof(ShowRearCameraSerial)); } }
    }

    public bool ShowFrontCameraSerial
    {
        get => _showFrontCameraSerial;
        set { if (_showFrontCameraSerial != value) { _showFrontCameraSerial = value; Save(nameof(ShowFrontCameraSerial), value); OnChanged(nameof(ShowFrontCameraSerial)); } }
    }

    public bool ShowDisplaySerial
    {
        get => _showDisplaySerial;
        set { if (_showDisplaySerial != value) { _showDisplaySerial = value; Save(nameof(ShowDisplaySerial), value); OnChanged(nameof(ShowDisplaySerial)); } }
    }

    public bool ShowTouchIdSerial
    {
        get => _showTouchIdSerial;
        set { if (_showTouchIdSerial != value) { _showTouchIdSerial = value; Save(nameof(ShowTouchIdSerial), value); OnChanged(nameof(ShowTouchIdSerial)); } }
    }

    // ---- 隐私：关键信息掩码 ----

    /// <summary>验机报告左下角的「隐藏关键信息」：打开后序列号 / IMEI / MAC 只显示头尾。</summary>
    public bool HideSensitiveInfo
    {
        get => _hideSensitiveInfo;
        set { if (_hideSensitiveInfo != value) { _hideSensitiveInfo = value; Save(nameof(HideSensitiveInfo), value); OnChanged(nameof(HideSensitiveInfo)); } }
    }

    /// <summary>检测到截图动作时，自动把屏幕上的关键信息临时换成掩码。</summary>
    public bool HideOnScreenshot
    {
        get => _hideOnScreenshot;
        set { if (_hideOnScreenshot != value) { _hideOnScreenshot = value; Save(nameof(HideOnScreenshot), value); OnChanged(nameof(HideOnScreenshot)); } }
    }

    /// <summary>账号主页「我的设备」栏收起状态（节省纵向空间）。</summary>
    public bool MyDevicesCollapsed
    {
        get => _myDevicesCollapsed;
        set { if (_myDevicesCollapsed != value) { _myDevicesCollapsed = value; Save(nameof(MyDevicesCollapsed), value); OnChanged(nameof(MyDevicesCollapsed)); } }
    }

    /// <summary>账号主页「云验机」栏收起状态。</summary>
    public bool CloudCheckCollapsed
    {
        get => _cloudCheckCollapsed;
        set { if (_cloudCheckCollapsed != value) { _cloudCheckCollapsed = value; Save(nameof(CloudCheckCollapsed), value); OnChanged(nameof(CloudCheckCollapsed)); } }
    }

    // ---- 远程服务（更新检测 / 设备配置下发）----

    /// <summary>服务器基础地址，如 https://update.example.com（末尾不要带斜杠）。留空则完全离线。</summary>
    public string ApiBaseUrl
    {
        get => _apiBaseUrl;
        set { if (_apiBaseUrl != value) { _apiBaseUrl = value; Save(nameof(ApiBaseUrl), value); OnChanged(nameof(ApiBaseUrl)); } }
    }

    /// <summary>
    /// 仅调试：允许把 Apple ID 密码发往 http（非 HTTPS）的服务器。
    /// 打开后密码在链路上是明文，只在直连 IP 试跑时开，正式使用必须关掉。
    /// </summary>
    public bool AllowInsecureSign
    {
        get => _allowInsecureSign;
        set { if (_allowInsecureSign != value) { _allowInsecureSign = value; Save(nameof(AllowInsecureSign), value); OnChanged(nameof(AllowInsecureSign)); } }
    }

    /// <summary>启动时自动检查更新（默认开）。</summary>
    public bool AutoCheckUpdate
    {
        get => _autoCheckUpdate;
        set { if (_autoCheckUpdate != value) { _autoCheckUpdate = value; Save(nameof(AutoCheckUpdate), value); OnChanged(nameof(AutoCheckUpdate)); } }
    }

    /// <summary>
    /// 允许安装 / 运行未签名（或签名校验未通过）的插件。默认关闭，只允许通过平台签名校验的插件；
    /// 本地 zip 调试插件也需要在 设置 → 隐私 打开本开关。
    /// </summary>
    public bool AllowUnsignedPlugins
    {
        get => _allowUnsignedPlugins;
        set { if (_allowUnsignedPlugins != value) { _allowUnsignedPlugins = value; Save(nameof(AllowUnsignedPlugins), value); OnChanged(nameof(AllowUnsignedPlugins)); } }
    }

    /// <summary>启动时自动联网拉取最新设备配置并合并到内置映射（默认开）。</summary>
    public bool AutoSyncDeviceConfig
    {
        get => _autoSyncDeviceConfig;
        set { if (_autoSyncDeviceConfig != value) { _autoSyncDeviceConfig = value; Save(nameof(AutoSyncDeviceConfig), value); OnChanged(nameof(AutoSyncDeviceConfig)); } }
    }

    /// <summary>用户选择「跳过」的版本号；等于当前可更新版本时不再弹窗提示。</summary>
    public string SkipUpdateVersion
    {
        get => _skipUpdateVersion;
        set { if (_skipUpdateVersion != value) { _skipUpdateVersion = value; Save(nameof(SkipUpdateVersion), value); OnChanged(nameof(SkipUpdateVersion)); } }
    }

        /// <summary>连接设备后自动把验机数据上传到服务器（以 ECID 为文件名），并比对历史记录是否异常（默认开）。</summary>
        public bool AutoUploadInspection
        {
            get => _autoUploadInspection;
            set { if (_autoUploadInspection != value) { _autoUploadInspection = value; Save(nameof(AutoUploadInspection), value); OnChanged(nameof(AutoUploadInspection)); } }
        }

        /// <summary>
        /// 连接设备时检查激活锁（FMI）。查询由服务器代查第三方，按次计费，
        /// 所以给一个总开关：关掉后设备页那一行显示为未查询，点「重新查询」仍可手动触发。
        /// </summary>
        public bool CheckFmiOnConnect
        {
            get => _checkFmiOnConnect;
            set { if (_checkFmiOnConnect != value) { _checkFmiOnConnect = value; Save(nameof(CheckFmiOnConnect), value); OnChanged(nameof(CheckFmiOnConnect)); } }
        }

        /// <summary>
        /// 已越狱设备连接后，自动在插件目录里把 bbver 改成 bbver.bak（默认开）。
        /// 该插件会在运行时篡改基带版本号，让非原生系统看起来像原系统；
        /// 停用后需要重启设备才会真正失效，基带检查会给出对应提示。
        ///
        /// 这一项和财产安全判断直接相关，普通账号没有关闭入口（设置里看不到），
        /// 只有开发人员选项里能关；详见 <see cref="BbverGuard.IsEnabled"/>。
        /// </summary>
        public bool BbverGuard
        {
            get => _bbverGuard;
            set { if (_bbverGuard != value) { _bbverGuard = value; Save(nameof(BbverGuard), value); OnChanged(nameof(BbverGuard)); } }
        }

        /// <summary>
        /// 越狱插件：本机 deb 上传到设备后的暂存目录。默认在媒体区，
        /// 没有根域（AFC 被 chroot）的设备也能写进去；装的时候由 dpkg 读这个位置。
        /// </summary>
        public string DebImportDir
        {
            get => _debImportDir;
            set
            {
                var v = string.IsNullOrWhiteSpace(value) ? JailbreakPlugins.DefaultDebDir : value.Trim();
                if (_debImportDir != v) { _debImportDir = v; Save(nameof(DebImportDir), v); OnChanged(nameof(DebImportDir)); }
            }
        }

        /// <summary>
        /// 界面语言：auto（跟随系统）/ zh-CN / en-US。
        /// 只影响界面文案，不改设备侧行为；切换后已打开的页面需要重新打开才会全量生效。
        /// </summary>
        public string Language
        {
            get => _language;
            set
            {
                string v = string.IsNullOrWhiteSpace(value) ? L.Auto : value.Trim();
                if (_language != v) { _language = v; Save(nameof(Language), v); OnChanged(nameof(Language)); }
            }
        }

        /// <summary>
        /// 是否已经问过「系统语言不是中文时要不要切过去」。
        /// 每个账号设备只问一次：问过就记 true，无论用户选了切换还是暂不。
        /// </summary>
        public bool LanguagePromptSeen
        {
            get => _languagePromptSeen;
            set { if (_languagePromptSeen != value) { _languagePromptSeen = value; Save(nameof(LanguagePromptSeen), value); } }
        }

        /// <summary>当前账户显示名（未登录时显示占位名 iMarth账户）。登录功能尚未开放，仅作预留。</summary>
        public string UserName
        {
            get => _userName;
            set { if (_userName != value) { _userName = value; Save(nameof(UserName), value); OnChanged(nameof(UserName)); } }
        }

        /// <summary>已读公告 id（逗号分隔），启动公告弹窗用。</summary>
        public string AnnouncementSeen
        {
            get => _announcementSeen;
            set { if (_announcementSeen != value) { _announcementSeen = value; Save(nameof(AnnouncementSeen), value); } }
        }

        /// <summary>上次上报的语言组合，语言调查用。</summary>
        public string LastLangReport
        {
            get => _lastLangReport;
            set { if (_lastLangReport != value) { _lastLangReport = value; Save(nameof(LastLangReport), value); } }
        }

        // ---- 工具箱：常用工具（手动置顶）与使用频率 ----

        private List<string> _pinnedTools = new();
        private Dictionary<string, int> _toolUsage = new();

        /// <summary>当前手动置顶的常用工具 Id 列表（顺序即展示顺序）。</summary>
        public IReadOnlyList<string> PinnedTools => _pinnedTools;

        public bool IsPinned(string id) => !string.IsNullOrEmpty(id) && _pinnedTools.Contains(id);

        /// <summary>切换某工具是否在「常用工具」中（置顶 / 取消置顶）。</summary>
        public void TogglePin(string id)
        {
            if (string.IsNullOrEmpty(id)) return;
            if (_pinnedTools.Contains(id)) _pinnedTools.Remove(id);
            else _pinnedTools.Add(id);
            SaveJson(nameof(PinnedTools), _pinnedTools);
            OnChanged(nameof(PinnedTools));
        }

        /// <summary>仅置顶（若已置顶则不变）。</summary>
        public void Pin(string id)
        {
            if (string.IsNullOrEmpty(id)) return;
            if (!_pinnedTools.Contains(id))
            {
                _pinnedTools.Add(id);
                SaveJson(nameof(PinnedTools), _pinnedTools);
                OnChanged(nameof(PinnedTools));
            }
        }

        /// <summary>仅取消置顶（若未置顶则不变）。</summary>
        public void Unpin(string id)
        {
            if (string.IsNullOrEmpty(id)) return;
            if (_pinnedTools.Contains(id))
            {
                _pinnedTools.Remove(id);
                SaveJson(nameof(PinnedTools), _pinnedTools);
                OnChanged(nameof(PinnedTools));
            }
        }

        /// <summary>记录某工具被打开一次，用于「按使用频率自动置顶常用工具」。</summary>
        public void RecordUsage(string id)
        {
            if (string.IsNullOrEmpty(id)) return;
            _toolUsage.TryGetValue(id, out int n);
            _toolUsage[id] = n + 1;
            SaveJson("ToolUsage", _toolUsage);
        }

        public int GetUsage(string id) => _toolUsage.TryGetValue(id ?? "", out var n) ? n : 0;

        private AppSettings()
    {
        try
        {
            _container = ApplicationData.Current?.LocalSettings?.CreateContainer(
                "iMag", ApplicationDataCreateDisposition.Always);
        }
        catch
        {
            _container = null; // 非打包/无权限时退化为内存态
        }

        if (_container != null)
        {
            if (_container.Values.TryGetValue(nameof(Theme), out var t) && t is int ti) _theme = (AppTheme)ti;
            if (_container.Values.TryGetValue(nameof(Transparency), out var tr) && tr is int tri) _transparency = Math.Clamp(tri, 0, 90);
            if (_container.Values.TryGetValue(nameof(ReduceEffects), out var r) && r is bool rb) _reduceEffects = rb;
            if (_container.Values.TryGetValue(nameof(DeveloperMode), out var dm) && dm is bool dmb) _developerMode = dmb;
            if (_container.Values.TryGetValue(nameof(DeveloperOptionsUnlocked), out var dou) && dou is bool doub) _developerOptionsUnlocked = doub;
            if (_container.Values.TryGetValue(nameof(PrivacyAccepted), out var pa) && pa is bool pab) _privacyAccepted = pab;

            // 新手引导 / Passport 引导（首次启动用）。注意这两项是后加的，
            // 老用户的设置里根本没有这两个键 —— 那种情况按「已经看过」处理，
            // 否则升级后会被突然塞一段引导，非常像 bug。
            bool hasGuideFlag = _container.Values.TryGetValue(nameof(StartupGuideDone), out var sgv);
            if (hasGuideFlag && sgv is bool sgb) _startupGuideDone = sgb;
            if (_container.Values.TryGetValue(nameof(PassportPromptDone), out var ppv) && ppv is bool ppb) _passportPromptDone = ppb;
            if (_privacyAccepted && !hasGuideFlag)
            {
                _startupGuideDone = true;
                _passportPromptDone = true;
                Save(nameof(StartupGuideDone), true);
                Save(nameof(PassportPromptDone), true);
            }
            if (_container.Values.TryGetValue(nameof(TrayMuted), out var tm) && tm is bool tmb) _trayMuted = tmb;
            if (_container.Values.TryGetValue(nameof(PolicyConsentVersion), out var pcv) && pcv is string pcvs) _policyConsentVersion = pcvs;
            if (_container.Values.TryGetValue(nameof(WhatsNewSeenVersion), out var wnv) && wnv is string wnvs) _whatsNewSeenVersion = wnvs;
            if (_container.Values.TryGetValue(nameof(CloseToTray), out var ct) && ct is bool ctb) _closeToTray = ctb;
            if (_container.Values.TryGetValue(nameof(TrayIconTheme), out var tit) && tit is string tits) _trayIconTheme = tits;
            if (_container.Values.TryGetValue(nameof(DeviceNotifyEnabled), out var dne) && dne is bool dneb) _deviceNotifyEnabled = dneb;

            // 一次性迁移：旧版本把「设备连接通知」当成未完成功能，默认 false，开关还藏在
            // 开发人员选项里。已经存过 false 的用户升级后仍然是 false —— 表现就是
            // 「通知根本不能用」，而新装的默认值对他们完全没有作用。
            // 这里只对还没迁移过的配置强制打开一次；之后用户在设置里的开关照常保存。
            if (!_container.Values.TryGetValue(NotifyMigratedKey, out _))
            {
                _deviceNotifyEnabled = true;
                Save(nameof(DeviceNotifyEnabled), true);
                Save(NotifyMigratedKey, true);
                App.Log("通知设置迁移：已把设备连接通知打开（旧版本默认关闭）");
            }
            if (_container.Values.TryGetValue(nameof(FirmwareIncludeBetaHub), out var bh) && bh is bool bhb) _firmwareIncludeBetaHub = bhb;
            if (_container.Values.TryGetValue(nameof(FirmwareDir), out var fd) && fd is string fds) _firmwareDir = fds;
            if (_container.Values.TryGetValue(nameof(SignedIpaFolder), out var sif) && sif is string sifs) _signedIpaFolder = sifs;
            if (_container.Values.TryGetValue(nameof(SidebarOrder), out var so) && so is string sos) _sidebarOrder = sos;

            // 开发人员选项：受控信息的显示开关（默认 false = 隐藏）
            if (_container.Values.TryGetValue(nameof(ShowBatteryVoltage), out var s1) && s1 is bool b1) _showBatteryVoltage = b1;
            if (_container.Values.TryGetValue(nameof(ShowChargingPower), out var s2) && s2 is bool b2) _showChargingPower = b2;
            if (_container.Values.TryGetValue(nameof(ShowNandInfo), out var s3) && s3 is bool b3) _showNandInfo = b3;
            if (_container.Values.TryGetValue(nameof(ShowMotherboardSerial), out var s5) && s5 is bool b5) _showMotherboardSerial = b5;
            if (_container.Values.TryGetValue(nameof(ShowRearCameraSerial), out var s6) && s6 is bool b6) _showRearCameraSerial = b6;
            if (_container.Values.TryGetValue(nameof(ShowFrontCameraSerial), out var s7) && s7 is bool b7) _showFrontCameraSerial = b7;
            if (_container.Values.TryGetValue(nameof(ShowDisplaySerial), out var s8) && s8 is bool b8) _showDisplaySerial = b8;
            if (_container.Values.TryGetValue(nameof(ShowTouchIdSerial), out var s9) && s9 is bool b9) _showTouchIdSerial = b9;

            // 隐私：关键信息掩码
            if (_container.Values.TryGetValue(nameof(HideSensitiveInfo), out var h1) && h1 is bool hb1) _hideSensitiveInfo = hb1;
            if (_container.Values.TryGetValue(nameof(HideOnScreenshot), out var h2) && h2 is bool hb2) _hideOnScreenshot = hb2;
            if (_container.Values.TryGetValue(nameof(MyDevicesCollapsed), out var h3) && h3 is bool hb3) _myDevicesCollapsed = hb3;
            if (_container.Values.TryGetValue(nameof(CloudCheckCollapsed), out var h4) && h4 is bool hb4) _cloudCheckCollapsed = hb4;

            // 远程服务
            if (_container.Values.TryGetValue(nameof(ApiBaseUrl), out var a0) && a0 is string sa0) _apiBaseUrl = sa0;
            if (_container.Values.TryGetValue(nameof(AutoCheckUpdate), out var a1) && a1 is bool ba1) _autoCheckUpdate = ba1;
            if (_container.Values.TryGetValue(nameof(AllowUnsignedPlugins), out var a1b) && a1b is bool ba1b) _allowUnsignedPlugins = ba1b;
            if (_container.Values.TryGetValue(nameof(AutoSyncDeviceConfig), out var a2) && a2 is bool ba2) _autoSyncDeviceConfig = ba2;
            if (_container.Values.TryGetValue(nameof(SkipUpdateVersion), out var a3) && a3 is string sa3) _skipUpdateVersion = sa3;
            if (_container.Values.TryGetValue(nameof(AutoUploadInspection), out var a4) && a4 is bool ba4) _autoUploadInspection = ba4;
            if (_container.Values.TryGetValue(nameof(BbverGuard), out var a6) && a6 is bool ba6) _bbverGuard = ba6;
            if (_container.Values.TryGetValue(nameof(DebImportDir), out var a7) && a7 is string sa7 && sa7.Trim().Length > 0) _debImportDir = sa7;
            if (_container.Values.TryGetValue(nameof(Language), out var lg) && lg is string slg && slg.Trim().Length > 0) _language = slg;
            if (_container.Values.TryGetValue(nameof(LanguagePromptSeen), out var lp) && lp is bool blp) _languagePromptSeen = blp;
            if (_container.Values.TryGetValue(nameof(AllowInsecureSign), out var a5) && a5 is bool ba5) _allowInsecureSign = ba5;
            if (_container.Values.TryGetValue(nameof(UserName), out var u0) && u0 is string su0) _userName = su0;
            if (_container.Values.TryGetValue(nameof(AnnouncementSeen), out var a8) && a8 is string sa8) _announcementSeen = sa8;
            if (_container.Values.TryGetValue(nameof(LastLangReport), out var a9) && a9 is string sa9) _lastLangReport = sa9;

            // 工具箱：常用工具 / 使用频率
            if (_container.Values.TryGetValue(nameof(PinnedTools), out var p) && p is string sp)
                _pinnedTools = JsonDeserialize<List<string>>(sp) ?? new List<string>();
            if (_container.Values.TryGetValue("ToolUsage", out var u) && u is string su)
                _toolUsage = JsonDeserialize<Dictionary<string, int>>(su) ?? new Dictionary<string, int>();
        }
    }

        private void Save(string key, object value)
        {
            if (_container != null) _container.Values[key] = value;
        }

        private void SaveJson(string key, object value)
        {
            if (_container == null) return;
            try { _container.Values[key] = JsonSerializer.Serialize(value); }
            catch (Exception ex) { App.Log("保存工具箱设置失败（忽略）: " + ex.Message); }
        }

        private static T? JsonDeserialize<T>(string json) where T : class
        {
            try { return JsonSerializer.Deserialize<T>(json); }
            catch (Exception ex) { App.Log("解析工具箱设置失败（忽略）: " + ex.Message); return null; }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
    private void OnChanged(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
