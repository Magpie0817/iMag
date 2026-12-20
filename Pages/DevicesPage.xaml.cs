using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Navigation;
using iMag.Helpers;
using iMag.Services;

namespace iMag.Pages
{
    public sealed partial class DevicesPage : Page
    {
        private readonly IDeviceService _service = new LibiMobileDeviceService();
        private readonly ObservableCollection<DeviceInfo> _devices = new();
        private readonly ObservableCollection<InfoField> _leftFields = new();
        private readonly ObservableCollection<InfoField> _rightFields = new();
        private readonly DispatcherQueueTimer _timer;
        private readonly DispatcherQueueTimer _detailsTimeoutTimer;
        private readonly DispatcherQueueTimer _connectingTimeoutTimer;
        private static readonly TimeSpan DetailsLoadTimeout = TimeSpan.FromMinutes(1);

        private string? _currentUdid;
        private InspectionResult? _lastInspection;   // 最近一次验机结果：主题切换后重放，让提示条底色跟上
        private int _phoneImageSeq;               // 设备图加载序号：换设备后丢弃过期结果
        private bool _isActive;
        private bool _timerRunning;   // DispatcherQueueTimer 没有 IsEnabled，自管“是否在跑”状态
        private bool _suppressDeviceCombo;   // 重建 ItemsSource 时抑制 SelectionChanged（防串台/防清空全局选中）
        private string _lastPresenceKey = "";    // 上次枚举到的「UDID|连接方式」集合摘要（轻量轮询基准）
        private int _presenceMisses;             // 枚举有设备但列表读不到时的重试计数
        private DeviceDetails? _currentDetails;          // 供「详细信息」二级页使用
        private int _listRefreshSeq;                     // 丢弃过期的设备列表结果
        private bool _connectionGuideLoaded;
        private bool _showingConnectionGuide;
        private bool _trustViewActive;                   // 当前显示的是内嵌的“未信任 / 等解锁”视图
        private bool _connectingSuppressed;
        private DetailLoadState _detailState = DetailLoadState.None;
        private DeviceDetailsLoadStage _detailsStage = DeviceDetailsLoadStage.Initial;
        private int _detailsLoadSeq;
        private InfoField? _fmiField;                    // FMI 行（异步更新）
        private CancellationTokenSource? _fmiCts;         // 切换设备时取消上一次 FMI 查询
        // FMI 结果缓存：越狱检测完成 / 开发者模式切换都会重建信息网格（InfoField 换新实例），
        // 不缓存的话那一行会被重置回「正在查找…」并且再也没人去查，看起来就是一直查不出来。
        private string? _fmiResultText;
        /// <summary>正在查询的 UDID：同一台设备不重复发请求（轮询会把请求反复取消掉）。</summary>
        private string? _fmiInFlightUdid;
        private string? _fmiResultUdid;
        private InfoField? _basebandField;                // 基带信息行（异步更新）
        private CancellationTokenSource? _basebandCts;    // 切换设备时取消上一次基带检查
        private FrameworkElement? _phoneOffline;          // 设备图位置的离线占位（按需创建）

        // 单击 ECID 要切换进制，而双击是复制 —— 两者共用同一次按下事件。
        // 单击先压 260 ms（系统双击间隔的一半左右），期间若判定为双击就取消切换。
        private InfoField? _pendingToggle;
        private Microsoft.UI.Dispatching.DispatcherQueueTimer? _toggleTimer;

        private enum DetailLoadState
        {
            None,
            Loading,
            Complete,
            Unavailable,
        }

        public DevicesPage()
        {
            this.InitializeComponent();

            _detailsTimeoutTimer = this.DispatcherQueue.CreateTimer();
            _detailsTimeoutTimer.Interval = DetailsLoadTimeout;
            _detailsTimeoutTimer.IsRepeating = false;
            _detailsTimeoutTimer.Tick += (_, _) => OnDetailsTimeout();

            _connectingTimeoutTimer = this.DispatcherQueue.CreateTimer();
            _connectingTimeoutTimer.Interval = TimeSpan.FromSeconds(20);
            _connectingTimeoutTimer.IsRepeating = false;
            _connectingTimeoutTimer.Tick += (_, _) =>
            {
                _connectingSuppressed = true;
                HideConnectingNow("等待设备信息超时");
            };

            DeviceCombo.ItemsSource = _devices;
            // 订阅全局设备切换：边栏 / 其他页面改选设备后，设备信息页同步高亮并刷新
            App.SelectedDeviceChanged += OnGlobalDeviceChanged;
            // 同一台设备拔线后仍在（Wi-Fi 同步）：UDID 不变，但可用功能要立刻收窄
            App.SelectedDeviceConnectionChanged += OnConnectionChanged;
            // SSH 连接状态变化：设备下拉列表里的名字要立刻变绿 / 恢复
            SshSessions.Changed += OnSshSessionsChanged;
            // 开发人员模式切换时，实时显示/隐藏 FMI 激活锁查询
            AppSettings.Instance.PropertyChanged += OnSettingsChanged;
            // 网络恢复 / 断开时重画设备图（真机渲染图是在线取的）
            NetworkState.Changed += OnNetworkChanged;
            LeftGrid.ItemsSource = _leftFields;
            RightGrid.ItemsSource = _rightFields;
            RefreshShortcuts();
            // 构造阶段 XAML 名字域偶尔还没注册完（FindName 拿不到），Loaded 再兜一次，幂等
            Loaded += (_, _) =>
            {
                RefreshShortcuts();
                if (_showingConnectionGuide && ConnectionGuideHost.Content is ConnectionGatePage guide)
                {
                    try { guide.ForceRelayout(); } catch { }
                }
                else if (!_showingConnectionGuide &&
                         string.IsNullOrEmpty(App.SelectedDeviceUdid) &&
                         _devices.Count == 0)
                {
                    ShowConnectionGuideView();
                }
            };

            // 后台轮询：仅探测「是否有设备插入」这一轻量操作，
            // 且只在页面处于激活态时运行；设备集合变化时才做较重的详情读取。
            _timer = this.DispatcherQueue.CreateTimer();
            _timer.Interval = TimeSpan.FromSeconds(3);
            _timer.Tick += async (_, _) => await PollPresenceAsync();
            _timer.Start();

            if (string.IsNullOrEmpty(App.SelectedDeviceUdid))
                ShowConnectionGuideView();

            _ = RefreshListAsync();
        }

        private static bool DeviceReadAllowed()
            => AppSettings.Instance.PrivacyAccepted && !PolicyConsent.Blocking;

        /// <summary>解锁与信任都通过后，主窗口才放行设备详情；设备页自己的轮询也遵守这个门。</summary>
        private static bool NormalDeviceReady()
            => App.MainWindow is iMag.MainWindow mw && mw.IsNormalDeviceReady;

        private bool EnsureConnectionGuide()
        {
            if (_connectionGuideLoaded) return true;
            try
            {
                ConnectionGuideHost.Navigate(typeof(ConnectionGatePage), null);
                _connectionGuideLoaded = true;
                return true;
            }
            catch (Exception ex)
            {
                App.Log("设备信息页加载连接引导失败（忽略）: " + ex.Message);
                return false;
            }
        }

        private void ShowConnectionGuideView()
        {
            if (_trustViewActive) return;
            if (!EnsureConnectionGuide()) return;
            _connectingSuppressed = false;
            HideConnectingNow("连接引导");
            _showingConnectionGuide = true;
            DeviceInfoScroll.Visibility = Visibility.Collapsed;
            ConnectionGuideHost.Visibility = Visibility.Visible;
            if (ConnectionGuideHost.Content is ConnectionGatePage guide)
            {
                try { guide.ForceRelayout(); } catch { }
            }
        }

        private void ShowDeviceInfoView()
        {
            if (_trustViewActive) return;
            if (!NormalDeviceReady()) return;
            _showingConnectionGuide = false;
            _connectingSuppressed = false;
            HideConnectingNow("显示设备信息");
            ConnectionGuideHost.Visibility = Visibility.Collapsed;
            DeviceInfoScroll.Visibility = Visibility.Visible;
        }

        /// <summary>
        /// 在设备信息页内显示「设备未信任 / 等待解锁」视图（取代旧的整窗 DeviceTrustPage）。
        /// 左侧边栏、标题栏和账户入口保持原样；MainWindow 轮询到信任状态变化时继续调这里刷新。
        /// </summary>
        public void ShowTrustView(TrustResult? trust, string? deviceLabel)
        {
            try
            {
                _trustViewActive = true;
                _connectingSuppressed = true;
                HideConnectingNow("信任页");
                _showingConnectionGuide = false;
                ConnectionGuideHost.Visibility = Visibility.Collapsed;
                DeviceInfoScroll.Visibility = Visibility.Collapsed;

                // 让已经开始的列表/详情读取结果作废，避免异步回来把信任页顶掉。
                _listRefreshSeq++;
                _detailsLoadSeq++;
                _detailsTimeoutTimer.Stop();
                _fmiCts?.Cancel();
                _basebandCts?.Cancel();

                TrustHost.Visibility = Visibility.Visible;
                if (TrustHost.Content is not DeviceTrustPage)
                {
                    TrustHost.Navigate(typeof(DeviceTrustPage), App.MainWindow as iMag.MainWindow);
                }
                if (TrustHost.Content is DeviceTrustPage trustPage)
                {
                    trustPage.Update(trust, deviceLabel);
                }
            }
            catch (Exception ex)
            {
                App.Log("显示设备信任视图失败（忽略）: " + ex.Message);
            }
        }

        /// <summary>刷新内嵌信任视图；尚未显示时自动显示。</summary>
        public void UpdateTrustView(TrustResult? trust, string? deviceLabel)
        {
            if (!_trustViewActive)
            {
                ShowTrustView(trust, deviceLabel);
                return;
            }
            try
            {
                if (TrustHost.Content is DeviceTrustPage trustPage)
                    trustPage.Update(trust, deviceLabel);
            }
            catch (Exception ex)
            {
                App.Log("刷新设备信任视图失败（忽略）: " + ex.Message);
            }
        }

        /// <summary>隐藏内嵌信任视图（不代表已经加载了设备信息；由调用方决定接着显示什么）。</summary>
        public void HideTrustView()
        {
            if (!_trustViewActive) return;
            _trustViewActive = false;
            try { TrustHost.Visibility = Visibility.Collapsed; } catch { }
            _connectingSuppressed = false;
            // 下一轮正常刷新时不要被信任页期间的“空集合”基准拦住。
            _lastPresenceKey = "";
            _listRefreshSeq++;
            _detailsLoadSeq++;
        }

        /// <summary>
        /// 主窗口发现正常模式设备接入时调用：只在“设备信息”的空状态上显示连接提示。
        /// 已经是设备信息视图、或已超时过就不重复盖住用户。
        /// </summary>
        public bool ShowConnectingIfGuide()
        {
            if (!_showingConnectionGuide || _connectingSuppressed) return false;
            if (ConnectingHost.Visibility == Visibility.Visible) return false;
            ConnectingHost.Visibility = Visibility.Visible;
            ConnectingRing.IsActive = true;
            _connectingTimeoutTimer.Stop();
            _connectingTimeoutTimer.Start();
            App.Log("正常模式连接提示层显示：设备信息页");
            return true;
        }

