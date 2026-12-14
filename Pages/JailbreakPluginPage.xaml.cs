using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Windows.Storage.Pickers;
using iMag.Helpers;
using iMag.Services;

namespace iMag.Pages;

/// <summary>
/// 越狱插件管理（工具箱）。
///
/// 三个分栏：
///   ① 已安装插件 —— dpkg 数据库里的全部包，可搜索、可批量卸载；
///   ② 安装插件 —— 选本机 .deb → 上传到设备暂存目录 → dpkg -i；
///   ③ 安装记录 —— dpkg.log / APT history.log 里的安装、升级、卸载记录，
///      可以导出成 CSV，也可以把设备缓存里的 deb 拷回电脑。
///
/// 为什么记录是「各商店共用」的：Cydia、Sileo、Zebra 最终都调用 dpkg / APT，
/// 所以它们的安装痕迹都落在同一份 dpkg.log 与 history.log 里，不需要逐个商店解析私有数据库。
///
/// 读取清单有 SSH 与 AFC 两条通道；装 / 卸只走 SSH（必须执行 dpkg），
/// 没装 OpenSSH 时页面会直接说明，而不是给一个点了没反应的按钮。
/// </summary>
public sealed partial class JailbreakPluginPage : Page, IMultiTaskHosted
{
    private readonly ObservableCollection<InstalledPlugin> _plugins = new();
    private readonly ObservableCollection<InstallRecord> _records = new();
    private readonly ObservableCollection<DeviceFileEntry> _debs = new();
    private readonly List<InstalledPlugin> _allPlugins = new();

    private string? _udid;
    private bool _sshOk;
    private bool _loading;
    private DebPackageInfo? _pickedDeb;
    private string _section = "installed";

    /// <summary>是否由多任务页承载（返回 = 关闭当前工具实例）。</summary>
    public bool IsMultiTaskHosted { get; set; }

    // ---- 控件（XAML 的代码生成不参与沙箱编译，一律用 FindName 取，不直接引用字段）----
    private Button _refreshBtn = null!;
    private Button _tabInstalled = null!, _tabInstall = null!, _tabHistory = null!;
    private TextBlock _channelText = null!, _sectionHint = null!;
    private TextBlock _installedStatus = null!, _installedEmpty = null!;
    private TextBlock _sshHint = null!, _installStatus = null!, _installLog = null!;
    private TextBlock _debPickText = null!, _debInfoTitle = null!, _debInfoMeta = null!, _debInfoDesc = null!;
    private TextBlock _debCountText = null!, _historyCount = null!, _historyEmpty = null!;
    private TextBox _searchBox = null!, _debDirBox = null!;
    private ListView _pluginList = null!, _debList = null!, _historyList = null!;
    private Border _debInfoBox = null!, _installLogBox = null!;
    private ProgressRing _busyRing = null!;
    private Button _installBtn = null!;
    private Grid _installedPanel = null!, _historyPanel = null!;
    private ScrollViewer _installPanel = null!;

    public JailbreakPluginPage()
    {
        this.InitializeComponent();
        BindControls();

        _pluginList.ItemsSource = _plugins;
        _debList.ItemsSource = _debs;
        _historyList.ItemsSource = _records;

        _debDirBox.Text = AppSettings.Instance.DebImportDir;
        this.Loaded += (_, _) => AnimationHelper.FadeIn(this, AppSettings.Instance.ReduceEffects);
        SelectSection("installed");
    }

    private void BindControls()
    {
        T C<T>(string name) where T : class
        {
            var value = FindName(name) as T;
            if (value == null) App.Log("插件页缺少控件：" + name);
            return value!;
        }

        _refreshBtn = C<Button>("RefreshBtn");
        _tabInstalled = C<Button>("TabInstalled");
        _tabInstall = C<Button>("TabInstall");
        _tabHistory = C<Button>("TabHistory");
        _channelText = C<TextBlock>("ChannelText");
        _sectionHint = C<TextBlock>("SectionHint");
        _installedStatus = C<TextBlock>("InstalledStatus");
        _installedEmpty = C<TextBlock>("InstalledEmpty");
        _sshHint = C<TextBlock>("SshHint");
        _installStatus = C<TextBlock>("InstallStatus");
        _installLog = C<TextBlock>("InstallLog");
        _debPickText = C<TextBlock>("DebPickText");
        _debInfoTitle = C<TextBlock>("DebInfoTitle");
        _debInfoMeta = C<TextBlock>("DebInfoMeta");
        _debInfoDesc = C<TextBlock>("DebInfoDesc");
        _debCountText = C<TextBlock>("DebCountText");
        _historyCount = C<TextBlock>("HistoryCount");
        _historyEmpty = C<TextBlock>("HistoryEmpty");
        _searchBox = C<TextBox>("SearchBox");
        _debDirBox = C<TextBox>("DebDirBox");
        _pluginList = C<ListView>("PluginList");
        _debList = C<ListView>("DebList");
        _historyList = C<ListView>("HistoryList");
        _debInfoBox = C<Border>("DebInfoBox");
        _installLogBox = C<Border>("InstallLogBox");
        _busyRing = C<ProgressRing>("BusyRing");
        _installBtn = C<Button>("InstallBtn");
        _installedPanel = C<Grid>("InstalledPanel");
        _historyPanel = C<Grid>("HistoryPanel");
        _installPanel = C<ScrollViewer>("InstallPanel");
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _udid = e.Parameter as string ?? App.SelectedDeviceUdid;

        if (string.IsNullOrEmpty(_udid))
        {
            _channelText.Text = "未选择设备";
            ShowInstalledEmpty(L.T("JailbreakPlugin.M:ShowInstalledEmpty.2c473601", "请先连接一台已越狱的 iOS 设备。"));
            return;
        }

        SelectSection(_section);
        _ = LoadSnapshotAsync();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
    }

