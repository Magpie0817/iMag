using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using iMag.Services;
using System.Collections.Generic;

namespace iMag.Pages;

/// <summary>刷机列表中的一行固件。</summary>
public sealed class FirmwareRow : INotifyPropertyChanged
{
    public IpswFirmware Firmware { get; init; } = default!;

    public string VersionText => Firmware.VersionText;
    public string FileName => Firmware.FileName;
    public string SizeText => Firmware.SizeText;

    private string _stateText = "未下载";
    public string StateText
    {
        get => _stateText;
        set { if (_stateText != value) { _stateText = value; OnChanged(nameof(StateText)); } }
    }

    private Brush _stateBrush = new SolidColorBrush(Colors.Orange);
    public Brush StateBrush
    {
        get => _stateBrush;
        set { if (!ReferenceEquals(_stateBrush, value)) { _stateBrush = value; OnChanged(nameof(StateBrush)); } }
    }

    private bool _canDownload = true;
    public bool CanDownload
    {
        get => _canDownload;
        set { if (_canDownload != value) { _canDownload = value; OnChanged(nameof(CanDownload)); } }
    }

    /// <summary>本地已就绪的固件路径（已下载或已导入）。</summary>
    public string? LocalPath { get; set; }

    public bool IsReady => LocalPath != null && File.Exists(LocalPath);

    /// <summary>是否被选为「用于刷机的固件」。</summary>
    private bool _isSelected;
    public bool IsSelected
    {
        get => _isSelected;
        set { if (_isSelected != value) { _isSelected = value; OnChanged(nameof(IsSelected)); } }
    }

    /// <summary>任何固件都能被选中：未下载的会在点「立即刷机」时先下载。</summary>
    public bool IsPickable => true;

    public void RefreshPickable() => OnChanged(nameof(IsPickable));

