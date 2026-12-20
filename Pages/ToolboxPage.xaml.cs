using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Navigation;
using Windows.Foundation;
using iMag.Helpers;
using iMag.Services;
using System.Numerics;

namespace iMag.Pages;

public sealed partial class ToolboxPage : Page
{
    private ObservableCollection<ToolDef> _favorites = new();
    private List<ToolDef> _filtered = new();

    private string? _currentUdid;
    private bool _subscribed;

    // 拖动状态
    private ToolDef? _dragTool;
    private FrameworkElement? _dragElement;
    private bool _dragFromPinned;
    private bool _dragging;
    private Windows.Foundation.Point _dragStart;
    private readonly HashSet<string> _detached = new();
    private DispatcherQueueTimer? _perspTimer;
    private bool _transitioning;

    // 转场 timer 字段化，OnNavigatedFrom 统一 Stop
    private DispatcherQueueTimer? _flipDoneTimer;
    private DispatcherQueueTimer? _tilesOutTimer;

    public ToolboxPage()
    {
        this.InitializeComponent();
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (!_subscribed) { App.SelectedDeviceChanged += OnGlobalDeviceChanged; _subscribed = true; }
        _currentUdid = App.SelectedDeviceUdid;
        ToolRegistry.RefreshPluginTools();   // 插件安装 / 卸载 / 更新后，工具箱列表跟着变
        RefreshFavorites();
        RefreshAll();

        if (!AppSettings.Instance.ReduceEffects)
        {
            if (Root.IsLoaded) AnimateTilesIn();
            else Root.Loaded += Root_LoadedForAnim;
        }
    }

    private void Root_LoadedForAnim(object sender, RoutedEventArgs e)
    {
        Root.Loaded -= Root_LoadedForAnim;
        AnimateTilesIn();
    }

    private void AnimateTilesIn()
    {
        if (AppSettings.Instance.ReduceEffects) return;

        // 华丽动效已移除：统一使用普通缩放淡入。
        int idx = 0;
        ScaleInItems(FavGrid, ref idx);
        ScaleInItems(AllGrid, ref idx);
    }

    private void ScaleInItems(ItemsControl ic, ref int idx)
    {
        int n = ic.Items.Count;
        for (int j = 0; j < n; j++)
        {
            if (ic.ContainerFromIndex(j) is FrameworkElement fe)
            {
                AnimationHelper.ScaleIn(fe, false, 40 * idx);
                idx++;
            }
        }
    }

    private static void ApplyPerspective(ItemsControl ic)
    {
        try
        {
            float cx = (float)ic.ActualWidth / 2;
            float cy = (float)ic.ActualHeight / 2;
            if (cx > 0 && cy > 0) AnimationHelper.SetPerspective(ic, cx, cy);
        }
        catch { }
    }

    private void FlipItems(ItemsControl ic, ref int idx)
    {
        int n = ic.Items.Count;
        for (int j = 0; j < n; j++)
        {
            if (ic.ContainerFromIndex(j) is FrameworkElement fe)
            {
                AnimationHelper.FlipTileIn(fe, false, 55 * idx);
                idx++;
            }
        }
    }

    public void AnimateTilesOut(Action? onDone)
    {
        if (AppSettings.Instance.ReduceEffects) { onDone?.Invoke(); return; }

        // 华丽动效已移除：直接回调，由 Frame 自带过渡完成切换。
        onDone?.Invoke();
    }

    private void FlipItemsOut(ItemsControl ic, ref int idx)
    {
        int n = ic.Items.Count;
        for (int j = 0; j < n; j++)
        {
            if (ic.ContainerFromIndex(j) is FrameworkElement fe)
            {
                AnimationHelper.FlipTileOut(fe, false, 55 * idx);
                idx++;
            }
        }
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        // 停掉所有可能还在跑的转场 timer，避免页面卸载后回调访问已卸载元素或重复导航
        _perspTimer?.Stop();
        _flipDoneTimer?.Stop();
        _tilesOutTimer?.Stop();

        if (_subscribed) { App.SelectedDeviceChanged -= OnGlobalDeviceChanged; _subscribed = false; }
        base.OnNavigatedFrom(e);
    }

    private void OnGlobalDeviceChanged() => _currentUdid = App.SelectedDeviceUdid;

