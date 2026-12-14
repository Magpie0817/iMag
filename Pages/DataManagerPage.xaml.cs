using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Navigation;
using Windows.ApplicationModel.DataTransfer;
using Windows.Media.Core;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.Storage.Streams;
using iMag.Services;

namespace iMag.Pages;

/// <summary>
/// 数据管理：照片 / 视频两个页签。
///
/// 全部是**远程挂载式浏览**：目录用 AFC 直接列，缩略图按需读 + 本机缓存，
/// 原图始终留在设备上，只有预览视频 / 导出 / 拖出时才真正拷贝。
/// 动态照片（同名 .HEIC + .MOV）按一张照片显示，那个 .MOV 不进视频列表。
///
/// 本页还负责两件「像资源管理器」的事：
/// ① 把网格里的条目拖到桌面 / 文件夹 = 导出（多选一起拖）；
/// ② 把本机文件拖进来 = 上传到当前相册（提权运行时走 WM_DROPFILES 桥接）。
/// </summary>
public sealed partial class DataManagerPage : Page
{
    private readonly ObservableCollection<PhotoAlbum> _albums = new();
    private readonly ObservableCollection<PhotoTile> _tiles = new();
    private readonly SemaphoreSlim _thumbGate = new(1, 1);

    private List<DevicePhoto> _items = new();
    private string? _udid;
    private string _albumKey = PhotoLibrary.CameraKey;
    private string _tab = "Photos";
    private int _shown;
    private string _lastGroup = "";   // 时间轴当前分组（yyyy-MM）：跨分页保持，避免每页重复插标题
    private bool _loadingAlbums;
    private CancellationTokenSource? _cts;
    private CancellationTokenSource? _previewCts;
    private int _previewGen;   // 预览浮层显示代际：淡出收尾时判断"是不是又被打开了"
    private int _loadGen;      // 相册内容加载代际：后发起的请求作废先发起的结果
    private DevicePhoto? _previewPhoto;   // 当前预览项：动态照片要靠它拿到视频分量

    private List<DevicePhoto> _dragPhotos = new();

    // ---- 文件 / 媒体目录页签（整机目录与 AFC 媒体区，共用同一套列表）----
    private readonly ObservableCollection<DeviceFileEntry> _fileEntries = new();
    private Grid? _fileView;
    private ListView? _fileList;
    private TextBox? _filePathBox;
    private TextBlock? _fileStatus;
    private TextBlock? _fileEmpty;
    private TextBlock? _fileSelectionText;
    private string _filePath = "/";
    private bool _fileRoot = true;

    /// <summary>列目录是否要求根域：文件页 true，媒体目录页 false（未越狱设备也能用）。</summary>
    private bool _fileRequireRoot = true;
    private bool _loadingFiles;

    // ---- 长按播放（网格内浮层）----
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _holdTimer;
    private PhotoTile? _holdTile;
    private CancellationTokenSource? _holdCts;
    private bool _holdShown;

    // ---- 预览层里长按播放 ----
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _previewHoldTimer;
    private bool _previewLivePlaying;

    private const int PageSize = 96;
    private const int ThumbBatch = 6;
    private const int MaxPreviewBytes = 64 * 1024 * 1024;

    private static readonly string DragRoot = Path.Combine(Path.GetTempPath(), "iMag-drag");

    public DataManagerPage()
    {
        this.InitializeComponent();
        AlbumList.ItemsSource = _albums;
        PhotoGrid.ItemsSource = _tiles;
        BindFileControls();
        HookPhotoGridGestures();
        try { LiveHoldPlayer.MediaPlayer.MediaEnded += HoldMedia_Ended; } catch { }
        Helpers.PageLayout.FitToWindow(this);
    }

