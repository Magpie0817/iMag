using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using Windows.Storage.Pickers;
using iMag.Services;

namespace iMag.Pages;

/// <summary>
/// 为受支持的 32 位设备与 A7~A11 设备请求 SHSH。
/// 32 位：Cydia 优先 + i4tools 兜底并本地补全；A7~A11 64 位：只保存爱思原始 SHSH，
/// 不修补，只保留含 generator 的记录。正常模式、恢复模式、DFU 下都会自动识别当前设备；
/// 不支持的设备沿用正常模式提示，仍可手动输入其它受支持设备的 ECID。
/// 下载位置必须由用户选择。
/// </summary>
public sealed partial class ShshRequestToolPage : Page, IMultiTaskHosted
{
    private CancellationTokenSource _cts = new();
    private bool _busy;
    private bool _manualMode;
    private bool _connectedSupported;
    private string? _connectedModel;
    private long? _connectedEcid;
    private string? _outputDirectory;
    private bool _subscribed;
    private readonly List<ShshDeviceCategory> _categories = new();
    private bool _suppressKindChange;

    public bool IsMultiTaskHosted { get; set; }

    public ShshRequestToolPage()
    {
        this.InitializeComponent();

        _categories.AddRange(ShshDeviceProfiles.Categories);
        DeviceKindBox.ItemsSource = _categories;
        DeviceKindBox.SelectedIndex = -1;
        ModelBox.ItemsSource = null;
        ModelBox.IsEnabled = false;

        OutputText.Text = "尚未选择";
        DeviceInfoText.Text = "正在读取当前设备…";
        this.Loaded += ShshRequestToolPage_Loaded;
        this.Unloaded += ShshRequestToolPage_Unloaded;
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (_cts.IsCancellationRequested)
        {
            try { _cts.Dispose(); } catch { }
            _cts = new CancellationTokenSource();
        }
    }

    private async void ShshRequestToolPage_Loaded(object sender, RoutedEventArgs e)
    {
        Helpers.AnimationHelper.FadeIn(this, AppSettings.Instance.ReduceEffects);
        if (!_subscribed)
        {
            App.SelectedDeviceChanged += OnSelectedDeviceChanged;
            _subscribed = true;
        }
        await RefreshDeviceAsync(resetManualMode: true);
    }

    private void ShshRequestToolPage_Unloaded(object sender, RoutedEventArgs e)
    {
        if (_subscribed)
        {
            App.SelectedDeviceChanged -= OnSelectedDeviceChanged;
            _subscribed = false;
        }
        try { _cts.Cancel(); } catch { }
    }

    private async void OnSelectedDeviceChanged()
    {
        if (_busy) return;
        await RefreshDeviceAsync(resetManualMode: true);
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        await RefreshDeviceAsync(resetManualMode: true);
    }

    private async Task RefreshDeviceAsync(bool resetManualMode)
    {
        if (_busy) return;
        if (resetManualMode) _manualMode = false;

        // 恢复 / DFU / pwnedDFU 精简界面没有普通模式的 UDID：直接使用主窗口当前
        // 恢复设备信息（ECID / 产品类型由 irecovery 读取），让受支持设备同样自动带入。
        if (App.MainWindow is MainWindow mw && mw.CurrentRecoveryDevice is { } recovery)
        {
            ApplyRecoveryDevice(recovery);
            return;
        }

        string? udid = App.SelectedDeviceUdid;
        if (string.IsNullOrWhiteSpace(udid))
        {
            ShowManualOnly("未连接设备。可以手动输入 ECID，并选择设备类型和型号。");
            return;
        }

        DeviceInfoText.Text = "正在读取当前设备…";

        DeviceDetails? details = null;
        try
        {
            details = await Task.Run(() =>
                new LibiMobileDeviceService().GetDeviceDetails(udid, allowPair: false));
        }
        catch (Exception ex)
        {
            DiagTracer.Trace("ShshRequest", "读取设备失败: " + ex.Message);
        }

        string? productTypeRaw = details?.ProductType;
        if (details is null || string.IsNullOrWhiteSpace(productTypeRaw))
        {
            ShowManualOnly("已连接设备，但无法读取型号。可手动输入其它受支持设备的 ECID。");
            return;
        }

        string productType = productTypeRaw.Trim();
        bool is32Bit = ShshDeviceProfiles.TryGet(productType, out ShshDeviceProfile profile);
        bool is64Bit = !is32Bit && ShshDeviceProfiles.IsSupportedArm64(productType);
        if (!is32Bit && !is64Bit)
        {
            ShowUnsupportedDevice(productType);
            return;
        }

        if (!details.EcidDecimal.HasValue || details.EcidDecimal.Value <= 0)
        {
            ShowManualOnly("已连接设备，但无法读取 ECID。可手动输入其它受支持设备的 ECID。");
            return;
        }

        ApplySupportedDevice(productType, is32Bit ? profile : null, is64Bit,
            details.EcidDecimal.Value, details.ProductVersion, null);
    }

