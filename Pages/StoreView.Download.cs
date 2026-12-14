using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using iMag.Helpers;
using iMag.Services;
using iMag.Services.Store;

namespace iMag.Pages;

/// <summary>
/// 应用市场里的「下载安装包」流程：登录 Apple ID → 选版本 → 下载 → 可选装到设备。
///
/// 下载由 ipatool 完成（见 <see cref="IpaToolService"/>）。这条链路的重点是**历史版本**：
/// App Store 页面只给最新版，而 <c>--external-version-id</c> 能精确取到任意旧版本，
/// 老系统上的设备就只能靠它。
/// </summary>
public sealed partial class StoreView
{
    private IpaToolService IpaTool => IpaToolService.Shared;

    /// <summary>入口：给一个应用，走完整个下载流程。</summary>
    private async Task DownloadIpaAsync(StoreApp app)
    {
        if (string.IsNullOrWhiteSpace(app.BundleId))
        {
            SetStatus(L.T("StoreView.Download.M:SetStatus.01b69d31", "这个应用缺少标识，无法下载安装包。"));
            return;
        }

        IpaTool.RecheckAvailability();
        if (!IpaTool.IsAvailable)
        {
            SetStatus(L.T("StoreView.Download.M:SetStatus.2c30610d", "缺少下载组件，请重新安装应用后再试。"));
            App.Log("ipatool 不存在，无法下载安装包");
            return;
        }

        if (!await EnsureIpaToolLoginAsync()) return;

        // 版本列表：先给「最新版本」一个固定项，再补历史版本
        SetStatus(L.T("StoreView.Download.M:SetStatus.971c2ae9", "正在读取可用版本…"));
        var (result, versions) = await IpaTool.ListVersionsAsync(app.BundleId, CancellationToken.None);

        var choices = new List<VersionChoice>
        {
            new(null, "最新版本", app.Version.Length > 0 ? "当前商店版本 " + app.Version : "取商店当前版本"),
        };
        foreach (var v in versions.Take(200))
        {
            choices.Add(new VersionChoice(v.ExternalId, v.Version,
                string.IsNullOrEmpty(v.ReleaseDate) ? "历史版本" : FormatDate(v.ReleaseDate)));
        }

        var picked = await PickVersionAsync(app, choices, result.Ok ? null : result.Message);
        if (picked == null) return;

        // 下载
        SetStatus(picked.ExternalId == null ? "正在下载最新版本…" : L.F("StoreView.Download.F.4d17e0db", "正在下载 {0}…", "", picked.Label));
        var lastLine = "";
        void OnLine(string line)
        {
            // ipatool 的进度是原地刷新的百分比行，只挑有意义的写状态栏
            if (string.IsNullOrWhiteSpace(line) || line == lastLine) return;
            lastLine = line;
            if (line.Contains('%')) SetStatus("正在下载 " + line.Trim());
        }

        // 免费应用带上 --purchase：只是把应用记进账号的已购列表，不产生费用。
        // 付费应用绝不带，避免替用户下单。
        var (dl, path) = await IpaTool.DownloadAsync(app.BundleId, picked.ExternalId, app.IsFree, OnLine,
                                                    CancellationToken.None);
        if (!dl.Ok || path == null)
        {
            SetStatus(ErrText.Message(dl.Message, "下载失败，请稍后重试。"));
            return;
        }

        long size = 0;
        try { size = new FileInfo(path).Length; } catch { }
        SetStatus(L.F("StoreView.Download.F.734dcbda", "已下载 {0}（{1}）", "", picked.Label, FormatSize(size)));
        App.Log($"ipatool 下载完成: {path}");

        // 装到设备（有设备才问）
        string udid = App.SelectedDeviceUdid ?? "";
        if (udid.Length == 0) return;

        var ask = new AppDialogContent
        {
            Title = L.T("StoreView.Download.Title.2e12bb91", "安装到设备"),
            Content = new TextBlock
            {
                Text = L.F("StoreView.Download.F.1ca368d8", "安装包已保存到 {0}\n\n是否现在安装到当前连接的设备？", "", path),
                TextWrapping = TextWrapping.Wrap,
                FontSize = 13,
            },
            PrimaryButtonText = L.T("JailbreakPlugin.PrimaryButtonText.002f5fe0", "安装"),
            CloseButtonText = L.T("StoreView.Download.CloseButtonText.003ec8b5", "稍后"),
            DefaultButton = ContentDialogButton.Primary,
        };

        if (await ask.ShowAsync() != ContentDialogResult.Primary) return;
        await InstallDownloadedAsync(udid, path, app);
    }

