using iMag.Services;
using System;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using iMag.Helpers;

namespace iMag.Pages;

/// <summary>
/// 实时屏幕的落地页。
///
/// 投屏已经拆成独立程序，这里没有画面可显示，只做三件事：拿到设备的 UDID、
/// 交给 <see cref="MirrorLauncher"/>（没装就下载）、完事后退回上一步。
///
/// 为什么还要一个页面而不是让按钮直接调方法：工具箱、设备详情页、多任务
/// 都是通过 Frame.Navigate(PageType) 打开工具的，保留一个页面类型，
/// 几处入口就不用各自写一套「这是外置工具」的分支。
///
/// 界面在 code-behind 里搭，但 MirrorLaunchPage.xaml 必须留着：Frame.Navigate
/// 只认 XAML 编译过的页面类型，纯代码 Page 会让微软的导航实现空指针崩溃。
/// </summary>
public sealed partial class MirrorLaunchPage : Page
{
    private readonly TextBlock _text;
    private string _udid = "";
    private bool _started;

    public MirrorLaunchPage()
    {
        InitializeComponent();

        var ring = new ProgressRing
        {
            IsActive = true,
            Width = 32,
            Height = 32,
            HorizontalAlignment = HorizontalAlignment.Center,
        };

        _text = new TextBlock
        {
            Text = L.T("MirrorLaunch.Text.2ab999b2", "正在打开实时屏幕…"),
            FontSize = 14,
            Margin = new Thickness(0, 14, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Center,
            Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
        };

        var panel = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        panel.Children.Add(ring);
        panel.Children.Add(_text);

        Content = panel;
        Loaded += OnLoaded;
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _udid = e.Parameter as string ?? "";
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_started) return;
        _started = true;

        // 等这一轮布局走完再弹对话框：XamlRoot 在 Loaded 的同一帧里还可能拿不到
        await Task.Delay(60);

        string udid = _udid;
        if (string.IsNullOrWhiteSpace(udid)) udid = App.SelectedDeviceUdid ?? "";

        try
        {
            // 对话框挂在窗口级的 XamlRoot 上：页面随时会退回去，用页面级的会跟着失效
            var xamlRoot = App.MainWindow?.Content?.XamlRoot ?? XamlRoot;
            if (xamlRoot != null)
                await MirrorLauncher.OpenAsync(udid, xamlRoot);
        }
        catch (Exception ex)
        {
            App.Log("实时屏幕：打开失败 " + ex);
        }
        finally
        {
            // 工具箱 / 设备详情页进来时退回上一步；独立窗口里没有上一页，
            // 那就把提示留下，别让用户对着一个转圈的页面猜。
            if (Frame?.CanGoBack == true) Frame.GoBack();
            else _text.Text = "已打开实时屏幕，可以关闭这个窗口。";
        }
    }
}
