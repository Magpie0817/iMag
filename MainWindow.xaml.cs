using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Windowing;
using Microsoft.UI.Input;
using Windows.Graphics;
using Windows.ApplicationModel.DataTransfer;
using Windows.Devices.Enumeration;
using iMag.Helpers;
using iMag.Pages;
using iMag.Services;
using Microsoft.UI.Dispatching;
using WinRT;
using System.Linq;

namespace iMag
{
    public sealed partial class MainWindow : Window
    {
        private readonly IDeviceService _deviceService = new LibiMobileDeviceService();
        private readonly DispatcherQueueTimer _pollTimer;
        private readonly DispatcherQueueTimer _recoveryWatchdogTimer; // 物理拔线看门狗（正常模式 / 恢复 / DFU）
        private readonly DispatcherQueueTimer _accountCheckTimer;   // 定期复查远端封禁 / 解封状态
        private readonly DispatcherQueueTimer _pingTimer;          // 每分钟上报一次活跃（好友可见最后活跃时间）
        private readonly DispatcherQueueTimer _messageNotifyTimer;  // 定时检查新私信 / 好友申请，有新内容就弹通知
        private int _lastNotifiedMessageId;                        // 已提示过的最大私信 ID
        private int _lastNotifiedNoticeId;                         // 已提示过的最大站内通知 ID
        private bool _notifyBaselineReady;                         // 首轮只建立基线，不把历史未读一次性全弹出来
        private bool _notifyPollBusy;                              // 上一轮还没结束就不再起一轮
        private bool _banNotified;                                  // 同一轮封禁只推一条系统通知

        // 真·背景透明：用 DesktopAcrylicController 单独控制 TintOpacity，
        // 这样“背景透明度”滑块能实时改变通透度，且不依赖被亚克力覆盖的画刷 Alpha。
        private DesktopAcrylicController? _acrylic;
        private SystemBackdropConfiguration? _backdropConfig;

        // 系统材质（DesktopAcrylicController）到底有没有真的挂上去。
        // AddSystemBackdropTarget 返回 bool：**false 表示「控制器没能把材质设成窗口背景」**，
        // 它不抛异常，所以以前完全没人发现 —— 此时 WinUI 会退回「无材质 = 主题纯色」，
        // 浅色下就是整窗死白、深色下整窗死黑，滑块怎么拉都不变。
        private bool _systemBackdropOk;
        // 系统材质「暂时」挂不上时的冷却截止时间。
        //
        // ★ 这里以前是一个一去不返的 bool（_controllerDead）：
        //   只要 AddSystemBackdropTarget 失败过一次，整个会话就永远退回 DWM accent 兜底。
        //   而失败往往是**瞬态**的（弹层开着 / 窗口刚激活 / 布局异常之后 HWND 状态不完整），
        //   偏偏那些场景正是崩溃发生的场景 —— 于是「崩一次之后再也没透明度」，
        //   而且重启才恢复。改成冷却时间：过了冷却期，看护定时器会重新建控制器。
        private DateTime _controllerDeadUntil = DateTime.MinValue;
        private bool ControllerDead => _controllerDeadUntil > DateTime.UtcNow;
        private const int ControllerRetrySeconds = 20;
        // 「控制器建出来了，但 AddSystemBackdropTarget 返回 false」——只有这种情况才值得过一会儿重试。
        private bool _acrylicAttachFailed;
        private int _controllerAttachAttempts;
        // 当前窗口上是否挂着 DWM accent 策略（兜底是否生效）。
        private bool _dwmFallbackActive;
        // 上一次记录过的材质模式（1=系统材质 2=DWM 兜底 3=都不行），避免每次拖滑块都写日志。
        private int _loggedBackdropMode = -1;
        private int _loggedAcrylicTint = -1;
        // 注意：IsInputActive 必须常驻 true，不能随窗口焦点切换。
        // 一旦设为 false，DesktopAcrylicController 立刻退化成 Fallback 纯色，
        // 表现就是「只有窗口在最前面才透明，切走就变不透明」。

        // 初始按“无设备”显示引导页；首轮轮询会把它纠正为真实状态。
        private bool _hasDevice = false;
        private bool _deviceTrusted = false;      // 最近一次信任检测结果
        private bool _uiTrusted = false;          // UI 当前呈现的信任状态
        private bool _uiDirty;                    // 精简模式退出后强制下一次轮询重画界面
        private string? _trustCheckedUdid;        // 已确认「已信任」的设备（未信任不缓存，会自动复查）
        private string? _trustRejectedUdid;       // 用户选择“没有这个选项”的设备
        private bool _trustChecking;              // 防止信任检测重入
        private TrustResult? _lastTrust;           // 最近一次信任探测的完整结果（含原因，用于界面提示）
        private DateTime _lastTrustAt;             // 上次探测时间（用于自动复查的节流）
        private string? _trustPairAttemptedUdid;   // 已经自动弹过一次「信任此电脑」的设备
        private DateTime _lastPairAttemptAt;       // 上次真正发起配对握手的时间（节流用）
        private string? _lastTrustUdid;            // 最近一次做信任检测的设备（未信任时不写 _trustCheckedUdid，另存一份）
        private string? _trustDeviceLabel;         // 未信任页上显示的机型 + iOS 版本
        private DeviceTrustState? _loggedTrustState; // 已写过日志的信任状态（未信任时每 3 秒复查，只在状态变化时记）
        private int _transientTrustMisses;        // 连续瞬时探测失败次数（配对尾部的 MuxError 不闪错误页）
        private bool _polling;                    // 防止轮询重入
        private bool _deviceChangePending;        // USB 变化打断了正在进行的轮询，结束后补一次
        private volatile bool _windowClosed;
        private DeviceWatcher? _usbWatcher;       // 只监听 Apple USB 接口，用于拔线后立刻触发轮询
        private bool _usbWatcherFailed;
        private const string UsbInterfaceSelector =
            "System.Devices.InterfaceClassGuid:=\"{A5DCBF10-6530-11D2-901F-00C04FB951ED}\"";
        private int _deviceOperationLocks;       // Pwn / Ramdisk 等主动重枚举操作期间的自锁
        private int _trustGeneration;             // 信任检测代际：重试时递增，丢弃旧结果
        private int _pollGeneration;              // 轮询代际：重试时递增，丢弃旧 UI 更新
        private bool _recoveryMode;               // 当前是否处于恢复 / DFU / pwnedDFU 精简模式
        private RecoveryDeviceInfo? _recoveryInfo;
        private RecoveryDeviceInfo? _recoveryDevice;  // 最近一次探测到的恢复设备（不一定是当前正在显示的）
        private int _recoveryMisses;              // 连续未检测到恢复设备的次数（防抖）
        private string? _normalUsbUdid;           // 正常模式快速拔线：当前盯住的 UDID
        private bool _normalUsbWasPresent;        // 上一次 PnP 检查时该 UDID 的 USB 节点是否存在
        private bool _normalPresenceCheckRunning; // 正在后台确认 Wi-Fi / 其它设备，避免重复查询
        private bool _trustLimitedMode;           // 用户报告“无法信任” → 信任精简模式
        private LimitedDeviceInfo? _limitedInfo;  // 精简模式展示的四个字段（信任 / 恢复共用一个实例）
        private bool _wifiLimited;                // 当前选中 Wi-Fi 设备：只允许查看设备信息
        private bool _startupTasksDone;
        private bool _guideFlowRunning;            // 新手引导 / Passport 引导正在播放（防重入）
        // 当前「物理连接会话」里已上报过的 UDID。设备一断开就移除，
        // 这样断开再插上算新的一次连接；同一次连接期间的轮询不会重复上报。
        private readonly HashSet<string> _accountReported = new(StringComparer.OrdinalIgnoreCase);
        private readonly object _accountReportGate = new();
        private bool _rootLoaded;         // 根元素是否已载入视觉树（载入前不动边栏项集合）

        // ---- 托盘 / 通知 ----
        private bool _reallyExit;                 // 托盘「退出程序」时为 true，绕过「关闭即收进托盘」
        private bool _trayReady;                  // 托盘图标初始化成功
        private string? _notifiedUdid;            // 已推送过新设备通知的 UDID（去重）
        private string? _notifiedRecoveryKey;     // 已推送过恢复/DFU 通知的 ECID+模式（去重）
        private string? _notifySkipLogged;         // 已经记录过「为什么没推」的 UDID（避免每次轮询刷日志）

        /// <summary>
        /// 刷机进行中：设备会断开并进入恢复模式，此时不能重建界面，
        /// 否则会被踢回主界面/引导页，刷机页被卸载导致刷机中断。
        /// </summary>
        public bool IsRestoring { get; set; }

        /// <summary>
        /// 是否有 Pwn / Ramdisk 等工具正在主动让设备重新枚举。
        /// 这种期间主界面仍走原来的「连续 3 次 irecovery 失败」容错，避免把工具自身的重枚举当成拔线。
        /// 主界面 / 普通拔线不占锁，立即退出逻辑不受影响。
        /// </summary>
        public bool IsDeviceOperationLocked => Volatile.Read(ref _deviceOperationLocks) > 0;

        /// <summary>
        /// 工具页在开始会让设备断开重枚举的操作前调用，结束时 Dispose。
        /// 用计数器支持多个工具实例重叠，Dispose 只释放一次自己的那份。
        /// </summary>
        public IDisposable BeginDeviceOperation()
        {
            Interlocked.Increment(ref _deviceOperationLocks);
            return new DeviceOperationLockScope(this);
        }

        private sealed class DeviceOperationLockScope : IDisposable
        {
            private MainWindow? _owner;
            public DeviceOperationLockScope(MainWindow owner) => _owner = owner;

            public void Dispose()
            {
                var owner = Interlocked.Exchange(ref _owner, null);
                if (owner != null) Interlocked.Decrement(ref owner._deviceOperationLocks);
            }
        }

        /// <summary>是否处于任一精简模式（恢复 / DFU / pwnedDFU / 设备未信任）。</summary>
        /// <summary>
        /// ramdisk 会话：设备是我们自己引导进临时系统的，不该按"用户设备异常"对待。
        /// 这种状态下保留完整边栏（工具箱 / 多任务 / 文件管理），不进恢复模式页。
        /// </summary>
        internal static bool IsRamdiskSession
            => iMag.Services.RamdiskBoot.LastBootAt is { } at
               && DateTimeOffset.Now - at < TimeSpan.FromHours(2);

        public bool IsLimitedMode => (_recoveryMode || _trustLimitedMode) && !IsRamdiskSession;

        /// <summary>
        /// 当前恢复 / DFU / pwnedDFU 精简界面里的设备；正常模式或未信任精简模式为 null。
        /// 供「获取 SHSH」等只需要 ECID / 产品类型的本机工具自动带入设备。
        /// </summary>
        public RecoveryDeviceInfo? CurrentRecoveryDevice => _recoveryMode ? _recoveryInfo : null;

        /// <summary>正常模式检测到设备但尚未信任时，设备信息页应显示内嵌的信任/解锁视图。</summary>
        public bool IsNormalTrustPending => _hasDevice && !_uiTrusted && !_recoveryMode && !_trustLimitedMode;

        /// <summary>
        /// 普通设备同时通过“开机后首次解锁”和“已信任”检查后，设备信息页才允许显示设备详情 / 主界面。
        /// 设备页自己的 3 秒轮询也会先看这个门，避免信任检测还没结束时把设备详情刷出来。
        /// </summary>
        public bool IsNormalDeviceReady =>
            _hasDevice && _uiTrusted && !_recoveryMode && !_trustLimitedMode;

        /// <summary>内嵌信任视图最新一轮信任探测结果（设备信息页从别的标签返回时用于恢复显示）。</summary>
        public TrustResult? CurrentTrustResult => _lastTrust;

        /// <summary>内嵌信任视图显示的设备标签，例如“iPhone 7 Plus | iOS 10.3.2”。</summary>
        public string? CurrentTrustDeviceLabel => _trustDeviceLabel;

        // 边栏底部全局设备选择器
        private readonly ObservableCollection<DeviceInfo> _sidebarDevices = new();

        /// <summary>当前设备快照列表（只读，供插件上下文等读取当前选中设备的基础信息）。</summary>
        public IReadOnlyList<DeviceInfo> Devices => _sidebarDevices;
        private bool _autoCollapsePane;     // 是否因选择设备而临时展开边栏（选完需收回）
        private bool _suppressSidebarCombo; // 程序化改 ComboBox 选中项时抑制 SelectionChanged
        private bool _suppressSelectionNav; // 程序化改 NavView 选中项时抑制再次导航

        // 标题栏页面标签的当前选中项（跨页面缓存，返回时恢复）
        private string _appsTab = "Local";
        private string _flashTab = "Upgrade";
        private string _dataTab = "Photos";   // 数据管理：照片 / 视频 / 文件
        private bool? _lastJailbreakState;    // 上一次算出的「已越狱」状态：变化时重建标题栏页签

        // 账户页：登录页打开时动态插入的边栏标签（关闭即移除）
        private NavigationViewItem? _accountMenuItem;
        private bool _accountFromGate;   // 是否因打开账户页而临时接管了（无设备时的）引导界面
        private bool _cloudFromGate;     // 是否因打开分享链接而临时接管了引导界面
        private string? _accountReturnTag; // 关闭账户页后要回到的标签（从设置进入时为 "Settings"）

        public MainWindow()
        {
            App.Log("MainWindow.ctor 开始（InitializeComponent 之前）");
            this.InitializeComponent();
            App.Log("MainWindow.InitializeComponent 完成");

            // 初始化原始诊断追踪器：用主窗口的 UI 线程派发回调，保证诊断页在 UI 线程安全刷新。
            // DiagTracer 始终开启、开销极低，与是否打开诊断页无关。
            DiagTracer.Init(this.DispatcherQueue);

            // 自定义标题栏：扩展内容到窗口标题栏区域（去掉默认系统标题栏），
            // 用 AppTitleBar 作为可拖拽区域，与主窗口统一配色（详见 MainWindow.xaml）。
            try
            {
                this.ExtendsContentIntoTitleBar = true;
                this.SetTitleBar(AppTitleBar);
            }
            catch (Exception ex)
            {
                App.Log("设置自定义标题栏失败（退回系统标题栏）: " + ex.Message);
            }
            this.Title = "iMag";
            ApplyTheme(false);
            ApplyShellLanguage();
            App.Log("MainWindow.ApplyTheme 完成");
            AppSettings.Instance.PropertyChanged += OnSettingsChanged;

            // 截图防护：检测到截图动作时把序列号 / IMEI / MAC 临时换成掩码（默认关闭）。
            // 只扫描一次视觉树、按文本特征识别，不要求每个页面自己登记。
            try
            {
                ScreenshotGuard.Start(this.DispatcherQueue);
                ScreenshotGuard.MaskingChanged += masking =>
                {
                    if (masking) ScreenshotGuard.MaskTree(RootGrid);
                    else ScreenshotGuard.RestoreTree();
                };
            }
            catch (Exception ex) { App.Log("初始化截图防护失败（忽略）: " + ex.Message); }

            // 按「开发人员模式」开关初始化未完成功能（刷机 / 多任务）的边栏可见性
            // 先做准入降级：没登录 / 后台未授权的账号不允许停在开发者模式（旧设置可能残留 true）
            Helpers.DeveloperAccess.Enforce();
            UpdateDeveloperItemsVisibility();

            // 边栏顺序（设置 → 个性化 → 边栏）：等根元素真正载入视觉树之后再重排。
            // ★ 千万不能在构造函数里动 MenuItems：此时 NavigationView 还没建好内部状态，
            //   Clear 之后它保存的"选中项"会指向已经被移除的对象，窗口激活时崩在空引用上。
            RootGrid.Loaded += (_, _) =>
            {
                if (_rootLoaded) return;
                _rootLoaded = true;
                ApplySidebarOrder();
            };
            // 窗口尺寸/布局变化后重算标题栏标签偏移与命中区（延迟到布局完成）
            RootGrid.SizeChanged += (_, _) => ScheduleTabsOffset();
            // 边栏展开/收起时同步标签左偏移（与应用/刷机页内容左边缘对齐）
            NavView.PaneOpened += (_, _) => ScheduleTabsOffset();
            NavView.PaneClosed += (_, _) => ScheduleTabsOffset();
            // 关键：边栏收起后内容区变宽，ContentFrame 的宽度变化是最可靠的重排信号
            ContentFrame.SizeChanged += (_, _) => ScheduleTabsOffset();
            // 内容导航失败时留下可定位的记录（页面构造抛错 / 元素重复挂载等），不让它静默丢掉
            ContentFrame.NavigationFailed += (_, e) =>
            {
                App.Log($"ContentFrame 导航失败: {e.SourcePageType?.FullName} → {e.Exception}");
                DiagTracer.Trace("Nav", $"ContentFrame 导航失败 {e.SourcePageType?.Name}: {e.Exception?.Message}");
            };
            // 从「分享链接」临时接管引导界面后，一旦离开云验机就把引导页放回去
            ContentFrame.Navigated += (_, e) =>
            {
                if (_cloudFromGate && e.SourcePageType != typeof(Pages.CloudCheckPage))
                    RestoreGateFromCloud();

                // 整页切换会让系统把 backdrop target 摘掉：导航后补挂一次。
                // ★ 只补挂、不重建：重建要先把控制器 Dispose 掉，拆和建之间会画一帧
                //   没有材质的纯色，表现就是切页时整窗闪一下黑/白。
                QueueBackdropRefresh();
            };

            // 账户入口：优先显示已登录账号名，否则显示占位名
            if (AccountNameText != null)
                AccountNameText.Text = OnlineGate.Banned
                    ? L.T("Shell.Banned", "已封禁", "Banned")
                    : AccountService.Instance.IsSignedIn
                        ? AccountService.Instance.DisplayName
                        : AppSettings.Instance.UserName;
            AccountService.Instance.Changed += OnAccountChanged;
            // 令牌校验结果是异步回来的（/me），登录态本身没变，靠 Changed 收不到：
            // 401 / 封禁必须能把已经开着的开发者模式收回去。
            AccountService.Instance.TokenStateChanged += OnTokenStateChanged;
            // 远端封禁状态变化：立刻切到「已封禁」页并停掉在线功能
            OnlineGate.Changed += OnOnlineGateChanged;

            // 边栏设备选择器：绑定设备集合 + 订阅全局选中变化以同步显示
            SidebarDeviceCombo.ItemsSource = _sidebarDevices;
            App.SelectedDeviceChanged += OnGlobalDeviceChanged;
            App.SelectedDeviceConnectionChanged += ApplyDeviceCapabilityUi;
            App.SelectedDeviceActivationChanged += ApplyDeviceCapabilityUi;
            // SSH 连接状态变化：设备列表里的名字要立刻变绿 / 恢复
            SshSessions.Changed += OnSshSessionsChanged;

            // 1.5s 轮询，自动检测设备插拔
            _pollTimer = this.DispatcherQueue.CreateTimer();
            _pollTimer.Interval = TimeSpan.FromMilliseconds(1500);
            _pollTimer.Tick += async (_, _) => await PollAsync();
            _pollTimer.Start();

            // 物理拔线看门狗：不依赖 WinRT 异步查询，也不等 irecovery。
            // 恢复/DFU 用 PnP 直接检查；正常模式先看 UDID 对应的 USB 节点，再确认 Wi-Fi。
            // Pwn/Ramdisk 操作锁会挡住这两条快速路径。
            _recoveryWatchdogTimer = this.DispatcherQueue.CreateTimer();
            _recoveryWatchdogTimer.Interval = TimeSpan.FromMilliseconds(150);
            _recoveryWatchdogTimer.IsRepeating = true;
            _recoveryWatchdogTimer.Tick += (_, _) =>
            {
                CheckRecoveryPresenceAndExit("watchdog");
                CheckNormalUsbPresence("watchdog");
            };
            _recoveryWatchdogTimer.Start();

            // 远端封禁要能「立即」生效：每 60 秒用 /me 轻量复查一次账号状态。
            // 这条检查故意不受 OnlineGate 拦截，否则封禁后永远收不到解封通知。
            _accountCheckTimer = this.DispatcherQueue.CreateTimer();
            _accountCheckTimer.Interval = TimeSpan.FromSeconds(60);
            _accountCheckTimer.Tick += (_, _) =>
            {
                try
                {
                    if (AppSettings.Instance.PrivacyAccepted &&
                        !PolicyConsent.Blocking &&
                        AccountService.Instance.IsSignedIn &&
                        !string.IsNullOrWhiteSpace(AppSettings.Instance.ApiBaseUrl))
                        _ = AccountService.Instance.RevalidateAsync();
                }
                catch { }
            };
            _accountCheckTimer.Start();

            // 每分钟上报一次「我在线」，好友据此看到我的最后活跃时间（仅登录且已配置服务器时）。
            _pingTimer = this.DispatcherQueue.CreateTimer();
            _pingTimer.Interval = TimeSpan.FromMinutes(1);
            _pingTimer.Tick += (_, _) =>
            {
                try
                {
                    if (AppSettings.Instance.PrivacyAccepted &&
                        !PolicyConsent.Blocking &&
                        AccountService.Instance.IsSignedIn &&
                        !string.IsNullOrWhiteSpace(AppSettings.Instance.ApiBaseUrl))
                        AccountService.Instance.PingActive();
                }
                catch { }
            };
            _pingTimer.Start();

            // 新的私信 / 好友申请：先 15 秒建一次基线，之后每 45 秒拉一次，
            // 有新内容才弹系统通知（首轮只记基线，不然登录后会把几十条历史未读全推出来）。
            _messageNotifyTimer = this.DispatcherQueue.CreateTimer();
            _messageNotifyTimer.Interval = TimeSpan.FromSeconds(15);
            _messageNotifyTimer.Tick += async (_, _) =>
            {
                if (_messageNotifyTimer.Interval.TotalSeconds < 45)
                    _messageNotifyTimer.Interval = TimeSpan.FromSeconds(45);
                await PollAccountNotificationsAsync();
            };
            _messageNotifyTimer.Start();

            // 固件下载完成 → 系统通知（点通知跳到下载任务页）
            DownloadManager.OneCompleted += OnDownloadCompleted;

            // 初始直接进入设备信息页；没有设备时由 DevicesPage 自己展示“连接设备以继续”，
            // 不再整窗切换到独立的引导页。
            try
            {
                NavView.Visibility = Visibility.Visible;
                GateFrame.Visibility = Visibility.Collapsed;
                ContentFrame.Navigate(typeof(DevicesPage), null, new SuppressNavigationTransitionInfo());
                App.Log("MainWindow 初始设备信息页导航完成");
            }
            catch (Exception ex)
            {
                App.Log("初始设备信息页导航失败:\n" + ex);
            }

            // 窗口真正激活、HWND 就绪后再设置透明（As<ICompositionSupportsSystemBackdrop> 需要有效 HWND）
            this.Activated += MainWindow_Activated;
            // 之后每次重新激活（托盘回来 / 最小化恢复 / 切回前台）都补挂一次背景材质：
            // 系统在这些过渡里同样会把 backdrop target 摘掉，不补就变黑。
            this.Activated += (_, e) =>
            {
                if (e.WindowActivationState != WindowActivationState.Deactivated)
                    QueueBackdropRefresh();
            };
            // 不再订阅激活态去改 IsInputActive：那个开关必须常驻 true，
            // 否则窗口一失焦背景就退化成不透明纯色。

            // 关闭时清理：停止轮询定时器 + 释放亚克力控制器，避免原生资源在进程退出时
            // 被重复释放 / 后台线程仍持有，导致 0xC0000005 访问冲突崩溃。
            this.Closed += MainWindow_Closed;

            // 点窗口的「×」不退出，收回到系统托盘（托盘不可用或用户关闭该行为时照常退出）
            try { this.AppWindow.Closing += MainWindow_Closing; } catch { }
            // 窗口尺寸/位置变化后强制重排一次根布局：避免个别情况下内容整体偏移、
            // 底部露出一条空白（最大化 / 跨 DPI 拖动 / 从最小化恢复时偶发）。
            try { this.AppWindow.Changed += MainWindow_AppWindowChanged; } catch { }

            App.Log("MainWindow.ctor 完成，即将 PollAsync() 首次检测");
            UpdateDeviceButtonLayout();   // 按当前边栏显示模式初始化设备按钮布局（收起态只显示图标）
            _ = PollAsync(); // 立即检测一次
        }

    private void MainWindow_Activated(object sender, WindowActivatedEventArgs args)
    {
        this.Activated -= MainWindow_Activated; // 仅执行一次

        // 启动阶段逐步容错：任何一步抛异常都只记日志，绝不让整个激活流程中断
        // （以前这里没有兜底，一个 NullReferenceException 就会让进程直接退出）。
        void Step(string name, Action act)
        {
            try { act(); }
            catch (Exception ex)
            {
                App.Log($"激活阶段 {name} 失败（忽略）: {ex.GetType().Name}: {ex.Message}");
            }
        }

        // ★ 顺序很重要：SetTitleBar / ExtendsContentIntoTitleBar 会把已经挂上的系统材质
        //   摘掉，所以必须「先把标题栏定下来，再挂背景材质」。反过来的话
        //   ApplyTransparency 刚挂好材质就被紧接着的 SetTitleBar 摘掉，窗口从此
        //   停在「无材质 = 主题纯色」状态 —— 浅色主题下就是整窗死白。
        Step("重新套用自定义标题栏", () =>
        {
            this.ExtendsContentIntoTitleBar = true;
            this.SetTitleBar(AppTitleBar);
        });
        Step("应用透明材质", ApplyTransparency);
        Step("标题栏配色", UpdateTitleBarTheme);   // 系统最小化/最大化/关闭按钮配色

        Step("重排根布局", NormalizeRootLayout);
        Step("复位骨架层位移", ResetChromeVisuals);

        // 布局稳定后再兜底校正一次（一次性，避免每次布局都改高度造成抖动）
        Step("启动后布局校正", () =>
        {
            var clampTimer = this.DispatcherQueue.CreateTimer();
            clampTimer.Interval = TimeSpan.FromMilliseconds(800);
            clampTimer.IsRepeating = false;
            clampTimer.Tick += (_, _) => ClampRootToWindow();
            clampTimer.Start();
        });

        Step("初始化托盘", InitTray);                    // 系统托盘图标（关闭 → 收进托盘）
        Step("注册通知", AppNotifier.Init);              // OnLaunched 里那次可能太早，这里再注册一次
        Step("绑定通知点击", () => AppNotifier.Clicked = ShowFromTray);
        Step("下载红点", InitDownloadBadge);             // 边栏「下载」红点
        Step("标题栏命中区", UpdateTitleBarPassthrough); // 账户按钮的鼠标命中区
        // 提权运行时 OLE 拖放被 UIPI 拦死，改用 WM_DROPFILES 收文件（普通权限下不影响原路径）
        Step("拖放桥接", AttachDragDropBridge);
        Step("启动任务", () => _ = FirstRunThenStartupAsync());  // 隐私同意 → 同步配置 + 检查更新
        // SetTitleBar 在 HWND 就绪后会重设一次，个别 SDK 版本会连带重置已挂接的 backdrop target，
        // 这里在所有启动步骤之后复查一次材质配置，确保透明度不用「切一次深浅色」才生效。
        // 注意必须是 RefreshBackdrop（会真的重新 AddSystemBackdropTarget），
        // 只调 SyncAcrylic 改属性没用 —— 目标被摘掉时改属性是改在空气上。
        Step("复查透明材质", () => RefreshBackdrop());
        // 诊断用：3 秒后把本进程的顶层窗口清单写进日志（类名 / 可见性 / 矩形），
        // 万一再出现「主窗口后面挂着一块透明窗口」，日志里能直接看出它是哪个 HWND。
        Step("窗口清单", () => _ = LogWindowInventoryAsync());

        App.Log("MainWindow_Activated 完成");
    }

    private bool _windowInventoryLogged;

    private async Task LogWindowInventoryAsync()
    {
        if (_windowInventoryLogged) return;
        _windowInventoryLogged = true;
        try
        {
            await Task.Delay(3000);
            WindowInventory.Log("启动后");
        }
        catch (Exception ex) { App.Log("记录窗口清单失败（忽略）: " + ex.Message); }
    }

    // ---- 托盘 / 窗口显示隐藏 ----

    private const int SW_RESTORE = 9;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    /// <summary>初始化系统托盘。托盘不可用时只是不提供该功能，不影响主程序。</summary>
    private void InitTray()
    {
        try
        {
            TrayIcon.OpenRequested += ShowFromTray;
            TrayIcon.ExitRequested += ExitFromTray;
            TrayIcon.MuteChanged += muted => AppSettings.Instance.TrayMuted = muted;

            TrayIcon.Init(AppSettings.Instance.TrayMuted, AppSettings.Instance.TrayIconDark);
            _trayReady = TrayIcon.IsActive;
            App.Log("托盘初始化结果: " + _trayReady);
        }
        catch (Exception ex) { App.Log("托盘初始化异常（忽略）: " + ex.Message); }
    }

