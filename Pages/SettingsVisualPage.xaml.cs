using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using iMag.Helpers;
using iMag.Services;

namespace iMag.Pages;

public sealed partial class SettingsVisualPage : Page
{
    public SettingsVisualPage()
    {
        this.InitializeComponent();

        ThemeToggle.IsOn = AppSettings.Instance.Theme == AppTheme.Dark;
        TransparencySlider.Value = AppSettings.Instance.Transparency;
        ReduceToggle.IsOn = AppSettings.Instance.ReduceEffects;
        this.Loaded += OnLoaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        // 进入二级页：平滑淡入 + 轻微上滑（可被打断）。
        AnimationHelper.FadeSlideIn(Root, AppSettings.Instance.ReduceEffects, offsetX: 0, offsetY: 16);
    }

    private void Back_Click(object sender, RoutedEventArgs e)
    {
        if (this.Frame?.CanGoBack == true)
            this.Frame.GoBack();
    }

    private void ThemeToggle_Toggled(object sender, RoutedEventArgs e)
    {
        AppSettings.Instance.Theme = ThemeToggle.IsOn ? AppTheme.Dark : AppTheme.Light;
    }

    private void TransparencySlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        AppSettings.Instance.Transparency = (int)e.NewValue;
    }

    private void ReduceToggle_Toggled(object sender, RoutedEventArgs e)
    {
        AppSettings.Instance.ReduceEffects = ReduceToggle.IsOn;
    }
}
