using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using iMag.Services;
using iMag.Services.Drivers;

namespace iMag.Helpers;

/// <summary>
/// 驱动修复弹层。同一个对话框承担三种状态：
///   ① 检测结果（列出四个 Apple 组件，缺的标红）
///   ② 修复中（进度条 + 每一步的即时状态）
///   ③ 完成（成功 / 仍需重装 / 失败原因）
///
/// 为什么不用页面内的浮层：这里没有任何拖放交互，ContentDialog 足够；
/// 而且它会横跨「等待设备」和「手动点驱动修复」两个入口，用静态类最好复用。
/// </summary>
public static class DriverRepairDialog
{
    private static bool _open;

    private sealed class Row
    {
        public AppleDriverKind Kind { get; init; }
        public string PackageKey { get; init; } = "";
        public FontIcon Icon { get; set; } = null!;
        public TextBlock Note { get; set; } = null!;
        public TextBlock State { get; set; } = null!;
    }

    /// <summary>
    /// 显示驱动修复对话框。
    /// <paramref name="reason"/> 为顶部提示语；<paramref name="afterFinish"/> 在修复结束后调用（通常用来重新检测设备）。
    /// </summary>
    public static async Task ShowAsync(
        XamlRoot? root, AppleDriverReport report, string? reason, Func<Task>? afterFinish)
    {
        if (root == null) return;
        if (_open)
        {
            App.Log("驱动修复对话框已在显示中，跳过重复打开");
            return;
        }

        _open = true;
        bool closed = false;

        var rows = new Dictionary<AppleDriverKind, Row>();
        var listPanel = new StackPanel { Spacing = 2 };

        foreach (var item in report.Items)
            listPanel.Children.Add(BuildRow(item, rows));

        var header = new TextBlock
        {
            Text = reason ?? "检查连接设备所需的 Apple 组件。",
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Opacity = 0.78,
            Margin = new Thickness(0, 0, 0, 10),
        };

        var progress = new ProgressBar
        {
            Minimum = 0,
            Maximum = 100,
            Value = 0,
            Height = 3,
            Visibility = Visibility.Collapsed,
            Margin = new Thickness(0, 14, 0, 0),
        };

        var status = new TextBlock
        {
            Text = report.HasAnyProblem
                ? "缺少的组件将自动安装。"
                : "组件已全部就绪。",
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Opacity = 0.72,
            Margin = new Thickness(0, 12, 0, 0),
        };

        var body = new StackPanel
        {
            Children = { header, listPanel, progress, status },
            MinWidth = 380,
        };

        var dialog = new AppDialogContent
        {
            Title = report.HasAnyProblem ? "设备驱动需要修复" : "设备驱动检查",
            Content = new ScrollViewer
            {
                Content = body,
                MaxHeight = 460,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollMode = ScrollMode.Disabled,
            },
            PrimaryButtonText = report.HasAnyProblem ? "立即修复" : "",
            CloseButtonText = report.HasAnyProblem ? "稍后" : "知道了",
            DefaultButton = report.HasAnyProblem ? ContentDialogButton.Primary : ContentDialogButton.Close,
            XamlRoot = root,
        };

        bool running = false;
        bool finished = false;

        dialog.PrimaryButtonClick += async (s, e) =>
        {
            // 修复已经结束：这次点的是「重新检测」，让对话框正常关闭，再重测设备
            if (finished)
            {
                try { if (afterFinish != null) await afterFinish(); } catch { }
                return;
            }

            // 关键：取消默认关闭行为，把对话框留在原地当「进度面板」用
            e.Cancel = true;
            if (running) return;

            running = true;
            s.IsPrimaryButtonEnabled = false;
            s.PrimaryButtonText = "修复中…";
            progress.Visibility = Visibility.Visible;
            progress.IsIndeterminate = true;
            status.Text = "即将请求管理员权限（UAC），同意后自动安装。";

            try
            {
                Func<bool> connected = () =>
                {
                    try { return DeviceEnumerator.ListAll().Count > 0; }
                    catch { return false; }
                };

                var reporter = new Progress<RepairProgress>(p =>
                {
                    if (closed) return;
                    try
                    {
                        if (p.Percent > 0)
                        {
                            progress.IsIndeterminate = false;
                            progress.Value = Math.Clamp(p.Percent, 0, 100);
                        }
                        if (!string.IsNullOrEmpty(p.Message)) status.Text = p.Message;

                        if (p.ItemKey != null && p.ItemState is { } state)
                        {
                            foreach (var kv in rows)
                            {
                                if (kv.Value.PackageKey != p.ItemKey) continue;
                                ApplyRowState(kv.Value, state);
                            }
                        }
                    }
                    catch { }
                });

                var repair = new AppleDriverRepair();
                var result = await repair.RunAsync(
                    report, allowReinstall: true, connected, reporter, System.Threading.CancellationToken.None);

                if (!closed)
                {
                    ApplyReport(rows, result.Report);

                    progress.IsIndeterminate = false;
                    progress.Value = 100;
                    progress.Visibility = result.Ok ? Visibility.Collapsed : Visibility.Visible;

                    status.Text = result.Message + (result.Reinstalled ? "\n已执行卸载重装。" : "");
                    s.PrimaryButtonText = result.Ok ? "重新检测" : "再试一次";
                    s.IsPrimaryButtonEnabled = true;
                }

                if (result.Ok)
                {
                    finished = true;
                    // 顺手让主窗口重新检测一次（对话框可能已经被关掉）
                    if (afterFinish != null)
                    {
                        try { await afterFinish(); } catch { }
                    }
                }
            }
            catch (Exception ex)
            {
                App.Log("驱动修复失败: " + ex);
                if (!closed)
                {
                    progress.Visibility = Visibility.Collapsed;
                    status.Text = "修复过程出错：" + ex.Message;
                    s.PrimaryButtonText = "重试";
                    s.IsPrimaryButtonEnabled = true;
                }
            }
            finally
            {
                running = false;
            }
        };

        dialog.Closed += (_, _) => closed = true;
        dialog.Closing += (_, _) =>
        {
            // 修复中允许关闭：提权后的 msiexec 是独立进程，关掉界面也会继续装完
            if (running && !closed)
                App.Log("驱动修复对话框在安装过程中被关闭，安装继续在后台执行");
        };

        try
        {
            await dialog.ShowAsync();
        }
        catch (Exception ex)
        {
            App.Log("显示驱动修复对话框失败: " + ex.Message);
        }
        finally
        {
            _open = false;
        }
    }

