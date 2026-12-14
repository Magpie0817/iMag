using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using iMobileDevice;
using iMobileDevice.Afc;
using iMobileDevice.iDevice;

namespace iMag.Services;

/// <summary>设备上一条媒体文件的类型。</summary>
public enum PhotoKind
{
    Image,
    Video,
    /// <summary>
    /// 动态照片：DCIM 里是一对同名的 .HEIC/.JPG + .MOV。
    /// 只是画面上的一张静态图，.MOV 是它的视频分量，不能当成独立视频列出来。
    /// </summary>
    LivePhoto,
    Other
}

/// <summary>设备 DCIM 里的一首歌…不是，一个相册。</summary>
public sealed class PhotoAlbum
{
    /// <summary>聚合相册（所有照片 / 视频）用固定 key，普通目录用 "dir:目录名"。</summary>
    public string Key { get; init; } = "";
    public string Name { get; init; } = "";
    public string Path { get; init; } = "";
    public int Count { get; init; }
    public bool IsAggregate { get; init; }
    public string CountText => Count > 0 ? Count.ToString() : "";

    /// <summary>相册图标（Segoe MDL2）：聚合项 = 图片，目录 = 文件夹。</summary>
    public string Glyph => IsAggregate ? "\uE91B" : "\uE8B7";
}

/// <summary>设备上的一个媒体文件（不落地，全部走 AFC 直读）。</summary>
public sealed class DevicePhoto
{
    public string Path { get; init; } = "";     // AFC 相对路径，如 DCIM/100APPLE/IMG_0001.HEIC
    public string Name { get; init; } = "";

    // 体积 / 时间在列目录时是空的（列目录一次只回名字，几千张逐个问属性太慢），
    // 由 PhotoLibrary.FillDetails 在展示前一次性补齐，所以这两个必须是可写属性。
    public long Size { get; set; }
    public DateTime? Modified { get; set; }
    public PhotoKind Kind { get; init; } = PhotoKind.Image;

    /// <summary>
    /// 动态照片的视频分量（同目录同名的 .MOV）。有值就说明这一项是动态照片，
    /// 那个 .MOV 本身不在列表里出现 —— 预览「播放动态」、导出、删除都要带上它。
    /// </summary>
    public string? LiveVideoPath { get; init; }

    public bool IsLivePhoto => !string.IsNullOrEmpty(LiveVideoPath);

    /// <summary>这一项在设备上对应的全部文件（动态照片是一对，其余是一个）。</summary>
    public IReadOnlyList<string> AllPaths =>
        string.IsNullOrEmpty(LiveVideoPath) ? new[] { Path } : new[] { Path, LiveVideoPath! };

    public string Extension => System.IO.Path.GetExtension(Name).TrimStart('.').ToUpperInvariant();

    public string SizeText => PhotoLibrary.FormatSize(Size);

    public string DateText => Modified?.ToString("yyyy-MM-dd HH:mm") ?? "";

    /// <summary>列表里第二行：视频显示大小 + 日期，动态照片额外标一下。</summary>
    public string SubText => Kind == PhotoKind.Video ? "视频 | " + SizeText : SizeText + " | " + DateText;
}

/// <summary>
/// 照片 / 视频的读取服务。
///
/// 设计要点：**不在本地保存设备照片的副本**。这里只做三件事：
///   ① 用 AFC 列出 DCIM 目录（秒级）；
///   ② 按需读取单个文件（缩略图、预览、导出时才读）；
///   ③ 删除 / 导入直接用 AFC 的文件操作。
/// 界面上看到的「像挂载了设备一样」来自 ② 的按需读取 + 本地缩略图缓存，
/// 而不是把照片先拷贝到电脑上 —— 这样几百 GB 的相册也能立刻打开。
///
/// 所有原生调用都走 NativeGate（libimobiledevice 不是线程安全的）。
/// </summary>
public static class PhotoLibrary
{
    /// <summary>
    /// 一次最多列这么多条。界面本身是分页的（每页 96 项），这个上限只防「把手机当硬盘」
    /// 的极端情况。原来是 3000，现代手机随便就上万张，会表现成「只读到一部分相册」。
    /// </summary>
    public const int MaxItems = 20000;

    private static readonly string[] ImageExt =
        { "heic", "heif", "jpg", "jpeg", "png", "gif", "webp", "dng", "tif", "tiff", "bmp", "avif" };

    private static readonly string[] VideoExt =
        { "mov", "mp4", "m4v", "avi", "mkv", "3gp" };

    /// <summary>字节数 → 「1.2 MB」，设备列表 / 照片格子共用。</summary>
    public static string FormatSize(long bytes)
    {
        if (bytes <= 0) return "—";
        string[] units = { "B", "KB", "MB", "GB" };
        double v = bytes;
        int i = 0;
        while (v >= 1024 && i < units.Length - 1) { v /= 1024; i++; }
        return i == 0 ? ((long)v) + " B" : v.ToString("0.#", CultureInfo.InvariantCulture) + " " + units[i];
    }

    public static bool IsImage(string name) => MatchExt(name, ImageExt);
    public static bool IsVideo(string name) => MatchExt(name, VideoExt);

    private static bool MatchExt(string name, string[] set)
    {
        var ext = System.IO.Path.GetExtension(name).TrimStart('.').ToLowerInvariant();
        return ext.Length > 0 && Array.IndexOf(set, ext) >= 0;
    }

    /// <summary>聚合相册的 key：所有照片 / 视频（视频有独立页签，只列视频）。</summary>
    public const string CameraKey = "camera";
    public const string VideoKey = "video";

    /// <summary>
    /// 取「同名」用的键：去掉扩展名，并抹平 iOS 编辑过的照片多出来的 E。
    /// 动态照片在 DCIM 里是同名一对（<c>IMG_1234.HEIC</c> + <c>IMG_1234.MOV</c>），
    /// 编辑过的会写成 <c>IMG_E1234.HEIC</c>，两者必须能对上。
    /// </summary>
    private static string StemKey(string name)
    {
        var stem = System.IO.Path.GetFileNameWithoutExtension(name);
        if (stem.StartsWith("IMG_E", StringComparison.OrdinalIgnoreCase))
            stem = "IMG_" + stem.Substring(5);
        return stem.ToUpperInvariant();
    }