    /// <summary>
    /// 恢复 / DFU 模式：优先用 irecovery 读到的 ECID 与产品类型自动带入；
    /// 型号无法识别或设备不受支持时，沿用正常模式对应的提示。
    /// </summary>
    private void ApplyRecoveryDevice(RecoveryDeviceInfo recovery)
    {
        string? productTypeRaw = recovery.ProductType;
        if (string.IsNullOrWhiteSpace(productTypeRaw))
        {
            ShowManualOnly("已连接设备，但无法读取型号。可手动输入其它受支持设备的 ECID。");
            return;
        }

        string productType = productTypeRaw.Trim();
        bool is32Bit = ShshDeviceProfiles.TryGet(productType, out ShshDeviceProfile profile);
        bool is64Bit = !is32Bit && ShshDeviceProfiles.IsSupportedArm64(productType);
        if (!is32Bit && !is64Bit)
        {
            ShowUnsupportedDevice(productType);
            return;
        }

        if (!ShshRequestService.TryParseEcid(recovery.Ecid, out long ecid) || ecid <= 0)
        {
            ShowManualOnly("已连接设备，但无法读取 ECID。可手动输入其它受支持设备的 ECID。");
            return;
        }

        ApplySupportedDevice(productType, is32Bit ? profile : null, is64Bit,
            ecid, null,
            string.IsNullOrWhiteSpace(recovery.ModeText) ? "恢复模式" : recovery.ModeText);
    }

    private void ApplySupportedDevice(string productType, ShshDeviceProfile? profile, bool is64Bit,
        long ecid, string? iosVersion, string? modeText)
    {
        _connectedSupported = true;
        _connectedModel = profile?.Model ?? productType;
        _connectedEcid = ecid;

        if (_manualMode)
        {
            ManualPanel.Visibility = Visibility.Visible;
            OtherDeviceLink.Content = "使用当前设备";
            OtherDeviceLink.Visibility = Visibility.Visible;
        }
        else
        {
            ManualPanel.Visibility = Visibility.Collapsed;
            OtherDeviceLink.Content = "下载其它设备的shsh";
            OtherDeviceLink.Visibility = Visibility.Visible;
            SelectModel(_connectedModel);
        }

        string display = profile is not null
            ? profile.Display
            : $"{productType}  {DeviceModelMap.Resolve(productType).Name}";
        string modeSuffix = is64Bit
            ? "  |  64 位：仅获取爱思原始 SHSH（不修补，只保留含 generator 的记录）"
            : "";

        if (!string.IsNullOrWhiteSpace(modeText))
        {
            DeviceInfoText.Text =
                $"已连接（{modeText}）：{display}  |  ECID {ecid} (0x{ecid:X}){modeSuffix}";
        }
        else
        {
            string version = string.IsNullOrWhiteSpace(iosVersion) ? "—" : iosVersion!;
            DeviceInfoText.Text =
                $"已连接：{display}  |  ECID {ecid} (0x{ecid:X})  |  iOS {version}{modeSuffix}";
        }

        UpdateUiState();
    }

