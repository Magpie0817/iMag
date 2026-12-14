using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using iMag.Services;

namespace iMag.Helpers;

/// <summary>
/// XAML 里声明式本地化：给控件挂一个 key，控件自己的中文原文留着当兜底。
///
///   &lt;Button Content="刷新" helpers:Loc.Text="Devices.Refresh"/&gt;
///   &lt;TextBox PlaceholderText="搜索" helpers:Loc.Placeholder="Devices.Search"/&gt;
///   &lt;InfoBar Title="…" Message="…" helpers:Loc.Title="…" helpers:Loc.Message="…"/&gt;
///
/// 为什么用附加属性而不是 x:Uid + resw：本项目的界面是 XAML + FindName 混着写的，
/// x:Uid 要动 resw / PRI，一旦打包出问题整片界面空白；附加属性只是普通 C#，
/// key 找不到时 L.T 会回落到控件上的中文原文，最坏情况跟没做本地化一样。
///
/// 控件类型不同，落点不同（TextBlock.Text / Button.Content / TextBox.Header），
/// 这里按控件分派，写错类型不会抛异常，只是不生效。
/// </summary>
public static class Loc
{
    // ---------------------------------------------------------------- Text

    public static readonly DependencyProperty TextProperty =
        DependencyProperty.RegisterAttached("Text", typeof(string), typeof(Loc),
            new PropertyMetadata(null, (d, e) => ApplyText(d, e.NewValue as string)));

    public static void SetText(DependencyObject element, string value) => element.SetValue(TextProperty, value);
    public static string GetText(DependencyObject element) => (string)element.GetValue(TextProperty);

    private static void ApplyText(DependencyObject d, string? key)
    {
        if (string.IsNullOrEmpty(key)) return;
        string text = L.T(key!);

        // L.T 找不到时返回 key 本身。这时什么都不做，保留 XAML 上的中文原文 ——
        // 资源文件没打进包、或者翻译还没补，界面也还是完整中文，不会露出 Devices.RefreshBtn 这种键名。
        if (string.Equals(text, key, StringComparison.Ordinal)) return;

        switch (d)
        {
            case TextBlock tb:
                tb.Text = text;
                // 本地化后文字往往比中文长，原来设了省略号的控件很容易被裁。
                // 悬停给出全文，不用为了看一句提示去拉窗口。
                if (tb.TextTrimming != TextTrimming.None &&
                    Microsoft.UI.Xaml.Controls.ToolTipService.GetToolTip(tb) == null)
                    Microsoft.UI.Xaml.Controls.ToolTipService.SetToolTip(tb, text);
                break;
            case TextBox box: box.Header = text; break;
            case PasswordBox pwd: pwd.Header = text; break;
            case ComboBox combo: combo.Header = text; break;
            case Slider slider: slider.Header = text; break;
            case ToggleSwitch toggle: toggle.Header = text; break;
            case Expander expander: expander.Header = text; break;
            case ButtonBase button: button.Content = text; break;   // Button / CheckBox / RadioButton / ToggleButton
            case ContentControl content: content.Content = text; break;   // NavigationViewItem / ListViewItem …
            case InfoBar bar: bar.Title = text; break;
        }
    }

    // ---------------------------------------------------------------- Placeholder

    public static readonly DependencyProperty PlaceholderProperty =
        DependencyProperty.RegisterAttached("Placeholder", typeof(string), typeof(Loc),
            new PropertyMetadata(null, (d, e) => ApplyPlaceholder(d, e.NewValue as string)));

    public static void SetPlaceholder(DependencyObject element, string value) => element.SetValue(PlaceholderProperty, value);
    public static string GetPlaceholder(DependencyObject element) => (string)element.GetValue(PlaceholderProperty);

    private static void ApplyPlaceholder(DependencyObject d, string? key)
    {
        if (string.IsNullOrEmpty(key)) return;
        string text = L.T(key!);
        if (string.Equals(text, key, StringComparison.Ordinal)) return;

        switch (d)
        {
            case TextBox box: box.PlaceholderText = text; break;
            case ComboBox combo: combo.PlaceholderText = text; break;
            case PasswordBox pwd: pwd.PlaceholderText = text; break;
            case AutoSuggestBox suggest: suggest.PlaceholderText = text; break;
            case RichEditBox rich: rich.PlaceholderText = text; break;
        }
    }

    // ---------------------------------------------------------------- InfoBar

    public static readonly DependencyProperty TitleProperty =
        DependencyProperty.RegisterAttached("Title", typeof(string), typeof(Loc),
            new PropertyMetadata(null, (d, e) => ApplyTitle(d, e.NewValue as string)));

    public static void SetTitle(DependencyObject element, string value) => element.SetValue(TitleProperty, value);
    public static string GetTitle(DependencyObject element) => (string)element.GetValue(TitleProperty);

    private static void ApplyTitle(DependencyObject d, string? key)
    {
        if (string.IsNullOrEmpty(key)) return;
        string text = L.T(key!);
        if (string.Equals(text, key, StringComparison.Ordinal)) return;
        if (d is InfoBar bar) bar.Title = text;
    }

    public static readonly DependencyProperty MessageProperty =
        DependencyProperty.RegisterAttached("Message", typeof(string), typeof(Loc),
            new PropertyMetadata(null, (d, e) => ApplyMessage(d, e.NewValue as string)));

    public static void SetMessage(DependencyObject element, string value) => element.SetValue(MessageProperty, value);
    public static string GetMessage(DependencyObject element) => (string)element.GetValue(MessageProperty);

    private static void ApplyMessage(DependencyObject d, string? key)
    {
        if (string.IsNullOrEmpty(key)) return;
        string text = L.T(key!);
        if (string.Equals(text, key, StringComparison.Ordinal)) return;
        if (d is InfoBar bar) bar.Message = text;
    }

    // ---------------------------------------------------------------- Description

    /// <summary>设置控件的 AutomationProperties.Name（读屏与测试用的无障碍名称）。</summary>
    public static readonly DependencyProperty DescriptionProperty =
        DependencyProperty.RegisterAttached("Description", typeof(string), typeof(Loc),
            new PropertyMetadata(null, (d, e) =>
            {
                if (d is not DependencyObject target) return;
                string? key = e.NewValue as string;
                if (string.IsNullOrEmpty(key)) return;
                string text = L.T(key!);
                if (string.Equals(text, key, StringComparison.Ordinal)) return;
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(target, text);
            }));

    public static void SetDescription(DependencyObject element, string value) => element.SetValue(DescriptionProperty, value);
    public static string GetDescription(DependencyObject element) => (string)element.GetValue(DescriptionProperty);
}