    /// <summary>把下载好的包交给安装器。没有购买凭据的包可能装完无法启动，失败会如实提示。</summary>
    private async Task InstallDownloadedAsync(string udid, string ipaPath, StoreApp app)
    {
        try
        {
            SetStatus(L.T("StoreView.Download.M:SetStatus.c12a2747", "正在解析安装包…"));
            var pkg = IpaAnalyzer.Analyze(ipaPath);
            if (!pkg.IsValid)
            {
                App.Log("下载的包解析失败: " + pkg.Error);
                SetStatus(L.T("StoreView.Download.M:SetStatus.3535ad41", "下载的安装包无法解析。"));
                return;
            }

            SetStatus(L.T("JailbreakPlugin.M:SetInstallStatus.cafb5951", "正在安装…"));
            await Task.Run(() => IpaInstaller.Install(udid, pkg, (percent, stage) =>
            {
                if (percent % 5 != 0) return;
                DispatcherQueue.TryEnqueue(() => SetStatus(L.F("Apps.F.6e0f8e00", "正在安装 {0}%", "", percent)));
            }));

            SetStatus(L.F("StoreView.Download.F.d677600a", "「{0}」已安装到设备。", "", app.Name));
        }
        catch (Exception ex)
        {
            App.Log("安装下载的包失败: " + ex.Message);
            SetStatus(L.T("StoreView.Download.M:SetStatus.fe576922", "安装失败，安装包已保存在本地。"));
        }
    }

    // ---------------------------------------------------------------- 登录

