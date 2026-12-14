using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace iMag.Services;

/// <summary>应用行右侧状态（安装过程 / 安装结果）的语义，决定文字颜色。</summary>
public enum AppStatusKind
{
    None,
    Progress,
    Success,
    Error,
}

public class AppInfo : INotifyPropertyChanged
{
    public string? BundleId { get; set; }
    public string? DisplayName { get; set; }
    public string? Version { get; set; }
    public string? AppType { get; set; }   // User / System
    /// <summary>
    /// 应用包的绝对路径（instproxy 的 Path 字段）。
    /// 取图标时用它换算出「从应用数据容器出发」的相对路径 —— iOS 9 起数据容器与
    /// 包容器分开存放，只靠 `..` 找不到 *.app，必须知道包在哪。
    /// </summary>
    public string? BundlePath { get; set; }
    public long? DiskUsage { get; set; }    // 字节

    private bool _isChecked;
    /// <summary>复选框选中状态（多选卸载用）。</summary>
    public bool IsChecked
    {
        get => _isChecked;
        set => Set(ref _isChecked, value);
    }

    private ImageSource? _icon;
    /// <summary>
    /// 应用图标：先用 iTunes Lookup 在线图快速铺一层，随后被设备侧真图标替换
    /// （见 AppsPage.FetchIconsAsync）。未取到时为 null，UI 回退占位图标。
    /// </summary>
    public ImageSource? Icon
    {
        get => _icon;
        set
        {
            if (Set(ref _icon, value))
            {
                // 联动模板中两个占位/图标的可见性
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IconVisibility)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(FallbackVisibility)));
            }
        }
    }

    public Visibility IconVisibility => Icon != null ? Visibility.Visible : Visibility.Collapsed;
    public Visibility FallbackVisibility => Icon != null ? Visibility.Collapsed : Visibility.Visible;

    // ---- 安装状态（正在安装 / 安装成功 / 安装失败原因） ----
    // 安装中的行还没有版本号和体积，右侧两列统一让给一句状态文字；
    // 装完之后走一次整表刷新，版本号和占用空间自然就回来了。

    private string? _statusText;
    private AppStatusKind _statusKind = AppStatusKind.None;

    /// <summary>右侧状态文字；为空表示这是一行普通应用（显示版本 + 占用空间）。</summary>
    public string? StatusText => _statusText;

    public Visibility StatusVisibility
        => string.IsNullOrEmpty(_statusText) ? Visibility.Collapsed : Visibility.Visible;

    public Visibility DetailVisibility
        => string.IsNullOrEmpty(_statusText) ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>状态文字颜色：失败红、成功绿、进行中灰。</summary>
    public Brush? StatusBrush
    {
        get
        {
            try
            {
                return _statusKind switch
                {
                    AppStatusKind.Error => _errorBrush ??= new SolidColorBrush(Color.FromArgb(255, 209, 52, 56)),
                    AppStatusKind.Success => _successBrush ??= new SolidColorBrush(Color.FromArgb(255, 16, 124, 16)),
                    _ => _progressBrush ??= new SolidColorBrush(Color.FromArgb(255, 120, 120, 120)),
                };
            }
            catch
            {
                // 极端情况下在非 UI 线程取到（不允许创建 DependencyObject）：不给颜色，不影响文字
                return null;
            }
        }
    }

    // 三种颜色各共用一份，避免每行每刷新一次都 new 一个 Brush
    private static SolidColorBrush? _errorBrush;
    private static SolidColorBrush? _successBrush;
    private static SolidColorBrush? _progressBrush;

    /// <summary>设置（或清除，传 null）本行的安装状态。</summary>
    public void SetStatus(string? text, AppStatusKind kind = AppStatusKind.Progress)
    {
        bool changed = _statusText != text || _statusKind != kind;
        _statusText = string.IsNullOrEmpty(text) ? null : text;
        _statusKind = _statusText == null ? AppStatusKind.None : kind;
        if (!changed) return;

        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(StatusText)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(StatusVisibility)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(DetailVisibility)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(StatusBrush)));
    }

    public string SizeText => FormatSize(DiskUsage);

    public event PropertyChangedEventHandler? PropertyChanged;

    private bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        return true;
    }

    public static string FormatSize(long? bytes)
    {
        if (bytes == null || bytes <= 0) return "-";
        double v = bytes.Value;
        string[] units = { "B", "KB", "MB", "GB" };
        int i = 0;
        while (v >= 1024 && i < units.Length - 1) { v /= 1024; i++; }
        return $"{v:F1} {units[i]}";
    }
}
