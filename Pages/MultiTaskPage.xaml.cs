using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using iMag.Services;

namespace iMag.Pages;

/// <summary>
/// 多任务页：每个工具实例一个独立 Frame，顶部图标条切换；卡片右上角可单独关闭实例。
/// </summary>
public sealed partial class MultiTaskPage : Page
{
    public MultiTaskPage()
    {
        this.InitializeComponent();
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        MultiTaskManager.Changed += OnChanged;
        Refresh();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        MultiTaskManager.Changed -= OnChanged;

        // 关键：离开本页时把所有工具 Frame 从 HostGrid 摘下来。
        // 本页是 NavigationCacheMode=Disabled（每次导航都是新实例），如果旧的 HostGrid 还攥着
        // 这些 Frame，新实例再 Add 就会抛 XAML「Element is already the child of another element」
        // （HResult 0x800F1000），表现为从工具箱点工具直接崩溃。
        try { HostGrid.Children.Clear(); } catch { }
    }

    private void OnChanged() => this.DispatcherQueue.TryEnqueue(() =>
    {
        // 页面已不在可视树（被 Frame 卸载 / 被 Content=null 摘掉）时不要动子元素，
        // 否则会把工具 Frame 挂到一个已经不存在于界面上的 HostGrid 里。
        if (XamlRoot == null) return;
        Refresh();
    });

    public void Refresh()
    {
        // 1) 重建图标条
        ToolStrip.Children.Clear();
        foreach (var session in MultiTaskManager.Sessions)
        {
            bool isCurrent = ReferenceEquals(session, MultiTaskManager.Current);

            var content = new Grid { ColumnSpacing = 6 };
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var icon = new FontIcon
            {
                Glyph = session.Tool.Glyph,
                FontSize = 18,
                VerticalAlignment = VerticalAlignment.Center
            };
            var title = new TextBlock
            {
                Text = session.DisplayName,
                FontSize = 12,
                MaxWidth = 130,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            };
            var close = new Button
            {
                Content = "✕",
                Width = 24,
                Height = 24,
                Padding = new Thickness(0),
                FontSize = 11,
                Background = new SolidColorBrush(Colors.Transparent),
                BorderThickness = new Thickness(0)
            };
            ToolTipService.SetToolTip(close, "关闭此工具");
            // Tapped 的 Handled 可阻止冒泡到卡片；Click 的 RoutedEventArgs 没有 Handled
            close.Tapped += (_, e) => e.Handled = true;
            close.Click += async (_, _) => await CloseSessionAsync(session);

            Grid.SetColumn(icon, 0);
            Grid.SetColumn(title, 1);
            Grid.SetColumn(close, 2);
            content.Children.Add(icon);
            content.Children.Add(title);
            content.Children.Add(close);

            var card = new Border
            {
                Child = content,
                Padding = new Thickness(10, 8, 6, 8),
                CornerRadius = new CornerRadius(8),
                Background = isCurrent
                    ? new SolidColorBrush(ColorHelper.FromArgb(40, 0, 120, 215))
                    : new SolidColorBrush(Colors.Transparent)
            };
            card.Tapped += (_, _) => MultiTaskManager.SwitchTo(session);
            ToolStrip.Children.Add(card);
        }

        // 2) 让每个实例的 Frame 都挂在 HostGrid 中，只显示当前实例
        foreach (var session in MultiTaskManager.Sessions)
        {
            if (session.Frame == null) continue;
            var frame = session.Frame;

            // 已经在本页的 HostGrid 上就什么都不用做
            if (!ReferenceEquals(frame.Parent, HostGrid))
            {
                // 先从任何既有的父容器上摘下来 —— 同一个元素不能同时挂在两处
                // （否则 XAML 抛「Element is already the child of another element」，HResult 0x800F1000）
                try
                {
                    switch (frame.Parent)
                    {
                        case Panel p: p.Children.Remove(frame); break;
                        case ContentControl cc: if (ReferenceEquals(cc.Content, frame)) cc.Content = null; break;
                    }
                }
                catch { }

                try { HostGrid.Children.Add(frame); } catch { }
            }

            frame.Visibility = ReferenceEquals(session, MultiTaskManager.Current)
                ? Visibility.Visible : Visibility.Collapsed;

            // Frame 已经在可视树里 → 现在才真正加载工具页（页面因此拿到有效的 XamlRoot）
            MultiTaskManager.EnsureLoaded(session);
        }

        // 3) 移除已关闭实例的 Frame
        foreach (var child in HostGrid.Children.OfType<Frame>().ToList())
        {
            if (!MultiTaskManager.Sessions.Any(s => ReferenceEquals(s.Frame, child)))
                HostGrid.Children.Remove(child);
        }

        EmptyHint.Visibility = MultiTaskManager.Sessions.Count == 0
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void CloseAll_Click(object sender, RoutedEventArgs e)
    {
        if (MultiTaskManager.Sessions.Count == 0) return;
        if (!await MultiTaskManager.ConfirmCloseAllAsync(this.XamlRoot)) return;

        if (!MultiTaskManager.CloseAll())
        {
            await ShowDownloadingDialogAsync();
            return;
        }

        // 全关掉之后这一页什么都不剩，和「关掉最后一个工具」是同一种情况：回工具箱
        MultiTaskManager.ShowToolbox();
    }

    /// <summary>
    /// 关闭单个工具实例。下载任务还在进行时会被拒绝 —— 提示用户先暂停/停止，
    /// 而不是让下载悄悄在后台被"关掉"。
    /// </summary>
    private async Task CloseSessionAsync(MultiTaskManager.Session session)
    {
        if (!MultiTaskManager.Close(session))
        {
            await ShowDownloadingDialogAsync();
            return;
        }

        // 关掉的是最后一个工具：这一页已经没有内容可显示，直接回工具箱
        if (MultiTaskManager.Sessions.Count == 0) MultiTaskManager.ShowToolbox();
    }

    private async Task ShowDownloadingDialogAsync()
    {
        try
        {
            var dialog = new AppDialogContent
            {
                RequestedTheme = global::iMag.Helpers.ThemeHelper.DialogTheme(),
                Title = L.T("MultiTask.Title.7618b432", "下载任务未结束"),
                Content = L.T("MultiTask.Content.259d2b8a", "还有固件正在下载，暂时不能关闭下载任务工具。\n请先在下载列表里暂停或停止这些任务。"),
                CloseButtonText = L.T("AppStoreSignIn.CloseButtonText.1faf4f0c", "知道了"),
                XamlRoot = this.XamlRoot
            };
            await dialog.ShowAsync();
        }
        catch { }
    }
}