    /// <summary>确保 ipatool 已登录。首次登录它会准备签名组件，可能要几分钟。</summary>
    private async Task<bool> EnsureIpaToolLoginAsync()
    {
        try
        {
            if (await IpaTool.HasSessionAsync(CancellationToken.None)) return true;
        }
        catch { }

        var email = new TextBox { PlaceholderText = L.T("StoreView.Download.PlaceholderText.e635816a", "Apple ID 邮箱"), FontSize = 13 };
        var password = new PasswordBox { PlaceholderText = L.T("AppStoreSignIn.PlaceholderText.002f6e53", "密码"), FontSize = 13 };
        var code = new TextBox { PlaceholderText = L.T("StoreView.Download.PlaceholderText.46d1b4b7", "两步验证码（开了双重认证才需要填）"), FontSize = 13 };

        var panel = new StackPanel { Spacing = 10, MinWidth = 340 };
        panel.Children.Add(new TextBlock
        {
            Text = L.T("StoreView.Download.Text.61216b29", "使用你自己的 Apple ID 登录。凭据只保存在本机，用于向 App Store 取包。"),
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Foreground = Res("TextFillColorSecondaryBrush", new SolidColorBrush(Microsoft.UI.Colors.Gray)),
        });
        panel.Children.Add(email);
        panel.Children.Add(password);
        panel.Children.Add(code);
        panel.Children.Add(new TextBlock
        {
            Text = L.T("StoreView.Download.Text.505d2d2e", "第一次登录需要准备签名组件，网络较慢时可能要几分钟。"),
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Foreground = Res("TextFillColorTertiaryBrush", new SolidColorBrush(Microsoft.UI.Colors.Gray)),
        });

        var dialog = new AppDialogContent
        {
            Title = L.T("AppStoreSignIn.Title.1b68fab8", "登录 App Store"),
            Content = panel,
            PrimaryButtonText = L.T("AppStoreSignIn.PrimaryButtonText.003d0046", "登录"),
            CloseButtonText = L.T("ActivationDialog.CloseButtonText.002b540a", "取消"),
            DefaultButton = ContentDialogButton.Primary,
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return false;

        string mail = email.Text.Trim();
        if (mail.Length == 0 || password.Password.Length == 0)
        {
            SetStatus(L.T("StoreView.Download.M:SetStatus.883433bd", "请填写 Apple ID 与密码。"));
            return false;
        }

        SetStatus(L.T("StoreView.Download.M:SetStatus.746d8ff8", "正在登录，首次可能需要几分钟…"));
        var login = await IpaTool.LoginAsync(mail, password.Password, code.Text, null, CancellationToken.None);

        if (!login.Ok && login.NeedTwoFactor)
        {
            var codeOnly = new TextBox { PlaceholderText = L.T("StoreView.Download.PlaceholderText.3232c73b", "两步验证码"), FontSize = 13 };
            var ask = new AppDialogContent
            {
                Title = L.T("StoreView.Download.Title.d0e1a335", "输入两步验证码"),
                Content = codeOnly,
                PrimaryButtonText = L.T("StoreView.Download.PrimaryButtonText.004fa165", "验证"),
                CloseButtonText = L.T("ActivationDialog.CloseButtonText.002b540a", "取消"),
                DefaultButton = ContentDialogButton.Primary,
            };
            if (await ask.ShowAsync() != ContentDialogResult.Primary) return false;

            SetStatus(L.T("StoreView.Download.M:SetStatus.db7ce060", "正在验证…"));
            login = await IpaTool.LoginAsync(mail, password.Password, codeOnly.Text, null, CancellationToken.None);
        }

        if (login.Ok)
        {
            SetStatus(L.T("StoreView.Download.M:SetStatus.3e44b5a0", "已登录 App Store。"));
            return true;
        }

        SetStatus(ErrText.Message(login.Message, "登录失败，请检查账号与网络后重试。"));
        return false;
    }

    // ---------------------------------------------------------------- 版本选择

    private sealed record VersionChoice(string? ExternalId, string Label, string Hint);

    private async Task<VersionChoice?> PickVersionAsync(StoreApp app, List<VersionChoice> choices, string? note)
    {
        var list = new ListView
        {
            SelectionMode = ListViewSelectionMode.Single,
            MaxHeight = 320,
            IsItemClickEnabled = false,
        };

        foreach (var choice in choices)
        {
            var row = new StackPanel { Spacing = 1 };
            row.Children.Add(new TextBlock { Text = choice.Label, FontSize = 13 });
            row.Children.Add(new TextBlock
            {
                Text = choice.Hint,
                FontSize = 11,
                Foreground = Res("TextFillColorTertiaryBrush", new SolidColorBrush(Microsoft.UI.Colors.Gray)),
            });
            list.Items.Add(new ListViewItem { Content = row, Tag = choice });
        }

        if (list.Items.Count > 0) list.SelectedIndex = 0;

        var panel = new StackPanel { Spacing = 10, MinWidth = 360 };
        panel.Children.Add(new TextBlock
        {
            Text = string.IsNullOrEmpty(app.BundleId) ? app.Name : $"{app.Name}   {app.BundleId}",
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Foreground = Res("TextFillColorSecondaryBrush", new SolidColorBrush(Microsoft.UI.Colors.Gray)),
        });
        if (!string.IsNullOrEmpty(note))
        {
            panel.Children.Add(new TextBlock
            {
                Text = note,
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Foreground = Res("TextFillColorTertiaryBrush", new SolidColorBrush(Microsoft.UI.Colors.Gray)),
            });
        }
        panel.Children.Add(list);
        panel.Children.Add(new TextBlock
        {
            Text = app.IsFree
                ? "免费应用会自动记入账号的已购列表，不产生费用。"
                : "付费应用需要先在 App Store 里购买过，才能取到安装包。",
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            Foreground = Res("TextFillColorTertiaryBrush", new SolidColorBrush(Microsoft.UI.Colors.Gray)),
        });
        panel.Children.Add(new TextBlock
        {
            Text = "安装包会保存到 " + IpaToolService.DownloadDir,
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            Foreground = Res("TextFillColorTertiaryBrush", new SolidColorBrush(Microsoft.UI.Colors.Gray)),
        });

        var dialog = new AppDialogContent
        {
            Title = L.T("StoreView.Download.Title.66fd41a8", "选择版本"),
            Content = panel,
            PrimaryButtonText = L.T("StoreView.Download.PrimaryButtonText.00287f1e", "下载"),
            CloseButtonText = L.T("ActivationDialog.CloseButtonText.002b540a", "取消"),
            DefaultButton = ContentDialogButton.Primary,
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return null;
        return (list.SelectedItem as ListViewItem)?.Tag as VersionChoice;
    }

    // ---------------------------------------------------------------- 文本

    private static string FormatDate(string raw)
    {
        if (DateTimeOffset.TryParse(raw, out var dto)) return dto.LocalDateTime.ToString("yyyy-MM-dd");
        return raw.Length > 10 ? raw[..10] : raw;
    }

    private static string FormatSize(long bytes)
    {
        if (bytes <= 0) return "未知大小";
        double mb = bytes / 1024.0 / 1024.0;
        return mb >= 1024 ? $"{mb / 1024:0.##} GB" : $"{mb:0.#} MB";
    }
}