    // ---- 数据 ----

    /// <summary>工具是否该露出：开发者专用项在未授权时不显示。</summary>
    private static bool CanShow(ToolDef tool) => !tool.DeveloperOnly || DeveloperAccess.Allowed;

    private void RefreshFavorites()
    {
        var list = new ObservableCollection<ToolDef>();
        foreach (var id in AppSettings.Instance.PinnedTools)
        {
            var t = ToolRegistry.All.FirstOrDefault(x => x.Id == id && x.ShowInToolbox);
            if (t != null && CanShow(t) && !list.Contains(t)) list.Add(t);
        }
        _favorites = list;
        FavGrid.ItemsSource = _favorites;
        FavEmpty.Visibility = _favorites.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RefreshAll()
    {
        var q = (SearchBox.Text ?? "").Trim();
        var pinned = AppSettings.Instance.PinnedTools;
        // 注意：不要在这里过滤 _detached。被拖出到独立窗口的工具，其磁贴仍要保留在列表里
        // （与已置顶工具行为一致），直到窗口关闭/吸附回来才消失。否则非置顶工具拖出去后磁贴会凭空消失。
        var baseList = ToolRegistry.All
            .Where(t => t.ShowInToolbox && !pinned.Contains(t.Id) && CanShow(t));
        _filtered = string.IsNullOrEmpty(q)
            ? baseList.ToList()
            : baseList.Where(t =>
                t.Title.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                t.Description.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
        AllGrid.ItemsSource = _filtered;
        EmptyHint.Visibility = _filtered.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) => RefreshAll();

    // ---- 拖动 ----

    private void Tile_Pressed(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.DataContext is not ToolDef tool) return;
        // 右键交给菜单（固定到主页），不进入拖动流程
        if (e.GetCurrentPoint(fe).Properties.IsRightButtonPressed) return;
        _dragTool = tool;
        _dragElement = fe;
        _dragFromPinned = AppSettings.Instance.IsPinned(tool.Id);
        _dragging = false;
        _dragStart = e.GetCurrentPoint(this).Position;
        try { fe.CapturePointer(e.Pointer); } catch { }
        e.Handled = true;
    }

    private void Tile_Moved(object sender, PointerRoutedEventArgs e)
    {
        if (_dragTool == null) return;
        var p = e.GetCurrentPoint(this).Position;
        var pw = e.GetCurrentPoint(null).Position;
        double dx = p.X - _dragStart.X;
        double dy = p.Y - _dragStart.Y;

        if (!_dragging)
        {
            if (Math.Abs(dx) < 6 && Math.Abs(dy) < 6) return;
            _dragging = true;
            ShowGhost(_dragTool, p);
        }
        MoveGhost(p);

        var main = App.MainWindow;
        if (main != null)
        {
            var r = main.Bounds;
            if (pw.X < 0 || pw.Y < 0 || pw.X > r.Width || pw.Y > r.Height)
                DetachCurrent(e.Pointer);
        }
    }

    private void Tile_Released(object sender, PointerRoutedEventArgs e)
    {
        if (_dragTool == null) return;
        var tool = _dragTool;
        var tile = sender as FrameworkElement;
        var p = e.GetCurrentPoint(this).Position;
        var pw = e.GetCurrentPoint(null).Position;
        bool wasDragging = _dragging;
        CleanupDrag(e.Pointer);

        if (!wasDragging)
        {
            OpenTool(tool, tile);
            return;
        }

        var main = App.MainWindow;
        if (main != null)
        {
            var r = main.Bounds;
            if (pw.X < 0 || pw.Y < 0 || pw.X > r.Width || pw.Y > r.Height)
            {
                Detach(tool);
                return;
            }
        }

        bool overFav = IsOverFavorites(p);
        if (overFav && !_dragFromPinned)
        {
            AppSettings.Instance.Pin(tool.Id);
            RefreshFavorites();
            RefreshAll();
        }
        else if (!overFav && _dragFromPinned)
        {
            AppSettings.Instance.Unpin(tool.Id);
            RefreshFavorites();
            RefreshAll();
        }
    }

    private void Tile_Canceled(object sender, PointerRoutedEventArgs e) => CleanupDrag(e.Pointer);

    /// <summary>
    /// 右键工具磁贴：固定到主页快捷 / 取消固定。
    ///
    /// 主页下方那排正方形卡片就是这里勾出来的（顺序同本页「主页快捷」区）——
    /// 拖动置顶与右键菜单写的是同一份设置，两个入口不会打架。
    /// </summary>
    private void Tile_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: ToolDef tool } fe) return;
        e.Handled = true;

        bool pinned = AppSettings.Instance.IsPinned(tool.Id);
        var item = new MenuFlyoutItem { Text = pinned ? "从主页取消固定" : "固定到主页" };
        item.Click += (_, _) =>
        {
            if (pinned) AppSettings.Instance.Unpin(tool.Id);
            else AppSettings.Instance.Pin(tool.Id);
            RefreshFavorites();
            RefreshAll();
        };

        var flyout = new MenuFlyout();
        flyout.Items.Add(item);
        flyout.ShowAt(fe);
    }

    private void DetachCurrent(Pointer pointer)
    {
        var tool = _dragTool;
        CleanupDrag(pointer);
        if (tool != null) Detach(tool);
    }

    private void Detach(ToolDef tool)
    {
        if (App.MainWindow == null) return;
        // 已在独立窗口里就不再拉起第二个；磁贴本身由 RefreshAll 保留，不在此隐藏。
        if (_detached.Contains(tool.Id)) return;
        _detached.Add(tool.Id);
        ToolWindowManager.OpenDetached(
            tool,
            onReattach: _ =>
            {
                _detached.Remove(tool.Id);
                RefreshAll();
                // 吸附回来：收进多任务，而不是继续留在工具箱列表里
                MultiTaskManager.OpenTool(tool, _currentUdid);
                if (Frame.Content is MultiTaskPage mt) mt.Refresh();
                else NavigateToMultiTask();
                if (App.MainWindow is MainWindow mw2) mw2.SelectSidebarItem("MultiTask");
            },
            onClosed: _ => { _detached.Remove(tool.Id); RefreshAll(); });
    }

    private void CleanupDrag(Pointer? pointer)
    {
        if (pointer != null && _dragElement != null)
        {
            try { _dragElement.ReleasePointerCapture(pointer); } catch { }
        }
        _dragElement = null;
        _dragTool = null;
        _dragging = false;
        DragGhost.Visibility = Visibility.Collapsed;
        DragLayer.Visibility = Visibility.Collapsed;
    }

    private void ShowGhost(ToolDef tool, Point p)
    {
        GhostIcon.Glyph = tool.Glyph;
        GhostName.Text = tool.Title;
        DragGhost.Visibility = Visibility.Visible;
        DragLayer.Visibility = Visibility.Visible;
        MoveGhost(p);
    }

    private void MoveGhost(Point p)
    {
        Canvas.SetLeft(DragGhost, p.X - DragGhost.Width / 2);
        Canvas.SetTop(DragGhost, p.Y - DragGhost.Height / 2);
    }

    private bool IsOverFavorites(Windows.Foundation.Point p)
    {
        try
        {
            var m = FavDropZone.TransformToVisual(this);
            var tl = m.TransformPoint(new Windows.Foundation.Point(0, 0));
            var rect = new Windows.Foundation.Rect(tl.X, tl.Y, FavDropZone.ActualWidth, FavDropZone.ActualHeight);
            return rect.Contains(p);
        }
        catch { return false; }
    }

    private void OpenTool(ToolDef tool, FrameworkElement? tile = null)
    {
        if (_transitioning) return;
        AppSettings.Instance.RecordUsage(tool.Id);

        // 工具使用统计（静默，失败不影响任何流程）
        _ = TelemetryService.ReportToolAsync(tool.Id);

        // 工具不再直接替换工具箱页，而是进入「多任务」：保留已打开的工具，可随时切换。
        MultiTaskManager.OpenTool(tool, _currentUdid);
        if (Frame.Content is MultiTaskPage mt) mt.Refresh();
        else NavigateToMultiTask();

        // 把边栏焦点从「工具箱」移到「多任务」，否则再次点击工具箱不会触发 SelectionChanged
        if (App.MainWindow is MainWindow mw) mw.SelectSidebarItem("MultiTask");
    }

    /// <summary>
    /// 导航到多任务页。XAML 层偶尔会抛 0x800F1000（invalid operation，
    /// 常见原因是某个元素仍挂在别的父容器上）。这里绝不把异常抛到 UI 线程——
    /// 一旦抛出去就是整进程崩溃；先尝试重置 Frame 再重试一次。
    /// </summary>
    private void NavigateToMultiTask()
    {
        try
        {
            Frame.Navigate(typeof(MultiTaskPage));
            return;
        }
        catch (Exception ex)
        {
            App.Log("导航到多任务页失败，重置后重试: " + ex);
            DiagTracer.Trace("Toolbox", "Navigate(MultiTaskPage) 首次失败: " + ex.Message);
        }

        try
        {
            // 把 Frame 恢复到干净状态再试一次
            try { Frame.Content = null; } catch { }
            Frame.Navigate(typeof(MultiTaskPage));
        }
        catch (Exception ex)
        {
            App.Log("导航到多任务页仍然失败（已忽略）: " + ex);
            DiagTracer.Trace("Toolbox", "Navigate(MultiTaskPage) 重试仍失败: " + ex.Message);
        }
    }

    /// <summary>
    /// 仿 SmartisanOS 的「图标翻转放大」转场：
    /// 1) 一开始就隐藏卡片内容，只剩纯色块 → 立刻开始翻转 + 放大铺满；
    /// 2) 翻到 140°~180° 之间内容再淡入。内容层预先旋转 180°、并随父 Scale 反向补偿，
    ///    因此 180° 时内容正好回正、等比放大，既不会被镜像也不会被非均匀 Scale 拉伸；
    /// 3) 180° 铺满后导航到工具页，由目标页面接管真实内容（与 Smartisan 原效果一致）。
    /// 减弱动效 / 任何失败均退化成直接导航，并保证磁贴不透明度和 FlipLayer 都被还原。
    /// </summary>
    private void OpenToolWithFlip(ToolDef tool, FrameworkElement tile)
    {
        try
        {
            var transform = tile.TransformToVisual(Root);
            var origin = transform.TransformPoint(new Windows.Foundation.Point(0, 0));
            double left = origin.X, top = origin.Y;
            double w = tile.ActualWidth, h = tile.ActualHeight;
            double rootW = Root.ActualWidth, rootH = Root.ActualHeight;
            if (w <= 0 || h <= 0 || rootW <= 0 || rootH <= 0)
            {
                Frame.Navigate(tool.PageType, _currentUdid);
                return;
            }

            // 准备卡片：立刻隐藏内容 → 纯色块登场
            FlipCardIcon.Glyph = tool.Glyph;
            FlipCardTitle.Text = tool.Title;
            FlipCard.CornerRadius = new CornerRadius(8);
            FlipCardIcon.Visibility = Visibility.Collapsed;
            FlipCardTitle.Visibility = Visibility.Collapsed;

            FlipLayer.Visibility = Visibility.Visible;
            FlipCard.Visibility = Visibility.Visible;
            Canvas.SetLeft(FlipCard, left);
            Canvas.SetTop(FlipCard, top);
            FlipCard.Width = w;
            FlipCard.Height = h;
            tile.Opacity = 0;

            _transitioning = true;

            AnimationHelper.SetPerspective(FlipLayer,
                (float)(left + w / 2), (float)(top + h / 2));

            var visual = ElementCompositionPreview.GetElementVisual(FlipCard);
            var contentVisual = ElementCompositionPreview.GetElementVisual(FlipCardContent);
            var comp = visual.Compositor;

            // ---------- 父层 FlipCard ----------
            visual.StopAnimation("RotationAngleInDegrees");
            visual.StopAnimation("Scale");
            visual.StopAnimation("Translation");
            visual.CenterPoint = new Vector3((float)(w / 2), (float)(h / 2), 0);
            visual.RotationAxis = new Vector3(0, 1, 0);
            visual.RotationAngleInDegrees = 0;
            visual.Scale = Vector3.One;

            // ✅ 正确启用 Translation，并用 Properties 设置初始值
            ElementCompositionPreview.SetIsTranslationEnabled(FlipCard, true);
            visual.Properties.InsertVector3("Translation", Vector3.Zero);

            float scaleX = (float)(rootW / w);
            float scaleY = (float)(rootH / h);
            float endLeft = (float)(rootW / 2 - w / 2);
            float endTop = (float)(rootH / 2 - h / 2);

            var ease = comp.CreateCubicBezierEasingFunction(
                new Vector2(0.16f, 1f), new Vector2(0.3f, 1f));

            var rot = comp.CreateScalarKeyFrameAnimation();
            rot.Target = "RotationAngleInDegrees";
            rot.InsertKeyFrame(0f, 0f);
            rot.InsertKeyFrame(1f, 180f, ease);
            rot.Duration = TimeSpan.FromMilliseconds(620);

            var sc = comp.CreateVector3KeyFrameAnimation();
            sc.Target = "Scale";
            sc.InsertKeyFrame(0f, Vector3.One);
            sc.InsertKeyFrame(1f, new Vector3(scaleX, scaleY, 1f), ease);
            sc.Duration = TimeSpan.FromMilliseconds(620);

            var off = comp.CreateVector3KeyFrameAnimation();
            off.Target = "Translation";   // ✅ 正确，不用 Offset
            off.InsertKeyFrame(0f, Vector3.Zero);
            off.InsertKeyFrame(1f,
                new Vector3(endLeft - (float)left, endTop - (float)top, 0f), ease);
            off.Duration = TimeSpan.FromMilliseconds(620);

            visual.StartAnimation("RotationAngleInDegrees", rot);
            visual.StartAnimation("Scale", sc);
            visual.StartAnimation("Translation", off);

            // ---------- 内容层 FlipCardContent ----------
            double contentW = Math.Max(1, w - 24);
            double contentH = Math.Max(1, h);
            contentVisual.StopAnimation("RotationAngleInDegrees");
            contentVisual.StopAnimation("Scale");
            contentVisual.StopAnimation("Opacity");
            contentVisual.CenterPoint =
                new Vector3((float)(contentW / 2), (float)(contentH / 2), 0);
            contentVisual.RotationAxis = new Vector3(0, 1, 0);
            contentVisual.RotationAngleInDegrees = 180;   // 静态反向，父转 180° 后回正
            contentVisual.Scale = Vector3.One;
            contentVisual.Opacity = 0;

            var invScale = comp.CreateExpressionAnimation(
                "card.Scale.X < card.Scale.Y " +
                "? Vector3(1, card.Scale.X / card.Scale.Y, 1) " +
                ": Vector3(card.Scale.Y / card.Scale.X, 1, 1)");
            invScale.SetReferenceParameter("card", visual);
            contentVisual.StartAnimation("Scale", invScale);

            var fade = comp.CreateExpressionAnimation(
                "Clamp((card.RotationAngleInDegrees - 140) / 40, 0, 1)");
            fade.SetReferenceParameter("card", visual);
            contentVisual.StartAnimation("Opacity", fade);

            // ---------- 完成：导航 ----------
            _flipDoneTimer?.Stop();
            _flipDoneTimer = this.DispatcherQueue.CreateTimer();
            _flipDoneTimer.IsRepeating = false;
            _flipDoneTimer.Interval = TimeSpan.FromMilliseconds(650);
            _flipDoneTimer.Tick += (_, _) =>
            {
                try
                {
                    _transitioning = false;
                    AnimationHelper.ResetPerspective(FlipLayer);
                    Frame.Navigate(tool.PageType, _currentUdid);
                    FlipCard.Visibility = Visibility.Collapsed;
                    FlipLayer.Visibility = Visibility.Collapsed;
                    tile.Opacity = 1;
                }
                catch (Exception ex)
                {
                    App.Log("Flip done 导航失败: " + ex.Message);
                }
            };
            _flipDoneTimer.Start();
        }
        catch (Exception ex)
        {
            _transitioning = false;
            App.Log("OpenTool 翻转转场失败，直接导航: " + ex.Message);
            try { tile.Opacity = 1; } catch { }
            try { FlipCard.Visibility = Visibility.Collapsed; } catch { }
            try { FlipLayer.Visibility = Visibility.Collapsed; } catch { }
            try { AnimationHelper.ResetPerspective(FlipLayer); } catch { }
            try { Frame.Navigate(tool.PageType, _currentUdid); } catch { }
        }
    }
}