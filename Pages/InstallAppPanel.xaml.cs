using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.Storage.Streams;
using iMag.Services;

namespace iMag.Pages;

/// <summary>
/// 「安装应用」页内浮层：中间一个 app 图标大小的虚线空位，把 .ipa 拖进来（支持多选），
/// 点「安装」后由 <see cref="AppsPage"/> 在应用列表里逐个安装并显示进度。
///
/// ★ 这里刻意不用 ContentDialog：ContentDialog 属于 Popup 层，WinUI 3 的拖放命中测试
///   到不了 Popup 内容，鼠标会变成「禁止」符号，DragOver / Drop 完全不触发。
///   做成页面里的浮层后拖放走同一棵视觉树，同时可以用 Border.CornerRadius 做真正的圆角。
///
/// 解析也在这里做（<see cref="IpaAnalyzer"/>）：用户拖进来立刻能看到
/// 「这是哪个应用 / 什么版本 / 能不能装」，不用等点了安装才报错。
/// </summary>
public sealed partial class InstallAppPanel : UserControl
{
    private readonly ObservableCollection<IpaPackage> _packages = new();

    /// <summary>「安装」= 带回选中的包；「取消 / 关闭」= 带回空列表。</summary>
    private TaskCompletionSource<IReadOnlyList<IpaPackage>>? _pending;

    private bool _working;   // 正在解析，避免重复拖入
    private bool _dragLogged;
    private int _visibilityGen;   // 显示代际：淡出收尾时判断"这层是不是已经被重新打开了"

    public InstallAppPanel()
    {
        this.InitializeComponent();
        PkgList.ItemsSource = _packages;
        _packages.CollectionChanged += (_, _) => UpdateState();
        UpdateState();

        // 排障用：提权运行时 XAML 的拖放事件会被 UIPI 整个拦掉，
        // 由 WindowDragDropBridge 用 WM_DROPFILES 兜底；这里留一条记录方便对日志。
        try
        {
            if (Environment.IsPrivilegedProcess)
                App.Log("安装浮层：进程以管理员权限运行，走 WM_DROPFILES 桥接收文件");
        }
        catch { }
    }

    /// <summary>显示浮层并等待用户决定。返回空集合表示取消。</summary>
    public Task<IReadOnlyList<IpaPackage>> ShowAsync()
    {
        _packages.Clear();
        UpdateState();

        // 代际令牌：连着开关两次时，上一次的淡出收尾不能把这一次刚打开的浮层又收起来
        _visibilityGen++;
        Visibility = Visibility.Visible;
        Helpers.AnimationHelper.DialogIn(Card, Root, AppSettings.Instance.ReduceEffects);

        // 不指定 RunContinuationsAsynchronously：让 await 的后续代码回到 UI 线程
        // （调用方紧接着要操作 ListView / 按钮）。
        _pending = new TaskCompletionSource<IReadOnlyList<IpaPackage>>();
        return _pending.Task;
    }

    /// <summary>把外部（窗口级拖放 / WM_DROPFILES 桥接）拿到的文件路径加进列表并解析。</summary>
    public Task AddPathsAsync(IEnumerable<string> paths) => AddFilesAsync(paths);

    /// <summary>收起浮层（带动画）。调用方不需要再管 Visibility。</summary>
    public void Hide()
    {
        int gen = _visibilityGen;
        _ = HideAnimatedAsync(gen);
    }

    /// <summary>
    /// 与 ContentDialog 同节奏的退场：167ms 缩到 1.05 并淡出，之后才真正 Collapsed。
    /// 先记代际：中途又被 ShowAsync 打开时，这里不能把新开的浮层收掉。
    /// </summary>
    private async Task HideAnimatedAsync(int gen)
    {
        await Helpers.AnimationHelper.DialogOutAsync(Card, Root, AppSettings.Instance.ReduceEffects);
        if (gen != _visibilityGen) return;
        Visibility = Visibility.Collapsed;
    }

    private void Finish(bool install)
    {
        var tcs = _pending;
        _pending = null;
        Hide();
        tcs?.TrySetResult(install ? _packages.ToList() : Array.Empty<IpaPackage>());
    }

    private void UpdateState()
    {
        bool anyValid = _packages.Any(p => p.IsValid);
        InstallBtn.IsEnabled = anyValid && !_working;
        PkgList.Visibility = _packages.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        // 解析中的文案由 AddFilesAsync 逐条写（「正在解析 xxx.ipa …」），这里不要覆盖
        if (!_working)
            DropHint.Text = _packages.Count == 0
                ? "把 IPA 拖到这里，可一次拖多个"
                : L.F("InstallAppPanel.F.75e88b39", "已添加 {0} 个，可继续拖入", "", _packages.Count);
        DropBorder.Opacity = _packages.Count == 0 ? 0.7 : 1.0;
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        if (_working) return;   // 解析中先别关，解析完自然会刷新
        Finish(false);
    }

    private void Install_Click(object sender, RoutedEventArgs e)
    {
        if (_working) return;
        if (!_packages.Any(p => p.IsValid)) return;   // 一个能装的都没有时不关闭
        Finish(true);
    }

    // ---- 选择文件 ----

    private async void Pick_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FileOpenPicker();
            var win = App.MainWindow;
            if (win != null)
                WinRT.Interop.InitializeWithWindow.Initialize(picker,
                    WinRT.Interop.WindowNative.GetWindowHandle(win));

            picker.FileTypeFilter.Add(".ipa");
            picker.SuggestedStartLocation = PickerLocationId.Downloads;