    // ------------------------------------------------------------------ 分栏

    private void Section_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag }) return;
        SelectSection(tag);
    }

    private void SelectSection(string section)
    {
        _section = section;

        _installedPanel.Visibility = section == "installed" ? Visibility.Visible : Visibility.Collapsed;
        _installPanel.Visibility = section == "install" ? Visibility.Visible : Visibility.Collapsed;
        _historyPanel.Visibility = section == "history" ? Visibility.Visible : Visibility.Collapsed;

        ApplyTabStyle(_tabInstalled, section == "installed");
        ApplyTabStyle(_tabInstall, section == "install");
        ApplyTabStyle(_tabHistory, section == "history");

        _sectionHint.Text = section switch
        {
            "install" => "先上传到暂存目录，再调用设备上的 dpkg 安装",
            "history" => "记录来自 dpkg / APT，Cydia、Sileo、Zebra 共用同一份",
            _ => "全部来自设备上的 dpkg 数据库",
        };

        if (section == "install") _ = LoadDebsAsync();
        if (section == "history") _ = LoadHistoryAsync();
    }

    private static void ApplyTabStyle(Button button, bool active)
    {
        button.FontWeight = active ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal;
        try
        {
            button.Foreground = active
                ? (Brush)Application.Current.Resources["AppTextBrush"]
                : new SolidColorBrush(Microsoft.UI.Colors.Gray);
        }
        catch { }
    }

    // ------------------------------------------------------------------ 读清单

    private async Task LoadSnapshotAsync()
    {
        if (_loading || string.IsNullOrEmpty(_udid)) return;
        _loading = true;
        SetBusy(true);
        _channelText.Text = "正在读取设备上的插件清单…";

        try
        {
            var snapshot = await Task.Run(() => JailbreakPlugins.Load(_udid!));
            ApplySnapshot(snapshot);
        }
        catch (Exception ex)
        {
            _channelText.Text = "读取失败：" + ex.Message;
            App.Log("读取插件清单失败: " + ex.Message);
        }
        finally
        {
            _loading = false;
            SetBusy(false);
        }
    }

    private void ApplySnapshot(PluginSnapshot snapshot)
    {
        _allPlugins.Clear();
        _allPlugins.AddRange(snapshot.Packages);

        _sshOk = snapshot.Channel.Contains("SSH", StringComparison.OrdinalIgnoreCase);
        _installBtn.IsEnabled = _sshOk;
        _sshHint.Visibility = _sshOk ? Visibility.Collapsed : Visibility.Visible;
        _sshHint.Text = "没有检测到 OpenSSH：可以读取插件清单，但安装 / 卸载需要在设备上安装 OpenSSH 后重试。";

        if (snapshot.TweakFiles.Count > 0)
        {
            // 注入目录里的文件也做成「包」的补充信息：不属于某个 dpkg 包的散装 dylib 也要能看到
            var known = new HashSet<string>(_allPlugins.Select(p => p.Package), StringComparer.OrdinalIgnoreCase);
            foreach (var file in snapshot.TweakFiles)
            {
                string name = file.Name;
                if (name.EndsWith(".dylib", StringComparison.OrdinalIgnoreCase)) name = name[..^6];
                else if (name.EndsWith(".plist", StringComparison.OrdinalIgnoreCase)) name = name[..^6];
                if (name.Length == 0 || known.Contains(name)) continue;

                // 只有在 dpkg 里找不到同名包时，才作为「散装文件」列出，避免重复
                if (_allPlugins.Any(p => p.Package.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0)) continue;

                _allPlugins.Add(new InstalledPlugin
                {
                    Package = file.Path,
                    Name = name + (file.Disabled ? "（已停用）" : ""),
                    Version = "",
                    Description = L.T("JailbreakPlugin.Description.1239b1d8", "插件注入目录里的文件，没有对应的 dpkg 包记录。"),
                    Status = "file",
                    Installed = !file.Disabled,
                });
            }
        }

        _channelText.Text = snapshot.Ok
            ? $"通道 {(snapshot.Channel.Length == 0 ? "未知" : snapshot.Channel)} · 包 {snapshot.Packages.Count} 个（已安装 {snapshot.InstalledCount}）"
              + L.F("JailbreakPlugin.F.6035b1de", " · 注入目录 {0} 个文件", "", snapshot.TweakFiles.Count)
              + (snapshot.RootPrefix.Length > 0 ? " · 根目录 " + snapshot.RootPrefix : "")
            : "没有读到插件清单";

        if (!snapshot.Ok)
        {
            string detail = string.IsNullOrWhiteSpace(snapshot.Detail) ? "" : "\n" + snapshot.Detail;
            ShowInstalledEmpty("这台设备上没有读到 dpkg 数据库。\n\n"
                + "插件管理只适用于已越狱的设备；如果已越狱，请确认设备上安装了 OpenSSH 或 afc2add。"
                + detail);
            return;
        }

        ApplyFilter();
    }

    private void ApplyFilter()
    {
        string query = _searchBox.Text?.Trim() ?? "";
        var filtered = _allPlugins.Where(p => p.Matches(query)).ToList();

        _plugins.Clear();
        foreach (var plugin in filtered) _plugins.Add(plugin);

        _installedEmpty.Visibility = filtered.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (filtered.Count == 0)
            _installedEmpty.Text = _allPlugins.Count == 0
                ? "设备上没有已安装的包。"
                : "没有匹配的插件。";
    }

    private void ShowInstalledEmpty(string text)
    {
        _allPlugins.Clear();
        _plugins.Clear();
        _installedEmpty.Text = text;
        _installedEmpty.Visibility = Visibility.Visible;
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) => ApplyFilter();

    // ------------------------------------------------------------------ deb 暂存目录

    private async Task LoadDebsAsync()
    {
        if (string.IsNullOrEmpty(_udid)) return;

        string dir = AppSettings.Instance.DebImportDir;
        _debCountText.Text = "正在读取…";

        try
        {
            var (list, error) = await Task.Run(() =>
            {
                var items = JailbreakPlugins.ListDebs(_udid!, dir, out string err);
                return (items, err);
            });

            _debs.Clear();
            foreach (var item in list) _debs.Add(item);

            _debCountText.Text = string.IsNullOrEmpty(error)
                ? (list.Count == 0 ? "目录里没有 deb" : L.F("JailbreakPlugin.F.2d50abff", "{0} 个 deb", "", list.Count))
                : error;
        }
        catch (Exception ex)
        {
            _debCountText.Text = "读取失败：" + ex.Message;
        }
    }

    private void SaveDebDir_Click(object sender, RoutedEventArgs e)
    {
        AppSettings.Instance.DebImportDir = _debDirBox.Text;
        _debDirBox.Text = AppSettings.Instance.DebImportDir;
        SetInstallStatus(L.T("JailbreakPlugin.M:SetInstallStatus.ebd36670", "暂存目录已保存"));
        _ = LoadDebsAsync();
    }

    private void ResetDebDir_Click(object sender, RoutedEventArgs e)
    {
        AppSettings.Instance.DebImportDir = JailbreakPlugins.DefaultDebDir;
        _debDirBox.Text = AppSettings.Instance.DebImportDir;
        SetInstallStatus(L.T("JailbreakPlugin.M:SetInstallStatus.2e9ec9f0", "已恢复默认目录"));
        _ = LoadDebsAsync();
    }

    // ------------------------------------------------------------------ 选包 / 安装

    private async void PickDeb_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FileOpenPicker();
            picker.FileTypeFilter.Add(".deb");
            AttachPicker(picker);

            var files = await picker.PickMultipleFilesAsync();
            if (files == null || files.Count == 0) return;
            if (files.Count > 1) SetInstallStatus(L.F("JailbreakPlugin.F.c5fe1fc0", "一次只安装一个包，已选择第一个：{0}", "", files[0].Name));

            string path = files[0].Path;
            _pickedDeb = await Task.Run(() => DebPackage.Read(path));
            RenderDebInfo(_pickedDeb);
        }
        catch (Exception ex)
        {
            SetInstallStatus("选择文件失败：" + ex.Message);
        }
    }

    private void RenderDebInfo(DebPackageInfo info)
    {
        _debInfoBox.Visibility = Visibility.Visible;
        _debPickText.Text = Path.GetFileName(info.FilePath);

        if (info.Parsed)
        {
            _debInfoTitle.Text = info.DisplayName + (info.Version.Length > 0 ? "  " + info.Version : "");
            var meta = new StringBuilder();
            meta.Append("包名 ").Append(info.Package);
            if (info.Architecture.Length > 0) meta.Append(" · 架构 ").Append(info.Architecture);
            if (info.Section.Length > 0) meta.Append(" · ").Append(info.Section);
            if (info.Author.Length > 0) meta.Append(" · ").Append(info.Author);
            meta.Append(" · ").Append(info.SizeText);
            if (info.Depends.Length > 0) meta.Append('\n').Append("依赖：").Append(info.Depends);
            _debInfoMeta.Text = meta.ToString();
            _debInfoDesc.Text = info.Description;
            _debInfoDesc.Visibility = string.IsNullOrWhiteSpace(info.Description)
                ? Visibility.Collapsed : Visibility.Visible;
        }
        else
        {
            _debInfoTitle.Text = Path.GetFileName(info.FilePath);
            _debInfoMeta.Text = info.SizeText + " · 读不到包内 control 信息（仍然可以安装）";
            _debInfoDesc.Visibility = Visibility.Collapsed;
        }
    }

    private async void Install_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_udid)) { SetInstallStatus(L.T("DataManager.M:SetStatus.4712ecc2", "未连接设备")); return; }
        if (_pickedDeb == null) { SetInstallStatus(L.T("JailbreakPlugin.M:SetInstallStatus.854eb3f9", "请先选择 .deb 文件")); return; }

        string dir = AppSettings.Instance.DebImportDir;
        string title = _pickedDeb.Title;
        string package = _pickedDeb.Package;

        var dialog = new AppDialogContent
        {
            RequestedTheme = ThemeHelper.DialogTheme(),
            Title = L.T("JailbreakPlugin.Title.810f4b53", "安装越狱插件"),
            Content = L.F("JailbreakPlugin.F.4f3a10dd", "将把 {0} 上传到设备上的\n{1}\n\n然后调用 dpkg 安装", "", title, dir)
                    + (package.Length > 0 ? "（包名 " + package + "）" : "") + "。\n\n"
                    + "安装会修改系统分区里的插件目录，建议装完重启桌面。",
            PrimaryButtonText = L.T("JailbreakPlugin.PrimaryButtonText.002f5fe0", "安装"),
            CloseButtonText = L.T("ActivationDialog.CloseButtonText.002b540a", "取消"),
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = this.XamlRoot,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        SetBusy(true);
        SetInstallStatus(L.T("JailbreakPlugin.M:SetInstallStatus.722b9aff", "正在上传并安装…"));
        _installLog.Text = "";
        _installLogBox.Visibility = Visibility.Visible;

        try
        {
            var result = await Task.Run(() =>
            {
                var r = JailbreakPlugins.Install(_udid!, _pickedDeb!.FilePath, dir, out string remote);
                return (r, remote);
            });

            _installLog.Text = string.IsNullOrWhiteSpace(result.r.Log) ? "（设备没有返回输出）" : result.r.Log;
            SetInstallStatus(result.r.Ok
                ? L.F("JailbreakPlugin.F.1bb004f2", "安装完成：{0}", "", Path.GetFileName(result.remote))
                : "安装失败：" + result.r.Error);

            if (result.r.Ok)
            {
                _ = LoadDebsAsync();
                _ = LoadSnapshotAsync();
            }
            else
            {
                await ShowLogAsync("安装失败", result.r.Error, result.r.Log);
            }
        }
        catch (Exception ex)
        {
            SetInstallStatus("安装失败：" + ex.Message);
            App.Log("安装 deb 失败: " + ex.Message);
        }
        finally { SetBusy(false); }
    }

    private async void InstallExisting_Click(object sender, RoutedEventArgs e)
    {
        if (_udid == null || _debList.SelectedItem is not DeviceFileEntry entry) { SetInstallStatus(L.T("JailbreakPlugin.M:SetInstallStatus.189a90f0", "请先选择一个 deb")); return; }

        var dialog = new AppDialogContent
        {
            RequestedTheme = ThemeHelper.DialogTheme(),
            Title = L.T("JailbreakPlugin.Title.8c054c30", "安装设备上的 deb"),
            Content = "将在这台设备上安装：\n" + entry.Path,
            PrimaryButtonText = L.T("JailbreakPlugin.PrimaryButtonText.002f5fe0", "安装"),
            CloseButtonText = L.T("ActivationDialog.CloseButtonText.002b540a", "取消"),
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = this.XamlRoot,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        SetBusy(true);
        SetInstallStatus(L.T("JailbreakPlugin.M:SetInstallStatus.cafb5951", "正在安装…"));
        _installLogBox.Visibility = Visibility.Visible;

        try
        {
            var result = await Task.Run(() => JailbreakPlugins.InstallFromPath(_udid!, entry.Path));
            _installLog.Text = string.IsNullOrWhiteSpace(result.Log) ? "（设备没有返回输出）" : result.Log;
            SetInstallStatus(result.Ok ? "安装完成" : "安装失败：" + result.Error);
            if (result.Ok) _ = LoadSnapshotAsync();
            else await ShowLogAsync("安装失败", result.Error, result.Log);
        }
        catch (Exception ex)
        {
            SetInstallStatus("安装失败：" + ex.Message);
            App.Log("安装设备上的 deb 失败: " + ex.Message);
        }
        finally { SetBusy(false); }
    }

    private async void Uninstall_Click(object sender, RoutedEventArgs e)
    {
        if (_udid == null) return;

        var selected = _pluginList.SelectedItems.OfType<InstalledPlugin>().ToList();
        if (selected.Count == 0) { SetInstalledStatus(L.T("JailbreakPlugin.M:SetInstalledStatus.61ed7602", "请先勾选要卸载的插件")); return; }

        // 散装文件没有包名，交给「数据管理 → 文件」删；这里只处理 dpkg 包
        var packages = selected.Where(p => IsPackageEntry(p)).Select(p => p.Package).Distinct().ToList();
        if (packages.Count == 0)
        {
            SetInstalledStatus(L.T("JailbreakPlugin.M:SetInstalledStatus.16045ac7", "选中的是插件目录里的散装文件，请在「数据管理 → 文件」里删除"));
            return;
        }

        if (!await ConfirmUninstallAsync(packages)) return;

        SetBusy(true);
        SetInstalledStatus(L.T("JailbreakPlugin.M:SetInstalledStatus.c8e20de0", "正在卸载…"));

        try
        {
            var purge = _purgeChecked;
            var result = await Task.Run(() => JailbreakPlugins.Uninstall(_udid!, packages, purge));

            if (result.Ok)
            {
                SetInstalledStatus(L.F("JailbreakPlugin.F.45064e58", "已卸载 {0} 个插件，重启桌面后生效", "", packages.Count));
                await LoadSnapshotAsync();
            }
            else
            {
                SetInstalledStatus("卸载失败：" + result.Error);
                await ShowLogAsync("卸载失败", result.Error, result.Log);
            }
        }
        catch (Exception ex)
        {
            SetInstalledStatus("卸载失败：" + ex.Message);
        }
        finally { SetBusy(false); }
    }

    private bool _purgeChecked;

    /// <summary>卸载确认框：列出包名，并带一个「同时删除配置文件」的勾选。</summary>
    private async Task<bool> ConfirmUninstallAsync(IReadOnlyList<string> packages)
    {
        _purgeChecked = false;

        var check = new CheckBox { Content = L.T("JailbreakPlugin.Content.a2aa9edc", "同时删除配置文件（dpkg -P）"), IsChecked = false };
        check.Checked += (_, _) => _purgeChecked = true;
        check.Unchecked += (_, _) => _purgeChecked = false;

        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(new TextBlock
        {
            Text = L.F("JailbreakPlugin.F.de115bec", "将从设备上卸载 {0} 个插件：\n", "", packages.Count) + string.Join("\n", packages.Take(20))
                 + (packages.Count > 20 ? L.F("DataManager.F.069afab7", "\n… 等 {0} 个", "", packages.Count) : ""),
            TextWrapping = TextWrapping.Wrap,
        });
        panel.Children.Add(check);
        panel.Children.Add(new TextBlock
        {
            Text = L.T("JailbreakPlugin.Text.bf8de5a2", "卸载后需要重启桌面才会生效。"),
            FontSize = 12,
            Opacity = 0.7,
        });

        var dialog = new AppDialogContent
        {
            RequestedTheme = ThemeHelper.DialogTheme(),
            Title = L.T("JailbreakPlugin.Title.5503c779", "卸载插件"),
            Content = panel,
            PrimaryButtonText = L.T("Apps.PrimaryButtonText.002b45e5", "卸载"),
            CloseButtonText = L.T("ActivationDialog.CloseButtonText.002b540a", "取消"),
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = this.XamlRoot,
        };

        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    /// <summary>dpkg 包名（不是以 / 开头的散装文件路径）。</summary>
    private static bool IsPackageEntry(InstalledPlugin plugin)
        => !plugin.Package.StartsWith("/", StringComparison.Ordinal);

    private async void Respring_Click(object sender, RoutedEventArgs e)
    {
        if (_udid == null) return;

        var dialog = new AppDialogContent
        {
            RequestedTheme = ThemeHelper.DialogTheme(),
            Title = L.T("JailbreakPlugin.Title.9fae290c", "重启桌面"),
            Content = L.T("JailbreakPlugin.Content.15111fe9", "会让 SpringBoard 重新加载（respring），设备不会重启，正在运行的应用会被关闭。"),
            PrimaryButtonText = L.T("DataManager.PrimaryButtonText.00416f22", "继续"),
            CloseButtonText = L.T("ActivationDialog.CloseButtonText.002b540a", "取消"),
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = this.XamlRoot,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        SetBusy(true);
        try
        {
            var result = await Task.Run(() => JailbreakPlugins.Respring(_udid));
            string message = result.Ok ? "已让桌面重新加载" : "操作失败：" + result.Error;
            SetInstallStatus(message);
            SetInstalledStatus(message);
        }
        catch (Exception ex)
        {
            SetInstalledStatus("操作失败：" + ex.Message);
        }
        finally { SetBusy(false); }
    }

    // ------------------------------------------------------------------ 暂存目录里的 deb

    private async void DeleteExisting_Click(object sender, RoutedEventArgs e)
    {
        if (_udid == null || _debList.SelectedItem is not DeviceFileEntry entry) return;

        var dialog = new AppDialogContent
        {
            RequestedTheme = ThemeHelper.DialogTheme(),
            Title = L.T("JailbreakPlugin.Title.8f940b94", "删除设备上的 deb"),
            Content = "将移到设备回收站（" + DeviceFileSystem.TrashRoot + "）：\n" + entry.Path,
            PrimaryButtonText = L.T("DataManager.PrimaryButtonText.00416f22", "继续"),
            CloseButtonText = L.T("ActivationDialog.CloseButtonText.002b540a", "取消"),
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = this.XamlRoot,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        // 任何删除都要两道确认；deb 若放在系统分区 / 关键数据区，还要逐字输入 YESyes
        bool needsTyped = DeviceWriteGuard.NeedsTypedConfirm(entry.Path);

        var confirm = new AppDialogContent
        {
            RequestedTheme = ThemeHelper.DialogTheme(),
            Title = needsTyped ? "删除关键位置的 deb（危险）" : "再确认一次",
            Content = L.T("JailbreakPlugin.Content.f6655c98", "确认把这个 deb 移出原位置？"),
            PrimaryButtonText = L.T("DataManager.PrimaryButtonText.47d97222", "确认删除"),
            CloseButtonText = L.T("ActivationDialog.CloseButtonText.002b540a", "取消"),
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = this.XamlRoot,
        };

        if (needsTyped)
        {
            var panel = new StackPanel { Spacing = 8 };
            panel.Children.Add(new TextBlock
            {
                Text = L.T("JailbreakPlugin.Content.f6655c98", "确认把这个 deb 移出原位置？"),
                TextWrapping = TextWrapping.Wrap,
            });
            panel.Children.Add(new TextBlock
            {
                Text = "这个位置属于关键区域，删除后导致的问题后果自负。\n"
                     + L.F("JailbreakPlugin.F.089bb2ec", "确认请逐字输入 {0}（区分大小写）。", "", DeviceWriteGuard.TypedConfirmWord),
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12,
                Foreground = new SolidColorBrush(Microsoft.UI.Colors.OrangeRed),
            });

            var box = new TextBox
            {
                PlaceholderText = DeviceWriteGuard.TypedConfirmWord,
                FontFamily = new FontFamily("Consolas"),
            };
            panel.Children.Add(box);

            confirm.Content = panel;
            confirm.IsPrimaryButtonEnabled = false;
            box.TextChanged += (s, e) =>
                confirm.IsPrimaryButtonEnabled =
                    string.Equals((box.Text ?? "").Trim(), DeviceWriteGuard.TypedConfirmWord, StringComparison.Ordinal);
        }

        if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;

        try
        {
            string trash = "";
            var result = await Task.Run(() =>
            {
                var r = DeviceFileSystem.Delete(_udid, new[] { entry.Path }, out string folder, needsTyped);
                trash = folder;
                return r;
            });
            SetInstallStatus(result.Ok ? "已移入回收站 " + trash : result.Error);
            await LoadDebsAsync();
        }
        catch (Exception ex)
        {
            SetInstallStatus("删除失败：" + ex.Message);
        }
    }

    private async void ExportExisting_Click(object sender, RoutedEventArgs e)
    {
        if (_udid == null || _debList.SelectedItem is not DeviceFileEntry entry) return;

        var folder = await PickFolderAsync();
        if (folder == null) return;

        string target = UniquePath(folder, entry.Name);
        SetInstallStatus(L.T("JailbreakPlugin.M:SetInstallStatus.cafd6c7b", "正在导出…"));
        try
        {
            var result = await Task.Run(() => DeviceFileSystem.Download(_udid, entry.Path, target));
            SetInstallStatus(result.Ok ? "已导出到 " + target : result.Error);
        }
        catch (Exception ex)
        {
            SetInstallStatus("导出失败：" + ex.Message);
        }
    }

    // ------------------------------------------------------------------ 安装记录

    private async Task LoadHistoryAsync()
    {
        if (string.IsNullOrEmpty(_udid)) return;

        _historyCount.Text = "正在读取安装记录…";
        try
        {
            var history = await Task.Run(() => JailbreakPlugins.LoadHistory(_udid!));

            _records.Clear();
            foreach (var record in history.Records) _records.Add(record);

            if (!history.Ok)
            {
                _historyEmpty.Text = history.Detail ?? "没有读到安装记录。";
                _historyEmpty.Visibility = Visibility.Visible;
                _historyCount.Text = "没有读到安装记录";
                return;
            }

            _historyEmpty.Visibility = history.Records.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (history.Records.Count == 0) _historyEmpty.Text = "设备上还没有安装记录。";

            _historyCount.Text = L.F("JailbreakPlugin.F.ee17d409", "{0} 条记录 · 设备缓存里 {1} 个 deb", "", history.Records.Count, history.CachedDebs.Count)
                               + (string.IsNullOrWhiteSpace(history.Detail) ? "" : " · " + history.Detail);
        }
        catch (Exception ex)
        {
            _historyCount.Text = "读取失败：" + ex.Message;
        }
    }

    private async void ExportHistory_Click(object sender, RoutedEventArgs e)
    {
        if (_records.Count == 0) { _historyCount.Text = "没有可导出的记录"; return; }

        var folder = await PickFolderAsync();
        if (folder == null) return;

        try
        {
            var csv = new StringBuilder();
            csv.AppendLine("时间,操作,包名,版本,来源");
            foreach (var record in _records)
                csv.AppendLine(string.Join(",",
                    Csv(record.TimeText), Csv(record.Action), Csv(record.Package), Csv(record.Version), Csv(record.Source)));

            string path = UniquePath(folder, L.F("JailbreakPlugin.F.12ba3689", "插件安装记录-{0:yyyyMMdd-HHmmss}.csv", "", DateTime.Now));
            File.WriteAllText(path, csv.ToString(), new UTF8Encoding(true));
            _historyCount.Text = "已导出 " + path;
        }
        catch (Exception ex)
        {
            _historyCount.Text = "导出失败：" + ex.Message;
        }
    }

    private static string Csv(string value)
    {
        string text = value ?? "";
        return text.Contains(',') || text.Contains('"') || text.Contains('\n')
            ? "\"" + text.Replace("\"", "\"\"") + "\""
            : text;
    }

    private async void ExportCachedDebs_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_udid)) return;

        var folder = await PickFolderAsync();
        if (folder == null) return;

        SetBusy(true);
        _historyCount.Text = "正在读取设备缓存…";
        try
        {
            var history = await Task.Run(() => JailbreakPlugins.LoadHistory(_udid));
            if (history.CachedDebs.Count == 0)
            {
                _historyCount.Text = "设备缓存里没有 deb（/var/cache/apt/archives 为空）";
                return;
            }

            int ok = 0, failed = 0;
            foreach (var remote in history.CachedDebs)
            {
                string name = Path.GetFileName(remote);
                var result = await Task.Run(() => DeviceFileSystem.Download(_udid, remote, UniquePath(folder, name)));
                if (result.Ok) ok++; else failed++;
            }

            _historyCount.Text = failed == 0
                ? L.F("JailbreakPlugin.F.8d7ef2ca", "已导出 {0} 个 deb 到 {1}", "", ok, folder)
                : L.F("JailbreakPlugin.F.dc5265cc", "导出完成：成功 {0}，失败 {1}", "", ok, failed);
        }
        catch (Exception ex)
        {
            _historyCount.Text = "导出失败：" + ex.Message;
        }
        finally { SetBusy(false); }
    }

    private async void UninstallRecord_Click(object sender, RoutedEventArgs e)
    {
        if (_udid == null) return;
        if (_historyList.SelectedItem is not InstallRecord record)
        {
            _historyCount.Text = "请先在列表里选择一条记录";
            return;
        }
        if (string.IsNullOrWhiteSpace(record.Package)) return;

        if (!await ConfirmUninstallAsync(new[] { record.Package })) return;

        SetBusy(true);
        try
        {
            var result = await Task.Run(() => JailbreakPlugins.Uninstall(_udid, new[] { record.Package }, _purgeChecked));
            if (result.Ok)
            {
                _historyCount.Text = L.F("JailbreakPlugin.F.81e93d22", "已卸载 {0}，重启桌面后生效", "", record.Package);
                await LoadSnapshotAsync();
                await LoadHistoryAsync();
            }
            else
            {
                _historyCount.Text = "卸载失败：" + result.Error;
                await ShowLogAsync("卸载失败", result.Error, result.Log);
            }
        }
        catch (Exception ex)
        {
            _historyCount.Text = "卸载失败：" + ex.Message;
        }
        finally { SetBusy(false); }
    }

    private async void ClearHistory_Click(object sender, RoutedEventArgs e)
    {
        if (_udid == null) return;

        var dialog = new AppDialogContent
        {
            RequestedTheme = ThemeHelper.DialogTheme(),
            Title = L.T("JailbreakPlugin.Title.c9f9b66a", "清理安装记录"),
            Content = "会清空设备上的 /var/log/dpkg.log 与 /var/log/apt/history.log。\n\n"
                    + "这只删除记录，不影响已安装的插件；旋转出来的旧日志（.1）会保留。",
            PrimaryButtonText = L.T("JailbreakPlugin.PrimaryButtonText.0038c095", "清理"),
            CloseButtonText = L.T("ActivationDialog.CloseButtonText.002b540a", "取消"),
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = this.XamlRoot,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        try
        {
            var result = await Task.Run(() => JailbreakPlugins.ClearHistory(_udid));
            _historyCount.Text = result.Ok ? "安装记录已清空" : result.Error;
            if (result.Ok) await LoadHistoryAsync();
        }
        catch (Exception ex)
        {
            _historyCount.Text = "清理失败：" + ex.Message;
        }
    }

    // ------------------------------------------------------------------ 公共

    private void Refresh_Click(object sender, RoutedEventArgs e)
    {
        DiagTracer.Trace("Plugins", "手动刷新插件清单");
        _ = LoadSnapshotAsync();
        if (_section == "install") _ = LoadDebsAsync();
        if (_section == "history") _ = LoadHistoryAsync();
    }

    private void SetBusy(bool busy)
    {
        _busyRing.IsActive = busy;
        _refreshBtn.IsEnabled = !busy;
        _installBtn.IsEnabled = !busy && _sshOk;
    }

    private void SetInstallStatus(string text)
    {
        _installStatus.Text = text ?? "";
    }

    private void SetInstalledStatus(string text)
    {
        _installedStatus.Text = text ?? "";
        _installedStatus.Visibility = string.IsNullOrWhiteSpace(text) ? Visibility.Collapsed : Visibility.Visible;
    }

    private async Task ShowLogAsync(string title, string error, string log)
    {
        var panel = new StackPanel { Spacing = 8 };
        if (!string.IsNullOrWhiteSpace(error))
            panel.Children.Add(new TextBlock { Text = error, TextWrapping = TextWrapping.Wrap });
        if (!string.IsNullOrWhiteSpace(log))
        {
            panel.Children.Add(new ScrollViewer
            {
                MaxHeight = 300,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = new TextBlock
                {
                    Text = log,
                    FontFamily = new FontFamily("Consolas"),
                    FontSize = 11,
                    TextWrapping = TextWrapping.NoWrap,
                    IsTextSelectionEnabled = true,
                },
            });
        }

        var dialog = new AppDialogContent
        {
            RequestedTheme = ThemeHelper.DialogTheme(),
            Title = title,
            Content = panel,
            CloseButtonText = L.T("ShareActions.CloseButtonText.002a43c6", "关闭"),
            XamlRoot = this.XamlRoot,
        };
        await dialog.ShowAsync();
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

    private void AttachPicker(object picker)
    {
        try
        {
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);
            WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
        }
        catch (Exception ex) { App.Log("初始化文件选择器失败（忽略）: " + ex.Message); }
    }

    private async Task<string?> PickFolderAsync()
    {
        try
        {
            var picker = new FolderPicker();
            picker.FileTypeFilter.Add("*");
            AttachPicker(picker);
            var folder = await picker.PickSingleFolderAsync();
            return folder?.Path;
        }
        catch (Exception ex)
        {
            App.Log("选择目录失败: " + ex.Message);
            return null;
        }
    }

    private static string UniquePath(string dir, string name)
    {
        string path = Path.Combine(dir, name);
        if (!File.Exists(path)) return path;

        string stem = Path.GetFileNameWithoutExtension(name);
        string ext = Path.GetExtension(name);
        for (int i = 1; i < 1000; i++)
        {
            path = Path.Combine(dir, $"{stem} ({i}){ext}");
            if (!File.Exists(path)) return path;
        }
        return Path.Combine(dir, Guid.NewGuid().ToString("N") + ext);
    }
}
