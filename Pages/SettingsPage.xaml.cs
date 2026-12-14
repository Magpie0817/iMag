using Microsoft.UI.Xaml.Controls;
using System;

namespace iMag.Pages;

public sealed partial class SettingsPage : Page
{
    public SettingsPage()
    {
        this.InitializeComponent();

        // 进入设置：首屏只显示纵向标签列表（SettingsHomePage），
        // 不自动进入任何二级页、不做任何“选中”态。点击标签后才导航进二级页。
        try { ContentFrame.Navigate(typeof(SettingsHomePage)); }
        catch (Exception ex) { App.Log("设置主页导航失败（忽略）: " + ex.Message); }
    }
}
