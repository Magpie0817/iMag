using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace iMag;

/// <summary>
/// 全应用统一的弹窗基础设施。
///
/// 以前每个页面各自 new ContentDialog：
///   · 有的设了 CornerRadius、有的没设（默认 8px），圆角到处都是；
///   · 有的漏了 RequestedTheme，浅色主题下弹出来是深色（看起来像"黑框"）；
///   · 关闭后没人管窗口背景 —— ContentDialog 的 Popup 会把窗口亚克力 target 摘掉，
///     关掉之后背景就永久变黑（透明度滑块怎么拉都没反应）。
///
/// 现在统一用 <see cref="AppDialogContent"/>：它继承 ContentDialog，构造时把上面三件事一次做好，
/// 调用处仍然是熟悉的 `new AppDialogContent { Title = ..., Content = ... }` 写法，不用改结构。
///
/// 动画：ContentDialog 的进出场由系统模板统一播放（1.05→1 放大淡入 / 1→1.05 缩小淡出），
/// 页内自绘浮层走 AnimationHelper.DialogIn / DialogOutAsync 的同一套参数。
/// </summary>
public static class AppDialog
{
    /// <summary>统一圆角。和 App.xaml 里的 OverlayCornerRadius 保持一致（12px）。</summary>
    public const double CornerRadiusValue = 12;

    /// <summary>主窗口当前有效的 XamlRoot（弹窗没显式传 XamlRoot 时用）。</summary>
    public static XamlRoot? MainXamlRoot()
    {
        try
        {
            if (App.MainWindow?.Content is FrameworkElement root) return root.XamlRoot;
        }
        catch { }
        return null;
    }
}

/// <summary>
/// 统一外观的 ContentDialog：12px 圆角、跟随 App 的深浅色、自动补 XamlRoot，
/// 关闭后把主窗口的亚克力材质重新挂回去（修复「弹过一次窗后透明度永久变黑」）。
/// </summary>
public sealed class AppDialogContent : ContentDialog
{
    // 当前打开的弹层。崩溃自愈要把它们统一收掉，否则卡住的 Popup 会一直挂着
    // 窗口的亚克力 target（弹层开着时系统就是会摘掉窗口材质）。
    private static readonly System.Collections.Generic.List<ContentDialog> _open = new();

    /// <summary>当前还开着的统一弹窗数量（崩溃报告里用来判断「是不是弹层卡住了」）。</summary>
    public static int OpenCount
    {
        get { lock (_open) return _open.Count; }
    }

    /// <summary>收掉所有还开着的统一弹窗。布局类异常之后调用，避免半成品弹层继续卡住材质。</summary>
    public static void HideAll()
    {
        ContentDialog[] snapshot;
        lock (_open) snapshot = _open.ToArray();
        foreach (var d in snapshot)
        {
            try { d.Hide(); } catch { }
        }
        lock (_open) _open.Clear();
    }

    public AppDialogContent()
    {
        // 圆角：和 App.xaml 的 OverlayCornerRadius 同值，Flyout / MenuFlyout 也跟着一起对齐
        try { CornerRadius = new CornerRadius(AppDialog.CornerRadiusValue); } catch { }

        // 弹层在 XamlRoot 的 Popup 层里，不继承 RootGrid.RequestedTheme，必须显式给
        try { RequestedTheme = Helpers.ThemeHelper.DialogTheme(); } catch { }

        // 没显式给 XamlRoot 时自动补主窗口的（WinUI 3 里不设 XamlRoot 直接 ShowAsync 会抛异常）
        try
        {
            if (XamlRoot == null)
            {
                var root = AppDialog.MainXamlRoot();
                if (root != null) XamlRoot = root;
            }
        }
        catch { }

        Opened += (_, _) => { lock (_open) { if (!_open.Contains(this)) _open.Add(this); } };

        Closed += (_, _) =>
        {
            lock (_open) _open.Remove(this);
            try
            {
                if (App.MainWindow is MainWindow mw) mw.RepairBackdropAfterDialog();
            }
            catch { }
        };
    }
}
