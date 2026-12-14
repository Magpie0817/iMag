using System;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using iMag.Helpers;
using iMag.Services;

namespace iMag.Pages;

/// <summary>
/// 设置 → 插件：查看已安装的插件（名称、来源、作者、版本），支持卸载。
/// 目前只有 imagxhci（xHCI 控制器接管驱动）：随包内置、联网自动更新；卸载后需要到 PwnDFU 工具里重新下载。
/// </summary>
public sealed partial class SettingsPluginsPage : Page
{
    private bool _busy;

    public SettingsPluginsPage()
    {
        this.InitializeComponent();
        this.Loaded += (_, _) =>
        {
            AnimationHelper.FadeSlideIn(Root, AppSettings.Instance.ReduceEffects, offsetX: 0, offsetY: 16);
            Reload();
        };
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _ = CheckUpdateAsync();
    }

    private static Brush ThemeBrush(string key)
    {
        try { return (Brush)Application.Current.Resources[key]; }
        catch { return new SolidColorBrush(Microsoft.UI.Colors.Gray); }
    }

    private static string SourceText(string source) => string.IsNullOrWhiteSpace(source) ? "—" : source;

    private void Reload()
    {
        PluginList.Children.Clear();
        var list = PluginManager.Installed();
        EmptyPanel.Visibility = list.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (list.Count == 0)
            StatusText.Text = "";
        else if (string.IsNullOrEmpty(StatusText.Text))
            StatusText.Text = $"已安装 {list.Count} 个插件";
        foreach (var p in list) PluginList.Children.Add(BuildCard(p));
    }

    private FrameworkElement BuildCard(PluginInfo p)
    {
        var info = new StackPanel { Spacing = 4 };

        info.Children.Add(new TextBlock
        {
            Text = p.Name,
            FontSize = 15,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
        });

        info.Children.Add(new TextBlock
        {
            Text = $"来源：{SourceText(p.Source)}    作者：{SourceText(p.Author)}    版本：{SourceText(p.Version)}",
            FontSize = 12,
            Foreground = ThemeBrush("TextFillColorSecondaryBrush"),
            TextWrapping = TextWrapping.Wrap,
        });

        if (!string.IsNullOrWhiteSpace(p.Description))
        {
            info.Children.Add(new TextBlock
            {
                Text = p.Description,
                FontSize = 12,
                Foreground = ThemeBrush("TextFillColorSecondaryBrush"),
                TextWrapping = TextWrapping.Wrap,
            });
        }

        info.Children.Add(new TextBlock
        {
            Text = $"大小 {p.SizeBytes / 1024.0:0} KB · 安装于 {p.InstalledAt:yyyy-MM-dd HH:mm}",
            FontSize = 11,
            Foreground = ThemeBrush("TextFillColorTertiaryBrush"),
        });

        var uninstall = new Button
        {
            Content = "卸载",
            VerticalAlignment = VerticalAlignment.Center,
            Tag = p.Id,
        };
        uninstall.Click += Uninstall_Click;

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(info, 0);
        grid.Children.Add(info);
        Grid.SetColumn(uninstall, 1);
        grid.Children.Add(uninstall);

        return new Border
        {
            Padding = new Thickness(14, 10, 14, 10),
            CornerRadius = new CornerRadius(8),
            Background = ThemeBrush("CardBackgroundFillColorDefaultBrush"),
            BorderBrush = ThemeBrush("CardStrokeColorDefaultBrush"),
            BorderThickness = new Thickness(1),
            Child = grid,
        };
    }

    private async Task CheckUpdateAsync()
    {
        if (_busy) return;
        if (PluginManager.GetInstalled(PluginManager.ImagXhciId) == null) return;
        _busy = true;
        try
        {
            bool updated = await PluginManager.TryUpdateFromServerAsync(PluginManager.DefaultChip, null);
            if (updated)
            {
                Reload();
                StatusText.Text = "已更新到服务器最新版。";
            }
        }
        catch { }
        finally { _busy = false; }
    }

    private void Refresh_Click(object sender, RoutedEventArgs e)
    {
        Reload();
        _ = CheckUpdateAsync();
    }

    private async Task<bool> ConfirmAsync(string title, string content)
    {
        try
        {
            var dialog = new AppDialogContent
            {
                XamlRoot = this.XamlRoot,
                Title = title,
                Content = content,
                PrimaryButtonText = "卸载",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close,
            };
            return await dialog.ShowAsync() == ContentDialogResult.Primary;
        }
        catch { return false; }
    }

    private async void Uninstall_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string id) return;
        if (!await ConfirmAsync("卸载插件", $"确定卸载 {id} 吗？卸载后需要重新到工具箱的 PwnDFU 工具里下载。")) return;

        if (PluginManager.Uninstall(id))
        {
            StatusText.Text = "已卸载，需要时到 PwnDFU 工具重新下载。";
        }
        else
        {
            StatusText.Text = "卸载失败，请关闭占用后重试。";
        }
        Reload();
    }

    private void Back_Click(object sender, RoutedEventArgs e)
    {
        if (Frame.CanGoBack) Frame.GoBack();
        else Frame.Navigate(typeof(SettingsHomePage));
    }
}
