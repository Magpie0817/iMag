using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.UI.Xaml.Controls;

namespace iMag.Services;

/// <summary>边栏顶部一个可拖动排序的图标。</summary>
public sealed class SidebarEntry
{
    public string Tag { get; init; } = "";
    public string Name { get; init; } = "";
    public string Glyph { get; init; } = "";     // Segoe MDL2 Assets 字形
    public string Hint { get; init; } = "";
    /// <summary>仅开发者模式可见（边栏本身也只在开发者模式下露出）。设置页据此隐藏。</summary>
    public bool DeveloperOnly { get; init; }
}

/// <summary>
/// 边栏顶部图标的顺序：读写 AppSettings.SidebarOrder，并把顺序应用到 NavigationView。
/// 只处理顶部 MenuItems（设备信息 / 应用管理 / 刷机 / 工具箱 / 多任务）；
/// 底部的「下载」「设置」与设备选择器属于固定区域，位置不参与自定义。
/// </summary>
public static class SidebarLayout
{
    /// <summary>未自定义时的默认顺序。</summary>
    public static readonly string[] DefaultOrder = { "Devices", "Apps", "Data", "Flash", "Toolbox", "MultiTask" };

    /// <summary>可排序图标的元信息（名称 / 图标 / 说明），供设置页展示。</summary>
    public static readonly SidebarEntry[] Catalog =
    {
        new() { Tag = "Devices",   Name = "设备信息", Glyph = "\uE8EA", Hint = L.T("SidebarLayout.Hint.d11f0784", "设备概况") },
        new() { Tag = "Apps",      Name = "应用管理", Glyph = "\uE71D", Hint = L.T("SidebarLayout.Hint.c6ddb009", "已安装应用、安装与备份") },
        new() { Tag = "Data",      Name = "数据管理", Glyph = "\uE8F1", Hint = L.T("SidebarLayout.Hint.024828f5", "照片与视频"), DeveloperOnly = true },
        new() { Tag = "Flash",     Name = "刷机",     Glyph = "\uE74A", Hint = L.T("SidebarLayout.Hint.9bf55497", "固件与恢复模式"),     DeveloperOnly = true },
        new() { Tag = "Toolbox",   Name = "工具箱",   Glyph = "\uE921", Hint = L.T("SidebarLayout.Hint.ff90a7ec", "日志、电池、恢复模式") },
        new() { Tag = "MultiTask", Name = "多任务",   Glyph = "\uE7C4", Hint = L.T("SidebarLayout.Hint.9d3ad143", "已打开的工具") },
    };

    public static SidebarEntry? Find(string tag) =>
        Catalog.FirstOrDefault(e => e.Tag.Equals(tag, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// 当前顺序：已保存的顺序里剔除未知项，再把新增（未来加入）的图标补在末尾。
    /// 保证返回值一定包含全部可排序图标、且无重复。
    /// </summary>
    public static List<string> Current()
    {
        var result = new List<string>();

        foreach (var t in (AppSettings.Instance.SidebarOrder ?? "").Split(
                     new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var tag = Catalog.FirstOrDefault(c => c.Tag.Equals(t, StringComparison.OrdinalIgnoreCase))?.Tag;
            if (tag != null && !result.Contains(tag)) result.Add(tag);
        }

        // 新增图标（例如后来加入的「数据管理」）不能一股脑丢到最后：
        // 按默认顺序插到它前一个已存在图标的后面，老用户的边栏顺序才不会莫名其妙被打乱。
        foreach (var t in DefaultOrder)
        {
            if (result.Contains(t)) continue;

            int insertAt = result.Count;
            int defaultIndex = Array.IndexOf(DefaultOrder, t);
            for (int i = defaultIndex - 1; i >= 0; i--)
            {
                int pos = result.IndexOf(DefaultOrder[i]);
                if (pos >= 0) { insertAt = pos + 1; break; }
            }
            result.Insert(insertAt, t);
        }

        return result;
    }

    /// <summary>保存顺序（自动补齐缺失项）。</summary>
    public static void Save(IEnumerable<string> order)
    {
        var list = new List<string>();
        foreach (var t in order)
        {
            var tag = Catalog.FirstOrDefault(c => c.Tag.Equals(t, StringComparison.OrdinalIgnoreCase))?.Tag;
            if (tag != null && !list.Contains(tag)) list.Add(tag);
        }
        foreach (var t in DefaultOrder)
            if (!list.Contains(t)) list.Add(t);

        AppSettings.Instance.SidebarOrder = string.Join(",", list);
    }

    public static void Reset() => AppSettings.Instance.SidebarOrder = "";

    public static bool IsDefault()
    {
        var cur = Current();
        return cur.Count == DefaultOrder.Length && cur.SequenceEqual(DefaultOrder);
    }

    /// <summary>
    /// 把顺序应用到 NavigationView 的顶部项。已一致时不做任何操作（避免打断选中态）。
    /// </summary>
    public static void Apply(NavigationView? nav)
    {
        if (nav == null) return;

        var items = new Dictionary<string, NavigationViewItem>(StringComparer.OrdinalIgnoreCase);
        var present = new List<string>();
        foreach (var it in nav.MenuItems)
        {
            if (it is not NavigationViewItem ni) continue;
            var tag = ni.Tag?.ToString();
            if (string.IsNullOrEmpty(tag) || items.ContainsKey(tag)) continue;
            items[tag] = ni;
            present.Add(tag);
        }
        if (items.Count == 0) return;

        // 目标顺序：设置里的顺序 → 只保留当前确实存在的项 → 未列出的补到末尾
        var target = Current().Where(t => items.ContainsKey(t)).ToList();
        foreach (var t in present)
            if (!target.Any(x => x.Equals(t, StringComparison.OrdinalIgnoreCase))) target.Add(t);

        if (present.SequenceEqual(target)) return;   // 已经一致

        var selectedTag = (nav.SelectedItem as NavigationViewItem)?.Tag?.ToString();

        // 备份一份：万一中间抛异常就把边栏还原，绝不能留下空边栏
        var backup = new List<NavigationViewItem>();
        foreach (var it in nav.MenuItems)
            if (it is NavigationViewItem bni) backup.Add(bni);

        try
        {
            // 关键：先把选中项清空再清空集合。
            // 否则 NavigationView 内部还持有"选中项"引用，而该对象已被移出集合，
            // 下一次布局/激活时会解引用到空对象直接崩（原生侧空引用，托管栈看不到）。
            try { nav.SelectedItem = null; } catch { }

            nav.MenuItems.Clear();
            foreach (var t in target) nav.MenuItems.Add(items[t]);
        }
        catch
        {
            try
            {
                nav.MenuItems.Clear();
                foreach (var b in backup) nav.MenuItems.Add(b);
            }
            catch { }
            throw;
        }

        if (!string.IsNullOrEmpty(selectedTag) && items.TryGetValue(selectedTag, out var sel))
        {
            try { nav.SelectedItem = sel; } catch { /* 高亮失败不影响功能 */ }
        }
    }
}