            var files = await picker.PickMultipleFilesAsync();
            if (files == null || files.Count == 0) return;
            await AddFilesAsync(files.Select(f => f.Path));
        }
        catch (Exception ex)
        {
            App.Log("选择 IPA 文件失败: " + ex.Message);
            DropHint.Text = "打开文件选择器失败：" + ex.Message;
        }
    }

    // ---- 拖放 ----

    private void Root_DragEnter(object sender, DragEventArgs e)
    {
        if (!_dragLogged)
        {
            _dragLogged = true;
            DiagTracer.Trace("安装", "收到拖放进入（DragEnter 已触发）");
        }
        AcceptDrag(e);
    }

    private void Root_DragOver(object sender, DragEventArgs e) => AcceptDrag(e);

    /// <summary>
    /// 必须要设置 AcceptedOperation，否则系统按「不接受」处理 —— 这就是鼠标变成
    /// 禁止符号的直接原因。DragEnter 也要设一次：部分来源在第一次进入时只看这个值。
    /// </summary>
    private void AcceptDrag(DragEventArgs e)
    {
        e.AcceptedOperation = DataPackageOperation.Copy;
        // 标记已处理：主窗口根布局也挂了 DragOver，不拦住的话提示文案会被它覆盖
        e.Handled = true;
        try
        {
            if (e.DragUIOverride != null)
            {
                e.DragUIOverride.Caption = "添加到安装列表";
                e.DragUIOverride.IsCaptionVisible = true;
                e.DragUIOverride.IsGlyphVisible = true;
            }
        }
        catch { /* 某些来源没有 DragUIOverride */ }
        HighlightDrop(true);
    }

    private void Root_DragLeave(object sender, DragEventArgs e)
    {
        _dragLogged = false;
        HighlightDrop(false);
    }

    private async void Root_Drop(object sender, DragEventArgs e)
    {
        HighlightDrop(false);
        if (e.DataView == null || !e.DataView.Contains(StandardDataFormats.StorageItems)) return;

        // 浮层自己接了就不再往主窗口冒泡，否则会把同一批文件再走一遍「打开安装浮层」
        e.Handled = true;

        try
        {
            var items = await e.DataView.GetStorageItemsAsync();
            var paths = items
                .OfType<StorageFile>()
                .Select(f => f.Path)
                .Where(p => p.EndsWith(".ipa", StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (paths.Count == 0)
            {
                DropHint.Text = "只支持 .ipa 文件";
                return;
            }
            DiagTracer.Trace("安装", $"拖入 {paths.Count} 个文件");
            await AddFilesAsync(paths);
        }
        catch (Exception ex)
        {
            App.Log("拖入 IPA 失败: " + ex.Message);
            DropHint.Text = "读取拖入的文件失败：" + ex.Message;
        }
    }

    private void HighlightDrop(bool on)
    {
        try
        {
            DropBorder.StrokeThickness = on ? 2.4 : 1.6;
            DropBorder.Opacity = on ? 1.0 : (_packages.Count == 0 ? 0.7 : 1.0);
            DropGlyph.Opacity = on ? 1.0 : 0.85;
        }
        catch { /* 视觉反馈失败无所谓 */ }
    }

    // ---- 解析 ----

    private async Task AddFilesAsync(IEnumerable<string> paths)
    {
        var fresh = new List<string>();
        foreach (var path in paths.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (string.IsNullOrEmpty(path)) continue;
            if (!path.EndsWith(".ipa", StringComparison.OrdinalIgnoreCase)) continue;
            if (_packages.Any(p => string.Equals(p.FilePath, path, StringComparison.OrdinalIgnoreCase))) continue;
            if (fresh.Any(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase))) continue;
            fresh.Add(path);
        }
        if (fresh.Count == 0) return;

        _working = true;
        PickBtn.IsEnabled = false;
        InstallBtn.IsEnabled = false;
        try
        {
            foreach (var path in fresh)
            {
                DropHint.Text = "正在解析 " + Path.GetFileName(path) + " …";

                IpaPackage pkg;
                try { pkg = await Task.Run(() => IpaAnalyzer.Analyze(path)); }
                catch (Exception ex)
                {
                    pkg = new IpaPackage
                    {
                        FilePath = path,
                        FileName = Path.GetFileName(path),
                        Error = "IPA 解析失败：" + ex.Message
                    };
                    App.Log($"解析 IPA 失败（{path}）: " + ex);
                }

                await ApplyIconAsync(pkg);
                _packages.Add(pkg);
            }
        }
        finally
        {
            _working = false;
            PickBtn.IsEnabled = true;
            UpdateState();
        }
    }

    /// <summary>把包内图标字节解码成 BitmapImage（必须在 UI 线程）。失败就不显示图标。</summary>
    private static async Task ApplyIconAsync(IpaPackage pkg)
    {
        if (pkg.Icon is not { Length: > 0 } bytes) return;
        try
        {
            using var stream = new InMemoryRandomAccessStream();
            var writer = stream.AsStream();
            await writer.WriteAsync(bytes, 0, bytes.Length);
            await writer.FlushAsync();
            stream.Seek(0);

            var bmp = new BitmapImage();
            await bmp.SetSourceAsync(stream);
            pkg.IconSource = bmp;
        }
        catch (Exception ex)
        {
            App.Log($"IPA 图标解码失败（{pkg.FileName}）: {ex.Message}");
        }
    }

    private void Remove_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: IpaPackage pkg })
            _packages.Remove(pkg);
    }
}