        public void HideConnectingNow(string reason)
        {
            bool visible = ConnectingHost.Visibility == Visibility.Visible;
            _connectingTimeoutTimer.Stop();
            if (!visible) return;
            ConnectingRing.IsActive = false;
            ConnectingHost.Visibility = Visibility.Collapsed;
            App.Log("正常模式连接提示层隐藏：" + reason);
        }

        private void ApplyNoDeviceUi()
        {
            HideTrustView();
            _currentUdid = null;
            _presenceMisses = 0;
            ClearDetails();
            StatusText.Text = L.T("Devices.Status.NoDevice",
                "未检测到设备，请连接 iPhone / iPad 并信任此电脑",
                "No device detected. Connect an iPhone or iPad and trust this PC");
            ShowConnectionGuideView();
        }

        /// <summary>
        /// 主窗口确认当前没有任何设备时调用：立即清空设备页并展示“连接设备以继续”，
        /// 不等设备页自己的 3 秒轮询。也用于拔线后的快速切换。
        /// </summary>
        public void ShowNoDeviceNow()
        {
            _listRefreshSeq++;
            _suppressDeviceCombo = true;
            try
            {
                _devices.Clear();
                DeviceCombo.SelectedIndex = -1;
            }
            finally { _suppressDeviceCombo = false; }

            _lastPresenceKey = "";
            ApplyNoDeviceUi();

            if (!string.IsNullOrEmpty(App.SelectedDeviceUdid))
                App.SetSelectedDevice(null);
        }

        /// <summary>主窗口发现设备后，立刻让设备页重新枚举；不依赖 3 秒后台轮询。</summary>
        public void RefreshNow()
        {
            if (_trustViewActive) return;
            if (!NormalDeviceReady()) return;
            if (!DeviceReadAllowed()) return;
            _ = RefreshListAsync();
        }

        protected override void OnNavigatedTo(NavigationEventArgs e)
        {
            _isActive = true;
            // 标签页缓存（NavigationCacheMode=Required）下，离开本页时定时器被 OnNavigatedFrom 停掉，
            // 返回时要重新启动轮询，否则不会再有设备插拔检测。
            // 注意：DispatcherQueueTimer 没有 IsEnabled 属性，用自管标志位避免重复 Start。
            if (!_timerRunning) { _timer.Start(); _timerRunning = true; }
            // 侧边栏现在始终可见：离开设备页期间设备可能已插入/拔出。
            // 若回来时页面正显示“无设备”空状态，但系统已经有选中设备，立刻重读一次。
            if (_showingConnectionGuide && !string.IsNullOrEmpty(App.SelectedDeviceUdid))
                _ = RefreshListAsync();

            // 信任页是本页的内嵌状态；用户从其它页返回时按主窗口最新信任状态恢复/收起，
            // 避免 NavigationCacheMode=Required 留下上一台设备的旧信任页。
            if (App.MainWindow is iMag.MainWindow owner && owner.IsNormalTrustPending)
            {
                ShowTrustView(owner.CurrentTrustResult, owner.CurrentTrustDeviceLabel);
            }
            else if (_trustViewActive)
            {
                HideTrustView();
                if (!string.IsNullOrEmpty(App.SelectedDeviceUdid))
                    ShowDeviceInfoView();
                else
                    ShowConnectionGuideView();
                _ = RefreshListAsync();
            }
            base.OnNavigatedTo(e);
        }

        protected override void OnNavigatedFrom(NavigationEventArgs e)
        {
            _isActive = false;
            _timer.Stop();
            _timerRunning = false;
            _connectingSuppressed = false;
            HideConnectingNow("离开设备信息页");
            _fmiCts?.Cancel();
            _basebandCts?.Cancel();
            BusyRing.IsActive = false;
            BusyRing.Visibility = Visibility.Collapsed;
            base.OnNavigatedFrom(e);
        }

        // 轻量轮询：只做 usbmuxd 枚举（不开 lockdown 会话），比对「UDID + 连接方式」是否变化。
        // 以前每 3 秒 HasAnyDevice + GetDevices 各来一次，等于每 3 秒给每台设备重开一次
        // lockdown；Wi-Fi 链路上这一步是网络往返，代价明显。现在只有真的插拔 / USB⇄Wi-Fi
        // 切换时才重新读详情。
        private async Task PollPresenceAsync()
        {
            if (!_isActive || !DeviceReadAllowed()) return;
            if (_trustViewActive) return;
            try
            {
                var entries = await Task.Run(() => DeviceEnumerator.ListAll());
                string key = string.Join(";", entries
                    .Select(e => e.Udid + "|" + (int)e.Kind)
                    .OrderBy(s => s, StringComparer.OrdinalIgnoreCase));

                bool changed = key != _lastPresenceKey;
                // 枚举说有设备、列表里却是空的（握手失败 / 读取超时）：每 5 轮补一次重试，
                // 既不因为一次失败就永远空着，也不会陷入「每 3 秒全量重读」的死循环。
                bool retry = entries.Count > 0 && _devices.Count == 0 && ++_presenceMisses >= 5;
                if (!changed && !retry) return;

                _lastPresenceKey = key;
                _presenceMisses = 0;
                this.DispatcherQueue.TryEnqueue(() => _ = RefreshListAsync());
            }
            catch { }
        }

        private async Task RefreshListAsync()
        {
            if (_trustViewActive) return;
            if (!NormalDeviceReady()) return;
            if (!DeviceReadAllowed()) return;
            int seq = ++_listRefreshSeq;
            try
            {
                var devices = await Task.Run(() => _service.GetDevices());
                this.DispatcherQueue.TryEnqueue(() =>
                {
                    if (seq != _listRefreshSeq) return;   // 已有更新的列表结果，丢弃本轮
                    if (!NormalDeviceReady()) return;
                    var prevUdid = _currentUdid;
                    bool currentGone = !string.IsNullOrEmpty(prevUdid) &&
                                       !devices.Any(d => d.Udid == prevUdid);

                    // ★ 重建集合时抑制 SelectionChanged：
                    // ItemsSource.Clear() 会把 SelectedItem 打成 null，触发一次「选中 → 清空」，
                    // 于是 App.SetSelectedDevice(null) 被调用、其它页面跟着清空再重载。
                    // 两台设备（尤其 USB + Wi-Fi）同时在线时，这一下就把数据串了台。
                    _suppressDeviceCombo = true;
                    try
                    {
                        _devices.Clear();
                        foreach (var d in devices) _devices.Add(d);

                        int keepIdx = -1;
                        if (!string.IsNullOrEmpty(prevUdid))
                        {
                            int i = 0;
                            foreach (var d in _devices) { if (d.Udid == prevUdid) { keepIdx = i; break; } i++; }
                        }
                        DeviceCombo.SelectedIndex = keepIdx >= 0 ? keepIdx : (_devices.Count > 0 ? 0 : -1);
                    }
                    finally { _suppressDeviceCombo = false; }

                    // 抑制期间的事件不再自动加载，统一在这里同步一次
                    var target = DeviceCombo.SelectedItem as DeviceInfo;

                    if (currentGone)
                    {
                        // 设备拔掉 / 重启后重连：越狱与 bbver 结论都要重测。
                        // 不清的话，重启后仍会拿旧的「存在 bbver」去提示基带异常。
                        JailbreakDetector.Invalidate(prevUdid);
                        BbverGuard.Invalidate(prevUdid);
                        SshSessions.Invalidate(prevUdid);

                        // 当前正在查看的设备已断开：自动切换到另一台仍连接的设备
                        if (target?.Udid != null)
                        {
                            _currentUdid = target.Udid;
                            App.SetSelectedDevice(target.Udid);
                            ShowDeviceInfoView();
                            _ = LoadDetailsAsync(target.Udid, target);
                            StatusText.Text = L.F("Devices.F.52054ee8", "已连接 {0} 台设备 | 当前设备已断开，已自动切换到 {1}", "", _devices.Count, target.DeviceName);
                        }
                        else
                        {
                            _currentUdid = null;
                            App.SetSelectedDevice(null);
                            ApplyNoDeviceUi();
                        }
                        return;
                    }

                    if (target?.Udid != null && target.Udid != _currentUdid)
                    {
                        _currentUdid = target.Udid;
                        App.SetSelectedDevice(target.Udid);
                        ShowDeviceInfoView();
                        _ = LoadDetailsAsync(target.Udid, target);
                    }

                    if (_devices.Count == 0)
                    {
                        _currentUdid = null;
                        App.SetSelectedDevice(null);
                        ApplyNoDeviceUi();
                        return;
                    }

                    ShowDeviceInfoView();
                    StatusText.Text = L.F("Devices.Status.Connected", "已连接 {0} 台设备", "Connected: {0} device(s)", _devices.Count) + WifiHint();
                });
            }
            catch (Exception ex)
            {
                this.DispatcherQueue.TryEnqueue(() =>
                {
                    if (seq != _listRefreshSeq) return;
                    StatusText.Text = L.F("Devices.Status.ReadFailed",
                        "读取失败：{0}（是否已安装 iTunes / Apple Devices？）",
                        "Read failed: {0} (Is iTunes or Apple Devices installed?)", ex.Message);
                });
            }
        }

        private string WifiHint()
        {
            int wifi = _devices.Count(d => d.IsWireless);
            return wifi > 0 ? L.F("Devices.Status.WifiPart", "（其中 {0} 台 Wi-Fi 连接）",
                             " ({0} over Wi-Fi)", wifi) : "";
        }