    private void ShowManualOnly(string message)
    {
        _connectedSupported = false;
        _connectedModel = null;
        _connectedEcid = null;
        _manualMode = true;
        DeviceInfoText.Text = message;
        OtherDeviceLink.Visibility = Visibility.Collapsed;
        ManualPanel.Visibility = Visibility.Visible;
        UpdateUiState();
    }

    private void ShowUnsupportedDevice(string productType)
    {
        string? unsupportedReason = ShshRequestService.UnsupportedModelReason(productType);
        if (unsupportedReason is not null)
        {
            ShowManualOnly($"{unsupportedReason}。可手动输入其它受支持设备的 ECID。");
        }
        else if (!DeviceModelMap.IsLegacy32Bit(productType))
        {
            ShowManualOnly(
                $"当前设备为 64 位机型（{productType}），不在支持范围；本功能最高支持 A11。" +
                "可手动输入其它受支持设备的 ECID。");
        }
        else
        {
            ShowManualOnly(
                $"当前设备型号不在支持范围（{productType}）。仅支持 iPhone2,1~iPhone5,4、" +
                "iPad1,1~iPad3,6、iPod3,1~iPod5,1，以及 A7~A11 的 64 位机型；" +
                "可手动输入其它受支持设备的 ECID。");
        }
    }