    /// <summary>
    /// 文件页签的控件统一用 FindName 取：XAML 的代码生成不参与沙箱编译，
    /// 直接引用新加的 x:Name 字段会在校验时 CS0103。
    /// </summary>
    private void BindFileControls()
    {
        _fileView = FindName("FileView") as Grid;
        _fileList = FindName("FileList") as ListView;
        _filePathBox = FindName("FilePathBox") as TextBox;
        _fileStatus = FindName("FileStatus") as TextBlock;
        _fileEmpty = FindName("FileEmpty") as TextBlock;
        _fileSelectionText = FindName("FileSelectionText") as TextBlock;
        if (_fileList != null) _fileList.ItemsSource = _fileEntries;
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        _udid = App.SelectedDeviceUdid;

        // 照片 / 视频要读 DCIM，未越狱设备虽然也能读，但产品上只对越狱与开发者模式开放；
        // 文件页要根域，没越狱的设备只留「媒体目录」，别先白读一遍相册再切页签。
        bool photos = PhotosAvailable();
        if (!photos && _tab is "Photos" or "Videos") _tab = "MediaDir";
        if (!JailbrokenNow() && _tab == "Files") _tab = photos ? "Photos" : "MediaDir";
        SelectTab(_tab);

        // 提权运行时 XAML 拖放收不到（UIPI），由窗口桥接把 WM_DROPFILES 转过来；
        // 进入本页时接管，离开时释放，避免占着别人的拖放。
        Helpers.WindowDragDropBridge.SetPageHandler(this, HandleDroppedPaths);

        DiagTracer.Trace("照片", $"进入数据管理：页签 {TabName(_tab)}，设备 {DescribeUdid(_udid)}");
        base.OnNavigatedTo(e);
    }
    /// <summary>日志里只露 UDID 头尾，够区分设备又不至于把完整串刷满屏幕。</summary>
    private static string DescribeUdid(string? udid)
        => string.IsNullOrEmpty(udid) ? "（未连接）"
         : udid!.Length > 12 ? udid[..8] + "…" + udid[^4..] : udid;

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        Helpers.WindowDragDropBridge.SetPageHandler(this, null);
        EndLiveHold();
        _cts?.Cancel();
        _previewCts?.Cancel();
        StopPreview();
        base.OnNavigatedFrom(e);
    }

    /// <summary>
    /// 过程提示：只显示「正在读取 / 出错」，平时完全隐藏。
    /// 以前这条是页面底部常驻的一行状态文字，页面上永远挂着「共 N 项 · 原图留在设备上…」，
    /// 信息密度太低又占地方，已按需求去掉。
    /// </summary>
    /// <summary>当前设备是不是已越狱（结论来自设备信息页的探测，进程内缓存）。</summary>
    private static bool JailbrokenNow()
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

    /// <summary>当前设备能不能用照片 / 视频页签（越狱设备或开发者模式）。</summary>
    private static bool PhotosAvailable()
    {
        try { return AppSettings.Instance.DeveloperMode || JailbrokenNow(); }
        catch { return false; }
    }

    private void SetStatus(string? text)
    {
        StatusText.Text = text ?? "";
        StatusText.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
    }

    // ---------------------------------------------------------------- 页签

    /// <summary>
    /// 由标题栏页签调用：Photos（照片）/ Videos（视频）/ Files（整机目录）/ MediaDir（媒体目录）。
    /// 照片页带相册树，只列图片；视频页收起相册树、平铺 DCIM 里的全部视频；
    /// 文件页与媒体目录页共用同一套文件列表，区别只在需要的权限：
    /// 文件页要根域（越狱 + afc2），媒体目录页只要 AFC 媒体域（未越狱也能用）。
    /// </summary>
    public void SelectTab(string tab)
    {
        bool videos = string.Equals(tab, "Videos", StringComparison.OrdinalIgnoreCase);
        bool files = string.Equals(tab, "Files", StringComparison.OrdinalIgnoreCase);
        bool mediaDir = string.Equals(tab, "MediaDir", StringComparison.OrdinalIgnoreCase);
        bool wasVideos = _tab == "Videos";
        bool wasFiles = _tab == "Files";
        bool wasMediaDir = _tab == "MediaDir";
        _tab = mediaDir ? "MediaDir" : files ? "Files" : videos ? "Videos" : "Photos";

        DropHint.Visibility = Visibility.Collapsed;
        if (videos || files || mediaDir) StopPreview();
        ApplyMode();

        if (mediaDir)
        {
            // 媒体目录：每次都从 /var/mobile/Media 起步，只走媒体域。
            // 重复调用（OnNavigatedTo + 主窗口恢复页签）不再重读，否则会白等一次 AFC。
            _fileRequireRoot = false;
            bool switched = !wasMediaDir;
            if (switched || !_filePath.StartsWith(DeviceFileSystem.MediaRoot, StringComparison.Ordinal))
                _filePath = DeviceFileSystem.MediaRoot;
            if (switched || _fileEntries.Count == 0) _ = LoadFilesAsync(_filePath);
            return;
        }

        if (files)
        {
            _fileRequireRoot = true;
            bool switched = !wasFiles;
            if (switched) _filePath = "/";
            if (switched || _fileEntries.Count == 0) _ = LoadFilesAsync(_filePath);
            return;
        }

        if (videos)
        {
            // 进入本页时 OnNavigatedTo 和主窗口恢复页签会各调一次 SelectTab。
            // 第二次要是无条件重读，会把第一次刚铺好的网格 clear 掉重来
            // （读一遍 AFC 要几百毫秒，中间就是「视频先出现又消失」）。
            if (wasVideos && _albumKey == PhotoLibrary.VideoKey && _tiles.Count > 0) return;
            _ = LoadAlbumAsync(PhotoLibrary.VideoKey);
            return;
        }

        // 从视频页回到照片页要重挑相册；首次进页面时相册表还是空的，也走这里
        if (_albums.Count == 0 || _albumKey == PhotoLibrary.VideoKey) _ = ReloadAsync();
    }

    /// <summary>照片页 / 视频页 / 文件页（含媒体目录）的版式差异。</summary>
    private void ApplyMode()
    {
        bool videos = _tab == "Videos";
        bool files = _tab is "Files" or "MediaDir";

        PhotoView.Visibility = files ? Visibility.Collapsed : Visibility.Visible;
        if (_fileView != null) _fileView.Visibility = files ? Visibility.Visible : Visibility.Collapsed;

        AlbumPanel.Visibility = videos || files ? Visibility.Collapsed : Visibility.Visible;
        AlbumColumn.Width = videos || files ? new GridLength(0) : new GridLength(216);
        ImportButton.Content = videos ? "导入视频" : "导入照片";
        PhotoView.ColumnSpacing = videos ? 0 : 12;
    }

    private static string TabName(string tab) => tab switch
    {
        "Videos" => "视频",
        "Files" => "文件",
        "MediaDir" => "媒体目录",
        _ => "照片",
    };


    // ---------------------------------------------------------------- 相册

    private async Task ReloadAsync()
    {
        if (_loadingAlbums) return;
        string? udid = _udid;
        if (string.IsNullOrEmpty(udid))
        {
            SetStatus(L.T("DataManager.M:SetStatus.9811ea81", "未连接设备：请先连接并信任设备"));
            return;
        }

        _loadingAlbums = true;
        _cts?.Cancel();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        try
        {
            // 先看一眼设备是不是锁着：iOS 16 之后锁屏时 DCIM 目录还能列，
            // 但真正 open/read 会被拒 —— 不先问一句，用户看到的就是「一排读不出的图」。
            SetStatus(L.T("DataManager.M:SetStatus.783afd04", "正在检查设备状态…"));
            TrustResult probe;
            try { probe = await Task.Run(() => DeviceTrust.Probe(udid), ct); }
            catch (Exception ex) { probe = TrustResult.Unknown("探测异常: " + ex.Message); }
            if (ct.IsCancellationRequested) return;

            if (probe.State == DeviceTrustState.DeviceLocked)
            {
                App.Log("照片：设备已锁定，等待解锁");
                DiagTracer.Trace("照片", $"相册读取被拒：设备已锁定（{probe.Detail}），等解锁后自动重试");
                SetStatus(L.T("DataManager.M:SetStatus.f8d6b4a3", "设备已锁定：请在 iPhone 上解锁，解锁后会自动读取"));
                if (!_waitingUnlock)
                {
                    _waitingUnlock = true;
                    _ = WaitUnlockAndReloadAsync(udid);
                }
                return;
            }

            SetStatus(L.T("DataManager.M:SetStatus.3e18e7ab", "正在读取设备上的相册…"));
            var albums = await Task.Run(() => PhotoLibrary.ListAlbums(udid), ct);
            if (ct.IsCancellationRequested) return;

            _albums.Clear();
            foreach (var a in albums) _albums.Add(a);

            DiagTracer.Trace("照片",
                $"相册加载完成：{albums.Count} 项（" +
                string.Join("，", albums.Take(4).Select(a => $"{a.Name} {a.Count}")) +
                (albums.Count > 4 ? "…" : "") + "）");

            if (_albums.Count == 0)
            {
                DiagTracer.Trace("照片", "相册列表为空：DCIM 下没有可识别的目录");
                SetStatus(L.T("DataManager.M:SetStatus.d8e76cf3", "设备上没有可读取的照片"));
                return;
            }

            // 视频页不看相册树：这时把 SelectedItem 指回照片相册，
            // 会连锁触发 LoadAlbumAsync 把刚铺好的视频网格顶掉（表现为「闪一下变空」）。
            if (_tab == "Videos")
            {
                DiagTracer.Trace("照片", $"相册列表已更新（{_albums.Count} 项），当前在视频页，不切换选中项");
                return;
            }

            var target = _albums.FirstOrDefault(a => a.Key == _albumKey) ?? _albums[0];
            // 选中的相册变了会触发 SelectionChanged 去加载内容；
            // 集合刚被 Clear 过，SelectedItem 一定是 null，这里赋值必然触发事件。
            AlbumList.SelectedItem = target;
        }
        catch (Exception ex)
        {
            SetStatus("读取相册失败：" + ex.Message);
        }
        finally { _loadingAlbums = false; }
    }

    private async void AlbumList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (AlbumList.SelectedItem is PhotoAlbum album)
            await LoadAlbumAsync(album.Key);
    }

    private async Task LoadAlbumAsync(string key)
    {
        string? udid = _udid;
        if (string.IsNullOrEmpty(udid)) return;

        _albumKey = key;
        _failureReported = false;
        int gen = ++_loadGen;
        _cts?.Cancel();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        SetStatus(L.T("DataManager.M:SetStatus.c6e71f9a", "正在读取相册内容…"));
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            // 补属性时会在后台线程持续回报进度；结果出来以后必须让它闭嘴，
            // 否则排在队列里的「正在读取拍摄时间」会盖掉随后的结果提示。
            bool scanFinished = false;
            var (items, truncated, scan) = await Task.Run(() =>
            {
                var list = PhotoLibrary.ListItems(udid, key, out bool cut);

                // 列目录只回名字（快），体积 / 拍摄时间要逐文件问设备。放在这里补齐：
                // 网格是按年月分组的，时间缺一个分组就是错的，所以必须展示前补齐。
                var detail = PhotoLibrary.FillDetails(udid, list, ct, (done, total) =>
                {
                    if (scanFinished) return;
                    if (done < total && done % 200 != 0) return;
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        if (!scanFinished && gen == _loadGen)
                            SetStatus(L.F("DataManager.F.d964c6b2", "正在读取拍摄时间（{0}/{1}）…", "", done, total));
                    });
                });
                return (list, cut, detail);
            }, ct);
            scanFinished = true;
            // 读 AFC 期间可能又切了页签：那时结果已经不是用户要看的了，
            // 直接丢掉，别把 _tiles 清成另一个相册的内容。
            if (gen != _loadGen) return;
            if (ct.IsCancellationRequested) return;

            _items = items
                .OrderByDescending(p => p.Modified ?? DateTime.MinValue)
                .ThenByDescending(p => p.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
            _tiles.Clear();
            _shown = 0;
            _lastGroup = "";
            PhotoGrid.SelectedItems.Clear();
            UpdateSelectionText();

            DiagTracer.Trace("照片",
                $"相册 {key}：{items.Count} 项（截断={truncated}），{sw.ElapsedMilliseconds} ms，" +
                $"首项 {items.FirstOrDefault()?.Name ?? "无"}");

            LoadMore();
            SetStatus(truncated
                ? L.F("DataManager.F.cdbbe911", "相册太大，仅列出前 {0} 项", "", PhotoLibrary.MaxItems)
                : scan.WithTime == 0 && items.Count > 0
                    ? "没有读到拍摄时间，列表按文件名排列"
                    : scan.Partial
                        ? L.F("DataManager.F.fbc436c7", "{0} 项中 {1} 项有拍摄时间，其余按文件名排列", "", items.Count, scan.WithTime)
                        : "");
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested) SetStatus("读取相册失败：" + ex.Message);
        }
    }

    private void LoadMore()
    {
        if (_shown >= _items.Count) { LoadMoreButton.Visibility = Visibility.Collapsed; return; }

        int end = Math.Min(_shown + PageSize, _items.Count);
        var added = new List<PhotoTile>(end - _shown);
        for (int i = _shown; i < end; i++)
        {
            var photo = _items[i];

            // 时间轴：每换一个月插一块标题砖（网格无法跨列，标题占一格）
            string group = GroupKey(photo.Modified);
            if (!string.Equals(group, _lastGroup, StringComparison.Ordinal))
            {
                _lastGroup = group;
                _tiles.Add(new PhotoTile { IsHeader = true, HeaderText = GroupTitle(photo.Modified) });
            }

            var tile = new PhotoTile { Photo = photo };
            _tiles.Add(tile);
            added.Add(tile);
        }
        _shown = end;

        LoadMoreButton.Visibility = _shown < _items.Count ? Visibility.Visible : Visibility.Collapsed;
        if (_shown < _items.Count) LoadMoreButton.Content = L.F("DataManager.F.0ac1509a", "加载更多（还有 {0} 项）", "", _items.Count - _shown);

        _ = LoadThumbnailsAsync(added, _cts?.Token ?? CancellationToken.None);
    }

    private void LoadMore_Click(object sender, RoutedEventArgs e) => LoadMore();

    /// <summary>时间轴分组键：年-月；没有时间的归到 unknown。</summary>
    private static string GroupKey(DateTime? time)
        => time.HasValue ? $"{time.Value.Year:D4}-{time.Value.Month:D2}" : "unknown";

    private static string GroupTitle(DateTime? time)
        => time.HasValue ? L.F("DataManager.F.a7038cd7", "{0} 年 {1} 月", "", time.Value.Year, time.Value.Month) : "时间未知";

    // ---------------------------------------------------------------- 读取失败

    private bool _failureReported;
    private bool _waitingUnlock;

    /// <summary>
    /// 一整批都读不出来时调用。
    ///
    /// iOS 16 之后 **锁屏状态下 DCIM 的目录能列、文件读不出**（列表缓存还能用，
    /// 真正 open/read 要设备处于解锁态）。这跟「文件坏了」在界面上完全一样，
    /// 所以这里主动探一次信任/锁定状态：锁定就明确提示并**解锁后自动重读**，
    /// 而不是让用户对着一排「无法读取」猜。
    /// </summary>
    private async Task ReportReadFailureAsync(string udid)
    {
        if (_failureReported) return;
        _failureReported = true;

        TrustResult probe;
        try { probe = await Task.Run(() => DeviceTrust.Probe(udid)); }
        catch (Exception ex)
        {
            probe = TrustResult.Unknown("探测异常: " + ex.Message);
        }
        App.Log($"照片读取失败：设备状态 = {probe.State}（{probe.Detail}）");
        DiagTracer.Trace("照片", $"整批读取失败：设备状态 {probe.State}（{probe.Detail}）");

        if (probe.State == DeviceTrustState.DeviceLocked)
        {
            SetStatus(L.T("DataManager.M:SetStatus.bd6f56d2", "设备已锁定：请在 iPhone 上解锁，解锁后会自动重新读取"));
            if (!_waitingUnlock)
            {
                _waitingUnlock = true;
                _ = WaitUnlockAndReloadAsync(udid);
            }
            return;
        }

        SetStatus(L.T("DataManager.M:SetStatus.179909cb", "无法从设备读取照片：请确认设备已解锁并保持连接（原因已写入 diag.log）"));
    }

    /// <summary>等用户解锁：每 3 秒探一次，最多 2 分钟；一旦解锁就自动重读当前相册。</summary>
    private async Task WaitUnlockAndReloadAsync(string udid)
    {
        try
        {
            for (int i = 0; i < 40; i++)
            {
                await Task.Delay(3000);
                if (_cts == null || _cts.IsCancellationRequested) return;   // 已经离开这一页
                var st = await Task.Run(() => DeviceTrust.Probe(udid));
                if (st.State == DeviceTrustState.Trusted)
                {
                    App.Log("照片读取：检测到设备已解锁，自动重新读取");
                    SetStatus("");
                    _failureReported = false;
                    _waitingUnlock = false;      // 先放开标志：万一重新加载时又判定为锁定，还能再起一个等待
                    await ReloadAsync();         // 从相册列表重新走一遍，避免拿到锁屏期间的空列表
                    return;
                }
            }
        }
        catch (Exception ex) { App.Log("等待解锁时出错（忽略）: " + ex.Message); }
        finally { _waitingUnlock = false; }
    }

    /// <summary>
    /// 缩略图流水线：图片走「批量读字节 → 压 180px」，视频走「落本机 → 系统缩略图 / MediaClip 抽帧」。
    /// 单线程（<see cref="_thumbGate"/>）即可跑满 AFC 的带宽，多线程只会互相抢 NativeGate。
    /// </summary>
    private async Task LoadThumbnailsAsync(List<PhotoTile> tiles, CancellationToken ct)
    {
        App.Log($"缩略图：进入流水线 {tiles.Count} 张（已取消={ct.IsCancellationRequested}）");
        try { await _thumbGate.WaitAsync(ct); }
        catch { return; }

        try
        {
            string? udid = _udid;
            if (string.IsNullOrEmpty(udid)) return;

            var pending = new List<PhotoTile>();
            int sizeFromCache = 0;
            foreach (var t in tiles)
            {
                var cached = ThumbnailCache.TryGet(udid, t.Photo);
                if (cached == null)
                {
                    pending.Add(t);
                    continue;
                }

                t.Thumb = cached;

                // 命中缓存就不再读原图，体积只能从缓存旁边的记录里取。
                // 旧缓存没记过体积 → 退回「再读一次原图」，读完之后就会记上。
                if (ThumbnailCache.TryGetSourceSize(udid, t.Photo) is { } size)
                {
                    t.SizeText = t.Photo.Kind == PhotoKind.Video
                        ? PhotoLibrary.FormatSize(size) + " | 视频"
                        : PhotoLibrary.FormatSize(size);
                    sizeFromCache++;
                }
                else pending.Add(t);
            }

            App.Log($"缩略图：本批 {tiles.Count} 张，缓存命中 {tiles.Count - pending.Count}（其中带体积 {sizeFromCache}），需读取 {pending.Count}");
            DiagTracer.Trace("照片",
                $"缩略图流水线：本批 {tiles.Count} 张，缓存命中 {tiles.Count - pending.Count}，" +
                $"需读设备 {pending.Count}（图片 {pending.Count(t => t.Photo.Kind != PhotoKind.Video)} / " +
                $"视频 {pending.Count(t => t.Photo.Kind == PhotoKind.Video)}）");

            var images = pending.Where(t => t.Photo.Kind != PhotoKind.Video).ToList();
            var videos = pending.Where(t => t.Photo.Kind == PhotoKind.Video).ToList();

            for (int i = 0; i < images.Count; i += ThumbBatch)
            {
                if (ct.IsCancellationRequested) return;
                var batch = images.Skip(i).Take(ThumbBatch).ToList();
                var paths = batch.Select(t => t.Photo.Path).ToList();

                Dictionary<string, byte[]> bytes;
                try { bytes = await Task.Run(() => PhotoLibrary.ReadBatch(udid, paths, MaxPreviewBytes), ct); }
                catch (OperationCanceledException) { return; }
                catch (Exception ex)
                {
                    // 整批都没拿到就直说，别让卡片停在「读取中…」假装还在加载
                    App.Log($"缩略图批读取失败（{batch.Count} 张）: {ex.Message}");
                    foreach (var t in batch)
                    {
                        t.Failed = true;
                        t.SizeText = "无法读取";
                    }
                    continue;
                }

                int failedHere = 0;
                foreach (var t in batch)
                {
                    if (ct.IsCancellationRequested) return;
                    if (!bytes.TryGetValue(t.Photo.Path, out var data))
                    {
                        // 读不到就别再显示「—」装没事：卡片上直接写清楚，用户知道不是还在加载
                        t.Failed = true;
                        t.SizeText = "无法读取";
                        failedHere++;
                        continue;
                    }

                    // 顺手把真实体积补上（列表阶段故意没问，免得几千次往返）
                    t.SizeText = PhotoLibrary.FormatSize(data.Length);

                    var image = await ThumbnailCache.CreateAsync(udid, t.Photo, data);
                    if (image == null)
                    {
                        t.Failed = true;
                        t.SizeText = PhotoLibrary.FormatSize(data.Length) + " | 无法解码";
                    }
                    else t.Thumb = image;
                }

                // 一整批都失败：说明不是个别文件坏了，而是链路有问题，直接把话说清楚
                if (failedHere == batch.Count && batch.Count > 0)
                    await ReportReadFailureAsync(udid);
                else
                    DiagTracer.Trace("照片",
                        $"缩略图批完成：{batch.Count - failedHere}/{batch.Count} 成功，" +
                        $"首个 {batch[0].Photo.Name}");
            }

            // 视频必须逐个来：每个都要先落到本机（几十 MB），并发只会把带宽和磁盘抢散
            foreach (var t in videos)
            {
                if (ct.IsCancellationRequested) return;
                await LoadVideoThumbAsync(udid, t, ct);
            }
        }
        finally { try { _thumbGate.Release(); } catch { } }
    }

    private async Task LoadVideoThumbAsync(string udid, PhotoTile tile, CancellationToken ct)
    {
        try
        {
            // 视频要整个落到本机才能解码，几十 MB 起步：把进度显示在卡片上，别让它一直写「读取中…」
            var progress = new Progress<double>(v => tile.SizeText = L.F("DataManager.F.59075ec2", "读取视频 {0:P0}", "", v));
            var local = await DeviceMediaCache.EnsureLocalAsync(udid, tile.Photo, progress, ct);
            if (local == null)
            {
                tile.Failed = true;
                tile.SizeText = "无法读取";
                return;
            }

            var length = new FileInfo(local).Length;
            tile.SizeText = PhotoLibrary.FormatSize(length) + " | 视频";

            var image = await ThumbnailCache.CreateVideoAsync(udid, tile.Photo, local);
            if (image == null)
            {
                // 封面抽不出来不影响播放：保留体积信息 + 视频占位图标
                tile.Failed = true;
                tile.SizeText = PhotoLibrary.FormatSize(length) + " | 无封面";
            }
            else tile.Thumb = image;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            App.Log($"视频缩略图失败 {tile.Photo.Name}: {ex.Message}");
            tile.Failed = true;
            tile.SizeText = "无法读取";
        }
    }

    // ---------------------------------------------------------------- 长按播放动态照片

    /// <summary>
    /// 网格里的长按照片 = 播放动态照片的视频分量，松手即停（和 iOS 相册一致）。
    /// 悬停、右键、拖动都不算：拖动一开始就取消。
    /// </summary>
    private void HookPhotoGridGestures()
    {
        // AddHandler(handledEventsToo: true)：GridViewItem 会把指针事件标成已处理，
        // 普通订阅收不到，长按就永远不触发。
        PhotoGrid.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(PhotoGrid_PointerPressed), true);
        PhotoGrid.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(PhotoGrid_PointerReleased), true);
        PhotoGrid.AddHandler(UIElement.PointerCanceledEvent, new PointerEventHandler(PhotoGrid_PointerCanceled), true);
        PhotoGrid.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler(PhotoGrid_PointerCaptureLost), true);
    }

    private void PhotoGrid_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        EndLiveHold();
        if (PreviewLayer.Visibility == Visibility.Visible) return;

        var point = e.GetCurrentPoint(PhotoGrid);
        if (point.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Mouse
            && !point.Properties.IsLeftButtonPressed) return;

        if ((e.OriginalSource as FrameworkElement)?.DataContext is not PhotoTile tile) return;
        if (!tile.Photo.IsLivePhoto) return;

        _holdTile = tile;
        _holdTimer ??= DispatcherQueue.CreateTimer();
        _holdTimer.IsRepeating = false;
        _holdTimer.Interval = TimeSpan.FromMilliseconds(420);
        _holdTimer.Tick -= HoldTimer_Tick;
        _holdTimer.Tick += HoldTimer_Tick;
        _holdTimer.Start();
    }

    private void PhotoGrid_PointerReleased(object sender, PointerRoutedEventArgs e) => EndLiveHold();

    private void PhotoGrid_PointerCanceled(object sender, PointerRoutedEventArgs e) => EndLiveHold();

    private void PhotoGrid_PointerCaptureLost(object sender, PointerRoutedEventArgs e) => EndLiveHold();

    /// <summary>按住够久：在卡片原位浮出播放器，放它的 .MOV。</summary>
    private async void HoldTimer_Tick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        sender.Stop();

        var tile = _holdTile;
        string? udid = _udid;
        if (tile == null || string.IsNullOrEmpty(udid) || string.IsNullOrEmpty(tile.Photo.LiveVideoPath)) return;
        if (PhotoGrid.ContainerFromItem(tile) is not GridViewItem container) return;

        // 卡片可能被滚动/布局挪过位置：每次现算，不用按下时的坐标
        var bounds = container.TransformToVisual(LiveHoldLayer)
            .TransformBounds(new Windows.Foundation.Rect(0, 0, container.ActualWidth, container.ActualHeight));
        if (bounds.Width < 16 || bounds.Height < 16) return;

        Canvas.SetLeft(LiveHoldCard, bounds.X + 3);
        Canvas.SetTop(LiveHoldCard, bounds.Y + 3);
        LiveHoldCard.Width = Math.Max(16, bounds.Width - 6);
        LiveHoldCard.Height = Math.Max(16, bounds.Height - 6);

        LiveHoldStill.Source = tile.Thumb;
        LiveHoldHint.Text = "读取中…";
        LiveHoldHintBox.Visibility = Visibility.Visible;
        LiveHoldRing.IsActive = true;
        LiveHoldLayer.Visibility = Visibility.Visible;
        _holdShown = true;

        _holdCts?.Cancel();
        _holdCts = new CancellationTokenSource();
        var ct = _holdCts.Token;

        var moving = new DevicePhoto
        {
            Path = tile.Photo.LiveVideoPath!,
            Name = Path.GetFileName(tile.Photo.LiveVideoPath!),
            Kind = PhotoKind.Video,
        };

        try
        {
            var progress = new Progress<double>(v =>
            {
                if (!ct.IsCancellationRequested) LiveHoldHint.Text = L.F("DataManager.F.89cb0c22", "读取中 {0:P0}", "", v);
            });

            var local = await DeviceMediaCache.EnsureLocalAsync(udid, moving, progress, ct);
            if (ct.IsCancellationRequested || _holdTile != tile) return;
            if (local == null)
            {
                LiveHoldHint.Text = "读取失败";
                LiveHoldRing.IsActive = false;
                return;
            }

            var file = await StorageFile.GetFileFromPathAsync(local);
            if (ct.IsCancellationRequested || _holdTile != tile) return;

            LiveHoldHintBox.Visibility = Visibility.Collapsed;
            LiveHoldRing.IsActive = false;
            LiveHoldPlayer.Source = MediaSource.CreateFromStorageFile(file);
            try
            {
                LiveHoldPlayer.MediaPlayer.IsMuted = true;    // 网格里突然出声太吓人
                LiveHoldPlayer.MediaPlayer.IsLoopingEnabled = false;
            }
            catch { }

            DiagTracer.Trace("照片", $"长按播放 {tile.Photo.Name}：{moving.Path}");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            LiveHoldHint.Text = "无法播放";
            LiveHoldRing.IsActive = false;
            App.Log($"长按播放失败 {tile.Photo.Name}: {ex.Message}");
        }
    }

    /// <summary>放完一遍就回到静态图（仍然按着，浮层不消失）。</summary>
    private void HoldMedia_Ended(Windows.Media.Playback.MediaPlayer sender, object args)
    {
        if (!_holdShown) return;
        try { LiveHoldPlayer.Source = null; } catch { }
    }

    /// <summary>松手 / 取消 / 被拖走：停播并收起浮层。可重复调用。</summary>
    private void EndLiveHold()
    {
        _holdTile = null;
        try { _holdTimer?.Stop(); } catch { }
        try { _holdCts?.Cancel(); } catch { }
        _holdCts = null;

        if (!_holdShown) return;
        _holdShown = false;
        try { LiveHoldPlayer.MediaPlayer?.Pause(); } catch { }
        try { LiveHoldPlayer.Source = null; } catch { }
        LiveHoldRing.IsActive = false;
        LiveHoldHintBox.Visibility = Visibility.Collapsed;
        LiveHoldLayer.Visibility = Visibility.Collapsed;
    }

    // ---------------------------------------------------------------- 选择 / 预览

    private void PhotoGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // 分组标题不可选：一旦被点中（含框选、Ctrl+A）立刻摘掉，否则「已选 N 项」会多算
        var headers = PhotoGrid.SelectedItems.OfType<PhotoTile>().Where(t => t.IsHeader).ToList();
        foreach (var h in headers) PhotoGrid.SelectedItems.Remove(h);
        UpdateSelectionText();
    }

    private void UpdateSelectionText()
    {
        int n = PhotoGrid.SelectedItems.OfType<PhotoTile>().Count(t => !t.IsHeader);
        SelectionText.Text = n > 0 ? L.F("DataManager.F.8d150ca0", "已选 {0} 项", "", n) : "";
    }

    private void SelectAll_Click(object sender, RoutedEventArgs e)
    {
        var real = _tiles.Where(t => !t.IsHeader).ToList();
        int selected = PhotoGrid.SelectedItems.OfType<PhotoTile>().Count(t => !t.IsHeader);

        if (selected > 0 && selected >= real.Count)
        {
            PhotoGrid.SelectedItems.Clear();
        }
        else
        {
            foreach (var t in real)
                if (!PhotoGrid.SelectedItems.Contains(t)) PhotoGrid.SelectedItems.Add(t);
        }
        UpdateSelectionText();
    }

    private async void PhotoGrid_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if ((e.OriginalSource as FrameworkElement)?.DataContext is not PhotoTile tile) return;
        if (tile.IsHeader) return;
        await ShowPreviewAsync(tile.Photo);
    }

    private async Task ShowPreviewAsync(DevicePhoto photo)
    {
        string? udid = _udid;
        if (string.IsNullOrEmpty(udid)) return;

        StopPreview();
        _previewCts?.Cancel();
        _previewCts = new CancellationTokenSource();

        _previewGen++;
        // 上一次关闭时退场动画把这两层的 Opacity 落成了 0，重新打开要显式抬回来；
        // 否则整层全透明、却仍然参与命中测试，网格就再也点不动了。
        PreviewLayer.Opacity = 1;
        PreviewCard.Opacity = 1;
        PreviewLayer.Visibility = Visibility.Visible;
        // 与 ContentDialog 同一节奏的入场（1.05→1 放大 + 淡入）
        Helpers.AnimationHelper.DialogIn(PreviewCard, PreviewLayer, AppSettings.Instance.ReduceEffects);
        PreviewScroller.Visibility = Visibility.Visible;
        PreviewImage.Source = null;
        ResetZoom();
        _previewPhoto = photo;
        PlayLiveButton.Visibility = Visibility.Collapsed;
        PreviewTitle.Text = photo.Name + " | " + photo.SizeText + " | " + photo.DateText
                          + (photo.IsLivePhoto ? " | 动态照片" : "");

        if (photo.Kind == PhotoKind.Video)
        {
            await ShowVideoPreviewAsync(udid, photo, _previewCts.Token);
            return;
        }

        PreviewRing.IsActive = true;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var bytes = await Task.Run(() => PhotoLibrary.ReadFile(udid, photo.Path, MaxPreviewBytes));
            if (bytes == null || bytes.Length == 0)
            {
                // 具体是打开失败还是读到 0 字节，Service 层已经写进 diag.log 了
                DiagTracer.Trace("照片", $"预览失败 {photo.Name}：设备没有返回数据（详见上面的读取失败行）");
                PreviewTitle.Text = "读取失败：" + photo.Name + "（设备没有返回数据，详见 diag.log）";
                return;
            }

            DiagTracer.Trace("照片",
                $"预览 {photo.Name}：{bytes.Length:N0} 字节（{PhotoLibrary.FormatSize(bytes.Length)}），" +
                $"读取 {sw.ElapsedMilliseconds} ms，开始解码");

            using var stream = new InMemoryRandomAccessStream();
            using (var writer = new DataWriter(stream))
            {
                writer.WriteBytes(bytes);
                await writer.StoreAsync();
                await writer.FlushAsync();
                writer.DetachStream();
            }
            stream.Seek(0);

            var bmp = new BitmapImage();
            await bmp.SetSourceAsync(stream);
            PreviewImage.Source = bmp;
            PlayLiveButton.Visibility = photo.IsLivePhoto ? Visibility.Visible : Visibility.Collapsed;

            // 列表阶段没填 Size（0），这里已经拿到真实字节数，标题就别再写「0 B」
            PreviewTitle.Text = photo.Name + " | " + PhotoLibrary.FormatSize(bytes.Length)
                              + " | " + photo.DateText
                              + (photo.IsLivePhoto ? " | 动态照片" : "");

            DiagTracer.Trace("照片",
                $"预览完成 {photo.Name}：{bmp.PixelWidth}×{bmp.PixelHeight}，总耗时 {sw.ElapsedMilliseconds} ms" +
                (photo.IsLivePhoto ? "（动态照片，视频分量 " + photo.LiveVideoPath + "）" : ""));
        }
        catch (Exception ex)
        {
            // 有些 WinRT 异常的 Message 是空的，这时至少把类型和 HResult 露出来
            var reason = string.IsNullOrWhiteSpace(ex.Message)
                ? $"{ex.GetType().Name} 0x{ex.HResult:X8}"
                : ex.Message;
            PreviewTitle.Text = "预览失败：" + reason;
            App.Log($"预览失败 {photo.Name}（{photo.Extension}）: {ex.GetType().Name} 0x{ex.HResult:X8} {ex.Message}");
            DiagTracer.Trace("照片", $"预览解码失败 {photo.Name}（{photo.Extension}）: {reason}");
        }
        finally { PreviewRing.IsActive = false; }
    }

    /// <summary>视频预览：先落到本机缓存（带进度），再交给 MediaPlayerElement 播放。</summary>
    private async Task ShowVideoPreviewAsync(string udid, DevicePhoto photo, CancellationToken ct)
    {
        PreviewRing.IsActive = true;
        PreviewScroller.Visibility = Visibility.Collapsed;
        PreviewPlayer.Visibility = Visibility.Collapsed;

        try
        {
            var progress = new Progress<double>(v =>
                PreviewTitle.Text = L.F("DataManager.F.3f9d753a", "{0} | 正在读取视频 {1:P0}", "", photo.Name, v));

            var local = await DeviceMediaCache.EnsureLocalAsync(udid, photo, progress, ct);
            if (local == null)
            {
                if (ct.IsCancellationRequested) return;   // 用户已经关掉预览，不要再改标题
                PreviewTitle.Text = "视频读取失败：" + photo.Name + "（详见 diag.log）";
                return;
            }

            var file = await StorageFile.GetFileFromPathAsync(local);
            var length = new FileInfo(local).Length;
            DiagTracer.Trace("照片",
                $"预览视频 {photo.Name}：已缓存到本机 {PhotoLibrary.FormatSize(length)}（{local}），交给播放器");
            PreviewTitle.Text = photo.Name + " | " + PhotoLibrary.FormatSize(new FileInfo(local).Length)
                              + " | " + photo.DateText;
            PreviewPlayer.Source = MediaSource.CreateFromStorageFile(file);
            PreviewPlayer.Visibility = Visibility.Visible;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            var reason = string.IsNullOrWhiteSpace(ex.Message)
                ? $"{ex.GetType().Name} 0x{ex.HResult:X8}"
                : ex.Message;
            PreviewTitle.Text = "视频播放失败：" + reason;
            App.Log($"视频播放失败 {photo.Name}: {ex.GetType().Name} 0x{ex.HResult:X8} {ex.Message}");
        }
        finally { PreviewRing.IsActive = false; }
    }

    private async void ClosePreview_Click(object sender, RoutedEventArgs e)
    {
        _previewCts?.Cancel();
        StopPreview();

        // 代际令牌：淡出这 180ms 里用户可能又双击了另一张照片，
        // 那时不能再把刚打开的预览层收掉。
        int gen = ++_previewGen;
        try
        {
            await Helpers.AnimationHelper.DialogOutAsync(PreviewCard, PreviewLayer, AppSettings.Instance.ReduceEffects);
        }
        finally
        {
            // 动画抛异常也必须收起：留着整层可见（哪怕全透明）会把网格的点击全吃掉
            if (gen == _previewGen) PreviewLayer.Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>
    /// 动态照片：把它的视频分量放一遍。
    /// .MOV 和 .HEIC 是同一张动态照片的两个文件，列表里只出现一张图，播放在这里按需取。
    /// 按钮是播放 / 停止切换；在图片上长按也能播，松手自动停。
    /// </summary>
    private async void PlayLive_Click(object sender, RoutedEventArgs e)
    {
        if (_previewLivePlaying) { StopPreviewLive(); return; }
        await PlayPreviewLiveAsync();
    }

    private async Task PlayPreviewLiveAsync()
    {
        var photo = _previewPhoto;
        string? udid = _udid;
        if (photo == null || !photo.IsLivePhoto || string.IsNullOrEmpty(udid)) return;

        _previewLivePlaying = true;
        PlayLiveButton.Content = "停止";
        PlayLiveButton.Visibility = Visibility.Visible;
        PreviewScroller.Visibility = Visibility.Collapsed;

        var moving = new DevicePhoto
        {
            Path = photo.LiveVideoPath!,
            Name = System.IO.Path.GetFileName(photo.LiveVideoPath!),
            Kind = PhotoKind.Video
        };

        _previewCts?.Cancel();
        _previewCts = new CancellationTokenSource();
        DiagTracer.Trace("照片", $"动态照片：播放视频分量 {moving.Path}（静态图 {photo.Path}）");
        await ShowVideoPreviewAsync(udid, moving, _previewCts.Token);
    }

    /// <summary>停止动态播放，回到静态图。长按松手、再点一次按钮都走这里。</summary>
    private void StopPreviewLive()
    {
        if (!_previewLivePlaying) return;
        _previewLivePlaying = false;

        PlayLiveButton.Content = "播放动态";
        PlayLiveButton.Visibility = _previewPhoto?.IsLivePhoto == true ? Visibility.Visible : Visibility.Collapsed;

        _previewCts?.Cancel();
        try { PreviewPlayer.MediaPlayer?.Pause(); } catch { }
        try { PreviewPlayer.Source = null; } catch { }
        PreviewPlayer.Visibility = Visibility.Collapsed;
        PreviewScroller.Visibility = Visibility.Visible;
    }

    // ---- 预览层里的长按：按住 420ms 播放，松手停止 ----

    private void PreviewImage_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        EndPreviewHoldTimer();
        if (_previewPhoto?.IsLivePhoto != true || _previewLivePlaying) return;

        var point = e.GetCurrentPoint(PreviewImage);
        if (point.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Mouse
            && !point.Properties.IsLeftButtonPressed) return;

        _previewHoldTimer ??= DispatcherQueue.CreateTimer();
        _previewHoldTimer.IsRepeating = false;
        _previewHoldTimer.Interval = TimeSpan.FromMilliseconds(420);
        _previewHoldTimer.Tick -= PreviewHold_Tick;
        _previewHoldTimer.Tick += PreviewHold_Tick;
        _previewHoldTimer.Start();
    }

    private async void PreviewHold_Tick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        sender.Stop();
        if (_previewPhoto?.IsLivePhoto != true || _previewLivePlaying) return;
        await PlayPreviewLiveAsync();
    }

    private void PreviewImage_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        EndPreviewHoldTimer();
        StopPreviewLive();
    }

    private void PreviewImage_PointerCanceled(object sender, PointerRoutedEventArgs e) => EndPreviewHoldTimer();

    private void PreviewImage_PointerCaptureLost(object sender, PointerRoutedEventArgs e) => EndPreviewHoldTimer();

    private void EndPreviewHoldTimer()
    {
        try { _previewHoldTimer?.Stop(); } catch { }
    }

    private void StopPreview()
    {
        EndPreviewHoldTimer();
        _previewLivePlaying = false;
        try { PreviewPlayer.MediaPlayer?.Pause(); } catch { }
        try { PreviewPlayer.Source = null; } catch { }
        PreviewPlayer.Visibility = Visibility.Collapsed;
        PreviewImage.Source = null;
        PreviewScroller.Visibility = Visibility.Visible;
        PreviewRing.IsActive = false;
        PlayLiveButton.Content = "播放动态";
        PlayLiveButton.Visibility = Visibility.Collapsed;
        _previewPhoto = null;
        ResetZoom();
    }

    // ---------------------------------------------------------------- 缩放

    /// <summary>回到 1x 且不播动画。换图时必须调，否则下一张会沿用上一张的缩放位置。</summary>
    private void ResetZoom()
    {
        try { PreviewScroller.ChangeView(0, 0, 1f, true); } catch { }
    }

    /// <summary>
    /// 把图片的最大尺寸拉到视口大小：1x 时整张适配窗口、不出滚动条，
    /// 放大后 ScrollViewer 才有真实的「内容比视口大」可比，滚动范围才算得对。
    /// </summary>
    private void PreviewScroller_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        double w = PreviewScroller.ViewportWidth > 0 ? PreviewScroller.ViewportWidth : PreviewScroller.ActualWidth;
        double h = PreviewScroller.ViewportHeight > 0 ? PreviewScroller.ViewportHeight : PreviewScroller.ActualHeight;
        if (w <= 0 || h <= 0) return;
        PreviewImage.MaxWidth = w;
        PreviewImage.MaxHeight = h;
    }

    /// <summary>Ctrl + 滚轮缩放交给 ScrollViewer 的 ZoomMode 内置处理，这里只管双击。</summary>
    private void PreviewImage_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        e.Handled = true;

        if (PreviewScroller.ZoomFactor > 1.02)
        {
            PreviewScroller.ChangeView(0, 0, 1f, false);
            return;
        }

        const double target = 2.5;
        var pos = e.GetPosition(PreviewScroller);
        double ratio = target / Math.Max(PreviewScroller.ZoomFactor, 0.01);
        double ox = (PreviewScroller.HorizontalOffset + pos.X) * ratio - pos.X;
        double oy = (PreviewScroller.VerticalOffset + pos.Y) * ratio - pos.Y;
        PreviewScroller.ChangeView(ox, oy, (float)target, false);
    }

    // ---------------------------------------------------------------- 拖入

    private void PhotoView_DragEnter(object sender, DragEventArgs e)
    {
        if (e.DataView?.Contains(StandardDataFormats.StorageItems) != true) return;
        DropHintText.Text = L.F("DataManager.F.43fe91b1", "松开即可导入到 {0}", "", CurrentAlbumName());
        DropHint.Visibility = Visibility.Visible;
        e.Handled = true;
    }

    private void PhotoView_DragOver(object sender, DragEventArgs e)
    {
        if (e.DataView?.Contains(StandardDataFormats.StorageItems) != true)
        {
            e.AcceptedOperation = DataPackageOperation.None;
            return;
        }

        // 必须显式接受，否则鼠标一路是禁止符号（和主窗口装 IPA 那里同一个坑）
        e.AcceptedOperation = DataPackageOperation.Copy;
        if (e.DragUIOverride != null)
        {
            e.DragUIOverride.Caption = "导入到 " + CurrentAlbumName();
            e.DragUIOverride.IsCaptionVisible = true;
            e.DragUIOverride.IsGlyphVisible = true;
        }
        DropHint.Visibility = Visibility.Visible;
        e.Handled = true;   // 别冒泡到主窗口，否则它会把提示改成「拖到这里安装 IPA」
    }

    private void PhotoView_DragLeave(object sender, DragEventArgs e) => DropHint.Visibility = Visibility.Collapsed;

    private async void PhotoView_Drop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        DropHint.Visibility = Visibility.Collapsed;
        if (e.DataView == null) return;

        try
        {
            var items = await e.DataView.GetStorageItemsAsync();
            var paths = items.OfType<StorageFile>()
                             .Select(f => f.Path)
                             .Where(p => !string.IsNullOrEmpty(p))
                             .ToList();
            if (paths.Count > 0) await ImportPathsAsync(paths);
        }
        catch (Exception ex)
        {
            SetStatus("拖入失败：" + ex.Message);
            App.Log("拖入文件失败: " + ex.Message);
        }
    }

    /// <summary>提权运行时的拖入入口（窗口桥接回调），返回 true 表示已消费。</summary>
    private bool HandleDroppedPaths(IReadOnlyList<string> paths)
    {
        if (string.IsNullOrEmpty(_udid) || paths.Count == 0) return false;
        if (_tab is "Files" or "MediaDir") return false;   // 文件 / 媒体目录页不做拖放上传，交给主窗口

        // IPA 仍然交给「应用管理」，别在本页截胡
        if (paths.All(p => p.EndsWith(".ipa", StringComparison.OrdinalIgnoreCase))) return false;

        App.Log($"拖入：数据管理收到 {paths.Count} 个文件，准备导入到 {CurrentAlbumName()}");
        _ = ImportPathsAsync(paths.ToList());
        return true;
    }

    private string CurrentAlbumName()
        => _albumKey == PhotoLibrary.VideoKey ? "视频"
         : _albums.FirstOrDefault(a => a.Key == _albumKey)?.Name ?? "所有照片";

    private static bool IsSupportedMedia(string path)
    {
        var name = Path.GetFileName(path);
        return PhotoLibrary.IsImage(name) || PhotoLibrary.IsVideo(name);
    }

    /// <summary>把本机文件传到设备当前相册（拖入、导入按钮共用）。</summary>
    private async Task ImportPathsAsync(List<string> paths)
    {
        string? udid = _udid;
        if (string.IsNullOrEmpty(udid)) { SetStatus(L.T("DataManager.M:SetStatus.4712ecc2", "未连接设备")); return; }

        var allowed = paths.Where(IsSupportedMedia).ToList();
        int skipped = paths.Count - allowed.Count;
        if (allowed.Count == 0)
        {
            SetStatus(L.T("DataManager.M:SetStatus.bbe725d1", "只支持图片和视频文件（jpg / png / heic / gif / mov / mp4）"));
            return;
        }

        int ok = 0, failed = 0;
        foreach (var path in allowed)
        {
            SetStatus(L.F("DataManager.F.479ce24e", "正在导入 {0}/{1}：{2}", "", ok + failed + 1, allowed.Count, Path.GetFileName(path)));
            try
            {
                var album = _albumKey;
                await Task.Run(() => PhotoLibrary.Upload(udid, path, album));
                ok++;
            }
            catch (Exception ex)
            {
                failed++;
                App.Log($"导入失败 {path}: {ex.Message}");
            }
        }

        var note = skipped > 0 ? L.F("DataManager.F.34b55d86", "，跳过 {0} 个不支持的文件", "", skipped) : "";
        SetStatus(failed == 0
            ? L.F("DataManager.F.2ccc9167", "已导入 {0} 个文件到 {1}{2}", "", ok, CurrentAlbumName(), note)
            : L.F("DataManager.F.4d6b3bf3", "导入完成：成功 {0}，失败 {1}{2}", "", ok, failed, note));

        DiagTracer.Trace("照片",
            $"导入完成：目标相册 {CurrentAlbumName()}（{_albumKey}），成功 {ok}/{allowed.Count}，跳过 {skipped}");

        await LoadAlbumAsync(_albumKey);
    }

    // ---------------------------------------------------------------- 拖出

    private void PhotoGrid_DragItemsStarting(object sender, DragItemsStartingEventArgs e)
    {
        EndLiveHold();   // 开始拖了就别再放动态照片
        _dragPhotos = e.Items.OfType<PhotoTile>().Where(t => !t.IsHeader).Select(t => t.Photo).ToList();
        if (_dragPhotos.Count == 0) e.Cancel = true;
    }

    /// <summary>
    /// 拖出 = 导出。设备上的文件不在本机，DataPackage 只能装真实文件，
    /// 所以先把它们解到临时目录（视频直接复用播放缓存），再交给系统拖放。
    /// </summary>
    private async void PhotoGrid_DragStarting(UIElement sender, DragStartingEventArgs args)
    {
        var photos = _dragPhotos;
        _dragPhotos = new List<DevicePhoto>();

        string? udid = _udid;
        if (photos.Count == 0 || string.IsNullOrEmpty(udid)) { args.Cancel = true; return; }

        var deferral = args.GetDeferral();
        try
        {
            var folder = PrepareDragFolder();
            var files = new List<IStorageItem>();
            DiagTracer.Trace("照片", $"拖出 {photos.Count} 个文件：开始解到临时目录 {folder}");

            foreach (var photo in photos)
            {
                // 动态照片连视频分量一起拖出去，落到目标位置才是一张完整的动态照片
                foreach (var remote in photo.AllPaths)
                {
                    var local = await PrepareDragFileAsync(udid, remote, Path.GetFileName(remote), folder);
                    if (local == null) continue;
                    try { files.Add(await StorageFile.GetFileFromPathAsync(local)); }
                    catch (Exception ex) { App.Log($"拖出：无法加入 {remote}: {ex.Message}"); }
                }
            }

            if (files.Count == 0)
            {
                args.Cancel = true;
                SetStatus(L.T("DataManager.M:SetStatus.986ecebe", "拖出失败：设备没有返回文件，详见 diag.log"));
                return;
            }

            args.Data.SetStorageItems(files, true);
            args.Data.RequestedOperation = DataPackageOperation.Copy;
            SetStatus(L.F("DataManager.F.2d175e25", "已准备 {0} 个文件，松开即可保存到目标位置", "", files.Count));
        }
        catch (Exception ex)
        {
            args.Cancel = true;
            App.Log("拖出失败: " + ex.Message);
            SetStatus("拖出失败：" + ex.Message);
        }
        finally { deferral.Complete(); }
    }

    private static string PrepareDragFolder()
    {
        var folder = Path.Combine(DragRoot, DateTime.Now.ToString("yyyyMMdd-HHmmss"));
        Directory.CreateDirectory(folder);

        // 顺手清掉一小时前的临时目录：拖放完成后文件已被系统复制走，留着只会占盘
        try
        {
            if (Directory.Exists(DragRoot))
            {
                foreach (var dir in Directory.GetDirectories(DragRoot))
                {
                    if (DateTime.Now - Directory.GetLastWriteTime(dir) > TimeSpan.FromHours(1))
                    {
                        try { Directory.Delete(dir, true); } catch { }
                    }
                }
            }
        }
        catch { }

        return folder;
    }

    private static async Task<string?> PrepareDragFileAsync(string udid, string remotePath, string name, string folder)
    {
        try
        {
            // 视频通常已经在缓存里（看过封面），但缓存文件名是哈希，拖出去必须是原文件名
            var probe = new DevicePhoto
            {
                Path = remotePath,
                Name = name,
                Kind = PhotoLibrary.IsVideo(name) ? PhotoKind.Video : PhotoKind.Image
            };
            var cached = DeviceMediaCache.Find(udid, probe);
            if (cached != null)
            {
                var copy = UniquePath(folder, name);
                await Task.Run(() => File.Copy(cached, copy, true));
                return copy;
            }

            var dest = UniquePath(folder, name);
            var ok = await Task.Run(() => PhotoLibrary.DownloadToFile(udid, remotePath, dest));
            if (!ok)
            {
                try { File.Delete(dest); } catch { }
                return null;
            }
            return dest;
        }
        catch (Exception ex)
        {
            App.Log($"拖出准备文件失败 {name}: {ex.Message}");
            return null;
        }
    }

    private void PhotoGrid_DragItemsCompleted(ListViewBase sender, DragItemsCompletedEventArgs args)
    {
        if (args.DropResult == DataPackageOperation.None)
            SetStatus(L.T("DataManager.M:SetStatus.7618aba9", "拖放没有完成（目标窗口不接受文件，或权限被系统拦截）；可以改用\"导出所选\""));
        else
            SetStatus("");
    }

    // ---------------------------------------------------------------- 动作

    /// <summary>刷新当前页签的内容。视频页重读视频列表，否则只重列相册、视频网格不动。</summary>
    private void Refresh_Click(object sender, RoutedEventArgs e)
    {
        if (_tab == "Videos") _ = LoadAlbumAsync(PhotoLibrary.VideoKey);
        else _ = ReloadAsync();
    }

    private List<DevicePhoto> SelectedPhotos()
        => PhotoGrid.SelectedItems.OfType<PhotoTile>().Where(t => !t.IsHeader).Select(t => t.Photo).ToList();

    /// <summary>导入：本机 → 设备的当前相册（真机相册里会直接出现）。按当前页签过滤可选类型。</summary>
    private async void Import_Click(object sender, RoutedEventArgs e)
    {
        string? udid = _udid;
        if (string.IsNullOrEmpty(udid)) { SetStatus(L.T("DataManager.M:SetStatus.4712ecc2", "未连接设备")); return; }

        try
        {
            bool videos = _tab == "Videos";
            var picker = new FileOpenPicker();
            if (videos)
            {
                picker.FileTypeFilter.Add(".mov");
                picker.FileTypeFilter.Add(".mp4");
            }
            else
            {
                picker.FileTypeFilter.Add(".jpg");
                picker.FileTypeFilter.Add(".jpeg");
                picker.FileTypeFilter.Add(".png");
                picker.FileTypeFilter.Add(".heic");
                picker.FileTypeFilter.Add(".gif");
            }
            AttachPicker(picker);

            var files = await picker.PickMultipleFilesAsync();
            if (files == null || files.Count == 0) return;

            await ImportPathsAsync(files.Select(f => f.Path).ToList());
        }
        catch (Exception ex) { SetStatus("导入失败：" + ex.Message); }
    }

    /// <summary>导出所选：从这里开始才真正把原图拷到电脑。</summary>
    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        string? udid = _udid;
        var photos = SelectedPhotos();
        if (string.IsNullOrEmpty(udid)) { SetStatus(L.T("DataManager.M:SetStatus.4712ecc2", "未连接设备")); return; }
        if (photos.Count == 0) { SetStatus(L.T("DataManager.M:SetStatus.9ead7105", "请先勾选要导出的照片")); return; }

        try
        {
            var picker = new FolderPicker();
            picker.FileTypeFilter.Add("*");
            AttachPicker(picker);
            var folder = await picker.PickSingleFolderAsync();
            if (folder == null) return;

            int ok = 0, failed = 0;
            // 动态照片是一对文件：导出一张就把它的 .MOV 一起带走，否则回电脑上放不出来
            var jobs = photos.SelectMany(p => p.AllPaths.Select(path => (Path: path, Name: Path.GetFileName(path))))
                             .ToList();
            foreach (var job in jobs)
            {
                SetStatus(L.F("DataManager.F.e75a2f93", "正在导出 {0}/{1}：{2}", "", ok + failed + 1, jobs.Count, job.Name));
                try
                {
                    var target = UniquePath(folder.Path, job.Name);
                    // 也走流式：视频文件可能几百 MB，ReadFile 会直接吃掉内存
                    var done = await Task.Run(() => PhotoLibrary.DownloadToFile(udid, job.Path, target));
                    if (done) ok++;
                    else { failed++; try { File.Delete(target); } catch { } }
                }
                catch { failed++; }
            }

            SetStatus(failed == 0
                ? L.F("DataManager.F.dadfc0e2", "已导出 {0} 个文件到 {1}", "", ok, folder.Path)
                : L.F("DataManager.F.db2069ac", "导出完成：成功 {0} 个，失败 {1} 个（目标：{2}）", "", ok, failed, folder.Path));

            DiagTracer.Trace("照片",
                $"导出完成：成功 {ok}/{jobs.Count}，失败 {failed}，目标 {folder.Path}");
        }
        catch (Exception ex) { SetStatus("导出失败：" + ex.Message); }
    }

    private static string UniquePath(string dir, string name)
    {
        var path = Path.Combine(dir, name);
        if (!File.Exists(path)) return path;
        var stem = Path.GetFileNameWithoutExtension(name);
        var ext = Path.GetExtension(name);
        for (int i = 1; i < 1000; i++)
        {
            path = Path.Combine(dir, $"{stem} ({i}){ext}");
            if (!File.Exists(path)) return path;
        }
        return Path.Combine(dir, Guid.NewGuid().ToString("N") + ext);
    }

    private async void Delete_Click(object sender, RoutedEventArgs e)
    {
        string? udid = _udid;
        var photos = SelectedPhotos();
        if (string.IsNullOrEmpty(udid)) { SetStatus(L.T("DataManager.M:SetStatus.4712ecc2", "未连接设备")); return; }
        if (photos.Count == 0) { SetStatus(L.T("DataManager.M:SetStatus.b8613b74", "请先勾选要删除的项目")); return; }

        // 动态照片是一对文件，删一张要连它的 .MOV 一起删，否则设备上只剩半张
        var paths = photos.SelectMany(p => p.AllPaths).ToList();
        int liveCount = photos.Count(p => p.IsLivePhoto);

        var dialog = new AppDialogContent
        {
            RequestedTheme = global::iMag.Helpers.ThemeHelper.DialogTheme(),
            Title = L.T("DataManager.Title.95f45f72", "删除设备上的文件"),
            Content = L.F("DataManager.F.ff931c3b", "将把这台设备上的 {0} 个文件移到回收站，之后还能移回来。", "", paths.Count)
                    + (liveCount > 0 ? L.F("DataManager.F.9b397295", "\n\n其中 {0} 张是动态照片，会连同它的视频一起移动。", "", liveCount) : "")
                    + L.F("DataManager.F.1984be20", "\n\n回收站位置：{0}", "", DeviceFileSystem.TrashRoot)
                    + "\n\n提示：删除后 iOS 的照片 App 可能需要刷新一次才能看到变化。",
            PrimaryButtonText = L.T("DataManager.PrimaryButtonText.00416f22", "继续"),
            CloseButtonText = L.T("ActivationDialog.CloseButtonText.002b540a", "取消"),
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = this.XamlRoot
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        // 任何删除都要两道确认
        var confirm = new AppDialogContent
        {
            RequestedTheme = global::iMag.Helpers.ThemeHelper.DialogTheme(),
            Title = L.T("DataManager.Title.c994361c", "再确认一次"),
            Content = L.F("DataManager.F.83e15d5e", "确认把这 {0} 个文件移到设备回收站？", "", paths.Count),
            PrimaryButtonText = L.T("DataManager.PrimaryButtonText.47d97222", "确认删除"),
            CloseButtonText = L.T("ActivationDialog.CloseButtonText.002b540a", "取消"),
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = this.XamlRoot
        };
        if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;

        SetStatus(L.F("DataManager.F.262bb2cc", "正在删除 {0} 个文件…", "", paths.Count));
        var err = await Task.Run(() => PhotoLibrary.DeleteFiles(udid, paths));
        SetStatus(string.IsNullOrEmpty(err)
            ? L.F("DataManager.F.14ebb813", "已把 {0} 个文件移到回收站（{1}）", "", paths.Count, DeviceFileSystem.TrashRoot)
            : err);
        DiagTracer.Trace("照片",
            $"删除 {paths.Count} 个文件（动态照片 {liveCount} 张）：{(string.IsNullOrEmpty(err) ? "全部成功" : err)}");
        await LoadAlbumAsync(_albumKey);
    }

    // ---------------------------------------------------------------- 辅助

    // ---------------------------------------------------------------- 文件页签

    private void SetFileStatus(string? text)
    {
        if (_fileStatus == null) return;
        _fileStatus.Text = text ?? "";
        _fileStatus.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
    }

    private static string NormalizePath(string? path)
    {
        string p = (path ?? "").Trim().Replace('\\', '/');
        if (p.Length == 0) return "/";
        if (p[0] != '/') p = "/" + p;
        while (p.Contains("//", StringComparison.Ordinal)) p = p.Replace("//", "/");
        while (p.Length > 1 && p.EndsWith("/", StringComparison.Ordinal)) p = p.Substring(0, p.Length - 1);
        return p;
    }

    private static string ParentOf(string path)
    {
        if (path == "/") return "/";
        int slash = path.LastIndexOf('/');
        return slash <= 0 ? "/" : path.Substring(0, slash);
    }

    /// <summary>读一个目录。path 为设备绝对路径；根域不可用时只可能读到媒体区。</summary>
    private async Task LoadFilesAsync(string path)
    {
        if (_loadingFiles) return;

        string? udid = _udid;
        if (string.IsNullOrEmpty(udid)) { SetFileStatus(L.T("DataManager.M:SetStatus.4712ecc2", "未连接设备")); return; }

        string target = NormalizePath(path);
        _loadingFiles = true;
        SetFileStatus(L.T("DataManager.M:SetFileStatus.4da114e3", "正在读取目录…"));

        try
        {
            var result = await Task.Run(() => DeviceFileSystem.List(udid, target, _fileRequireRoot));
            if (!result.Ok)
            {
                SetFileStatus(result.Error);
                if (_fileEntries.Count == 0) ShowFileEmpty(result.Error);
                return;
            }

            _fileRoot = result.Root;
            _filePath = target;
            if (_filePathBox != null) _filePathBox.Text = target;

            _fileEntries.Clear();
            foreach (var entry in result.Entries) _fileEntries.Add(entry);

            if (_fileList != null) _fileList.SelectedItems.Clear();
            UpdateFileSelectionText();

            if (result.Entries.Count == 0) ShowFileEmpty(L.T("DataManager.M:ShowFileEmpty.081fe32d", "这个目录是空的"));
            else if (_fileEmpty != null) _fileEmpty.Visibility = Visibility.Collapsed;

            string count = result.Truncated
                ? L.F("DataManager.F.aafede82", "目录太大，仅列出前 {0} 项", "", DeviceFileSystem.MaxEntries)
                : L.F("CloudCheck.F.75a68a39", "{0} 项", "", result.Entries.Count);

            // 读不受限，写与删按档位加确认：系统分区 / 关键数据区删除时要逐字输入 YESyes
            string hint = DeviceWriteGuard.Check(target) switch
            {
                WriteVerdict.Critical => "，系统分区：写入与删除都要确认",
                WriteVerdict.Protected => "，关键数据区：写入与删除都要确认",
                _ => "",
            };
            SetFileStatus(count + hint);
        }
        catch (Exception ex)
        {
            SetFileStatus("读取失败：" + ex.Message);
            App.Log("读取设备目录失败: " + ex.Message);
        }
        finally { _loadingFiles = false; }
    }

    private void ShowFileEmpty(string text)
    {
        if (_fileEmpty == null) return;
        _fileEmpty.Text = text;
        _fileEmpty.Visibility = Visibility.Visible;
    }

    private void FileList_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateFileSelectionText();

    private void UpdateFileSelectionText()
    {
        if (_fileSelectionText == null || _fileList == null) return;
        int count = _fileList.SelectedItems.OfType<DeviceFileEntry>().Count();
        _fileSelectionText.Text = count > 0 ? L.F("DataManager.F.8d150ca0", "已选 {0} 项", "", count) : "";
    }

    private async void FileList_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if ((e.OriginalSource as FrameworkElement)?.DataContext is not DeviceFileEntry entry) return;

        if (entry.IsDir) await LoadFilesAsync(entry.Path);
        else await OpenDeviceFileAsync(entry);
    }

    /// <summary>双击文件：落到本机临时目录后交给系统默认程序打开。</summary>
    private async Task OpenDeviceFileAsync(DeviceFileEntry entry)
    {
        string? udid = _udid;
        if (string.IsNullOrEmpty(udid)) return;

        string folder = Path.Combine(Path.GetTempPath(), "iMag-open", DateTime.Now.ToString("yyyyMMdd-HHmmss"));
        string local = UniquePath(folder, entry.Name);

        SetFileStatus("正在打开 " + entry.Name + "…");
        try
        {
            var result = await Task.Run(() => DeviceFileSystem.Download(udid, entry.Path, local));
            if (!result.Ok) { SetFileStatus(result.Error); return; }

            var file = await StorageFile.GetFileFromPathAsync(local);
            bool opened = await Windows.System.Launcher.LaunchFileAsync(file);
            SetFileStatus(opened ? "" : "已下载到 " + local + "（系统里没有能打开它的程序）");
        }
        catch (Exception ex)
        {
            SetFileStatus("已下载到 " + local + "，但无法打开：" + ex.Message);
        }
    }

    private async void FileUp_Click(object sender, RoutedEventArgs e)
    {
        if (!_fileRequireRoot &&
            DeviceWriteGuard.Canonical(_filePath) == DeviceWriteGuard.Canonical(DeviceFileSystem.MediaRoot))
        {
            SetFileStatus(L.T("DataManager.M:SetFileStatus.f0673d93", "已经在媒体目录顶层"));
            return;
        }
        if (_filePath == "/") { SetFileStatus(L.T("DataManager.M:SetFileStatus.8d0e008d", "已经在根目录")); return; }
        await LoadFilesAsync(ParentOf(_filePath));
    }

    private async void FileGo_Click(object sender, RoutedEventArgs e)
        => await LoadFilesAsync(_filePathBox?.Text ?? "/");

    private async void FilePathBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != Windows.System.VirtualKey.Enter) return;
        e.Handled = true;
        await LoadFilesAsync(_filePathBox?.Text ?? "/");
    }

    private async void FileRefresh_Click(object sender, RoutedEventArgs e) => await LoadFilesAsync(_filePath);

    private async void FileUpload_Click(object sender, RoutedEventArgs e)
    {
        string? udid = _udid;
        if (string.IsNullOrEmpty(udid)) { SetFileStatus(L.T("DataManager.M:SetStatus.4712ecc2", "未连接设备")); return; }

        try
        {
            var picker = new FileOpenPicker();
            picker.FileTypeFilter.Add("*");
            AttachPicker(picker);

            var files = await picker.PickMultipleFilesAsync();
            if (files == null || files.Count == 0) return;

            string list = string.Join("\n", files.Take(8).Select(f => f.Name))
                        + (files.Count > 8 ? L.F("DataManager.F.069afab7", "\n… 等 {0} 个", "", files.Count) : "");
            if (!await ConfirmWriteAsync("上传文件",
                    $"将把 {files.Count} 个文件上传到这台设备：\n{_filePath}\n\n{list}",
                    DeviceWriteGuard.Check(_filePath))) return;

            int ok = 0, failed = 0;
            foreach (var file in files)
            {
                SetFileStatus(L.F("DataManager.F.3e78c4e3", "正在上传 {0}/{1}：{2}", "", ok + failed + 1, files.Count, file.Name));
                var result = await Task.Run(() => DeviceFileSystem.Upload(udid, file.Path, _filePath, _fileRoot));
                if (result.Ok) ok++; else failed++;
            }

            SetFileStatus(failed == 0
                ? L.F("DataManager.F.6f8628d2", "已上传 {0} 个文件到 {1}", "", ok, _filePath)
                : L.F("DataManager.F.b836841c", "上传完成：成功 {0}，失败 {1}", "", ok, failed));

            await LoadFilesAsync(_filePath);
        }
        catch (Exception ex) { SetFileStatus("上传失败：" + ex.Message); }
    }

    private async void FileDownload_Click(object sender, RoutedEventArgs e)
    {
        string? udid = _udid;
        if (string.IsNullOrEmpty(udid)) { SetFileStatus(L.T("DataManager.M:SetStatus.4712ecc2", "未连接设备")); return; }

        var selected = _fileList?.SelectedItems.OfType<DeviceFileEntry>().ToList() ?? new List<DeviceFileEntry>();
        if (selected.Count == 0) { SetFileStatus(L.T("DataManager.M:SetFileStatus.888b994b", "请先选择要下载的项目")); return; }

        try
        {
            var picker = new FolderPicker();
            picker.FileTypeFilter.Add("*");
            AttachPicker(picker);
            var folder = await picker.PickSingleFolderAsync();
            if (folder == null) return;

            int ok = 0, failed = 0;
            foreach (var entry in selected)
            {
                if (entry.IsDir)
                {
                    SetFileStatus("正在下载文件夹 " + entry.Name + "…");
                    var (a, b) = await DownloadFolderAsync(udid, entry.Path, Path.Combine(folder.Path, entry.Name));
                    ok += a; failed += b;
                    continue;
                }

                SetFileStatus("正在下载 " + entry.Name + "…");
                string target = UniquePath(folder.Path, entry.Name);
                var result = await Task.Run(() => DeviceFileSystem.Download(udid, entry.Path, target));
                if (result.Ok) ok++; else { failed++; try { File.Delete(target); } catch { } }
            }

            SetFileStatus(failed == 0
                ? L.F("DataManager.F.32fef172", "已下载 {0} 个文件到 {1}", "", ok, folder.Path)
                : L.F("DataManager.F.cab7a12c", "下载完成：成功 {0}，失败 {1}（目标：{2}）", "", ok, failed, folder.Path));
        }
        catch (Exception ex) { SetFileStatus("下载失败：" + ex.Message); }
    }

    /// <summary>递归下载一个目录。返回（成功数，失败数）。</summary>
    private async Task<(int Ok, int Failed)> DownloadFolderAsync(string udid, string remoteDir, string localDir)
    {
        int ok = 0, failed = 0;
        try
        {
            var listing = await Task.Run(() => DeviceFileSystem.List(udid, remoteDir, _fileRoot));
            if (!listing.Ok) return (0, 1);

            foreach (var entry in listing.Entries)
            {
                if (ok + failed >= 2000) { failed++; break; }

                string target = Path.Combine(localDir, entry.Name);
                if (entry.IsDir)
                {
                    var (a, b) = await DownloadFolderAsync(udid, entry.Path, target);
                    ok += a; failed += b;
                    continue;
                }

                var result = await Task.Run(() => DeviceFileSystem.Download(udid, entry.Path, target));
                if (result.Ok) ok++; else failed++;
            }
        }
        catch { failed++; }
        return (ok, failed);
    }

    private async void FileNewFolder_Click(object sender, RoutedEventArgs e)
    {
        string? udid = _udid;
        if (string.IsNullOrEmpty(udid)) { SetFileStatus(L.T("DataManager.M:SetStatus.4712ecc2", "未连接设备")); return; }

        string? name = await PromptTextAsync(L.T("DataManager.M:PromptTextAsync.cf18a7e8", "新建文件夹"), "目录名（建在 " + _filePath + " 下）", "新建文件夹");
        if (string.IsNullOrEmpty(name)) return;
        if (name.Contains('/') || name.Contains('\\')) { SetFileStatus(L.T("DataManager.M:SetFileStatus.ecd7f317", "目录名不能包含 / 或 \\")); return; }

        string target = _filePath == "/" ? "/" + name : _filePath + "/" + name;
        if (!await ConfirmWriteAsync("新建文件夹", "将在这台设备上新建文件夹：\n" + target,
                DeviceWriteGuard.Check(target))) return;

        var result = await Task.Run(() => DeviceFileSystem.CreateFolder(udid, target));
        SetFileStatus(result.Ok ? "已创建 " + target : result.Error);
        if (result.Ok) await LoadFilesAsync(_filePath);
    }

    private async void FileRename_Click(object sender, RoutedEventArgs e)
    {
        string? udid = _udid;
        if (string.IsNullOrEmpty(udid)) { SetFileStatus(L.T("DataManager.M:SetStatus.4712ecc2", "未连接设备")); return; }

        var entry = _fileList?.SelectedItems.OfType<DeviceFileEntry>().FirstOrDefault();
        if (entry == null) { SetFileStatus(L.T("DataManager.M:SetFileStatus.cc467ebc", "请先选择一个项目")); return; }

        string? name = await PromptTextAsync(L.T("DataManager.M:PromptTextAsync.26595739", "重命名"), "新的名字", entry.Name);
        if (string.IsNullOrEmpty(name) || name == entry.Name) return;
        if (name.Contains('/') || name.Contains('\\')) { SetFileStatus(L.T("DataManager.M:SetFileStatus.d13833b3", "名字不能包含 / 或 \\")); return; }

        string parent = ParentOf(entry.Path);
        string target = parent == "/" ? "/" + name : parent + "/" + name;
        if (!await ConfirmWriteAsync("重命名",
                $"将把这个项目改名：\n{entry.Path}\n→ {target}",
                DeviceWriteGuard.Check(entry.Path))) return;

        var result = await Task.Run(() => DeviceFileSystem.Rename(udid, entry.Path, target));
        SetFileStatus(result.Ok ? "已重命名为 " + name : result.Error);
        if (result.Ok) await LoadFilesAsync(_filePath);
    }

    private async void FileDelete_Click(object sender, RoutedEventArgs e)
    {
        string? udid = _udid;
        if (string.IsNullOrEmpty(udid)) { SetFileStatus(L.T("DataManager.M:SetStatus.4712ecc2", "未连接设备")); return; }

        var selected = _fileList?.SelectedItems.OfType<DeviceFileEntry>().ToList() ?? new List<DeviceFileEntry>();
        if (selected.Count == 0) { SetFileStatus(L.T("DataManager.M:SetFileStatus.1cca7acd", "请先选择要删除的项目")); return; }

        // 根目录本身永远不删（连输入 YESyes 也不行）
        var rootEntry = selected.FirstOrDefault(s => DeviceWriteGuard.IsUndeletableRoot(s.Path));
        if (rootEntry != null)
        {
            SetFileStatus("不能删除这个目录本身：" + rootEntry.Path);
            return;
        }

        // 回收站里的项目再删就是永久删除
        bool permanent = selected.All(s => DeviceFileSystem.IsInTrash(s.Path));

        // 档位只看「要进回收站」的项目：回收站里的再删本来就没有回头路
        var outside = selected.Where(s => !DeviceFileSystem.IsInTrash(s.Path)).ToList();
        bool needsTyped = outside.Any(s => DeviceWriteGuard.NeedsTypedConfirm(s.Path));
        bool system = outside.Any(s => DeviceWriteGuard.Check(s.Path) == WriteVerdict.Critical);
        bool careful = outside.Any(s => DeviceWriteGuard.Check(s.Path) == WriteVerdict.Protected);

        string preview = string.Join("\n", selected.Take(12).Select(s => s.Name))
                       + (selected.Count > 12 ? L.F("DataManager.F.069afab7", "\n… 等 {0} 个", "", selected.Count) : "");

        // 第一次确认：先说清去处
        var first = new StackPanel { Spacing = 8 };
        first.Children.Add(new TextBlock
        {
            Text = permanent
                ? L.F("DataManager.F.78759a56", "将永久删除回收站里的 {0} 个项目，删除后无法恢复：\n{1}", "", selected.Count, preview)
                : L.F("DataManager.F.eac7eef2", "将把 {0} 个项目移到这台设备的回收站，之后还能一键复原：\n{1}\n\n", "", selected.Count, preview)
                  + L.F("DataManager.F.4d09bef7", "回收站位置：{0}（每批一个时间戳目录，不覆盖旧的）", "", DeviceFileSystem.TrashRoot),
            TextWrapping = TextWrapping.Wrap,
        });
        if (system || careful)
        {
            first.Children.Add(new TextBlock
            {
                Text = system
                    ? "其中包含系统分区的文件，删错会让设备无法正常启动。"
                    : "其中包含关键数据区（dpkg 数据库、钥匙串、短信库这类）的文件，删错会丢数据。",
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12,
                Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.OrangeRed),
            });
        }

        var dialog = new AppDialogContent
        {
            RequestedTheme = Helpers.ThemeHelper.DialogTheme(),
            Title = permanent ? "永久删除（回收站）" : "删除设备上的文件",
            Content = first,
            PrimaryButtonText = L.T("DataManager.PrimaryButtonText.00416f22", "继续"),
            CloseButtonText = L.T("ActivationDialog.CloseButtonText.002b540a", "取消"),
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = this.XamlRoot,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        // 第二次确认：关键系统位置要逐字输入 YESyes，输入正确前主按钮是禁用的
        if (!await ConfirmDeleteAsync(selected.Count, permanent, needsTyped)) return;

        SetFileStatus(permanent ? "正在永久删除…" : "正在移入回收站…");

        var paths = selected.Select(s => s.Path).ToList();
        string trash = "";
        var result = await Task.Run(() =>
        {
            var r = DeviceFileSystem.Delete(udid, paths, out string folder, needsTyped);
            trash = folder;
            return r;
        });

        SetFileStatus(result.Ok
            ? (permanent
                ? L.F("DataManager.F.febd498c", "已永久删除 {0} 项", "", selected.Count)
                : L.F("DataManager.F.3b921238", "已移入回收站 {0}（{1} 项）", "", trash, selected.Count))
            : result.Error);

        await LoadFilesAsync(_filePath);
    }

    /// <summary>一键复原：把回收站里的项目按记录全部搬回原位置。</summary>
    private async void FileRestore_Click(object sender, RoutedEventArgs e)
    {
        string? udid = _udid;
        if (string.IsNullOrEmpty(udid)) { SetFileStatus(L.T("DataManager.M:SetStatus.4712ecc2", "未连接设备")); return; }

        try
        {
            var listing = await Task.Run(() => DeviceFileSystem.List(udid, DeviceFileSystem.TrashRoot, false));
            if (!listing.Ok) { SetFileStatus(listing.Error); return; }

            var batches = listing.Entries.Where(x => x.IsDir).ToList();
            if (batches.Count == 0) { SetFileStatus(L.T("DataManager.M:SetFileStatus.ac71da4f", "回收站里没有可复原的项目")); return; }

            if (!await ConfirmWriteAsync("撤销删除",
                    $"将把回收站里的 {batches.Count} 批删除记录搬回原位置。\n\n"
                    + "原位置已有同名文件时不会覆盖：复原的那份会加上「恢复 N」编号，两份都留着。",
                    WriteVerdict.Allowed)) return;

            SetFileStatus(L.T("DataManager.M:SetFileStatus.ca399c83", "正在复原…"));
            var result = await Task.Run(() => DeviceFileSystem.RestoreAll(udid));
            SetFileStatus(result.Ok
                ? L.F("DataManager.F.72340221", "已复原 {0} 项", "", result.Restored) + (result.Failed > 0 ? L.F("DataManager.F.37fb2d46", "，{0} 项未能复原", "", result.Failed) : "")
                : result.Error);

            await LoadFilesAsync(_filePath);
        }
        catch (Exception ex) { SetFileStatus("复原失败：" + ex.Message); }
    }

    /// <summary>跳到设备回收站（不存在就先建出来）。</summary>
    private async void FileTrash_Click(object sender, RoutedEventArgs e)
    {
        string? udid = _udid;
        if (string.IsNullOrEmpty(udid)) { SetFileStatus(L.T("DataManager.M:SetStatus.4712ecc2", "未连接设备")); return; }

        var created = await Task.Run(() => DeviceFileSystem.EnsureTrash(udid));
        if (!created.Ok) { SetFileStatus(created.Error); return; }

        await LoadFilesAsync(DeviceFileSystem.TrashRoot);
    }

    /// <summary>清空回收站（永久删除，两道确认）。</summary>
    private async void FileEmptyTrash_Click(object sender, RoutedEventArgs e)
    {
        string? udid = _udid;
        if (string.IsNullOrEmpty(udid)) { SetFileStatus(L.T("DataManager.M:SetStatus.4712ecc2", "未连接设备")); return; }

        var first = new AppDialogContent
        {
            RequestedTheme = Helpers.ThemeHelper.DialogTheme(),
            Title = L.T("DataManager.Title.bc63a4bc", "清空回收站"),
            Content = L.F("DataManager.F.394760bd", "将永久删除回收站里的全部内容（{0}），删除后无法恢复。", "", DeviceFileSystem.TrashRoot),
            PrimaryButtonText = L.T("DataManager.PrimaryButtonText.00416f22", "继续"),
            CloseButtonText = L.T("ActivationDialog.CloseButtonText.002b540a", "取消"),
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = this.XamlRoot,
        };
        if (await first.ShowAsync() != ContentDialogResult.Primary) return;

        var second = new AppDialogContent
        {
            RequestedTheme = Helpers.ThemeHelper.DialogTheme(),
            Title = L.T("DataManager.Title.c994361c", "再确认一次"),
            Content = L.T("DataManager.Content.df0decfb", "确认清空回收站？这一步不可撤销。"),
            PrimaryButtonText = L.T("DataManager.PrimaryButtonText.47e79c67", "确认清空"),
            CloseButtonText = L.T("ActivationDialog.CloseButtonText.002b540a", "取消"),
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = this.XamlRoot,
        };
        if (await second.ShowAsync() != ContentDialogResult.Primary) return;

        SetFileStatus(L.T("DataManager.M:SetFileStatus.097a6283", "正在清空回收站…"));
        var result = await Task.Run(() => DeviceFileSystem.EmptyTrash(udid));
        SetFileStatus(result.Ok ? "回收站已清空" : result.Error);

        if (DeviceFileSystem.IsInTrash(_filePath) || _filePath == DeviceFileSystem.TrashRoot)
            await LoadFilesAsync(DeviceFileSystem.TrashRoot);
        else
            await LoadFilesAsync(_filePath);
    }

    /// <summary>
    /// 写入类操作（上传 / 新建 / 改名）的统一确认。
    /// 写系统分区不会当场把设备变砖，但也要说清后果 —— 这是「写入需要二次确认」的那一道。
    /// </summary>
    private async Task<bool> ConfirmWriteAsync(string title, string message, WriteVerdict verdict)
    {
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap });

        string? warn = verdict switch
        {
            WriteVerdict.Critical => "目标是系统分区，写错会让设备无法正常启动。",
            WriteVerdict.Protected => "目标是关键数据区，写错可能丢掉设备上的数据。",
            _ => null,
        };
        if (warn != null)
        {
            panel.Children.Add(new TextBlock
            {
                Text = warn,
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12,
                Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.OrangeRed),
            });
        }

        var dialog = new AppDialogContent
        {
            RequestedTheme = Helpers.ThemeHelper.DialogTheme(),
            Title = title,
            Content = panel,
            PrimaryButtonText = L.T("DataManager.PrimaryButtonText.003e2bee", "确认"),
            CloseButtonText = L.T("ActivationDialog.CloseButtonText.002b540a", "取消"),
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = this.XamlRoot,
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    /// <summary>
    /// 删除的第二道确认。系统分区 / 关键数据区要逐字输入 YESyes，输入正确前主按钮是禁用的。
    /// 删掉的项目一律进回收站，所以「可以复原」是真的。
    /// </summary>
    private async Task<bool> ConfirmDeleteAsync(int count, bool permanent, bool needsTyped)
    {
        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(new TextBlock
        {
            Text = permanent
                ? L.F("DataManager.F.b78efe82", "确认永久删除这 {0} 个项目？删除后无法恢复。", "", count)
                : L.F("DataManager.F.384477a0", "确认把这 {0} 个项目移出原位置、放进设备回收站？", "", count),
            TextWrapping = TextWrapping.Wrap,
        });

        if (needsTyped)
        {
            panel.Children.Add(new TextBlock
            {
                Text = L.T("DataManager.Text.3575b006", "这里属于关键系统位置，删除后导致的问题后果自负。"),
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12,
                Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.OrangeRed),
            });

            panel.Children.Add(new TextBlock
            {
                Text = L.F("DataManager.F.58b2af8e", "确认请逐字输入 {0}", "", DeviceWriteGuard.TypedConfirmWord)
                     + "（前半大写、后半小写，区分大小写）。",
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12,
            });
        }

        TextBox? box = null;
        if (needsTyped)
        {
            box = new TextBox
            {
                PlaceholderText = DeviceWriteGuard.TypedConfirmWord,
                FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Consolas"),
            };
            panel.Children.Add(box);
        }

        var dialog = new AppDialogContent
        {
            RequestedTheme = Helpers.ThemeHelper.DialogTheme(),
            Title = needsTyped ? "删除关键系统文件（危险）" : "再确认一次",
            Content = panel,
            PrimaryButtonText = permanent ? "永久删除" : "确认删除",
            CloseButtonText = L.T("ActivationDialog.CloseButtonText.002b540a", "取消"),
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = this.XamlRoot,
        };

        if (box != null)
        {
            dialog.IsPrimaryButtonEnabled = false;
            box.TextChanged += (s, e) =>
                dialog.IsPrimaryButtonEnabled =
                    string.Equals((box.Text ?? "").Trim(), DeviceWriteGuard.TypedConfirmWord, StringComparison.Ordinal);
        }

        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    /// <summary>输入一行文本的弹窗（新建目录 / 重命名共用）。</summary>
    private async Task<string?> PromptTextAsync(string title, string label, string initial)
    {
        var box = new TextBox { Text = initial ?? "", SelectionStart = (initial ?? "").Length };
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(box);

        var dialog = new AppDialogContent
        {
            RequestedTheme = Helpers.ThemeHelper.DialogTheme(),
            Title = title,
            Content = panel,
            PrimaryButtonText = L.T("DataManager.PrimaryButtonText.003dfbe4", "确定"),
            CloseButtonText = L.T("ActivationDialog.CloseButtonText.002b540a", "取消"),
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = this.XamlRoot,
        };

        return await dialog.ShowAsync() == ContentDialogResult.Primary ? (box.Text ?? "").Trim() : null;
    }

    private void AttachPicker(object picker)
    {
        try
        {
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);
            WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
        }
        catch (Exception ex) { App.Log("初始化文件选择器失败（忽略）: " + ex.Message); }
    }
}