    private static UIElement BuildRow(AppleDriverItem item, Dictionary<AppleDriverKind, Row> rows)
    {
        var grid = new Grid { ColumnSpacing = 10, Padding = new Thickness(0, 7, 0, 7) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var icon = new FontIcon
        {
            FontSize = 16,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 1, 0, 0),
            Glyph = "\uE710",
            Foreground = MakeBrush("#9AA0A6"),
        };
        Grid.SetColumn(icon, 0);

        var text = new StackPanel { Spacing = 1 };
        var title = new TextBlock
        {
            Text = item.Title,
            FontSize = 13,
            TextWrapping = TextWrapping.Wrap,
        };
        var note = new TextBlock
        {
            Text = item.Note,
            FontSize = 11,
            Opacity = 0.66,
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
        };
        text.Children.Add(title);
        text.Children.Add(note);
        Grid.SetColumn(text, 1);

        var state = new TextBlock
        {
            Text = item.Optional && item.NeedsWork ? item.StateText + " | 可选" : item.StateText,
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center,
            Opacity = 0.72,
        };
        Grid.SetColumn(state, 2);

        grid.Children.Add(icon);
        grid.Children.Add(text);
        grid.Children.Add(state);

        var package = AppleDriverCatalog.For(item.Kind);
        rows[item.Kind] = new Row
        {
            Kind = item.Kind,
            PackageKey = package?.Key ?? "",
            Icon = icon,
            Note = note,
            State = state,
        };
        ApplyRowState(rows[item.Kind], item.State == AppleDriverState.Ok
            ? RepairItemState.Done
            : RepairItemState.Pending);

        return grid;
    }

    private static void ApplyReport(Dictionary<AppleDriverKind, Row> rows, AppleDriverReport report)
    {
        try
        {
            foreach (var item in report.Items)
            {
                if (!rows.TryGetValue(item.Kind, out var row)) continue;
                row.Note.Text = item.Note;
                row.State.Text = item.Optional && item.NeedsWork
                    ? item.StateText + " | 可选"
                    : item.StateText;
                ApplyRowState(row, item.State == AppleDriverState.Ok
                    ? RepairItemState.Done
                    : RepairItemState.Pending);
            }
        }
        catch { }
    }

    private static void ApplyRowState(Row row, RepairItemState state)
    {
        try
        {
            switch (state)
            {
                case RepairItemState.Done:
                    row.Icon.Glyph = "\uE73E";
                    row.Icon.Foreground = MakeBrush("#3FA45B");
                    break;
                case RepairItemState.Working:
                    row.Icon.Glyph = "\uE895";     // Sync
                    row.Icon.Foreground = MakeBrush("#4A90D9");
                    break;
                case RepairItemState.Failed:
                    row.Icon.Glyph = "\uE7BA";     // Warning
                    row.Icon.Foreground = MakeBrush("#D9534F");
                    break;
                case RepairItemState.Skipped:
                    row.Icon.Glyph = "\uE738";
                    row.Icon.Foreground = MakeBrush("#9AA0A6");
                    break;
                default:
                    row.Icon.Glyph = "\uE710";     // Add
                    row.Icon.Foreground = MakeBrush("#9AA0A6");
                    break;
            }
        }
        catch { }
    }

    private static Brush MakeBrush(string hex)
    {
        try
        {
            return new SolidColorBrush(ParseColor(hex));
        }
        catch
        {
            return new SolidColorBrush(Microsoft.UI.Colors.Gray);
        }
    }

    private static Windows.UI.Color ParseColor(string hex)
    {
        hex = hex.TrimStart('#');
        byte r = Convert.ToByte(hex.Substring(0, 2), 16);
        byte g = Convert.ToByte(hex.Substring(2, 2), 16);
        byte b = Convert.ToByte(hex.Substring(4, 2), 16);
        return Windows.UI.Color.FromArgb(255, r, g, b);
    }
}
