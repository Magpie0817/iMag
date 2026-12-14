using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using iMag.Helpers;
using iMag.Services;

namespace iMag.Pages;

/// <summary>设置 → 个性化：视觉 / 边栏 两个子项的入口。</summary>
public sealed partial class SettingsPersonalPage : Page
{
    public SettingsPersonalPage()
    {
        this.InitializeComponent();
        this.Loaded += OnLoaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        AnimationHelper.FadeSlideIn(Root, AppSettings.Instance.ReduceEffects, offsetX: 0, offsetY: 16);
    }

    private void Back_Click(object sender, RoutedEventArgs e)
    {
        if (this.Frame?.CanGoBack == true) this.Frame.GoBack();
    }

    private void Menu_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn) return;

        var target = btn.Tag?.ToString() switch
        {
            "Visual" => typeof(SettingsVisualPage),
            "Sidebar" => typeof(SettingsSidebarPage),
            _ => null
        };

        if (target != null)
        {
            try { this.Frame?.Navigate(target); }
            catch (Exception ex) { App.Log("个性化子页导航失败（忽略）: " + ex.Message); }
        }
    }
}