    private void OtherDevice_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || !_connectedSupported) return;

        _manualMode = !_manualMode;
        if (_manualMode)
        {
            ManualPanel.Visibility = Visibility.Visible;
            OtherDeviceLink.Content = "使用当前设备";
            EcidBox.Text = "";
            ClearModelSelection();
            StatusText.Text = "请输入其它设备的 ECID，并选择设备类型和型号。";
            EcidBox.Focus(FocusState.Programmatic);
        }
        else
        {
            ManualPanel.Visibility = Visibility.Collapsed;
            OtherDeviceLink.Content = "下载其它设备的shsh";
            if (_connectedEcid.HasValue)
            {
                EcidBox.Text = _connectedEcid.Value.ToString(CultureInfo.InvariantCulture);
            }
            SelectModel(_connectedModel);
            StatusText.Text = "";
        }

        UpdateUiState();
    }

    private async void PickFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        await PickOutputFolderAsync();
    }

    private async Task<bool> PickOutputFolderAsync()
    {
        try
        {
            var picker = new FolderPicker();
            picker.FileTypeFilter.Add("*");
            var win = App.MainWindow;
            if (win != null)
            {
                WinRT.Interop.InitializeWithWindow.Initialize(picker,
                    WinRT.Interop.WindowNative.GetWindowHandle(win));
            }
            picker.SuggestedStartLocation = PickerLocationId.ComputerFolder;

            var folder = await picker.PickSingleFolderAsync();
            if (folder == null) return false;

            _outputDirectory = folder.Path;
            OutputText.Text = folder.Path;
            return true;
        }
        catch (Exception ex)
        {
            DiagTracer.Trace("ShshRequest", "选择下载位置失败: " + ex.Message);
            StatusText.Text = "选择下载位置失败";
            return false;
        }
    }

    private async void Request_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;

        string? model;
        long ecid;

        if (_connectedSupported && !_manualMode)
        {
            if (_connectedEcid is null || string.IsNullOrWhiteSpace(_connectedModel))
            {
                StatusText.Text = "当前设备信息不完整，请重新读取";
                return;
            }
            model = _connectedModel;
            ecid = _connectedEcid.Value;
        }
        else
        {
            if (!ShshRequestService.TryParseEcid(EcidBox.Text, out ecid))
            {
                StatusText.Text = "ECID 格式不正确，请输入十进制或 0x 开头的十六进制";
                return;
            }
            if (DeviceKindBox.SelectedItem is not ShshDeviceCategory)
            {
                StatusText.Text = "请先选择设备类型";
                return;
            }
            model = SelectedModel();
            if (string.IsNullOrWhiteSpace(model))
            {
                StatusText.Text = "请选择型号";
                return;
            }
        }

        if (string.IsNullOrWhiteSpace(_outputDirectory) && !await PickOutputFolderAsync())
        {
            return;
        }

        bool useHttp = HttpCheck.IsChecked == true;
        _busy = true;
        ResultPanel.Visibility = Visibility.Collapsed;
        OpenFolderBtn.Visibility = Visibility.Collapsed;
        StatusText.Text = "正在请求 SHSH…";
        UpdateUiState();

        try
        {
            var progress = new Progress<string>(message =>
            {
                if (!_busy) return;
                StatusText.Text = message;
            });

            var result = await Task.Run(async () =>
                await ShshRequestService.RequestAsync(
                    model,
                    ecid,
                    _outputDirectory!,
                    useHttp,
                    progress,
                    _cts.Token));

            ShowResult(result);
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = "已取消";
        }
        catch (Exception ex)
        {
            DiagTracer.Trace("ShshRequest", "请求异常: " + ex);
            StatusText.Text = "请求失败：" + ex.Message;
        }
        finally
        {
            _busy = false;
            UpdateUiState();
        }
    }

    private string? SelectedModel()
    {
        if (ModelBox.SelectedItem is ShshModelChoice choice &&
            !string.IsNullOrWhiteSpace(choice.Model))
        {
            return choice.Model;
        }
        return null;
    }

    private void DeviceKindBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressKindChange) return;
        ShshDeviceCategory? category = DeviceKindBox.SelectedItem as ShshDeviceCategory;
        ShowModels(category);
    }

    private void ModelBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateModelModeText();
    }

    private void ShowModels(ShshDeviceCategory? category, string? selectedModel = null)
    {
        ModelBox.ItemsSource = category?.Models;
        ModelBox.SelectedIndex = -1;

        if (category != null && !string.IsNullOrWhiteSpace(selectedModel))
        {
            for (int i = 0; i < category.Models.Count; i++)
            {
                if (string.Equals(category.Models[i].Model, selectedModel,
                        StringComparison.OrdinalIgnoreCase))
                {
                    ModelBox.SelectedIndex = i;
                    break;
                }
            }
        }

        UpdateModelModeText();
        UpdateUiState();
    }

    private void ClearModelSelection()
    {
        _suppressKindChange = true;
        DeviceKindBox.SelectedIndex = -1;
        _suppressKindChange = false;
        ModelBox.ItemsSource = null;
        ModelBox.SelectedIndex = -1;
        UpdateModelModeText();
        UpdateUiState();
    }

    private void UpdateModelModeText()
    {
        ShshDeviceCategory? category = DeviceKindBox.SelectedItem as ShshDeviceCategory;
        string? model = SelectedModel();

        if (category is null)
        {
            ModelModeText.Text = "";
            ModelModeText.Visibility = Visibility.Collapsed;
            return;
        }

        if (string.IsNullOrWhiteSpace(model))
        {
            ModelModeText.Text = "选择型号后判断是 32 位还是 64 位";
        }
        else if (ShshDeviceProfiles.TryGet(model, out _))
        {
            ModelModeText.Text = "32 位：Cydia 优先 + i4tools 补全";
        }
        else if (ShshDeviceProfiles.IsSupportedArm64(model))
        {
            ModelModeText.Text = "64 位：仅获取爱思原始 SHSH（不修补，只保留含 generator 的记录）";
        }
        else
        {
            ModelModeText.Text = "该型号不在支持范围";
        }

        ModelModeText.Visibility = Visibility.Visible;
    }

    private void SelectModel(string? model)
    {
        if (string.IsNullOrWhiteSpace(model))
        {
            ClearModelSelection();
            return;
        }

        ShshDeviceCategory? category = _categories.FirstOrDefault(item =>
            item.Models.Any(choice => string.Equals(choice.Model, model,
                StringComparison.OrdinalIgnoreCase)));
        if (category is null)
        {
            ClearModelSelection();
            return;
        }

        _suppressKindChange = true;
        DeviceKindBox.SelectedItem = category;
        _suppressKindChange = false;
        ShowModels(category, model);
    }

    private void ShowResult(ShshRequestResult result)
    {
        ResultPanel.Visibility = Visibility.Visible;
        if (result.Cancelled)
        {
            ResultTitle.Text = "已取消";
        }
        else if (result.RawOnly)
        {
            ResultTitle.Text = result.Ok
                ? (result.I4Saved > 0
                    ? "请求完成"
                    : "没有找到含 generator 的 SHSH")
                : (result.Files.Count > 0 ? "部分完成" : "请求失败");
        }
        else
        {
            ResultTitle.Text = result.Ok
                ? (result.CydiaSaved + result.I4Saved > 0 ? "请求完成" : "没有找到可请求的 SHSH")
                : (result.Files.Count > 0 ? "部分完成" : "请求失败");
        }

        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(result.Model))
        {
            sb.Append("型号：").Append(result.Model).Append('\n');
        }
        if (!string.IsNullOrWhiteSpace(result.OutputDirectory))
        {
            sb.Append("下载位置：").Append(result.OutputDirectory).Append('\n');
        }
        if (result.RawOnly)
        {
            sb.Append("64 位原始模式：不修补、不补全\n");
            sb.Append("i4tools 原始：").Append(result.I4Saved).Append(" 个（仅含 generator）");
            sb.Append("；不含 generator 跳过：").Append(result.SkippedNoGenerator).Append(" 个");
            sb.Append("；失败：").Append(result.Failures).Append(" 次\n");
        }
        else
        {
            sb.Append("Cydia：").Append(result.CydiaSaved).Append(" 个");
            sb.Append("；i4tools：").Append(result.I4Saved).Append(" 个");
            sb.Append("；Cydia 优先跳过：").Append(result.SkippedByCydia).Append(" 个");
            sb.Append("；iOS 10+ 跳过：").Append(result.SkippedIos10Plus).Append(" 个");
            sb.Append("；失败：").Append(result.Failures).Append(" 次\n");
        }
        if (!string.IsNullOrWhiteSpace(result.Message))
        {
            sb.Append(result.Message).Append('\n');
        }

        string[] files = result.Files
            .Select(Path.GetFileName)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Select(name => name!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (files.Length > 0)
        {
            sb.Append("文件：\n");
            foreach (string file in files)
            {
                sb.Append(file).Append('\n');
            }
        }
        ResultDetail.Text = sb.ToString().TrimEnd();
        StatusText.Text = result.Message;

        OpenFolderBtn.Visibility = !string.IsNullOrWhiteSpace(_outputDirectory)
            ? Visibility.Visible
            : Visibility.Collapsed;
        OpenFolderBtn.IsEnabled = true;
    }

    private void UpdateUiState()
    {
        bool locked = _busy;
        bool manual = _manualMode;

        RequestBtn.IsEnabled = !locked;
        PickFolderBtn.IsEnabled = !locked;
        HttpCheck.IsEnabled = !locked;
        RefreshBtn.IsEnabled = !_busy;
        OtherDeviceLink.IsEnabled = !_busy && _connectedSupported;
        EcidBox.IsEnabled = !locked && manual;
        DeviceKindBox.IsEnabled = !locked && manual;
        ModelBox.IsEnabled = !locked && manual && DeviceKindBox.SelectedItem is ShshDeviceCategory;

        BusyRing.IsActive = _busy;
        BusyRing.Visibility = _busy ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(_outputDirectory) || !Directory.Exists(_outputDirectory)) return;
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{_outputDirectory}\"")
            {
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            DiagTracer.Trace("ShshRequest", "打开下载目录失败: " + ex.Message);
        }
    }

    private void Back_Click(object sender, RoutedEventArgs e)
    {
        if (IsMultiTaskHosted)
        {
            MultiTaskManager.CloseCurrentAndReturn();
            return;
        }
        if (Frame.CanGoBack) Frame.GoBack();
        else if (App.SelectedDeviceIsWireless) Frame.Navigate(typeof(DevicesPage));
        else Frame.Navigate(typeof(ToolboxPage));
    }
}
