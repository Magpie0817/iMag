using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using iMag.Services;

namespace iMag.Pages;

/// <summary>
/// 设备处于 DFU / pwned DFU 时显示的一页。
///
/// 为什么需要独立一页：DFU 设备不在 usbmux 里，主界面原先只看 usbmux，
/// 于是显示"等待设备连接"，连工具箱都进不去。这一页让设备状态可见，
/// 同时**保留边栏**，工具箱和多任务照常可用。
/// </summary>
public sealed partial class DfuModePage : Page
{
    private bool _loading;

    /// <summary>true 时这一页显示成「Ramdisk 模式」（引导成功后设备就是这个状态）。</summary>
    public static bool RamdiskMode { get; set; }

    public DfuModePage()
    {
        this.InitializeComponent();
        this.Loaded += (_, _) => _ = RefreshAsync();
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _ = RefreshAsync();
    }

    private async Task RefreshAsync()
    {
        if (_loading) return;
        _loading = true;

        try
        {
            if (RamdiskMode)
            {
                ModeTitle.Text = "Ramdisk 模式";
                DetailText.Text = "系统跑在内存里，可以读写文件；重启即恢复原系统。";
                FileBtn.Visibility = Visibility.Visible;
                return;
            }

            var st = await RamdiskBoot.QueryAsync(CancellationToken.None);

            if (!st.Present)
            {
                ModeTitle.Text = "设备已断开";
                DetailText.Text = "";
                return;
            }

            ModeTitle.Text = st.Pwned ? "pwned DFU" : "DFU 模式";

            var bits = new System.Collections.Generic.List<string>();
            if (st.Cpid.Length > 0) bits.Add("CPID " + st.Cpid);
            if (st.Ecid.Length > 0) bits.Add("ECID " + st.Ecid);
            bits.Add(st.Pwned ? "已 pwned" : "未 pwned");
            DetailText.Text = string.Join("，", bits);
        }
        catch (Exception ex)
        {
            DiagTracer.Trace("DfuPage", "读取状态失败: " + ex.Message);
            DetailText.Text = "读取不到设备状态";
        }
        finally { _loading = false; }
    }

    private void Pwn_Click(object sender, RoutedEventArgs e)
    {
        try { Frame.Navigate(typeof(PwnDfuToolPage)); } catch { }
    }

    private void File_Click(object sender, RoutedEventArgs e)
    {
        try { Frame.Navigate(typeof(RamdiskFilePage)); } catch { }
    }

    private void Ramdisk_Click(object sender, RoutedEventArgs e)
    {
        try { Frame.Navigate(typeof(RamdiskToolPage)); } catch { }
    }
}
