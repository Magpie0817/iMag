using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using iMag.Helpers;
using iMag.Services;

namespace iMag.Pages;

/// <summary>边栏排序列表里的一行。</summary>
public sealed class SidebarOrderRow : INotifyPropertyChanged
{
    public string Tag { get; init; } = "";
    public string Name { get; init; } = "";
    public string Glyph { get; init; } = "";
    public string Hint { get; init; } = "";

    private bool _canUp = true;
    private bool _canDown = true;
    public bool CanUp
    {
        get => _canUp;
        set { if (_canUp != value) { _canUp = value; OnChanged(nameof(CanUp)); } }
    }

    public bool CanDown
    {
        get => _canDown;
        set { if (_canDown != value) { _canDown = value; OnChanged(nameof(CanDown)); } }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnChanged(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>设置 → 个性化 → 边栏：调整边栏顶部图标的顺序，改完立刻应用到主窗口。</summary>
public sealed partial class SettingsSidebarPage : Page
{
    private readonly ObservableCollection<SidebarOrderRow> _rows = new();

    public SettingsSidebarPage()
    {
        this.InitializeComponent();
        OrderList.ItemsSource = _rows;
        Rebuild();
        this.Loaded += OnLoaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        // 每次进页面按当前开发者模式重算可见项（在设置里开关开发者模式后回来能立刻生效）
        Rebuild();
        AnimationHelper.FadeSlideIn(Root, AppSettings.Instance.ReduceEffects, offsetX: 0, offsetY: 16);
    }

    private void Back_Click(object sender, RoutedEventArgs e)
    {
        if (this.Frame?.CanGoBack == true) this.Frame.GoBack();
    }

    /// <summary>按当前顺序重建列表，并刷新每行的上/下移可用性。</summary>
    private void Rebuild(string? hint = null)
    {
        _rows.Clear();
        bool dev = AppSettings.Instance.DeveloperMode;

        foreach (var tag in SidebarLayout.Current())
        {
            var meta = SidebarLayout.Find(tag);
            if (meta == null) continue;
            // 开发者模式没开时，边栏里本来就没有这两项，设置页也不该列出来
            if (meta.DeveloperOnly && !dev) continue;

            _rows.Add(new SidebarOrderRow
            {
                Tag = meta.Tag,
                Name = meta.Name,
                Glyph = meta.Glyph,
                Hint = meta.Hint
            });
        }
        RefreshButtons();

        if (hint != null) StatusText.Text = hint;
        else StatusText.Text = SidebarLayout.IsDefault() ? "当前为默认顺序" : "已自定义顺序";
    }

    private void RefreshButtons()
    {
        for (int i = 0; i < _rows.Count; i++)
        {
            _rows[i].CanUp = i > 0;
            _rows[i].CanDown = i < _rows.Count - 1;
        }
    }

    private void Move(SidebarOrderRow row, int delta)
    {
        int i = _rows.IndexOf(row);
        if (i < 0) return;
        int j = i + delta;
        if (j < 0 || j >= _rows.Count) return;

        _rows.Move(i, j);
        RefreshButtons();
        Persist();
    }

    private void MoveUp_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.DataContext is SidebarOrderRow row)
            Move(row, -1);
    }

    private void MoveDown_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.DataContext is SidebarOrderRow row)
            Move(row, +1);
    }

    /// <summary>保存顺序并让主窗口立刻重排（不用重启）。</summary>
    private void Persist()
    {
        try
        {
            // 开发者专属项没展示时，不能直接把可见项交给 Save()：
            // Save() 会把缺失项补到末尾，开关一次开发者模式，边栏顺序就变了。
            // 这里按「完整顺序的骨架」把可见项依次填回原来的槽位，隐藏项保持原位。
            var full = SidebarLayout.Current();
            var visible = _rows.Select(r => r.Tag).ToList();
            bool Shown(string t) => visible.Exists(v => v.Equals(t, StringComparison.OrdinalIgnoreCase));

            var merged = new List<string>(full.Count);
            int next = 0;
            foreach (var tag in full)
            {
                if (Shown(tag))
                {
                    if (next < visible.Count) merged.Add(visible[next++]);
                }
                else
                {
                    merged.Add(tag);
                }
            }
            while (next < visible.Count) merged.Add(visible[next++]);

            SidebarLayout.Save(merged);
            (App.MainWindow as MainWindow)?.ApplySidebarOrder();
            //StatusText.Text = "已保存：" + string.Join(" → ", _rows.Select(r => r.Name));
        }
        catch (Exception ex)
        {
            StatusText.Text = "保存失败：" + ex.Message;
            App.Log("保存边栏顺序失败: " + ex.Message);
        }
    }

    private void Reset_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            SidebarLayout.Reset();
            Rebuild("已恢复默认顺序");
            (App.MainWindow as MainWindow)?.ApplySidebarOrder();
        }
        catch (Exception ex)
        {
            StatusText.Text = "恢复失败：" + ex.Message;
            App.Log("恢复边栏默认顺序失败: " + ex.Message);
        }
    }
}
