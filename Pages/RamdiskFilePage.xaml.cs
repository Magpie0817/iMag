using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using Windows.Storage.Pickers;
using iMag.Services;

namespace iMag.Pages;

/// <summary>
/// ramdisk 里的文件管理（SFTP）。
///
/// ramdisk 没有 AFC，能用的只有 SSH，所以这里用 SFTP 做和「数据管理」等价的操作：
/// 列目录、进目录、下载、上传、删除。交互刻意贴近 AFC 那套（双击进目录、选中再操作）。
/// </summary>
public sealed partial class RamdiskFilePage : Page
{
    private readonly RamdiskSftp _sftp = new();
    private readonly CancellationTokenSource _cts = new();

    private string _path = "/";
    private RamdiskSftp.Entry? _selected;
    private bool _busy;

    public RamdiskFilePage()
    {
        this.InitializeComponent();
        this.Loaded += (_, _) => _ = ConnectAndLoadAsync();
        this.Unloaded += (_, _) => { try { _cts.Cancel(); } catch { } _sftp.Dispose(); };
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _ = ConnectAndLoadAsync();
    }

    private async Task ConnectAndLoadAsync()
    {
        if (_busy) return;
        _busy = true;
        StatusText.Text = "正在连接…";

        try
        {
            if (!_sftp.Connected)
            {
                var udid = App.SelectedDeviceUdid;
                if (string.IsNullOrWhiteSpace(udid))
                {
                    StatusText.Text = "设备不在 usbmux 里。ramdisk 起来后需要重开一次 SSH 或插拔数据线。";
                    return;
                }
                await _sftp.ConnectAsync(udid!, "alpine", _cts.Token).ConfigureAwait(true);
            }

            await LoadAsync(_path).ConfigureAwait(true);
        }
        catch (OperationCanceledException) { StatusText.Text = "已取消"; }
        catch (Exception ex)
        {
            DiagTracer.Trace("RamdiskFile", "连接失败: " + ex.Message);
            StatusText.Text = "连接失败，确认设备在 ramdisk 里。";
        }
        finally { _busy = false; }
    }

    private async Task LoadAsync(string path)
    {
        try
        {
            var items = await _sftp.ListAsync(path, _cts.Token).ConfigureAwait(true);
            _path = path;
            PathText.Text = path;

            var rows = new List<Row>();
            foreach (var e in items)
                rows.Add(new Row
                {
                    Name = e.Name,
                    FullPath = e.FullPath,
                    IsDirectory = e.IsDirectory,
                    Glyph = e.IsDirectory ? "\uE8B7" : "\uE8A5",
                    SizeText = e.IsDirectory ? "" : FormatSize(e.Size),
                    Entry = e,
                });

            FileList.ItemsSource = rows;
            StatusText.Text = $"{rows.Count} 项";
            _selected = null;
            DownloadBtn.IsEnabled = DeleteBtn.IsEnabled = false;
        }
        catch (Exception ex)
        {
            DiagTracer.Trace("RamdiskFile", "列目录失败: " + ex.Message);
            StatusText.Text = "读不到这个目录";
        }
    }

    private static string FormatSize(long bytes)
        => bytes >= 1024L * 1024 * 1024 ? $"{bytes / 1024.0 / 1024 / 1024:0.0} GB"
         : bytes >= 1024 * 1024 ? $"{bytes / 1024.0 / 1024:0.0} MB"
         : $"{bytes / 1024.0:0} KB";

    public sealed class Row
    {
        public string Name { get; init; } = "";
        public string FullPath { get; init; } = "";
        public bool IsDirectory { get; init; }
        public string Glyph { get; init; } = "";
        public string SizeText { get; init; } = "";
        public RamdiskSftp.Entry Entry { get; init; } = new();
    }

    private void FileList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        _selected = (FileList.SelectedItem as Row)?.Entry;
        bool isFile = _selected is { IsDirectory: false };
        DownloadBtn.IsEnabled = isFile;
        DeleteBtn.IsEnabled = _selected != null;
    }

    private async void FileList_DoubleTapped(object sender, Microsoft.UI.Xaml.Input.DoubleTappedRoutedEventArgs e)
    {
        if (_selected is not { IsDirectory: true } dir) return;
        await LoadAsync(dir.FullPath);
    }

    private async void Up_Click(object sender, RoutedEventArgs e)
    {
        if (_path == "/" || _path.Length == 0) return;
        int at = _path.TrimEnd('/').LastIndexOf('/');
        await LoadAsync(at <= 0 ? "/" : _path[..at]);
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await LoadAsync(_path);

    private async void Download_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is not { IsDirectory: false } file) return;

        try
        {
            var picker = new FileSavePicker();
            var win = App.MainWindow;
            if (win != null)
                WinRT.Interop.InitializeWithWindow.Initialize(picker,
                    WinRT.Interop.WindowNative.GetWindowHandle(win));
            picker.SuggestedFileName = file.Name;
            picker.FileTypeChoices.Add("所有文件", new List<string> { "." + (file.Name.Contains('.') ? file.Name[(file.Name.LastIndexOf('.') + 1)..] : "bin") });

            var target = await picker.PickSaveFileAsync();
            if (target == null) return;

            StatusText.Text = "正在下载 " + file.Name + "…";
            await _sftp.DownloadAsync(file.FullPath, target.Path, _cts.Token).ConfigureAwait(true);
            StatusText.Text = "已保存到 " + target.Path;
        }
        catch (Exception ex)
        {
            DiagTracer.Trace("RamdiskFile", "下载失败: " + ex.Message);
            StatusText.Text = "下载失败";
        }
    }

    private async void Upload_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FileOpenPicker();
            var win = App.MainWindow;
            if (win != null)
                WinRT.Interop.InitializeWithWindow.Initialize(picker,
                    WinRT.Interop.WindowNative.GetWindowHandle(win));
            picker.FileTypeFilter.Add("*");

            var picked = await picker.PickSingleFileAsync();
            if (picked == null) return;

            var remote = _path.TrimEnd('/') + "/" + picked.Name;
            StatusText.Text = "正在上传 " + picked.Name + "…";
            await _sftp.UploadAsync(picked.Path, remote, _cts.Token).ConfigureAwait(true);
            StatusText.Text = "已上传到 " + remote;
            await LoadAsync(_path);
        }
        catch (Exception ex)
        {
            DiagTracer.Trace("RamdiskFile", "上传失败: " + ex.Message);
            StatusText.Text = "上传失败";
        }
    }

    private async void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (_selected == null) return;

        var dialog = new ContentDialog
        {
            RequestedTheme = Helpers.ThemeHelper.DialogTheme(),
            Title = "删除",
            Content = "确定删除 " + _selected.Name + " 吗？",
            PrimaryButtonText = "删除",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = this.XamlRoot,
        };

        try { if (await dialog.ShowAsync() != ContentDialogResult.Primary) return; }
        catch { return; }

        try
        {
            await _sftp.DeleteAsync(_selected.FullPath, _selected.IsDirectory, _cts.Token).ConfigureAwait(true);
            StatusText.Text = "已删除";
            await LoadAsync(_path);
        }
        catch (Exception ex)
        {
            DiagTracer.Trace("RamdiskFile", "删除失败: " + ex.Message);
            StatusText.Text = "删除失败";
        }
    }
}
