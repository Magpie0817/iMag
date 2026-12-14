using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using iMag.Services;

namespace iMag.Pages;

/// <summary>固件浏览列表里的一行。</summary>
public sealed class CatalogRow : INotifyPropertyChanged
{
    public IpswFirmware Firmware { get; init; } = default!;

    public string VersionText => Firmware.VersionText;
    public string BuildId => Firmware.BuildId;
    public string FileName => Firmware.FileName;
    public string SizeText => Firmware.SizeText;

    /// <summary>签名状态：E73E = 对勾，E711 = 叉。</summary>
    public string SignGlyph => Firmware.Signed ? "\uE73E" : "\uE711";
    public string SignText => Firmware.Signed ? "可刷机" : "已停签";
    public Brush SignBrush => new SolidColorBrush(Firmware.Signed ? Colors.SeaGreen : Colors.IndianRed);

    private bool _canDownload = true;
    public bool CanDownload
    {
        get => _canDownload;
        set { if (_canDownload != value) { _canDownload = value; OnChanged(nameof(CanDownload)); } }
    }

    private string _downloadText = "下载";
    public string DownloadText
    {
        get => _downloadText;
        set { if (_downloadText != value) { _downloadText = value; OnChanged(nameof(DownloadText)); } }
    }

    private Brush _stateBrush = new SolidColorBrush(Colors.Gray);
    public Brush StateBrush
    {
        get => _stateBrush;
        set { if (!ReferenceEquals(_stateBrush, value)) { _stateBrush = value; OnChanged(nameof(StateBrush)); } }
    }

