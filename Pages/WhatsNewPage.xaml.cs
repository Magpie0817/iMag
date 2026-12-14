using System;
using System.Threading.Tasks;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using iMag.Helpers;
using iMag.Services;

namespace iMag.Pages;

/// <summary>
/// 「本版本新功能」说明页（宿主：MainWindow.StartupOverlay）。
/// 只在更新后的首次启动、且当前账号已登录并被后台授予开发者权限时出现，
/// 看完把 <see cref="AppSettings.WhatsNewSeenVersion"/> 记成 <see cref="Version"/>。
///
/// 条目在这里按语言生成：加新功能只改 <see cref="BuildContent"/>，不用动 XAML。
/// 新加的 x:Name 一律用 FindName 取 —— 沙箱里 XamlCompiler 不参与编译，
/// 直接引用字段会 CS0103。
/// </summary>
public sealed partial class WhatsNewPage : UserControl
{
    /// <summary>本页对应的版本标记。下次有新功能时换一个新值即可再次弹出。</summary>
    public const string Version = "2026-11-20";

    private TaskCompletionSource<bool>? _done;

    private TextBlock? _titleText;
    private TextBlock? _footerText;
    private StackPanel? _featureList;
    private Button? _startButton;

    public WhatsNewPage()
    {
        this.InitializeComponent();

        _titleText = FindName("TitleText") as TextBlock;
        _footerText = FindName("FooterText") as TextBlock;
        _featureList = FindName("FeatureList") as StackPanel;
        _startButton = FindName("StartButton") as Button;

        BuildContent();
    }

    /// <summary>显示本页并等待用户点「开始使用」。</summary>
    public Task RunAsync()
    {
        // 版本号从代码注入，语言文件里只存格式串
        VersionText.Text = L.F("WhatsNew.VersionTag",
                               $"iMag {Version} | 开发人员预览",
                               $"iMag {Version} | Developer preview",
                               Version);
        AnimationHelper.FadeSlideIn(Root, AppSettings.Instance.ReduceEffects, offsetX: 0, offsetY: 16);
        _done = new TaskCompletionSource<bool>();
        return _done.Task;
    }

    private void BuildContent()
    {
        if (_titleText != null)
            _titleText.Text = L.T("WhatsNew.Title", "看看这个版本的新功能！", "What's new in this version");
        if (_startButton != null)
            _startButton.Content = L.T("WhatsNew.Start", "开始使用", "Get started");
        if (_footerText != null)
            _footerText.Text = L.T("WhatsNew.Footer", "开发人员预览。", "Developer preview.");

        if (_featureList == null) return;
        _featureList.Children.Clear();

        AddFeature("\uE8B7",
            L.T("WhatsNew.Files.Title", "整机文件管理", "Full file access"),
            L.T("WhatsNew.Files.Desc",
                "越狱设备可在「数据管理 → 文件」浏览整机目录：上传、下载、重命名、新建文件夹、删除。",
                "On a jailbroken device, Data → Files browses the whole file system: upload, download, rename, create folders and delete."));

        AddFeature("\uE8F4",
            L.T("WhatsNew.Media.Title", "媒体目录", "Media folder"),
            L.T("WhatsNew.Media.Desc",
                "没越狱也能进「数据管理 → 媒体目录」，浏览设备媒体区里的文件，同样可以上传和导出。",
                "Even without a jailbreak, Data → Media folder lets you browse the device's media storage and move files in or out."));

        AddFeature("\uE7B8",
            L.T("WhatsNew.Plugins.Title", "越狱插件管理", "Jailbreak plugin manager"),
            L.T("WhatsNew.Plugins.Desc",
                "工具箱新增插件管理：查看已安装插件、批量卸载、上传 deb 自动安装，还能导出安装记录与缓存包。",
                "The toolbox now lists installed tweaks, uninstalls in bulk, installs an uploaded .deb over SSH, and exports install logs."));

        AddFeature("\uE74D",
            L.T("WhatsNew.Trash.Title", "回收站与一键复原", "Trash and one-click restore"),
            L.T("WhatsNew.Trash.Desc",
                "删除先进设备回收站，随时一键搬回原位置。系统分区的文件要逐字输入 YESyes 才能删。",
                "Deleted items go to the device trash first and can be restored in one click. System files require typing YESyes."));
    }

    private void AddFeature(string glyph, string title, string desc)
    {
        if (_featureList == null) return;

        if (_featureList.Children.Count > 0)
        {
            _featureList.Children.Add(new Border
            {
                Height = 1,
                Background = Application.Current.Resources["CardStrokeColorDefaultBrush"] as Brush
                             ?? new SolidColorBrush(Microsoft.UI.Colors.Gray),
            });
        }

        var grid = new Grid { ColumnSpacing = 14 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        grid.Children.Add(new FontIcon
        {
            Glyph = glyph,
            FontSize = 22,
            VerticalAlignment = VerticalAlignment.Top,
            Foreground = Application.Current.Resources["AccentTextFillColorPrimaryBrush"] as Brush,
        });

        var stack = new StackPanel { Spacing = 3 };
        stack.Children.Add(new TextBlock
        {
            Text = title,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
        });
        stack.Children.Add(new TextBlock
        {
            Text = desc,
            FontSize = 13,
            TextWrapping = TextWrapping.Wrap,
            Foreground = Application.Current.Resources["TextFillColorSecondaryBrush"] as Brush,
        });

        Grid.SetColumn(stack, 1);
        grid.Children.Add(stack);
        _featureList.Children.Add(grid);
    }

    private void Done_Click(object sender, RoutedEventArgs e)
    {
        var tcs = _done;
        _done = null;
        tcs?.TrySetResult(true);
    }
}