    public string ComboText => $"{VersionText}，{FileName}";

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnChanged(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>
/// 刷机页（刷机升级 / 刷机降级 / 专业刷机共用）：
/// 拉取 ipsw.me 的签名固件列表 → 多线程下载 / 导入本地固件 → 调 idevicerestore 刷机，
/// 实时输出日志、显示已用时间，可随时停止（停止前警告设备会卡在恢复模式）。
/// </summary>
public sealed partial class FlashPage : Page
{
    // 保存目录由「设置 → 固件下载」决定（默认 D://iMag//Firmware，无 D 盘则 C://iMag//Firmware）
    private static string FirmwareDir => FirmwarePaths.DownloadDir;

    private readonly ObservableCollection<FirmwareRow> _rows = new();
    private readonly LibiMobileDeviceService _deviceService = new();
    private readonly RestoreService _restore = new();

    private string? _udid;
    private string? _productType;
    private bool _loadedOnce;
    private DispatcherQueueTimer? _elapsedTimer;
    private DispatcherQueueTimer? _fwTimer;  // 每秒刷新下载中行的百分比
    private readonly Stopwatch _watch = new();

    private readonly Dictionary<string, string> _modelOptions = new();   // "显示名（ProductType）" → ProductType
    private bool _modelsReady;
    private bool _suppressModelChanged;

    private FirmwareRow? _selectedRow;                                   // 当前选用哪个固件刷机
    private readonly Dictionary<FirmwareRow, DownloadTask> _pending = new();
    private DownloadTask? _waitTask;                                     // 「先下载再刷机」时正在等的任务
    private readonly List<string> _logLines = new();                     // 完整日志（供导出）

    public FlashPage()
    {
        this.InitializeComponent();
        FwList.ItemsSource = _rows;

        _restore.LogReceived += AppendLog;
        _restore.Finished += OnRestoreFinished;

        Helpers.PageLayout.FitToWindow(this);

        this.Loaded += (_, _) =>
        {
            if (!_loadedOnce) _ = OnLoadedAsync();
            StartFwTimer();
        };
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _udid = App.SelectedDeviceUdid;
        if (!_loadedOnce) _ = OnLoadedAsync();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        _elapsedTimer?.Stop();
    }

    /// <summary>由主窗口标题栏切换标签：Upgrade / Downgrade / Pro（当前三页共用同一实现）。</summary>
    public void SelectTab(string tag)
    {
        if (_restore.IsRunning) return;

        bool implemented = string.IsNullOrEmpty(tag) ||
                           tag.Equals("Upgrade", StringComparison.OrdinalIgnoreCase);

        ListHost.Visibility = implemented ? Visibility.Visible : Visibility.Collapsed;
        BottomPanel.Visibility = implemented ? Visibility.Visible : Visibility.Collapsed;
        NotImplementedPanel.Visibility = implemented ? Visibility.Collapsed : Visibility.Visible;

        if (!implemented)
        {
            var name = tag.Equals("Downgrade", StringComparison.OrdinalIgnoreCase) ? "刷机降级" : "专业刷机";
            NotImplementedText.Text = name + "（未完成）\n该功能尚未开发，敬请期待。";
            StatusText.Text = "";
        }
        else
        {
        }
    }

    // ---- 加载 ----

    // ---- 机型识别 / 固件列表 ----

    /// <summary>填「机型」下拉：全部内置机型，用于未信任 / 恢复 / DFU 模式下手动选择。</summary>
    private void InitModelCombo()
    {
        if (_modelsReady) return;
        _modelsReady = true;

        try
        {
            var all = DeviceModelMap.All()
                .OrderBy(x => x.Name, StringComparer.CurrentCulture)
                .ThenBy(x => x.ProductType, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var display = new List<string>();
            foreach (var (pt, name) in all)
            {
                var text = $"{name}（{pt}）";
                _modelOptions[text] = pt;
                display.Add(text);
            }

            _suppressModelChanged = true;
            CmbModel.ItemsSource = display;
            _suppressModelChanged = false;
        }
        catch (Exception ex) { App.Log("初始化机型下拉失败（忽略）: " + ex.Message); }
    }

    private void SelectModelInCombo(string productType)
    {
        foreach (var kv in _modelOptions)
        {
            if (!kv.Value.Equals(productType, StringComparison.OrdinalIgnoreCase)) continue;
            _suppressModelChanged = true;
            try { CmbModel.SelectedItem = kv.Key; } catch { }
            _suppressModelChanged = false;
            return;
        }
    }

    private void CmbModel_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressModelChanged) return;
        if (CmbModel.SelectedItem is not string text || !_modelOptions.TryGetValue(text, out var pt)) return;

        _productType = pt;
        _ = LoadFirmwaresAsync();
    }

    /// <summary>
    /// 自动识别目标机型。顺序：
    ///   1) 当前选中设备的 UDID → lockdown 读 ProductType（正常模式）；
    ///   2) 恢复 / DFU 模式 → PRODUCT / ECID 缓存 / CPID+BDID 本地完整板型表；
    ///   3) 恢复模式 → 序列号查服务器。
    /// 全都拿不到就返回 null，由用户手动选机型。
    /// </summary>
    private async Task<string?> AutoDetectProductTypeAsync()
    {
        // 1) 正常模式
        var udid = _udid ?? App.SelectedDeviceUdid;

        // 未信任（精简模式）时 App.SelectedDeviceUdid 可能是空的，但设备仍在 USB 列表里
        if (string.IsNullOrWhiteSpace(udid))
        {
            udid = await Task.Run(() =>
            {
                try { return _deviceService.GetDevices().FirstOrDefault()?.Udid; }
                catch { return null; }
            });
        }

        if (!string.IsNullOrWhiteSpace(udid))
        {
            var pt = await Task.Run(() =>
            {
                try { return _deviceService.GetDeviceDetails(udid!)?.ProductType; }
                catch { return null; }
            });
            if (!string.IsNullOrWhiteSpace(pt))
            {
                _udid = udid;
                DiagTracer.Trace("Flash", "正常模式识别到机型: " + pt);
                return pt;
            }
        }

        // 2~4) 恢复 / DFU 模式
        RecoveryDeviceInfo? rec = null;
        try { rec = await Task.Run(() => RecoveryModeService.TryDetect()); }
        catch { }

        if (rec == null) return null;

        // 恢复模式下设备没有可用 UDID：idevicerestore 不带 -u 也会自动找唯一设备
        _udid = null;

        if (!string.IsNullOrWhiteSpace(rec.ProductType))
        {
            DiagTracer.Trace("Flash", "恢复模式识别到机型: " + rec.ProductType);
            return rec.ProductType;
        }

        if (!string.IsNullOrWhiteSpace(rec.Product))
        {
            DiagTracer.Trace("Flash", "恢复模式 PRODUCT: " + rec.Product);
            return rec.Product;
        }

        var board = RecoveryIdentify.TryProductType(rec.CpidValue, rec.BdidValue);
        if (!string.IsNullOrWhiteSpace(board))
        {
            DiagTracer.Trace("Flash", "恢复模式板型命中: " + board);
            return board;
        }

        var remote = await DeviceInfoLookup.LookupAsync(rec.Serial, rec.Ecid);
        if (!string.IsNullOrWhiteSpace(remote?.ProductType))
        {
            DiagTracer.Trace("Flash", "恢复模式服务器识别: " + remote!.ProductType);
            return remote.ProductType;
        }

        DiagTracer.Trace("Flash", "恢复模式无法识别机型，需手动选择");
        return null;
    }

    private async Task OnLoadedAsync()
    {
        _loadedOnce = true;
        Directory.CreateDirectory(FirmwareDir);
        InitModelCombo();

        RefreshBtn.IsEnabled = false;
        StatusText.Text = "正在检测设备…";
        EmptyHint.Text = "正在检测设备…";
        EmptyHint.Visibility = Visibility.Visible;

        try
        {
            var pt = await AutoDetectProductTypeAsync();

            if (string.IsNullOrWhiteSpace(pt))
            {
                StatusText.Text = "未检测到可用设备。可以连接 iPhone / iPad，或在下方手动选择机型后浏览固件。";
                EmptyHint.Text = "未检测到设备，请手动选择机型";
                EmptyHint.Visibility = Visibility.Visible;
                return;
            }

            _productType = pt;
            SelectModelInCombo(pt!);
            await LoadFirmwaresAsync();
        }
        catch (Exception ex)
        {
            StatusText.Text = "检测失败：" + ex.Message;
            EmptyHint.Text = "检测失败";
            EmptyHint.Visibility = Visibility.Visible;
        }
        finally { RefreshBtn.IsEnabled = true; }
    }

    /// <summary>按当前 _productType 拉取并刷新固件列表。</summary>
    private async Task LoadFirmwaresAsync()
    {
        if (string.IsNullOrWhiteSpace(_productType)) return;

        EmptyHint.Text = "正在获取固件列表…";
        EmptyHint.Visibility = Visibility.Visible;

        try
        {
            var firmwares = await IpswService.GetFirmwaresAsync(_productType, AppSettings.Instance.FirmwareIncludeBetaHub);
            // 只列 Apple 仍在签名的固件：未签名的即使下载了，idevicerestore 也会在
            // 请求 SHSH 时失败，列出来只会误导用户。
            var list = firmwares.Where(f => f.Signed).ToList();

            _rows.Clear();
            foreach (var fw in list)
            {
                var row = new FirmwareRow { Firmware = fw };
                var local = Path.Combine(FirmwareDir, fw.FileName);

                // 兼容老版本默认目录：%USERPROFILE%\Downloads\iMag\Firmware
                if (!File.Exists(local))
                {
                    try
                    {
                        var legacy = Path.Combine(
                            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                            "Downloads", "iMag", "Firmware", fw.FileName);
                        if (File.Exists(legacy)) local = legacy;
                    }
                    catch { }
                }

                if (File.Exists(local))
                {
                    row.LocalPath = local;
                    row.StateText = "已下载";
                    row.StateBrush = new SolidColorBrush(Colors.SeaGreen);
                    row.CanDownload = false;
                }
                _rows.Add(row);
            }

            EmptyHint.Visibility = _rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            EmptyHint.Text = _rows.Count == 0 ? "没有可用的固件" : "";
            StatusText.Text = L.F("Flash.F.2b5c341a", "{0}：共 {1} 个可刷固件（含 beta）。", "", _productType, _rows.Count)
                            + (_udid == null ? "（正在为恢复模式下的设备刷机）" : "");
            AutoSelectFirstReady();
        }
        catch (Exception ex)
        {
            App.Log("获取可刷固件失败: " + ex.Message);
            StatusText.Text = "获取固件失败，请稍后重试。";
            EmptyHint.Text = "获取固件失败";
            EmptyHint.Visibility = Visibility.Visible;
        }
    }

    // ---- 选用哪个固件刷机（每行最前面的单选按钮）----

    private void FwPick_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.DataContext is not FirmwareRow row) return;
        SelectRow(row);   // 未下载的也能选：点「立即刷机」时会先下载
    }

    /// <summary>选中某一行（互斥），并更新底部提示。</summary>
    private void SelectRow(FirmwareRow row)
    {
        foreach (var r in _rows)
            if (!ReferenceEquals(r, row)) r.IsSelected = false;

        row.IsSelected = true;
        _selectedRow = row;
        UpdateSelectedText();
    }

    private void UpdateSelectedText()
    {
        if (_selectedRow == null)
        {
            SelectedFwText.Text = "尚未选择固件：请在列表里点选一行。";
            return;
        }

        SelectedFwText.Text = _selectedRow.IsReady
            ? "将使用的固件：" + _selectedRow.FileName
            : "将使用的固件：" + _selectedRow.FileName + "（尚未下载，点\"立即刷机\"会先下载）";
    }

    /// <summary>列表刷新后：若当前没选中，自动选第一个已就绪的固件。</summary>
    private void AutoSelectFirstReady()
    {
        UpdateSelectedText();

        // 已选中的行还在列表里就保持不动
        if (_selectedRow != null && _rows.Contains(_selectedRow)) return;

        var pick = _rows.FirstOrDefault(r => r.IsReady) ?? _rows.FirstOrDefault();
        if (pick != null) SelectRow(pick);
        else { _selectedRow = null; UpdateSelectedText(); }
    }

    // ---- 下载任务 ----

    private void StartFwTimer()
    {
        _fwTimer ??= this.DispatcherQueue.CreateTimer();
        _fwTimer.Interval = TimeSpan.FromSeconds(1);
        _fwTimer.IsRepeating = true;
        _fwTimer.Tick -= OnFwTick;
        _fwTimer.Tick += OnFwTick;
        _fwTimer.Start();
    }

    /// <summary>每秒把下载中 / 已暂停的进度同步到行上（真正的进度在「固件下载」工具页看）。</summary>
    private void OnFwTick(DispatcherQueueTimer sender, object args)
    {
        // 「先下载再刷机」时，把下载进度显示在底部进度条上
        if (_waitTask != null)
        {
            RestoreBar.Value = _waitTask.Progress;
            ProgressText.Text = L.F("Flash.F.2ad7dd87", "正在下载固件 {0:0}%  {1}", "", _waitTask.Progress * 100, _waitTask.SpeedText);
        }

        foreach (var kv in _pending)
        {
            var t = kv.Value;
            if (t.State is DownloadState.Downloading or DownloadState.Paused)
                kv.Key.StateText = $"{t.StateText} {t.Progress * 100:0}%";
        }
    }

    private void Refresh_Click(object sender, RoutedEventArgs e) => _ = OnLoadedAsync();

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(FirmwareDir);
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = "\"" + FirmwareDir + "\"",
                UseShellExecute = true
            });
        }
        catch (Exception ex) { StatusText.Text = "打开文件夹失败：" + ex.Message; }
    }

    // ---- 下载 ----

    /// <summary>
    /// 点「下载」把任务交给全局的 <see cref="DownloadManager"/>，真正的进度 / 暂停 / 停止
    /// 在「固件下载」工具页（多任务里）查看；这里每一行只显示一个百分比。
    /// </summary>
    private void Download_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.DataContext is not FirmwareRow row) return;
        if (!row.CanDownload) return;      // 连点保护

        var url = row.Firmware.Url;
        if (string.IsNullOrWhiteSpace(url)) return;

        row.CanDownload = false;           // 先禁用在建任务

        Directory.CreateDirectory(FirmwareDir);
        var task = DownloadManager.Start(url, row.Firmware.FileName, FirmwareDir);

        _pending[row] = task;
        row.StateText = task.State == DownloadState.Completed ? "已下载" : "下载中 0%";
        row.StateBrush = new SolidColorBrush(task.State == DownloadState.Completed ? Colors.SeaGreen : Colors.DodgerBlue);

        StatusText.Text = L.F("Flash.F.f83dadd4", "已加入下载队列：{0} | 进度可在边栏的下载中查看", "", row.Firmware.FileName);
        task.Finished -= OnDownloadFinished;   // 复用已有任务时避免重复订阅
        task.Finished += OnDownloadFinished;
    }

    /// <summary>下载任务结束：把行状态改成已下载（可直接被单选按钮选中刷机）。</summary>
    private void OnDownloadFinished(DownloadTask task)
    {
        this.DispatcherQueue.TryEnqueue(() =>
        {
            FirmwareRow? row = null;
            foreach (var kv in _pending)
                if (ReferenceEquals(kv.Value, task)) { row = kv.Key; break; }

            if (row == null) return;
            _pending.Remove(row);

            if (task.State == DownloadState.Completed && File.Exists(task.TargetPath))
            {
                row.LocalPath = task.TargetPath;
                row.StateText = "已下载";
                row.StateBrush = new SolidColorBrush(Colors.SeaGreen);
                row.CanDownload = false;
                row.RefreshPickable();
                StatusText.Text = "下载完成：" + row.FileName;
                AutoSelectFirstReady();
            }
            else
            {
                row.StateText = task.State == DownloadState.Canceled ? "已停止" : "下载失败";
                row.StateBrush = new SolidColorBrush(task.State == DownloadState.Canceled ? Colors.Orange : Colors.IndianRed);
                row.CanDownload = true;
                if (!string.IsNullOrWhiteSpace(task.Error)) StatusText.Text = "下载失败：" + task.Error;
            }
        });
    }

    // ---- 导入本地固件 ----

    private async void Import_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new Windows.Storage.Pickers.FileOpenPicker();
            var win = App.MainWindow;
            if (win != null)
                WinRT.Interop.InitializeWithWindow.Initialize(picker,
                    WinRT.Interop.WindowNative.GetWindowHandle(win));
            picker.FileTypeFilter.Add(".ipsw");
            picker.SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.Downloads;

            var file = await picker.PickSingleFileAsync();
            if (file == null) return;

            var src = file.Path;
            var dest = Path.Combine(FirmwareDir, Path.GetFileName(src));
            Directory.CreateDirectory(FirmwareDir);
            if (!string.Equals(src, dest, StringComparison.OrdinalIgnoreCase))
            {
                StatusText.Text = "正在复制固件…";
                await Task.Run(() => File.Copy(src, dest, overwrite: true));
            }

            // 已存在的行直接标记为就绪；否则新增一行「导入的固件」
            var row = _rows.FirstOrDefault(r => string.Equals(r.LocalPath, dest, StringComparison.OrdinalIgnoreCase))
                   ?? _rows.FirstOrDefault(r => string.Equals(r.Firmware.FileName,
                        Path.GetFileName(dest), StringComparison.OrdinalIgnoreCase));

            if (row == null)
            {
                long size = 0;
                try { size = new FileInfo(dest).Length; } catch { }

                row = new FirmwareRow
                {
                    Firmware = new IpswFirmware
                    {
                        Version = GuessVersion(Path.GetFileName(dest)),
                        FileName = Path.GetFileName(dest),
                        Url = "",
                        Size = size,
                        Signed = true          // 本地固件谈不上"签名状态"，这里只影响展示
                    }
                };
                _rows.Insert(0, row);
            }

            row.LocalPath = dest;
            row.StateText = "已导入";
            row.StateBrush = new SolidColorBrush(Colors.SeaGreen);
            row.CanDownload = false;
            StatusText.Text = "已导入：" + Path.GetFileName(dest) + "　→ 已自动选为刷机固件";
            row.RefreshPickable();
            SelectRow(row);
        }
        catch (Exception ex) { StatusText.Text = "导入失败：" + ex.Message; }
    }

    private static string GuessVersion(string fileName)
    {
        try
        {
            var parts = fileName.Split('_');
            if (parts.Length >= 2) return parts[1];
        }
        catch { }
        return "本地固件";
    }

    // ---- 先下载再刷机 ----

    /// <summary>
    /// 选中了未下载的固件时：先把它下载完，再继续刷机。
    /// 返回 false 表示用户取消或下载失败。
    /// </summary>
    private async Task<bool> DownloadForRestoreAsync(FirmwareRow row)
    {
        var confirm = new AppDialogContent
        {
            RequestedTheme = global::iMag.Helpers.ThemeHelper.DialogTheme(),
            Title = L.T("Flash.Title.456099ad", "需要先下载固件"),
            Content = L.F("Flash.F.54e2e049", "刷机前需要先下载：\n{0}（{1}）\n\n下载完成后会自动开始刷机。", "", row.FileName, row.SizeText),
            PrimaryButtonText = L.T("Flash.PrimaryButtonText.41a3aaaf", "下载并刷机"),
            CloseButtonText = L.T("ActivationDialog.CloseButtonText.002b540a", "取消"),
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = this.XamlRoot
        };
        if (await SafeShow(confirm) != ContentDialogResult.Primary) return false;

        LogPanel.Visibility = Visibility.Visible;
        _logLines.Clear();
        AppendLog("=== 先下载固件：" + row.FileName + " ===");

        var task = DownloadManager.Start(row.Firmware.Url, row.Firmware.FileName, FirmwareDir);
        _pending[row] = task;
        row.CanDownload = false;
        row.StateText = "下载中 0%";
        row.StateBrush = new SolidColorBrush(Colors.DodgerBlue);

        _waitTask = task;
        ProgressText.Text = "正在下载固件…";
        try
        {
            bool ok = await WaitForDownloadAsync(task);
            if (!ok)
            {
                AppendLog("固件下载失败或已取消，刷机已中止。");
                return false;
            }

            row.LocalPath = task.TargetPath;
            row.StateText = "已下载";
            row.StateBrush = new SolidColorBrush(Colors.SeaGreen);
            row.CanDownload = false;
            _pending.Remove(row);
            AppendLog("固件下载完成，开始刷机。");
            return true;
        }
        finally
        {
            _waitTask = null;
            RestoreBar.Value = 0;
            ProgressText.Text = "";
        }
    }

    private Task<bool> WaitForDownloadAsync(DownloadTask task)
    {
        if (task.State == DownloadState.Completed && File.Exists(task.TargetPath))
            return Task.FromResult(true);

        var tcs = new TaskCompletionSource<bool>();
        void OnDone(DownloadTask t)
        {
            task.Finished -= OnDone;
            tcs.TrySetResult(t.State == DownloadState.Completed && File.Exists(t.TargetPath));
        }
        task.Finished += OnDone;
        return tcs.Task;
    }

    // ---- 刷机 ----

    private async void Restore_Click(object sender, RoutedEventArgs e)
    {
        if (_restore.IsRunning) return;

        var row = _selectedRow;
        if (row == null)
        {
            await ShowDialog(L.T("Flash.M:ShowDialog.430eddcc", "还没有选择固件"), "请先在列表里点选一行固件（或先点\"导入固件\"），再点\"立即刷机\"。");
            return;
        }

        // 还没下载过：先下载，下载完再继续刷机
        if (!row.IsReady && !await DownloadForRestoreAsync(row)) return;

        bool erase = RbErase.IsChecked == true;

        var confirm = new AppDialogContent
        {
            RequestedTheme = global::iMag.Helpers.ThemeHelper.DialogTheme(),
            Title = erase ? "全新刷机" : "保留资料刷机",
            Content = (erase
                    ? L.F("Flash.F.41f084bd", "将抹掉设备上的全部数据并刷入：\n{0}", "", row.FileName)
                    : L.F("Flash.F.af1c5009", "将保留用户数据刷入：\n{0}", "", row.FileName))
                + "\n\n【重要】刷机前请先用 iTunes / 爱思助手备份数据。"
                + "\n刷机过程中请不要拔线，也不要关闭 iMag。",
            PrimaryButtonText = L.T("Flash.PrimaryButtonText.d27a4782", "开始刷机"),
            CloseButtonText = L.T("ActivationDialog.CloseButtonText.002b540a", "取消"),
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = this.XamlRoot
        };
        if (await SafeShow(confirm) != ContentDialogResult.Primary) return;

        StartRestore(row, erase);
    }

    /// <summary>刷机期间的布局：日志占满内容区，底部只留进度条与操作按钮。</summary>
    private void EnterRestoreLayout()
    {
        ListHost.Visibility = Visibility.Collapsed;
        OptionPanel.Visibility = Visibility.Collapsed;
        NotImplementedPanel.Visibility = Visibility.Collapsed;
        LogPanel.Visibility = Visibility.Visible;

        RestoreBtn.IsEnabled = false;
        RefreshBtn.IsEnabled = false;
        BackToListBtn.Visibility = Visibility.Collapsed;
        StopBtn.Visibility = Visibility.Visible;
    }

    private void ExitRestoreLayout()
    {
        LogPanel.Visibility = Visibility.Collapsed;
        ListHost.Visibility = Visibility.Visible;
        OptionPanel.Visibility = Visibility.Visible;
        NotImplementedPanel.Visibility = Visibility.Collapsed;

        RestoreBtn.IsEnabled = true;
        RefreshBtn.IsEnabled = true;
        FwList.IsEnabled = true;
        BackToListBtn.Visibility = Visibility.Collapsed;
        StopBtn.Visibility = Visibility.Collapsed;
    }

    private void BackToList_Click(object sender, RoutedEventArgs e)
    {
        ExitRestoreLayout();

        // 重新跟随「当前选中的设备」：刷机期间用户可能切换过设备
        _udid = App.SelectedDeviceUdid;
        _productType = null;
        _rows.Clear();
        _selectedRow = null;
        _ = OnLoadedAsync();
    }

    private async void StartRestore(FirmwareRow row, bool erase)
    {
        if (App.MainWindow is MainWindow mw) mw.IsRestoring = true;   // 冻结点：轮询不再重建界面

        EnterRestoreLayout();
        LogText.Text = "";
        _logLines.Clear();
        AppendLog("=== 开始刷机 ===");
        AppendLog((erase ? "模式：全新刷机（抹掉所有数据）" : "模式：保留用户数据刷机") + "　固件：" + row.FileName);

        // 先把设备切到恢复模式：正常模式下直接刷会先尝试 FDR 失败一圈，日志乱且更慢
        if (!string.IsNullOrWhiteSpace(_udid))
        {
            AppendLog("正在把设备切换到恢复模式...");
            var (ok, output) = await Task.Run(() => RestoreService.EnterRecoveryMode(_udid));
            if (!string.IsNullOrWhiteSpace(output)) AppendLog(output);
            if (ok)
            {
                AppendLog("设备已进入恢复模式，等待重新枚举...");
                await Task.Delay(2500);
            }
            else
            {
                AppendLog("切换恢复模式失败，交给 idevicerestore 自行处理。");
            }
        }

        _watch.Restart();
        ElapsedText.Text = "已用时间 00:00";
        _elapsedTimer ??= this.DispatcherQueue.CreateTimer();
        _elapsedTimer.Interval = TimeSpan.FromSeconds(1);
        _elapsedTimer.IsRepeating = true;
        _elapsedTimer.Tick -= OnElapsedTick;
        _elapsedTimer.Tick += OnElapsedTick;
        _elapsedTimer.Start();

        RestoreBar.Value = 0;
        ProgressText.Text = "刷机中...";

        if (!_restore.Start(row.LocalPath!, erase, _udid))
        {
            AppendLog("启动失败。");
            OnRestoreFinished(false, -1);
        }
    }

    private void OnElapsedTick(DispatcherQueueTimer sender, object args)
    {
        var t = _watch.Elapsed;
        ElapsedText.Text = $"已用时间 {t:hh\\:mm\\:ss}";
    }

    private void OnRestoreFinished(bool ok, int code)
    {
        this.DispatcherQueue.TryEnqueue(() =>
        {
            _elapsedTimer?.Stop();
            _watch.Stop();

            // 延后解冻：刷机刚结束时设备在重启，立刻恢复轮询会闪一下恢复页/引导页
            var thaw = this.DispatcherQueue.CreateTimer();
            thaw.Interval = TimeSpan.FromSeconds(3);
            thaw.IsRepeating = false;
            thaw.Tick += (_, _) =>
            {
                thaw.Stop();
                if (App.MainWindow is MainWindow m) m.IsRestoring = false;
            };
            thaw.Start();

            ProgressText.Text = ok ? "刷机完成" : (code < 0 ? "已停止" : L.F("Flash.F.0f838b5b", "刷机结束（退出码 {0}）", "", code));
            // 日志继续保留（失败时尤其需要），给一个「返回固件列表」按钮回到列表
            BackToListBtn.Visibility = Visibility.Visible;
            if (ok)
            {
                RestoreBar.Value = 1;
                _ = AccountService.Instance.AddExpAsync("flash");   // 完成一次刷机 +50
            }

            RestoreBtn.IsEnabled = true;
            StopBtn.Visibility = Visibility.Collapsed;
            RefreshBtn.IsEnabled = true;
            FwList.IsEnabled = true;
            if (!ok) AppendLog("[提示] 可点\"导出日志\"保存完整记录，或点\"返回固件列表\"重新选择。");
        });
    }

    private async void Stop_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new AppDialogContent
        {
            RequestedTheme = global::iMag.Helpers.ThemeHelper.DialogTheme(),
            Title = L.T("Flash.Title.c369619a", "确定停止刷机？"),
            Content = L.T("Flash.Content.81d1d82b", "中途停止会让设备卡在恢复模式，开机键也没用，必须重新连接电脑完整刷机一次才能恢复。\n\n确定要停止吗？"),
            PrimaryButtonText = L.T("Flash.PrimaryButtonText.acec067b", "仍然停止"),
            CloseButtonText = L.T("Flash.CloseButtonText.228d4791", "继续刷机"),
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = this.XamlRoot
        };
        if (await SafeShow(dialog) != ContentDialogResult.Primary) return;

        _restore.Stop();
        AppendLog("[注意] 已请求停止。");
    }

    // ---- 工具 ----

    private async Task<ContentDialogResult> SafeShow(ContentDialog dialog)
    {
        try { return await dialog.ShowAsync(); }
        catch (Exception ex) { App.Log("刷机弹窗失败（忽略）: " + ex.Message); return ContentDialogResult.None; }
    }

    private async Task ShowDialog(string title, string content)
    {
        var d = new AppDialogContent
        {
            RequestedTheme = global::iMag.Helpers.ThemeHelper.DialogTheme(),
            Title = title,
            Content = content,
            CloseButtonText = L.T("AppStoreSignIn.CloseButtonText.1faf4f0c", "知道了"),
            XamlRoot = this.XamlRoot
        };
        await SafeShow(d);
    }

    /// <summary>常见 idevicerestore 输出 → 中文说明（先匹配更具体的规则）。</summary>
    private static readonly (string Key, string Zh)[] LogTranslations =
    {
        ("requesting SHSH", "正在向 Apple 请求 SHSH 签名…"),
        ("received SHSH", "已获取 SHSH 签名"),
        ("tss", "TSS 签名校验失败：Apple 已停止签署该固件，请换用仍签名的版本"),
        ("shsh", "SHSH 签名请求失败：该版本已停止签署，请换用仍签名的版本"),
        ("unable to connect", "无法连接设备：请检查数据线，并确认设备处于恢复 / DFU 模式"),
        ("could not find device", "未找到设备"),
        ("no device found", "未找到设备"),
        ("failed to load ibss", "加载 iBSS 失败：固件与机型不匹配"),
        ("unable to load ibss", "加载 iBSS 失败：固件与机型不匹配"),
        ("failed to load ibec", "加载 iBEC 失败：固件与机型不匹配"),
        ("unsupported", "设备或固件不受支持"),
        ("checking ipsw", "正在检查 IPSW 文件…"),
        ("verifying", "正在校验固件签名…"),
        ("extracting", "正在解压固件…"),
        ("restoring", "正在写入系统分区…"),
        ("sending", "正在发送数据到设备…"),
        ("error", "错误"),
    };

    private static string TranslateLog(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return line;
        foreach (var (key, zh) in LogTranslations)
        {
            if (line.Contains(key, StringComparison.OrdinalIgnoreCase))
                return zh + "\n            -> " + line;
        }
        return line;
    }

    private void AppendLog(string line)
    {
        var text = DateTime.Now.ToString("HH:mm:ss") + "  " + TranslateLog(line);
        this.DispatcherQueue.TryEnqueue(() =>
        {
            try
            {
                _logLines.Add(text);
                LogText.Text += text + "\n";
                LogScroll.ChangeView(null, LogScroll.ScrollableHeight, null, true);
                ExportLogBtn.IsEnabled = true;
            }
            catch { }
        });
    }

    // ---- 导出日志 ----

    private async void ExportLog_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new Windows.Storage.Pickers.FileSavePicker
            {
                SuggestedFileName = "iMag-restore-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"),
                SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.DocumentsLibrary
            };
            picker.FileTypeChoices.Add("文本日志", new List<string> { ".log" });

            var win = App.MainWindow;
            if (win != null)
                WinRT.Interop.InitializeWithWindow.Initialize(picker,
                    WinRT.Interop.WindowNative.GetWindowHandle(win));

            var file = await picker.PickSaveFileAsync();
            if (file == null) return;

            await Windows.Storage.FileIO.WriteTextAsync(file,
                string.Join(Environment.NewLine, _logLines));
            StatusText.Text = "日志已导出：" + file.Path;
        }
        catch (Exception ex) { StatusText.Text = "导出日志失败：" + ex.Message; }
    }
}