    public string? LocalPath { get; set; }
    public bool IsReady => LocalPath != null && File.Exists(LocalPath);

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnChanged(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>
/// 固件下载（通用）：选设备类型 → 选型号 → 拉取该机型全部 IPSW（含 beta），
/// 列表里用绿色对勾 / 红色叉标出是否仍被 Apple 签名，可直接下载。
/// 下载任务统一在「下载任务」页（多任务 / 边栏「下载」入口）查看。
/// </summary>
public sealed partial class FirmwareBrowserPage : Page, IMultiTaskHosted
{
    private readonly ObservableCollection<CatalogRow> _rows = new();     // 当前显示（已过滤）
    private readonly List<CatalogRow> _allRows = new();                  // 全量
    private bool _ready;                                                 // 控件初始化完成
    private readonly Dictionary<string, (string ProductType, string Name)> _models = new();

    private string? _productType;

    /// <summary>加载代次：切机型时自增，旧请求回来发现代次不符就丢弃（避免慢请求覆盖新列表）。</summary>
    private int _loadGen;

    /// <summary>程序内改选中项时置位，屏蔽两个 SelectionChanged，避免中途触发多余加载。</summary>
    private bool _suppressSelection;

    /// <summary>是否由多任务页承载。</summary>
    public bool IsMultiTaskHosted { get; set; }

    public FirmwareBrowserPage()
    {
        this.InitializeComponent();
        Helpers.OfflineOverlay.Attach(this);
        FwList.ItemsSource = _rows;

        // 构造期只把下拉框摆好，不发起网络请求（真正加载在 Loaded 里按设备定位后触发）
        _suppressSelection = true;
        try
        {
            CmbKind.SelectedIndex = 0;     // 默认 iPhone
            CmbChannel.SelectedIndex = 0;  // 全部版本
            CmbSign.SelectedIndex = 0;     // 全部签名状态
        }
        finally { _suppressSelection = false; }

        _ready = true;
        Helpers.PageLayout.FitToWindow(this);
        this.Loaded += OnFirstLoaded;
    }

    private bool _autoPicked;

    private void OnFirstLoaded(object sender, RoutedEventArgs e)
    {
        Helpers.AnimationHelper.FadeIn(this, AppSettings.Instance.ReduceEffects);
        if (_autoPicked) return;
        _autoPicked = true;
        _ = InitAsync();
    }

    /// <summary>先尝试跟随当前连接的设备，拿不到就加载下拉框里默认那一款。</summary>
    private async Task InitAsync()
    {
        // 设备识别期间先给个提示，避免闪一下下拉框默认项（iPhone 初代）的空白列表
        if (!string.IsNullOrWhiteSpace(App.SelectedDeviceUdid))
        {
            EmptyHint.Text = "正在识别当前设备…";
            EmptyHint.Visibility = Visibility.Visible;
        }

        if (await TrySelectConnectedDeviceAsync()) return;

        if (CmbModel.SelectedItem is string text && _models.TryGetValue(text, out var m))
        {
            _productType = m.ProductType;
            await LoadAsync();
        }
        else if (string.IsNullOrWhiteSpace(_productType))
        {
            EmptyHint.Text = "请选择设备类型与型号";
            EmptyHint.Visibility = Visibility.Visible;
        }
    }

    /// <summary>有设备连接时，自动定位到该设备的机型（跟随设备切换器）。返回是否改动了选择。</summary>
    private async Task<bool> TrySelectConnectedDeviceAsync()
    {
        try
        {
            var udid = App.SelectedDeviceUdid;
            if (string.IsNullOrWhiteSpace(udid)) return false;

            var pt = await Task.Run(() =>
            {
                try { return new LibiMobileDeviceService().GetDeviceDetails(udid)?.ProductType; }
                catch { return null; }
            });

            if (string.IsNullOrWhiteSpace(pt)) return false;
            SelectProductType(pt!);
            return true;
        }
        catch (Exception ex) { App.Log("自动选择设备机型失败（忽略）: " + ex.Message); return false; }
    }

    /// <summary>按 ProductType 选中设备类型与型号，最后只发起一次加载。</summary>
    private void SelectProductType(string productType)
    {
        int kind = productType.StartsWith("iPad", StringComparison.OrdinalIgnoreCase) ? 1
                 : productType.StartsWith("iPod", StringComparison.OrdinalIgnoreCase) ? 2
                 : 0;

        _suppressSelection = true;
        try
        {
            if (CmbKind.SelectedIndex != kind) CmbKind.SelectedIndex = kind;   // 重建型号列表

            foreach (var kv in _models)
            {
                if (kv.Value.ProductType.Equals(productType, StringComparison.OrdinalIgnoreCase))
                {
                    CmbModel.SelectedItem = kv.Key;
                    break;
                }
            }
        }
        finally { _suppressSelection = false; }

        // 内置表里没有这个机型（新设备）：直接用它本身去拉固件
        if (!string.Equals(_productType, productType, StringComparison.OrdinalIgnoreCase))
        {
            if (!_models.Values.Any(v => v.ProductType.Equals(productType, StringComparison.OrdinalIgnoreCase)))
                StatusText.Text = L.F("FirmwareBrowser.F.0f043417", "内置表里没有 {0} 的名称，已直接按该标识查询固件。", "", productType);
        }

        _productType = productType;
        _ = LoadAsync();
    }

    // ---- 型号列表 ----

    private void CmbKind_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (FwList == null) return;

        bool suppressed = _suppressSelection;

        var prefix = CmbKind.SelectedIndex switch
        {
            1 => "iPad",
            2 => "iPod",
            _ => "iPhone"
        };

        _models.Clear();
        var items = DeviceModelMap.All()
            .Where(x => x.ProductType.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .OrderBy(x => x.Name, StringComparer.CurrentCulture)
            .ThenBy(x => x.ProductType, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var display = new List<string>();
        foreach (var (pt, name) in items)
        {
            var text = $"{name}（{pt}）";
            _models[text] = (pt, name);
            display.Add(text);
        }

        bool outer = _suppressSelection;
        _suppressSelection = true;
        try
        {
            CmbModel.ItemsSource = display;
            CmbModel.SelectedIndex = display.Count > 0 ? 0 : -1;   // 不触发加载
        }
        finally { _suppressSelection = outer; }

        if (display.Count == 0)
        {
            _rows.Clear();
            _allRows.Clear();
            _productType = null;
            EmptyHint.Text = "该类型下没有可用机型";
            EmptyHint.Visibility = Visibility.Visible;
            StatusText.Text = "";
            return;
        }

        // 构造期、或由 SelectProductType 内部驱动时，不在这里发请求
        if (!_ready || suppressed) return;

        // 用户手动切换设备类型：加载该类型第一款
        _productType = _models[display[0]].ProductType;
        _ = LoadAsync();
    }

    private void CmbModel_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSelection) return;
        if (CmbModel.SelectedItem is not string text || !_models.TryGetValue(text, out var m)) return;
        if (_productType == m.ProductType && _rows.Count > 0) return;

        _productType = m.ProductType;
        _ = LoadAsync();
    }

    private void Refresh_Click(object sender, RoutedEventArgs e) => _ = LoadAsync();

    /// <summary>版本类型 / 签名状态两个筛选。</summary>
    private void Filter_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready) return;
        ApplyFilter();
    }

    private void ApplyFilter()
    {
        IEnumerable<CatalogRow> q = _allRows;

        // 版本类型：0 全部 / 1 仅正式版 / 2 仅 beta
        if (CmbChannel.SelectedIndex == 1) q = q.Where(r => !r.Firmware.IsBeta);
        else if (CmbChannel.SelectedIndex == 2) q = q.Where(r => r.Firmware.IsBeta);

        // 签名状态：0 全部 / 1 可刷机 / 2 已停签
        if (CmbSign.SelectedIndex == 1) q = q.Where(r => r.Firmware.Signed);
        else if (CmbSign.SelectedIndex == 2) q = q.Where(r => !r.Firmware.Signed);

        var list = q.ToList();

        _rows.Clear();
        foreach (var r in list) _rows.Add(r);

        bool empty = _rows.Count == 0;
        EmptyHint.Text = _allRows.Count == 0 ? "没有获取到固件" : "当前筛选条件下没有固件";
        EmptyHint.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;

        if (_allRows.Count == 0) return;
        int signed = _allRows.Count(r => r.Firmware.Signed);
        StatusText.Text = L.F("FirmwareBrowser.F.52efc046", "{0}：共 {1} 个固件（可刷机 {2} 个）　当前显示 {3} 个", "", _productType, _allRows.Count, signed, _rows.Count);
    }

    // ---- 拉取固件 ----

    private async Task LoadAsync()
    {
        if (string.IsNullOrWhiteSpace(_productType)) return;

        var pt = _productType!;
        int gen = ++_loadGen;                 // 让仍在路上的旧请求作废

        // 封禁态：IpswService 会返回空列表，若照常走下去只会显示「暂无固件」，
        // 用户会误以为服务器没数据。这里直接给出封禁原因，同时让旧请求作废。
        if (!OnlineGate.Allowed)
        {
            _rows.Clear();
            _allRows.Clear();
            EmptyHint.Text = OnlineGate.BlockedMessage;
            EmptyHint.Visibility = Visibility.Visible;
            StatusText.Text = "在线功能已停用";
            RefreshBtn.IsEnabled = true;
            return;
        }

        RefreshBtn.IsEnabled = false;
        _rows.Clear();                        // 立刻清掉上一款机型的列表，避免看起来像"没更新"
        _allRows.Clear();
        EmptyHint.Text = "正在获取固件列表…";
        EmptyHint.Visibility = Visibility.Visible;
        StatusText.Text = L.F("FirmwareBrowser.F.0bec5e1a", "正在获取 {0} 的固件…", "", pt);

        try
        {
            var list = await IpswService.GetFirmwaresAsync(pt, AppSettings.Instance.FirmwareIncludeBetaHub);
            if (gen != _loadGen) return;      // 期间已切到别的机型，丢弃本次结果

            _allRows.Clear();
            foreach (var fw in list)
            {
                var row = new CatalogRow { Firmware = fw };
                var local = Path.Combine(FirmwarePaths.DownloadDir, fw.FileName);
                if (File.Exists(local))
                {
                    row.LocalPath = local;
                    row.DownloadText = "已下载";
                    row.CanDownload = false;
                }
                _allRows.Add(row);
            }

            ApplyFilter();
        }
        catch (Exception ex)
        {
            if (gen != _loadGen) return;
            EmptyHint.Text = "获取固件失败";
            EmptyHint.Visibility = Visibility.Visible;
            App.Log("获取固件列表失败: " + ex.Message);
            StatusText.Text = "获取失败，请稍后重试。";
        }
        finally
        {
            if (gen == _loadGen) RefreshBtn.IsEnabled = true;
        }
    }

    // ---- 下载 ----

    private void Download_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.DataContext is not CatalogRow row) return;
        if (!row.CanDownload) return;      // 连点保护：已在下载 / 已完成的直接忽略

        var url = row.Firmware.Url;
        if (string.IsNullOrWhiteSpace(url)) return;

        row.CanDownload = false;           // 先禁用在建任务，避免双击创建两个

        Directory.CreateDirectory(FirmwarePaths.DownloadDir);
        var task = DownloadManager.Start(url, row.Firmware.FileName, FirmwarePaths.DownloadDir);
        row.DownloadText = "下载中";
        row.StateBrush = new SolidColorBrush(Colors.DodgerBlue);

        task.Finished += t => this.DispatcherQueue.TryEnqueue(() =>
        {
            if (t.State == DownloadState.Completed && File.Exists(t.TargetPath))
            {
                row.LocalPath = t.TargetPath;
                row.DownloadText = "已下载";
                row.CanDownload = false;
            }
            else
            {
                row.DownloadText = "下载";
                row.CanDownload = true;
            }
        });

        StatusText.Text = L.F("FirmwareBrowser.F.6de8ce10", "已加入下载队列：{0} | 可在下载任务页查看进度", "", row.FileName);
    }

    private void OpenDownloads_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (App.MainWindow is MainWindow mw) mw.OpenToolById("download");
        }
        catch (Exception ex) { App.Log("打开下载任务失败: " + ex.Message); }
    }
}
