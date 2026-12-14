using iMag.Services;
using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Controls.Primitives;
using iMag.Services.Addons;

namespace iMag.Helpers;

/// <summary>
/// 实时屏幕的入口。工具箱与设备详情页都走这里：
/// 装过就直接拉起来，没装过先下载，下载过程用对话框显示进度。
///
/// 为什么要一个对话框而不是跳到新页面：下载通常几秒钟就完，
/// 用户点完按钮最想看到的是「窗口起来了」，中途被换到一个新页面反而断了节奏。
/// </summary>
public static class MirrorLauncher
{
    public static async Task OpenAsync(string udid, XamlRoot xamlRoot)
    {
        if (string.IsNullOrWhiteSpace(udid))
        {
            await ShowTextAsync(L.T("MirrorLauncher.M:ShowTextAsync.413ff962", "还没有选定设备"), "先连接一台设备并完成信任，再打开实时屏幕。", xamlRoot);
            return;
        }

        if (MirrorAddon.IsInstalled)
        {
            try
            {
                MirrorAddon.Launch(udid);
            }
            catch (Exception ex)
            {
                App.Log("实时屏幕：启动失败 " + ex.Message);
                await ShowTextAsync(L.T("MirrorLauncher.M:ShowTextAsync.02931844", "打不开实时屏幕"), "程序可能被杀毒软件拦下了，或者文件已经不完整。删掉下面的目录后重试一次：\n"
                                    + MirrorAddon.Root, xamlRoot);
                return;
            }

            // 已经起来了，顺手在后台看一眼有没有新版本：下次点按钮就是新的，不耽误这一次
            _ = Task.Run(async () =>
            {
                try { await MirrorAddon.EnsureInstalledAsync(null, null, CancellationToken.None); }
                catch (Exception ex) { App.Log("实时屏幕：后台更新跳过，" + ex.Message); }
            });
            return;
        }

        await DownloadAndLaunchAsync(udid, xamlRoot);
    }

    private static async Task DownloadAndLaunchAsync(string udid, XamlRoot xamlRoot)
    {
        var title = new TextBlock
        {
            Text = MirrorAddon.IsDamaged
                ? "投屏程序的文件不完整，需要重新下载一次（约 3 MB）。"
                : "实时屏幕是一个独立的程序，第一次用需要先下载（约 3 MB）。",
            TextWrapping = TextWrapping.Wrap,
            FontSize = 14,
        };

        var status = new TextBlock
        {
            Text = L.T("MirrorLauncher.Text.c8548a3c", "正在准备…"),
            FontSize = 12,
            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
        };

        var bar = new ProgressBar
        {
            Minimum = 0,
            Maximum = 100,
            IsIndeterminate = true,
            Height = 4,
        };

        var detail = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Visibility = Visibility.Collapsed,
            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
        };

        var panel = new StackPanel { Spacing = 12 };
        panel.Children.Add(title);
        panel.Children.Add(bar);
        panel.Children.Add(status);
        panel.Children.Add(detail);

        var dialog = new ContentDialog
        {
            Title = L.T("MirrorLauncher.Title.61a49112", "实时屏幕"),
            Content = panel,
            CloseButtonText = L.T("ActivationDialog.CloseButtonText.002b540a", "取消"),
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = xamlRoot,
        };

        using var cts = new CancellationTokenSource();

        var progressStep = new Progress<string>(text => status.Text = text);
        var progressValue = new Progress<double>(value =>
        {
            if (bar.IsIndeterminate) bar.IsIndeterminate = false;
            bar.Value = Math.Round(value * 100);
        });

        var download = MirrorAddon.EnsureInstalledAsync(progressStep, progressValue, cts.Token);
        var show = dialog.ShowAsync().AsTask();

        if (await Task.WhenAny(download, show) == show)
        {
            // 用户自己关掉了对话框：停掉下载，别在后台偷偷继续
            cts.Cancel();
            try { await download; } catch { }
            return;
        }

        bool ok = false;
        string error = "";
        try
        {
            await download;
            ok = true;
        }
        catch (OperationCanceledException) { error = "已取消"; }
        catch (Exception ex)
        {
            App.Log("实时屏幕：下载失败 " + ex);
            error = ex.Message;
        }

        if (!ok)
        {
            status.Text = "没能装好";
            detail.Text = error;
            detail.Visibility = Visibility.Visible;
            bar.Visibility = Visibility.Collapsed;
            dialog.CloseButtonText = "关闭";
            await show;      // 让用户看清楚原因再关，别闪一下就没
            return;
        }

        dialog.Hide();
        await show;

        try
        {
            MirrorAddon.Launch(udid);
        }
        catch (Exception ex)
        {
            App.Log("实时屏幕：启动失败 " + ex.Message);
            await ShowTextAsync(L.T("MirrorLauncher.M:ShowTextAsync.02931844", "打不开实时屏幕"), ex.Message + "\n\n文件位置：" + MirrorAddon.Root, xamlRoot);
        }
    }

    private static async Task ShowTextAsync(string title, string message, XamlRoot xamlRoot)
    {
        var dialog = new ContentDialog
        {
            Title = title,
            Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, FontSize = 13 },
            CloseButtonText = L.T("AppStoreSignIn.CloseButtonText.1faf4f0c", "知道了"),
            XamlRoot = xamlRoot,
        };
        await dialog.ShowAsync();
    }
}