    /// <summary>登录 / 退出 / 经验变化后刷新标题栏账户名。</summary>
    private void OnAccountChanged()
    {
        this.DispatcherQueue.TryEnqueue(() =>
        {
            try
            {
                // 登录态变化会影响开发者模式准入（退出登录后必须关掉开发者模式）
                Helpers.DeveloperAccess.Enforce();
                if (AccountNameText == null) return;
                AccountNameText.Text = OnlineGate.Banned
                    ? L.T("Shell.Banned", "已封禁", "Banned")
                    : AccountService.Instance.IsSignedIn
                        ? AccountService.Instance.DisplayName
                        : AppSettings.Instance.UserName;
            }
            catch { }
        });
    }

    /// <summary>
    /// 令牌可用性变化（/me 校验结果）。可能在后台线程触发，统一派回 UI 线程。
    /// 服务器一旦拒掉令牌，开发者模式必须立刻收回 —— 这也是「退出登录后不能继续开发者模式」
    /// 的另一半：退出由 Changed 处理，令牌失效由这里处理。
    /// </summary>
    private void OnTokenStateChanged()
    {
        try
        {
            this.DispatcherQueue.TryEnqueue(() =>
            {
                try { Helpers.DeveloperAccess.Enforce(); } catch { }
            });
        }
        catch { }
    }

    /// <summary>
    /// 封禁状态一变就立刻反映到界面：标题栏显示「已封禁」，账户上下文里的任何页面
    /// 立即换成 BannedPage；解封后从 BannedPage 自动回到正常账户主页 / 登录页。
    /// 事件可能来自后台 HTTP 线程，这里统一派回 UI 线程。
    /// </summary>
    private void OnOnlineGateChanged(bool banned)
    {
        try
        {
            this.DispatcherQueue.TryEnqueue(() =>
            {
                try
                {
                    if (AccountNameText != null)
                        AccountNameText.Text = banned
                            ? L.T("Shell.Banned", "已封禁", "Banned")
                            : AccountService.Instance.IsSignedIn
                                ? AccountService.Instance.DisplayName
                                : AppSettings.Instance.UserName;

                    var cur = ContentFrame?.Content;
                    bool inAccountContext = cur is AccountPage or LoginPage or RegisterPage
                                            or ForgotPasswordPage or UserProfilePage or BannedPage;

                    if (banned)
                    {
                        // 用户此刻可能不在账户页（设备信息 / 刷机等），不能强行打断操作；
                        // 除了标题栏立刻显示「已封禁」，再推一条系统通知让状态即时可见。
                        // 同一轮封禁只推一次：服务端 message 变化时 OnlineGate 会再广播一次。
                        if (!_banNotified)
                        {
                            _banNotified = true;
                            try
                            {
                                if (!AppSettings.Instance.TrayMuted)
                                    AppNotifier.Show(L.T("Shell.BannedTitle", "账号已被封禁", "Account banned"),
                                        OnlineGate.BlockedMessage);
                            }
                            catch (Exception ex) { App.Log("推送封禁通知失败（忽略）: " + ex.Message); }
                        }

                        if (!inAccountContext) return;
                        ContentFrame.Navigate(typeof(BannedPage), null, new SuppressNavigationTransitionInfo());
                        AnimationHelper.FadeIn(ContentFrame, AppSettings.Instance.ReduceEffects);
                    }
                    else
                    {
                        _banNotified = false;
                        if (cur is BannedPage)
                            NavigateByTag("Account", AppSettings.Instance.ReduceEffects);
                    }
                }
                catch (Exception ex) { App.Log("切换封禁界面失败（忽略）: " + ex.Message); }
            });
        }
        catch { }
    }

    /// <summary>
    /// 上报「该账号连接了这台设备」并加经验。
    /// 去重粒度是「一次物理连接」：设备断开后重插会重新计一次，无需重启 APP；
    /// 同一次连接里 1.5s 轮询不会重复上报。未登录 / 未配置服务器时什么都不做。
    /// </summary>
        private void ReportDeviceToAccount(DeviceDetails? d, string? udid, string? productType, string? productVersion)
        {
            try
            {
                if (!OnlineGate.Allowed || !AccountService.Instance.IsSignedIn) return;
                // DFU / 恢复 / 未信任精简模式绝不上报连接记录；读取不完整时同样不报，
                // 否则服务器会把一个空机型/空序列号的记录写上去，覆盖这台设备原有的完整资料。
                if (_recoveryMode || _trustLimitedMode || IsRestoring) return;
                if (string.IsNullOrWhiteSpace(udid)) return;
                if (d == null || !d.Trust.Trusted) return;

                var serial = d.SerialNumber?.Trim();
                var model = !string.IsNullOrWhiteSpace(d.ProductType) ? d.ProductType.Trim() : productType?.Trim();
                var ios = !string.IsNullOrWhiteSpace(d.ProductVersion) ? d.ProductVersion.Trim() : productVersion?.Trim();
                if (string.IsNullOrWhiteSpace(serial) || string.IsNullOrWhiteSpace(model) ||
                    string.IsNullOrWhiteSpace(ios))
                    return;
                // 账号设备记录按 16GB / 128GB / 1TB 的紧凑格式上报。
                var capacity = d.TotalBytes is > 0 ? CapacityText.Format(d.TotalBytes).Replace(" ", "") : null;

                lock (_accountReportGate)
                {
                    if (!_accountReported.Add(udid!)) return;   // 同一次连接只报一次
                }

                _ = AccountService.Instance.RecordDeviceAsync(
                    udid,
                    serial,
                    ios,
                    model,
                    d.Ecid,
                    capacity);
                _ = AccountService.Instance.AddExpAsync("device_connect", udid);
            }
            catch { }
        }

    /// <summary>
    /// 按当前在线设备维护上报去重集合：把已离线的设备移除，
    /// 断开重连才会被当成新的一次连接。
    /// </summary>
    private void SyncAccountReported(System.Collections.Generic.IEnumerable<string> onlineUdids)
    {
        try
        {
            var online = new HashSet<string>(
                onlineUdids.Where(u => !string.IsNullOrWhiteSpace(u)),
                StringComparer.OrdinalIgnoreCase);
            lock (_accountReportGate)
                _accountReported.RemoveWhere(u => !online.Contains(u));
        }
        catch { }
    }

    private void ClearAccountReported()
    {
        try { lock (_accountReportGate) _accountReported.Clear(); }
        catch { }
    }

    // ---- 边栏「下载」红点 ----

    private DispatcherQueueTimer? _badgeTimer;      // 2 秒轮询一次状态
    private DispatcherQueueTimer? _badgeBlink;      // 亮起后轻微呼吸
    private bool _badgeOn;

    private void InitDownloadBadge()
    {
        try
        {
            _badgeTimer ??= this.DispatcherQueue.CreateTimer();
            _badgeTimer.Interval = TimeSpan.FromSeconds(2);
            _badgeTimer.IsRepeating = true;
            _badgeTimer.Tick -= OnBadgeTick;
            _badgeTimer.Tick += OnBadgeTick;
            _badgeTimer.Start();

            _badgeBlink ??= this.DispatcherQueue.CreateTimer();
            _badgeBlink.Interval = TimeSpan.FromMilliseconds(600);
            _badgeBlink.IsRepeating = true;
            _badgeBlink.Tick -= OnBadgeBlink;
            _badgeBlink.Tick += OnBadgeBlink;
            _badgeBlink.Start();
        }
        catch (Exception ex) { App.Log("初始化下载红点失败（忽略）: " + ex.Message); }
    }

    private void OnBadgeTick(DispatcherQueueTimer sender, object args)
    {
        try
        {
            bool show = DownloadManager.HasUnseenCompleted;
            if (show == _badgeOn) return;
            _badgeOn = show;
            DownloadBadge.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            DownloadBadge.Opacity = 1;
        }
        catch { }
    }

    /// <summary>红点亮着时做一次轻微的明暗呼吸，形成「光效」提示。</summary>
    private void OnBadgeBlink(DispatcherQueueTimer sender, object args)
    {
        if (!_badgeOn) return;
        try { DownloadBadge.Opacity = DownloadBadge.Opacity > 0.6 ? 0.45 : 1.0; }
        catch { }
    }

    /// <summary>把 AppSettings 里的托盘设置同步到托盘图标（静音勾选 + 图标明暗）。</summary>
    private void SyncTrayFromSettings()
    {
        if (!_trayReady) return;
        try
        {
            TrayIcon.SetMuted(AppSettings.Instance.TrayMuted);
            TrayIcon.SetTheme(AppSettings.Instance.TrayIconDark);
        }
        catch (Exception ex) { App.Log("同步托盘设置失败（忽略）: " + ex.Message); }
    }

    /// <summary>点「×」时收回到托盘（用户关掉该行为 / 托盘不可用 / 真退出时放行）。</summary>
    private void MainWindow_Closing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_reallyExit) return;
        if (!AppSettings.Instance.CloseToTray) return;
        if (!_trayReady) return;   // 没有托盘图标还藏起来，用户就再也找不回程序了