    /// <summary>
    /// 一个目录里的分类结果。
    ///
    /// 返回的 <c>ImageStems</c> 是图片的同名键，<c>VideoByStem</c> 是**全部**视频
    /// （包括动态照片那半个 .MOV）。两者取交集才是动态照片，差集才是独立视频 ——
    /// 所以这里**不能**提前把同名视频从字典里删掉，否则调用方永远配不上对。
    /// </summary>
    private static (int Images, HashSet<string> ImageStems, Dictionary<string, string> VideoByStem)
        Classify(IReadOnlyList<string> names)
    {
        var images = new HashSet<string>(StringComparer.Ordinal);
        var videos = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var n in names)
        {
            if (IsImage(n)) images.Add(StemKey(n));
            else if (IsVideo(n)) videos[StemKey(n)] = n;   // 同名冲突时留最后一个，够用
        }

        return (names.Count(IsImage), images, videos);
    }

    /// <summary>列出相册：只列照片目录（视频有独立页签，不混在这里）。</summary>
    public static List<PhotoAlbum> ListAlbums(string udid)
    {
        var list = new List<PhotoAlbum>();
        try
        {
            var dirs = WithAfc(udid, (afc, client) =>
            {
                var result = new List<(string Name, int Images)>();

                var entries = ReadDirectory(afc, client, "DCIM");   // DCIM 只有几个子目录，逐条取信息无所谓
                if (entries.Count == 0)
                {
                    // 属性查询整批失败（老固件上 st_ifmt 缺失）：退回按名字列，
                    // 全都当目录试一遍 —— 总比「一个相册都看不到」好。
                    entries = ReadNames(afc, client, "DCIM")
                        .Select(n => new DirEntry { Name = n, IsDir = true })
                        .ToList();
                    if (entries.Count > 0)
                        App.Log($"相册列表：DCIM 属性查询失败，改为按名字列出 {entries.Count} 个条目");
                }

                foreach (var d in entries)
                {
                    if (!d.IsDir) continue;
                    var names = ReadNames(afc, client, Join("DCIM", d.Name));
                    var (images, _, _) = Classify(names);
                    result.Add((d.Name, images));
                }
                return result;
            });

            if (dirs == null) return list;

            int totalImages = dirs.Sum(d => d.Images);

            // 这条要同时进 App.Log：相册读不全时，用户直接发来的 diag.log 里就能看到
            // 「DCIM 下几个目录、每个目录几张」，不用再让用户开开发者模式复现一遍。
            App.Log($"相册列表：DCIM 下 {dirs.Count} 个目录，共 {totalImages} 张照片" +
                    (dirs.Count > 0 ? "（" + string.Join("，", dirs.Select(d => $"{AlbumDisplayName(d.Name)} {d.Images}")) + "）" : ""));
            foreach (var d in dirs)
                DiagTracer.Trace("照片", $"  相册 {d.Name}（{AlbumDisplayName(d.Name)}）：{d.Images} 张");

            list.Add(new PhotoAlbum { Key = CameraKey, Name = "所有照片", Count = totalImages, IsAggregate = true });

            foreach (var d in dirs.OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase))
            {
                if (d.Images == 0) continue;    // 只有视频的目录不在照片页出现
                list.Add(new PhotoAlbum
                {
                    Key = "dir:" + d.Name,
                    Name = AlbumDisplayName(d.Name),
                    Path = Join("DCIM", d.Name),
                    Count = d.Images
                });
            }
        }
        catch (Exception ex)
        {
            App.Log("读取相册列表失败: " + ex.Message);
        }
        return list;
    }

    /// <summary>100APPLE → 「相册 100」，其它目录原样显示。</summary>
    private static string AlbumDisplayName(string dir)
    {
        var m = System.Text.RegularExpressions.Regex.Match(dir, @"^(\d+)APPLE$");
        return m.Success ? "相册 " + m.Groups[1].Value : dir;
    }

    /// <summary>列出某个相册里的文件（按文件名倒序，最新的在前）。</summary>
    public static List<DevicePhoto> ListItems(string udid, string albumKey, out bool truncated)
    {
        truncated = false;
        var result = new List<DevicePhoto>();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var items = WithAfc(udid, (afc, client) =>
            {
                var folders = new List<string>();
                if (albumKey == CameraKey || albumKey == VideoKey)
                {
                    foreach (var e in ReadDirectory(afc, client, "DCIM"))
                        if (e.IsDir) folders.Add(Join("DCIM", e.Name));
                }
                else if (albumKey.StartsWith("dir:", StringComparison.Ordinal))
                {
                    // 相册 key 取自目录名；旧版本可能把结尾斜杠一起存进来了
                    folders.Add(Join("DCIM", CleanName(albumKey.Substring(4))));
                }
                else
                {
                    folders.Add(albumKey);
                }

                var list = new List<DevicePhoto>();
                bool videosOnly = albumKey == VideoKey;

                foreach (var folder in folders)
                {
                    // 目录里可能有上千个文件：只取名字（一次 AFC 往返），
                    // 大小/时间留空，等读缩略图时顺手拿到真实大小再回填。
                    var names = ReadNames(afc, client, folder);
                    var (_, imageStems, videoByStem) = Classify(names);

                    foreach (var name in names)
                    {
                        bool isImage = IsImage(name);
                        bool isVideo = IsVideo(name);
                        if (!isImage && !isVideo) continue;

                        if (isVideo)
                        {
                            // 视频页签才列视频；「照片」视图里视频有自己的页签，不混进来
                            if (!videosOnly) continue;
                            // 同名的视频是动态照片的视频分量，不是独立视频
                            if (imageStems.Contains(StemKey(name))) continue;

                            list.Add(new DevicePhoto
                            {
                                Path = folder + "/" + name,
                                Name = name,
                                Kind = PhotoKind.Video
                            });
                            continue;
                        }

                        if (videosOnly) continue;

                        // 有同名视频 = 动态照片：仍按一张图显示，同时记住它的视频分量
                        videoByStem.TryGetValue(StemKey(name), out var liveVideo);
                        list.Add(new DevicePhoto
                        {
                            Path = folder + "/" + name,
                            Name = name,
                            Kind = liveVideo != null ? PhotoKind.LivePhoto : PhotoKind.Image,
                            LiveVideoPath = liveVideo != null ? folder + "/" + liveVideo : null
                        });
                    }
                }

                list.Sort((a, b) => string.CompareOrdinal(b.Path, a.Path));
                DiagTracer.Trace("照片",
                    $"列目录 {string.Join("、", folders)} → {list.Count} 项，耗时 {sw.ElapsedMilliseconds} ms");
                // 同时进 diag.log：相册「只读到一部分」时，用户发来的日志里就能直接看到
                // 每个目录实际列出多少项，不用再猜是目录没读到还是过滤掉了。
                App.Log($"相册内容：{string.Join("、", folders)} → {list.Count} 项，" +
                        $"耗时 {sw.ElapsedMilliseconds} ms（截断前，上限 {MaxItems}）");
                return list;
            });

            if (items == null) return result;
            if (items.Count > MaxItems)
            {
                truncated = true;
                items = items.GetRange(0, MaxItems);
            }
            return items;
        }
        catch (Exception ex)
        {
            App.Log("读取相册内容失败: " + ex.Message);
            return result;
        }
    }

    // ---------------------------------------------------------------- 体积 / 拍摄时间
    //
    // ListItems 只列名字（一次 AFC 往返，几千张也秒开），所以 Size / Modified 在那里是空的。
    // 真正的时间必须**逐文件**问 afc_get_file_info —— 历史上这条链断过两处：
    //   ① 逐文件属性从来没有被调用过，界面永远是「时间未知」；
    //   ② 即使调了，iOS 8.3 的 st_mtime 是纳秒（19 位），当秒解析会溢出、再被 catch 吞掉。
    // 现在统一由 FillDetails 补：先查内存缓存 → 一次 AFC 会话批量问 → 回填到 DevicePhoto。
    // 展示前补齐（而不是边显示边补）是因为网格按年月分组，时间不全分组就是错的。

    private sealed record FileMeta(long Size, DateTime? Modified);

    private static readonly Dictionary<string, FileMeta> _metaCache = new(StringComparer.Ordinal);
    private static readonly object _metaLock = new();

    /// <summary>最多补这么多文件的属性。再多也只是排在后面的没时间，不影响浏览。</summary>
    public const int MaxDetailScan = 4000;

    /// <summary>st_mtime 取不到时才去读 EXIF；这种兜底最多做这么多次（每次要读文件头）。</summary>
    private const int MaxExifProbe = 200;

    /// <summary>补属性时每处理多少个回调一次进度（几十毫秒一次，够用又不刷屏）。</summary>
    private const int ProgressStep = 25;

    /// <summary>补属性的时间预算：到点就停，后面的照片时间留空（宁缺不卡）。</summary>
    private const int TimeBudgetMs = 12_000;

    /// <summary>属性样本只记一次（每个进程一条），用来核对设备返回的键名与格式。</summary>
    private static bool _loggedMetaDump;

    /// <summary>一次补属性的结果：拿到时间的数量、真正问过设备的数量、是否没补完。</summary>
    public readonly record struct DetailScan(int WithTime, int Scanned, bool Partial);

    /// <summary>
    /// 给一批照片补上体积与拍摄时间（设备上的 st_mtime，缺失时用 EXIF 拍摄时间兜底）。
    ///
    /// 每个文件都要一次 AFC 往返，所以除了条数上限还有**时间预算**：补到 12 秒就收手，
    /// 后面的留空。列表按文件名倒序（最新的在前），先补的正好是用户先看到的那一批；
    /// 不然「所有照片」几千项会让网格卡十几秒才出来。
    /// </summary>
    public static DetailScan FillDetails(string udid, IReadOnlyList<DevicePhoto> photos,
                                         CancellationToken ct, Action<int, int>? progress = null)
    {
        if (photos.Count == 0) return new DetailScan(0, 0, false);

        int limit = Math.Min(photos.Count, MaxDetailScan);
        int hit = 0, withTime = 0, asked = 0, exifUsed = 0;
        bool partial = false;
        var todo = new List<DevicePhoto>();

        // ① 内存缓存命中（同一相册来回切、下拉刷新都不再问设备）
        for (int i = 0; i < limit; i++)
        {
            var p = photos[i];
            if (TryCachedMeta(udid, p.Path, out var meta))
            {
                ApplyMeta(p, meta!);
                hit++;
                if (p.Modified.HasValue) withTime++;
            }
            else todo.Add(p);
        }

        if (todo.Count == 0)
        {
            DiagTracer.Trace("照片", $"补属性：{limit} 项全部命中缓存，{withTime} 项有时间");
            return new DetailScan(withTime, limit, false);
        }

        var budget = System.Diagnostics.Stopwatch.StartNew();
        var fetched = new Dictionary<string, FileMeta>(StringComparer.Ordinal);
        try
        {
            WithAfc(udid, (afc, client) =>
            {
                // 第一次补属性时把「设备实际返回了哪些键」记一条：文件时间取不到时，
                // 看这条就知道是键名不一样、还是值格式不认识，不用再让用户复现一遍。
                if (!_loggedMetaDump)
                {
                    _loggedMetaDump = true;
                    try
                    {
                        if (afc.afc_get_file_info(client, todo[0].Path, out ReadOnlyCollection<string> dump)
                            == AfcError.Success)
                            DiagTracer.Trace("照片",
                                $"属性样本 {todo[0].Name}：" + string.Join(" | ", dump.Take(24)));
                    }
                    catch { }
                }

                foreach (var p in todo)
                {
                    if (ct.IsCancellationRequested) { partial = true; break; }

                    // 至少补 40 条再开始看预算：慢速 Wi-Fi 上也要保证第一页有时间
                    if (asked >= 40 && budget.ElapsedMilliseconds > TimeBudgetMs) { partial = true; break; }

                    var meta = ReadFileMeta(afc, client, p.Path);

                    // st_mtime 拿不到：读文件头看 EXIF 的拍摄时间（仅图片，且有次数上限）
                    if ((meta == null || meta.Modified == null) && exifUsed < MaxExifProbe && IsImage(p.Name))
                    {
                        exifUsed++;
                        var exif = TryReadExifDate(afc, client, p.Path);
                        if (exif.HasValue) meta = new FileMeta(meta?.Size ?? 0, exif);
                    }

                    if (meta != null)
                    {
                        fetched[p.Path] = meta;
                        RememberMeta(udid, p.Path, meta);
                    }

                    asked++;
                    if (asked % ProgressStep == 0) progress?.Invoke(hit + asked, limit);
                }
                progress?.Invoke(hit + asked, limit);
                return 0;
            });
        }
        catch (Exception ex)
        {
            App.Log("补全照片信息失败: " + ex.Message);
        }

        foreach (var p in todo)
            if (fetched.TryGetValue(p.Path, out var meta))
            {
                ApplyMeta(p, meta);
                if (p.Modified.HasValue) withTime++;
            }

        if (asked < todo.Count) partial = true;

        string summary = $"补属性：{limit} 项（缓存 {hit}，问设备 {asked}，EXIF 兜底 {exifUsed}），" +
                         $"{withTime} 项有时间，{budget.ElapsedMilliseconds} ms" + (partial ? "，未补完" : "");
        App.Log("照片" + summary);
        DiagTracer.Trace("照片", summary);
        return new DetailScan(withTime, hit + asked, partial);
    }

    private static DateTime? TryReadExifDate(IAfcApi afc, AfcClientHandle client, string path)
    {
        try
        {
            var head = ReadHead(afc, client, path, 192 * 1024);
            return head == null ? null : ExifDate.Read(head);
        }
        catch { return null; }
    }

    private static FileMeta? ReadFileMeta(IAfcApi afc, AfcClientHandle client, string path)
    {
        try
        {
            if (afc.afc_get_file_info(client, path, out ReadOnlyCollection<string> info) != AfcError.Success)
                return null;

            long size = 0;
            DateTime? mtime = null, birth = null;
            for (int i = 0; i + 1 < info.Count; i += 2)
            {
                switch (info[i])
                {
                    case "st_size": long.TryParse(info[i + 1], out size); break;
                    case "st_mtime": mtime = ParseAfcTime(info[i + 1]); break;
                    case "st_birthtime": birth = ParseAfcTime(info[i + 1]); break;
                }
            }
            return new FileMeta(size, mtime ?? birth);
        }
        catch { return null; }
    }

    private static void ApplyMeta(DevicePhoto photo, FileMeta meta)
    {
        if (photo.Size <= 0 && meta.Size > 0) photo.Size = meta.Size;
        photo.Modified ??= meta.Modified;
    }

    private static bool TryCachedMeta(string udid, string path, out FileMeta? meta)
    {
        lock (_metaLock) return _metaCache.TryGetValue(udid + "|" + path, out meta);
    }

    private static void RememberMeta(string udid, string path, FileMeta meta)
    {
        lock (_metaLock) _metaCache[udid + "|" + path] = meta;
    }

    /// <summary>只读文件头（不落盘、不做体积上限拒绝）：EXIF 只在开头，读完立刻关句柄。</summary>
    private static byte[]? ReadHead(IAfcApi afc, AfcClientHandle client, string path, int maxBytes)
    {
        ulong handle = 0;
        if (afc.afc_file_open(client, path, AfcFileMode.FopenRdonly, ref handle) != AfcError.Success)
            return null;
        try
        {
            var buf = new byte[ReadChunk];
            using var ms = new MemoryStream();
            while (ms.Length < maxBytes)
            {
                uint read = 0;
                if (afc.afc_file_read(client, handle, buf, (uint)buf.Length, ref read) != AfcError.Success) break;
                if (read == 0) break;
                ms.Write(buf, 0, (int)read);
                if (read < buf.Length) break;       // 短读 = 到末尾
            }
            return ms.Length == 0 ? null : ms.ToArray();
        }
        catch { return null; }
        finally { try { afc.afc_file_close(client, handle); } catch { } }
    }

    /// <summary>
    /// 批量读文件（缩略图流水线用）。一次 AFC 会话读多个文件，
    /// 避免为每张缩略图都重新建立一次设备连接。
    /// </summary>
    public static Dictionary<string, byte[]> ReadBatch(string udid, IReadOnlyList<string> paths, int maxBytesPerFile)
    {
        var map = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        if (paths.Count == 0) return map;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        DiagTracer.Trace("照片",
            $"批量读取开始：{paths.Count} 个文件（单文件上限 {FormatSize(maxBytesPerFile)}）| 首个 {paths[0]}");
        try
        {
            WithAfc(udid, (afc, client) =>
            {
                foreach (var p in paths)
                {
                    var bytes = ReadFile(afc, client, p, maxBytesPerFile);
                    if (bytes != null) map[p] = bytes;
                }
                return 0;
            });
        }
        catch (Exception ex)
        {
            App.Log("批量读取设备文件失败: " + ex.Message);
        }

        // 一批全军覆没时写一条汇总：否则界面上就是「一排占位图」，日志里什么都没有
        if (map.Count == 0 && paths.Count > 0 && _readProblemCount > 0)
        {
            string summary = $"批量读取：{paths.Count} 个文件全部失败（累计失败 {_readProblemCount}）| " +
                             $"首个 {paths[0]} | {sw.ElapsedMilliseconds} ms";
            App.Log(summary);
            DiagTracer.Trace("照片", summary);

            // 整批都失败通常不是文件的问题，而是这条 AFC 会话本身不可用
            // （典型：会话是在设备锁屏时建立的，之后所有 file 操作都会被拒）。
            // 换个新会话再试一轮，只做一次，避免设备真不在时空转。
            if (!_retriedSession)
            {
                _retriedSession = true;
                App.Log("批量读取：重开 AFC 会话再试一次");
                try
                {
                    WithAfc(udid, (afc, client) =>
                    {
                        foreach (var p in paths)
                        {
                            var bytes = ReadFile(afc, client, p, maxBytesPerFile);
                            if (bytes != null) map[p] = bytes;
                        }
                        return 0;
                    });
                    App.Log($"批量读取：重试后成功 {map.Count}/{paths.Count}");
                }
                catch (Exception ex) { App.Log("批量读取重试失败: " + ex.Message); }
            }
        }
        else if (map.Count > 0 && !_loggedFirstSuccess)
        {
            // 正向信号：确认链路确实通了，避免「没日志」被误读成「没读」
            _loggedFirstSuccess = true;
            var first = map.First();
            App.Log($"批量读取：成功 {map.Count}/{paths.Count} | 首个 {first.Key} {first.Value.Length} 字节");
        }

        if (map.Count > 0)
        {
            long total = map.Sum(kv => (long)kv.Value.Length);
            DiagTracer.Trace("照片",
                $"批量读取结束：成功 {map.Count}/{paths.Count}，共 {FormatSize(total)}，{sw.ElapsedMilliseconds} ms");
        }

        return map;
    }

    /// <summary>读一个文件（预览 / 导出用）。超过 maxBytes 时返回 null。</summary>
    public static byte[]? ReadFile(string udid, string path, int maxBytes)
    {
        try
        {
            return WithAfc(udid, (afc, client) => ReadFile(afc, client, path, maxBytes));
        }
        catch (Exception ex)
        {
            App.Log("读取设备文件失败: " + ex.Message);
            return null;
        }
    }
    /// <summary>
    /// 把设备上的文件流式写到本机（视频预览 / 拖出用）。
    /// 视频动辄几十上百 MB，绝不能像图片那样整个读进 byte[]，所以这里是边读边写盘。
    /// </summary>
    public static bool DownloadToFile(string udid, string path, string localPath,
                                      Action<long, long>? onProgress = null)
    {
        if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(localPath)) return false;
        try
        {
            var ok = WithAfc<bool?>(udid, (afc, client) => DownloadCore(afc, client, path, localPath, onProgress));
            return ok == true;
        }
        catch (Exception ex)
        {
            App.Log("下载设备文件失败: " + ex.Message);
            return false;
        }
    }

    private static bool DownloadCore(IAfcApi afc, AfcClientHandle client, string path,
                                     string localPath, Action<long, long>? onProgress)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        // 视频这类文件通常只能读；少数固件上 rdonly 会被拒，退回 rw 再试一次
        foreach (var mode in new[] { AfcFileMode.FopenRdonly, AfcFileMode.FopenRw })
        {
            ulong handle = 0;
            if (afc.afc_file_open(client, path, mode, ref handle) != AfcError.Success)
            {
                LogReadProblem(path, mode == AfcFileMode.FopenRdonly ? "afc_file_open(rdonly)" : "afc_file_open(rw)",
                               AfcError.ObjectNotFound, -1);
                continue;
            }

            try
            {
                long total = SizeHint(afc, client, path);
                using var fs = new FileStream(localPath, FileMode.Create, FileAccess.Write,
                                              FileShare.None, ReadChunk, FileOptions.SequentialScan);
                var buf = new byte[ReadChunk];
                long done = 0;

                while (true)
                {
                    uint read = 0;
                    var err = afc.afc_file_read(client, handle, buf, (uint)buf.Length, ref read);
                    if (err != AfcError.Success) break;   // 读完时部分实现返回 EndOfData
                    if (read == 0) break;
                    fs.Write(buf, 0, (int)read);
                    done += read;
                    onProgress?.Invoke(done, total);
                }

                if (done > 0)
                {
                    DiagTracer.Trace("照片",
                        $"下载 {path} → {System.IO.Path.GetFileName(localPath)}：{done:N0} 字节（{FormatSize(done)}）| " +
                        $"st_size={(total >= 0 ? total.ToString("N0") : "未知")} | {sw.ElapsedMilliseconds} ms");
                    return true;
                }
                LogReadProblem(path, "下载读到 0 字节", AfcError.Success, total);
                return false;
            }
            catch (Exception ex)
            {
                App.Log($"下载设备文件异常 {System.IO.Path.GetFileName(path)}: {ex.Message}");
                return false;
            }
            finally { try { afc.afc_file_close(client, handle); } catch { } }
        }

        return false;
    }

    /// <summary>
    /// 删除设备上的文件；返回失败原因（成功时为空）。
    ///
    /// 走整机文件层而不是直接 afc_remove_path：删除先是**移进设备回收站**
    /// （<c>/var/mobile/Media/iMag/Trash/时间戳/</c>），误删还能从那儿拿回来，
    /// 应用崩了也能用 SSH ramdisk 挂出来救。
    /// </summary>
    public static string DeleteFiles(string udid, IReadOnlyList<string> paths)
    {
        if (paths.Count == 0) return "";

        var absolute = new List<string>(paths.Count);
        foreach (var p in paths)
            absolute.Add(p.StartsWith("/", StringComparison.Ordinal) ? p : DeviceMediaPath(p));

        var result = DeviceFileSystem.Delete(udid, absolute, out string trash);

        DiagTracer.Trace("照片", result.Ok
            ? $"删除 {paths.Count} 个文件 → 回收站 {trash}"
            : $"删除 {paths.Count} 个文件失败：{result.Error}");

        return result.Ok ? "" : result.Error;
    }

    /// <summary>媒体域的相对路径（DCIM/100APPLE/…）补成设备绝对路径。</summary>
    private static string DeviceMediaPath(string relative)
        => DeviceFileSystem.MediaRoot + "/" + relative.TrimStart('/');

    /// <summary>上传一个本地文件到设备的相机胶卷目录（本机照片导入设备）。</summary>
    public static string Upload(string udid, string localPath) => Upload(udid, localPath, null);

    /// <summary>
    /// 上传到指定相册目录：<paramref name="albumKey"/> 为 <c>dir:100APPLE</c> 时放进那个目录，
    /// 其余情况（相机胶卷 / 视频 / 未指定）落到最后一个 APPLE 目录。
    /// 返回设备上的路径；失败抛异常（消息可直接展示）。
    /// </summary>
    public static string Upload(string udid, string localPath, string? albumKey)
    {
        if (!File.Exists(localPath)) throw new IOException("文件不存在: " + System.IO.Path.GetFileName(localPath));
        var name = System.IO.Path.GetFileName(localPath);

        return WithAfc(udid, (afc, client) =>
        {
            string folder;
            if (albumKey != null && albumKey.StartsWith("dir:", StringComparison.Ordinal))
            {
                // 拖到哪个相册就进哪个目录
                folder = "DCIM/" + albumKey.Substring(4);
            }
            else
            {
                // 优先放进最后一个 100APPLE 之类的目录；没有就建一个 DCIM/100APPLE。
                var dcim = ReadDirectory(afc, client, "DCIM");
                var appleDirs = dcim
                    .Where(d => d.IsDir &&
                                System.Text.RegularExpressions.Regex.IsMatch(d.Name, @"^\d+APPLE$"))
                    .Select(d => d.Name)
                    .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                if (appleDirs.Count > 0)
                {
                    folder = "DCIM/" + appleDirs[^1];
                }
                else
                {
                    folder = "DCIM/100APPLE";
                    // 已存在时返回错误，属正常情况
                    try { afc.afc_make_directory(client, "DCIM"); } catch { }
                    try { afc.afc_make_directory(client, folder); } catch { }
                }
            }

            string target = folder + "/" + name;
            if (afc.afc_get_file_info(client, target, out _) == AfcError.Success)
                target = folder + "/" + System.IO.Path.GetFileNameWithoutExtension(name)
                         + "_" + DateTime.Now.ToString("HHmmss") + System.IO.Path.GetExtension(name);

            ulong handle = 0;
            if (afc.afc_file_open(client, target, AfcFileMode.FopenWronly, ref handle) != AfcError.Success)
                throw new IOException("无法在设备上创建文件（可能空间不足）");
            try
            {
                var bytes = File.ReadAllBytes(localPath);
                int offset = 0;
                while (offset < bytes.Length)
                {
                    uint toWrite = (uint)Math.Min(1 << 16, bytes.Length - offset);
                    var chunk = new byte[toWrite];
                    Array.Copy(bytes, offset, chunk, 0, (int)toWrite);
                    uint written = 0;
                    if (afc.afc_file_write(client, handle, chunk, toWrite, ref written) != AfcError.Success || written == 0)
                        throw new IOException("写入设备失败（可能空间不足）");
                    offset += (int)written;
                }
            }
            finally { try { afc.afc_file_close(client, handle); } catch { } }

            DiagTracer.Trace("照片",
                $"上传 {name} → {target}：{new FileInfo(localPath).Length:N0} 字节（{FormatSize(new FileInfo(localPath).Length)}）");
            return target;
        }) ?? throw new IOException("设备未响应");
    }

    // ---------------------------------------------------------------- 内部

    private sealed class DirEntry
    {
        public string Name { get; init; } = "";
        public bool IsDir { get; init; }
        public long Size { get; init; }
        public DateTime? Modified { get; init; }
    }

    /// <summary>
    /// 只列名字（一次 AFC 调用）。DCIM 里动辄几千个文件，
    /// 逐个 file_info 会慢到无法接受 —— 只需要名字的场景一律走这里。
    /// </summary>
    private static List<string> ReadNames(IAfcApi afc, AfcClientHandle client, string path)
    {
        var result = new List<string>();
        if (afc.afc_read_directory(client, path, out ReadOnlyCollection<string> names) != AfcError.Success)
            return result;

        foreach (var raw in names)
        {
            var name = CleanName(raw);
            if (name.Length == 0 || name == "." || name == "..") continue;
            result.Add(name);
        }
        return result;
    }

    /// <summary>
    /// 规范化 AFC 返回的目录项。
    ///
    /// 两个真实存在的形态：
    ///   · 部分固件（iOS 8 起）给目录项带结尾斜杠："100APPLE/"；
    ///   · 个别固件直接回全路径：".../DCIM/100APPLE/IMG_0001.JPG"。
    /// 不处理就会出现「路径拼成 DCIM//100APPLE//」和「名字永远匹配不上扩展名」，
    /// 表现出来就是「只读到部分相册 / 一个目录只认出几张照片」。
    /// </summary>
    private static string CleanName(string? raw)
    {
        if (string.IsNullOrEmpty(raw)) return "";
        var name = raw!.Trim();
        if (name.Length == 0) return "";
        int slash = name.LastIndexOfAny(new[] { '/', '\\' });
        if (slash >= 0) name = name.Substring(slash + 1);
        return name;
    }

    /// <summary>拼路径：自动处理结尾斜杠，绝不产生 "//"。</summary>
    private static string Join(string path, string name)
        => string.IsNullOrEmpty(path) ? name : path.TrimEnd('/', '\\') + "/" + name;

    /// <summary>
    /// 列目录并对每个条目取一次 file_info。
    /// 必须逐条问 `st_ifmt`：libimobiledevice 的目录列表里目录/文件混在一起，
    /// 光看名字无法可靠区分（扩展名判定也会把「无扩展名目录」当成文件）。
    /// </summary>
    private static List<DirEntry> ReadDirectory(IAfcApi afc, AfcClientHandle client, string path)
    {
        var result = new List<DirEntry>();
        if (afc.afc_read_directory(client, path, out ReadOnlyCollection<string> names) != AfcError.Success)
            return result;

        foreach (var raw in names)
        {
            if (string.IsNullOrEmpty(raw)) continue;

            // 结尾斜杠是「这是目录」的唯一线索：取不到 file_info 时靠它兜底，
            // 否则 iOS 8 上一个属性查询失败的相册目录会被整条丢掉（= 只看到部分相册）。
            bool slashDir = raw.EndsWith("/") || raw.EndsWith("\\");
            var name = CleanName(raw);
            if (name.Length == 0 || name == "." || name == "..") continue;

            var full = Join(path, name);
            if (afc.afc_get_file_info(client, full, out ReadOnlyCollection<string> info) != AfcError.Success)
            {
                if (slashDir) result.Add(new DirEntry { Name = name, IsDir = true });
                continue;
            }

            string ifmt = "";
            long size = 0;
            DateTime? modified = null;
            for (int i = 0; i + 1 < info.Count; i += 2)
            {
                switch (info[i])
                {
                    case "st_ifmt":
                        ifmt = info[i + 1];
                        break;
                    case "st_size":
                        long.TryParse(info[i + 1], out size);
                        break;
                    case "st_mtime":
                        modified = ParseAfcTime(info[i + 1]);
                        break;
                    // 兜底：少数固件上 st_mtime 缺失或为 0，但 st_birthtime（创建时间）是好的
                    case "st_birthtime" when modified == null:
                        modified = ParseAfcTime(info[i + 1]);
                        break;
                }
            }
            if (ifmt.Length == 0)
            {
                // 属性里没有 st_ifmt 时不要直接丢弃：结尾带斜杠就按目录处理。
                if (slashDir) result.Add(new DirEntry { Name = name, IsDir = true });
                continue;
            }

            result.Add(new DirEntry
            {
                Name = name,
                IsDir = ifmt.Contains("DIR", StringComparison.OrdinalIgnoreCase),
                Size = size,
                Modified = modified
            });
        }
        return result;
    }

    /// <summary>
    /// AFC 的时间字段：整数（秒 / 毫秒 / 微秒 / **纳秒**）或 ISO 字符串。
    ///
    /// ★ iOS 8.3 真机实测返回的是**纳秒**：<c>st_mtime = 1793792995000000000</c>（19 位）。
    ///   旧代码一律当秒去 <c>FromUnixTimeSeconds</c>，直接超出 DateTime 范围抛异常，
    ///   又被 <c>catch =&gt; null</c> 吞掉 —— 界面上就是所有照片「时间未知」。
    ///   这里按量级判断单位，不要假设。
    /// </summary>
    private static DateTime? ParseAfcTime(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        if (long.TryParse(raw, out var v) && v > 0)
        {
            // 1700000000 秒 = 2023 年；据此区分四种量级
            long seconds =
                v >= 100_000_000_000_000_000L ? v / 1_000_000_000L :   // 纳秒（19 位）
                v >= 100_000_000_000_000L     ? v / 1_000_000L       :   // 微秒（16 位）
                v >= 100_000_000_000L         ? v / 1_000L           :   // 毫秒（13 位）
                                                v;                        // 秒（10 位）
            try { return DateTimeOffset.FromUnixTimeSeconds(seconds).LocalDateTime; }
            catch { return null; }
        }
        // 少数固件回的是带小数的秒（"1793792995.123"）：同样按量级折算
        if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && d > 0)
        {
            double sec =
                d >= 1e17 ? d / 1e9 :
                d >= 1e14 ? d / 1e6 :
                d >= 1e11 ? d / 1e3 : d;
            try { return DateTimeOffset.FromUnixTimeSeconds((long)sec).LocalDateTime; }
            catch { return null; }
        }
        if (DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out var dto))
            return dto.LocalDateTime;
        return null;
    }

    // ---------------------------------------------------------------- 读文件
    //
    // 这一段的每个失败分支都必须留下痕迹：以前用 `catch { return null; }` 静默兜底，
    // 结果界面上只是「一排占位图标 + 体积显示 —」，日志里一条记录都没有，根本查不出
    // 是打不开、读到 0 字节、还是被体积上限挡了。现在统一走 LogReadProblem()。
    //
    // 另外**不再依赖 st_size**：afc_get_file_info 在新版设备/新库上不保证带 st_size，
    // 拿不到时旧代码直接 return null，等于所有图都读不出来。改成按 64 KB 分块读到 EOF，
    // st_size 只当「预分配 + 提前拒绝超大文件」的提示。

    private const int ReadChunk = 64 * 1024;
    private static readonly HashSet<string> _loggedPaths = new(StringComparer.Ordinal);
    private static int _readProblemCount;
    private static bool _retriedSession;        // 「换新会话重试」只做一次
    private static bool _loggedFirstSuccess;    // 「成功」只记一次，确认链路通了
    private static string _recipeMode = "";     // "rdonly" / "rw"：打通一次后固定下来
    private static string _recipePrefix = "";   // "" 或 "./"：同上

    private static void LogReadProblem(string path, string stage, AfcError err, long size)
    {
        _readProblemCount++;
        bool first = _loggedPaths.Add(path);
        // 前 8 条逐条写（够判断根因），之后只留计数，避免几千张图把日志刷爆
        if (!first || _loggedPaths.Count > 8) return;
        string line = $"读取失败 [{stage}] {path} | AfcError={err}({(int)err}) | st_size={size}";
        App.Log("照片" + line);
        // 同一行也进开发者「原始诊断输出」：用户看得到卡在哪一步，不用翻 diag.log
        DiagTracer.Trace("照片", line);
    }

    /// <summary>文件头 4 字节，用来看清到底读回来的是不是图片（PNG=89-50-4E-47 / JPG=FF-D8-FF-xx）。</summary>
    private static string HexHead(byte[] data, int count = 4)
        => data.Length == 0 ? "空" : BitConverter.ToString(data, 0, Math.Min(count, data.Length));

    /// <summary>st_size 只是提示：拿不到返回 -1，不代表文件不存在。</summary>
    private static long SizeHint(IAfcApi afc, AfcClientHandle client, string path)
    {
        try
        {
            if (afc.afc_get_file_info(client, path, out ReadOnlyCollection<string> info) != AfcError.Success)
                return -1;
            for (int i = 0; i + 1 < info.Count; i += 2)
                if (info[i] == "st_size" && long.TryParse(info[i + 1], out var s)) return s;
        }
        catch { }
        return -1;
    }

    /// <summary>
    /// 打开并读完一个文件。返回 null 表示这次没读到（原因已写日志）。
    ///
    /// 两条保险（都是「看起来能开却读不出」的常见原因）：
    ///   ① 打开模式 rdonly 被设备拒绝时改用 rw —— 个别固件只认写模式句柄；
    ///   ② 相对路径失败时加 "./" 前缀再试一次。
    /// 哪一对组合成功一次就记下来，后面所有文件直接用，不再逐个试错。
    /// </summary>
    private static byte[]? ReadFile(IAfcApi afc, AfcClientHandle client, string path, int maxBytes)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var attempts = _recipeMode.Length > 0
            ? new[] { (_recipeMode, _recipePrefix) }
            : new[] { ("rdonly", ""), ("rw", ""), ("rdonly", "./"), ("rw", "./") };

        foreach (var (mode, prefix) in attempts)
        {
            string candidate = prefix + path;

            ulong handle = 0;
            var openErr = mode == "rw"
                ? afc.afc_file_open(client, candidate, AfcFileMode.FopenRw, ref handle)
                : afc.afc_file_open(client, candidate, AfcFileMode.FopenRdonly, ref handle);

            if (openErr != AfcError.Success)
            {
                LogReadProblem(path, "afc_file_open(" + mode + (prefix.Length > 0 ? ",./" : "") + ")", openErr, -1);
                continue;
            }

            try
            {
                long hint = SizeHint(afc, client, candidate);
                if (maxBytes > 0 && hint > maxBytes)
                {
                    LogReadProblem(path, "体积超出上限", AfcError.Success, hint);
                    return null;
                }

                var buf = new byte[ReadChunk];
                using var ms = new MemoryStream(hint > 0 && hint < 8 * 1024 * 1024 ? (int)hint : 0);
                while (true)
                {
                    uint read = 0;
                    var err = afc.afc_file_read(client, handle, buf, (uint)buf.Length, ref read);
                    if (err != AfcError.Success)
                    {
                        // 读到末尾时部分实现返回 EndOfData，不算错误
                        if (ms.Length == 0) LogReadProblem(path, "afc_file_read", err, hint);
                        break;
                    }
                    if (read == 0) break;
                    ms.Write(buf, 0, (int)read);
                    if (maxBytes > 0 && ms.Length > maxBytes)
                    {
                        LogReadProblem(path, "超过读取上限", AfcError.Success, ms.Length);
                        return null;
                    }
                }

                if (ms.Length == 0)
                {
                    LogReadProblem(path, "读到 0 字节", AfcError.Success, hint);
                    return null;
                }

                // 通了：把这次成功的「模式 + 路径写法」固化下来，后面的文件不再试错
                if (_recipeMode.Length == 0 && attempts.Length > 1)
                {
                    _recipeMode = mode;
                    _recipePrefix = prefix;
                    App.Log($"照片读取：打通方式 = {mode} + {(prefix.Length > 0 ? "\"./\" 前缀" : "原路径")}");
                }

                var data = ms.ToArray();
                // 每个文件的读取明细（体积 / 文件头 / 用时 / st_size）都进开发者诊断页：
                // 「图片显示不出来」时，看一眼就知道是没读到字节、还是读到了但解不了码。
                DiagTracer.Trace("照片",
                    $"读取 {path} → {data.Length:N0} 字节（{FormatSize(data.Length)}）| " +
                    $"头 {HexHead(data)} | 模式 {mode}{(prefix.Length > 0 ? " + ./" : "")} | " +
                    $"st_size={(hint >= 0 ? hint.ToString("N0") : "未知")} | {sw.ElapsedMilliseconds} ms");
                return data;
            }
            catch (Exception ex)
            {
                LogReadProblem(path, ex.GetType().Name + ": " + ex.Message, AfcError.Success, -1);
                return null;
            }
            finally { try { afc.afc_file_close(client, handle); } catch { } }
        }

        return null;
    }

    /// <summary>打开一次 AFC 会话执行一段工作；设备不在 / 未信任时返回 default。</summary>
    private static T? WithAfc<T>(string udid, Func<IAfcApi, AfcClientHandle, T> work)
    {
        NativeGate.EnsureLoaded();
        lock (NativeGate.Gate)
        {
            var device = DeviceEnumerator.Open(udid);
            try
            {
                var afc = LibiMobileDevice.Instance.Afc;
                var sw = System.Diagnostics.Stopwatch.StartNew();
                afc.afc_client_start_service(device, out AfcClientHandle client, "iMag").ThrowOnError();
                DiagTracer.Trace("照片", $"AFC 会话已建立（com.apple.afc，根 = Media，{sw.ElapsedMilliseconds} ms）");
                try { return work(afc, client); }
                catch (Exception ex) { App.Log("AFC 操作失败: " + ex.Message); return default; }
                finally
                {
                    DiagTracer.Trace("照片", $"AFC 会话结束（本次共 {sw.ElapsedMilliseconds} ms）");
                    try { client.Dispose(); } catch { }
                }
            }
            finally { try { device.Dispose(); } catch { } }
        }
    }
}
