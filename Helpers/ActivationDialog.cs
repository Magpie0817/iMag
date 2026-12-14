using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using iMag.Services;

namespace iMag.Helpers;

/// <summary>
/// 设备激活对话框。
///
/// 只有一层：状态文字 + 跳过设置 + 激活按钮。激活锁触发时同层切换成
/// Apple ID / 密码表单（WinUI 同时只允许一个 ContentDialog，不能再叠一层）。
/// 表单字段由激活服务器下发，界面按服务器给的类型渲染，不写死字段名。
/// </summary>
public static class ActivationDialog
{
    /// <summary>弹出激活流程。返回 true 表示设备已激活（调用方需要刷新设备信息）。</summary>
    public static async Task<bool> ShowAsync(XamlRoot? root, string udid, string? productVersion = null)
    {
        bool activated = false;
        bool busy = false;
        bool sessionMode = false;
        ActivationForm? form = null;
        var inputs = new List<(ActivationField Field, Control Box)>();

        var status = new TextBlock
        {
            Text = L.T("ActivationDialog.Text.30bef0f2", "设备未激活。"),
            TextWrapping = TextWrapping.Wrap,
            FontSize = 13,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var ring = new ProgressRing { Width = 18, Height = 18, IsActive = false, Visibility = Visibility.Collapsed };

        var statusRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        statusRow.Children.Add(ring);
        statusRow.Children.Add(status);

        var formPanel = new StackPanel { Spacing = 8, Visibility = Visibility.Collapsed };
        var skip = new CheckBox { Content = L.T("ActivationDialog.Content.2b3c2dc8", "跳过设置") };

        var panel = new StackPanel { Spacing = 14, MinWidth = 360 };
        panel.Children.Add(statusRow);
        panel.Children.Add(formPanel);
        panel.Children.Add(skip);

        var dialog = new AppDialogContent
        {
            Title = L.T("ActivationDialog.Title.16428c94", "激活设备"),
            Content = panel,
            PrimaryButtonText = L.T("ActivationDialog.PrimaryButtonText.00399c7b", "激活"),
            CloseButtonText = L.T("ActivationDialog.CloseButtonText.002b540a", "取消"),
            DefaultButton = ContentDialogButton.Primary,
        };
        if (root != null) dialog.XamlRoot = root;

        void SetBusy(bool value)
        {
            busy = value;
            ring.IsActive = value;
            ring.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
            dialog.IsPrimaryButtonEnabled = !value;
            skip.IsEnabled = !value;
            foreach (var (_, box) in inputs) box.IsEnabled = !value;
        }

        // 服务器下发的表单 → 输入框。密码类字段按服务器标记走 PasswordBox。
        void ShowForm(ActivationForm next)
        {
            form = next;
            formPanel.Children.Clear();
            inputs.Clear();

            if (!string.IsNullOrWhiteSpace(next.Description))
            {
                formPanel.Children.Add(new TextBlock
                {
                    Text = next.Description,
                    TextWrapping = TextWrapping.Wrap,
                    FontSize = 12,
                    Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Gray),
                });
            }

            foreach (var field in next.Fields)
            {
                if (field.Secure)
                {
                    var box = new PasswordBox { Header = field.Label, PlaceholderText = field.Placeholder, Width = 320 };
                    formPanel.Children.Add(box);
                    inputs.Add((field, box));
                }
                else
                {
                    var box = new TextBox { Header = field.Label, PlaceholderText = field.Placeholder, Width = 320 };
                    formPanel.Children.Add(box);
                    inputs.Add((field, box));
                }
            }

            formPanel.Visibility = Visibility.Visible;
            dialog.PrimaryButtonText = "继续";
        }

        /// <summary>把用户填的内容打包；有必填项为空时返回 null 并把提示写在状态行。</summary>
        ActivatedAnswers? CollectAnswers()
        {
            if (form == null) return null;

            var answers = new ActivatedAnswers { SessionMode = sessionMode };
            foreach (var (field, box) in inputs)
            {
                var value = box is PasswordBox pb ? pb.Password : ((TextBox)box).Text;
                if (string.IsNullOrWhiteSpace(value))
                {
                    status.Text = "请填写" + field.Label + "。";
                    return null;
                }
                answers.Fields.Add(new KeyValuePair<string, string>(field.Id, value.Trim()));
            }
            foreach (var kv in form.ServerInfo) answers.ServerInfo[kv.Key] = kv.Value;
            return answers;
        }

        dialog.PrimaryButtonClick += async (_, args) =>
        {
            args.Cancel = true;      // 关闭时机由流程决定
            // 已经激活过：这一步的按钮只是「完成」
            if (activated) { dialog.Hide(); return; }
            if (busy) return;

            var answers = inputs.Count > 0 ? CollectAnswers() : null;
            if (inputs.Count > 0 && answers == null) return;

            SetBusy(true);
            status.Text = "正在激活…";
            try
            {
                var result = await Task.Run(() => DeviceActivation.Activate(udid, answers, productVersion));
                switch (result.State)
                {
                    case ActivationState.NeedCredentials:
                        status.Text = result.Message;
                        sessionMode = result.SessionMode;
                        if (result.Form != null) ShowForm(result.Form);
                        break;

                    case ActivationState.Activated:
                        activated = true;
                        App.SetSelectedDeviceActivated(true);
                        status.Text = "设备已激活。";

                        if (skip.IsChecked == true)
                        {
                            status.Text = "设备已激活，正在跳过设置…";
                            var (ok, message) = await Task.Run(() =>
                            {
                                bool r = DeviceActivation.SkipSetup(udid, out var m);
                                return (r, m);
                            });
                            status.Text = message;
                            skip.IsEnabled = false;
                            if (ok)
                            {
                                // 设备马上重启，弹窗留着也没意义
                                await Task.Delay(1200);
                                dialog.Hide();
                            }
                            else
                            {
                                // 跳过没成功就把原因留在屏幕上，别一闪而过
                                dialog.PrimaryButtonText = "完成";
                            }
                        }
                        else
                        {
                            await Task.Delay(900);
                            dialog.Hide();
                        }
                        break;

                    default:
                        status.Text = result.Message;
                        break;
                }
            }
            finally { SetBusy(false); }
        };

        await dialog.ShowAsync();
        return activated;
    }
}
