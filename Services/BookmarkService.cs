using System;
using System.Collections.Generic;
using System.Linq;

namespace iMag.Services;

/// <summary>一条 Safari 书签。</summary>
public sealed class BookmarkItem
{
    public string Title { get; init; } = "";
    public string Url { get; init; } = "";
    public string Folder { get; init; } = "";

    /// <summary>没有标题时用域名兜底，别让列表出现一排空白行。</summary>
    public string DisplayTitle
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(Title)) return Title;
            try { return new Uri(Url).Host; } catch { return Url; }
        }
    }

    public string Subtitle => string.IsNullOrWhiteSpace(Folder) ? Url : Folder + " | " + Url;
}

public sealed class BookmarksSnapshot
{
    public List<BookmarkItem> Items { get; init; } = new();
    public string? Error { get; init; }
    public string Source { get; init; } = "";
}

/// <summary>
/// Safari 书签读取：解析备份里的 <c>HomeDomain/Library/Safari/Bookmarks.db</c>。
///
/// 表 <c>bookmarks</c> 里文件夹和书签混在一起，靠 <c>url</c> 是否为空区分；
/// 父子关系是 <c>parent</c> 指向同表的 <c>id</c>，这里只取一级文件夹名，
/// 足够列表展示（深层嵌套按最靠近的那层命名，不做树）。
/// </summary>
public static class BookmarkService
{
    public static BookmarksSnapshot Load(string? udid)
    {
        var backup = BackupReader.Find(udid);
        if (backup == null)
        {
            return new BookmarksSnapshot
            {
                Error = "本机还没有 iPhone 备份。Safari 书签库在设备的 HomeDomain 里，未越狱时只能从备份读取：\n"
                      + "用 iTunes / 访达（或 Apple Devices）做一次本电脑备份，然后回来点刷新即可。\n"
                      + "查找位置：" + BackupReader.DescribeSearchRoots()
            };
        }

        var dbPath = BackupReader.ExtractToCache(backup, "HomeDomain",
            "Library/Safari/Bookmarks.db", out var error);
        if (dbPath == null)
        {
            return new BookmarksSnapshot
            {
                Error = error + "\n（iOS 12 之前的书签存在 Bookmarks.plist 里，暂不支持这种旧格式）",
                Source = backup.Root
            };
        }

        using var db = SqliteDb.Open(dbPath);
        if (db == null)
        {
            return new BookmarksSnapshot
            {
                Error = "备份里的书签库打不开：备份可能启用了加密，或文件被占用。",
                Source = backup.Root
            };
        }

        var table = db.HasTable("bookmarks") ? "bookmarks"
                  : db.HasTable("Bookmarks") ? "Bookmarks" : null;
        if (table == null)
        {
            return new BookmarksSnapshot
            {
                Error = "备份里的书签库没有 bookmarks 表（可能是旧版格式）。",
                Source = backup.Root
            };
        }

        var cols = db.Columns(table);
        string Col(params string[] names)
        {
            var hit = names.FirstOrDefault(cols.Contains);
            return hit == null ? "''" : $"COALESCE(\"{hit}\", '')";
        }

        var idCol = cols.FirstOrDefault(c => c is "id" or "ROWID") ?? "ROWID";
        var parentExpr = cols.Contains("parent") ? "COALESCE(parent, 0)" : "0";

        // 第一遍：id → (标题, url, 父 id)
        var nodes = new Dictionary<long, Node>();
        db.Query($"SELECT \"{idCol}\", {Col("title")}, {Col("url")}, {parentExpr} FROM \"{table}\"", row =>
        {
            long id = row.Int(0);
            nodes[id] = new Node
            {
                Id = id,
                Title = (row.Text(1) ?? "").Trim(),
                Url = (row.Text(2) ?? "").Trim(),
                Parent = row.Int(3)
            };
        });

        string FolderOf(Node node)
        {
            // 往上找最近的、有标题的祖先（书签根节点通常没有标题）
            var guard = 0;
            var current = node;
            while (current.Parent > 0 && nodes.TryGetValue(current.Parent, out var parent) && guard++ < 32)
            {
                if (!string.IsNullOrWhiteSpace(parent.Title)) return FolderLabel(parent.Title);
                current = parent;
            }
            return "";
        }

        var list = nodes.Values
            .Where(n => !string.IsNullOrWhiteSpace(n.Url))
            .Select(n => new BookmarkItem
            {
                Title = n.Title,
                Url = n.Url,
                Folder = FolderOf(n)
            })
            .OrderBy(b => b.Folder, StringComparer.CurrentCulture)
            .ThenBy(b => b.DisplayTitle, StringComparer.CurrentCulture)
            .Take(5000)
            .ToList();

        App.Log($"书签：从备份读到 {list.Count} 条（{backup.Udid}）");
        return new BookmarksSnapshot { Items = list, Source = backup.Root };
    }

    private sealed class Node
    {
        public long Id { get; init; }
        public string Title { get; init; } = "";
        public string Url { get; init; } = "";
        public long Parent { get; init; }
    }

    /// <summary>Safari 内部节点名换成用户能看懂的中文。</summary>
    private static string FolderLabel(string raw) => raw switch
    {
        "BookmarksBar" => "个人收藏",
        "BookmarksMenu" => "书签菜单",
        "com.apple.ReadingList" => "阅读列表",
        "History" => "历史记录",
        _ => raw
    };
}
