using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Navigation;
using Windows.Storage.Streams;
using iMag.Services;

namespace iMag.Pages;

public sealed partial class AppsPage : Page
{
    private readonly IAppService _appService = new LibiMobileAppService();
    private readonly IDeviceService _deviceService = new LibiMobileDeviceService();
    private readonly ObservableCollection<AppInfo> _apps = new();

    /// <summary>
    /// 在线图标专用 HttpClient：超时必须短。
    /// 没有 Internet 时，每个请求都要等满超时才失败；如果沿用 15 秒，75 个应用即使并发也会让
    /// 「先铺一层在线图标」变成几十秒的等待，用户看到的就是「图标一直不出来」。
    /// </summary>
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(6) };

    private string? _currentUdid;
    // 刷新代际：切换设备后旧请求的结果必须被丢弃。
    private int _refreshGen;
    private CancellationTokenSource? _iconCts;
    private bool _subscribed;

    /// <summary>设备侧已经给出图标的 bundleId。在线图标只在「设备还没给」时生效，避免慢的覆盖真的。</summary>
    private readonly HashSet<string> _deviceIcons = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _iconLock = new();

    /// <summary>成功挂到界面上的图标张数（只用于前几张打日志，确认链路通）。</summary>
    private static int _iconAppliedCount;

    /// <summary>安装进行中：此时禁止刷新整表，否则正在安装的行会被冲掉。</summary>
    private bool _installing;

    public AppsPage()
    {
        this.InitializeComponent();
        AppList.ItemsSource = _apps;

        // 注意：不再做 3 秒定时全量刷新 —— instproxy_browse 单次就要数秒，
        // 定时器叠加会导致请求堆积甚至卡死；改为进入页面加载一次 + 手动刷新。
        _ = RefreshAsync();
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        // 订阅全局设备切换（边栏 / 设备信息页选中后，本页即时刷新）
        if (!_subscribed) { App.SelectedDeviceChanged += OnGlobalDeviceChanged; _subscribed = true; }
        // 进入时以当前全局选中设备为准
        _currentUdid = App.SelectedDeviceUdid;
        _ = RefreshAsync();
    }

    /// <summary>
    /// 商店视图。走 FindName 而不是字段：XAML 代码生成在本地沙箱构建里不参与编译，
    /// 新增的 x:Name 拿不到字段会让整套构建失败；运行时查找同样快（页面树只有一处）。
    /// </summary>
    private StoreView? Market => FindName("MarketView") as StoreView;

    /// <summary>由主窗口标题栏切换标签：Local / Market。</summary>
    public void SelectTab(string tag)
    {
        bool local = tag != "Market";
        LocalToolbar.Visibility = local ? Visibility.Visible : Visibility.Collapsed;
        LocalHeader.Visibility = local ? Visibility.Visible : Visibility.Collapsed;
        AppList.Visibility = local ? Visibility.Visible : Visibility.Collapsed;

        var market = Market;
        if (market != null)
            market.Visibility = local ? Visibility.Collapsed : Visibility.Visible;

        if (local)
        {
            _ = RefreshAsync(); // 切回本机应用时刷新
        }
        else if (market != null)
        {
            // 商店首次打开才拉数据；已装版本用于标「已安装 / 更新」
            market.SetInstalled(_apps);
            market.EnsureLoaded();
        }
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        if (_subscribed) { App.SelectedDeviceChanged -= OnGlobalDeviceChanged; _subscribed = false; }
        _iconCts?.Cancel();
        base.OnNavigatedFrom(e);
    }

    /// <summary>全局选中设备变化：以新设备为准重读应用列表。</summary>
    private void OnGlobalDeviceChanged()
    {
        var udid = App.SelectedDeviceUdid;
        if (udid == _currentUdid) return;
        _currentUdid = udid;
        _ = RefreshAsync();
    }

    /// <param name="force">安装流程内部的收尾刷新要绕过「安装中不刷新」的保护。</param>
    private async Task RefreshAsync(bool force = false)
    {
        // 安装过程中绝不重建列表：那会把「正在安装 xx%」的行连同状态一起冲掉，
        // 用户会以为安装被取消了。安装结束（InstallPackagesAsync）会自己调一次刷新。
        if (_installing && !force) return;

        int gen = ++_refreshGen;
        BusyRing.IsActive = true;
        BusyRing.Visibility = Visibility.Visible;
        try
        {
            _iconCts?.Cancel();
            _iconCts = new CancellationTokenSource();
            var ct = _iconCts.Token;

            lock (_iconLock) _deviceIcons.Clear();

            var devices = await Task.Run(() => _deviceService.GetDevices());
            if (gen != _refreshGen) return;   // 期间又切了设备，这次结果作废

            // 以全局选中设备为准；未选中则默认第一台。
            // ★ 先写 _currentUdid 再写全局：否则 SetSelectedDevice 触发的
            //   OnGlobalDeviceChanged 会因为「UDID 还没同步」而再发起一次刷新，把本次结果作废。
            var udid = App.SelectedDeviceUdid;
            if (string.IsNullOrEmpty(udid) || !devices.Any(d => d.Udid == udid))
                udid = devices.FirstOrDefault()?.Udid;

            _currentUdid = udid;
            if (!string.Equals(udid, App.SelectedDeviceUdid, StringComparison.OrdinalIgnoreCase))
                App.SetSelectedDevice(udid);

            if (string.IsNullOrEmpty(udid))
            {
                _apps.Clear();
                StatusText.Text = "未检测到设备";
                return;
            }

            // ★ 用局部 udid 发请求，不再读 _currentUdid：
            //   否则 await 期间用户切到另一台设备，这里会去读「新设备」的列表，
            //   再和旧设备的界面状态拼在一起 —— 两台设备数据串台的根源。
            var apps = await Task.Run(() => _appService.GetApps(udid));
            if (gen != _refreshGen) return;   // 用户已切走：旧设备的结果一律丢弃

            // 只展示用户应用，避免误卸载系统组件
            var userApps = apps
                .Where(a => string.Equals(a.AppType, "User", StringComparison.OrdinalIgnoreCase))
                .OrderBy(a => a.DisplayName, StringComparer.CurrentCultureIgnoreCase)
                .ToList();

            // 退订旧项、订阅新项：IsChecked 改变（含全选/取消/单选）后统一刷新“卸载所选”按钮状态，
            // 避免依赖 CheckBox 事件与绑定回写的时序竞态（#68）。
            foreach (var old in _apps) old.PropertyChanged -= App_PropertyChanged;
            _apps.Clear();
            foreach (var a in userApps) { a.PropertyChanged += App_PropertyChanged; _apps.Add(a); }

            // 合计占用（只统计拿到大小的应用，避免把"未知"当成 0 误导用户）
            var sized = userApps.Where(a => a.DiskUsage is > 0).ToList();
            long totalBytes = sized.Sum(a => a.DiskUsage!.Value);
            string total = totalBytes > 0
                ? L.F("Apps.F.d330f1dd", " | 合计 {0}", "", AppInfo.FormatSize(totalBytes)) +
                  (sized.Count < userApps.Count ? L.F("Apps.F.d21d9868", "（{0} 个未知）", "", userApps.Count - sized.Count) : "")
                : "";

            // 开发者模式：显示体积采集情况，判断是否取到
            string dev = "";
            if (AppSettings.Instance.DeveloperMode)
            {
                dev = sized.Count == 0
                    ? " | 体积未知"
                    : L.F("Apps.F.d3ad7154", " | 体积 {0}/{1}", "", sized.Count, userApps.Count);
            }

            // 设备名与连接方式必须和本次刷新的 udid 对应，不能再用 _currentUdid 现查
            var dev0 = devices.FirstOrDefault(d => d.Udid == udid);
            string conn = dev0?.IsWireless == true ? " | Wi-Fi" : "";
            StatusText.Text = $"共 {_apps.Count} 个用户应用{total}{dev}（{dev0?.DeviceName ?? ""}{conn}）";
            RefreshUninstallState();

            // 商店页靠这份列表标「已安装 / 更新」；切设备后也要跟着换
            Market?.SetInstalled(_apps);

            // 应用图标：**在线先铺、设备后替换**。
            // 列表此时已经画出来了，图标只是一个一个补上去，不挡列表显示。
            //
            // ★ 必须观察异常：`_ = FetchIconsAsync(...)` 是发后不管，里面抛出的
            //   未观察 Task 异常会在终结器线程重抛并直接结束进程（之前踩过一次）。
            FetchIconsAsync(userApps, udid, ct).ContinueWith(t =>
            {
                _ = t.Exception;   // 观察掉，避免终结器重抛
                App.Log("[Icon] 取图标任务异常（已忽略）: " + t.Exception?.GetBaseException().Message);
            }, TaskContinuationOptions.OnlyOnFaulted);        }
        catch (Exception ex)
        {
            if (gen == _refreshGen)
                StatusText.Text = L.F("Apps.F.d23961fe", "读取失败：{0}（是否已安装 iTunes / Apple Devices？）", "", ex.Message);
        }
        finally
        {
            // 只有最后一次刷新有权关掉忙碌指示，否则旧请求会把新请求的转圈提前关掉
            if (gen == _refreshGen)
            {
                BusyRing.IsActive = false;
                BusyRing.Visibility = Visibility.Collapsed;
            }
        }
    }

    // ---- 应用图标：在线快速铺一层，设备侧逐个替换 ----

    /// <summary>
    /// 取图标的策略（为什么是这个顺序）：
    ///
    ///   ① **在线（iTunes Lookup）先跑**：一次 HTTPS 请求就能拿到 URL，几十个应用并发几百毫秒
    ///      到几秒就能把列表铺满。用户进页面先看到的是「有图标的应用列表」，而不是一排灰方块。
    ///   ② **设备侧同时开跑、后到先赢**：设备侧（sbservices / AFC）拿到的才是真·当前安装的图标，
    ///      自签、企业签名、已下架应用只有它有图。它慢，但每取到一个就把在线图**替换**掉。
    ///   ③ **没有 Internet 时**：在线那一路在第一个请求失败后整体放弃（不再逐个等超时），
    ///      剩下完全靠设备侧慢慢补 —— 列表本身已经显示出来了，不会卡在空白页。
    /// </summary>
    private async Task FetchIconsAsync(List<AppInfo> apps, string udid, CancellationToken ct)
    {
        if (apps.Count == 0) return;

        // bundleId → AppInfo，回调时直接查表（不做 O(n²) 的线性查找）
        var byBundle = new Dictionary<string, AppInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var a in apps)
            if (!string.IsNullOrEmpty(a.BundleId)) byBundle[a.BundleId!] = a;
        if (byBundle.Count == 0) return;

        var requests = apps
            .Where(a => !string.IsNullOrEmpty(a.BundleId))
            .Select(a => new IconRequest(a.BundleId!, a.Version, a.BundlePath))
            .ToList();

        // ① 设备侧：慢，后台跑；每取到一个就替换一次
        var deviceTask = Task.Run<IReadOnlyList<string>>(() =>
        {
            try
            {
                return _appService.FetchIcons(udid, requests, (bundleId, bytes) =>
                {
                    // 先把「设备已有图」记下来，在线那一路就不能再覆盖它
                    lock (_iconLock) _deviceIcons.Add(bundleId);
                    this.DispatcherQueue.TryEnqueue(async () =>
                    {
                        // 按 bundleId 反查当前列表里的实例，**不要**用这个闭包捕获的 app。
                        // 刷新会把 _apps 整个换成新实例，闭包里的旧实例已经不在界面上，
                        // 往它身上赋 Icon 等于什么都没做 —— 表现为「下载成功但图标就是不变」。
                        var target = FindApp(bundleId);
                        if (target == null) return;
                        await SetIconFromBytesAsync(target, bytes);
                    });
                }, ct);
            }
            catch (OperationCanceledException)
            {
                return Array.Empty<string>();
            }
            catch (Exception ex)
            {
                App.Log("批量取图标异常: " + ex.Message);
                return requests.Select(r => r.BundleId).ToList();
            }
        }, ct);

        // ② 在线：快，先铺
        await FetchOnlineIconsAsync(apps, ct);

        // ③ 等设备侧收尾（只为日志与诊断；图标本身已经在回调里挂上去了）
        IReadOnlyList<string> missing;
        try { missing = await deviceTask; }
        catch (OperationCanceledException) { return; }
        catch (Exception ex) { App.Log("设备侧图标任务异常（忽略）: " + ex.Message); return; }

        int replaced;
        lock (_iconLock) replaced = _deviceIcons.Count;
        DiagTracer.Trace("Icon", $"设备侧图标完成：{requests.Count - missing.Count}/{requests.Count}" +
                                 (replaced > 0 ? "（已替换在线图）" : ""));
    }

    /// <summary>
    /// 用 iTunes Lookup 快速填一层图标。设备侧随后会用真图标覆盖。
    /// 断网时：任意一个请求出现网络级失败（不是「查不到」），就置位 offline，
    /// 其余任务立刻返回，不再逐个等 6 秒超时。
    /// </summary>
    private async Task FetchOnlineIconsAsync(List<AppInfo> apps, CancellationToken ct)
    {
        if (!OnlineGate.Allowed)
        {
            App.Log("[Icon] 封禁态：跳过在线图标，直接等设备侧");
            return;
        }

        int offline = 0, found = 0, failed = 0;
        string? firstError = null;
        var sw = Stopwatch.StartNew();
        using var gate = new SemaphoreSlim(6);
        var tasks = new List<Task>(apps.Count);

        foreach (var app in apps)
        {
            if (string.IsNullOrEmpty(app.BundleId)) continue;

            tasks.Add(Task.Run(async () =>
            {
                if (Volatile.Read(ref offline) != 0) return;
                try
                {
                    await gate.WaitAsync(ct);
                    try
                    {
                        if (Volatile.Read(ref offline) != 0 || ct.IsCancellationRequested) return;

                        var url = await LookupIconUrlAsync(app.BundleId, ct,
                            () => Interlocked.Exchange(ref offline, 1));
                        if (string.IsNullOrEmpty(url))
                        {
                            Interlocked.Increment(ref failed);
                            Interlocked.CompareExchange(ref firstError, L.F("Apps.F.bcdc32dd", "{0}: Lookup 无结果", "", app.BundleId), null);
                            return;
                        }

                        // ★ 自己下字节，不用 BitmapImage(new Uri(...))。
                        //   BitmapImage 那个构造是**延迟加载**：下载失败既不起异常也没有回调，
                        //   图标就一直停在占位图上，日志里一个字都没有 —— 之前「在线图标跑了
                        //   329 ms 但一个都没出来」正是这样。走自己的 HttpClient，
                        //   成功失败都能计数，也能顺手把 100×100 换成 512×512。
                        byte[]? bytes = null;
                        try
                        {
                            using var resp = await _http.GetAsync(BigIconUrl(url!), ct);
                            if (resp.IsSuccessStatusCode)
                                bytes = await resp.Content.ReadAsByteArrayAsync(ct);
                            else
                                Interlocked.CompareExchange(ref firstError,
                                    $"{app.BundleId}: 图片 HTTP {(int)resp.StatusCode}", null);
                        }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                        catch (Exception ex)
                        {
                            // 单张失败不升级成「断网」，还有别的应用要试；但要留痕
                            Interlocked.CompareExchange(ref firstError,
                                $"{app.BundleId}: {ex.GetType().Name} {ex.Message}", null);
                        }

                        if (bytes == null || bytes.Length == 0) { Interlocked.Increment(ref failed); return; }
                        Interlocked.Increment(ref found);

                        // BitmapImage 有线程亲和性，必须在 UI 线程创建
                        bool queued = this.DispatcherQueue.TryEnqueue(async () =>
                        {
                            // 同上：按 bundleId 找当前实例，别用闭包里的 app
                            var target = FindApp(app.BundleId);
                            if (target == null) return;

                            // 设备侧已经给了真图：绝不拿在线图覆盖它（哪怕在线图先到、设备图后到）
                            lock (_iconLock)
                            {
                                if (_deviceIcons.Contains(app.BundleId!)) return;
                            }
                            try { await SetIconFromBytesAsync(target, bytes); }
                            catch (Exception ex) { App.Log($"在线图标创建失败（{app.BundleId}）: {ex.Message}"); }
                        });
                        if (!queued)
                        {
                            Interlocked.Increment(ref failed);
                            Interlocked.CompareExchange(ref firstError,
                                $"{app.BundleId}: UI 队列拒绝投递（页面已离开）", null);
                        }
                    }
                    finally
                    {
                        gate.Release();
                    }
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    Interlocked.CompareExchange(ref firstError,
                        $"{app.BundleId}: {ex.GetType().Name} {ex.Message}", null);
                }
            }, ct));
        }

        try { await Task.WhenAll(tasks); }
        catch (OperationCanceledException) { }
        catch { }

        // 走 App.Log（落盘）而不是 DiagTracer：DiagTracer 只在开发者页可见，
        // 线上排查「图标为什么不出来」时什么都看不到。
        App.Log($"[Icon] 在线图标结束：{tasks.Count} 个应用，取到 {found} 张，失败 {failed} 张，" +
                $"{sw.ElapsedMilliseconds} ms" +
                (Volatile.Read(ref offline) != 0 ? "（网络不可用，已提前放弃）" : "") +
                (firstError != null ? L.F("Apps.F.97b977dd", "；首个失败：{0}", "", firstError) : ""));
    }

    /// <summary>
    /// 按 bundleId 在当前列表里找实例。
    ///
    /// 图标回调必须走这里，而不是闭包里捕获的那个 <see cref="AppInfo"/>：
    /// 每次 Refresh 都会 <c>_apps.Clear()</c> 后重新 Add 新实例，旧实例被赋 Icon
    /// 不会反映到界面上（表现就是「下载到了、日志也打了、图标就是不变」）。
    /// 必须在 UI 线程调用。
    /// </summary>
    private AppInfo? FindApp(string? bundleId)
    {
        if (string.IsNullOrEmpty(bundleId)) return null;
        foreach (var a in _apps)
            if (string.Equals(a.BundleId, bundleId, StringComparison.OrdinalIgnoreCase))
                return a;
        return null;
    }

    /// <summary>把设备侧取到的 PNG 字节解码成 BitmapImage（必须在 UI 线程调用）。</summary>
    private async Task SetIconFromBytesAsync(AppInfo app, byte[] data)
    {
        if (data.Length == 0) return;
        try
        {
            var bmp = new BitmapImage();
            // 关键：绝不能用 SetSource + using 释放流。
            // SetSource 只是登记图像源，真正解码发生在之后；流一旦关闭，
            // 解码就得到一张空图 —— 而 Icon 对象并不是 null，于是
            // IconVisibility=Visible、占位图标被隐藏，界面上就是一块纯空白。
            // 必须 await SetSourceAsync，解码完成后才让 using 走到 Dispose。
            using var stream = new InMemoryRandomAccessStream();
            var writer = stream.AsStream();
            await writer.WriteAsync(data, 0, data.Length);
            await writer.FlushAsync();
            stream.Seek(0);
            await bmp.SetSourceAsync(stream);
            SetAppIcon(app, bmp);

            // 成功也留痕（前 3 个）：能区分「下到了但没赋值」和「赋值了但界面不刷新」
            int n = Interlocked.Increment(ref _iconAppliedCount);
            if (n <= 3)
                App.Log($"[Icon] 已赋值 {app.BundleId}（{data.Length} 字节，第 {n} 张，" +
                        $"PixelWidth={bmp.PixelWidth}，Icon 为空={app.Icon == null}）");
        }
        catch (Exception ex)
        {
            // 解码失败保持 Icon=null，让占位图标显示出来
            App.Log($"设备图标解码失败（{app.BundleId}，{data.Length} 字节）: {ex.Message}");
        }
    }

    /// <summary>
    /// 给应用设置图标，并在**渲染真的失败**时把 Icon 清回 null。
    ///
    /// 为什么需要这一步：占位图标的显示条件是 `Icon == null`（<see cref="AppInfo.FallbackVisibility"/>）。
    /// 只要 Icon 被赋成一个对象，即使它内部解码失败、什么都画不出来，占位图标也会被隐藏 ——
    /// 界面上就是一块纯空白，比显示占位图标更让人困惑（不知道是没取到还是加载失败）。
    /// 所以统一在这里挂 ImageFailed：失败就把 Icon 清空，占位图标自然回来。
    /// </summary>
    private static void SetAppIcon(AppInfo app, BitmapImage bmp)
    {
        bmp.ImageFailed += (_, e) =>
        {
            // 只有当当前显示的仍是这张失败图时才清空，避免把后来换上的新图标误清掉
            if (ReferenceEquals(app.Icon, bmp)) app.Icon = null;
            App.Log($"图标渲染失败（{app.BundleId}），回退占位图标：{e.ErrorMessage}");
        };
        app.Icon = bmp;
    }

    /// <summary>
    /// 通过 iTunes Lookup API（bundleId → artwork）取应用图标地址。
    /// 依次尝试 cn / us / 默认 三个地区门店（部分应用仅在特定地区上架），
    /// 同一结果中取最大可用尺寸（512 &gt; 100 &gt; 60）。
    ///
    /// onNetworkFail：出现**网络级**失败（超时 / DNS / 连接被拒）时回调一次，
    /// 调用方据此判定「当前没有 Internet」，把剩下几十个请求直接放弃。
    /// 「门店里查不到这个应用」不算网络失败。
    /// </summary>
    /// <summary>
    /// 把 App Store 的缩略图地址换成 512 像素版本。
    /// artworkUrl100 里最后一段是 <c>.../100x100bb.png</c>（也有 60x60bb、512x512bb 的写法），
    /// 换成 512x512bb 就能拿到同一张图的高清版，等比放大也不糊。
    /// </summary>
    private static string BigIconUrl(string url)
    {
        if (string.IsNullOrEmpty(url)) return url;
        return System.Text.RegularExpressions.Regex.Replace(
            url, @"/\d+x\d+bb", "/512x512bb", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    }

    private async Task<string?> LookupIconUrlAsync(string? bundleId, CancellationToken ct, Action? onNetworkFail = null)
    {
        // 封禁态：不走 iTunes Lookup（仍可从设备侧 AFC 读取图标）
        if (!OnlineGate.Allowed) return null;
        if (string.IsNullOrEmpty(bundleId)) return null;

        var esc = Uri.EscapeDataString(bundleId);
        var queries = new[]
        {
            $"https://itunes.apple.com/lookup?bundleId={esc}&country=cn",
            $"https://itunes.apple.com/lookup?bundleId={esc}&country=us",
            $"https://itunes.apple.com/lookup?bundleId={esc}"
        };

        foreach (var url in queries)
        {
            try
            {
                using var resp = await _http.GetAsync(url, ct);
                if (!resp.IsSuccessStatusCode) continue;   // 限流 / 临时错误：换下一个门店

                string json = await resp.Content.ReadAsStringAsync(ct);
                using var doc = JsonDocument.Parse(json);
                if (!doc.RootElement.TryGetProperty("results", out var results) || results.GetArrayLength() == 0)
                    continue; // 该门店无结果，尝试下一个地区

                var first = results[0];
                foreach (var key in new[] { "artworkUrl512", "artworkUrl100", "artworkUrl60" })
                    if (first.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String)
                        return v.GetString();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // 连不上（断网 / 被墙 / 超时）：不再对剩下的应用重复等超时
                onNetworkFail?.Invoke();
                return null;
            }
        }
        return null;
    }

    // ---- 安装 IPA ----

    /// <summary>
    /// 从窗口级拖放（或提权时的 WM_DROPFILES 桥接）把 IPA 丢进来：
    /// 打开安装浮层 → 预先把这些包解析进列表 → 等用户点「安装」。
    /// </summary>
    public async Task InstallFromPathsAsync(IReadOnlyList<string> paths)
    {
        if (paths == null || paths.Count == 0) return;

        if (_installing)
        {
            StatusText.Text = "正在安装上一个应用，请稍候…";
            return;
        }
        if (string.IsNullOrEmpty(_currentUdid))
        {
            StatusText.Text = "请先连接设备并信任此电脑";
            return;
        }

        try
        {
            // 先把浮层挂出来（ShowAsync 内部会清空上一次的列表），再把文件塞进去解析
            var showTask = InstallPanel.ShowAsync();
            await InstallPanel.AddPathsAsync(paths);

            var packages = (await showTask).ToList();
            if (packages.Count == 0) return;   // 取消 / 关闭
            await InstallPackagesAsync(packages, _currentUdid!);
        }
        catch (Exception ex)
        {
            App.Log("拖入 IPA 后打开安装浮层失败: " + ex);
            InstallPanel.Hide();
            StatusText.Text = "打开安装窗口失败：" + ex.Message;
        }
    }

    private async void Install_Click(object sender, RoutedEventArgs e)
    {
        if (_installing)
        {
            StatusText.Text = "正在安装上一个应用，请稍候…";
            return;
        }
        if (string.IsNullOrEmpty(_currentUdid))
        {
            StatusText.Text = "请先连接设备并信任此电脑";
            return;
        }

        List<IpaPackage> packages;
        try
        {
            var picked = await InstallPanel.ShowAsync();
            packages = picked.ToList();
        }
        catch (Exception ex)
        {
            App.Log("显示安装浮层失败: " + ex);
            InstallPanel.Hide();
            StatusText.Text = "打开安装窗口失败：" + ex.Message;
            return;
        }

        if (packages.Count == 0) return;   // 取消 / 关闭

        await InstallPackagesAsync(packages, _currentUdid!);
    }

    /// <summary>
    /// 逐个安装（instproxy 的安装命令本身是串行的，并发发同一个客户端会互相踩状态）。
    /// 每装一个就在列表最上方插一行，右侧显示「正在安装 xx%」；
    /// 失败改成具体原因，成功后刷新整表把版本号和占用空间补回来。
    /// </summary>
    private async Task InstallPackagesAsync(List<IpaPackage> packages, string udid)
    {
        _installing = true;
        InstallBtn.IsEnabled = false;

        var failedRows = new List<AppInfo>();
        int succeeded = 0;

        // 兼容性判定要用设备的 iOS 版本 / 设备类型；读失败就只做与设备无关的判定
        DeviceDetails? device = null;
        try { device = await Task.Run(() => _deviceService.GetDeviceDetails(udid)); }
        catch (Exception ex) { App.Log("安装前读取设备信息失败（忽略）: " + ex.Message); }

        try
        {
            for (int i = 0; i < packages.Count; i++)
            {
                var pkg = packages[i];
                var row = new AppInfo
                {
                    BundleId = pkg.BundleId,
                    DisplayName = string.IsNullOrWhiteSpace(pkg.Name) ? pkg.FileName : pkg.Name,
                    AppType = "User",
                };
                row.PropertyChanged += App_PropertyChanged;
                _apps.Insert(0, row);
                row.SetStatus("正在安装 0%", AppStatusKind.Progress);
                StatusText.Text = L.F("Apps.F.9c7686a8", "正在安装 {0}（{1}/{2}）…", "", row.DisplayName, i + 1, packages.Count);

                // ① 本地静态判定：没签名 / 32 位 / 最低系统版本 / 设备类型不符
                var reason = IpaAnalyzer.CheckCompatibility(pkg, device);
                if (reason != null)
                {
                    row.SetStatus(reason, AppStatusKind.Error);
                    failedRows.Add(row);
                    continue;
                }

                // ② 真正安装（后台线程，进度回调从原生线程回来，必须切 UI 线程）
                var dispatcher = this.DispatcherQueue;
                var onProgress = new Action<int, string?>((percent, _) =>
                    dispatcher.TryEnqueue(() => row.SetStatus(L.F("Apps.F.6e0f8e00", "正在安装 {0}%", "", percent), AppStatusKind.Progress)));

                try
                {
                    await Task.Run(() => IpaInstaller.Install(udid, pkg, onProgress));
                    row.SetStatus("安装成功", AppStatusKind.Success);
                    succeeded++;
                }
                catch (IpaInstallException ex)
                {
                    row.SetStatus(ex.Message, AppStatusKind.Error);
                    failedRows.Add(row);
                }
                catch (Exception ex)
                {
                    row.SetStatus("安装失败：" + ex.Message, AppStatusKind.Error);
                    failedRows.Add(row);
                    App.Log($"安装 {pkg.FileName} 失败: " + ex);
                }
            }
        }
        finally
        {
            // 装成功的应用需要重新 browse 才有真实版本号与占用空间。
            // 这里仍在「安装中」状态，强制刷新是为了不让上面那道保护把自己挡掉。
            if (succeeded > 0)
            {
                try { await RefreshAsync(force: true); }
                catch (Exception ex) { App.Log("安装后刷新应用列表失败（忽略）: " + ex.Message); }
            }

            // 刷新会重建列表，把失败的行补回最上面 —— 用户需要看到失败原因。
            // 没有刷新时这些行还在列表里，不能重复插入。
            foreach (var row in failedRows)
            {
                if (_apps.Contains(row)) continue;
                row.PropertyChanged -= App_PropertyChanged;
                row.PropertyChanged += App_PropertyChanged;
                _apps.Insert(0, row);
            }
            RefreshUninstallState();

            _installing = false;
            InstallBtn.IsEnabled = true;
        }

        StatusText.Text = failedRows.Count == 0
            ? L.F("Apps.F.2251e420", "已安装 {0} 个应用", "", succeeded)
            : L.F("Apps.F.1d14901a", "安装完成：成功 {0} 个，失败 {1} 个（原因见列表）", "", succeeded, failedRows.Count);
    }

    // ---- 多选 / 卸载 ----

    /// <summary>根据当前是否有应用被勾选，刷新“卸载所选”按钮可用性。</summary>
    private void RefreshUninstallState() => UninstallBtn.IsEnabled = _apps.Any(a => a.IsChecked);

    /// <summary>
    /// 每个 AppInfo 的 IsChecked 改变（单选 / 全选 / 取消都会触发）后统一刷新按钮状态。
    /// 监听源属性（而非 CheckBox 的 Checked/Unchecked 事件）可确保读到“已写回”的最新值，
    /// 彻底规避事件与 x:Bind TwoWay 回写之间的时序竞态（#68）。
    /// </summary>
    private void App_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AppInfo.IsChecked))
            RefreshUninstallState();
    }

    private void SelectAll_Click(object sender, RoutedEventArgs e)
    {
        foreach (var a in _apps) a.IsChecked = true;
        RefreshUninstallState();
    }

    private void SelectNone_Click(object sender, RoutedEventArgs e)
    {
        foreach (var a in _apps) a.IsChecked = false;
        RefreshUninstallState();
    }

    private async void Uninstall_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_currentUdid)) return;
        var targets = _apps.Where(a => a.IsChecked && !string.IsNullOrEmpty(a.BundleId)).ToList();
        if (targets.Count == 0) return;

        // 多个应用时先确认，防误删
        if (targets.Count > 1)
        {
            var confirm = new AppDialogContent
            {
                RequestedTheme = global::iMag.Helpers.ThemeHelper.DialogTheme(),
                Title = L.T("Apps.Title.47da1b43", "确认卸载"),
                Content = L.F("Apps.F.f9a9af33", "即将卸载选中的 {0} 个应用，且无法撤销。是否继续？", "", targets.Count),
                PrimaryButtonText = L.T("Apps.PrimaryButtonText.002b45e5", "卸载"),
                CloseButtonText = L.T("ActivationDialog.CloseButtonText.002b540a", "取消"),
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = this.XamlRoot
            };
            if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;
        }

        UninstallBtn.IsEnabled = false;
        int failed = 0;
        foreach (var app in targets)
        {
            try
            {
                StatusText.Text = L.F("Apps.F.d2419b74", "正在卸载 {0} ...", "", app.DisplayName);
                await Task.Run(() => _appService.Uninstall(_currentUdid!, app.BundleId!));
                _apps.Remove(app);
            }
            catch
            {
                failed++;
            }
        }
        StatusText.Text = failed == 0 ? L.F("Apps.F.c811e645", "已卸载 {0} 个应用", "", targets.Count) : L.F("Apps.F.44b578fb", "完成，{0} 个应用卸载失败", "", failed);
        UninstallBtn.IsEnabled = _apps.Any(a => a.IsChecked);
    }

    private void Refresh_Click(object sender, RoutedEventArgs e)
    {
        if (_installing)
        {
            StatusText.Text = "正在安装应用，完成后再刷新";
            return;
        }
        _ = RefreshAsync();
    }

    // ---- 右键菜单：复制 Bundle ID ----

    private void AppList_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        var app = EntryFrom(e.OriginalSource);
        if (app == null) return;
        if (!ReferenceEquals(AppList.SelectedItem, app)) AppList.SelectedItem = app;

        var flyout = new MenuFlyout();

        var copy = new MenuFlyoutItem { Text = L.T("Apps.Text.717e720a", "复制 Bundle ID") };
        copy.Click += (_, _) =>
        {
            try
            {
                var dp = new Windows.ApplicationModel.DataTransfer.DataPackage();
                dp.SetText(app.BundleId ?? "");
                Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(dp);
                StatusText.Text = "已复制 Bundle ID：" + app.BundleId;
            }
            catch { /* 剪贴板失败忽略 */ }
        };
        flyout.Items.Add(copy);

        flyout.ShowAt(AppList, new FlyoutShowOptions { Position = e.GetPosition(AppList) });
    }

    private static AppInfo? EntryFrom(object? source)
    {
        var el = source as DependencyObject;
        while (el != null && el is not ListViewItem)
            el = VisualTreeHelper.GetParent(el);
        return (el as ListViewItem)?.Content as AppInfo;
    }
}