        private async void DeviceCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_trustViewActive) return;
            if (!NormalDeviceReady()) return;
            if (_suppressDeviceCombo) return;   // 集合重建期间由 RefreshListAsync 统一处理
            if (DeviceCombo.SelectedItem is DeviceInfo d && !string.IsNullOrEmpty(d.Udid))
            {
                // 同一设备（如刷新列表后重新按 UDID 选中）不重复重载详情
                if (d.Udid == _currentUdid) return;
                _currentUdid = d.Udid;
                App.SetSelectedDevice(d.Udid);   // 写回全局：所有页面即时切换该设备
                ShowDeviceInfoView();
                await LoadDetailsAsync(d.Udid, d);
            }
            else
            {
                _currentUdid = null;
                App.SetSelectedDevice(null);
                if (_devices.Count == 0) ApplyNoDeviceUi();
                else ClearDetails();
            }
        }

        /// <summary>SSH 连接状态变化：重刷设备下拉列表（已连 SSH 的设备名显示为绿色）。</summary>
        private void OnSshSessionsChanged()
        {
            try { this.DispatcherQueue.TryEnqueue(() => _ = RefreshListAsync()); } catch { }
        }

        /// <summary>全局选中设备变化（来自边栏选择器）：同步本页下拉高亮与详情。</summary>
        private void OnGlobalDeviceChanged()
        {
            if (_trustViewActive) return;
            if (!NormalDeviceReady()) return;
            var udid = App.SelectedDeviceUdid;
            if (udid == _currentUdid) return;   // 本页自己触发的变更，无需重复处理

            if (string.IsNullOrEmpty(udid))
            {
                DeviceCombo.SelectedIndex = -1;
                if (_devices.Count == 0) ApplyNoDeviceUi();
                else ClearDetails();
                return;
            }
            int idx = 0;
            foreach (var d in _devices) { if (d.Udid == udid) break; idx++; }
            // 设置 SelectedIndex 会触发 DeviceCombo_SelectionChanged → 自动重新加载详情。
            // 注意：此处不预先改写 _currentUdid，交由 SelectionChanged 统一处理，
            // 否则会让“同一设备”守卫误判、导致详情在切换时不刷新。
            if (idx < _devices.Count)
                DeviceCombo.SelectedIndex = idx;
        }

        /// <summary>
        /// 同一台设备的链路在 USB / Wi-Fi 之间切换（典型场景：拔掉数据线，设备还在 Wi-Fi 同步）。
        /// UDID 没变，不走 OnGlobalDeviceChanged，只更新信息卡上的无线标记与只读提示。
        /// </summary>
        private void OnConnectionChanged()
        {
            var udid = App.SelectedDeviceUdid;
            if (string.IsNullOrEmpty(udid))
            {
                UpdateWirelessUi(false);
                return;
            }
            if (udid != _currentUdid) return;   // 换设备时由 OnGlobalDeviceChanged 统一处理

            bool wifi = App.SelectedDeviceIsWireless;
            // 只改「当前这台设备」的缓存对象：切换设备时 _currentDetails 还是上一台的，
            // 改了会把上一台标成新设备的链路（等 LoadDetailsAsync 回来才纠正，中间会闪一下）。
            if (_currentDetails != null &&
                string.Equals(_currentDetails.Udid, udid, StringComparison.OrdinalIgnoreCase))
            {
                _currentDetails.Connection = App.SelectedDeviceConnection;
                CardWifi.Visibility = wifi ? Visibility.Visible : Visibility.Collapsed;
            }
            UpdateWirelessUi(wifi);
        }

        /// <summary>Wi-Fi（无线）链路只读：提示条常显，重启 / 关机（设备操作）禁用。</summary>
        private void UpdateWirelessUi(bool wifi)
        {
            try
            {
                WifiBar.IsOpen = wifi;
                RestartBtn.IsEnabled = !wifi;
                ShutdownBtn.IsEnabled = !wifi;
            }
            catch (Exception ex) { App.Log("更新 Wi-Fi 提示失败（忽略）: " + ex.Message); }
        }

        private async Task LoadDetailsAsync(string udid, DeviceInfo? known = null, bool showLoading = true)
        {
            if (!NormalDeviceReady()) return;
            DeviceInfo? info = known ?? _devices.FirstOrDefault(item =>
                string.Equals(item.Udid, udid, StringComparison.OrdinalIgnoreCase));
            bool preserveComplete = !showLoading
                && _detailState == DetailLoadState.Complete
                && string.Equals(_currentDetails?.Udid, udid, StringComparison.OrdinalIgnoreCase);

            int seq = ++_detailsLoadSeq;
            ShowDeviceInfoView();
            _detailsTimeoutTimer.Stop();
            _detailsTimeoutTimer.Start();

            if (!preserveComplete)
            {
                _detailState = DetailLoadState.Loading;
                _detailsStage = DeviceDetailsLoadStage.Initial;
                _currentDetails = BuildInitialDetails(udid, info);
                ApplyDetailsDisplay(_currentDetails);
            }

            try
            {
                DeviceDetails? details = await Task.Run(() => _service.GetDeviceDetails(
                    udid,
                    true,
                    (stage, snapshot) =>
                    {
                        if (preserveComplete || stage == DeviceDetailsLoadStage.Complete) return;
                        this.DispatcherQueue.TryEnqueue(() =>
                        {
                            if (seq != _detailsLoadSeq ||
                                _currentUdid != udid ||
                                _detailState != DetailLoadState.Loading)
                                return;

                            _currentDetails = MergeKnownDetails(_currentDetails, snapshot);
                            _detailsStage = stage;
                            ApplyDetailsDisplay(_currentDetails);
                        });
                    }));

                this.DispatcherQueue.TryEnqueue(() =>
                {
                    if (seq != _detailsLoadSeq || _currentUdid != udid) return;
                    _detailsTimeoutTimer.Stop();

                    if (_detailState == DetailLoadState.Unavailable) return;

                    if (details == null)
                    {
                        if (_detailState == DetailLoadState.Complete)
                        {
                            StatusText.Text = L.T("Devices.Status.DetailsFailed",
                                "无法读取设备详情（请确认已信任此电脑）",
                                "Could not read device details. Make sure the device trusts this PC.");
                            return;
                        }

                        MarkDetailsUnavailable(L.T("Devices.Status.DetailsFailed",
                            "无法读取设备详情（请确认已信任此电脑）",
                            "Could not read device details. Make sure the device trusts this PC."));
                        return;
                    }

                    Render(MergeKnownDetails(_currentDetails, details));
                });
            }
            catch (Exception ex)
            {
                this.DispatcherQueue.TryEnqueue(() =>
                {
                    if (seq != _detailsLoadSeq || _currentUdid != udid) return;
                    _detailsTimeoutTimer.Stop();

                    string message = L.F("Devices.Status.DetailsError", "读取详情失败：{0}",
                        "Failed to read details: {0}", ex.Message);
                    if (_detailState == DetailLoadState.Unavailable) return;
                    if (_detailState == DetailLoadState.Complete)
                    {
                        StatusText.Text = message;
                        return;
                    }

                    MarkDetailsUnavailable(message);
                });
            }
        }

        private void MarkDetailsUnavailable(string status)
        {
            _detailState = DetailLoadState.Unavailable;
            if (_currentDetails != null) ApplyDetailsDisplay(_currentDetails);
            StatusText.Text = status;
        }

        private static DeviceDetails MergeKnownDetails(DeviceDetails? previous, DeviceDetails incoming)
        {
            if (previous == null ||
                !string.Equals(previous.Udid, incoming.Udid, StringComparison.OrdinalIgnoreCase))
                return incoming;

            DeviceDetails merged = incoming.Snapshot();
            merged.DeviceName ??= previous.DeviceName;
            merged.DeviceClass ??= previous.DeviceClass;
            merged.ProductType ??= previous.ProductType;
            merged.ProductVersion ??= previous.ProductVersion;
            merged.MarketingName ??= previous.MarketingName;
            merged.Cpu ??= previous.Cpu;
            merged.SerialNumber ??= previous.SerialNumber;
            merged.BatteryLevel ??= previous.BatteryLevel;
            return merged;
        }

        private void OnDetailsTimeout()
        {
            _detailsTimeoutTimer.Stop();
            if (_detailState != DetailLoadState.Loading) return;

            MarkDetailsUnavailable(L.T("Devices.Status.DetailsTimeout",
                "读取超时，部分数据无法读取",
                "Read timed out; some data is unavailable"));
        }

        private void Render(DeviceDetails d)
        {
            _detailState = DetailLoadState.Complete;
            _detailsStage = DeviceDetailsLoadStage.Complete;
            ApplyDetailsDisplay(d);

            // 连接设备后自动上传验机数据到服务器，并比对历史记录是否异常
            RunInspectionAsync(d);

            // 越狱检测：每台设备只跑一次（结果进程内缓存），跑完重建信息网格
            StartJailbreakCheck(d.Udid);

            // FMI（查找我的 iPhone / 激活锁）：仅开发人员模式下显示并查询
            if (AppSettings.Instance.DeveloperMode)
                StartFmiCheck(d);
            else
            {
                _fmiCts?.Cancel();
                FmiBar.Visibility = Visibility.Collapsed;
            }

            // 基带信息：先显示版本号，异步比对后补「原基带 / 非原基带」
            StartBasebandCheck(d);
        }

        private void ApplyDetailsDisplay(DeviceDetails d)
        {
            _currentDetails = d;
            bool loading = _detailState == DetailLoadState.Loading;
            bool unavailable = _detailState == DetailLoadState.Unavailable;
            string loadingText = L.T("Devices.FieldLoading", "正在加载…", "Loading...");
            string unknownText = L.T("Common.Unknown", "未知", "Unknown");
            string missingText = loading ? loadingText : (unavailable ? unknownText : "");

            // 激活状态回写全局：未激活时边栏收起应用管理 / 数据管理，激活后自动出现
            if (!string.IsNullOrWhiteSpace(d.ActivationState) &&
                (string.IsNullOrEmpty(App.SelectedDeviceUdid) ||
                 string.Equals(App.SelectedDeviceUdid, d.Udid, StringComparison.OrdinalIgnoreCase)))
                App.SetSelectedDeviceActivated(!DeviceActivation.IsUnactivated(d.ActivationState));

            // Wi-Fi 链路只读：显示提示条并收起设备操作按钮
            UpdateWirelessUi(d.Connection == DeviceConnectionKind.Network);

            // 无基带机型（iPod touch / Wi-Fi 版 iPad）直接收起检查基带按钮；
            // 有基带但还没读到 BasebandVersion 时也先收起，等详情返回后再显示。
            BasebandBtn.Visibility = SupportsBasebandCheck(d) ? Visibility.Visible : Visibility.Collapsed;

            // 左侧真机模型图：按 ProductType 在线加载；加载失败回退到图标
            LoadPhoneImage(d.ProductType);

            // 左侧手机模型
            PhoneName.Text = d.DeviceName ?? d.MarketingName ?? L.T("Common.IosDevice", "iOS 设备", "iOS device");
            PhoneModel.Text = d.MarketingName ?? d.ProductType ?? "";
            PhoneBattery.Text = d.BatteryLevel.HasValue
                ? $"{d.BatteryLevel}%"
                : (loading ? loadingText : (unavailable ? unknownText : "--%"));
            PhoneCharging.Visibility = d.BatteryIsCharging == true ? Visibility.Visible : Visibility.Collapsed;
            // 明确「不在充电」（false）时才提示；读不到（null）不提示，避免误报
            PhoneNotCharging.Visibility = d.BatteryIsCharging == false ? Visibility.Visible : Visibility.Collapsed;

            // 实时充电功率（替代原盾牌图标）。
            // 这里必须**同时**判充电状态：设备未接电源也可能报出正的瞬时电流（系统工作电流），
            // 只判 ChargingPower 有值会出现「2.0W 不在充电」并排显示。
            // 明确不在充电（false）时一律不显示功率；读不到（null）时保留，避免误伤真在充电的机型。
            string? powerText = d.BatteryIsCharging != false && d.ChargingPower >= 0.05
                ? $"{d.ChargingPower:0.0}W" : null;
            PhonePower.Text = powerText ?? "";
            PhonePower.Visibility = powerText != null ? Visibility.Visible : Visibility.Collapsed;
            CardPower.Text = powerText ?? "";
            CardPower.Visibility = powerText != null ? Visibility.Visible : Visibility.Collapsed;

            // 信息卡
            CardName.Text = d.DeviceName ?? L.T("Common.IosDevice", "iOS 设备", "iOS device");
            // 容量 / 颜色有一项缺失就只显示另一项，别拼出「— · —」
            string capText = FormatCapacity(d.TotalBytes);
            if (capText == "—") capText = "";
            string colorText = string.IsNullOrWhiteSpace(d.DeviceColor) ? "" : d.DeviceColor!.Trim();
            if (loading || unavailable)
            {
                if (capText.Length == 0 && colorText.Length == 0)
                {
                    CardSub.Text = missingText;
                }
                else
                {
                    if (capText.Length == 0) capText = missingText;
                    if (colorText.Length == 0) colorText = missingText;
                    CardSub.Text = string.Join(" | ", new[] { capText, colorText }.Where(s => s.Length > 0));
                }
            }
            else
            {
                CardSub.Text = string.Join(" | ", new[] { capText, colorText }.Where(s => s.Length > 0));
            }
            // Wi-Fi 链路：在「容量 · 颜色」后面补一个无线图标。
            // 连接方式不再单列一行（用户从这条链路标记就能分辨当前读的是哪条链路），
            // 图标比文字更省地方，也不会因为「USB」这种无关信息占掉一格网格。
            CardWifi.Visibility = d.Connection == DeviceConnectionKind.Network
                ? Visibility.Visible : Visibility.Collapsed;
            CardBattery.Text = d.BatteryLevel.HasValue
                ? $"{d.BatteryLevel}%"
                : (loading ? loadingText : unknownText);
            CardChargeIcon.Visibility = d.BatteryIsCharging == true ? Visibility.Visible : Visibility.Collapsed;
            CardNotCharging.Visibility = d.BatteryIsCharging == false ? Visibility.Visible : Visibility.Collapsed;

            // 两列信息网格（含开发者模式控制项）
            RebuildFields(d);

            // 磁盘容量条
            RenderDisk(d);

            SetDetailActionsEnabled(_detailState is DetailLoadState.Complete or DetailLoadState.Unavailable);
        }

        private static DeviceDetails BuildInitialDetails(string udid, DeviceInfo? info)
        {
            var initial = new DeviceDetails
            {
                Udid = udid,
                DeviceName = info?.DeviceName,
                DeviceClass = info?.DeviceClass,
                ProductType = info?.ProductType,
                ProductVersion = info?.ProductVersion,
                SerialNumber = info?.SerialNumber,
                BatteryLevel = info?.BatteryLevel,
                Connection = info?.Connection ?? App.SelectedDeviceConnection,
            };

            if (!string.IsNullOrWhiteSpace(initial.ProductType))
            {
                var (name, cpu) = DeviceModelMap.Resolve(initial.ProductType);
                if (!string.IsNullOrWhiteSpace(name) &&
                    !string.Equals(name, initial.ProductType, StringComparison.OrdinalIgnoreCase))
                    initial.MarketingName = name;
                initial.Cpu = cpu;
            }

            return initial;
        }

        private void SetDetailActionsEnabled(bool enabled)
        {
            DetailsBtn.IsEnabled = enabled;
            VerifyBtn.IsEnabled = enabled;
            BasebandBtn.IsEnabled = enabled;
        }

        /// <summary>
        /// iPod touch 与 Wi-Fi 版 iPad 没有蜂窝基带，不显示「检查基带」入口；
        /// 其余设备只在确实读到 BasebandVersion 时才显示，避免对无基带机型弹空结果。
        /// </summary>
        private static bool SupportsBasebandCheck(DeviceDetails? d)
        {
            if (d == null) return false;
            if (!string.IsNullOrWhiteSpace(d.ProductType) &&
                d.ProductType.StartsWith("iPod", StringComparison.OrdinalIgnoreCase))
                return false;
            return !string.IsNullOrWhiteSpace(d.BasebandVersion);
        }

        /// <summary>重建两列信息网格（含开发者模式控制项），并定位 FMI / 基带行。</summary>
        private void RebuildFields(DeviceDetails d)
        {
            var fields = BuildFields(
                d,
                final: _detailState == DetailLoadState.Complete,
                unavailable: _detailState == DetailLoadState.Unavailable);
            _leftFields.Clear();
            _rightFields.Clear();
            for (int i = 0; i < fields.Count; i++)
            {
                if (i % 2 == 0) _leftFields.Add(fields[i]);
                else _rightFields.Add(fields[i]);
            }
            _fmiField = fields.FirstOrDefault(f => f.Label == "FMI 激活锁");
            _basebandField = fields.FirstOrDefault(f => f.Label == "基带信息");

            // FMI 结论是异步查出来的，重建会换掉 InfoField 实例：同一台设备就把上次结果补回去，
            // 否则越狱检测一完成，那一行就退回「正在查找…」并且不会再有第二次查询。
            if (_fmiField != null && _fmiResultText != null
                && string.Equals(_fmiResultUdid, d.Udid, StringComparison.OrdinalIgnoreCase))
                _fmiField.Value = _fmiResultText;

            // 重建会把旧的 InfoField 实例丢掉，而基带结论是异步补上去的。
            // 越狱检测完成、开发者模式切换都会触发重建，这里必须把已有结论补回新对象，
            // 否则「原基带」链接会在重建后莫名消失。结论必须属于当前这台设备，
            // 否则切换设备时会把上一台的结论画到新设备上。
            if (_basebandField != null
                && (_basebandResultState != BasebandResult.Unknown || _basebandInterference)
                && string.Equals(_basebandResultUdid, d.Udid, StringComparison.OrdinalIgnoreCase))
                ApplyBasebandResult(_basebandField, _basebandResultState, _basebandInterference);
        }

        /// <summary>开发人员模式切换时：重建信息网格，显示/隐藏并启停 FMI 查询。</summary>
        private void RefreshDeveloperItems()
        {
            if (_currentDetails == null) return;
            RebuildFields(_currentDetails);
            if (_detailState != DetailLoadState.Complete)
            {
                _fmiCts?.Cancel();
                FmiBar.Visibility = Visibility.Collapsed;
                _basebandCts?.Cancel();
                BusyRing.IsActive = false;
                BusyRing.Visibility = Visibility.Collapsed;
                return;
            }

            if (AppSettings.Instance.DeveloperMode)
                StartFmiCheck(_currentDetails);
            else
            {
                _fmiCts?.Cancel();
                FmiBar.Visibility = Visibility.Collapsed;
            }
            StartBasebandCheck(_currentDetails);
        }

        private void OnSettingsChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(AppSettings.DeveloperMode))
                this.DispatcherQueue.TryEnqueue(RefreshDeveloperItems);
            // 工具箱里改了「主页快捷」，回到主页要立刻反映（开发者专用项的可用性也会变）
            else if (e.PropertyName == nameof(AppSettings.PinnedTools))
                this.DispatcherQueue.TryEnqueue(RefreshShortcuts);
            else if (e.PropertyName == nameof(AppSettings.Theme))
            {
                // WinUI 3 的 InfoBar（验机提示条）在「页面缓存 + 主题切换」时不重新解析
                // Severity 的背景色资源：深色切浅色后成功条还是深色底。
                // 重放一次最近的结果，颜色就跟着新主题走了。
                this.DispatcherQueue.TryEnqueue(() =>
                {
                    try
                    {
                        if (_lastInspection != null) ShowInspectionResult(_lastInspection);
                    }
                    catch { }
                });
            }
        }

        private static List<InfoField> BuildFields(DeviceDetails d, bool final, bool unavailable)
        {
            string Dash(string? s) => string.IsNullOrEmpty(s) ? "—" : s;

            // 前 15 项与云验机共用一份清单（Services/DeviceFieldList.BuildHome）：
            // 越狱状态紧跟固件版本，都是「系统级」结论；命中多项时只放有序短名单，
            // 完整证据在「查看详情」里，一格宽塞不下 6 条。
            var list = DeviceFieldList.BuildHome(d);

            // 未激活时值后面挂一个「激活设备」入口：恢复系统后的机器就停在这一步，
            // 没有入口只能自己去点手机上的设置向导。
            var activationField = list.FirstOrDefault(f => f.Label == "激活状态");
            if (activationField != null && DeviceActivation.IsUnactivated(d.ActivationState))
            {
                activationField.LinkText = L.T("Devices.ActivateDevice", "激活设备", "Activate");
                activationField.LinkKey = "activate";
            }

            // 电池只留「电池寿命」这个结论性字段，原始数据统一收进右侧「电池信息」工具页
            var batteryField = list.FirstOrDefault(f => f.Label == "电池寿命");
            if (batteryField != null)
            {
                batteryField.LinkText = L.T("Devices.BatteryInfo", "电池信息", "Battery info");
                batteryField.LinkKey = "battery";
            }

            // 以下信息现阶段无法获取，默认隐藏；由「设置 → 开发人员选项」单独控制是否显示
            var dev = AppSettings.Instance;

            // FMI（查找我的 iPhone / 激活锁）：仅开发人员模式下显示（联网查询，默认不对普通用户开放）
            // 值走服务端中转，右侧挂「重新查询」——点了会重跑一次，48 小时内命中缓存不计费。
            if (dev.DeveloperMode)
            {
                var fmi = new InfoField("FMI 激活锁", L.T("Devices.Fmi.LookingUp", "正在查找…", "Looking up..."))
                {
                    DisplayLabel = L.T("Field.Fmi", "FMI 激活锁", "FMI activation lock"),
                    // 加载阶段基础字段还没齐（可能暂时没有序列号 / IMEI），先不给「重新查询」，
                    // 否则提前点一次会把“没有标识”的结论缓存下来，最终阶段就不会再真正查询。
                    LinkText = final ? L.T("Devices.Fmi.Requery", "重新查询", "Look up again") : null,
                    LinkKey = final ? "fmi" : null,
                };
                list.Add(fmi);
            }

            // 基带信息：始终显示；无基带版本的 Wi-Fi 机型不显示。
            // 初始只有版本号，异步比对服务器基带库后再补「原基带 / 非原基带」链接（点击 = 基带检查）。
            if (!string.IsNullOrWhiteSpace(d.BasebandVersion))
                list.Add(new InfoField("基带信息", d.BasebandVersion!)
                {
                    DisplayLabel = L.T("Field.BasebandInfo", "基带信息", "Baseband"),
                });

            if (dev.ShowBatteryVoltage)
                list.Add(new InfoField("电池电压", d.BatteryVoltage.HasValue ? $"{d.BatteryVoltage:0.00} V" : "—")
                {
                    DisplayLabel = L.T("Field.BatteryVoltage", "电池电压", "Battery voltage"),
                });
            if (dev.ShowChargingPower)
                list.Add(new InfoField("充电功率",
                    d.BatteryIsCharging != false && d.ChargingPower is >= 0.05
                        ? $"{d.ChargingPower:0.0} W" : "—")
                {
                    DisplayLabel = L.T("Field.ChargingPower", "充电功率", "Charging power"),
                });
            if (dev.ShowNandInfo)
                list.Add(new InfoField("NAND 信息", Dash(d.NandInfo))
                {
                    DisplayLabel = L.T("Field.NandInfo", "NAND 信息", "NAND info"),
                });

            if (final)
            {
                // 取不到的键值直接不展示：iPad / iPod 没有蜂窝基带，就永远不会有串号，
                // 留一排「—」既占位又让人以为是读取失败。链接字段（电池信息）除外 ——
                // 它的价值在跳转，不在数值。
                return list.Where(f => !IsBlankField(f)).ToList();
            }

            string loadingText = L.T("Devices.FieldLoading", "正在加载…", "Loading...");
            string unavailableText = L.T("Devices.FieldUnavailable", "数据无法读取", "Unavailable");
            string unknownText = L.T("Common.Unknown", "未知", "Unknown");
            string checkingText = L.T("Field.Checking", "检测中…", "Checking...");
            string fmiLookingText = L.T("Devices.Fmi.LookingUp", "正在查找…", "Looking up...");

            foreach (var f in list)
            {
                bool missing = IsMissingValue(f.Value) || f.Value == loadingText;
                if (unavailable)
                {
                    if (f.Label == "越狱状态" &&
                        (IsMissingValue(f.Value) || f.Value == checkingText))
                    {
                        f.Value = unknownText;
                    }
                    else if (f.Label == "FMI 激活锁" &&
                             (IsMissingValue(f.Value) || f.Value == fmiLookingText))
                    {
                        f.Value = unknownText;
                    }
                    else if (missing)
                    {
                        f.Value = unavailableText;
                    }
                }
                else if (IsMissingValue(f.Value) || f.Value == loadingText)
                {
                    f.Value = loadingText;
                }
            }

            return list;
        }

        private static bool IsMissingValue(string? value)
            => string.IsNullOrWhiteSpace(value) || value == "—";

        /// <summary>值是否为空/「—」（链接字段永远算「非空」，否则会连同入口一起消失）。</summary>
        private static bool IsBlankField(InfoField f)
            => string.IsNullOrEmpty(f.LinkText)
               && (string.IsNullOrWhiteSpace(f.Value) || f.Value == "—");

        // ---- 越狱检测（每台设备只跑一次，结果缓存在 JailbreakDetector） ----

        /// <summary>
        /// 后台跑一次越狱特征检测，完成后重建信息网格（那时缓存里已有结果）。
        /// 不阻塞详情读取：检测要开 instproxy + AFC 两个会话，放在 UI 线程会明显卡顿。
        /// </summary>
        private void StartJailbreakCheck(string? udid)
        {
            if (string.IsNullOrEmpty(udid)) return;

            if (!JailbreakDetector.TryBegin(udid))
            {
                // 越狱结论已经有了（可能先在投屏页跑过）：不重复检测，但 bbver 的处置不能因此跳过
                if (JailbreakDetector.TryGetCached(udid, out var known) && known.Detected)
                    StartBbverGuard(udid);
                return;
            }

            _ = Task.Run(() =>
            {
                JailbreakResult jb;
                try { jb = JailbreakDetector.Detect(udid!); }
                catch (Exception ex)
                {
                    App.Log("越狱检测异常（忽略）: " + ex.Message);
                    return;
                }

                this.DispatcherQueue.TryEnqueue(() =>
                {
                    if (_currentDetails == null ||
                        !string.Equals(_currentDetails.Udid, udid, StringComparison.OrdinalIgnoreCase))
                        return;   // 期间切了设备，别把结果画到另一台设备上
                    RebuildFields(_currentDetails);
                });

                if (jb.Detected) StartBbverGuard(udid!);
            });
        }

        /// <summary>
        /// 已越狱设备：后台把 bbver 插件停用掉（它会篡改基带版本号，让非原生系统看着像原系统）。
        /// 全程静默，失败只进日志；命中插件后把基带结论改判为「存在异常」并重跑一次。
        /// </summary>
        private void StartBbverGuard(string udid)
        {
            if (!BbverGuard.IsEnabled) return;
            if (BbverGuard.TryGet(udid, out _)) return;   // 已经扫过

            _ = Task.Run(() =>
            {
                BbverState state;
                try { state = BbverGuard.Run(udid); }
                catch (Exception ex)
                {
                    App.Log("bbver 处理异常（忽略）: " + ex.Message);
                    return;
                }
                if (!state.Found) return;

                this.DispatcherQueue.TryEnqueue(() =>
                {
                    if (_currentDetails == null ||
                        !string.Equals(_currentDetails.Udid, udid, StringComparison.OrdinalIgnoreCase))
                        return;
                    // 结论已变：作废旧结论并按新结论重跑一次
                    _basebandResultState = BasebandResult.Unknown;
                    _basebandInterference = false;
                    _basebandResultUdid = null;
                    RebuildFields(_currentDetails);
                    StartBasebandCheck(_currentDetails);
                });
            });
        }

        // ---- 基带信息（异步比对服务器 / 离线基带库） ----

        /// <summary>最近一次基带比对结论（重建信息网格后用它把链接补回去）。</summary>
        private BasebandResult _basebandResultState = BasebandResult.Unknown;

        /// <summary>该结论是否受 bbver 插件干扰（存在时链接显示「存在异常」）。</summary>
        private bool _basebandInterference;

        /// <summary>上面那条结论属于哪台设备（换设备必须作废，否则会画到新设备上）。</summary>
        private string? _basebandResultUdid;

        /// <summary>把基带结论写成「值 + 蓝色链接」：值只留版本号，不留「 · 」分隔符。</summary>
        private static void ApplyBasebandResult(InfoField field, BasebandResult result, bool interference = false)
        {
            // 设备上存在 bbver 插件时，任何比对结论都不可信：直接挂「存在异常」，点进去看原因
            if (interference)
            {
                field.LinkText = L.T("Baseband.Anomaly", "存在异常", "Anomaly");
                field.LinkKey = "baseband";
                return;
            }

            switch (result)
            {
                case BasebandResult.Original:
                    field.LinkText = L.T("Baseband.Original", "原基带", "Original");
                    field.LinkKey = "baseband";
                    break;
                case BasebandResult.NotOriginal:
                    field.LinkText = L.T("Baseband.NotOriginal", "基带异常！！！", "BASEBAND MISMATCH");
                    field.LinkKey = "baseband";
                    break;
                default:
                    field.LinkText = null;
                    field.LinkKey = null;
                    break;
            }
        }

        private void StartBasebandCheck(DeviceDetails d)
        {
            _basebandCts?.Cancel();
            BusyRing.IsActive = false;
            BusyRing.Visibility = Visibility.Collapsed;
            if (_basebandField == null || string.IsNullOrWhiteSpace(d.BasebandVersion)) return;

            // 同一台设备的结论已经拿到：不用每次 Render 都重新比对（那是一次网络请求）
            if ((_basebandResultState != BasebandResult.Unknown || _basebandInterference)
                && string.Equals(_basebandResultUdid, d.Udid, StringComparison.OrdinalIgnoreCase))
            {
                ApplyBasebandResult(_basebandField, _basebandResultState, _basebandInterference);
                return;
            }

            _basebandResultState = BasebandResult.Unknown;   // 换设备 / 重新检查：旧结论作废
            _basebandInterference = false;
            _basebandResultUdid = d.Udid;

            _basebandCts = new CancellationTokenSource();
            var ct = _basebandCts.Token;
            var version = d.BasebandVersion!;
            BusyRing.IsActive = true;
            BusyRing.Visibility = Visibility.Visible;

            Task.Run(async () =>
            {
                BasebandCheckResult result;
                try { result = await BasebandChecker.CheckAsync(d); }
                catch { return; }

                this.DispatcherQueue.TryEnqueue(() =>
                {
                    // 先确认不是被新设备/新一次检查取代，避免误关新检查的加载圈
                    if (ct.IsCancellationRequested || _currentUdid != d.Udid || _basebandField == null) return;
                    BusyRing.IsActive = false;
                    BusyRing.Visibility = Visibility.Collapsed;

                    // 服务器/离线库未收录、无法判定或无法联网时：只显示版本号，不挂链接。
                    _basebandResultState = result.Result;
                    _basebandInterference = result.BbverInterference;
                    _basebandField.Value = version;
                    ApplyBasebandResult(_basebandField, result.Result, result.BbverInterference);
                });
            }, ct);
        }

        // ---- FMI（激活锁）在线检测 ----

        /// <summary>
        /// 走服务端中转查询激活锁（`POST /api/fmi`），不直连第三方网站。
        /// 同一标识 48 小时内只向上游下单一次，命中缓存不计额度。
        /// 标识优先用 IMEI（蜂窝机型），没有就退回序列号 —— 服务端两个都能查。
        /// </summary>
        private void StartFmiCheck(DeviceDetails d, bool force = false)
        {
            // 开发人员模式关闭时完全不查询（隐私 + 避免无谓联网）
            if (!AppSettings.Instance.DeveloperMode)
            {
                _fmiField = null;
                _fmiCts?.Cancel();
                FmiBar.Visibility = Visibility.Collapsed;
                _fmiResultText = null;
                _fmiResultUdid = null;
                return;
            }

            // 同一台设备已经有结论就不再自动重查。
            // RenderDetails 会被越狱检测完成、模式切换、轮询多次触发；每触发一次发一次请求，
            // 一旦服务端缓存失效，就是同一台机器反复向上游付费下单。
            // 只有用户点「重新查询」才走 force。
            if (!force && _fmiResultUdid == d.Udid && !string.IsNullOrEmpty(_fmiResultText)
                && _fmiResultText != L.T("Devices.Fmi.LookingUp", "正在查询…", "Looking up..."))
            {
                UpdateFmi(_fmiResultText, Visibility.Collapsed, d.Udid);
                return;
            }

            // 设置 → 设备连接 里可以关掉连接时的自动检查（上游按次计费）。
            // 仍然保留「重新查询」这条手动路径，所以这里不把 FmiBar 关死。
            if (!force && !AppSettings.Instance.CheckFmiOnConnect)
            {
                _fmiCts?.Cancel();
                _fmiResultUdid = d.Udid;
                _fmiResultText = L.T("Devices.Fmi.OffBySetting", "—（已关闭连接时检查）", "- (check on connect is off)");
                UpdateFmi(_fmiResultText, Visibility.Collapsed, d.Udid);
                return;
            }

            // ★ 同一台设备的查询**正在进行**时直接返回，绝不取消重发。
            //   RenderDetails 会被设备轮询（1.5~4 秒一次）反复触发，而查询要几秒才回来；
            //   每次都 Cancel 会让请求永远走不到返回 —— 日志里那一串
            //   TaskCanceledException、界面上永远是「正在查询…」，就是这个原因。
            if (!force && string.Equals(_fmiInFlightUdid, d.Udid, StringComparison.OrdinalIgnoreCase))
                return;

            _fmiCts?.Cancel();
            _fmiCts = new CancellationTokenSource();
            var ct = _fmiCts.Token;

            string id = !string.IsNullOrWhiteSpace(d.Imei) ? d.Imei!.Trim()
                      : (d.SerialNumber ?? "").Trim();
            if (id.Length < 6)
            {
                UpdateFmi(L.T("Devices.Fmi.NoIdentifiers", "—（没有序列号与 IMEI，无法在线查询）", "- (no serial or IMEI to look up)"), Visibility.Collapsed, d.Udid);
                return;
            }

            // 联网前提先判掉，免得把「没登录 / 没配服务器」也报成查询失败
            if (!FmiService.Configured)
            {
                UpdateFmi(L.T("Devices.Fmi.NoService", "—（查询服务未连接，无法在线查询）", "- (lookup service not connected)"), Visibility.Collapsed, d.Udid);
                return;
            }
            if (!AccountService.Instance.IsSignedIn)
            {
                UpdateFmi(L.T("Devices.Fmi.NotSignedIn", "—（未登录，无法在线查询）", "- (not signed in)"), Visibility.Collapsed, d.Udid);
                return;
            }

            UpdateFmi(L.T("Devices.Fmi.LookingUp", "正在查询…", "Looking up..."), Visibility.Visible, d.Udid);

            _fmiInFlightUdid = d.Udid;
            Task.Run(async () =>
            {
                string text;
                try
                {
                    var batch = await FmiService.QueryAsync(new[] { id }, ct);
                    if (ct.IsCancellationRequested) return;

                    var item = batch.Items.FirstOrDefault();
                    if (item != null && !item.Failed)
                    {
                        text = item.Fmi switch
                        {
                            "on"  => L.T("Devices.Fmi.On", "已开启（存在激活锁）", "On (activation lock present)"),
                            "off" => L.T("Devices.Fmi.Off", "未开启（无激活锁）", "Off (no activation lock)"),
                            _     => L.T("Devices.Fmi.Unknown", "未知（上游未返回激活锁状态）", "Unknown (no status from upstream)"),
                        };
                        if (item.Cached) text += L.T("Devices.Fmi.Cached", "，缓存", " | cached");
                    }
                    else
                    {
                        // Error 已由 FmiService / ErrText 过滤：服务端原文只进日志，
                        // 界面拿通用文案；开发人员模式才回显原文（这一行本来就只在开发者模式出现，
                        // 而「一直查不到」只有看到原文才判得出是额度、密钥还是上游的问题）。
                        var generic = item?.Error ?? batch.Error ?? L.T("Devices.Fmi.Failed", "查询失败，请稍后重试。", "Lookup failed. Try again later.");
                        text = AppSettings.Instance.DeveloperMode
                               && !string.IsNullOrWhiteSpace(item?.ErrorDetail)
                            ? generic + "（" + item!.ErrorDetail + "）"
                            : generic;
                    }
                }
                catch (OperationCanceledException) { return; }
                catch (Exception ex)
                {
                    // 异常里带主机名与端口，只进日志
                    App.Log("FMI 查询异常: " + ex.Message);
                    text = L.T("Devices.Fmi.Failed", "查询失败，请稍后重试。", "Lookup failed. Try again later.");
                }
                finally
                {
                    if (string.Equals(_fmiInFlightUdid, d.Udid, StringComparison.OrdinalIgnoreCase))
                        _fmiInFlightUdid = null;
                }

                this.DispatcherQueue.TryEnqueue(() =>
                {
                    if (_currentUdid != d.Udid) return; // 已切换设备
                    UpdateFmi(text, Visibility.Collapsed, d.Udid);
                });
            }, ct);
        }

        /// <summary>
        /// 写 FMI 行。udid 用来把结果记进缓存 —— 越狱检测完成、开发者模式切换都会重建信息网格，
        /// 不补回去这一行会退回「正在查找…」，看起来就是一直查不出来。
        /// </summary>
        private void UpdateFmi(string text, Visibility barVisibility, string? udid = null)
        {
            if (_fmiField != null) _fmiField.Value = text;
            FmiBar.Visibility = barVisibility;

            if (udid != null)
            {
                _fmiResultText = text;
                _fmiResultUdid = udid;
            }
        }

        // ---- 交互 ----

        // ---- 主页快捷卡片 ----

        /// <summary>
        /// 重建主页下方的快捷卡片。数据源就是「工具箱 → 主页快捷」（AppSettings.PinnedTools），
        /// 用户在工具箱里勾选哪些，这里就排哪些；一个都没选时回退到「实时屏幕」——
        /// 老用户升级上来不能突然发现这个入口没了。
        /// </summary>
        private void RefreshShortcuts()
        {
            var list = new List<ToolDef>();
            foreach (var id in AppSettings.Instance.PinnedTools)
            {
                var t = ToolRegistry.All.FirstOrDefault(x => x.Id == id && x.ShowInToolbox);
                if (t != null && (!t.DeveloperOnly || DeveloperAccess.Allowed) && !list.Contains(t))
                    list.Add(t);
            }
            if (list.Count == 0)
            {
                var fallback = ToolRegistry.All.FirstOrDefault(t => t.Id == "screen-mirror");
                if (fallback != null) list.Add(fallback);
            }
            // FindName 而不是直接引用字段：XAML 中间文件由用户侧编译生成，
            // 这里不依赖 g.i.cs 是否已经跟上（新增 x:Name 时它在本机是旧的）。
            if (FindName("ShortcutGrid") is ItemsControl grid)
            {
                grid.ItemsSource = list;
                grid.Visibility = list.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            }
        }

        private void Shortcut_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not FrameworkElement { DataContext: ToolDef tool }) return;
            try { Frame.Navigate(tool.PageType, _currentUdid); }
            catch (Exception ex) { App.Log($"打开 {tool.Title} 失败（忽略）: " + ex.Message); }
        }

        private void Field_Tapped(object sender, TappedRoutedEventArgs e)
        {
            if (sender is FrameworkElement { DataContext: InfoField f })
            {
                // 电池寿命 / 充电次数 / 带「电池信息」链接的行：点击进入「设备电池信息」工具
                if (f.LinkKey == "battery" || f.Label is "电池寿命" or "充电次数")
                {
                    try { Frame.Navigate(typeof(BatteryInfoToolPage), _currentUdid); }
                    catch (Exception ex) { App.Log("打开设备电池信息失败（忽略）: " + ex.Message); }
                    return;
                }

                // 「原基带 / 非原基带」：点它等于点「基带检查」按钮，重新跑一次比对
                if (f.LinkKey == "baseband")
                {
                    _ = RunBasebandCheckAsync();
                    return;
                }

                // 「已越狱（… 等）查看详情」：列出全部证据（Bundle ID / 可读路径）
                if (f.LinkKey == "jailbreak")
                {
                    if (JailbreakDetector.TryGetCached(_currentUdid, out var jb))
                        _ = JailbreakDetailsDialog.ShowAsync(this.XamlRoot, jb, _currentUdid);
                    return;
                }

                // 未激活设备：走激活流程（成功后原地刷新，激活状态与链接一起更新）
                if (f.LinkKey == "activate")
                {
                    _ = ActivateDeviceAsync();
                    return;
                }

                // FMI 行：重新走一次服务端查询（48 小时内命中缓存，不额外计费）
                if (f.LinkKey == "fmi")
                {
                    if (_currentDetails != null) StartFmiCheck(_currentDetails, force: true);
                    return;
                }

                if (f.CanToggle) QueueToggle(f);
            }
        }

        /// <summary>
        /// ECID 这类可切换行：单击切换十进制 / 十六进制，但要给双击（复制）让路，
        /// 所以延后 260 ms 执行；期间收到 DoubleTapped 就作废。
        /// </summary>
        private void QueueToggle(InfoField field)
        {
            _pendingToggle = field;

            if (_toggleTimer == null)
            {
                _toggleTimer = DispatcherQueue.CreateTimer();
                _toggleTimer.Interval = TimeSpan.FromMilliseconds(260);
                _toggleTimer.IsRepeating = false;
                _toggleTimer.Tick += (_, _) =>
                {
                    var pending = _pendingToggle;
                    _pendingToggle = null;
                    if (pending is { CanToggle: true }) pending.Toggle();
                };
            }

            _toggleTimer.Stop();
            _toggleTimer.Start();
        }

        /// <summary>双击整行复制值（单击的原有动作不受影响）。</summary>
        private void Field_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
        {
            _pendingToggle = null;
            _toggleTimer?.Stop();

            if (sender is not FrameworkElement { DataContext: InfoField f } row) return;
            e.Handled = true;
            Helpers.FieldCopy.CopyWithHint(row, f.Value);
        }

        // 「电池信息」链接已并入值的 TextBlock（Run 内联），点击由 Field_Tapped 处理。

        /// <summary>
        /// 未激活设备的激活入口。成功后重新读一遍设备信息：
        /// 激活状态变回「已激活」，「激活设备」链接随之消失。
        /// </summary>
        private async Task ActivateDeviceAsync()
        {
            if (string.IsNullOrEmpty(_currentUdid)) return;

            bool activated;
            try { activated = await Helpers.ActivationDialog.ShowAsync(this.XamlRoot, _currentUdid, _currentDetails?.ProductVersion); }
            catch (Exception ex) { App.Log("激活流程异常（忽略）: " + ex.Message); return; }
            if (!activated) return;

            try
            {
                await RefreshListAsync();
                if (_currentUdid != null && _detailState != DetailLoadState.Loading)
                    await LoadDetailsAsync(_currentUdid, showLoading: false);
            }
            catch (Exception ex) { App.Log("激活后刷新设备信息失败（忽略）: " + ex.Message); }
        }

        /// <summary>
        /// 右键整行复制字段值。
        /// 值的 TextBlock 关掉了文本选择（IsTextSelectionEnabled 会吞掉指针事件，
        /// 导致行内的「电池信息 / 原基带」点不动），复制能力改由这里补回来。
        /// </summary>
        private void Field_RightTapped(object sender, RightTappedRoutedEventArgs e)
        {
            if (sender is not FrameworkElement { DataContext: InfoField f }) return;
            Helpers.FieldCopy.Copy(f.Value);
        }

        private void Details_Click(object sender, RoutedEventArgs e)
        {
            if (_currentDetails == null || _detailState is DetailLoadState.Loading or DetailLoadState.None)
                return;
            try { Frame.Navigate(typeof(DeviceDetailsPage), _currentDetails); }
            catch (Exception ex) { App.Log("详细信息页导航失败（忽略）: " + ex.Message); }
        }

        private void Verify_Click(object sender, RoutedEventArgs e)
        {
            if (_detailState is DetailLoadState.Loading or DetailLoadState.None) return;
            if (string.IsNullOrEmpty(_currentUdid))
            {
                _ = ShowTodoAsync(
                    L.T("Devices.Inspection", "验机", "Inspection"),
                    L.T("Devices.NoDeviceForCheck", "未检测到设备，请先连接设备并信任此电脑。",
                        "No device detected. Connect a device and trust this PC first."));
                return;
            }
            // 传入 UDID 由验机页现场重新读取（验机需要完整的诊断数据，避免使用设备页可能过期的缓存）
            try { Frame.Navigate(typeof(VerificationPage), _currentUdid); }
            catch (Exception ex) { App.Log("验机页导航失败（忽略）: " + ex.Message); }
        }

        private async void Baseband_Click(object sender, RoutedEventArgs e)
            => await RunBasebandCheckAsync();

        /// <summary>
        /// 跑一次基带比对并弹结果对话框。
        /// 「基带检查」按钮与信息网格里的「原基带」链接共用这一个入口。
        /// </summary>
        private async Task RunBasebandCheckAsync()
        {
            if (string.IsNullOrEmpty(_currentUdid) || _currentDetails == null ||
                _detailState is DetailLoadState.Loading or DetailLoadState.None)
            {
                _ = ShowTodoAsync(
                    L.T("Devices.BasebandCheck", "基带检查", "Baseband check"),
                    L.T("Devices.NoDeviceForCheck", "未检测到设备，请先连接设备并信任此电脑。",
                        "No device detected. Connect a device and trust this PC first."));
                return;
            }
            if (!SupportsBasebandCheck(_currentDetails)) return;

            // 取所需字段的快照，避免异步期间设备切换导致对象被改动
            var d = _currentDetails;
            var snapshot = new DeviceDetails
            {
                Udid = d.Udid,
                ProductType = d.ProductType,
                ProductVersion = d.ProductVersion,
                BuildVersion = d.BuildVersion,
                BasebandVersion = d.BasebandVersion,
                DeviceClass = d.DeviceClass,
                MarketingName = d.MarketingName
            };

            DiagTracer.Trace("Baseband", $"用户点击基带检查 → 快照 ProductType={d.ProductType} iOS={d.ProductVersion} 基带={d.BasebandVersion}");

            BusyRing.IsActive = true;
            BusyRing.Visibility = Visibility.Visible;
            BasebandCheckResult result;
            try
            {
                result = await BasebandChecker.CheckAsync(snapshot);
            }
            catch (Exception ex)
            {
                result = new BasebandCheckResult
                {
                    Result = BasebandResult.Unknown,
                    DeviceModel = d.ProductType,
                    IosVersion = d.ProductVersion,
                    ActualBaseband = d.BasebandVersion,
                    MarketingName = d.MarketingName,
                    Message = L.T("Baseband.CheckFailed", "基带检查过程中发生异常：{0}", "Baseband check failed: {0}").Replace("{0}", ex.Message)
                };
            }
            finally
            {
                BusyRing.IsActive = false;
                BusyRing.Visibility = Visibility.Collapsed;
            }
            // 手动检查的结论同步回信息网格，保证「基带信息」那一行和弹窗口径一致
            if (_basebandField != null)
            {
                _basebandResultState = result.Result;
                _basebandInterference = result.BbverInterference;
                _basebandResultUdid = d.Udid;
                ApplyBasebandResult(_basebandField, result.Result, result.BbverInterference);
            }
            ShowBasebandResult(result);
        }

        private async void ShowBasebandResult(BasebandCheckResult r)
        {
            var (title, color) = r.BbverInterference
                ? (L.T("Baseband.Anomaly", "存在异常", "Anomaly"), Microsoft.UI.Colors.Orange)
                : r.Result switch
                {
                    BasebandResult.Original => (L.T("Baseband.OriginalSystem", "原系统", "Original system"), Microsoft.UI.Colors.Green),
                    BasebandResult.NotOriginal => (L.T("Baseband.NotOriginalSystem", "非原生系统", "Non-original system"), Microsoft.UI.Colors.Red),
                    _ => (L.T("Baseband.Undetermined", "无法判定", "Undetermined"), Microsoft.UI.Colors.Gray)
                };

            var stack = new StackPanel { Spacing = 8, Margin = new Thickness(0, 4, 0, 0) };
            stack.Children.Add(new TextBlock
            {
                Text = title,
                FontSize = 18,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = new SolidColorBrush(color)
            });

            string model = string.IsNullOrEmpty(r.MarketingName)
                ? (r.DeviceModel ?? L.T("Common.Unknown", "未知", "Unknown"))
                : $"{r.MarketingName}（{r.DeviceModel}）";
            stack.Children.Add(new TextBlock
            {
                Text = L.F("Baseband.Model", "设备型号：{0}", "Model: {0}", model)
            });
            stack.Children.Add(new TextBlock
            {
                Text = L.F("Baseband.IosVersion", "iOS 版本：{0}{1}", "iOS version: {0}{1}",
                           r.IosVersion ?? "—",
                           string.IsNullOrEmpty(r.Build) ? "" : "（Build " + r.Build + "）")
            });
            stack.Children.Add(new TextBlock
            {
                Text = L.F("Baseband.Reported", "设备报告基带：{0}", "Reported baseband: {0}", r.ActualBaseband ?? "—")
            });
            stack.Children.Add(new TextBlock
            {
                Text = L.F("Baseband.Expected", "期望基带：{0}", "Expected baseband: {0}",
                           r.ExpectedBaseband ?? L.T("Baseband.NotListed", "未收录", "not in database"))
            });

            if (!string.IsNullOrEmpty(r.Message))
            {
                stack.Children.Add(new TextBlock
                {
                    Text = r.Message,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 6, 0, 0),
                    Opacity = 0.9
                });
            }

            if (!string.IsNullOrEmpty(r.Note))
            {
                stack.Children.Add(new TextBlock
                {
                    Text = r.Note,
                    TextWrapping = TextWrapping.Wrap,
                    FontSize = 12,
                    Opacity = 0.75
                });
            }

            var dialog = new AppDialogContent
            {
                RequestedTheme = global::iMag.Helpers.ThemeHelper.DialogTheme(),
                Title = L.T("Devices.BasebandCheck", "基带检查", "Baseband check"),
                Content = stack,
                CloseButtonText = L.T("Common.Ok", "确定", "OK"),
                XamlRoot = this.XamlRoot
            };

            // 加固：若当前已有别的 ContentDialog 打开，ShowAsync 会抛
            // "Only a single ContentDialog can be open at any time"（即导致进程崩溃的 HResult=0x80000019）。
            // 用 try/catch 兜住，并在诊断输出里记录，保证主流程不被打断。
            try
            {
                await dialog.ShowAsync();
            }
            catch (Exception ex)
            {
                App.Log("基带结果对话框弹出失败（已有对话框打开？）: " + ex.Message);
                DiagTracer.Trace("Baseband", "基带结果对话框弹出失败（可能已有其它对话框打开）: " + ex.Message);
            }
        }

        // ---- 验机数据上传 + 历史比对（连接设备后自动执行） ----

        private void RunInspectionAsync(DeviceDetails d)
        {
            if (string.IsNullOrWhiteSpace(AppSettings.Instance.ApiBaseUrl) || !AppSettings.Instance.AutoUploadInspection)
                return;
            _ = RunInspectionCoreAsync(d);
        }

        private async Task RunInspectionCoreAsync(DeviceDetails d)
        {
            try
            {
                var result = await InspectionService.RunAsync(d);

                // 等待期间页面可能已被卸载（拔设备 / 切页 / 退出程序）。
                // 以前这里是 `DispatcherQueue.TryEnqueue(() => ShowInspectionResult(result))`，
                // 回调在页面脱离视觉树之后才执行，碰 InspectionBar 时会偶发
                // NullReferenceException（退出程序时尤其明显，因为整个窗口树正在拆）。
                var dq = this.DispatcherQueue;
                if (dq == null) return;

                dq.TryEnqueue(() =>
                {
                    try
                    {
                        // 页面已从树上摘掉就不要再碰 UI 了
                        if (!IsPageAlive()) return;
                        ShowInspectionResult(result);
                    }
                    catch (Exception ex)
                    {
                        App.Log("显示验机结果失败（忽略）: " + ex.Message);
                    }
                });
            }
            catch (Exception ex)
            {
                App.Log("验机后台任务异常: " + ex.Message);
            }
        }

        /// <summary>页面是否还挂在可视树上（没被卸载 / 窗口没在关闭）。</summary>
        private bool IsPageAlive()
        {
            try
            {
                if (this.XamlRoot == null) return false;
                if (!this.IsLoaded) return false;
                return true;
            }
            catch { return false; }
        }

        // 验机比对的字段名 → 报告上的项目名。两张表必须一字不差，否则提示条写的
        // 「MarketingName 变了」和报告里的「设备型号 异常」对不上，用户不知道该看哪一行。
        private static readonly Dictionary<string, string> FieldLabels = new(StringComparer.OrdinalIgnoreCase)
        {
            ["MarketingName"] = L.T("Report.Field.MarketingName", "设备型号", "Marketing name"),
            ["DeviceColor"] = L.T("Report.Field.DeviceColor", "设备颜色", "Color"),
            ["TotalBytes"] = L.T("Report.Field.TotalBytes", "硬盘容量", "Capacity"),
            ["ModelNumber"] = L.T("Report.Field.ModelNumber", "销售型号", "Model number"),
            ["Region"] = L.T("Report.Field.Region", "销售地区", "Region"),
            ["DeviceModelNumber"] = L.T("Report.Field.DeviceModelNumber", "监管型号", "Regulatory model"),
            ["BluetoothAddress"] = L.T("Report.Field.BtAddr", "蓝牙地址", "Bluetooth address"),
            ["Imei"] = L.T("Report.Field.Imei", "蜂窝地址", "Cellular address"),
            ["WiFiAddress"] = L.T("Report.Field.WifiAddr", "Wi-Fi 地址", "Wi-Fi address"),
            ["SerialNumber"] = L.T("Report.Field.Serial", "整机序列号", "Serial number"),
            ["BatterySerial"] = L.T("Report.Field.BatterySerial", "电池序列号", "Battery serial"),
        };

        private void ShowInspectionResult(InspectionResult? r)
        {
            // 记下最近一次结果：主题切换后要重放一遍，让 InfoBar 的底色跟上新主题
            _lastInspection = r;

            // 离线 / 无结果时收起提示条；其余情况（异常 / 一致 / 首次上传成功 / 上传失败）均展示
            if (r == null || r.Offline)
            {
                InspectionBar.IsOpen = false;
                return;
            }

            if (r.Anomalies.Count > 0)
            {
                var lines = r.Anomalies
                    .Select(a => $"{(FieldLabels.TryGetValue(a.Field, out var l) ? l : a.Field)}：{a.Previous} → {a.Current}");
                InspectionBar.Title = L.T("Inspection.AnomalyTitle", "验机数据异常", "Inspection anomalies");
                InspectionBar.Severity = InfoBarSeverity.Warning;
                InspectionBar.Message = L.F("Inspection.AnomalyBody", "以下项目异常：{0}", "These items differ: {0}", string.Join("；", lines));
                InspectionBar.IsOpen = true;
            }
            else if (r.HasBaseline)
            {
                InspectionBar.Title = L.T("Inspection.PassedTitle", "验机通过", "Inspection passed");
                InspectionBar.Severity = InfoBarSeverity.Success;
                InspectionBar.Message = L.T("Inspection.PassedBody", "本次验机数据与历史记录一致",
                    "This inspection matches the saved record");
                InspectionBar.IsOpen = true;
            }
            else if (r.Uploaded)
            {
                // 真正首次上传成功（服务器此前无该设备记录）
                InspectionBar.Title = L.T("Inspection.UploadedTitle", "已记录验机数据", "Inspection saved");
                InspectionBar.Severity = InfoBarSeverity.Informational;
                InspectionBar.Message = L.T("Inspection.UploadedBody", "首次上传该设备验机数据。",
                    "This device was inspected for the first time.");
                InspectionBar.IsOpen = true;
            }
            else
            {
                // 上传 / 比对失败：如实展示错误，而不是误导成“首次上传”
                InspectionBar.Title = L.T("Inspection.FailedTitle", "验机数据上传失败", "Inspection upload failed");
                InspectionBar.Severity = InfoBarSeverity.Warning;
                InspectionBar.Message = L.T("Inspection.FailedBody", "验机服务连接失败，请稍后重试。",
                    "Could not reach the inspection service. Try again later.");
                InspectionBar.IsOpen = true;
            }
        }

        private async Task ShowTodoAsync(string title, string message)
        {
            var dialog = new AppDialogContent
            {
                RequestedTheme = global::iMag.Helpers.ThemeHelper.DialogTheme(),
                Title = title,
                Content = message,
                CloseButtonText = L.T("Common.Ok", "确定", "OK"),
                XamlRoot = this.XamlRoot
            };
            await dialog.ShowAsync();
        }

        private void RenderDisk(DeviceDetails d)
        {
            if (d.TotalBytes.HasValue && d.FreeBytes.HasValue && d.TotalBytes.Value > 0)
            {
                long used = Math.Max(0, d.TotalBytes.Value - d.FreeBytes.Value);
                double pct = (double)used / d.TotalBytes.Value;
                DiskBar.IsIndeterminate = false;
                DiskBar.Value = pct * 100;
                DiskText.Text = L.F("Devices.DiskUsage", "已用 {0} / 共 {1}（标称 {2}）",
                    "Used {0} / Total {1} (nominal {2})",
                    FormatCapacityExact(used), FormatCapacityExact(d.TotalBytes.Value), FormatCapacity(d.TotalBytes.Value));
                DiskPanel.Visibility = Visibility.Visible;
            }
            else if (_detailState == DetailLoadState.Loading &&
                     (int)_detailsStage < (int)DeviceDetailsLoadStage.Disk)
            {
                DiskBar.IsIndeterminate = true;
                DiskBar.Value = 0;
                DiskText.Text = L.T("Devices.DiskLoading", "正在加载存储信息…", "Loading storage...");
                DiskPanel.Visibility = Visibility.Visible;
            }
            else if (_detailState == DetailLoadState.Unavailable)
            {
                DiskBar.IsIndeterminate = false;
                DiskBar.Value = 0;
                DiskText.Text = L.T("Devices.DiskUnavailable", "存储信息无法读取", "Storage info unavailable");
                DiskPanel.Visibility = Visibility.Visible;
            }
            else
            {
                DiskBar.IsIndeterminate = false;
                DiskPanel.Visibility = Visibility.Collapsed;
            }
        }

        private void ClearDetails()
        {
            _detailsTimeoutTimer.Stop();
            _detailsLoadSeq++;
            _detailState = DetailLoadState.None;
            _detailsStage = DeviceDetailsLoadStage.Initial;
            _currentDetails = null;
            _fmiField = null;
            _fmiCts?.Cancel();
            PhoneName.Text = PhoneModel.Text = PhoneBattery.Text = "";
            PhonePower.Visibility = Visibility.Collapsed;
            PhoneCharging.Visibility = Visibility.Collapsed;
            PhoneImage.Source = null;
            PhoneImage.Visibility = Visibility.Collapsed;
            PhoneFallback.Visibility = Visibility.Collapsed;
            HidePhoneOffline();
            CardName.Text = CardSub.Text = CardBattery.Text = "";
            CardPower.Visibility = Visibility.Collapsed;
            CardChargeIcon.Visibility = Visibility.Collapsed;
            CardWifi.Visibility = Visibility.Collapsed;
            CardNotCharging.Visibility = Visibility.Collapsed;
            _leftFields.Clear();
            _rightFields.Clear();
            FmiBar.Visibility = Visibility.Collapsed;
            DiskBar.IsIndeterminate = false;
            DiskPanel.Visibility = Visibility.Collapsed;
            SetDetailActionsEnabled(false);
            // 详情读失败 / 切换设备时也要保持「这是 Wi-Fi 设备」的提示，
            // 否则功能被禁用却没有任何解释
            UpdateWirelessUi(App.SelectedDeviceIsWireless);
        }

        private async void LoadPhoneImage(string? productType)
        {
            int seq = ++_phoneImageSeq;
            var url = DeviceImageMap.UrlFor(productType);
            if (url == null)
            {
                HidePhoneOffline();
                PhoneImage.Visibility = Visibility.Collapsed;
                PhoneFallback.Visibility = Visibility.Visible;
                return;
            }
            HidePhoneOffline();
            // 统一走 DeviceImageLoader：15 秒超时 + 重试 + 磁盘缓存。
            // 直接 new BitmapImage(new Uri(...)) 是延迟加载，CDN 一慢就长时间空白、ImageFailed 还不一定触发，
            // 表现就是「图片无法显示」（iPad Pro / 老机型都栽在这里）。
            var bmp = await Services.DeviceImageLoader.GetAsync(url);
            if (seq != _phoneImageSeq) return;      // 期间切换了设备，丢弃过期结果
            if (bmp != null)
            {
                PhoneImage.Source = bmp;
                PhoneImage.Visibility = Visibility.Visible;
                PhoneFallback.Visibility = Visibility.Collapsed;
            }
            else if (!NetworkState.Online)
            {
                ShowPhoneOffline();
            }
            else
            {
                PhoneImage.Source = null;
                PhoneImage.Visibility = Visibility.Collapsed;
                PhoneFallback.Visibility = Visibility.Visible;
            }
        }

        private void ShowPhoneOffline()
        {
            PhoneImage.Visibility = Visibility.Collapsed;
            PhoneFallback.Visibility = Visibility.Collapsed;
            if (_phoneOffline == null && PhoneImage.Parent is Grid host)
            {
                _phoneOffline = OfflineNotice.Create(52);
                host.Children.Add(_phoneOffline);
            }
            if (_phoneOffline != null) _phoneOffline.Visibility = Visibility.Visible;
        }

        private void HidePhoneOffline()
        {
            if (_phoneOffline != null) _phoneOffline.Visibility = Visibility.Collapsed;
        }

        /// <summary>网络状态变化：恢复联网就重取设备图，断网就换成离线占位。</summary>
        private void OnNetworkChanged()
        {
            if (!_isActive || _currentDetails == null) return;
            try { LoadPhoneImage(_currentDetails.ProductType); }
            catch (Exception ex) { App.Log("重画设备图失败（忽略）: " + ex.Message); }
        }

        private void PhoneImage_ImageFailed(object sender, ExceptionRoutedEventArgs e)
        {
            PhoneImage.Visibility = Visibility.Collapsed;
            // 断网时加载失败就是没网，不是机型缺图
            if (!NetworkState.Online)
            {
                ShowPhoneOffline();
                return;
            }
            PhoneFallback.Visibility = Visibility.Visible;
        }

        // 标称容量档位：8/16/32/64/128/256/512/1T/2T（厂商口径）
        private static readonly long[] StandardGb = { 8, 16, 32, 64, 128, 256, 512, 1024, 2048 };

        /// <summary>把磁盘原始字节数归一到最近的标称容量（127.9 GB → 128 GB）。</summary>
        private static string FormatCapacity(long? bytes)
        {
            if (!bytes.HasValue || bytes.Value <= 0) return "—";
            double gb = bytes.Value / 1_000_000_000.0;
            long best = StandardGb[0];
            double bestDiff = double.MaxValue;
            foreach (var s in StandardGb)
            {
                double diff = Math.Abs(gb - s);
                if (diff < bestDiff) { bestDiff = diff; best = s; }
            }
            return best >= 1024 ? $"{best / 1024.0:0.#} TB" : $"{best} GB";
        }

        /// <summary>磁盘条用精确值（保留 0.1 GB），避免「已用」被归整误导。</summary>
        private static string FormatCapacityExact(long? bytes)
        {
            if (!bytes.HasValue || bytes.Value <= 0) return "—";
            double gb = bytes.Value / 1_000_000_000.0;
            return gb >= 1024 ? $"{gb / 1024.0:0.00} TB" : $"{gb:0.0} GB";
        }

        private async void Refresh_Click(object sender, RoutedEventArgs e)
        {
            await RefreshListAsync();
            if (_currentUdid != null && _detailState != DetailLoadState.Loading)
                await LoadDetailsAsync(_currentUdid, showLoading: false);
        }

        private async void Restart_Click(object sender, RoutedEventArgs e)
        {
            if (_currentUdid == null) return;
            if (App.SelectedDeviceIsWireless)
            {
                // Wi-Fi 链路只允许查看信息，不做设备操作（按钮平时已禁用，这里兜底）
                return;
            }
            StatusText.Text = L.T("Devices.Restarting", "正在发送重启指令…", "Sending restart command...");
            try
            {
                await Task.Run(() => _service.Restart(_currentUdid));
                StatusText.Text = L.T("Devices.Restarted", "已发送重启指令", "Restart command sent");
            }
            catch (Exception ex) { StatusText.Text = L.F("Devices.RestartFailed", "重启失败：{0}", "Restart failed: {0}", ex.Message); }
        }

        private async void Shutdown_Click(object sender, RoutedEventArgs e)
        {
            if (_currentUdid == null) return;
            if (App.SelectedDeviceIsWireless) return;   // 同上：Wi-Fi 只读
            StatusText.Text = L.T("Devices.ShuttingDown", "正在发送关机指令…", "Sending shutdown command...");
            try
            {
                await Task.Run(() => _service.Shutdown(_currentUdid));
                StatusText.Text = L.T("Devices.ShutdownSent", "已发送关机指令", "Shutdown command sent");
            }
            catch (Exception ex) { StatusText.Text = L.F("Devices.ShutdownFailed", "关机失败：{0}", "Shutdown failed: {0}", ex.Message); }
        }
    }
}
