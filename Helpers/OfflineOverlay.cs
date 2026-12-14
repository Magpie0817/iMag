using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using iMag.Services;

namespace iMag.Helpers;

/// <summary>
/// 给「整页内容都要联网」的页面套一层离线占位。
///
/// 做法是把页面原来的根元素装进一个新的 Grid，占位作为第二层叠上去；
/// 离线时直接把原内容整块收起 —— 这样无论页面根部是 Grid、ScrollViewer 还是
/// StackPanel 都能用，不用为了加占位去改每个页面的 XAML 结构。
///
/// 用法：页面的构造函数里、InitializeComponent() 之后写一句
/// <c>OfflineOverlay.Attach(this);</c>
/// </summary>
public static class OfflineOverlay
{
    public static void Attach(Page page)
    {
        if (page == null || page.Content is not UIElement content) return;

        var layer = new Grid { Visibility = Visibility.Collapsed };
        layer.Children.Add(OfflineNotice.Create());

        // 换根：原内容 → 普通子元素，占位 → 最后一层
        var wrapper = new Grid();
        page.Content = null;
        wrapper.Children.Add(content);
        wrapper.Children.Add(layer);
        page.Content = wrapper;

        void Apply()
        {
            bool offline = !NetworkState.Online;
            content.Visibility = offline ? Visibility.Collapsed : Visibility.Visible;
            layer.Visibility = offline ? Visibility.Visible : Visibility.Collapsed;
        }

        // 页面带缓存、来回切标签会反复 Loaded/Unloaded：每次重新挂、离开时摘掉
        page.Loaded += (_, _) =>
        {
            NetworkState.Changed -= Apply;
            NetworkState.Changed += Apply;
            Apply();
        };
        page.Unloaded += (_, _) => NetworkState.Changed -= Apply;

        // 构造期就先判一次，避免先闪一下内容再被盖住
        try { Apply(); } catch (Exception ex) { App.Log("初始化离线占位失败（忽略）: " + ex.Message); }
    }
}