        args.Cancel = true;
        HideToTray();
    }

    /// <summary>
    /// 把根布局拉回「铺满窗口」的干净状态：清掉可能残留的外边距并强制重排。
    /// 用于激活后 / 窗口尺寸变化后 / 从托盘恢复后 —— 这些时刻最容易出现
    /// 「内容整体上移、底部空出一条」的错位。
    /// </summary>
    private void NormalizeRootLayout()
    {
        try
        {
            // ★ 根因修复：RootGrid 是 Window.Content，本来就该自然 Stretch 铺满客户区。
            //   旧版 ClampRootToWindow 会把 Height 强制成 XamlRoot.Size.Height 并锁死，
            //   而 XamlRoot.Size 在自定义标题栏 / DPI / 激活态下可能比真实客户区小，
            //   一旦锁死就永久少一截 —— 截图里「内容整体上移 + 底部一条空白」正是这个。
            //   这里无条件把 Height 清回 NaN，绝不再写显式高度。
            if (!double.IsNaN(RootGrid.Height))
                RootGrid.Height = double.NaN;
            if (RootGrid.Margin != new Thickness(0))
                RootGrid.Margin = new Thickness(0);
            if (RootGrid.HorizontalAlignment != HorizontalAlignment.Stretch)
                RootGrid.HorizontalAlignment = HorizontalAlignment.Stretch;
            if (RootGrid.VerticalAlignment != VerticalAlignment.Stretch)
                RootGrid.VerticalAlignment = VerticalAlignment.Stretch;

            // 这里**不能**调 UpdateLayout()：在 AppWindow.Changed / Activated 这种"窗口尺寸还在变"的
            // 时机强制同步布局，会把中间态尺寸固化下来，表现为内容比窗口矮一条、底部露出白边。
            // 只标脏，让下一帧正常测量即可。
            RootGrid.InvalidateMeasure();
        }
        catch (Exception ex) { App.Log("重排根布局失败（忽略）: " + ex.Message); }
    }

    /// <summary>
    /// 校正根布局。**只做归一化，绝不给 RootGrid 写显式高度。**
    ///
    /// 旧实现用 XamlRoot.Size.Height 强制撑满并记住 _forcedHeight 锁死，
    /// 但这个 Size 在自定义标题栏 / DPI 缩放 / 窗口刚激活时往往比真实客户区小，
    /// 一旦把 RootGrid.Height 钉在那个偏小值上就再也不会恢复 —— 于是内容整体上移、
    /// 底部永远空出一条（用户反复反馈的「拔设备回引导页还是抬升」）。
    /// Window.Content 默认 Stretch 就会自动铺满客户区，显式 Height 才是 bug 源。
    /// </summary>
    private void ClampRootToWindow()
    {
        try
        {
            if (!double.IsNaN(RootGrid.Height))
                RootGrid.Height = double.NaN;
            NormalizeRootLayout();
        }
        catch { }
    }

    /// <summary>引导页当前可见时，让它重新按滚动区高度对齐居中容器。</summary>
    private void RelayoutGatePage()
    {
        try
        {
            if (GateFrame.Visibility == Visibility.Visible &&
                GateFrame.Content is ConnectionGatePage gp)
                gp.ForceRelayout();
        }
        catch { }
    }

    /// <summary>
    /// 把所有「骨架层」的 Composition 平移归零。CrossFade 反复把同一批元素当 incoming /
    /// outgoing 复用，任何一方残留位移都会让整层内容错位。
    ///
    /// ★ 只清 Translation，**绝不碰 Visual.Offset**：Offset 是 XAML 布局写入的元素
    ///   位置（NavView / GateFrame 在 Grid.Row=1，Offset.Y 就是标题栏 40px）。以前把
    ///   Offset 归零，等于把这些层搬到窗口左上角，正是「一进详情页就整体抬升」的根因。
    /// 不 StopAnimation，避免打断正在播放的淡入。
    /// </summary>
    private void ResetChromeVisuals()
    {
        try
        {
            // 只处理真正会被 CrossFade 当作 incoming/outgoing 的两层；
            // RootGrid / 标题栏 / 水波层从不做位移动画，不必给它们挂 Translation。
            AnimationHelper.ResetVisualTranslation(NavView);
            AnimationHelper.ResetVisualTranslation(GateFrame);
        }
        catch { }
    }

    /// <summary>
    /// 延迟两拍后校正一次根布局：第一拍等 Composition 动画/可见性切换触发的那次布局跑完，
    /// 第二拍处理它引起的二次重排。用于「引导页 ⇄ 主界面」这类切换后出现的
    /// 底部空白 / 内容整体上移。
    /// 三件事一起做：根层恢复自然 Stretch（不再写 Height）、骨架层 Translation 归零、
    /// 引导页自己重算 CenterHost.MinHeight。
    /// </summary>
    private void ScheduleLayoutFix()
    {
        try
        {
            this.DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
            {
                // 注意：投递到队列里的委托一旦抛异常就是「未处理异常」，会直接结束进程
                // （这类回调不在 XAML 事件栈上，App.UnhandledException 不一定拦得住）。
                // 所以每个回调内部都必须自己兜住。
                try
                {
                    NormalizeRootLayout();
                    ClampRootToWindow();
                    ResetChromeVisuals();
                    RelayoutGatePage();
                    this.DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
                    {
                        try
                        {
                            ClampRootToWindow();
                            ResetChromeVisuals();
                            RelayoutGatePage();
                            ScheduleTabsOffset();
                        }
                        catch (Exception ex) { App.Log("布局校正（第二拍）失败（忽略）: " + ex.Message); }
                    });
                }
                catch (Exception ex) { App.Log("布局校正（第一拍）失败（忽略）: " + ex.Message); }
            });
        }
        catch (Exception ex) { App.Log("投递布局校正失败（忽略）: " + ex.Message); }
    }

    /// <summary>窗口尺寸/位置变化后强制重排根布局，消除偶发的内容整体偏移 / 底部空白。</summary>
    private void MainWindow_AppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        try
        {
            // 只在尺寸真正变化时重排；隐藏/显示（收进托盘再恢复）时布局按旧尺寸算，
            // 强行重排反而会把错误尺寸固化。
            if (!args.DidSizeChange && !args.DidPositionChange) return;
            this.DispatcherQueue.TryEnqueue(() =>
            {
                NormalizeRootLayout();
                ScheduleLayoutFix();   // 尺寸变化后延迟两帧校正（先释放旧的强制高度再重算）
                ScheduleTabsOffset();
            });
        }
        catch { }
    }

    /// <summary>收回到系统托盘（窗口隐藏，轮询与工具进程继续在后台运行）。</summary>
    public void HideToTray()
    {
        if (_reallyExit || _exiting) return;
        try
        {
            this.AppWindow.Hide();

            // 只有点关闭按钮/收进托盘才提示后台运行；托盘/设置里的「退出程序」不会走这里，
            // 并且 HideToTray 入口已经挡掉 _reallyExit/_exiting，直接退出时不会弹这条提示。
            AppNotifier.SetBalloonDefault(null);
            AppNotifier.Show(L.T("Shell.TrayStillRunning", "iMag 仍在后台运行", "iMag is still running"),
                L.T("Shell.TrayClickToReturn", "点此返回窗口。", "Click to open the window."));
        }
        catch (Exception ex) { App.Log("收起到托盘失败（忽略）: " + ex.Message); }
    }

    /// <summary>从托盘 / 通知回到主界面。</summary>
    public void ShowFromTray()
    {
        try
        {
            // 窗口回来了：之后点气泡就是「回到主界面」，不再是退出
            AppNotifier.SetBalloonDefault(null);
            this.AppWindow.Show();
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            if (hwnd != IntPtr.Zero)
            {
                ShowWindow(hwnd, SW_RESTORE);
                SetForegroundWindow(hwnd);
            }
            this.Activate();
            NormalizeRootLayout();   // 从隐藏恢复时按当前窗口尺寸重排，避免错位/底部空白
            ScheduleLayoutFix();
        }
        catch (Exception ex) { App.Log("从托盘恢复窗口失败（忽略）: " + ex.Message); }
    }

    /// <summary>供设置页「退出程序」按钮调用：与托盘菜单的退出行为一致。</summary>
    public void ExitFromSettings() => ExitFromTray();

    private bool _exiting;   // 已经在退出流程里（防止重复进入）

    /// <summary>
    /// 托盘右键菜单 / 设置里的「退出程序」：真正退出（绕过收进托盘的拦截）。
    ///
    /// 这里不能只靠 <c>Window.Close()</c>：窗口被 <c>AppWindow.Hide()</c> 藏起来之后，
    /// Close() 在部分环境下（隐藏窗口 / 还有工具箱分离出来的窗口 / 原生线程未退）
    /// 并不会结束消息循环，表现就是「点了退出程序还在后台」。
    /// 因此加一道**退出看门狗**：3 秒后进程若还活着就直接结束，保证一定能退。
    /// </summary>
    private void ExitFromTray()
    {
        if (_exiting) return;
        _exiting = true;
        _reallyExit = true;
        App.Log("退出程序：彻底退出 iMag（不弹后台运行提示）");

        try { _pollTimer?.Stop(); } catch { }
        try { AppNotifier.SetBalloonDefault(null); } catch { }
        try { TrayIcon.Dispose(); } catch { }
        try { AppNotifier.Shutdown(); } catch { }
        try { MultiTaskManager.CloseAll(); } catch { }

        StartExitWatchdog();

        try { this.Close(); }
        catch (Exception ex)
        {
            App.Log("关闭窗口失败，改走 Application.Exit: " + ex.Message);
            try { Application.Current.Exit(); } catch { }
        }
    }

    /// <summary>
    /// 退出看门狗：3 秒后无条件结束进程。
    /// 只在 <see cref="ExitFromTray"/> 里启动 —— 正常关闭窗口的路径不会走到这里。
    /// 后台线程不能是前台线程，否则它本身又会阻止进程退出。
    /// </summary>
    private static void StartExitWatchdog()
    {
        try
        {
            var t = new System.Threading.Thread(() =>
            {
                try { System.Threading.Thread.Sleep(3000); } catch { }
                try
                {
                    App.Log("退出看门狗：窗口未能结束进程，强制退出");
                    Environment.Exit(0);
                }
                catch { }
            })
            { IsBackground = true, Name = "iMagExitWatchdog" };
            t.Start();
        }
        catch (Exception ex) { App.Log("启动退出看门狗失败（忽略）: " + ex.Message); }
    }

    // ---- 新设备通知 ----

    /// <summary>
    /// 检测到一台新设备（普通模式）：推一条「新设备连接」通知，每台设备只推一次。
    /// 机型或系统版本还没读出来时不推送、也不标记已通知，等后续轮询/详情读取补全模型后再弹。
    /// </summary>
    private void MaybeNotifyNewDevice(DeviceInfo d, string? productType = null, string? productVersion = null)
    {
        try
        {
            if (string.IsNullOrEmpty(d.Udid)) return;
            if (_notifiedUdid == d.Udid) return;

            var pt = !string.IsNullOrWhiteSpace(productType) ? productType!.Trim() : d.ProductType?.Trim();
            var verText = !string.IsNullOrWhiteSpace(productVersion) ? productVersion!.Trim() : d.ProductVersion?.Trim();
            if (string.IsNullOrWhiteSpace(pt) || string.IsNullOrWhiteSpace(verText)) return;

            var s = AppSettings.Instance;

            // 开关关着时不要把 UDID 记成「已推送」：用户在设置里打开开关后，
            // 下一次轮询就能收到，不必重新插拔设备。
            // 日志按 UDID 只记一次，否则每 1.5 秒一轮会把 diag.log 刷满。
            if (!s.DeviceNotifyEnabled || s.TrayMuted)
            {
                if (_notifySkipLogged != d.Udid)
                {
                    _notifySkipLogged = d.Udid;
                    App.Log(s.DeviceNotifyEnabled
                        ? "新设备通知跳过：托盘处于静音模式"
                        : "新设备通知跳过：设置里关闭了设备连接通知（设置 → 托盘）");
                }
                return;
            }

            _notifySkipLogged = null;
            var name = DeviceModelMap.Resolve(pt).Name;
            if (string.IsNullOrWhiteSpace(name)) name = pt;
            _notifiedUdid = d.Udid;

            if (!AppNotifier.Show(L.T("Shell.NewDevice", "新设备连接", "New device connected"), name + " | iOS " + verText))
                App.Log("新设备通知没有送达：" + (AppNotifier.LastError ?? "未知原因"));
        }
        catch (Exception ex) { App.Log("新设备通知失败（忽略）: " + ex.Message); }
    }

    /// <summary>「iPhone 15 Pro | iOS 17.0」这样的机型标签，未信任 / 精简页共用。</summary>
    private static string BuildDeviceLabel(DeviceInfo d)
    {
        var name = DeviceModelMap.Resolve(d.ProductType).Name;
        if (string.IsNullOrWhiteSpace(name)) name = d.ProductType ?? L.T("Common.IosDevice", "iOS 设备", "iOS device");
        if (string.IsNullOrWhiteSpace(d.ProductVersion)) return name;
        return name + " | iOS " + d.ProductVersion;
    }

    /// <summary>恢复 / DFU / pwnedDFU 模式：只显示机型 + 模式。</summary>
    private void MaybeNotifyRecovery(RecoveryDeviceInfo info)
    {
        try
        {
            var key = info.Ecid + "|" + info.Mode;
            if (_notifiedRecoveryKey == key) return;

            // 设备型号还没确定（本地板型表/缓存都认不出）时不要弹一个“未知机型”的通知；
            // 不写已通知标记，等型号后续能确定时再补。
            var model = ResolveRecoveryModel(info);
            if (string.IsNullOrWhiteSpace(model) ||
                model.StartsWith("未知机型", StringComparison.Ordinal))
                return;

            // 与普通设备一致：开关关着就不占位，打开后下一轮就能收到
            if (!AppSettings.Instance.DeviceNotifyEnabled || AppSettings.Instance.TrayMuted)
            {
                if (_notifySkipLogged != key)
                {
                    _notifySkipLogged = key;
                    App.Log("恢复模式通知跳过：通知开关关闭或托盘静音");
                }
                return;
            }

            _notifySkipLogged = null;
            var mode = string.IsNullOrWhiteSpace(info.ModeText)
                ? L.T("Shell.RecoveryMode", "恢复模式", "Recovery mode")
                : info.ModeText;
            _notifiedRecoveryKey = key;
            if (!AppNotifier.Show(L.T("Shell.NewDevice", "新设备连接", "New device connected"), model + " | " + mode))
                App.Log("恢复模式通知没有送达：" + (AppNotifier.LastError ?? "未知原因"));
        }
        catch (Exception ex) { App.Log("恢复模式通知失败（忽略）: " + ex.Message); }
    }

    // ---- 私信 / 好友申请 / 下载完成通知 ----

    /// <summary>
    /// 每 45 秒拉一次「有没有人给我发消息 / 发好友申请」，有新内容就弹一条系统通知。
    ///
    /// 首轮只建立基线：登录（或刚启动）时收件箱里本来就躺着历史未读，
    /// 全弹一遍等于刷屏，所以只记下当前最大 ID，之后比它新的才提示。
    /// </summary>
    private async System.Threading.Tasks.Task PollAccountNotificationsAsync()
    {
        if (_notifyPollBusy) return;
        if (!AppSettings.Instance.PrivacyAccepted) return;
        if (PolicyConsent.Blocking) return;
        if (!OnlineGate.Allowed) return;
        if (string.IsNullOrWhiteSpace(AppSettings.Instance.ApiBaseUrl)) return;

        var acc = AccountService.Instance;
        if (!acc.IsSignedIn)
        {
            // 换了账号要重建基线：否则新账号的历史未读会被当成「新消息」
            _notifyBaselineReady = false;
            return;
        }

        _notifyPollBusy = true;
        try
        {
            var (inbox, _) = await acc.GetInboxAsync();
            var notes = await acc.GetNotificationsAsync();

            int maxMsg = 0;
            foreach (var m in inbox) if (m.Id > maxMsg) maxMsg = m.Id;
            int maxNote = 0;
            foreach (var n in notes) if (n.Id > maxNote) maxNote = n.Id;

            if (!_notifyBaselineReady)
            {
                _notifyBaselineReady = true;
                _lastNotifiedMessageId = maxMsg;
                _lastNotifiedNoticeId = maxNote;
                App.Log($"消息通知基线：私信 #{maxMsg}，通知 #{maxNote}");
                return;
            }

            // ---- 私信：多条合并成一条，只摘最新的正文 ----
            AccountService.MessageItem? newest = null;
            int freshMsgs = 0;
            bool anyNewMsg = false;
            foreach (var m in inbox)
            {
                if (m.Id <= _lastNotifiedMessageId) continue;
                anyNewMsg = true;
                if (m.Read) continue;   // 别的设备上读过就不打扰
                freshMsgs++;
                if (newest == null || m.Id > newest.Id) newest = m;
            }
            if (anyNewMsg) _lastNotifiedMessageId = maxMsg;
            if (freshMsgs > 0 && newest != null)
            {
                var title = freshMsgs == 1
                    ? L.F("Shell.NewMessage", "{0} 发来消息", "New message from {0}", newest.FromName)
                    : L.F("Shell.NewMessages", "收到 {0} 条新消息", "{0} new messages", freshMsgs);
                AppNotifier.Show(title, Preview(newest.Content, 90), OpenFriendsFromNotification);
            }

            // ---- 好友申请 / 申请通过 ----
            AppNotification? newestNote = null;
            int freshNotes = 0;
            bool anyNewNote = false;
            foreach (var n in notes)
            {
                if (n.Read || n.Id <= _lastNotifiedNoticeId) continue;
                anyNewNote = true;
                // 只有好友相关才弹；以后新增的通知类型只推进游标，不打扰用户
                if (n.Type != "friend_request" && n.Type != "friend_accepted") continue;
                freshNotes++;
                if (newestNote == null || n.Id > newestNote.Id) newestNote = n;
            }
            if (anyNewNote) _lastNotifiedNoticeId = maxNote;
            if (freshNotes > 0 && newestNote != null)
            {
                var who = PayloadText(newestNote, "fromName");
                if (string.IsNullOrWhiteSpace(who)) who = PayloadText(newestNote, "from");
                bool accepted = newestNote.Type == "friend_accepted";

                var title = accepted
                    ? L.T("Shell.FriendAccepted", "好友申请已通过", "Friend request accepted")
                    : L.T("Shell.FriendRequest", "新的好友申请", "New friend request");
                var leave = accepted ? "" : Preview(PayloadText(newestNote, "message"), 70);
                var body = freshNotes > 1
                    ? L.F("Shell.FriendNotesMany", "有 {0} 条好友相关通知，点这里查看。", "{0} friend notifications. Click to view.", freshNotes)
                    : string.IsNullOrWhiteSpace(who)
                        ? L.T("Shell.FriendNotesOpen", "点这里打开好友中心。", "Click to open the friends hub.")
                        : !string.IsNullOrWhiteSpace(leave)
                            ? who + "：" + leave
                            : accepted
                                ? L.F("Shell.FriendAcceptedBy", "{0} 通过了你的好友申请。", "{0} accepted your friend request.", who)
                                : L.F("Shell.FriendRequestBy", "{0} 想加你为好友。", "{0} wants to add you as a friend.", who);
                AppNotifier.Show(title, body, OpenFriendsFromNotification);
            }
        }
        catch (Exception ex) { App.Log("检查新消息失败（忽略）: " + ex.Message); }
        finally { _notifyPollBusy = false; }
    }

    /// <summary>从通知 payload 里取一个字符串字段（payload 结构由服务端决定，取不到就当空）。</summary>
    private static string PayloadText(AppNotification note, string key)
    {
        try
        {
            if (note.Payload.TryGetValue(key, out var v) &&
                v.ValueKind == System.Text.Json.JsonValueKind.String)
                return v.GetString() ?? "";
        }
        catch { }
        return "";
    }

    /// <summary>通知正文只留一行：换行会被系统通知吞成空白，太长则截断。</summary>
    private static string Preview(string? text, int max)
    {
        var v = (text ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (v.Length <= max) return v;
        return v[..(max - 1)] + "…";
    }

    /// <summary>点消息 / 好友申请通知：回到主窗口并直接进好友中心。</summary>
    private void OpenFriendsFromNotification()
    {
        try
        {
            ShowFromTray();
            OpenAccount();
            this.DispatcherQueue.TryEnqueue(() =>
            {
                try { ContentFrame?.Navigate(typeof(FriendsPage)); }
                catch (Exception ex) { App.Log("打开好友页失败（忽略）: " + ex.Message); }
            });
        }
        catch (Exception ex) { App.Log("从通知打开好友页失败（忽略）: " + ex.Message); }
    }

    /// <summary>固件下载完成：推一条通知，点它打开「下载」页。</summary>
    private void OnDownloadCompleted(DownloadTask task)
    {
        try
        {
            // 事件可能来自下载线程，通知里的点击动作要回 UI 线程跑
            this.DispatcherQueue.TryEnqueue(() =>
            {
                AppNotifier.Show(L.T("Shell.DownloadDone", "固件下载完成", "Firmware downloaded"),
                    task.FileName + " | " + task.SizeText,
                    OpenDownloadFromNotification);
            });
        }
        catch (Exception ex) { App.Log("下载完成通知失败（忽略）: " + ex.Message); }
    }

    /// <summary>点下载完成通知：回到主窗口并打开「下载任务」工具。</summary>
    private void OpenDownloadFromNotification()
    {
        try
        {
            ShowFromTray();
            // 没设备时主界面被引导页盖住，直接开工具会「开了但看不见」
            if (GateFrame.Visibility == Visibility.Visible && NavView.Visibility != Visibility.Visible)
            {
                AnimationHelper.SettleOpacity(NavView);
                AnimationHelper.SettleOpacity(ContentFrame);
                AnimationHelper.SettleOpacity(GateFrame);
                GateFrame.Visibility = Visibility.Collapsed;
                NavView.Visibility = Visibility.Visible;
            }
            OpenToolById("download");
        }
        catch (Exception ex) { App.Log("从通知打开下载页失败（忽略）: " + ex.Message); }
    }

    /// <summary>
    /// 首次启动：先征得隐私政策 / 用户协议同意，再执行联网同步 / 更新检查；
    /// 已经同意过但政策版本变了的，整页要求重新确认（不同意就退出）。
    /// </summary>
    private async Task FirstRunThenStartupAsync()
    {
        try
        {
            var s = AppSettings.Instance;
            bool justConsented = false;

            if (!s.PrivacyAccepted)
            {
                // ★ 未同意之前：整窗遮罩 + PollAsync 早退，既不枚举设备也不上传任何东西
                StartupOverlay.Visibility = Visibility.Visible;
                bool accepted = await FirstRun.RunConsentAsync();
                if (!accepted)
                {
                    App.Log("用户不同意隐私政策与用户协议：退出应用（未连接设备、未上传任何内容）");
                    try { Application.Current.Exit(); } catch { }
                    return;
                }

                s.PrivacyAccepted = true;
                // 立刻把两个引导标记写进设置：否则「已同意 + 没有引导键」会被启动时的
                // 老用户迁移逻辑当成升级用户，引导就再也不会出现
                s.SeedOnboardingFlags();
                // 首次同意看到的就是当前内置版本，记下来作为「已确认版本」
                PolicyConsent.AcceptCurrent();
                justConsented = true;
                App.Log("已同意隐私政策与用户协议，开始设备轮询");
                _ = PollAsync();   // 同意后才允许第一次设备检测
            }

            // ★ 政策更新闸门：用户协议 / 隐私政策版本一变，更新后的首次启动必须像首次安装
            //   一样重新确认；不同意就退出。刚完成首次同意时跳过（刚才看的就是当前版本）。
            if (!justConsented && !await EnsurePolicyConsentAsync())
            {
                App.Log("用户不同意更新后的政策：退出应用");
                try { Application.Current.Exit(); } catch { }
                return;
            }

            // AccountService.Init() 在政策待确认时跳过了 /me 校验，这里补一次
            if (AccountService.Instance.IsSignedIn && !PolicyConsent.Blocking)
                _ = AccountService.Instance.RevalidateAsync();

            // 本版本新功能只给「更新前就已经用过」的用户看，首次安装有新手引导，不必重复
            bool returningUser = s.StartupGuideDone;

            await RunGuideFlowAsync();

            if (!justConsented && returningUser)
                await ShowWhatsNewIfNeededAsync();

            // 系统语言不是中文且已适配：问一次要不要切过去（本版本新增的适配提示）
            await MaybePromptLanguageAsync();

            _ = StartupTasksAsync();
        }
        catch (Exception ex)
        {
            App.Log("首次启动流程失败（忽略）: " + ex);
            try { StartupOverlay.Visibility = Visibility.Collapsed; } catch { }
            _ = StartupTasksAsync();
        }
    }

    /// <summary>
    /// 政策更新确认。返回 false 表示用户选择「不同意并退出」，调用方应结束应用。
    /// 需要的版本由内置正文 / 本地缓存 / 服务器三者取最新；确认前
    /// <see cref="PolicyConsent.Blocking"/> 为 true，设备轮询与联网任务都会暂停。
    /// </summary>
    private async Task<bool> EnsurePolicyConsentAsync()
    {
        string version;
        try
        {
            // 最多等 2.6 秒拿服务器版本；拿不到就用本地 / 缓存判断，绝不卡住启动
            version = await PolicyConsent.ResolveAsync(TimeSpan.FromMilliseconds(2600));
        }
        catch (Exception ex)
        {
            App.Log("政策版本检查失败（按本地版本继续）: " + ex);
            version = PolicyConsent.EffectiveVersion;
        }

        if (!PolicyConsent.NeedsConsent)
        {
            App.Log($"政策版本一致（{version}），无需重新确认");
            return true;
        }

        App.Log($"政策已更新到 {version}（已确认版本 {PolicyConsent.AcceptedVersion}），要求重新确认");
        StartupOverlay.Visibility = Visibility.Visible;
        FirstRun.Visibility = Visibility.Collapsed;
        Onboarding.Visibility = Visibility.Collapsed;
        PolicyUpdate.Visibility = Visibility.Visible;

        bool accepted = false;
        try
        {
            accepted = await PolicyUpdate.RunAsync(version);
        }
        finally
        {
            PolicyUpdate.Visibility = Visibility.Collapsed;
        }

        if (!accepted) return false;

        PolicyConsent.AcceptCurrent();
        StartupOverlay.Visibility = Visibility.Collapsed;
        return true;
    }

    /// <summary>
    /// 更新后的首次启动展示「本版本新功能」。
    /// 只对已登录 + 令牌未被拒 + 后台授予开发者权限的账号显示；
    /// 不满足条件时不写标记，等这个账号下次以开发者身份启动时再出现。
    /// </summary>
    private async Task ShowWhatsNewIfNeededAsync()
    {
        try
        {
            var s = AppSettings.Instance;
            if (!Helpers.DeveloperAccess.Allowed)
            {
                App.Log("本版本新功能：当前账号不是已授权的开发者，跳过");
                return;
            }
            if (string.Equals(s.WhatsNewSeenVersion, Pages.WhatsNewPage.Version, StringComparison.Ordinal))
                return;

            App.Log("显示本版本新功能（" + Pages.WhatsNewPage.Version + "）");
            StartupOverlay.Visibility = Visibility.Visible;
            FirstRun.Visibility = Visibility.Collapsed;
            Onboarding.Visibility = Visibility.Collapsed;
            WhatsNew.Visibility = Visibility.Visible;

            try { await WhatsNew.RunAsync(); }
            finally { WhatsNew.Visibility = Visibility.Collapsed; }

            s.WhatsNewSeenVersion = Pages.WhatsNewPage.Version;
            StartupOverlay.Visibility = Visibility.Collapsed;
        }
        catch (Exception ex)
        {
            App.Log("显示本版本新功能失败（忽略）: " + ex);
            try
            {
                WhatsNew.Visibility = Visibility.Collapsed;
                StartupOverlay.Visibility = Visibility.Collapsed;
            }
            catch { }
        }
    }

    /// <summary>
    /// 新手引导 + 登录 / 注册引导（开发人员选项里的「重来一次」也走这里）。
    /// 两步各有独立的持久化标记：已经处理过的直接跳过，所以第二次启动不会再出现。
    ///
    /// 注意顺序：新手引导 → 独立的登录 / 注册页（只有登录、注册，没有边栏）→
    /// 「大功告成」页 → 收起遮罩，这时才露出连接设备引导页或主界面。
    /// </summary>
    public async Task RunGuideFlowAsync(bool forceAuth = false)
    {
        if (_guideFlowRunning) return;
        _guideFlowRunning = true;
        try
        {
            var s = AppSettings.Instance;

            if (!s.StartupGuideDone)
            {
                FirstRun.Visibility = Visibility.Visible;
                Onboarding.Visibility = Visibility.Collapsed;
                StartupOverlay.Visibility = Visibility.Visible;
                await FirstRun.RunGuideAsync();
                s.StartupGuideDone = true;
                App.Log("新手引导结束");
            }

            if (!s.PassportPromptDone || forceAuth)
            {
                if (AccountService.Instance.IsSignedIn && !forceAuth)
                {
                    // 已经登录了就没必要再问
                    s.PassportPromptDone = true;
                }
                else
                {
                    // 先把子面板切好再显示遮罩，避免中间闪一帧空白
                    FirstRun.Reset();
                    FirstRun.Visibility = Visibility.Collapsed;
                    Onboarding.Visibility = Visibility.Visible;
                    StartupOverlay.Visibility = Visibility.Visible;
                    try
                    {
                        var result = await Onboarding.RunAsync();
                        App.Log("登录 / 注册引导结束: " + result);
                    }
                    finally
                    {
                        // 大功告成页或跳过都算处理完，收起并恢复初始状态（重播时还会再用）
                        Onboarding.Visibility = Visibility.Collapsed;
                        Onboarding.Reset();
                        FirstRun.Visibility = Visibility.Visible;
                    }
                    s.PassportPromptDone = true;
                }
            }

            FirstRun.Reset();
            StartupOverlay.Visibility = Visibility.Collapsed;
        }
        catch (Exception ex)
        {
            App.Log("新手引导失败（忽略）: " + ex.Message);
            try
            {
                Onboarding.Visibility = Visibility.Collapsed;
                FirstRun.Visibility = Visibility.Visible;
                StartupOverlay.Visibility = Visibility.Collapsed;
            }
            catch { }
        }
        finally
        {
            _guideFlowRunning = false;
        }
    }

    /// <summary>开发人员选项 →「重来一次新手引导」：清掉两个标记后重新播放（已登录也会展示登录页，方便检查文案）。</summary>
    public void ReplayStartupGuide()
    {
        var s = AppSettings.Instance;
        s.StartupGuideDone = false;
        s.PassportPromptDone = false;
        _ = RunGuideFlowAsync(forceAuth: true);
    }

    /// <summary>
    /// 启动后的「一次性」远程任务：同步设备配置（合并进内置映射）、检查更新并弹窗。
    /// 全部吞掉异常，保证联网/服务器异常不影响主流程。
    /// </summary>
    private async Task StartupTasksAsync()
    {
        if (_startupTasksDone) return;
        _startupTasksDone = true;
        // 兜底：未同意隐私政策时绝不联网（正常流程里这里根本走不到）
        if (!AppSettings.Instance.PrivacyAccepted) { App.Log("未同意隐私政策：跳过启动远程任务"); return; }
        // 政策更新后还没确认：先不联网，等确认页点「同意并继续」
        if (PolicyConsent.Blocking) { App.Log("政策待确认：跳过启动远程任务"); return; }
        if (!OnlineGate.Allowed) { App.Log("账号已封禁：跳过启动远程任务"); return; }
        try
        {
            // 语言调查 + 公告：静默/轻量，与设备配置同步并行
            _ = TelemetryService.ReportLanguageAsync();
            _ = CheckAnnouncementsAsync();

            // 插件（imagxhci）：首次铺内置包；已安装则静默检查服务器最新版并自动更新
            _ = PluginManager.AutoProvisionAsync();

            // 第三方插件：已安装的插件到插件平台（api/plugins?action=index）静默检查更新
            _ = PluginManager.CheckStoreUpdatesAsync();

            if (AppSettings.Instance.AutoSyncDeviceConfig)
                await RemoteConfig.SyncDeviceConfigAsync();

            // 商店版也检查版本：自建服务器只用来「有没有新版本」，
            // 具体安装交给 Microsoft Store（弹窗按钮会换成商店入口）。
            if (AppSettings.Instance.AutoCheckUpdate)
            {
                var summary = await RemoteConfig.CheckUpdateAsync(BuildVersion.Version);
                if (summary.Status == UpdateCheckStatus.UpdateAvailable && summary.Info != null
                    && summary.Info.Version != AppSettings.Instance.SkipUpdateVersion)
                    this.DispatcherQueue.TryEnqueue(() => ShowUpdateDialog(summary.Info));
            }

            // 政策正文由 PolicyConsent 在启动闸门里同步（更新后的首次启动要求重新确认），
            // 这里不再单独检查，避免同一份政策被提示两次。
        }
        catch (Exception ex)
        {
            App.Log("启动远程同步失败（忽略）: " + ex.Message);
        }
    }

    /// <summary>
    /// 拉取未读公告，每次启动只弹最新一条（其余下次启动继续弹），
    /// 点掉后才标记已读，避免用户没看到就永远错过。
    /// </summary>
    private async Task CheckAnnouncementsAsync()
    {
        try
        {
            var items = await AnnouncementsService.FetchUnreadAsync();
            if (items.Count == 0) return;
            var item = items[0];
            this.DispatcherQueue.TryEnqueue(() => _ = ShowAnnouncementAsync(item));
        }
        catch (Exception ex)
        {
            App.Log("公告检查失败（忽略）: " + ex.Message);
        }
    }

    private async Task ShowAnnouncementAsync(AnnouncementsService.Item item)
    {
        try
        {
            var dialog = new AppDialogContent
            {
                RequestedTheme = Helpers.ThemeHelper.DialogTheme(),
                Title = item.Title,
                Content = string.IsNullOrWhiteSpace(item.Body) ? "" : item.Body,
                CloseButtonText = L.T("Shell.Announcement.Close", "知道了", "Got it"),
                XamlRoot = this.Content.XamlRoot
            };
            await dialog.ShowAsync();
        }
        catch (Exception ex)
        {
            App.Log("公告弹窗失败（忽略）: " + ex.Message);
        }
        finally
        {
            AnnouncementsService.MarkRead(item.Id);
        }
    }

    private async void ShowUpdateDialog(UpdateInfo info)
    {
        var stack = new StackPanel { Spacing = 10 };

        stack.Children.Add(new TextBlock
        {
            Text = L.F("Shell.Update.Found",
                       "发现新版本 {0}{1}",
                       "Version {0} is available{1}",
                       info.Version,
                       info.Mandatory ? L.T("Shell.Update.Soon", "（建议尽快更新）", " (update soon)") : ""),
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            FontSize = 16
        });
        stack.Children.Add(new TextBlock
        {
            Text = L.T("Shell.Update.Changelog", "更新日志", "What's new"),
            FontSize = 13,
            Opacity = 0.8
        });

        if (!string.IsNullOrWhiteSpace(info.ReleaseDate))
        {
            stack.Children.Add(new TextBlock
            {
                Text = L.F("Shell.Update.ReleaseDate", "发布日期：{0}", "Released: {0}", info.ReleaseDate),
                FontSize = 12,
                Opacity = 0.7
            });
        }

        var changelog = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(info.Changelog)
                ? L.T("Shell.Update.NoChangelog", "（无）", "(none)")
                : info.Changelog,
            TextWrapping = TextWrapping.Wrap
        };
        stack.Children.Add(new ScrollViewer
        {
            Content = changelog,
            MaxHeight = 260,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        });

        // 商店版不能自建下载安装：主按钮直接变成商店入口，
        // 用户点一下落到详情页的「更新」上，比让人找商店快得多。
        bool packaged = AppEnvironment.IsPackaged;

        var dialog = new AppDialogContent
        {
            RequestedTheme = global::iMag.Helpers.ThemeHelper.DialogTheme(),
            Title = L.T("Shell.Update.Title", "iMag 更新", "iMag update"),
            Content = stack,
            CloseButtonText = L.T("Shell.Update.Later", "稍后", "Later"),
            PrimaryButtonText = packaged
                ? L.T("Shell.Update.OpenStore", "去 Microsoft Store 更新", "Update in Microsoft Store")
                : L.T("Shell.Update.Download", "前往下载", "Go to download"),
            XamlRoot = this.Content.XamlRoot
        };

        var result = await dialog.ShowAsync();
        if (result != ContentDialogResult.Primary) return;

        if (packaged)
        {
            await AppEnvironment.OpenStorePageAsync();
            return;
        }

        if (!string.IsNullOrWhiteSpace(info.DownloadUrl))
        {
            try { await Windows.System.Launcher.LaunchUriAsync(new Uri(info.DownloadUrl)); }
            catch (Exception ex) { App.Log("打开下载链接失败: " + ex.Message); }
        }
    }

        private void MainWindow_Closed(object sender, WindowEventArgs args)
        {
        _windowClosed = true;
        if (_usbWatcher != null)
        {
            try { _usbWatcher.Stop(); } catch { }
            _usbWatcher.Added -= OnUsbDeviceAdded;
            _usbWatcher.Updated -= OnUsbDeviceUpdated;
            _usbWatcher.Removed -= OnUsbDeviceRemoved;
            _usbWatcher = null;
        }
        _pollTimer?.Stop();
        _recoveryWatchdogTimer?.Stop();
        _accountCheckTimer?.Stop();
        _pingTimer?.Stop();
        _messageNotifyTimer?.Stop();
        _badgeTimer?.Stop();
            _badgeBlink?.Stop();
            // 窗口关了就没人处理通知了，先摘掉下载完成订阅
            try { DownloadManager.OneCompleted -= OnDownloadCompleted; } catch { }
            // 关闭窗口时停止所有工具后台进程（尤其是 idevicesyslog），避免残留子进程
            try { MultiTaskManager.CloseAll(); } catch { }
            // 托盘 / 通知：不留图标在任务栏，也不给后续启动留脏注册
            try { TrayIcon.Dispose(); } catch { }
            try { AppNotifier.Shutdown(); } catch { }
            try { this.AppWindow.Closing -= MainWindow_Closing; } catch { }
        try { this.AppWindow.Changed -= MainWindow_AppWindowChanged; } catch { }
        // 关闭时把 DWM 模糊关掉，避免残留的窗口效果影响后续窗口
        try { WindowTransparency.Apply(WinRT.Interop.WindowNative.GetWindowHandle(this), 0, AppSettings.Instance.Theme); } catch { }
        StopBackdropWatchdog();
        try { _acrylic?.Dispose(); } catch { /* 释放异常忽略 */ }
        try { WindowDragDropBridge.Detach(); } catch { /* 恢复原窗口过程，失败无所谓 */ }
            _acrylic = null;
            _backdropConfig = null;
            AppSettings.Instance.PropertyChanged -= OnSettingsChanged;
            App.SelectedDeviceChanged -= OnGlobalDeviceChanged;
            App.SelectedDeviceConnectionChanged -= ApplyDeviceCapabilityUi;
            App.SelectedDeviceActivationChanged -= ApplyDeviceCapabilityUi;
            SshSessions.Changed -= OnSshSessionsChanged;
            try { AccountService.Instance.Changed -= OnAccountChanged; } catch { }
            try { AccountService.Instance.TokenStateChanged -= OnTokenStateChanged; } catch { }
        try { OnlineGate.Changed -= OnOnlineGateChanged; } catch { }
        }

        /// <summary>
        /// 供引导页的“重新检测”按钮调用。
        /// </summary>
        public async Task RetryDetection()
        {
            // 用户可能刚在设备上点了“信任”：清掉缓存，并放弃可能卡住的旧轮询/检测
            _trustCheckedUdid = null;
            _trustRejectedUdid = null;
            _trustGeneration++;
            _pollGeneration++;
            _polling = false;
            _trustChecking = false;
            await RunTrustCheckAsync();
        }

        /// <summary>
        /// 独立的一次信任检测（不经过 PollAsync 的 _polling 闸门）。
        /// 用代际令牌丢弃旧结果，避免“点重试后旧任务把状态又写回未信任”。
        /// </summary>
        private async Task RunTrustCheckAsync()
        {
            int gen = _trustGeneration;
            try
            {
                var devices = await Task.Run(() => _deviceService.GetDevices());
                SyncAccountReported(devices.Select(d => d.Udid ?? ""));
                var first = devices.FirstOrDefault();
                if (first == null)
                {
                    ClearAccountReported();
                    this.DispatcherQueue.TryEnqueue(() => UpdateUi(false, false));
                    return;
                }

                // 用户主动点「重新检测」：允许配对（会让设备重新弹「信任此电脑」）
                // 信任检查走快速路径：先拿到信任/解锁状态；完整详情由设备信息页按需加载。
                var details = await Task.Run(() =>
                    _deviceService.GetDeviceDetails(first.Udid, true, null, fastTrust: true));
                if (gen != _trustGeneration) return; // 期间又点了一次重试，丢弃旧结果

                var trust = details?.Trust ?? TrustResult.Unknown("详情读取失败");
                trust = StabilizeTransientTrust(trust, out bool retrySoon);
                bool trusted = trust.Trusted;
                _deviceTrusted = trusted;
                _lastTrust = trust;
                _lastTrustAt = retrySoon ? DateTime.MinValue : DateTime.UtcNow;
                _lastTrustUdid = first.Udid;
                _trustPairAttemptedUdid = retrySoon ? null : first.Udid;
                if (retrySoon) _lastPairAttemptAt = DateTime.MinValue;
                _trustCheckedUdid = trusted ? first.Udid : null;
                ReportDeviceToAccount(details, first.Udid, first.ProductType, first.ProductVersion);
                MaybeNotifyNewDevice(first, details?.ProductType, details?.ProductVersion);
                // 记下 ECID → iOS 版本（恢复/DFU 模式下 irecovery 读不到 iOS 版本时用它兜底）
                DeviceIosCache.RememberNormal(details?.Ecid,
                    details?.ProductVersion ?? first.ProductVersion, details?.BuildVersion,
                    details?.FirmwareVersion, details?.ProductType ?? first.ProductType);
                // 正常模式能读到 iBoot：上报给服务器，汇总成「iBoot → iOS」对照表
                if (trusted) IbootMapService.Report(details);
                App.Log("重试信任检测: UDID=" + first.Udid +
                        " 状态=" + trust.State +
                        (string.IsNullOrWhiteSpace(trust.Detail) ? "" : "（" + trust.Detail + "）") +
                        " Serial=" + (string.IsNullOrWhiteSpace(details?.SerialNumber) ? "空" : "有") +
                        " Model=" + (string.IsNullOrWhiteSpace(details?.ModelNumber) ? "空" : "有") +
                        " → " + (trusted ? "已信任" : "未信任"));
                this.DispatcherQueue.TryEnqueue(() =>
                {
                    if (gen != _trustGeneration) return;
                    App.RefreshSelectedDeviceConnection();   // 已配对设备可能直接以 Wi-Fi 出现
                    if (!string.IsNullOrWhiteSpace(details?.ActivationState))
                        App.SetSelectedDeviceActivated(!DeviceActivation.IsUnactivated(details!.ActivationState));
                    UpdateUi(true, trusted);
                });
            }
            catch (Exception ex)
            {
                App.Log("重试信任检测失败: " + ex.Message);
                this.DispatcherQueue.TryEnqueue(() =>
                {
                    if (gen != _trustGeneration) return;
                    UpdateUi(true, false);
                });
            }
        }

        /// <summary>
        /// 信任探测的瞬时失败（例如配对刚完成时 USB 重置导致的 MuxError）不要立刻把界面
        /// 降成“无法读取设备信任状态”。连续两次以内保留上一个确定状态；第三次仍失败才如实显示。
        /// </summary>
        private TrustResult StabilizeTransientTrust(TrustResult trust, out bool retrySoon)
        {
            retrySoon = false;
            if (trust.State != DeviceTrustState.Unknown)
            {
                _transientTrustMisses = 0;
                return trust;
            }

            // 设备断开/重连后不沿用上一次连接的计数。
            if (_lastTrust == null) _transientTrustMisses = 0;
            _transientTrustMisses++;

            var previous = _lastTrust;
            if (previous != null &&
                previous.State != DeviceTrustState.Unknown &&
                _transientTrustMisses <= 2)
            {
                // 上一轮是 Waiting/DeviceLocked/Trusted 等确定状态：保持原界面，
                // 并允许下一轮更快复查（MuxError 往往意味着配对已经接近完成）。
                retrySoon = true;
                return previous;
            }
            return trust;
        }

        /// <summary>
        /// 未信任时多久自动复查一次。
        /// 设备锁屏 / 等待点信任要密一点（用户可能刚解锁、刚点完），
        /// 已被拒绝的场景重试没有意义，放慢到 20 秒只做状态兜底。
        /// </summary>
        private bool ShouldRecheckTrust()
        {
            if (_lastTrust == null) return true;
            double seconds = _lastTrust.State switch
            {
                DeviceTrustState.HostRejected => 20,
                DeviceTrustState.Unknown => 6,
                // 锁屏是最容易变化的状态（用户解锁就能过），查得勤一点：
                // 静默探测不弹任何东西，代价只是一次 lockdown 连接。
                DeviceTrustState.DeviceLocked => 2,
                _ => 3,
            };
            return (DateTime.UtcNow - _lastTrustAt).TotalSeconds >= seconds;
        }

        /// <summary>用户在引导页选择“没有这个选项”：标记该设备，避免反复弹提示，直到重新插拔。</summary>
        public void MarkTrustMissing()
        {
            _trustRejectedUdid = _lastTrustUdid ?? _trustCheckedUdid;
            _deviceTrusted = false;
            // 进入「信任精简模式」：只显示设备型号 / iOS 版本 / ECID / UDID（读不到就显示「—」）
            _ = EnterTrustLimitedModeAsync();
        }

        /// <summary>
        /// 采集未信任设备能读到的基础信息，然后切到信任精简模式。
        /// 采集放在后台线程（原生 lockdown 调用不可在 UI 线程做）。
        /// </summary>
        private async Task EnterTrustLimitedModeAsync()
        {
            string? udid = _lastTrustUdid ?? _trustCheckedUdid ?? _trustRejectedUdid;
            LimitedDeviceInfo? collected = null;
            try
            {
                // 信任检测抛异常时 _trustCheckedUdid 可能为空：现场再列一次设备拿 UDID
                if (string.IsNullOrEmpty(udid))
                    udid = await Task.Run(() => _deviceService.GetDevices().FirstOrDefault()?.Udid);
                if (string.IsNullOrEmpty(udid)) return;   // 此刻没有设备，不进入精简模式

                collected = await Task.Run(() => _deviceService.GetLimitedInfo(udid!));
            }
            catch (Exception ex)
            {
                App.Log("读取精简设备信息失败: " + ex.Message);
            }

            var info = collected ?? new LimitedDeviceInfo
            {
                Kind = LimitedModeKind.Untrusted,
                Udid = udid ?? "—",
                ModeText = "设备未信任",
                ModeHint = "无法读取设备信息，请在设备上点\"信任\"。"
            };
            this.DispatcherQueue.TryEnqueue(() =>
            {
                // 采集期间可能已经信任成功了：交给 UpdateUi 正常进入主界面
                if (_deviceTrusted) return;
                ShowTrustLimitedMode(info);
            });
        }

        /// <summary>
        /// 进入「设备未信任」精简模式。恢复 / DFU / pwnedDFU 也走同一套边栏与页面（见 ShowLimitedMode）。
        /// </summary>
        private void ShowTrustLimitedMode(LimitedDeviceInfo info)
        {
            _trustLimitedMode = true;
            _hasDevice = true;      // 有设备，只是未信任
            _uiTrusted = false;
            ShowLimitedMode(info);
        }

        /// <summary>
        /// 精简模式的统一外壳（恢复 / DFU / pwnedDFU / 未信任 共用）：
        /// 未信任只保留「设备信息」「刷机」；恢复 / DFU / pwnedDFU 另外显示
        /// 「工具箱」「多任务」「下载」（Pwn / Ramdisk / 下载任务从这里进入）。
        /// 顶部账户按钮与底部设备切换器保持与正常模式一致，
        /// 自动切换时可在 preserveCurrentPage 下保留用户当前停留的非设备页；其余情况默认停在设备信息页。
        /// </summary>
        private void ShowLimitedMode(LimitedDeviceInfo info, bool preserveCurrentPage = false)
        {
            _limitedInfo = info;
            // 恢复 / DFU 设备一定是 USB；不要让上一台 Wi-Fi 设备留下的 4 秒轮询间隔拖慢拔线检测。
            if (_recoveryMode && _pollTimer != null)
                _pollTimer.Interval = TimeSpan.FromMilliseconds(1500);

            var currentTag = (NavView.SelectedItem as NavigationViewItem)?.Tag?.ToString();
            foreach (var it in NavView.MenuItems)
            {
                if (it is not NavigationViewItem ni) continue;
                var tag = ni.Tag?.ToString();
                bool keep = tag is "Devices" or "Flash" ||
                            (_recoveryMode && (tag is "Toolbox" or "MultiTask")) ||
                            (preserveCurrentPage &&
                             string.Equals(tag, currentTag, StringComparison.Ordinal));
                ni.Visibility = keep ? Visibility.Visible : Visibility.Collapsed;
            }
            // 恢复模式下入口已显示，确保不会被上一台 Wi-Fi 设备的限制状态置灰。
            if (_recoveryMode)
            {
                if (ToolboxNavItem != null) ToolboxNavItem.IsEnabled = true;
                if (MultiTaskNavItem != null) MultiTaskNavItem.IsEnabled = true;
            }
            foreach (var it in NavView.FooterMenuItems)
                if (it is NavigationViewItem ni) ni.Visibility = Visibility.Visible;

            if (SettingsNavItem != null) SettingsNavItem.Visibility = Visibility.Visible;
            if (DownloadNavItem != null)
                DownloadNavItem.Visibility = _recoveryMode ? Visibility.Visible : Visibility.Collapsed;
            // 账户按钮 / 设备切换器：以前在精简模式下被强制隐藏，这是 bug —— 这里按正常规则显示
            // 账户（登录/退出）入口必须常显：开发者模式的准入规则是「登录 + 后台授权」，
            // 若再把登录入口收进开发者模式，新用户永远登录不了、老用户也退不出去（死锁）。
            if (AccountButton != null) AccountButton.Visibility = Visibility.Visible;
            if (_accountMenuItem != null) _accountMenuItem.Visibility = Visibility.Visible;
            if (DevicePickerFooter != null) DevicePickerFooter.Visibility = Visibility.Visible;

            NavView.Visibility = Visibility.Visible;
            if (GateFrame.Visibility == Visibility.Visible)
                AnimationHelper.CrossFade(NavView, GateFrame, AppSettings.Instance.ReduceEffects);
            else
                GateFrame.Visibility = Visibility.Collapsed;

            if (!preserveCurrentPage)
            {
                // 默认选中「设备信息」，并导航到精简信息页
                SelectSidebarItem("Devices");
                NavigateLimitedPage(info);
                UpdateTitleBarTabs("Devices");
            }
            else
            {
                App.Log("精简模式：自动设备切换，保留当前页面 " +
                    (ContentFrame.Content?.GetType().Name ?? "（无）"));
            }
            UpdateTitleBarPassthrough();

            // 精简模式下列出所有普通设备 + 当前恢复设备，用户可以用底部设备切换器自由切换
            _ = RefreshSidebarDevicesAsync();

            ScheduleLayoutFix();   // 引导页 ⇄ 精简界面切换后校正根布局
            QueueBackdropRefresh(); // 精简界面（恢复出厂 / 未信任）整层覆盖后重挂背景材质
        }

        private void NavigateLimitedPage(LimitedDeviceInfo? info)
        {
            // 引导进行中不跳转：iBSS/iBEC 阶段设备会反复重枚举，
            // 一跳走用户就看不见工具页的日志，没法判断卡在哪一步。
            if (iMag.Services.RamdiskBoot.IsBooting) return;

            // 刚引导完 ramdisk：设备会以恢复模式枚举，但那是我们的临时系统，
            // 不是用户要救的设备。走 DFU/Ramdisk 那页，保留边栏（工具箱/多任务）。
            if (iMag.Services.RamdiskBoot.LastBootAt is { } bootedAt
                && DateTimeOffset.Now - bootedAt < TimeSpan.FromHours(2))
            {
                iMag.Pages.DfuModePage.RamdiskMode = true;
                try { ContentFrame.Navigate(typeof(iMag.Pages.DfuModePage), null, new SuppressNavigationTransitionInfo()); }
                catch (Exception ex) { App.Log("Ramdisk 页导航失败（忽略）: " + ex.Message); }
                NavView.Visibility = Visibility.Visible;
                GateFrame.Visibility = Visibility.Collapsed;
                return;
            }

            try
            {
                if (IsRamdiskSession)
                {
                    iMag.Pages.DfuModePage.RamdiskMode = true;
                    ContentFrame.Navigate(typeof(iMag.Pages.DfuModePage), null, new SuppressNavigationTransitionInfo());
                }
                else
                {
                    ContentFrame.Navigate(typeof(LimitedModePage), info, new SuppressNavigationTransitionInfo());
                }
                AnimationHelper.FadeIn(ContentFrame, AppSettings.Instance.ReduceEffects);
            }
            catch (Exception ex) { App.Log("精简模式页导航失败（忽略）: " + ex.Message); }
        }

        /// <summary>退出信任精简模式（恢复模式由 ExitRecoveryMode 单独收尾）。</summary>
        private void ExitTrustLimitedMode()
        {
            if (!_trustLimitedMode) return;
            _trustLimitedMode = false;
            ExitLimitedMode();
        }

        /// <summary>
        /// 还原精简模式对边栏的改动；默认回到设备信息页高亮，
        /// 自动设备模式切换时可按 preserveCurrentPage 保留用户当前页面。
        /// </summary>
        private void ExitLimitedMode(bool preserveCurrentPage = false)
        {
            _limitedInfo = null;
            _uiDirty = true;
            _hasDevice = false;
            _uiTrusted = false;

            var currentTag = (NavView.SelectedItem as NavigationViewItem)?.Tag?.ToString();
            bool dev = AppSettings.Instance.DeveloperMode;
            foreach (var it in NavView.MenuItems)
                if (it is NavigationViewItem ni) ni.Visibility = Visibility.Visible;
            foreach (var it in NavView.FooterMenuItems)
                if (it is NavigationViewItem ni) ni.Visibility = Visibility.Visible;

            // 刷机（升级可用，降级 / 专业刷机未完成）：收进开发人员模式
            // 数据管理不再收：媒体目录对未越狱设备也开放（AFC 媒体域），普通用户要能进
            // 多任务不收：工具箱打开的每个工具都挂在多任务页里，藏了多任务工具箱就没法用
            if (FlashNavItem != null)
                FlashNavItem.Visibility = dev ||
                    (preserveCurrentPage && string.Equals(currentTag, "Flash", StringComparison.Ordinal))
                    ? Visibility.Visible : Visibility.Collapsed;
            if (DataNavItem != null) DataNavItem.Visibility = Visibility.Visible;
            if (SettingsNavItem != null) SettingsNavItem.Visibility = Visibility.Visible;
            if (DownloadNavItem != null) DownloadNavItem.Visibility = Visibility.Visible;
            // 账户（登录/退出）入口常显，理由同 ShowLimitedMode
            if (AccountButton != null) AccountButton.Visibility = Visibility.Visible;
            if (_accountMenuItem != null) _accountMenuItem.Visibility = Visibility.Visible;
            if (DevicePickerFooter != null) DevicePickerFooter.Visibility = Visibility.Visible;

            if (!preserveCurrentPage)
            {
                _suppressSelectionNav = true;
                try
                {
                    foreach (var it in NavView.MenuItems)
                        if (it is NavigationViewItem ni && ni.Tag?.ToString() == "Devices") { NavView.SelectedItem = ni; break; }
                }
                catch { }
                finally { _suppressSelectionNav = false; }

                ContentFrame.Content = null;
                HideTitleBarTabs();
            }
            else
            {
                App.Log("精简模式：自动退出设备模式，保留当前页面 " +
                    (ContentFrame.Content?.GetType().Name ?? "（无）"));
            }
            UpdateTitleBarPassthrough();

            // 精简模式里所有项都被改过可见性，出来后按「开发人员模式 + Wi-Fi 链路」重新收一遍
            ApplyDeviceCapabilityUi();
        }

        private async Task PollAsync()
        {
            if (_polling) return;

            // ★ 隐私闸门：没同意《隐私政策》《用户协议》之前，一律不枚举设备、不读取设备信息、
            //   不上报任何数据。定时器照常跑，但每一次都在这里直接返回（开销可忽略）。
            if (!AppSettings.Instance.PrivacyAccepted) return;
            // 政策更新后尚未重新确认：同样暂停设备读取
            if (PolicyConsent.Blocking) return;

            _polling = true;
            _deviceChangePending = false;
            int pollGen = _pollGeneration;
            try
            {
                EnsureUsbWatcher();

                // ★ 唯一事实来源：一次枚举同时拿到「真正能通信的普通设备」。
                // 过去先 HasAnyDevice()（裸 UDID 列表）再 GetDevices()，两者口径不同：
                // 处于恢复模式 / 尚未握手的设备会让前者为 true、后者为空，
                // 界面就在「引导页 → 主界面 → 精简页」之间来回切换 —— 这就是反复横跳的根源。
                var devices = await Task.Run(() => _deviceService.GetDevices());
                var first = devices.FirstOrDefault();

                RecoveryDeviceInfo? rec = null;
                bool probed = false;
                bool recoveryGone = false;

                // 快速物理拔线判定：恢复 / DFU 设备存在期间（不管当前停在设备信息页、
                // 工具箱还是多任务）都在 usbmux 看不到普通设备时先查 USB 物理接口。
                // Pwn / Ramdisk 工具只在主动重枚举的操作期间占锁（见 BeginDeviceOperation），
                // 加锁期间继续走旧的 3 次 irecovery 容错，主界面不占锁。
                bool recoveryUiShown =
                    _recoveryMode || _recoveryDevice != null ||
                    ContentFrame.Content is iMag.Pages.DfuModePage;
                bool noUsbDfu = false;
                if (first == null && !IsRestoring && !iMag.Services.RamdiskBoot.IsBooting &&
                    !IsDeviceOperationLocked)
                    noUsbDfu = !AppleUsbPresence.HasDfuOrRecoveryDevice();
                bool appleUsbGone = false;
                if (first == null && noUsbDfu && recoveryUiShown)
                {
                    appleUsbGone = true;
                    App.Log("USB 设备已物理移除：跳过 irecovery 等待，立即退出恢复/DFU 界面（轮询）");
                    _uiDirty = true;
                    _recoveryMisses = 0;
                    bool hadRecovery = _recoveryDevice != null || _recoveryMode;
                    _recoveryDevice = null;
                    recoveryGone = _recoveryMode;
                    if (recoveryGone)
                    {
                        this.DispatcherQueue.TryEnqueue(() =>
                        {
                            if (pollGen == _pollGeneration)
                                ExitRecoveryMode(preserveCurrentPage: true);
                        });
                    }
                    else if (hadRecovery)
                    {
                        this.DispatcherQueue.TryEnqueue(() =>
                        {
                            if (pollGen == _pollGeneration) _ = RefreshSidebarDevicesAsync();
                        });
                    }
                }

                if (!appleUsbGone)
                {
                    // 恢复 / DFU 设备：libirecovery 已在进程内调用，查询只花毫秒级，
                    // 不再因为“起 irecovery 进程太贵”而降频。有普通设备时也每轮都查，
                    // 让用户在「正常设备」和「恢复设备」之间自由切换；只有连 USB 上
                    // Apple 设备节点都没有的窗口期才跳过，避免空轮询。
                    probed = first != null || !noUsbDfu;
                    if (probed)
                    {
                        rec = await Task.Run(() => RecoveryModeService.TryDetect());
                    }

                    if (probed && rec != null)
                    {
                        _recoveryMisses = 0;
                        bool changed = _recoveryDevice == null ||
                                       _recoveryDevice.Ecid != rec.Ecid ||
                                       _recoveryDevice.Mode != rec.Mode ||
                                       !string.Equals(_recoveryDevice.Srtg, rec.Srtg, StringComparison.OrdinalIgnoreCase);
                        _recoveryDevice = rec;
                        if (changed)
                        {
                            this.DispatcherQueue.TryEnqueue(() =>
                            {
                                if (pollGen != _pollGeneration) return;
                                _ = RefreshSidebarDevicesAsync();

                                // 恢复设备换成另一台时，如果当前正停在精简页，直接跟着切过去；
                                // 否则页面会继续显示上一台（设备切换器里却已经是新设备）。
                                if (_recoveryMode || NativeOsCheckService.MatchesPendingTarget(rec))
                                    ShowRecoveryMode(rec, preserveCurrentPage: true);
                            });
                        }
                    }
                    else if (probed)
                    {
                        // 恢复设备偶尔一次读取失败不立即退出，连续 3 次未检测到才算拔掉
                        if (++_recoveryMisses >= 3)
                        {
                            _recoveryMisses = 0;
                            bool hadRecovery = _recoveryDevice != null || _recoveryMode;
                            _recoveryDevice = null;
                            recoveryGone = _recoveryMode;
                            if (recoveryGone)
                                this.DispatcherQueue.TryEnqueue(() =>
                                {
                                    if (pollGen == _pollGeneration)
                                        ExitRecoveryMode(preserveCurrentPage: true);
                                });
                            else if (hadRecovery)
                                this.DispatcherQueue.TryEnqueue(() =>
                                {
                                    if (pollGen == _pollGeneration) _ = RefreshSidebarDevicesAsync();
                                });
                        }
                        else if (first == null && (_recoveryMode || _recoveryDevice != null))
                        {
                            return;   // 抖动期：保持现有界面，别因为一次读失败就把用户踢走
                        }
                    }
                }

                if (first == null)
                {
                    // 还在看恢复设备：普通设备那边什么也不用做
                    if (_recoveryMode && !recoveryGone) return;

                    if (_recoveryDevice != null && !recoveryGone)
                    {
                        // 只有恢复设备：进入精简界面
                        var info = _recoveryDevice;
                        this.DispatcherQueue.TryEnqueue(() =>
                        {
                            if (pollGen != _pollGeneration) return;
                            ShowRecoveryMode(info, preserveCurrentPage: true);
                        });
                        return;
                    }

                    // 无普通设备：清空信任缓存，重新插入后必定重新检测
                    _trustCheckedUdid = null;
                    _trustRejectedUdid = null;
                    _deviceTrusted = false;
                    _lastTrust = null;
                    _lastTrustUdid = null;
                    _loggedTrustState = null;
                    _trustPairAttemptedUdid = null;
                    // 设备已拔出：清掉通知去重标记，重新插入时会再次推送「新设备连接」
                    _notifiedUdid = null;
                    _notifiedRecoveryKey = null;
                    // 断开即结束本次连接会话：重新插入会重新计一次连接 / 加经验
                    ClearAccountReported();

                    this.DispatcherQueue.TryEnqueue(() =>
                    {
                        if (pollGen != _pollGeneration) return;
                        try { UpdateUi(false, false); }
                        catch (Exception ex) { App.Log("UpdateUi(false) 异常（忽略）: " + ex.Message); }
                    });
                    return;
                }

                // 用户在设备切换器里选中的是恢复设备：普通设备的信任状态先不动，
                // 等退出恢复模式时再由 RetryDetection 重新算一遍。
                if (_recoveryMode && !recoveryGone) return;
                // 原生系统检测等待目标恢复设备：即使还有别的普通设备，也先切到恢复/DFU 页，
                // 不在这一轮把刚切出来的精简页又顶回普通设备界面。
                if (!recoveryGone && _recoveryDevice != null &&
                    NativeOsCheckService.MatchesPendingTarget(_recoveryDevice))
                    return;

                // 正常模式刚发现设备：先在 UI 上亮出连接提示，再去跑可能耗时数秒的信任 / 详情读取。
                // 注意此时 _hasDevice 仍是上一轮界面状态，不能等 UpdateUi(true, ...) 才显示。
                if (!_hasDevice)
                {
                    this.DispatcherQueue.TryEnqueue(() =>
                    {
                        if (pollGen != _pollGeneration) return;
                        if (!_hasDevice) ShowNormalConnectingOnDevicesPage();
                    });
                }

                // 已拔掉的设备从去重集合里移除：再插回来就是新的一次连接
                SyncAccountReported(devices.Select(d => d.Udid ?? ""));

                // 新设备接入 → 推一条系统通知（每台设备只推一次，托盘静音时跳过）
                MaybeNotifyNewDevice(first);

                // 未信任页 / 精简页上显示的机型，检测前后都用它
                _trustDeviceLabel = BuildDeviceLabel(first);

                bool trusted = _deviceTrusted;
                _lastTrustUdid = first.Udid;
                bool? activated = null;   // 本轮读到就回写全局，未激活时边栏收起应用/数据
                if (_trustRejectedUdid == first.Udid)
                {
                    trusted = false;
                }
                else if (!_deviceTrusted && !_trustChecking && ShouldRecheckTrust())
                {
                    _trustChecking = true;
                    int trustGen = _trustGeneration;

                    // 首次检测通常要等一次配对握手（未解锁时会等 iOS 返回 PasswordProtected）。
                    // 在结果出来前先挡住设备页自己的详情刷新，显示中性的“正在检测设备信任状态”，
                    // 不要让主界面 / 验机信息先闪出来再切到“请解锁”。
                    if (_lastTrust == null)
                    {
                        this.DispatcherQueue.TryEnqueue(() =>
                        {
                            if (pollGen != _pollGeneration) return;
                            if (_hasDevice || _recoveryMode || _trustLimitedMode) return;
                            if (ContentFrame.Content is DevicesPage trustGate)
                                trustGate.ShowTrustView(null, _trustDeviceLabel);
                        });
                    }

                    var prevState = _lastTrust?.State;
                    bool locked = prevState == DeviceTrustState.DeviceLocked;

                    // 自动流程只在「第一次看到这台设备」时允许弹「信任此电脑」；
                    // 之后走静默复查，避免每隔几秒就把用户手机弹一次。
                    // ★ 解锁优先级最高：锁屏期间也要每 2 秒做一次握手探测。仍被 PasswordProtected
                    //   挡住时 iOS 不会弹信任框；解锁后才会转成“等待点信任/配对成功”。
                    double sincePair = (DateTime.UtcNow - _lastPairAttemptAt).TotalSeconds;
                    bool allowPair = locked
                                     ? sincePair >= 2
                                     : (_trustPairAttemptedUdid != first.Udid ||
                                        (prevState is DeviceTrustState.WaitingForUser
                                                    or DeviceTrustState.Unknown && sincePair >= 8));
                    try
                    {
                        // 信任检查走快速路径：未信任时不再等电池/存储/诊断读取；
                        // 已信任也跳过诊断，完整详情交给设备信息页读取一次。
                        var details = await Task.Run(() =>
                            _deviceService.GetDeviceDetails(first.Udid, allowPair, null, fastTrust: true));
                        if (trustGen != _trustGeneration)
                        {
                            // 用户在此期间点了“我已点击信任，重试”：丢弃旧结果，下一轮重新检测
                            _trustCheckedUdid = null;
                        }
                        else
                        {
                            if (allowPair)
                            {
                                _trustPairAttemptedUdid = first.Udid;
                                _lastPairAttemptAt = DateTime.UtcNow;
                            }

                            var trust = details?.Trust ?? TrustResult.Unknown("详情读取失败");
                            trust = StabilizeTransientTrust(trust, out bool retrySoon);
                            // 锁屏结论不能被“本轮不允许握手”的静默结果冲掉：没有配对记录时
                            // 静默会话只能报错，无法证明设备已经解锁。是否真的解锁由每 2 秒的
                            // allowPair 探测决定；也只有那一轮允许把状态切成“等待点信任/已信任”。
                            if (!allowPair && !trust.Trusted &&
                                _lastTrust is { State: DeviceTrustState.DeviceLocked } lockedTrust)
                                trust = lockedTrust;
                            _lastTrust = trust;
                            _lastTrustAt = retrySoon ? DateTime.MinValue : DateTime.UtcNow;
                            if (retrySoon)
                            {
                                // 配对尾部出现瞬时失败：下一轮立刻允许复查/握手，
                                // 不要被原来的 8 秒节流拖住。
                                _lastPairAttemptAt = DateTime.MinValue;
                                _trustPairAttemptedUdid = null;
                            }
                            trusted = trust.Trusted;
                            _deviceTrusted = trusted;

                            if (trusted) _trustCheckedUdid = first.Udid;
                            else _trustCheckedUdid = null;   // 未信任不缓存，下一轮继续自动复查

                            if (!string.IsNullOrWhiteSpace(details?.ActivationState))
                                activated = !DeviceActivation.IsUnactivated(details!.ActivationState);

                            ReportDeviceToAccount(details, first.Udid, first.ProductType, first.ProductVersion);
                            MaybeNotifyNewDevice(first, details?.ProductType, details?.ProductVersion);
                            // 记下 ECID → iOS 版本，这台设备进恢复/DFU 模式时用来补 iOS 版本
                            DeviceIosCache.RememberNormal(details?.Ecid,
                                details?.ProductVersion ?? first.ProductVersion, details?.BuildVersion,
                                details?.FirmwareVersion, details?.ProductType ?? first.ProductType);
                            // 正常模式每次连接上报 iBoot + iOS，汇总成服务器端的对照表
                            if (trusted) IbootMapService.Report(details);
                            // 未信任时每 3 秒复查一次：只在「状态变化」时写日志，避免日志被刷满
                            if (_loggedTrustState != trust.State || trusted)
                            {
                                _loggedTrustState = trust.State;
                                App.Log("信任检测: UDID=" + first.Udid +
                                        " 状态=" + trust.State +
                                        (string.IsNullOrWhiteSpace(trust.Detail) ? "" : "（" + trust.Detail + "）") +
                                        " Serial=" + (string.IsNullOrWhiteSpace(details?.SerialNumber) ? "空" : "有") +
                                        " Model=" + (string.IsNullOrWhiteSpace(details?.ModelNumber) ? "空" : "有") +
                                        " → " + (trusted ? "已信任" : "未信任"));
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        trusted = false;
                        _lastTrust = TrustResult.Unknown("检测异常: " + ex.Message);
                        _lastTrustAt = DateTime.UtcNow;
                        App.Log("信任检测失败: " + ex.Message);
                    }
                    finally
                    {
                        if (trustGen == _trustGeneration) _trustChecking = false;
                    }
                }
                if (_trustRejectedUdid == first.Udid) trusted = false;

                this.DispatcherQueue.TryEnqueue(() =>
                {
                    if (pollGen != _pollGeneration) return;
                    // 同一台设备的链路可能在 USB / Wi-Fi 之间变化（拔掉数据线后只剩 Wi-Fi 同步）：
                    // UDID 没变，UpdateUi 会早退，所以这里单独刷新一次连接方式，
                    // 由 SelectedDeviceConnectionChanged 重算「哪些功能可用」。
                    try { App.RefreshSelectedDeviceConnection(); }
                    catch (Exception ex) { App.Log("刷新选中设备连接方式失败（忽略）: " + ex.Message); }
                    if (activated.HasValue) App.SetSelectedDeviceActivated(activated.Value);
                    try { UpdateUi(true, trusted); }
                    catch (Exception ex) { App.Log("UpdateUi 异常（忽略）: " + ex.Message); }
                });
            }
            catch (Exception ex)
            {
                // 读取异常（多半是驱动/库未就绪）当作无设备处理
                App.Log("设备轮询失败: " + ex.Message);
                this.DispatcherQueue.TryEnqueue(() =>
                {
                    if (pollGen != _pollGeneration) return;
                    try { UpdateUi(false, false); }
                    catch (Exception ex2) { App.Log("UpdateUi(false) 异常（忽略）: " + ex2.Message); }
                });
            }
            finally
            {
                _polling = false;
                if (_deviceChangePending && !_windowClosed)
                {
                    _deviceChangePending = false;
                    _ = PollAsync();
                }
            }
        }

        private void EnsureUsbWatcher()
        {
            if (_usbWatcher != null || _usbWatcherFailed || _windowClosed) return;
            try
            {
                DeviceWatcher watcher = DeviceInformation.CreateWatcher(
                    UsbInterfaceSelector, null, DeviceInformationKind.DeviceInterface);
                watcher.Added += OnUsbDeviceAdded;
                watcher.Updated += OnUsbDeviceUpdated;
                watcher.Removed += OnUsbDeviceRemoved;
                _usbWatcher = watcher;
                watcher.Start();
                App.Log("USB 设备变更监听已启动");
            }
            catch (Exception ex)
            {
                _usbWatcherFailed = true;
                _usbWatcher = null;
                App.Log("启动 USB 设备变更监听失败（继续定时轮询）: " + ex.Message);
            }
        }

        private void OnUsbDeviceAdded(DeviceWatcher sender, DeviceInformation args)
            => HandleUsbDeviceChange(args?.Id);

        private void OnUsbDeviceUpdated(DeviceWatcher sender, DeviceInformationUpdate args)
            => HandleUsbDeviceChange(args?.Id);

        private void OnUsbDeviceRemoved(DeviceWatcher sender, DeviceInformationUpdate args)
            => HandleUsbDeviceChange(args?.Id);

        private void HandleUsbDeviceChange(string? id)
        {
            if (_windowClosed) return;
            if (string.IsNullOrEmpty(id) ||
                id.IndexOf("VID_05AC", StringComparison.OrdinalIgnoreCase) < 0)
                return;
            try { this.DispatcherQueue.TryEnqueue(RequestDeviceChangePoll); } catch { }
        }

        private void RequestDeviceChangePoll()
        {
            if (_windowClosed) return;
            _deviceChangePending = true;
            // 不等正在进行的 PollAsync / irecovery 调用：USB 事件本身先做一次立即退出判定。
            CheckRecoveryPresenceAndExit("USB 事件");
            CheckNormalUsbPresence("USB 事件");
            if (!_polling) _ = PollAsync();
        }

        private bool IsRecoveryUiRelevant()
            => _recoveryMode || _recoveryDevice != null ||
               ContentFrame.Content is iMag.Pages.DfuModePage;

        /// <summary>
        /// 恢复 / DFU 页面上的快速物理拔线判定。它故意不等 PollAsync、不查 WinRT、
        /// 也不启动 irecovery.exe；只枚举当前 USB 上是否还有 Apple DFU/恢复设备。
        /// Pwn / Ramdisk 等主动重枚举的操作会占用操作锁，此时跳过，仍走旧逻辑。
        /// </summary>
        private void CheckRecoveryPresenceAndExit(string source)
        {
            if (!AppSettings.Instance.PrivacyAccepted || PolicyConsent.Blocking) return;
            if (_windowClosed || IsRestoring || iMag.Services.RamdiskBoot.IsBooting ||
                IsDeviceOperationLocked || !IsRecoveryUiRelevant())
                return;
            if (AppleUsbPresence.HasDfuOrRecoveryDevice()) return;

            App.Log("USB 设备已物理移除：立即退出恢复/DFU 界面（" + source + "）");
            _pollGeneration++;          // 丢弃正在进行的轮询及其排队的旧 UI
            _uiDirty = true;
            _recoveryMisses = 0;
            _notifiedUdid = null;
            _notifiedRecoveryKey = null;
            bool hadRecovery = _recoveryDevice != null || _recoveryMode;
            _recoveryDevice = null;
            try
            {
                if (_recoveryMode)
                    ExitRecoveryMode(preserveCurrentPage: true);
                else if (hadRecovery)
                    _ = RefreshSidebarDevicesAsync();
                UpdateUi(false, false);
            }
            catch (Exception ex)
            {
                App.Log("USB 立即退出恢复界面异常（忽略）: " + ex.Message);
            }
        }

        /// <summary>
        /// 正常模式的快速拔线判定：先用 PnP 检查当前 UDID 对应的 USB 节点是否还在，
        /// 节点消失时再确认 usbmux 里是否还有 Wi-Fi/其它设备，避免把 Wi-Fi 切换误判成无设备。
        /// </summary>
        private void CheckNormalUsbPresence(string source)
        {
            if (!AppSettings.Instance.PrivacyAccepted || PolicyConsent.Blocking) return;
            if (_windowClosed || IsRestoring || iMag.Services.RamdiskBoot.IsBooting ||
                IsDeviceOperationLocked)
                return;

            if (_recoveryMode || _trustLimitedMode)
            {
                _normalUsbUdid = null;
                _normalUsbWasPresent = false;
                return;
            }

            if (!_hasDevice)
            {
                _normalUsbUdid = null;
                _normalUsbWasPresent = false;

                // 正常模式接入的瞬间：不等 PollAsync / irecovery，先在设备信息页亮出连接提示。
                bool anyNormal;
                try { anyNormal = AppleUsbPresence.HasAnyNormalDevice(); }
                catch { return; }
                if (!anyNormal) return;

                bool newlyShown = ShowNormalConnectingOnDevicesPage();
                if (newlyShown)
                {
                    // 同时催一次常规轮询，让信任检查尽快开始；正在跑的那轮结束后会补跑。
                    if (!_polling) _ = PollAsync();
                    else _deviceChangePending = true;
                }
                return;
            }

            var udid = App.SelectedDeviceUdid;
            if (string.IsNullOrWhiteSpace(udid))
            {
                _normalUsbUdid = null;
                _normalUsbWasPresent = false;
                return;
            }

            // Wi-Fi 设备本来就没有 USB 节点；这类设备拔数据线不应该触发退出。
            if (App.SelectedDeviceIsWireless)
            {
                _normalUsbUdid = udid;
                _normalUsbWasPresent = false;
                return;
            }

            bool usbPresent;
            try
            {
                usbPresent = AppleUsbPresence.HasNormalDevice(udid);
            }
            catch
            {
                return;      // 查询异常保守不退出，仍由普通轮询兜底
            }

            if (!string.Equals(_normalUsbUdid, udid, StringComparison.OrdinalIgnoreCase))
            {
                _normalUsbUdid = udid;
                _normalUsbWasPresent = usbPresent;
                return;
            }

            if (usbPresent)
            {
                _normalUsbWasPresent = true;
                return;
            }

            // 只有从“USB 节点存在”变成“不存在”才做一次 usbmux 复核；
            // 否则纯 Wi-Fi 设备会每 150ms 都触发一次网络枚举。
            if (!_normalUsbWasPresent || _normalPresenceCheckRunning) return;
            _normalUsbWasPresent = false;
            _ = VerifyNormalDeviceGoneAsync(udid, source);
        }

        private async Task VerifyNormalDeviceGoneAsync(string udid, string source)
        {
            _normalPresenceCheckRunning = true;
            try
            {
                List<DeviceEntry> devices;
                try
                {
                    devices = await Task.Run(() => DeviceEnumerator.ListAll());
                }
                catch
                {
                    return;
                }

                if (_windowClosed || IsRestoring || iMag.Services.RamdiskBoot.IsBooting ||
                    IsDeviceOperationLocked)
                    return;
                if (_recoveryMode || _trustLimitedMode ||
                    !_hasDevice ||
                    !string.Equals(App.SelectedDeviceUdid, udid, StringComparison.OrdinalIgnoreCase))
                    return;

                // 设备还通过 Wi-Fi 在线、还有别的普通设备、或总线上已经出现 DFU/恢复设备：
                // 都交给正常轮询接管，不要在这里直接判“无设备”。
                if (devices.Count > 0 || AppleUsbPresence.HasDfuOrRecoveryDevice())
                {
                    if (!_polling) _ = PollAsync();
                    else _deviceChangePending = true;
                    return;
                }

                App.Log("USB 设备已物理移除：立即退出正常设备界面（" + source + "）");
                _pollGeneration++;
                _uiDirty = true;
                _notifiedUdid = null;
                _notifiedRecoveryKey = null;
                try
                {
                    UpdateUi(false, false);
                }
                catch (Exception ex)
                {
                    App.Log("USB 立即退出正常界面异常（忽略）: " + ex.Message);
                }
            }
            finally
            {
                _normalPresenceCheckRunning = false;
            }
        }

        /// <summary>
        /// 只在“设备信息”页面内显示“正在连接设备，请稍后……”，保留左侧边栏；
        /// 页面已经显示设备信息或不在设备信息页时不做任何事。
        /// </summary>
        private bool ShowNormalConnectingOnDevicesPage()
        {
            if (_windowClosed) return false;
            if (ContentFrame.Content is DevicesPage devicesPage)
                return devicesPage.ShowConnectingIfGuide();
            return false;
        }

        /// <summary>
        /// 设备断开 / 重连时是否需要回到「设备信息」页：
        /// 只有当前停在应用管理 / 数据管理，或当前没有可保留的页面时才需要；
        /// 其它页面保持不动。
        /// </summary>
        private bool ShouldReturnToDevicesForDeviceChange()
        {
            if (ContentFrame?.Content == null) return true;
            if (ContentFrame.Content is iMag.Pages.AppsPage or iMag.Pages.DataManagerPage) return true;
            var tag = (NavView.SelectedItem as NavigationViewItem)?.Tag?.ToString();
            return tag is "Apps" or "Data";
        }

        private void ReturnToDevicesIfNeeded(bool reduce)
        {
            if (!ShouldReturnToDevicesForDeviceChange()) return;
            SelectSidebarItem("Devices");
            if (ContentFrame?.Content is not DevicesPage)
                NavigateByTag("Devices", reduce);
        }

        /// <summary>
        /// 自动进入/退出恢复、DFU 精简界面时，是否保留用户当前停留的页面。
        /// 应用管理、数据管理、设备信息（含恢复/DFU 详情）或无内容时仍切到设备信息；
        /// 其它页面（工具箱、多任务、刷机、设置、下载等）在自动设备模式切换时保持不动。
        /// 用户手动在设备切换器里选择设备时，不走这个判断，仍直接展示所选设备页面。
        /// </summary>
        private bool ShouldKeepCurrentPageOnDeviceModeTransition()
        {
            var content = ContentFrame?.Content;
            if (content == null) return false;
            if (content is iMag.Pages.AppsPage or iMag.Pages.DataManagerPage) return false;
            if (content is DevicesPage or iMag.Pages.LimitedModePage or iMag.Pages.DfuModePage) return false;

            // 侧栏选中项与页面不一致时也以页面类型为准；但如果侧栏仍停在应用/数据页，
            // 说明正处在依赖正常设备的页面，优先回到设备信息。
            var tag = (NavView.SelectedItem as NavigationViewItem)?.Tag?.ToString();
            return tag is not ("Apps" or "Data");
        }

        private void UpdateUi(bool present, bool trusted)
        {
            // 刷机中：设备断开/进恢复模式是正常现象，绝不能因此重建界面
            if (IsRestoring) return;

            // 恢复 / DFU 精简界面由 ShowRecoveryMode / ExitRecoveryMode 单独接管。
            // 这一条是「反复横跳」的另一半原因：轮询只因为普通设备在，就每轮把精简界面顶掉，
            // 用户刚选中恢复设备就被弹回主界面，下一轮又回到恢复页。
            if (_recoveryMode) return;

            // 信任精简模式由 ShowTrustLimitedMode 单独接管：只要还处于「有设备但未信任」就保持精简页，
            // 只有「已信任」或「设备已拔出」才退出，退出后继续走下面的常规分支。
            bool exitedLimited = false;
            if (_trustLimitedMode)
            {
                if (present && !trusted) return;
                ExitTrustLimitedMode();
                exitedLimited = true;
            }

            // 恢复/DFU 模式由 ShowRecoveryMode 单独接管；其余状态按原逻辑比较
            // 注意：信任状态没变时也要把「原因」刷新到设备信息页内的信任视图上 ——
            // 例如从「等待点信任」变成「设备已解锁但仍未点信任」，标题相同但提示不同。
            if (present && !trusted && ContentFrame.Content is DevicesPage trustDevices)
            {
                try { trustDevices.UpdateTrustView(_lastTrust, _trustDeviceLabel); }
                catch (Exception ex) { App.Log("刷新设备信任视图失败（忽略）: " + ex.Message); }
            }

            if (!_uiDirty && !exitedLimited && !_recoveryMode && present == _hasDevice && trusted == _uiTrusted) return;

            // 账户页（登录页）打开期间不响应设备插拔，避免登录页被门禁页/设备页顶替
            if (ContentFrame.Content is LoginPage) return;

            _uiDirty = false;
            _hasDevice = present;
            _uiTrusted = trusted;

            var reduce = AppSettings.Instance.ReduceEffects;

            // 切换前先把骨架层的 Composition 平移（Translation）归零：这几层被 CrossFade
            // 反复当作 incoming / outgoing 复用，任何一方残留位移都会让整层内容错位。
            // 放在 CrossFade 之前，清的是「上一轮」留下的值。注意只能清 Translation，
            // Visual.Offset 属于 XAML 布局，动了就会把内容整体抬到窗口左上角。
            ResetChromeVisuals();

            if (present && trusted)
            {
                // 无设备→有设备（且已信任）：播放蓝色水波动效，并平滑过渡到主界面
                PlayRipple();
                if (GateFrame.Visibility == Visibility.Visible)
                    AnimationHelper.CrossFade(NavView, GateFrame, reduce);
                else
                {
                    GateFrame.Visibility = Visibility.Collapsed;
                    AnimationHelper.SettleOpacity(NavView);
                    NavView.Visibility = Visibility.Visible;
                }

                // 按当前选中标签加载页面；如果已经是设备信息页，立即刷新设备列表。
                if (ContentFrame.Content == null)
                    NavigateSelected(reduce);
                if (ContentFrame.Content is DevicesPage devicesPage)
                {
                    devicesPage.HideTrustView();
                    devicesPage.RefreshNow();   // 从无设备/未信任状态切回设备信息时立刻刷新
                }
                _ = RefreshSidebarDevicesAsync();
            }
            else if (present && !trusted)
            {
                if (_recoveryMode) ExitRecoveryMode();
                // 已连接但还不能通信（未解锁 / 未信任 / 被拒绝）：保留边栏，
                // 把信任/等待解锁视图作为「设备信息」页的内嵌状态显示。
                if (GateFrame.Visibility == Visibility.Visible)
                    AnimationHelper.CrossFade(NavView, GateFrame, reduce);
                else
                    AnimationHelper.SettleOpacity(NavView);
                NavView.Visibility = Visibility.Visible;
                GateFrame.Visibility = Visibility.Collapsed;

                // 设备刚接入但还没信任：只有当前在应用管理/数据管理（或还没有内容页）时才回设备信息；
                // 其它页面保持不动，信任通过后继续留在原页面。
                ReturnToDevicesIfNeeded(reduce);
                if (ContentFrame.Content is DevicesPage pendingDevicesPage)
                    pendingDevicesPage.ShowTrustView(_lastTrust, _trustDeviceLabel);

                _sidebarDevices.Clear();
                DevicePickerName.Text = "—";
                App.SetSelectedDevice(null);
            }
            else
            {
                if (_recoveryMode) ExitRecoveryMode();

                // DFU / pwned DFU：设备不在 usbmux 里，但总线上确实有。
                // 这时不能显示"等待设备连接"（那会把工具箱一起锁死），
                // 改成正常的边栏 + 一页 DFU 状态，工具和多任务照常可用。
                if (iMag.Services.RamdiskBoot.HasDfuDevice())
                {
                    iMag.Pages.DfuModePage.RamdiskMode = false;
                    if (NavView.Visibility != Visibility.Visible)
                        AnimationHelper.CrossFade(NavView, GateFrame, reduce);
                    NavView.Visibility = Visibility.Visible;
                    GateFrame.Visibility = Visibility.Collapsed;

                    if (ContentFrame.Content is not iMag.Pages.DfuModePage)
                    {
                        try { ContentFrame.Navigate(typeof(iMag.Pages.DfuModePage)); }
                        catch (Exception ex) { App.Log("DFU 页导航失败（忽略）: " + ex.Message); }
                    }

                    _sidebarDevices.Clear();
                    DevicePickerName.Text = "DFU";
                    App.SetSelectedDevice(null);

                    // 进入 DFU 后，正常模式上一次的信任/首次解锁结论已经作废；
                    // 设备重新回到正常模式时要重新探测，否则可能继续显示旧的“已信任”状态。
                    _trustGeneration++;
                    _trustChecking = false;
                    _trustCheckedUdid = null;
                    _trustRejectedUdid = null;
                    _deviceTrusted = false;
                    _lastTrust = null;
                    _lastTrustUdid = null;
                    _loggedTrustState = null;
                    _trustPairAttemptedUdid = null;
                    return;
                }

                // 有设备→无设备：不切到独立的 ConnectionGatePage，而是保留边栏；
                // 只有当前在应用管理 / 数据管理（或没有可保留的页面）才回设备信息页，
                // 其它页面保持当前页面不动。
                if (GateFrame.Visibility == Visibility.Visible)
                    AnimationHelper.CrossFade(NavView, GateFrame, reduce);
                else
                    AnimationHelper.SettleOpacity(NavView);
                NavView.Visibility = Visibility.Visible;
                GateFrame.Visibility = Visibility.Collapsed;

                ReturnToDevicesIfNeeded(reduce);
                if (ContentFrame.Content is DevicesPage devicesPage)
                    devicesPage.ShowNoDeviceNow();

                // 无设备：清空边栏选择器与全局选中
                _sidebarDevices.Clear();
                DevicePickerName.Text = "—";
                App.SetSelectedDevice(null);

                // 设备已拔出：清空信任缓存，重新插入后重新检测
                _trustCheckedUdid = null;
                _trustRejectedUdid = null;
                _deviceTrusted = false;
                _lastTrust = null;
                _lastTrustUdid = null;
                _loggedTrustState = null;
                _trustPairAttemptedUdid = null;
                // 结束本次连接会话（PollAsync 里已清过，这里再兜一次）
                ClearAccountReported();
            }

            // 引导页 ⇄ 主界面的切换会触发一次「可见性变化 + 交叉淡入」的布局，
            // 个别情况下根元素高度会停在切换前的值上，表现为底部空出一条、内容整体上移。
            // 这里在两帧后校正一次（窗口尺寸没变也不会漏掉）。
            ScheduleLayoutFix();

            // 连接方式可能在「无设备 → 有设备」之间变化：进主界面前先把功能收窄一次，
            // 避免 Wi-Fi 设备刚连上时应用管理/工具箱还有一瞬间可点。
            ApplyDeviceCapabilityUi();

            // 整页切换（含信任页 / 恢复页）后重挂一次背景材质：
            // 这一层切换会让系统把亚克力 target 摘掉，不重挂窗口就永久变黑。
            QueueBackdropRefresh();
        }

        /// <summary>
        /// 进入恢复 / DFU / pwnedDFU 精简模式。与「未信任精简模式」共用同一套边栏
        /// （设备信息 / 刷机 / 设置；恢复类模式额外显示工具箱 / 多任务 / 下载），默认停在「设备信息」页。
        /// </summary>
        private void ShowRecoveryMode(RecoveryDeviceInfo info, bool preserveCurrentPage = false)
        {
            // 刷机中设备断开并进入恢复模式是正常流程，不弹精简页
            if (IsRestoring) return;

            // 设备进过恢复 / DFU 后，上一轮正常模式的信任结论不能沿用：
            // 特别是 iPhone 7 iOS 10 这类重启后首次解锁前配对记录/部分服务暂不可用的机器，
            // 回到正常模式时必须重新走一次信任握手，才能正确显示“请解锁 / 等待信任”。
            _trustGeneration++;
            _trustChecking = false;
            _trustCheckedUdid = null;
            _trustRejectedUdid = null;
            _deviceTrusted = false;
            _lastTrust = null;
            _lastTrustUdid = null;
            _loggedTrustState = null;
            _trustPairAttemptedUdid = null;

            if (_recoveryMode && _recoveryInfo != null &&
                _recoveryInfo.Ecid == info.Ecid && _recoveryInfo.Mode == info.Mode)
            {
                // 恢复模式页打开后，iBoot 可能才由本机 build-version 读到；
                // 同一台设备/同一模式下只更新这两行，不重建整页。
                if (!string.Equals(_recoveryInfo.Srtg, info.Srtg, StringComparison.OrdinalIgnoreCase))
                {
                    _recoveryInfo = info;
                    var ibootNow = (info.Srtg ?? "").Trim();
                    if (_limitedInfo != null)
                    {
                        _limitedInfo.IBootVersion = ibootNow.Length == 0 ? "—" : ibootNow;
                        // 本次 iBoot 变了/没读到：旧 iOS 结论作废，必须重新由本次 iBoot 得出。
                        _limitedInfo.IosVersion = "—";
                    }
                    if (ContentFrame.Content is LimitedModePage p)
                    {
                        p.UpdateIBootVersion(ibootNow);
                        p.UpdateIosVersion("—");
                    }
                    if (ibootNow.Length > 0)
                    {
                        DeviceIosCache.RememberSrtg(info.Ecid, info.Srtg);
                        UpdateRecoveryIosFromIboot(info);   // iBoot 刚读到：顺便补 iOS 版本
                        TryNativeOsCheck(info);
                    }
                }
                return;
            }

            // 自动检测到恢复 / DFU 设备时，如果用户正停在其它可用页面，不强行切到恢复详情；
            // 手动在设备切换器里选择恢复设备时 preserveCurrentPage 为 false，仍直接展示详情。
            bool keepCurrentPage = preserveCurrentPage && ShouldKeepCurrentPageOnDeviceModeTransition();
            if (preserveCurrentPage)
            {
                App.Log("恢复/DFU 自动切换：保留当前页=" + keepCurrentPage +
                        "，页面=" + (ContentFrame.Content?.GetType().Name ?? "（无）") +
                        "，侧栏=" + ((NavView.SelectedItem as NavigationViewItem)?.Tag?.ToString() ?? "（无）") +
                        "，模式=" + info.Mode);
            }

            _recoveryMode = true;
            _recoveryInfo = info;
            _recoveryDevice = info;      // 同时作为设备切换器里那一项的来源
            _trustLimitedMode = false;   // 恢复模式接管精简界面
            _hasDevice = false;
            _uiTrusted = false;

            // 恢复 / DFU / pwnedDFU 也推「新设备连接」，内容只给机型 + 模式
            MaybeNotifyRecovery(info);

            // ── 恢复 / DFU 模式：本地读取 iBoot，联网查询服务器上的 iOS 版本范围 ──
            // 机型：PRODUCT → 本地板型表（CPID+BDID）；都认不出就保持「—」。
            // iBoot：只用本次本机读到的 SRTG（SRTG 为 N/A 时，RecoveryModeService 已在
            //   本机通过 libirecovery 读取 recovery 环境的 build-version）；不回退历史缓存。
            // iOS 版本：不再使用正常模式缓存或本地静态表，只有本次读到 iBoot 时才向服务器
            //   查询对应 iOS 版本范围（请求只带 iBoot 和机型，不带序列号 / ECID）。
            // 本次读不到 iBoot 时，iBoot 与 iOS 都保持「—」，不查询、不补全。
            var localModel = ResolveRecoveryModel(info);
            var iboot = (info.Srtg ?? "").Trim();
            DeviceIosCache.RememberSrtg(info.Ecid, info.Srtg);   // 记录本次 SRTG，供下次比对

            var limited = new LimitedDeviceInfo
            {
                Kind = info.Mode switch
                {
                    RecoveryMode.Recovery => LimitedModeKind.Recovery,
                    RecoveryMode.Dfu => LimitedModeKind.Dfu,
                    _ => LimitedModeKind.PwnedDfu
                },
                Model = localModel,
                ProductType = info.ProductType,
                IosVersion = "—",
                IBootVersion = string.IsNullOrWhiteSpace(iboot) ? "—" : iboot,
                Ecid = info.Ecid,
                // 恢复 / DFU 模式拿不到 UDID，第四行改显示序列号（SRNM）
                IdLabel = "序列号",
                Udid = string.IsNullOrWhiteSpace(info.Serial) ? "—" : info.Serial,
                ModeText = string.IsNullOrWhiteSpace(info.ModeText) ? "恢复模式" : info.ModeText,
                ModeHint = info.ModeHint,
                Pwned = info.Pwned
            };

            // 边栏设备切换器由 ShowLimitedMode 统一刷新：
            // 「普通设备 + 当前这台恢复设备」会并列列出，用户可以自由切换
            ShowLimitedMode(limited, keepCurrentPage);

            // 只有本次读到了 iBoot 才向服务器查询 iOS 版本范围；
            // 读不到时保持未知，不用服务器数据补全。
            UpdateRecoveryIosFromIboot(info);
            TryNativeOsCheck(info);
        }

        /// <summary>
        /// 恢复模式：只有本次本机读到了 iBoot，才向服务器查询对应 iOS 版本范围并回填页面。
        /// 本次读不到 iBoot 时保持未知，不查询、不用历史 iBoot 或服务器数据补全。
        /// </summary>
        private void UpdateRecoveryIosFromIboot(RecoveryDeviceInfo info)
        {
            try
            {
                var limited = _limitedInfo;
                if (limited == null) return;

                var iboot = (info.Srtg ?? "").Trim();
                if (iboot.Length == 0) return;   // 本次读不到 iBoot：保持未知

                // 当前显示的 iBoot 必须仍是本次读到的值，不能用历史缓存顶替。
                if (!string.Equals(limited.IBootVersion, iboot, StringComparison.OrdinalIgnoreCase)) return;

                if (!string.IsNullOrWhiteSpace(limited.IosVersion) && limited.IosVersion != "—") return;

                _ = LookupRecoveryIosFromServerAsync(info, limited, iboot);
            }
            catch (Exception ex)
            {
                DiagTracer.Trace("Recovery", "恢复模式 iOS 推测失败（忽略）: " + ex.Message);
            }
        }

        /// <summary>有待执行的原生系统检测时，在恢复/DFU 设备变化处推进检测结果。</summary>
        private void TryNativeOsCheck(RecoveryDeviceInfo info)
        {
            CompleteNativeOsCheck(NativeOsCheckService.TryEvaluate(info));
        }

        private void CompleteNativeOsCheck(NativeOsCheckResult? result)
        {
            if (result == null) return;
            DiagTracer.Trace("NativeCheck",
                $"检测完成: {result.Outcome} iOS={result.IosVersion} range={result.IosRange} iBoot={result.IBootVersion}");
            this.DispatcherQueue.TryEnqueue(() => _ = ShowNativeOsCheckResultAsync(result));
        }

        private async Task ShowNativeOsCheckResultAsync(NativeOsCheckResult result)
        {
            try
            {
                var panel = new StackPanel { Spacing = 10 };
                panel.Children.Add(new TextBlock
                {
                    Text = result.Verdict,
                    FontSize = 18,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    TextWrapping = TextWrapping.Wrap
                });
                panel.Children.Add(new TextBlock
                {
                    Text = result.Message,
                    FontSize = 14,
                    TextWrapping = TextWrapping.Wrap,
                    IsTextSelectionEnabled = true
                });
                if (!string.IsNullOrWhiteSpace(result.Detail))
                {
                    panel.Children.Add(new TextBlock
                    {
                        Text = result.Detail,
                        FontSize = 12,
                        TextWrapping = TextWrapping.Wrap,
                        Opacity = 0.75
                    });
                }

                var meta = new System.Text.StringBuilder();
                if (!string.IsNullOrWhiteSpace(result.DeviceName))
                    meta.AppendLine("设备：" + result.DeviceName);
                meta.AppendLine("正常模式读取的 iOS：" +
                    (string.IsNullOrWhiteSpace(result.IosVersion) ? "—" : result.IosVersion) +
                    (string.IsNullOrWhiteSpace(result.IosBuild) ? "" : "（" + result.IosBuild + "）"));
                if (!string.IsNullOrWhiteSpace(result.IosRange))
                    meta.AppendLine("iBoot 对应系统范围：" + result.IosRange);
                meta.AppendLine("恢复模式 iBoot：" +
                    (result.Outcome == NativeOsCheckOutcome.ImperfectDowngrade
                        ? "未读取（设备进入 DFU）"
                        : string.IsNullOrWhiteSpace(result.IBootVersion) ? "—" : result.IBootVersion));
                panel.Children.Add(new TextBlock
                {
                    Text = meta.ToString().TrimEnd(),
                    FontSize = 12,
                    TextWrapping = TextWrapping.Wrap,
                    IsTextSelectionEnabled = true
                });
                panel.Children.Add(new TextBlock
                {
                    Text = "本结果仅基于正常模式读取的 iOS、本地读取的 iBoot 与服务器联网匹配的范围，不能替代完整验机。",
                    FontSize = 11,
                    TextWrapping = TextWrapping.Wrap,
                    Opacity = 0.65
                });

                var dialog = new AppDialogContent
                {
                    RequestedTheme = Helpers.ThemeHelper.DialogTheme(),
                    Title = "原生系统检测结果",
                    Content = panel,
                    CloseButtonText = "知道了",
                    XamlRoot = RootGrid.XamlRoot
                };
                await dialog.ShowAsync();
            }
            catch (Exception ex)
            {
                App.Log("显示原生系统检测结果失败（忽略）: " + ex.Message);
            }
        }

        /// <summary>
        /// 恢复模式：按本次本机读到的 iBoot 联网查询服务器上的 iOS 版本范围。
        /// 只有 iBoot 仍有效时才回填页面并结算原生系统检测；请求带 iBoot 和机型，不带序列号 / ECID。
        /// </summary>
        private async Task LookupRecoveryIosFromServerAsync(RecoveryDeviceInfo info, LimitedDeviceInfo limited, string iboot)
        {
            try
            {
                if (IsRestoring) return;
                // 只按 iBoot 查询服务器的完整版本范围。
                // 带 product 时，服务器会优先命中该机型的历史设备上报，把范围收窄成单个版本
                // （例如 iBoot-1940.10.58 被收窄成只有 7.1，而不是完整范围 7.1-7.1.2）。
                var guess = await IbootMapService.LookupAsync(iboot, null);
                this.DispatcherQueue.TryEnqueue(() =>
                {
                    if (IsRestoring) return;
                    if (!_recoveryMode || !ReferenceEquals(_limitedInfo, limited)) return;
                    // 异步回来时 iBoot 可能已经读失败/变更，此时不能再用服务器结果补全。
                    if (string.IsNullOrWhiteSpace(limited.IBootVersion) ||
                        limited.IBootVersion == "—" ||
                        !string.Equals(limited.IBootVersion, iboot, StringComparison.OrdinalIgnoreCase))
                        return;

                    if (guess?.Display is { Length: > 0 } display)
                        ApplyRecoveryIosGuess(limited, display, "服务器联网匹配");

                    // 联网查询完成（包括失败/无结果）时结算检测；结果范围可供原生系统检测校验。
                    CompleteNativeOsCheck(
                        NativeOsCheckService.TryEvaluateWithServerRange(info, iboot, guess));
                });
            }
            catch (Exception ex)
            {
                DiagTracer.Trace("Recovery", "服务器 iBoot 反查失败（忽略）: " + ex.Message);
            }
        }

        /// <summary>把推测出的 iOS 版本回填到当前恢复 / DFU 页面（仅当仍显示同一台设备）。</summary>
        private void ApplyRecoveryIosGuess(LimitedDeviceInfo limited, string display, string source)
        {
            if (string.IsNullOrWhiteSpace(display)) return;
            if (!ReferenceEquals(_limitedInfo, limited)) return;
            limited.IosVersion = display;
            if (ContentFrame.Content is LimitedModePage p)
                p.UpdateIosVersion(display);
            DiagTracer.Trace("Recovery", $"iOS 版本由{source}推测：{display}");
        }

        /// <summary>
        /// 恢复 / DFU 模式下的机型识别（按可靠性降级）：
        /// PRODUCT → ECID 缓存 → 本地板型表（CPID+BDID）→ 兜底文案（SoC + BDID）。
        /// 恢复 / DFU 模式不向服务器查询设备资料，因此结果只来自本地。
        /// </summary>
        private static string ResolveRecoveryModel(RecoveryDeviceInfo info)
        {
            if (!string.IsNullOrWhiteSpace(info.Model)) return info.Model;

            if (!string.IsNullOrWhiteSpace(info.ProductType))
            {
                var n = DeviceModelMap.Resolve(info.ProductType).Name;
                return string.IsNullOrWhiteSpace(n) || n == info.ProductType ? info.ProductType : n;
            }

            if (!string.IsNullOrWhiteSpace(info.Product))
            {
                var n = DeviceModelMap.Resolve(info.Product).Name;
                return string.IsNullOrWhiteSpace(n) || n == info.Product ? info.Product : n;
            }

            string? cached = DeviceIosCache.LookupProductType(info.Ecid);
            if (!string.IsNullOrWhiteSpace(cached))
            {
                var n = DeviceModelMap.Resolve(cached).Name;
                return string.IsNullOrWhiteSpace(n) || n == cached ? cached : n;
            }

            var pt = RecoveryIdentify.TryProductType(info.CpidValue, info.BdidValue);
            if (!string.IsNullOrWhiteSpace(pt))
            {
                var n = DeviceModelMap.Resolve(pt).Name;
                return string.IsNullOrWhiteSpace(n) || n == pt ? pt : n;
            }

            return RecoveryIdentify.DescribeUnknown(info.CpidValue, info.BdidValue);
        }

        /// <summary>把一台恢复 / DFU 设备做成设备切换器里的可选中项（没有 UDID）。</summary>
        private static DeviceInfo BuildRecoveryEntry(RecoveryDeviceInfo info)
        {
            var localModel = ResolveRecoveryModel(info);
            var model = string.IsNullOrWhiteSpace(localModel) ? "iOS 设备" : localModel;
            var mode = string.IsNullOrWhiteSpace(info.ModeText) ? "恢复模式" : info.ModeText;
            return new DeviceInfo
            {
                Udid = null,
                IsRecovery = true,
                RecoveryKey = info.Ecid + ":" + info.Mode,
                DeviceName = model + "（" + mode + "）",
                ProductType = !string.IsNullOrWhiteSpace(info.ProductType) ? info.ProductType : info.Product,
            };
        }

        /// <summary>退出恢复/DFU 精简模式，恢复常规边栏与导航。</summary>
        private void ExitRecoveryMode(bool preserveCurrentPage = false)
        {
            if (!_recoveryMode) return;
            bool keepCurrentPage = preserveCurrentPage && ShouldKeepCurrentPageOnDeviceModeTransition();
            _recoveryMode = false;
            _recoveryInfo = null;
            _notifiedRecoveryKey = null;   // 退出后再次进入同一台恢复设备要重新通知
            ExitLimitedMode(keepCurrentPage);
            // 恢复设备仍在时，切换器里要继续保留它（用户还能再选回来）
            _ = RefreshSidebarDevicesAsync();
        }

        // ---- 边栏全局设备选择器 ----

        private void DevicePickerButton_Click(object sender, RoutedEventArgs e)
        {
            // 边栏处于收起态（Minimal/Compact）时，先展开边栏以便显示设备选择框，
            // 记录“自动展开”标记，选择完成（或关闭浮层）后再收回。
            if (NavView.DisplayMode != NavigationViewDisplayMode.Expanded)
            {
                _autoCollapsePane = true;
                NavView.IsPaneOpen = true;
            }
            // Button.Flyout 会随点击自动弹出；此处顺带刷新设备列表（可能刚插了新设备）
            _ = RefreshSidebarDevicesAsync();
        }

        private void SidebarDeviceCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressSidebarCombo) return;
            if (SidebarDeviceCombo.SelectedItem is not DeviceInfo d) return;

            // 恢复 / DFU 设备（没有 UDID）：切换到精简界面。
            // 它和普通设备并列出现在切换器里，这样两台设备同时插着时用户可以自己选。
            if (d.IsRecovery)
            {
                var info = _recoveryDevice;
                if (info != null) ShowRecoveryMode(info);
                DevicePickerFlyout.Hide();
                CollapsePickerIfNeeded();
                return;
            }

            if (string.IsNullOrEmpty(d.Udid)) return;

            // 从恢复模式切回普通设备：先退出精简界面，再重新做一次信任检测。
            // 不能只改全局 UDID —— ContentFrame 还停在 LimitedModePage 上。
            if (_recoveryMode)
            {
                ExitRecoveryMode();
                _trustCheckedUdid = null;
                _trustRejectedUdid = null;
                App.SetSelectedDevice(d.Udid);
                _ = RetryDetection();
                CollapsePickerIfNeeded();
                return;
            }

            App.SetSelectedDevice(d.Udid);    // 全局生效：所有页面即时切换
            DevicePickerFlyout.Hide();

            // 精简模式下切换设备 = 在「精简」与「正常」之间切换：
            // 选到一台普通设备就退出精简界面，重新走一次信任检测（可信任则直接回主界面）。
            if (_trustLimitedMode)
            {
                _trustLimitedMode = false;
                _trustCheckedUdid = null;
                _trustRejectedUdid = null;
                ExitLimitedMode();
                _ = RetryDetection();
            }

            CollapsePickerIfNeeded();
        }

        /// <summary>选择完成后把为选设备而临时展开的边栏收回。</summary>
        private void CollapsePickerIfNeeded()
        {
            if (_autoCollapsePane)
            {
                NavView.IsPaneOpen = false;   // 选完自动收回边栏
                _autoCollapsePane = false;
            }
        }

        private void DevicePickerFlyout_Closed(object sender, object e)
        {
            // 用户未选择直接关闭浮层：若此前为选设备而临时展开，则收回边栏
            if (_autoCollapsePane)
            {
                NavView.IsPaneOpen = false;
                _autoCollapsePane = false;
            }
        }

        // ---- 标题栏账户入口 / 登录页（功能预留，暂不实现真实登录） ----

        /// <summary>
        /// imag:// 分享链接：直接打开云验机并查看指定 6 位码。
        ///
        /// 查看报告不依赖连接设备（数据在服务器上），所以这里直接导航 ContentFrame，
        /// 不走多任务宿主 —— 否则没有设备时会被引导页挡在外面。
        /// </summary>
        public void OpenCloudCheck(string code)
        {
            if (string.IsNullOrWhiteSpace(code)) return;
            try
            {
                Activate();
                Pages.CloudCheckPage.PendingCode = code.Trim().ToUpperInvariant();

                // 无设备时主界面被引导页盖着：临时让出来，离开云验机后自动恢复
                if (GateFrame.Visibility == Visibility.Visible && NavView.Visibility != Visibility.Visible)
                {
                    _cloudFromGate = true;
                    AnimationHelper.SettleOpacity(NavView);
                    AnimationHelper.SettleOpacity(ContentFrame);
                    AnimationHelper.SettleOpacity(GateFrame);
                    GateFrame.Visibility = Visibility.Collapsed;
                    NavView.Visibility = Visibility.Visible;
                }

                ContentFrame.Navigate(typeof(Pages.CloudCheckPage), App.SelectedDeviceUdid,
                                      new SuppressNavigationTransitionInfo());
                AnimationHelper.FadeIn(ContentFrame, AppSettings.Instance.ReduceEffects);
                UpdateTitleBarTabs("MultiTask");

                if (MultiTaskNavItem != null)
                {
                    _suppressSelectionNav = true;
                    try { NavView.SelectedItem = MultiTaskNavItem; }
                    finally { _suppressSelectionNav = false; }
                }

                App.Log("打开分享链接，查看码 " + code);
            }
            catch (Exception ex)
            {
                App.Log("打开分享链接失败: " + ex.Message);
            }
        }

        private void RestoreGateFromCloud()
        {
            _cloudFromGate = false;
            try
            {
                NavView.Visibility = Visibility.Collapsed;
                GateFrame.Visibility = Visibility.Visible;
                GateFrame.Navigate(typeof(ConnectionGatePage), this);
            }
            catch (Exception ex)
            {
                App.Log("恢复引导页失败（忽略）: " + ex.Message);
            }
        }

        /// <summary>标题栏账户按钮：点击进入登录页；若边栏尚无账户标签则插入，并切到该页。</summary>
        private void AccountButton_Click(object sender, RoutedEventArgs e)
        {
            OpenAccount();
        }

        /// <summary>
        /// 打开登录页。直接导航 ContentFrame（不依赖 SelectedItem 触发 SelectionChanged，
        /// 因程序化设置 SelectedItem 不一定会触发该事件）；并在无设备时临时让主界面可见以承载登录页。
        /// </summary>
        /// <param name="force">true = 绕过「开发人员模式」限制（设置页顶部的账户选项卡用）</param>
        public void OpenAccount(bool force = false)
        {
            // 账户 / 登录入口常显：开发者模式的准入是「登录 + 后台授权」，
            // 登录入口若跟着开发者模式隐藏，新用户将无法登录，也无法被授权。
            _ = force;
            try
            {
                EnsureAccountMenuItem();

                // 无设备时主界面(NavView)被收起、引导页(GateFrame)在前：临时切换以便显示登录页。
                if (GateFrame.Visibility == Visibility.Visible && NavView.Visibility != Visibility.Visible)
                {
                    _accountFromGate = true;
                    // ★ NavView 上一次是被 CrossFade 淡出的，淡出动画结束后 Composition
                    //   仍持有 Visual.Opacity=0。只把 Visibility 改回 Visible 会得到一个
                    //   「控件都在、Tab 能选中，但整页透明」的空白窗口 —— 正是本 bug。
                    //   显示前先把三层强制复位为可见且不带动画。
                    AnimationHelper.SettleOpacity(NavView);
                    AnimationHelper.SettleOpacity(ContentFrame);
                    AnimationHelper.SettleOpacity(GateFrame);
                    GateFrame.Visibility = Visibility.Collapsed;
                    NavView.Visibility = Visibility.Visible;
                }

                // 直接导航到登录页（核心修复：不再依赖 SelectionChanged 是否触发）
                NavigateByTag("Account", AppSettings.Instance.ReduceEffects);

                // 尽力同步边栏高亮（若 SelectionChanged 真触发，会再次导航到同一页，幂等无害）
                if (_accountMenuItem != null)
                {
                    try { NavView.SelectedItem = _accountMenuItem; } catch { /* 忽略：高亮非必需 */ }
                }
            }
            catch (Exception ex)
            {
                App.Log("打开账户页失败（忽略）: " + ex.Message);
            }
        }

        /// <summary>
        /// 设置页顶部的账户选项卡：打开登录页 / 账户主页，关闭后回到设置而不是设备信息页。
        /// </summary>
        public void OpenAccountFromSettings()
        {
            _accountReturnTag = "Settings";
            OpenAccount(true);
        }

        /// <summary>关闭登录页：移除边栏账户标签并回到“设备信息”页；若此前为无设备状态则恢复引导页。</summary>
        public void CloseAccount()
        {
            try
            {
                RemoveAccountMenuItem();

                if (_accountFromGate)
                {
                    // 恢复无设备引导界面（设备轮询会在下一拍自行校正真实连接状态）
                    _accountFromGate = false;
                    _accountReturnTag = null;
                    NavView.Visibility = Visibility.Collapsed;
                    GateFrame.Visibility = Visibility.Visible;
                    try { GateFrame.Navigate(typeof(ConnectionGatePage), this); } catch { }
                    return;
                }

                // 从设置页进来的：关掉账户后回到设置，不要莫名其妙跳到设备信息
                var backTag = _accountReturnTag;
                _accountReturnTag = null;
                if (!string.IsNullOrEmpty(backTag))
                {
                    NavigateByTag(backTag!, AppSettings.Instance.ReduceEffects);
                    SelectSidebarItem(backTag!);
                    return;
                }

                // 有设备：直接回到设备信息页（不依赖 SelectedItem 触发导航）
                NavigateByTag("Devices", AppSettings.Instance.ReduceEffects);
                foreach (var it in NavView.MenuItems)
                {
                    if (it is NavigationViewItem ni && ni.Tag?.ToString() == "Devices")
                    {
                        try { NavView.SelectedItem = ni; } catch { }
                        break;
                    }
                }
            }
            catch (Exception ex)
            {
                App.Log("关闭账户页失败（忽略）: " + ex.Message);
            }
        }

        /// <summary>
        /// 定位常驻的边栏“账户”项（XAML 中以 Tag="Account" 定义，不再动态插入）。
        /// 仅用于记录引用，以便打开账户页时同步高亮选中。
        /// </summary>
        private void EnsureAccountMenuItem()
        {
            // 账户页打开时在边栏底部临时插入账户项（离开账户页即移除）
            if (_accountMenuItem != null) return;
            var item = new NavigationViewItem
            {
                Content = L.T("Shell.Content.00489ca9", "账户"),
                Tag = "Account",
                Icon = new FontIcon { Glyph = "\uE77B" }
            };
            NavView.FooterMenuItems.Add(item);
            _accountMenuItem = item;
        }

        /// <summary>
        /// 账户项已改为常驻边栏（鼠标可靠可达），不再在打开/关闭账户页时动态增删。
        /// 旧逻辑会在离开账户页时移除该项，现已移除该行为。
        /// </summary>
        private void RemoveAccountMenuItem()
        {
            if (_accountMenuItem == null) return;
            try { NavView.FooterMenuItems.Remove(_accountMenuItem); } catch { }
            _accountMenuItem = null;
        }

        /// <summary>全局选中设备变化时，同步边栏选择器的显示（设备名 / 高亮项）。</summary>
        private void OnGlobalDeviceChanged()
        {
            this.DispatcherQueue.TryEnqueue(() =>
            {
                // 恢复模式下切换器显示的是恢复设备（无 UDID），不要被普通设备的选中态顶掉
                if (_recoveryMode) return;

                var udid = App.SelectedDeviceUdid;
                DeviceInfo? sel = null;
                // 恢复设备那一项的 Udid 是 null，这里必须显式排除：
                // 否则「清空选中（udid=null）」会 null==null 命中它，把切换器显示成恢复设备。
                if (!string.IsNullOrEmpty(udid))
                    foreach (var d in _sidebarDevices)
                        if (!d.IsRecovery && d.Udid == udid) { sel = d; break; }
                _suppressSidebarCombo = true;
                // 精简模式（未信任）下故意不预选：这样用户点选「同一台」设备也能触发
                // SelectionChanged，从而切回正常模式。
                SidebarDeviceCombo.SelectedItem = KeepPickerUnselected ? null : sel;
                _suppressSidebarCombo = false;
                DevicePickerName.Text = sel?.DeviceName ?? (udid != null ? udid : "—");
                UpdateDevicePickerTitle();

                // 选中设备换了（或换回 USB）→ 重新收窄 / 放开边栏功能
                ApplyDeviceCapabilityUi();
            });
        }

        /// <summary>精简模式（未信任）下设备切换器不预选，便于点同一台设备重新进入正常模式。</summary>
        private bool KeepPickerUnselected => _trustLimitedMode;

        /// <summary>设备选择器上方的小标题：Wi-Fi 时把「只能看设备信息」直接写在用户眼前。</summary>
        private void UpdateDevicePickerTitle()
        {
            try
            {
                if (DevicePickerTitle == null) return;
                DevicePickerTitle.Text = _recoveryMode
                    ? L.T("Shell.RecoveryDevice", "恢复 / DFU 设备", "Recovery / DFU device")
                    : App.SelectedDeviceIsWireless
                        ? L.T("Shell.WifiOnly", "Wi-Fi 连接（仅设备信息）", "Wi-Fi (device info only)")
                        : L.T("Shell.PickDevice", "选择设备", "Select device");
            }
            catch { }
        }

        /// <summary>
        /// 按当前选中设备的连接方式刷新「哪些功能可用」。
        ///
        /// 规则：Wi-Fi（无线）链路只允许查看设备信息。
        /// 应用管理 / 刷机 / 工具箱一律禁用（灰掉而不是隐藏：用户仍能看到功能存在，
        /// 配合设备信息页的提示条就知道为什么点不动）；
        /// 若用户此时正停在受限页面，主动退回「设备信息」。
        /// 多任务 / 下载（固件）/ 设置 / 账户与设备链路无关，保持可用。
        /// </summary>
        /// <summary>
        /// 当前选中的设备是不是已越狱（结论来自设备信息页的探测，进程内缓存）。
        /// 「数据管理 → 文件」页签只在越狱设备上露出；媒体目录对所有设备开放。
        /// </summary>
        private static bool SelectedDeviceJailbroken()
        {
            try
            {
                string? udid = App.SelectedDeviceUdid;
                return !string.IsNullOrEmpty(udid)
                    && JailbreakDetector.TryGetCached(udid, out var result)
                    && result.Detected;
            }
            catch { return false; }
        }

        private void ApplyDeviceCapabilityUi()
        {
            try
            {
                // 精简模式（恢复 / DFU / 未信任）有自己的一套边栏，别在这里改
                if (IsLimitedMode) return;

                bool wifi = App.SelectedDeviceIsWireless;

                // 未激活设备没有可用的应用列表与相册：两个页签直接收起，激活后自动出现。
                // 激活状态还没读到时（null）按老行为显示，避免刚接上设备就闪一下。
                bool unactivated = App.SelectedDeviceActivated == false;
                // 没有普通设备时，应用管理 / 数据管理整体收起，避免在无设备引导页旁边露出空入口。
                bool hasDevice = _hasDevice;
                // 设备接上了但还没信任 / 还没解锁：只允许看设备信息页里的信任提示，
                // 应用、数据这些依赖完整会话的入口不要露出来。
                bool untrusted = hasDevice && !_uiTrusted;

                // Wi-Fi 链路上每次轮询都要重新走一次 lockdown 握手（SSL），1.5 秒一轮太密：
                // 放到 4 秒，插拔检测仍够快，设备侧压力小很多。
                if (_pollTimer != null)
                    _pollTimer.Interval = wifi ? TimeSpan.FromSeconds(4) : TimeSpan.FromMilliseconds(1500);

                if (AppsNavItem != null)
                {
                    AppsNavItem.Visibility = (!hasDevice || untrusted || unactivated)
                        ? Visibility.Collapsed : Visibility.Visible;
                    AppsNavItem.IsEnabled = !wifi;
                }
                // 数据管理走 AFC 读设备文件：Wi-Fi 链路上没有 AFC 通道，同样禁用。
                // 入口对所有已激活设备开放 —— 未越狱的设备也有媒体域（可浏览 /var/mobile/Media），
                // 越狱设备另外多出「文件」页签，能翻整机目录。
                bool jailbroken = SelectedDeviceJailbroken();
                if (DataNavItem != null)
                {
                    DataNavItem.Visibility = (!hasDevice || untrusted || unactivated)
                        ? Visibility.Collapsed : Visibility.Visible;
                    DataNavItem.IsEnabled = !wifi;
                }

                // 越狱结论是异步探测出来的：状态一变，若正停在数据管理，
                // 立刻重建标题栏页签，让「文件」跟着出现 / 消失。
                if (_lastJailbreakState != jailbroken)
                {
                    _lastJailbreakState = jailbroken;
                    if ((NavView.SelectedItem as NavigationViewItem)?.Tag?.ToString() == "Data")
                        UpdateTitleBarTabs("Data");
                }
                if (ToolboxNavItem != null) ToolboxNavItem.IsEnabled = !wifi;
                if (FlashNavItem != null)
                {
                    // 刷机本来还受「开发人员模式」控制，两者取交集
                    FlashNavItem.Visibility = AppSettings.Instance.DeveloperMode
                        ? Visibility.Visible : Visibility.Collapsed;
                    FlashNavItem.IsEnabled = !wifi;
                }

                UpdateDevicePickerTitle();

                // 正停在已收起的页面上（Wi-Fi 受限 / 未激活 / 开发人员模式关闭）→ 退回设备信息
                var tag = (NavView.SelectedItem as NavigationViewItem)?.Tag?.ToString();
                bool mustLeave;
                if (!hasDevice || untrusted)
                    mustLeave = tag is "Apps" or "Data";
                else if (wifi)
                    mustLeave = tag is "Apps" or "Flash" or "Toolbox" or "Data";
                else
                    mustLeave = unactivated && (tag is "Apps" or "Data");
                if (mustLeave)
                {
                    SelectSidebarItem("Devices");
                    if (NavView.Visibility == Visibility.Visible && ContentFrame != null)
                        NavigateByTag("Devices", AppSettings.Instance.ReduceEffects);
                }

                if (!wifi)
                {
                    _wifiLimited = false;
                    return;
                }

                if (!_wifiLimited)
                {
                    _wifiLimited = true;
                    DiagTracer.Trace("Device",
                        "Wi-Fi 连接：仅保留设备信息，应用管理 / 刷机 / 工具箱已禁用");
                }
            }
            catch (Exception ex) { App.Log("应用设备能力限制失败（忽略）: " + ex.Message); }
        }

        /// <summary>
        /// 拉取设备列表填充边栏选择器。
        /// 列表 = 全部普通设备 + （若有）一台恢复 / DFU 设备。
        /// 恢复设备没有 UDID，只作为「可选中项」存在；选中它就走 ShowRecoveryMode。
        /// 以前恢复模式下这个列表只剩一项，普通设备一插上就再也切不回恢复设备。
        /// </summary>
        /// <summary>SSH 连接状态变化：重刷边栏设备列表（已连 SSH 的设备名显示为绿色）。</summary>
        private void OnSshSessionsChanged()
        {
            try { this.DispatcherQueue.TryEnqueue(() => _ = RefreshSidebarDevicesAsync()); } catch { }
        }

        private async Task RefreshSidebarDevicesAsync()
        {
            List<DeviceInfo> normals;
            try { normals = (await Task.Run(() => _deviceService.GetDevices())).ToList(); }
            catch { normals = new List<DeviceInfo>(); }

            this.DispatcherQueue.TryEnqueue(() => ApplySidebarDevices(normals));
        }

        private void ApplySidebarDevices(List<DeviceInfo> normals)
        {
            DeviceInfo? sel = null;
            _suppressSidebarCombo = true;
            try
            {
                _sidebarDevices.Clear();
                foreach (var d in normals) _sidebarDevices.Add(d);
                if (_recoveryDevice != null) _sidebarDevices.Add(BuildRecoveryEntry(_recoveryDevice));

                sel = _recoveryMode
                    ? _sidebarDevices.FirstOrDefault(d => d.IsRecovery)
                    : _sidebarDevices.FirstOrDefault(d => !d.IsRecovery && d.Udid == App.SelectedDeviceUdid);

                if (!_recoveryMode && sel == null && normals.Count > 0)
                    sel = _sidebarDevices.First(d => !d.IsRecovery);   // 未选定时默认第一台普通设备

                // 精简模式（未信任）下故意不预选：这样用户点选「同一台」设备也能触发
                // SelectionChanged，从而切回正常模式。
                SidebarDeviceCombo.SelectedItem = (_recoveryMode || !KeepPickerUnselected) ? sel : null;
                DevicePickerName.Text = sel?.DeviceName ?? (App.SelectedDeviceUdid ?? "—");
                UpdateDevicePickerTitle();
            }
            catch (Exception ex) { App.Log("刷新边栏设备列表失败（忽略）: " + ex.Message); }
            finally { _suppressSidebarCombo = false; }

            // 下拉框重建后再写全局选中，避免 SelectionChanged 在集合半空时触发
            if (!_recoveryMode && sel != null && !sel.IsRecovery &&
                !string.Equals(sel.Udid, App.SelectedDeviceUdid, StringComparison.OrdinalIgnoreCase))
                App.SetSelectedDevice(sel.Udid);

            // 列表刚枚举过：顺手同步连接方式（同一 UDID 可能在 USB / Wi-Fi 间变化），
            // 再按可用能力刷新边栏（Wi-Fi 只留设备信息）。
            App.RefreshSelectedDeviceConnection();
            ApplyDeviceCapabilityUi();
        }

        private void NavView_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
        {
            // XAML 解析期间 IsSelected="True" 可能提前触发本事件，此时 ContentFrame 尚未创建
            if (ContentFrame is null) return;
            // 程序化选中（如打开工具后把焦点移到「多任务」）不应再次触发导航
            if (_suppressSelectionNav) return;
            if (args.SelectedItem is not NavigationViewItem item) return;

            var reduce = AppSettings.Instance.ReduceEffects;
            var tag = item.Tag?.ToString() ?? "Devices";

            // 标签点击的“缩小-弹簧回弹”反馈（可打断：重复点击会重启动画）
            AnimationHelper.PopItem(item, reduce);

            NavigateByTag(tag, reduce);
        }

        /// <summary>边栏显示模式变化（展开/收起）时，调整底部设备选择器布局：
        /// 展开态显示图标 + 设备名；收起态（窄栏）只保留图标并居中，去掉内边距、缩小图标框，
        /// 避免手机图标在紧凑宽度内被裁切（原 Padding=10 加上外边距后内容区仅约 4px，图标被挡一半）。</summary>
        private void NavView_DisplayModeChanged(NavigationView sender, NavigationViewDisplayModeChangedEventArgs args)
        {
            UpdateDeviceButtonLayout();
            // 布局完成后再按 ContentFrame 的实际位置重算
            ScheduleTabsOffset();
        }

        private void UpdateDeviceButtonLayout()
        {
            try
            {
                bool expanded = NavView.DisplayMode == NavigationViewDisplayMode.Expanded;
                DevicePickerTitle.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
                DevicePickerName.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;

                // 收起态：去掉按钮内边距、收窄外边距、缩小图标，使 20px 图标在约 24px 紧凑宽度内完整居中
                if (DevicePickerButton.Content is StackPanel sp)
                    sp.HorizontalAlignment = expanded ? HorizontalAlignment.Left : HorizontalAlignment.Center;
                DevicePickerButton.Padding = expanded ? new Thickness(10, 8, 10, 8) : new Thickness(0);
                DevicePickerFooter.Margin = expanded ? new Thickness(8, 0, 8, 12) : new Thickness(4, 0, 4, 8);
                DevicePickerIconBox.Width = expanded ? 22 : 20;
                DevicePickerIconBox.Height = expanded ? 22 : 20;
                DevicePickerIcon.FontSize = expanded ? 15 : 14;
            }
            catch { }
        }

        /// <summary>
        /// 初次进入"有设备"状态时，按当前选中的标签页加载对应内容页。
        /// </summary>
        private void NavigateSelected(bool reduce)
        {
            var tag = (NavView.SelectedItem as NavigationViewItem)?.Tag?.ToString() ?? "Devices";
            NavigateByTag(tag, reduce);
        }

        /// <summary>
        /// 切换到目标标签页。使用 SuppressNavigationTransitionInfo 做瞬时内容替换，
        /// 再由 Composition 的 FadeIn 做淡入——这样彻底避开 XAML 导航过渡在快速连点时的
        /// 死锁/卡死，且 FadeIn 可被打断。
        /// </summary>
        private void NavigateByTag(string tag, bool reduce)
        {
            // 精简模式（恢复 / DFU / pwnedDFU / 未信任）：设备信息 = 精简信息页。
            // 恢复类精简模式额外允许工具箱 / 多任务 / 下载（里面的 Pwn、Ramdisk 工具依赖这些入口）；
            // 账户页在每种精简模式下都必须可打开（顶部账户按钮和设置入口不能变成死按钮）；
            // 未信任精简模式仍然只开放设备信息 / 刷机 / 设置 / 账户。
            if (IsLimitedMode)
            {
                // 「下载」不是页面，直接打开下载任务工具（打开后会进入多任务页承载）。
                if (_recoveryMode && tag == "Download")
                {
                    OpenToolById("download");
                    return;
                }

                var limitedType = tag switch
                {
                    "Devices" => IsRamdiskSession ? typeof(iMag.Pages.DfuModePage) : typeof(LimitedModePage),
                    "Flash" => typeof(FlashPage),
                    "Settings" => typeof(SettingsPage),
                    "Toolbox" when _recoveryMode => typeof(ToolboxPage),
                    "MultiTask" when _recoveryMode => typeof(MultiTaskPage),
                    // 恢复 / DFU 下也要能打开账户页；这里和正常导航共用同一套封禁/登录判定。
                    "Account" => OnlineGate.Banned ? typeof(BannedPage)
                                : AccountService.Instance.IsSignedIn ? typeof(AccountPage) : typeof(LoginPage),
                    _ => null
                };
                if (limitedType == null) return;

                try
                {
                    if (IsRamdiskSession) iMag.Pages.DfuModePage.RamdiskMode = true;
                    object? p = limitedType == typeof(LimitedModePage) ? _limitedInfo : null;
                    ContentFrame.Navigate(limitedType, p, new SuppressNavigationTransitionInfo());
                    AnimationHelper.FadeIn(ContentFrame, reduce);
                    UpdateTitleBarTabs(tag);
                    if (ContentFrame.Content is FlashPage lfp) lfp.SelectTab(_flashTab);
                }
                catch (Exception ex)
                {
                    App.Log($"精简模式下导航到 {tag} 失败（忽略）: " + ex.Message);
                }
                return;
            }

            // 边栏「下载」入口：不是普通页面，而是直接打开「下载任务」工具
            if (tag == "Download")
            {
                OpenToolById("download");
                return;
            }

            // 无设备时应用管理 / 数据管理入口已经收起，代码也不要绕过去打开空页面。
            if ((!_hasDevice || IsNormalTrustPending) && (tag == "Apps" || tag == "Data"))
            {
                ApplyDeviceCapabilityUi();
                return;
            }

            // Wi-Fi 连接只允许查看设备信息：这些标签即使被程序化选中也不导航过去，
            // 顺便把边栏状态刷新到最新（ApplyDeviceCapabilityUi 会自动退回设备信息）。
            if (App.SelectedDeviceIsWireless && tag is "Apps" or "Flash" or "Toolbox" or "Data")
            {
                ApplyDeviceCapabilityUi();
                return;
            }

            // 离开“账户”页（前往其它标签页）时移除边栏账户标签；停留在账户页则保留。
            if (tag != "Account") RemoveAccountMenuItem();

            var (type, param) = tag switch
            {
                "Devices" => (typeof(DevicesPage), (object?)null),
                "Apps" => (typeof(AppsPage), (object?)null),
                "Data" => (typeof(DataManagerPage), (object?)null),
                "Flash" => (typeof(FlashPage), (object?)null),
                "Toolbox" => (typeof(ToolboxPage), (object?)null),
                "MultiTask" => (typeof(MultiTaskPage), (object?)null),
                "Settings" => (typeof(SettingsPage), (object?)null),
                // 封禁优先：直接进「已封禁」页；其次已登录进账户主页，未登录进登录页
                "Account" => (OnlineGate.Banned ? typeof(BannedPage)
                                : AccountService.Instance.IsSignedIn ? typeof(AccountPage) : typeof(LoginPage),
                              (object?)null),
                _ => (typeof(PlaceholderPage), (object?)tag)
            };

            try
            {
                ContentFrame.Navigate(type, param, new SuppressNavigationTransitionInfo());
                AnimationHelper.FadeIn(ContentFrame, reduce);

                // 应用管理 / 刷机的标签已移到标题栏：按当前页面生成标签并恢复选中项
                UpdateTitleBarTabs(tag);
                if (ContentFrame.Content is AppsPage ap) ap.SelectTab(_appsTab);
                else if (ContentFrame.Content is FlashPage fp) fp.SelectTab(_flashTab);
                else if (ContentFrame.Content is DataManagerPage dm) dm.SelectTab(_dataTab);
            }
            catch (Exception ex)
            {
                App.Log($"导航到 {tag} 失败（忽略）: " + ex.Message);
            }
        }

        private void OnSettingsChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(AppSettings.Theme))
            {
                ApplyTheme(true);
                SyncTrayFromSettings();   // 托盘图标「跟随应用主题」时要跟着换深浅
            }
            else if (e.PropertyName == nameof(AppSettings.Transparency))
                ApplyTransparency();
            else if (e.PropertyName == nameof(AppSettings.ReduceEffects))
                // 减弱动效开关切换时重新套用主题：保证背景/文字/亚克力始终一致，
                // 避免开启减弱动效后背景与文字配色不同步（浅底浅字之类）。
                ApplyTheme(false);
            else if (e.PropertyName == nameof(AppSettings.UserName))
            {
                if (AccountNameText != null)
                    AccountNameText.Text = AppSettings.Instance.UserName;
            }
            else if (e.PropertyName == nameof(AppSettings.DeveloperMode))
                UpdateDeveloperItemsVisibility();
            else if (e.PropertyName == nameof(AppSettings.TrayMuted) ||
                     e.PropertyName == nameof(AppSettings.TrayIconTheme))
                SyncTrayFromSettings();
        }

        /// <summary>
        /// 按「开发人员模式」开关决定未完成功能（目前为「刷机」）是否出现在边栏：
        /// 关闭时隐藏，并在其被选中时退回设备信息页；开启时恢复显示。
        /// </summary>
        private void UpdateDeveloperItemsVisibility()
        {
            try
            {
                // 精简模式（恢复 / DFU / pwnedDFU / 未信任）由 ShowLimitedMode 接管边栏，
                // 勿按开发者模式改可见性
                if (IsLimitedMode) return;

                bool on = AppSettings.Instance.DeveloperMode;

                // 未开发完成的功能一律收进开发人员模式：刷机页、数据管理。
                // 注意：①多任务不能收 —— 工具箱打开的工具全在多任务页里，藏了工具箱就没法用；
                // ②账户（登录/退出）入口也不能收 —— 开发者模式要求「登录 + 后台授权」，
                // 隐藏登录入口会导致新用户无法登录、已登录用户无法退出（死锁）。
                if (FlashNavItem != null)
                    FlashNavItem.Visibility = on ? Visibility.Visible : Visibility.Collapsed;   // 刷机未完成，收进开发人员模式
                if (DataNavItem != null)
                    DataNavItem.Visibility = Visibility.Visible;   // 数据管理对所有人开放（媒体目录）
                if (MultiTaskNavItem != null)
                    MultiTaskNavItem.Visibility = Visibility.Visible;
                if (AccountButton != null)
                    AccountButton.Visibility = Visibility.Visible;
                if (_accountMenuItem != null)
                    _accountMenuItem.Visibility = Visibility.Visible;

                // 开发者模式切换后，应用管理的「应用市场」标签要立刻跟着出现 / 消失
                if (ContentFrame?.Content is AppsPage) UpdateTitleBarTabs("Apps");

                UpdateTitleBarPassthrough();

                // 开发人员模式只决定「刷机」是否露出；Wi-Fi 链路还要再收一层
                ApplyDeviceCapabilityUi();

                if (on) return;

                // 关闭开发人员模式时，若正停在被隐藏的页面上，退回设备信息页
                // （多任务 / 账户 / 登录页都不隐藏，不需要在这里踢出去）
                if (ReferenceEquals(NavView.SelectedItem, FlashNavItem))
                {
                    foreach (var it in NavView.MenuItems)
                    {
                        if (it is NavigationViewItem ni && ni.Tag?.ToString() == "Devices")
                        {
                            try { NavView.SelectedItem = ni; } catch { }
                            break;
                        }
                    }
                    if (NavView.Visibility == Visibility.Visible && ContentFrame != null)
                        NavigateByTag("Devices", AppSettings.Instance.ReduceEffects);
                }
            }
            catch (Exception ex) { App.Log("更新开发人员功能可见性失败（忽略）: " + ex.Message); }
        }

        /// <summary>从工具/多任务返回工具箱页（供工具页返回按钮调用）。</summary>
        public void ShowToolbox()
        {
            try
            {
                // Wi-Fi 只允许看设备信息：不要把用户带回（已禁用的）工具箱
                if (App.SelectedDeviceIsWireless)
                {
                    SelectSidebarItem("Devices");
                    NavigateByTag("Devices", AppSettings.Instance.ReduceEffects);
                    return;
                }

                NavigateByTag("Toolbox", AppSettings.Instance.ReduceEffects);
                SelectSidebarItem("Toolbox");
            }
            catch (Exception ex) { App.Log("返回工具箱失败（忽略）: " + ex.Message); }
        }

        /// <summary>跳到「多任务」页（账号主页「云验机」打开工具时用）。</summary>
        public void ShowMultiTask()
        {
            try
            {
                NavigateByTag("MultiTask", AppSettings.Instance.ReduceEffects);
                SelectSidebarItem("MultiTask");
            }
            catch (Exception ex) { App.Log("打开多任务失败（忽略）: " + ex.Message); }
        }

        /// <summary>
        /// 按「设置 → 个性化 → 边栏」里保存的顺序重排边栏顶部图标。
        /// 启动时调用一次；用户在设置页改动后也会调用，此时保留当前选中项。
        /// </summary>
        public void ApplySidebarOrder()
        {
            try
            {
                // 界面还没载入就不要动 NavigationView 的项集合（构造期动它会崩）
                if (!_rootLoaded) return;

                var curTag = (NavView.SelectedItem as NavigationViewItem)?.Tag?.ToString();
                SidebarLayout.Apply(NavView);
                if (!string.IsNullOrEmpty(curTag)) SelectSidebarItem(curTag!);
            }
            catch (Exception ex) { App.Log("应用边栏顺序失败（忽略）: " + ex.Message); }
        }

        /// <summary>
        /// 程序化选中边栏项（不触发再次导航）。
        /// 打开工具进入「多任务」后调用，把焦点从「工具箱」移开，
        /// 否则再次点击工具箱不会触发 SelectionChanged。
        /// </summary>
        public void SelectSidebarItem(string tag)
        {
            try
            {
                NavigationViewItem? target = null;
                foreach (var it in NavView.MenuItems)
                    if (it is NavigationViewItem ni && ni.Tag?.ToString() == tag) { target = ni; break; }
                if (target == null)
                {
                    foreach (var it in NavView.FooterMenuItems)
                        if (it is NavigationViewItem ni && ni.Tag?.ToString() == tag) { target = ni; break; }
                }
                if (target == null) return;

                _suppressSelectionNav = true;
                try { NavView.SelectedItem = target; }
                finally { _suppressSelectionNav = false; }
            }
            catch (Exception ex) { App.Log("选中边栏项失败（忽略）: " + ex.Message); }
        }

        /// <summary>DFU / 恢复精简页的“去刷机”按钮入口。</summary>
        public void OpenFlashPage()
        {
            try
            {
                if (!IsLimitedMode) return;
                SelectSidebarItem("Flash");
                NavigateByTag("Flash", AppSettings.Instance.ReduceEffects);
            }
            catch (Exception ex)
            {
                App.Log("打开刷机页失败（忽略）: " + ex.Message);
            }
        }

        /// <summary>右键「多任务」→ 清空所有后台任务（二次确认）。</summary>
        private async void ClearMultiTasks_Click(object sender, RoutedEventArgs e)
        {
            if (MultiTaskManager.Sessions.Count == 0) return;
            if (!await MultiTaskManager.ConfirmCloseAllAsync(RootGrid.XamlRoot)) return;

            bool allClosed = MultiTaskManager.CloseAll();
            if (ContentFrame?.Content is MultiTaskPage mt) mt.Refresh();

            if (!allClosed)
            {
                try
                {
                    var d = new AppDialogContent
                    {
                        RequestedTheme = global::iMag.Helpers.ThemeHelper.DialogTheme(),
                        Title = L.T("Shell.Download.BusyTitle", "下载任务未结束", "Downloads still running"),
                        Content = L.T("Shell.Download.BusyBody",
                            "还有固件正在下载，下载任务工具已保留。请先暂停或停止这些任务。",
                            "Firmware is still downloading, so the Downloads tool stays open. Pause or stop those tasks first."),
                        CloseButtonText = L.T("Shell.Download.BusyOk", "知道了", "Got it"),
                        XamlRoot = RootGrid.XamlRoot
                    };
                    await d.ShowAsync();
                }
                catch { }
            }
        }

        /// <summary>
        /// 按工具 id 直接打开（边栏「下载」入口、固件浏览页的「查看下载任务」等）。
        /// 打开后会切到「多任务」页承载该工具。
        /// </summary>
        public void OpenToolById(string id)
        {
            try
            {
                ToolRegistry.RefreshPluginTools();
                var tool = ToolRegistry.All.FirstOrDefault(t => t.Id == id);
                if (tool == null) return;

                MultiTaskManager.OpenTool(tool, App.SelectedDeviceUdid);

                if (ContentFrame.Content is MultiTaskPage mt) mt.Refresh();
                else NavigateByTag("MultiTask", AppSettings.Instance.ReduceEffects);

                SelectSidebarItem("MultiTask");
            }
            catch (Exception ex) { App.Log("打开工具失败（忽略）: " + ex.Message); }
        }

        /// <summary>按当前页面重建标题栏标签（应用管理：本机/市场；刷机：升级/降级/专业）。</summary>
        private void UpdateTitleBarTabs(string tag)
        {
            PageTabsPanel.Children.Clear();
            PageTabsPanel.Visibility = Visibility.Collapsed;

            if (tag == "Apps")
            {
                // 「应用市场」尚未开发完：只在开发人员模式下露出
                bool dev = AppSettings.Instance.DeveloperMode;
                if (!dev && _appsTab == "Market") _appsTab = "Local";

                AddTitleTab(L.T("Apps.Tab.Local", "本机应用", "Installed"), "Local", _appsTab == "Local");
                if (dev) AddTitleTab(L.T("Apps.Tab.Market", "应用市场", "Market"), "Market", _appsTab == "Market");
                PageTabsPanel.Visibility = Visibility.Visible;
            }
            else if (tag == "Flash")
            {
                AddTitleTab(L.T("Flash.Tab.Upgrade", "刷机升级", "Upgrade"), "Upgrade", _flashTab == "Upgrade");
                AddTitleTab(L.T("Flash.Tab.Downgrade", "刷机降级", "Downgrade"), "Downgrade", _flashTab == "Downgrade");
                AddTitleTab(L.T("Flash.Tab.Pro", "专业刷机", "Advanced"), "Pro", _flashTab == "Pro");
                PageTabsPanel.Visibility = Visibility.Visible;
            }
            else if (tag == "Data")
            {
                // 数据管理：照片（带相册树）/ 视频（平铺全部视频）/ 文件（整机目录）/ 媒体目录（媒体域）
                bool jailbroken = SelectedDeviceJailbroken();

                // 照片 / 视频走 AFC 读 DCIM，未越狱也能用，但产品上只对越狱与开发者模式开放；
                // 其余设备（未越狱 / 越狱了但没装 afc2add）只留「媒体目录」——那是媒体域里必定够得着的地方。
                bool photos = jailbroken || AppSettings.Instance.DeveloperMode;

                if (!photos && _dataTab is "Photos" or "Videos") _dataTab = "MediaDir";
                if (!jailbroken && _dataTab == "Files") _dataTab = photos ? "Photos" : "MediaDir";
                if (_dataTab is not ("Photos" or "Videos" or "Files" or "MediaDir"))
                    _dataTab = photos ? "Photos" : "MediaDir";

                if (photos)
                {
                    AddTitleTab(L.T("Data.Tab.Photos", "照片", "Photos"), "Photos", _dataTab == "Photos");
                    AddTitleTab(L.T("Data.Tab.Videos", "视频", "Videos"), "Videos", _dataTab == "Videos");
                }
                if (jailbroken)
                    AddTitleTab(L.T("Data.Tab.Files", "文件", "Files"), "Files", _dataTab == "Files");
                AddTitleTab(L.T("Data.Tab.MediaDir", "媒体目录", "Media folder"), "MediaDir", _dataTab == "MediaDir");
                PageTabsPanel.Visibility = Visibility.Visible;
            }

            UpdateTitleBarTabsOffset();
            // 等一次布局，边栏宽度就绪后再算一次
            ScheduleTabsOffset();
        }

        /// <summary>
        /// 让标题栏标签的左边缘与应用管理 / 刷机页内容的左边缘对齐（边栏展开/收起都会自适应）。
        /// 以 ContentFrame 相对 RootGrid 的真实 X 坐标为基准，再加页面根 Grid 的 16px 边距；
        /// 取不到布局信息时退回按边栏宽度估算。
        /// </summary>
        private void UpdateTitleBarTabsOffset()
        {
            try
            {
                double left = 16;
                try
                {
                    var t = ContentFrame.TransformToVisual(RootGrid);
                    var p = t.TransformPoint(new Windows.Foundation.Point(0, 0));
                    if (!double.IsNaN(p.X) && p.X >= 0) left = p.X + 16;
                    else throw new InvalidOperationException("无效坐标");
                }
                catch
                {
                    double paneWidth = NavView.DisplayMode switch
                    {
                        NavigationViewDisplayMode.Expanded => NavView.OpenPaneLength,
                        NavigationViewDisplayMode.Compact => NavView.CompactPaneLength,
                        NavigationViewDisplayMode.Minimal => NavView.IsPaneOpen ? NavView.OpenPaneLength : 0,
                        _ => NavView.CompactPaneLength
                    };
                    if (double.IsNaN(paneWidth) || paneWidth <= 0) paneWidth = 56;
                    left = paneWidth + 16;
                }

                PageTabsPanel.Margin = new Thickness(Math.Max(12, left), 0, 0, 0);
                UpdateTitleBarPassthrough();
            }
            catch (Exception ex) { App.Log("更新标题栏标签偏移失败（忽略）: " + ex.Message); }
        }

        /// <summary>
        /// 把「重算标签偏移」排到布局之后的低优先级队列。
        /// 边栏是瞬变宽度（无动画），一次低优先级回调即可拿到最终坐标；
        /// 连续两次保证在极端情况下也能收敛到正确位置。
        /// </summary>
        private void ScheduleTabsOffset()
        {
            this.DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, UpdateTitleBarTabsOffset);
            this.DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, UpdateTitleBarTabsOffset);
        }

        /// <summary>隐藏标题栏页面标签（设备断开 / 回到引导页 / 离开应用管理/刷机时）。</summary>
        private void HideTitleBarTabs()
        {
            PageTabsPanel.Children.Clear();
            PageTabsPanel.Visibility = Visibility.Collapsed;
            UpdateTitleBarPassthrough();
        }

        private void AddTitleTab(string text, string tag, bool active)
        {
            var btn = new Button
            {
                Content = text,
                Tag = tag,
                Background = new SolidColorBrush(Colors.Transparent),
                BorderThickness = new Thickness(0),
                Padding = new Thickness(6, 2, 6, 2),
                FontSize = 13,
                FontWeight = active ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
                Foreground = active
                    ? (Brush)Application.Current.Resources["AppTextBrush"]
                    : new SolidColorBrush(Colors.Gray)
            };
            btn.Click += TitleTab_Click;
            PageTabsPanel.Children.Add(btn);
        }

        private void TitleTab_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button btn || btn.Tag is not string tab) return;
            var tag = (NavView.SelectedItem as NavigationViewItem)?.Tag?.ToString();
            if (tag == "Apps")
            {
                _appsTab = tab;
                if (ContentFrame.Content is AppsPage ap) ap.SelectTab(tab);
            }
            else if (tag == "Flash")
            {
                _flashTab = tab;
                if (ContentFrame.Content is FlashPage fp) fp.SelectTab(tab);
            }
            else if (tag == "Data")
            {
                _dataTab = tab;
                if (ContentFrame.Content is DataManagerPage dm) dm.SelectTab(tab);
            }
            UpdateTitleBarTabs(tag ?? "");
        }

        /// <summary>
        /// 把标题栏内可交互元素（账户按钮、页面标签）的矩形标记为「非客户区 passthrough」：
        /// WinUI 才会把鼠标命中交还给控件（否则键盘可达、鼠标被标题栏吞掉）。
        /// 每次布局 / 可见性变化后重算。
        /// </summary>
        private void UpdateTitleBarPassthrough()
        {
            try
            {
                var source = InputNonClientPointerSource.GetForWindowId(this.AppWindow.Id);
                var rects = new List<RectInt32>();

                void AddRect(FrameworkElement el)
                {
                    if (el == null || el.Visibility != Visibility.Visible ||
                        el.ActualWidth <= 0 || el.ActualHeight <= 0) return;
                    double scale = RootGrid.XamlRoot?.RasterizationScale ?? 1.0;
                    var t = el.TransformToVisual(RootGrid);
                    var b = t.TransformBounds(new Windows.Foundation.Rect(
                        0, 0, el.ActualWidth, el.ActualHeight));
                    rects.Add(new RectInt32(
                        (int)Math.Round(b.X * scale),
                        (int)Math.Round(b.Y * scale),
                        (int)Math.Round(b.Width * scale),
                        (int)Math.Round(b.Height * scale)));
                }

                AddRect(AccountButton);
                AddRect(PageTabsPanel);

                source.SetRegionRects(NonClientRegionKind.Passthrough, rects.ToArray());
            }
            catch (Exception ex) { App.Log("更新标题栏按钮命中区失败（忽略）: " + ex.Message); }
        }

        /// <summary>
        /// 边栏导航文案。XAML 里写的是中文（设计时一眼能看懂），运行时按当前语言覆盖。
        /// 新增导航项时在这里补一条；没补的保持 XAML 原文，不会变成空白。
        /// </summary>
        private void ApplyShellLanguage()
        {
            try
            {
                var items = NavView.MenuItems.Concat(NavView.FooterMenuItems);
                foreach (var raw in items)
                {
                    if (raw is not NavigationViewItem item) continue;
                    if (item.Tag is not string tag) continue;

                    string? text = tag switch
                    {
                        "Devices" => L.T("Nav.Devices", "设备信息", "Device"),
                        "Apps" => L.T("Nav.Apps", "应用管理", "Apps"),
                        "Data" => L.T("Nav.Data", "数据管理", "Data"),
                        "Flash" => L.T("Nav.Flash", "刷机", "Firmware"),
                        "Toolbox" => L.T("Nav.Toolbox", "工具箱", "Toolbox"),
                        "MultiTask" => L.T("Nav.MultiTask", "多任务", "Tasks"),
                        "Download" => L.T("Nav.Download", "下载", "Downloads"),
                        "Settings" => L.T("Nav.Settings", "设置", "Settings"),
                        _ => null,
                    };
                    if (text != null) item.Content = text;
                }

                // 设备选择器的占位文案（真正有设备时由 UpdateDevicePickerTitle 覆盖）
                if (DevicePickerTitle != null)
                    DevicePickerTitle.Text = L.T("Shell.PickDevice", "选择设备", "Select device");
            }
            catch (Exception ex) { App.Log("应用界面语言失败（忽略）: " + ex.Message); }
        }

        /// <summary>
        /// 切换语言后立即刷新主窗口能刷的部分：
        /// 侧边栏导航文案、标题栏页签、设备选择器占位。
        /// 其它已打开页面里的文案在重新导航时自然换成新语言。
        /// 设置 → 外观的国旗排与「系统语言不是中文」的首次提示都会调这里。
        /// </summary>
        public void ApplyLanguageNow()
        {
            try
            {
                ApplyShellLanguage();

                try { UpdateDevicePickerTitle(); } catch { }

                string? tag = (NavView.SelectedItem as NavigationViewItem)?.Tag?.ToString();
                if (!string.IsNullOrEmpty(tag))
                {
                    try { UpdateTitleBarTabs(tag); } catch { }
                }

                App.Log($"界面语言已切换为 {L.Current}（{L.CurrentName}）");
            }
            catch (Exception ex) { App.Log("切换界面语言失败（忽略）: " + ex.Message); }
        }

        /// <summary>
        /// <summary>
        /// 「系统语言不是中文，而我们已经适配了它」的首次提示。
        /// 每台设备只问一次（<see cref="AppSettings.LanguagePromptSeen"/>）；
        /// 用户点「切换」就立即换语言并刷新主窗口，点「暂不」保持现状。
        /// </summary>
        private async Task MaybePromptLanguageAsync()
        {
            try
            {
                var s = AppSettings.Instance;
                if (s.LanguagePromptSeen) return;
                s.LanguagePromptSeen = true;

                // 用户已经明确选了语言就尊重，不再打扰
                if (!string.Equals(s.Language, L.Auto, StringComparison.OrdinalIgnoreCase)) return;

                // 跟随系统时：系统语言不是中文、资源文件真的读到（没有回落）、且已适配才问
                string want = L.Current;
                if (L.UsingFallback || string.Equals(want, L.Chinese, StringComparison.OrdinalIgnoreCase)) return;

                var option = L.Available.FirstOrDefault(o =>
                    string.Equals(o.Code, want, StringComparison.OrdinalIgnoreCase));
                if (option == null) return;

                var panel = new StackPanel { Spacing = 8 };
                panel.Children.Add(new TextBlock
                {
                    Text = L.F("Shell.LanguagePrompt.Body",
                        "iMag 已经适配你的语言，是否切换到 {0}？",
                        "iMag now supports your language. Switch to {0}?",
                        option.Name),
                    TextWrapping = TextWrapping.Wrap,
                });

                var dialog = new AppDialogContent
                {
                    RequestedTheme = global::iMag.Helpers.ThemeHelper.DialogTheme(),
                    Title = L.T("Shell.LanguagePrompt.Title", "切换界面语言", "Switch language"),
                    Content = panel,
                    PrimaryButtonText = L.T("Shell.LanguagePrompt.Yes", "切换", "Switch"),
                    CloseButtonText = L.T("Shell.LanguagePrompt.No", "暂不", "Not now"),
                    DefaultButton = ContentDialogButton.Primary,
                    XamlRoot = RootGrid.XamlRoot,
                };

                if (await dialog.ShowAsync() != ContentDialogResult.Primary)
                {
                    App.Log("用户选择暂不切换界面语言");
                    return;
                }

                s.Language = want;
                L.Reload(want);
                ApplyLanguageNow();
            }
            catch (Exception ex) { App.Log("语言切换提示失败（忽略）: " + ex.Message); }
        }

        private void ApplyTheme(bool animate)
        {
            var theme = AppSettings.Instance.Theme;

            // 关键 1：不能设置 Application.RequestedTheme 来切换主题——WinUI 3 限制它只能在
            // App 构造函数里、窗口激活前设置一次，运行时设置会抛 COMException (0x80131515)。
            //         改用根元素 RequestedTheme 做窗口级主题切换。
            // 关键 2：ElementTheme 和 ApplicationTheme 是两个不同枚举，数值含义不同，
            //         绝不能互相强转（ApplicationTheme.Dark=1 会被错当成 ElementTheme.Light=1，
            //         导致选深色变浅色、选浅色变跟随系统）。
            ThemeHelper.SetRequestedTheme(RootGrid, theme);

            // 主题三色 + 边栏控件底色：要么 350ms 过渡，要么瞬时。
            // ★ 过渡必须在 ThemeHelper 里做：Storyboard 播完是 HoldEnd（动画值继续压着画刷），
            //   得由它自己在完成回调里 Stop 并把终值写回基值，否则之后调透明度会改不动
            //   ——「透明度到 0 时切一次主题，滑块就被锁死在不透明」就是这个坑。
            if (animate && !AppSettings.Instance.ReduceEffects)
                ThemeHelper.AnimateThemeColors(theme);
            else
                ThemeHelper.ApplyThemeColors(theme);

            // 同步背景材质（色调 + 透明度），实时生效。
            // 由 SyncBackdrop 决定走哪条路：系统材质真的挂上了就用控制器，
            // 否则一律交给 DWM accent 兜底 —— 两条路**不能同时开**，
            // 同时开时 SetWindowCompositionAttribute 会把控制器设好的材质冲掉。
            SyncBackdrop(theme);
            // 系统标题栏按钮（最小化/最大化/关闭）的前景色随主题变化，与其背景（透明）统一
            UpdateTitleBarTheme();
        }

        /// <summary>
        /// 让系统标题栏按钮（最小化/最大化/关闭）的前景色随深浅色变化，
        /// 背景设为透明以露出主窗口配色，实现「标题栏与 App 统一颜色」。
        /// </summary>
        private void UpdateTitleBarTheme()
        {
            try
            {
                var tb = this.AppWindow?.TitleBar;
                if (tb == null) return;
                bool dark = AppSettings.Instance.Theme == AppTheme.Dark;
                var fg = dark ? Colors.White : Colors.Black;

                // 三键背后的那块底只能由 Button*Color 决定（标题栏其余部分才是 app 自己画的），
                // 所以它是整条标题栏里唯一「不跟透明度」的地方 —— 给不透明色就是一块实心方块。
                //
                // Win11：设成全透明。DWM 收到 alpha=0 就完全不画底色，按钮区于是和标题栏一样
                //   透出 AppChromeBrush / 亚克力，透明度滑块对右上角同样生效。
                // Win10：系统不支持标题栏自定义（IsCustomizationSupported=false），透明会被丢掉
                //   并退回系统实心块（浅色主题 + 深色系统时就是一块 #202020），只能继续用与
                //   chrome 同色的不透明底兜住。
                var chrome = ThemeHelper.ChromeColor(AppSettings.Instance.Theme);
                bool customTitleBar;
                try { customTitleBar = AppWindowTitleBar.IsCustomizationSupported(); }
                catch { customTitleBar = false; }
                var btnBg = customTitleBar
                    ? Colors.Transparent
                    : ColorHelper.FromArgb(255, chrome.R, chrome.G, chrome.B);

                tb.ForegroundColor = fg;
                tb.BackgroundColor = null;                       // 透明，露出 app 底色（亚克力）
                tb.ButtonForegroundColor = fg;
                tb.ButtonBackgroundColor = btnBg;
                tb.ButtonHoverBackgroundColor = dark
                    ? ColorHelper.FromArgb(40, 255, 255, 255)
                    : ColorHelper.FromArgb(40, 0, 0, 0);
                tb.ButtonHoverForegroundColor = fg;
                tb.ButtonPressedBackgroundColor = dark
                    ? ColorHelper.FromArgb(70, 255, 255, 255)
                    : ColorHelper.FromArgb(70, 0, 0, 0);
                tb.InactiveBackgroundColor = null;
                tb.InactiveForegroundColor = fg;
                tb.ButtonInactiveBackgroundColor = btnBg;
                tb.ButtonInactiveForegroundColor = fg;

                // ★ AppWindowTitleBar 的 Button*Color 在 Win11 上并不总是被采纳：
                //   实测浅色主题下按钮区仍被 DWM 按「系统是深色」画成 #202020 的黑块，
                //   而按钮字形却跟着 ButtonForegroundColor 变成了黑 —— 黑底黑字，一片糊。
                //   DWM 真正认的是 DWMWA_USE_IMMERSIVE_DARK_MODE：把它跟 App 主题对齐，
                //   标题栏（含按钮底色的默认值、边框）才会跟窗口同一个色系。
                int useDark = dark ? 1 : 0;
                var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
                if (hwnd != IntPtr.Zero &&
                    DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref useDark, sizeof(int)) != 0)
                {
                    // 20H1 之前的系统用 19 这个旧编号
                    DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE_BEFORE_20H1, ref useDark, sizeof(int));
                }
            }
            catch (Exception ex)
            {
                App.Log("更新标题栏主题失败（忽略）: " + ex.Message);
            }
        }

        /// <summary>
        /// 将当前主题与透明度同步进亚克力控制器（实时，无需重启）。
        /// 每次都重新套用一次配置，强制材质刷新——否则单独改 TintOpacity 后往往
        /// 要等下一次主题切换才会重绘（表现就是“透明度要切一次深浅色才生效”）。
        /// </summary>
        private void SyncAcrylic(AppTheme theme)
        {
            if (_acrylic == null || _backdropConfig == null) return;
            try
            {
                // 先把主题 / 激活态写进配置，再改控制器属性：反过来（先改属性后切主题）
                // 会让控制器用旧主题的默认值渲染一帧，深浅色切换时出现过「整块糊掉」。
                _backdropConfig.Theme = theme == AppTheme.Dark
                    ? SystemBackdropTheme.Dark
                    : SystemBackdropTheme.Light;
                // 常驻 true：绝不能随窗口焦点变化，否则一切走后台就退化成 Fallback 纯色。
                // SetTitleBar / 重新挂接 backdrop target 后这里再补一次，防止被系统重置。
                if (!_backdropConfig.IsInputActive)
                    _backdropConfig.IsInputActive = true;

                int t = AppSettings.Instance.Transparency;            // 0..90
                // 0 → 1.0（不透明）；90 → 0.02（几乎只剩模糊，不再压暗画面）。
                // 旧映射是 1 - t/100（90 → 0.10），拉满时仍有约 10% 着色，看起来不够透。
                double tintOpacity = 1.0 - (t / 90.0) * 0.98;
                _acrylic.TintOpacity = (float)Math.Clamp(tintOpacity, 0.02, 1.0);

                // ★ 必须连 LuminosityOpacity 一起设，否则上面那行完全不起作用。
                //   DesktopAcrylicController 的「亮度层」默认是 1.0（整层不透明），
                //   只改 TintOpacity 的话滑块拖到头也只是着色变淡、颜色饱和度变了，
                //   窗口本身一点都不会变透 —— 这就是「0-90 无任何变化」的真正原因。
                //   两层一起降才是真的透出桌面（微软在 WinUI 3 里没把这个默认值改掉）。
                _acrylic.LuminosityOpacity = (float)Math.Clamp(tintOpacity, 0.02, 1.0);

                var baseColor = theme == AppTheme.Dark
                    ? ColorHelper.FromArgb(255, 0x20, 0x20, 0x20)
                    : ColorHelper.FromArgb(255, 0xF3, 0xF3, 0xF3);
                _acrylic.TintColor = baseColor;

                // FallbackColor 是「材质渲染不出来时」用的纯色底（省电模式 / 系统关闭透明效果 /
                // 远程桌面 / 显卡不支持）。这里以前让它跟着滑块一路降到全透明，结果是：
                // 一旦真的退回 Fallback，窗口背后什么都没有，只剩 WinUI 的「无材质主题纯色」，
                // 看着就像一块死白（深色下死黑）。所以给它留一个下限 —— 退化时是一块能看清字的
                // 半透明底色，而不是一个洞。
                byte fallbackAlpha = (byte)Math.Clamp(255 - (int)Math.Round(t * 1.7), 76, 255);
                _acrylic.FallbackColor = ColorHelper.FromArgb(fallbackAlpha, baseColor.R, baseColor.G, baseColor.B);

                // 重新套用配置以强制亚克力立即重绘（修复透明度需切主题才生效的问题）
                _acrylic.SetSystemBackdropConfiguration(_backdropConfig);

                // 这两行是「材质到底在不在渲染」的唯一线索：参数正常、窗口却还是纯色，
                // 就说明 target 已被系统摘掉 —— 这种情况改参数没用，只能 rebuild。
                if (_loggedAcrylicTint != (int)(tintOpacity * 100))
                {
                    _loggedAcrylicTint = (int)(tintOpacity * 100);
                    App.Log($"亚克力参数：tint={_acrylic.TintOpacity:F2} lum={_acrylic.LuminosityOpacity:F2} "
                            + L.F("Shell.F.ebf7341e", "input={0} 透明度={1}", "", _backdropConfig.IsInputActive, t));
                }
            }
            catch (Exception ex)
            {
                App.Log("同步亚克力失败（忽略）: " + ex.Message);
            }
        }

        private void ApplyTransparency()
        {
            bool supported = false;
            try { supported = DesktopAcrylicController.IsSupported(); }
            catch (Exception ex) { App.Log("检测背景材质支持失败（忽略）: " + ex.Message); }
            App.Log($"背景材质：IsSupported={supported}，透明度={AppSettings.Instance.Transparency}");

            // 首次激活时这里会创建控制器并把材质挂上；之后每次拖滑块只是重新挂一次 + 重设色调。
            // 判定系统材质挂不上（_controllerDead）时，RefreshBackdrop 会自动改走 DWM 兜底。
            RefreshBackdrop();

            // 按新的透明度/主题重新计算材质参数（含 DWM 兜底）——实时生效
            ApplyTheme(false);

            // 自检：窗口底色画刷的 alpha 必须等于当前透明度算出来的值。
            // 以前 Storyboard 停在 HoldEnd 时，画刷被上一次换主题的动画值压着，
            // 这里会读到旧的 alpha（透明度 0 时刚好是 255 = 不透明），滑块就「锁死」了。
            // 现在 AnimateBrushColor 会在完成时主动 Stop；万一将来又有人给画刷加动画，
            // 这行日志能直接给出结论，不用再靠肉眼猜。
            try
            {
                if (Application.Current.Resources["AppChromeBrush"] is SolidColorBrush chrome)
                {
                    var expected = ThemeHelper.ChromeColor(AppSettings.Instance.Theme);
                    if (chrome.Color != expected)
                    {
                        App.Log($"透明度自检：chrome alpha 期望 {expected.A} 实际 {chrome.Color.A}（画刷被动画压住），强制写回");
                        ThemeHelper.SetBrushColor(chrome, expected);
                    }
                }
            }
            catch { }
        }

        /// <summary>
        /// 背景材质总入口：系统材质真的挂上了就用控制器，否则一律走 DWM accent 兜底。
        /// 两条路必须互斥（同时开会互相冲掉），所以只能由这一个地方统一决定。
        /// </summary>
        private void SyncBackdrop(AppTheme theme)
        {
            if (_systemBackdropOk && _acrylic != null && _backdropConfig != null)
                SyncAcrylic(theme);
            else
                ApplyDwmFallback(theme);
        }

        /// <summary>
        /// 把窗口背景材质重新挂回窗口上。
        ///
        /// 为什么需要这个：DesktopAcrylicController 的 backdrop target 不是永久的。
        ///   整页切换（引导页 ⇄ 设备页 ⇄ 信任页）、ContentDialog 这类 Popup 的开关、
        ///   以及设备信任 / 恢复出厂流程里的整树重排，都可能让系统把 target 静默摘掉。
        /// target 一旦没了，RootGrid 的 AppChromeBrush alpha 已经按透明度拉到很低，
        /// 窗口背后却没有任何模糊层 —— WinUI 3 这时把窗口画成「主题纯色」
        /// （浅色 #FFFFFF / 深色接近黑），于是滑块拉满看到的就是一块死白（深色主题下是死黑）。
        ///
        /// ★ <paramref name="rebuild"/> 不再等于「先拆后建」。拆和建之间必然有一帧没有材质，
        ///   表现就是切页时整窗闪一下纯黑/纯白。现在只有控制器真的被系统废掉（抛异常）
        ///   才允许销毁重建，其余情况一律就地补挂。
        /// </summary>
        public void RefreshBackdrop(bool rebuild = false)
        {
            try
            {
                var theme = AppSettings.Instance.Theme;

                // ① 控制器还活着：就地重挂一次。
                //    这一步是幂等的 —— 材质已经挂着时再挂一次没有视觉变化，**不会闪**。
                //    以前的写法是 rebuild=true 就先 Dispose 再 new，拆和建之间系统会画
                //    一帧没有材质的纯色，切页时看到的「先变黑/变白再恢复」就是它。
                if (!ControllerDead && _acrylic != null && _backdropConfig != null)
                {
                    if (AttachBackdrop())
                    {
                        _systemBackdropOk = true;
                        _acrylicAttachFailed = false;
                        _controllerAttachAttempts = 0;
                        ClearDwmFallback();
                        SyncAcrylic(theme);
                        LogBackdropMode(1);
                        return;
                    }

                    // 返回 false 有两种可能：target 已经在列表里（正常，材质好好的），
                    // 或者真的没挂上。这里**绝不因此拆控制器** —— 每拆一次就闪一次。
                    // 没挂上的情况由下一次事件（切页 / 激活 / 弹窗关闭）再补，补不上才转兜底。
                    if (!rebuild)
                    {
                        if (!_systemBackdropOk)
                            App.Log("背景材质未能重挂（保持现状，等下一次事件复查）");
                        return;
                    }
                    DisposeController();
                }

                // ② 还没有控制器（启动 / 上一步刚拆掉）：建一个
                if (!ControllerDead && _acrylic == null)
                {
                    bool supported = false;
                    try { supported = DesktopAcrylicController.IsSupported(); } catch { }
                    if (supported)
                    {
                        // AddSystemBackdropTarget 要求调用线程上有 WinRT 的
                        // Windows.System.DispatcherQueue（不是 WinUI 自己的那个）：
                        // 缺了会抛 0x80070005，或者更隐蔽地直接返回 false。
                        WindowsSystemDispatcherQueueHelper.Ensure();

                        _acrylic = new DesktopAcrylicController();
                        _backdropConfig = new SystemBackdropConfiguration
                        {
                            // 必须常驻 true：默认 false 时控制器停在 Fallback 纯色，
                            // TintOpacity 与 AppChromeBrush 的 alpha 全被挡住。
                            IsInputActive = true,
                            Theme = theme == AppTheme.Dark ? SystemBackdropTheme.Dark : SystemBackdropTheme.Light,
                        };
                    }
                }

                if (_acrylic != null && _backdropConfig != null && AttachBackdrop())
                {
                    _systemBackdropOk = true;
                    _acrylicAttachFailed = false;
                    _controllerAttachAttempts = 0;

                    // 系统材质接管后必须把 accent 策略清掉，否则两条路打架会退回纯色。
                    // 这里必须无条件清：构造函数里 ApplyTransparency 会先走一次兜底，
                    // 窗口上可能还留着上一轮的 accent（Win10 的模糊层不跟随窗口移动）。
                    ClearDwmFallback();
                    SyncAcrylic(theme);
                    LogBackdropMode(1);
                    return;
                }

                // ③ 系统材质暂时挂不上 → 释放控制器并交给 DWM accent 兜底。
                //    注意这只是「冷却」不是「死刑」：过了 ControllerRetrySeconds，
                //    看护定时器会重新尝试建控制器。否则一次瞬态失败就会让整个会话没有透明度。
                if (_acrylic != null)
                {
                    // 退避：20s → 40s → 80s → 160s → 300s 封顶。
                    // 真挂不上的机器（系统关闭了透明效果 / 显卡不支持）不会每 20 秒刷一条日志，
                    // 而瞬态失败（弹层、崩溃之后）通常第一次重试就成功。
                    _controllerAttachAttempts++;
                    int backoff = Math.Min(ControllerRetrySeconds << Math.Min(_controllerAttachAttempts - 1, 4), 300);
                    App.Log($"系统材质挂接失败（AddSystemBackdropTarget=false），改走 DWM 兜底，{backoff} 秒后再试");
                    DisposeController();
                    _acrylicAttachFailed = true;
                    _controllerDeadUntil = DateTime.UtcNow.AddSeconds(backoff);
                }

                _systemBackdropOk = false;
                ApplyDwmFallback(theme);
            }
            catch (Exception ex)
            {
                App.Log("重挂背景材质失败: " + ex.Message);
                _systemBackdropOk = false;
                if (!rebuild)
                {
                    // 控制器本身可能已经被系统废掉了（"对象已关闭"、"未关联" 之类）：
                    // 只有这一条路才允许销毁重建，重建仍失败就走 DWM 兜底
                    RefreshBackdrop(true);
                    return;
                }
                ApplyDwmFallback(AppSettings.Instance.Theme);
            }
        }

        /// <summary>
        /// 把控制器挂到窗口上。只做这一件事：不建、不拆，失败也只记日志。
        /// 拆控制器的地方必须集中在一处，否则「拆→建」的空档就是一次可见的闪烁。
        /// </summary>
        private bool AttachBackdrop()
        {
            try
            {
                // ★ 一定要看返回值：false = 材质没设上，而且它不会抛异常。
                return _acrylic!.AddSystemBackdropTarget(this.As<ICompositionSupportsSystemBackdrop>());
            }
            catch (Exception ex)
            {
                App.Log("挂接系统材质异常: " + ex.Message);
                return false;
            }
        }

        private void DisposeController()
        {
            try { _acrylic?.RemoveAllSystemBackdropTargets(); } catch { }
            try { _acrylic?.Dispose(); } catch { }
            _acrylic = null;
            _backdropConfig = null;
            _systemBackdropOk = false;
        }

        /// <summary>按材质模式记一条日志（只在模式变化时写，避免拖滑块刷屏）。</summary>
        private void LogBackdropMode(int mode)
        {
            if (mode == _loggedBackdropMode) return;
            _loggedBackdropMode = mode;
            string text = mode switch
            {
                1 => "系统亚克力（DesktopAcrylicController）",
                2 => "DWM accent 兜底（SetWindowCompositionAttribute）",
                _ => "不可用（窗口只能是不透明纯色）",
            };
            App.Log($"背景材质方式：{text}；DWM backdrop={ReadDwmBackdropType()}（合成器路径下读回 0 属正常，别当判据）");
        }

        [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
        private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);

        [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int dwAttribute, ref int pvAttribute, int cbAttribute);

        // 让 DWM 把标题栏（含最小化/最大化/关闭按钮的默认底色、边框）当成深色还是浅色画。
        private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
        private const int DWMWA_USE_IMMERSIVE_DARK_MODE_BEFORE_20H1 = 19;

        /// <summary>
        /// 读窗口当前生效的 DWM 系统背景类型：0=AUTO 1=NONE 2=MICA 3=ACRYLIC 4=TABBED，-1=读不到。
        ///
        /// ★ 只用于日志，**绝对不能当判据**：DesktopAcrylicController 是合成器路径的材质，
        ///   它压根不写这个 DWM 属性，所以挂得好好的也读回 0。以前拿它判「材质没生效」，
        ///   导致材质被反复丢弃、一路退回 accent 兜底。
        /// </summary>
        private int ReadDwmBackdropType()
        {
            try
            {
                const int DWMWA_SYSTEMBACKDROP_TYPE = 38;
                var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
                if (hwnd == IntPtr.Zero) return -1;
                return DwmGetWindowAttribute(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, out int v, sizeof(int)) == 0 ? v : -1;
            }
            catch { return -1; }
        }

        private DateTime _lastBackdropRefresh = DateTime.MinValue;
        private bool _backdropRefreshQueued;
        private bool _backdropRebuildPending;

        private const int BackdropThrottleMs = 400;

        /// <summary>
        /// 下一帧低优先级重挂一次亚克力（页面切换 / 窗口重新激活 / 弹窗关闭后调用）。
        ///
        /// ★ 这里曾经有一个会让窗口「永久变黑」的 bug：节流窗口（400ms）内被调用时
        ///   直接 `return`，刷新就**永远丢了** —— 而挂掉材质的往往正是紧接着的那次事件
        ///   （弹窗关闭一般发生在切页后一两百毫秒）。于是窗口停在「无材质 + 低 alpha 底色」
        ///   的纯色状态，滑块怎么拉都没反应。
        ///   现在改成：节流期内不丢弃，起一个一次性定时器到点补刷新。
        /// </summary>
        public void QueueBackdropRefresh(bool rebuild = false)
        {
            if (rebuild) _backdropRebuildPending = true;
            if (_backdropRefreshQueued) return;
            _backdropRefreshQueued = true;
            try
            {
                DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
                {
                    int elapsed = (int)(DateTime.UtcNow - _lastBackdropRefresh).TotalMilliseconds;
                    if (elapsed < BackdropThrottleMs)
                    {
                        // 节流窗口内：等窗口结束再补，绝不吞掉这一次
                        try
                        {
                            var timer = DispatcherQueue.CreateTimer();
                            timer.Interval = TimeSpan.FromMilliseconds(BackdropThrottleMs - elapsed + 20);
                            timer.IsRepeating = false;
                            timer.Tick += (_, _) =>
                            {
                                try { timer.Stop(); } catch { }
                                RunBackdropRefresh();
                            };
                            timer.Start();
                        }
                        catch { RunBackdropRefresh(); }
                        return;
                    }
                    RunBackdropRefresh();
                });
            }
            catch { _backdropRefreshQueued = false; }
        }

        private void RunBackdropRefresh()
        {
            _backdropRefreshQueued = false;
            _lastBackdropRefresh = DateTime.UtcNow;
            bool rebuild = _backdropRebuildPending;
            _backdropRebuildPending = false;
            RefreshBackdrop(rebuild);
            StartBackdropWatchdog();
        }

        private Microsoft.UI.Dispatching.DispatcherQueueTimer? _backdropWatchdog;

        private void StartBackdropWatchdog()
        {
            if (_backdropWatchdog != null) return;
            try
            {
                var timer = DispatcherQueue.CreateTimer();
                timer.Interval = TimeSpan.FromSeconds(2);
                timer.IsRepeating = true;
                timer.Tick += (_, _) => BackdropWatchdogTick();
                timer.Start();
                _backdropWatchdog = timer;
            }
            catch (Exception ex) { App.Log("启动背景材质看护失败（忽略）: " + ex.Message); }
        }

        private void StopBackdropWatchdog()
        {
            try { _backdropWatchdog?.Stop(); } catch { }
            _backdropWatchdog = null;
        }

        /// <summary>
        /// 背景材质看护：每 2 秒确认控制器还在、配置还是我们的。
        ///
        /// ★ 这里**不再重复 AddSystemBackdropTarget**。同一个 target 重复挂接会不会
        ///   重建材质取决于系统实现：一旦重建，用户看到的就是隔一会儿闪一下，
        ///   和「切页闪一下」是同一类问题。真正被摘掉的时机（切页 / 弹窗进出 /
        ///   窗口激活 / 改透明度）都有明确事件，那些地方会主动补挂。
        /// </summary>
        private void BackdropWatchdogTick()
        {
            try
            {
                // 冷却期内不折腾（冷却结束后下面的分支会自动再争一次）
                if (ControllerDead) return;

                // 上一轮是「挂接失败 → 临时退回 DWM 兜底」，冷却期已过：重新争一次系统材质。
                // 争到了 ClearDwmFallback 会把兜底清掉；争不到就重新进冷却 —— 20 秒一次，代价可忽略。
                // ★ 只在「真的建出过控制器、只是没能挂上去」时才重试：
                //   系统压根不支持（IsSupported=false）时不该每 20 秒空转一次。
                if (_acrylicAttachFailed && _acrylic == null && _dwmFallbackActive)
                {
                    App.Log("背景材质冷却结束，重新尝试挂接系统材质");
                    RefreshBackdrop();
                    return;
                }

                if (_dwmFallbackActive) return;

                if (_acrylic == null || _backdropConfig == null)
                {
                    RefreshBackdrop();
                    return;
                }

                // 只重套配置：代价几乎为零，也不会动到已经挂好的材质
                _acrylic.SetSystemBackdropConfiguration(_backdropConfig);
            }
            catch (Exception ex) { App.Log("背景材质看护异常（忽略）: " + ex.Message); }
        }

        /// <summary>
        /// 弹窗关闭后的补救：ContentDialog 的 Popup 层关闭时，系统会把 backdrop target 摘掉，
        /// 而「摘掉」发生在 Closed 之后的一两帧。所以这里刷两次 —— 关掉立刻补挂一次，
        /// 350ms 后再补一次兜底。
        ///
        /// 两次都是**补挂**，不是重建：重建会先 Dispose 控制器，窗口会闪一下纯色。
        /// </summary>
        public void RepairBackdropAfterDialog()
        {
            try
            {
                QueueBackdropRefresh();
                ScheduleBackdropRepair(350);
            }
            catch { }
        }

        /// <summary>延迟若干毫秒后再补挂一次背景材质（补挂，不重建）。</summary>
        private void ScheduleBackdropRepair(int delayMs)
        {
            try
            {
                var timer = DispatcherQueue.CreateTimer();
                timer.Interval = TimeSpan.FromMilliseconds(delayMs);
                timer.IsRepeating = false;
                timer.Tick += (_, _) =>
                {
                    try { timer.Stop(); } catch { }
                    QueueBackdropRefresh();
                };
                timer.Start();
            }
            catch { }
        }

        /// <summary>
        /// 崩溃自愈：把界面从「异常打断的半成品状态」拉回来。
        ///
        /// 为什么需要它 —— 这就是「崩一次之后整个应用没有透明度」的直接原因：
        ///   · 布局类异常（LayoutCycleException 0x802B0014）在 App 里被标成「已处理」，
        ///     进程因此没退出，但 WinUI 的布局管理器停在了被打断的那一次上，
        ///     根元素之后**不再重新排版**；
        ///   · 绝大多数这类异常发生在弹层（分享图 / 推荐图）里，而弹层正在展示时
        ///     系统一定会把窗口的亚克力 target 摘掉；弹层因为异常再也没能正常关闭，
        ///     Closed 事件不触发 → RepairBackdropAfterDialog 永远不执行。
        ///   两条叠加的结果：窗口底色 alpha 已经按透明度拉到很低，背后却既没有材质、
        ///   也没有重新排版的内容 —— 看起来就是一块纯黑 / 纯白，滑块怎么拉都没反应。
        ///
        /// 这里做三件事，缺一不可：
        ///   ① 收掉卡住的弹层（否则材质刚补上又被 Popup 摘掉）；
        ///   ② 对根元素作废布局并立刻重排（把布局管理器从半路拎回正常状态）；
        ///   ③ 补挂背景材质 —— 立刻一次，再延迟两次覆盖不同时序。
        /// </summary>
        public void RecoverAfterUiFailure(bool closeDialogs = true)
        {
            if (closeDialogs)
            {
                try
                {
                    AppDialogContent.HideAll();
                    App.Log("崩溃自愈：已收掉残留弹层");
                }
                catch (Exception ex) { App.Log("崩溃自愈：收弹层失败（忽略）: " + ex.Message); }
            }

            try
            {
                // 布局循环之后只 Invalidate 不够：布局管理器可能认为这棵树还是「有效」的
                RootGrid.InvalidateMeasure();
                RootGrid.InvalidateArrange();
                RootGrid.UpdateLayout();
                App.Log("崩溃自愈：根布局已强制重排");
            }
            catch (Exception ex) { App.Log("崩溃自愈：强制重排失败（忽略）: " + ex.Message); }

            // 崩溃常常把材质一起带走。把冷却清零，立刻重试一次系统材质，
            // 而不是让用户对着不透明的窗口等 20 秒。
            _controllerDeadUntil = DateTime.MinValue;

            QueueBackdropRefresh();
            ScheduleBackdropRepair(300);
            ScheduleBackdropRepair(1200);
        }

        /// <summary>
        /// 崩溃报告用的界面状态快照。
        ///
        /// XamlParseException（0x802B000A）与 LayoutCycleException（0x802B0014）的
        /// Message / StackTrace 全是空的，日志里能定位问题的只有「崩在哪一页」。
        /// 这里把两个 Frame 的当前页面、启动遮罩与弹层数一并带进崩溃报告。
        /// </summary>
        public string DescribeUiState()
        {
            try
            {
                string gate = GateFrame?.Content?.GetType().Name ?? "-";
                string content = ContentFrame?.Content?.GetType().Name ?? "-";

                string overlay = "隐藏";
                if (StartupOverlay != null && StartupOverlay.Visibility == Visibility.Visible)
                {
                    var parts = new System.Collections.Generic.List<string>();
                    if (FirstRun?.Visibility == Visibility.Visible) parts.Add("首次启动");
                    if (Onboarding?.Visibility == Visibility.Visible) parts.Add("新手引导");
                    if (PolicyUpdate?.Visibility == Visibility.Visible) parts.Add("政策更新");
                    if (WhatsNew?.Visibility == Visibility.Visible) parts.Add("更新说明");
                    overlay = "可见(" + (parts.Count > 0 ? string.Join("/", parts) : "空") + ")";
                }

                return L.F("Shell.F.64a6ce89", "---- 界面状态 ----{0}", "", Environment.NewLine) +
                       $"引导页: {gate}{Environment.NewLine}" +
                       $"内容页: {content}{Environment.NewLine}" +
                       $"启动遮罩: {overlay}{Environment.NewLine}" +
                       $"弹层数: {AppDialogContent.OpenCount}{Environment.NewLine}" +
                       Environment.NewLine;
            }
            catch { return string.Empty; }
        }

        /// <summary>系统材质没挂上时的兜底：用 DWM accent 策略把窗口背景做成桌面模糊。</summary>
        private void ApplyDwmFallback(AppTheme theme)
        {
            try
            {
                var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
                bool ok = WindowTransparency.Apply(hwnd, AppSettings.Instance.Transparency, theme);
                _dwmFallbackActive = ok;
                LogBackdropMode(ok ? 2 : 3);
            }
            catch (Exception ex)
            {
                _dwmFallbackActive = false;
                App.Log("应用 DWM 透明兜底失败（忽略）: " + ex.Message);
                LogBackdropMode(3);
            }
        }

        /// <summary>清掉 DWM accent 策略（切回系统材质时必须清，否则两条路互相冲掉）。</summary>
        private void ClearDwmFallback()
        {
            bool was = _dwmFallbackActive;
            try
            {
                WindowTransparency.Clear(WinRT.Interop.WindowNative.GetWindowHandle(this));
            }
            catch { }
            _dwmFallbackActive = false;

            // 这条日志很重要：非空说明窗口上真的残留过一层 accent 模糊。
            // Win10 上它不跟随窗口移动 / 缩放，残留下来就是用户说的
            // 「窗口后面还挂着一块透明窗口，关不掉也缩不小」。
            if (was) App.Log("已清掉残留的 DWM accent 模糊层（切回系统亚克力）");
        }

        // ---- 从资源管理器拖入 IPA ----

        /// <summary>
        /// 挂接 WM_DROPFILES 桥接。以管理员身份运行时，XAML 的 DragOver / Drop 一个都不会触发
        /// （UIPI 拦掉了 explorer.exe 对我们窗口的调用），只能靠这条老消息把文件收进来。
        /// </summary>
        private void AttachDragDropBridge()
        {
            try
            {
                var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
                WindowDragDropBridge.Attach(hwnd, paths => { _ = HandleIpaDropAsync(paths); });
            }
            catch (Exception ex) { App.Log("挂接拖放桥接失败（忽略）: " + ex.Message); }
        }

        /// <summary>拖动经过窗口：只对文件给「复制」反馈，其余数据类型保持禁止，避免误接文本拖放。</summary>
        private void RootGrid_DragOver(object sender, DragEventArgs e)
        {
            try
            {
                if (e.DataView == null || !e.DataView.Contains(StandardDataFormats.StorageItems))
                {
                    e.AcceptedOperation = DataPackageOperation.None;
                    return;
                }

                // 必须显式设置，否则系统按「不接受」处理 —— 这就是鼠标变成禁止符号的直接原因
                e.AcceptedOperation = DataPackageOperation.Copy;
                if (e.DragUIOverride != null)
                {
                    // 当前页要自己收 IPA 时（如「IPA 签名」），文案跟着页面走，
                    // 否则拖到签名页还写着「拖到这里安装 IPA」，用户会以为拖错了地方。
                    e.DragUIOverride.Caption = (ContentFrame?.Content as Helpers.IIpaDropTarget)?.DropCaption
                        ?? L.T("Shell.DropInstallIpa", "拖到这里安装 IPA", "Drop to install IPA");
                    e.DragUIOverride.IsCaptionVisible = true;
                    e.DragUIOverride.IsGlyphVisible = true;
                }
            }
            catch { /* 某些拖放来源没有 DataView / DragUIOverride */ }
        }

        private async void RootGrid_Drop(object sender, DragEventArgs e)
        {
            try
            {
                if (e.DataView == null || !e.DataView.Contains(StandardDataFormats.StorageItems)) return;

                var items = await e.DataView.GetStorageItemsAsync();
                var paths = items
                    .OfType<Windows.Storage.StorageFile>()
                    .Where(f => f.Name.EndsWith(".ipa", StringComparison.OrdinalIgnoreCase))
                    .Select(f => f.Path)
                    .Where(p => !string.IsNullOrEmpty(p))
                    .ToList();

                if (paths.Count == 0) return;   // 不是 IPA：让事件继续冒泡，别的控件可能要用
                e.Handled = true;
                await HandleIpaDropAsync(paths);
            }
            catch (Exception ex) { App.Log("处理拖放失败: " + ex.Message); }
        }

        /// <summary>
        /// 把拖进来的 IPA 交给当前页面（若它要自己收），否则交给「应用管理」的安装浮层，
        /// 不在该页时先切过去。
        /// </summary>
        private async Task HandleIpaDropAsync(IReadOnlyList<string> paths)
        {
            if (paths == null || paths.Count == 0) return;

            try
            {
                // ★ 页面优先：IPA 签名页拖 IPA 是要加进待签名列表，不是拿去安装。
                //   不先问页面的话，Frame 会直接切到「应用管理」，用户看到的就是「拖一下跳页了」。
                if (ContentFrame?.Content is Helpers.IIpaDropTarget target)
                {
                    await target.AcceptIpaDropAsync(paths);
                    return;
                }

                if (ContentFrame?.Content is not AppsPage)
                {
                    // 未激活 / Wi-Fi 链路上「应用管理」是收起的，切过去只会得到一个空页
                    if (AppsNavItem == null || AppsNavItem.Visibility != Visibility.Visible) return;
                    NavView.SelectedItem = AppsNavItem;   // 走 SelectionChanged，同步导航
                }

                if (ContentFrame?.Content is AppsPage apps)
                    await apps.InstallFromPathsAsync(paths);
                else
                    App.Log("拖入 IPA：没能切到应用管理页（精简模式 / 无线连接限制），已忽略");
            }
            catch (Exception ex) { App.Log("处理拖入的 IPA 失败: " + ex.Message); }
        }

        /// <summary>
        /// 设备连接瞬间，在窗口底部中央播放一圈蓝色光晕水波（带透明度），与引导页→主界面的
        /// 交叉淡入同时发生：水波从底部中央向外扩散、光晕缓缓减弱至消失，强化“连上设备”的反馈。
        /// 减弱动效模式下直接跳过（只做瞬时切换）。
        /// </summary>
        private void PlayRipple()
        {
            if (AppSettings.Instance.ReduceEffects) return;
            try
            {
                RippleLayer.Visibility = Visibility.Visible;
                RippleScale.ScaleX = RippleScale.ScaleY = 0.15;
                RippleEllipse.Opacity = 0.85;

                var sb = new Storyboard();
                var sx = new DoubleAnimation
                {
                    From = 0.15, To = 5, Duration = TimeSpan.FromMilliseconds(1000),
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                };
                Storyboard.SetTarget(sx, RippleScale);
                Storyboard.SetTargetProperty(sx, "ScaleX");
                var sy = new DoubleAnimation
                {
                    From = 0.15, To = 5, Duration = TimeSpan.FromMilliseconds(1000),
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                };
                Storyboard.SetTarget(sy, RippleScale);
                Storyboard.SetTargetProperty(sy, "ScaleY");
                var op = new DoubleAnimation
                {
                    From = 0.85, To = 0, Duration = TimeSpan.FromMilliseconds(1000),
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                };
                Storyboard.SetTarget(op, RippleEllipse);
                Storyboard.SetTargetProperty(op, "Opacity");

                sb.Children.Add(sx);
                sb.Children.Add(sy);
                sb.Children.Add(op);
                sb.Completed += (_, _) => RippleLayer.Visibility = Visibility.Collapsed;
                sb.Begin();
            }
            catch
            {
                RippleLayer.Visibility = Visibility.Collapsed;
            }
        }
    }
}
