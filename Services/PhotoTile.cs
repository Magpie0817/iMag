using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace iMag.Services;

/// <summary>
/// 照片网格里的一块砖。缩略图是**按需**从设备读出来的（见 <see cref="ThumbnailCache"/>），
/// 没读到时显示类型占位字形，不会让整个网格卡住等图。
/// </summary>
public sealed class PhotoTile : INotifyPropertyChanged
{
    public DevicePhoto Photo { get; init; } = new();

    /// <summary>
    /// 时间轴分组标题砖：只显示「2026 年 11 月」，没有缩略图、不可选中、不可拖拽。
    /// 网格本身不支持跨列，所以标题占一格；它是每个月的第一块。
    /// </summary>
    public bool IsHeader { get; init; }
    public string HeaderText { get; init; } = "";

    public Visibility HeaderVisibility => IsHeader ? Visibility.Visible : Visibility.Collapsed;
    public Visibility PhotoVisibility => IsHeader ? Visibility.Collapsed : Visibility.Visible;

    private ImageSource? _thumb;
    public ImageSource? Thumb
    {
        get => _thumb;
        set
        {
            if (ReferenceEquals(_thumb, value)) return;
            _thumb = value;
            Raise(nameof(Thumb));
            Raise(nameof(PlaceholderVisibility));
        }
    }

    private string _sizeText = "读取中…";
    /// <summary>文件体积：列表阶段不算（要逐文件问设备），读到缩略图字节后顺手回填。
    /// 初始值刻意写「读取中…」而不是「—」：以前读不出来和还在读长得一模一样，
    /// 用户根本分不清是卡住了还是失败了。</summary>
    public string SizeText
    {
        get => _sizeText;
        set
        {
            if (_sizeText == value) return;
            _sizeText = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SizeText)));
        }
    }

    /// <summary>读图失败（格式不支持 / 文件损坏）：不再重试，直接留占位图标。</summary>
    public bool Failed { get; set; }

    public Visibility PlaceholderVisibility =>
        _thumb == null ? Visibility.Visible : Visibility.Collapsed;

    public string PlaceholderGlyph => Photo.Kind == PhotoKind.Video ? "\uE714" : "\uE91B";

    /// <summary>角标文字：视频 / 动态。空字符串表示不显示角标。</summary>
    public string BadgeText => Photo.Kind == PhotoKind.Video ? "视频"
                             : Photo.Kind == PhotoKind.LivePhoto ? "动态"
                             : "";

    public Visibility BadgeVisibility =>
        BadgeText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    public event PropertyChangedEventHandler? PropertyChanged;

    private void Raise(string name)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
