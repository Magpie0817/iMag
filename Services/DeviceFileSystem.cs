using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text;
using iMobileDevice;
using iMobileDevice.Afc;
using iMobileDevice.iDevice;
using iMobileDevice.Lockdown;

namespace iMag.Services;

/// <summary>设备文件系统里的一项（文件或目录）。</summary>
public sealed class DeviceFileEntry
{
    public string Name { get; init; } = "";

    /// <summary>设备上的完整路径（一律用 / 分隔）。</summary>
    public string Path { get; set; } = "";

    public bool IsDir { get; init; }
    public long Size { get; init; }
    public DateTime? Modified { get; init; }

    /// <summary>列表里显示的字形：文件夹 / 文档。</summary>
    public string Glyph => IsDir ? "\uE8B7" : "\uE8A5";

    public string SizeText => IsDir ? "" : FormatSize(Size);

    public string TimeText => Modified?.ToString("yyyy-MM-dd HH:mm") ?? "";

    public static string FormatSize(long bytes)
    {
        if (bytes <= 0) return "";
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double value = bytes;
        int unit = 0;
        while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
        return unit == 0 ? $"{value:0} {units[unit]}" : $"{value:0.#} {units[unit]}";
    }
}

/// <summary>列目录的结果。</summary>
public sealed class FsListResult
{
    public bool Ok { get; init; }
    public string Error { get; init; } = "";
    public bool Root { get; init; }
    public bool Truncated { get; init; }
    public List<DeviceFileEntry> Entries { get; init; } = new();
}

/// <summary>一次写操作（上传 / 删除 / 改名 / 新建目录）的结果。</summary>
public sealed class FsOpResult
{
    public bool Ok { get; init; }
    public string Error { get; init; } = "";
    public string RemotePath { get; init; } = "";

    public static FsOpResult Success(string remotePath = "") => new() { Ok = true, RemotePath = remotePath };
    public static FsOpResult Fail(string error) => new() { Error = error };
}

/// <summary>从设备回收站复原一批（或全部）项目的结果。</summary>
public sealed class FsRestoreResult
{
    public bool Ok { get; init; }
    public string Error { get; init; } = "";

    /// <summary>搬回原位置的项目数。</summary>
    public int Restored { get; init; }

    /// <summary>未能搬回的项目数。</summary>
    public int Failed { get; init; }

    /// <summary>处理过的批次目录数。</summary>
    public int Batches { get; init; }

    public static FsRestoreResult Success(int restored, int failed, int batches)
        => new() { Ok = true, Restored = restored, Failed = failed, Batches = batches };

    public static FsRestoreResult Fail(string error) => new() { Error = error };
}

/// <summary>
/// 越狱设备的整机文件访问（AFC）。
///
/// 越狱后 <c>com.apple.afc</c> 常常被提到根目录，没提权的设备由 afc2add 提供
/// <c>com.apple.afc2</c>；两条都试，能读到 <c>/private/var</c> 才算拿到根域。
/// 只拿到媒体域（未越狱 / 越狱但两个服务都被 chroot）时，只能操作
/// <c>/var/mobile/Media</c> 下的内容 —— 上传 deb 走的就是这条兜底路径。
///
/// 读操作一律不限制：任何分区的文件都要能看、能复制出来。
/// 写操作由界面做二次确认，本层只兜住两件事：
///   ① 关键数据区 / 系统分区的删除必须由调用方显式声明「用户已经逐字确认过」；
///   ② 根目录本身（/、/private、/private/var、/private/var/jb）永远不删。
/// 删除一律先进回收站（<see cref="TrashRoot"/>），回收站里再删才是永久删除。
/// </summary>
public static class DeviceFileSystem
{
    private const int ReadChunk = 1 << 16;

    /// <summary>单个目录最多列这么多项：AFC 逐条取属性，几千项以后界面也没法用。</summary>
    public const int MaxEntries = 4000;

    /// <summary>媒体域根目录（未拿到根域时唯一可写的地方）。</summary>
    public const string MediaRoot = "/var/mobile/Media";

    /// <summary>
    /// 回收站根目录。放在媒体区有两个原因：
    /// ① 没拿到根域的设备也能用（媒体区是唯一必定可写的地方）；
    /// ② 应用崩了、设备白苹果了，插 SSH ramdisk 也能把 /var/mobile/Media 直接挂出来捞回去。
    /// </summary>
    public const string TrashRoot = "/var/mobile/Media/iMag/Trash";

    /// <summary>给人看的回收记录（逐行「原路径 → 回收站路径」）。</summary>
    private const string TrashManifestName = "_回收记录.txt";

    /// <summary>给程序读的回收记录（制表符分隔，复原时按它搬回原位置）。</summary>
    private const string TrashManifestTsvName = "_回收记录.tsv";

    private sealed class Session : IDisposable
    {
        public IAfcApi Afc { get; init; } = null!;
        public AfcClientHandle Client { get; init; } = null!;
        public bool Root { get; init; }
        public LockdownClientHandle? Lockdown { get; set; }
        public LockdownServiceDescriptorHandle? Service { get; set; }

        public void Dispose()
        {
            try { Service?.Dispose(); } catch { }
            try { Lockdown?.Dispose(); } catch { }
            try { Client.Dispose(); } catch { }
        }
    }

    // ---------------------------------------------------------------- 对外：读

    /// <summary>列目录。requireRoot=false 时允许退化到媒体域（路径须在 /var/mobile/Media 下）。</summary>
    public static FsListResult List(string udid, string path, bool requireRoot = true)
    {
        string detail = "";
        var result = WithSession(udid, requireRoot, session =>
        {
            string? mapped = MapPath(path, session.Root);
            if (mapped == null) return new FsListResult { Error = "当前只能访问媒体目录（/var/mobile/Media）", Root = session.Root };

            var entries = ListCore(session.Afc, session.Client, mapped, out bool truncated, out string error);
            if (entries == null)
                return new FsListResult { Error = error, Root = session.Root };

            // 路径对外一律用设备上的绝对路径（媒体域要补回前缀）
            foreach (var e in entries)
                e.Path = UnmapPath(e.Path, session.Root);

            entries.Sort((a, b) =>
            {
                if (a.IsDir != b.IsDir) return a.IsDir ? -1 : 1;
                return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
            });

            return new FsListResult { Ok = true, Entries = entries, Truncated = truncated, Root = session.Root };
        }, out detail);

        return result ?? new FsListResult { Error = detail.Length > 0 ? detail : "无法访问设备文件系统" };
    }

    private static List<DeviceFileEntry>? ListCore(IAfcApi afc, AfcClientHandle client, string path,
        out bool truncated, out string error)
    {
        truncated = false;
        error = "";

        if (afc.afc_read_directory(client, path, out ReadOnlyCollection<string> names) != AfcError.Success)
        {
            error = "无法读取目录：" + path;
            return null;
        }

        var list = new List<DeviceFileEntry>();
        foreach (var raw in names)
        {
            if (string.IsNullOrEmpty(raw)) continue;
            if (raw == "." || raw == "..") continue;

            bool slashDir = raw.EndsWith("/", StringComparison.Ordinal) || raw.EndsWith("\\", StringComparison.Ordinal);
            string name = raw.TrimEnd('/', '\\');
            if (name.Length == 0 || name == "." || name == "..") continue;

            string full = JoinPath(path, name);
            if (afc.afc_get_file_info(client, full, out ReadOnlyCollection<string> info) != AfcError.Success)
            {
                // 属性读不到：结尾带斜杠的按目录兜底，否则按文件列出（用户至少能看到、能删）
                list.Add(new DeviceFileEntry { Name = name, Path = full, IsDir = slashDir });
            }
            else
            {
                string ifmt = "";
                long size = 0;
                DateTime? modified = null;
                for (int i = 0; i + 1 < info.Count; i += 2)
                {
                    switch (info[i])
                    {
                        case "st_ifmt": ifmt = info[i + 1]; break;
                        case "st_size": long.TryParse(info[i + 1], out size); break;
                        case "st_mtime": modified = ParseTime(info[i + 1]); break;
                        case "st_birthtime" when modified == null: modified = ParseTime(info[i + 1]); break;
                    }
                }

                bool isDir = ifmt.Length > 0
                    ? ifmt.Contains("DIR", StringComparison.OrdinalIgnoreCase)
                    : slashDir;

                list.Add(new DeviceFileEntry { Name = name, Path = full, IsDir = isDir, Size = size, Modified = modified });
            }

            if (list.Count >= MaxEntries) { truncated = true; break; }
        }
        return list;
    }

    /// <summary>把设备上的文本文件读出来（dpkg status 这类）。路径不存在或读不到返回 false。</summary>
    public static bool TryReadText(string udid, string path, int maxBytes, bool requireRoot,
        out string text, out string error)
    {
        text = "";
        error = "";

        var bytes = ReadBytes(udid, path, maxBytes, requireRoot, out error);
        if (bytes == null) return false;
        text = Encoding.UTF8.GetString(bytes);
        return true;
    }

    private static byte[]? ReadBytes(string udid, string path, int maxBytes, bool requireRoot, out string error)
    {
        string detail = "";
        error = "";
        var data = WithSession(udid, requireRoot, session =>
        {
            string? mapped = MapPath(path, session.Root);
            if (mapped == null) return null;

            foreach (var mode in new[] { AfcFileMode.FopenRdonly, AfcFileMode.FopenRw })
            {
                ulong handle = 0;
                if (session.Afc.afc_file_open(session.Client, mapped, mode, ref handle) != AfcError.Success)
                    continue;

                try
                {
                    using var ms = new MemoryStream();
                    var buf = new byte[Math.Max(1024, Math.Min(ReadChunk, maxBytes))];
                    while (ms.Length < maxBytes)
                    {
                        uint read = 0;
                        if (session.Afc.afc_file_read(session.Client, handle, buf, (uint)buf.Length, ref read) != AfcError.Success)
                            break;
                        if (read == 0) break;
                        ms.Write(buf, 0, (int)read);
                    }
                    return ms.ToArray();
                }
                catch { return null; }
                finally { try { session.Afc.afc_file_close(session.Client, handle); } catch { } }
            }
            return null;
        }, out detail);

        if (data == null) error = detail.Length > 0 ? detail : "读取失败：" + path;
        return data;
    }

    // ---------------------------------------------------------------- 对外：写

    /// <summary>把设备文件下载到本机（流式）。</summary>
    public static FsOpResult Download(string udid, string remotePath, string localPath)
    {
        string detail = "";
        var result = WithSession(udid, false, session =>
        {
            string? mapped = MapPath(remotePath, session.Root);
            if (mapped == null) return FsOpResult.Fail("当前无法访问这个位置");

            try
            {
                string? dir = Path.GetDirectoryName(localPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            }
            catch (Exception ex) { return FsOpResult.Fail("无法创建本地目录：" + ex.Message); }

            foreach (var mode in new[] { AfcFileMode.FopenRdonly, AfcFileMode.FopenRw })
            {
                ulong handle = 0;
                if (session.Afc.afc_file_open(session.Client, mapped, mode, ref handle) != AfcError.Success)
                    continue;

                try
                {
                    using var fs = new FileStream(localPath, FileMode.Create, FileAccess.Write, FileShare.None, ReadChunk);
                    var buf = new byte[ReadChunk];
                    long done = 0;
                    while (true)
                    {
                        uint read = 0;
                        if (session.Afc.afc_file_read(session.Client, handle, buf, (uint)buf.Length, ref read) != AfcError.Success)
                            break;
                        if (read == 0) break;
                        fs.Write(buf, 0, (int)read);
                        done += read;
                    }

                    if (done == 0 && new FileInfo(localPath).Length == 0)
                    {
                        // 读不到内容：可能是空文件，也可能是被系统占用。空了就先留着，交给上层判断体积
                        return FsOpResult.Success(remotePath);
                    }

                    DiagTracer.Trace("文件", $"下载 {remotePath} → {Path.GetFileName(localPath)}：{done:N0} 字节"
                        + (CheckWritable(remotePath) == WriteVerdict.Critical ? "（系统分区文件）" : ""));
                    return FsOpResult.Success(remotePath);
                }
                catch (Exception ex)
                {
                    return FsOpResult.Fail("写入本机失败：" + ex.Message);
                }
                finally { try { session.Afc.afc_file_close(session.Client, handle); } catch { } }
            }

            return FsOpResult.Fail("设备拒绝读取这个文件");
        }, out detail);

        return result ?? FsOpResult.Fail(detail.Length > 0 ? detail : "无法访问设备");
    }

    /// <summary>
    /// 把本机文件上传到设备目录（目录不存在会逐级创建）。
    /// requireRoot=false 时目标必须在 /var/mobile/Media 下 —— 这是没有根域时唯一能写的地方。
    /// 是否允许写系统分区由界面先做二次确认，本层不再按分区拒绝。
    /// </summary>
    public static FsOpResult Upload(string udid, string localPath, string remoteDir, bool requireRoot = false)
    {
        if (!File.Exists(localPath)) return FsOpResult.Fail("文件不存在：" + Path.GetFileName(localPath));

        string detail = "";
        var result = WithSession(udid, requireRoot, session =>
        {
            string? mappedDir = MapPath(remoteDir, session.Root);
            if (mappedDir == null) return FsOpResult.Fail("当前只能上传到 /var/mobile/Media 下");

            string name = Path.GetFileName(localPath);

            if (!EnsureDirectory(session, mappedDir))
                return FsOpResult.Fail("无法创建目录：" + remoteDir);

            string target = JoinPath(mappedDir, name);
            if (session.Afc.afc_get_file_info(session.Client, target, out _) == AfcError.Success)
            {
                string stem = Path.GetFileNameWithoutExtension(name);
                string ext = Path.GetExtension(name);
                target = JoinPath(mappedDir, $"{stem}_{DateTime.Now:HHmmss}{ext}");
            }

            ulong handle = 0;
            if (session.Afc.afc_file_open(session.Client, target, AfcFileMode.FopenWronly, ref handle) != AfcError.Success)
                return FsOpResult.Fail("无法在设备上创建文件（空间不足或没有权限）");

            try
            {
                using var fs = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.Read, ReadChunk);
                var buf = new byte[ReadChunk];
                long total = fs.Length, done = 0;
                while (true)
                {
                    int n = fs.Read(buf, 0, buf.Length);
                    if (n <= 0) break;

                    uint toWrite = (uint)n, written = 0;
                    if (session.Afc.afc_file_write(session.Client, handle, buf, toWrite, ref written) != AfcError.Success || written == 0)
                        return FsOpResult.Fail("写入设备失败（可能空间不足）");

                    done += written;
                    if (done >= total) break;
                }

                DiagTracer.Trace("文件", $"上传 {name} → {target}：{done:N0} 字节");
                return FsOpResult.Success(UnmapPath(target, session.Root));
            }
            catch (Exception ex)
            {
                return FsOpResult.Fail("上传失败：" + ex.Message);
            }
            finally { try { session.Afc.afc_file_close(session.Client, handle); } catch { } }
        }, out detail);

        return result ?? FsOpResult.Fail(detail.Length > 0 ? detail : "无法访问设备");
    }

    /// <summary>
    /// 删除：不在回收站里的项目一律**移动**到设备回收站（<see cref="TrashRoot"/>，每批一个时间戳目录），
    /// 回收站里的项目才是永久删除。移动失败时退化为「复制到回收站 + 删除原件」。
    /// </summary>
    /// <param name="allowCritical">
    /// 用户是否已经在界面上逐字输入过 <see cref="DeviceWriteGuard.TypedConfirmWord"/>。
    /// 关键数据区 / 系统分区的项目只有传 true 才删得动 —— 界面绕不过这道闸门。
    /// </param>
    /// <param name="trashFolder">本批次的回收站目录；全部是永久删除时为空。</param>
    public static FsOpResult Delete(string udid, IReadOnlyList<string> paths, out string trashFolder,
                                    bool allowCritical = false)
    {
        trashFolder = "";
        if (paths.Count == 0) return FsOpResult.Success();

        foreach (var p in paths)
        {
            // 根目录本身不提供「输入 YESyes 就能删」的选项：那不是文件，删掉设备当场就废
            if (DeviceWriteGuard.IsUndeletableRoot(p))
                return FsOpResult.Fail($"不能删除这个目录本身：{p}");

            if (IsInTrash(p)) continue;   // 回收站内允许永久删除
            if (!allowCritical && DeviceWriteGuard.NeedsTypedConfirm(p))
                return FsOpResult.Fail($"这个位置需要逐字确认才能删除：{p}");
        }

        string detail = "";
        string usedTrash = "";

        // 目标不在媒体区（比如系统分区）时必须拿到根域，否则 MapPath 会静静映射不上
        bool needRoot = paths.Any(p => !IsUnderMedia(p));

        var result = WithSession(udid, needRoot, session =>
        {
            int failed = 0;
            var errors = new List<string>();
            var manifest = new List<string>();      // 给人看
            var manifestTsv = new List<string>();   // 给程序读（复原用）

            string trash = TrashRoot + "/" + DateTime.Now.ToString("yyyyMMdd-HHmmss");
            string? mappedTrash = null;
            bool trashUsed = false;

            foreach (var p in paths)
            {
                string? mapped = MapPath(p, session.Root);
                if (mapped == null) { failed++; errors.Add(p); continue; }

                // 回收站里再删就是永久删除
                if (IsInTrash(p))
                {
                    int okIn = 0, failIn = 0;
                    DeleteCore(session.Afc, session.Client, mapped, ref okIn, ref failIn);
                    if (failIn > 0) { failed++; errors.Add(p); }
                    continue;
                }

                mappedTrash ??= MapPath(trash, session.Root);
                if (mappedTrash == null || !EnsureDirectory(session, mappedTrash))
                {
                    failed++; errors.Add(p); continue;
                }

                string target = UniqueInDirectory(session, mappedTrash, LastSegment(p));
                string targetDevice = UnmapPath(target, session.Root);

                // 同一个卷上 rename 就是瞬间移动（/var/mobile 与 /var/mobile/Media 同卷）
                if (session.Afc.afc_rename_path(session.Client, mapped, target) == AfcError.Success)
                {
                    trashUsed = true;
                    manifest.Add($"{p}  →  {targetDevice}");
                    manifestTsv.Add($"{p}\t{targetDevice}");
                    continue;
                }

                // 跨卷 / 权限限制导致 rename 失败：复制过去再删原件
                if (!CopyTree(session, mapped, target)) { failed++; errors.Add(p); continue; }

                int okDel = 0, failDel = 0;
                DeleteCore(session.Afc, session.Client, mapped, ref okDel, ref failDel);
                if (failDel > 0) { failed++; errors.Add(p); continue; }

                trashUsed = true;
                manifest.Add($"{p}  →  {targetDevice}（复制后删除）");
                manifestTsv.Add($"{p}\t{targetDevice}");
            }

            if (trashUsed)
            {
                usedTrash = trash;
                WriteText(session, JoinPath(mappedTrash!, TrashManifestName), BuildManifest(manifest));
                WriteText(session, JoinPath(mappedTrash!, TrashManifestTsvName), BuildManifestTsv(manifestTsv));
            }

            if (failed > 0)
                return FsOpResult.Fail($"有 {failed} 项未能处理（可能被系统占用，或权限不足）");

            DiagTracer.Trace("文件",
                $"删除 {paths.Count} 项 → " + (trashUsed ? "回收站 " + trash : "永久删除"));
            return FsOpResult.Success(usedTrash);
        }, out detail);

        trashFolder = usedTrash;
        return result ?? FsOpResult.Fail(detail.Length > 0 ? detail : "无法访问设备");
    }

    /// <summary>路径是否在回收站里（回收站内删除 = 永久删除）。</summary>
    public static bool IsInTrash(string? path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        string p = DeviceWriteGuard.Canonical(path!);
        string root = DeviceWriteGuard.Canonical(TrashRoot);
        return p.Equals(root, StringComparison.OrdinalIgnoreCase)
            || p.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>路径是否落在媒体区（AFC 媒体域唯一够得着的地方）。</summary>
    private static bool IsUnderMedia(string path)
    {
        string p = DeviceWriteGuard.Canonical(path);
        string media = DeviceWriteGuard.Canonical(MediaRoot);
        return p.Equals(media, StringComparison.OrdinalIgnoreCase)
            || p.StartsWith(media + "/", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>确保回收站目录存在（界面第一次打开回收站时调用）。</summary>
    public static FsOpResult EnsureTrash(string udid)
    {
        string detail = "";
        var result = WithSession(udid, false, session =>
        {
            string? mapped = MapPath(TrashRoot, session.Root);
            if (mapped == null) return FsOpResult.Fail("当前只能访问媒体目录");
            return EnsureDirectory(session, mapped)
                ? FsOpResult.Success(TrashRoot)
                : FsOpResult.Fail("无法创建回收站目录");
        }, out detail);

        return result ?? FsOpResult.Fail(detail.Length > 0 ? detail : "无法访问设备");
    }

    /// <summary>清空回收站（永久删除）。</summary>
    public static FsOpResult EmptyTrash(string udid)
    {
        string detail = "";
        var result = WithSession(udid, false, session =>
        {
            string? mapped = MapPath(TrashRoot, session.Root);
            if (mapped == null) return FsOpResult.Fail("当前只能访问媒体目录");
            if (session.Afc.afc_read_directory(session.Client, mapped, out ReadOnlyCollection<string> names) != AfcError.Success)
                return FsOpResult.Success();   // 还没有回收站，等于已经空了

            int failed = 0;
            foreach (var raw in names)
            {
                if (string.IsNullOrEmpty(raw) || raw == "." || raw == "..") continue;
                int ok = 0, fail = 0;
                DeleteCore(session.Afc, session.Client, JoinPath(mapped, raw.TrimEnd('/', '\\')), ref ok, ref fail);
                if (fail > 0) failed++;
            }

            if (failed > 0) return FsOpResult.Fail($"有 {failed} 项未能删除");

            DiagTracer.Trace("文件", "回收站已清空");
            return FsOpResult.Success();
        }, out detail);

        return result ?? FsOpResult.Fail(detail.Length > 0 ? detail : "无法访问设备");
    }

    /// <summary>
    /// 一键复原：按回收记录把项目搬回原位置。<paramref name="batchPath"/> 为空时处理回收站里的所有批次。
    /// 原位置已有同名文件不算失败 —— 复原的那份加「恢复 N」编号，两份都留着。
    /// </summary>
    public static FsRestoreResult RestoreAll(string udid, string? batchPath = null)
    {
        string detail = "";
        int restored = 0, failed = 0, batches = 0;

        var result = WithSession(udid, false, session =>
        {
            string root = string.IsNullOrEmpty(batchPath) ? TrashRoot : batchPath!;
            string? mapped = MapPath(root, session.Root);
            if (mapped == null) return FsRestoreResult.Fail("当前只能访问媒体目录");

            if (session.Afc.afc_read_directory(session.Client, mapped, out ReadOnlyCollection<string> names) != AfcError.Success)
                return FsRestoreResult.Success(0, 0, 0);   // 没删过东西

            if (!string.IsNullOrEmpty(batchPath))
            {
                batches = 1;
                RestoreBatch(session, mapped, ref restored, ref failed);
            }
            else
            {
                foreach (var raw in names)
                {
                    if (string.IsNullOrEmpty(raw) || raw == "." || raw == "..") continue;
                    if (raw.StartsWith("_", StringComparison.Ordinal)) continue;

                    string child = JoinPath(mapped, raw.TrimEnd('/', '\\'));
                    if (IsLink(session.Afc, session.Client, child)) continue;
                    if (session.Afc.afc_read_directory(session.Client, child, out _) != AfcError.Success) continue;

                    batches++;
                    RestoreBatch(session, child, ref restored, ref failed);
                }
            }

            DiagTracer.Trace("文件", $"回收站复原 {batches} 批：成功 {restored}，失败 {failed}");
            return FsRestoreResult.Success(restored, failed, batches);
        }, out detail);

        return result ?? FsRestoreResult.Fail(detail.Length > 0 ? detail : "无法访问设备");
    }

    /// <summary>复原一个批次目录里的全部项目。</summary>
    private static void RestoreBatch(Session session, string batchMapped, ref int restored, ref int failed)
    {
        var entries = ReadTrashManifest(session, batchMapped);
        if (entries.Count == 0) return;

        var remaining = new List<(string Original, string TrashPath)>();

        foreach (var (original, trashPath) in entries)
        {
            string? src = MapPath(trashPath, session.Root);
            if (src == null || session.Afc.afc_get_file_info(session.Client, src, out _) != AfcError.Success)
                continue;   // 回收站里已经没有这个文件了，不算失败

            string dstDevice = original;
            string? dst = MapPath(dstDevice, session.Root);
            if (dst == null) { failed++; remaining.Add((original, trashPath)); continue; }

            if (session.Afc.afc_get_file_info(session.Client, dst, out _) == AfcError.Success)
            {
                // 原位置已经有同名文件：不覆盖，给复原的这份加编号
                dstDevice = UniqueNameForRestore(session, original);
                dst = MapPath(dstDevice, session.Root);
                if (dst == null) { failed++; remaining.Add((original, trashPath)); continue; }
            }

            // 原目录可能已经被一起删掉了，先补出来
            if (!EnsureDirectory(session, ParentMapped(dst)))
            {
                failed++; remaining.Add((original, trashPath)); continue;
            }

            if (session.Afc.afc_rename_path(session.Client, src, dst) == AfcError.Success)
            {
                restored++;
                continue;
            }

            // 跨卷：复制回去，再把回收站里的那份删掉
            if (CopyTree(session, src, dst))
            {
                int okDel = 0, failDel = 0;
                DeleteCore(session.Afc, session.Client, src, ref okDel, ref failDel);
                if (failDel == 0) { restored++; continue; }
            }

            failed++;
            remaining.Add((original, trashPath));
        }

        if (remaining.Count == 0)
        {
            // 这一批全搬回去了，批次目录连同两份记录一起清掉
            int ok = 0, fail = 0;
            DeleteCore(session.Afc, session.Client, batchMapped, ref ok, ref fail);
            return;
        }

        if (remaining.Count == entries.Count) return;   // 一个都没搬动，清单不用改

        WriteText(session, JoinPath(batchMapped, TrashManifestName),
            BuildManifest(remaining.Select(r => $"{r.Original}  →  {r.TrashPath}").ToList()));
        WriteText(session, JoinPath(batchMapped, TrashManifestTsvName),
            BuildManifestTsv(remaining.Select(r => $"{r.Original}\t{r.TrashPath}").ToList()));
    }

    /// <summary>读一批的回收记录：优先 tsv，早期只有 txt 的批次退化为按「→」拆行。</summary>
    private static List<(string Original, string TrashPath)> ReadTrashManifest(Session session, string batchMapped)
    {
        var list = new List<(string, string)>();

        var tsv = ReadAllBytes(session, JoinPath(batchMapped, TrashManifestTsvName));
        if (tsv != null)
        {
            foreach (var raw in SplitLines(tsv))
            {
                if (raw.Length == 0 || raw[0] == '#') continue;
                int tab = raw.IndexOf('\t');
                if (tab <= 0 || tab + 1 >= raw.Length) continue;

                string original = raw.Substring(0, tab).Trim();
                string trashPath = raw.Substring(tab + 1).Trim();
                if (original.Length > 0 && trashPath.Length > 0) list.Add((original, trashPath));
            }
            return list;
        }

        var txt = ReadAllBytes(session, JoinPath(batchMapped, TrashManifestName));
        if (txt == null) return list;

        foreach (var raw in SplitLines(txt))
        {
            int arrow = raw.IndexOf("→", StringComparison.Ordinal);
            if (arrow <= 0) continue;

            string original = raw.Substring(0, arrow).Trim();
            string trashPath = raw.Substring(arrow + 1).Trim();
            int suffix = trashPath.IndexOf("（复制后删除）", StringComparison.Ordinal);
            if (suffix > 0) trashPath = trashPath.Substring(0, suffix).Trim();
            if (original.Length > 0 && trashPath.Length > 0) list.Add((original, trashPath));
        }

        return list;
    }

    /// <summary>整文件读成字节（回收记录只有几 KB，上限 4 MB 足够）。</summary>
    private static byte[]? ReadAllBytes(Session session, string path)
    {
        ulong handle = 0;
        if (session.Afc.afc_file_open(session.Client, path, AfcFileMode.FopenRdonly, ref handle) != AfcError.Success)
            return null;

        try
        {
            using var ms = new MemoryStream();
            var buf = new byte[ReadChunk];
            while (ms.Length < 4 * 1024 * 1024)
            {
                uint read = 0;
                if (session.Afc.afc_file_read(session.Client, handle, buf, (uint)buf.Length, ref read) != AfcError.Success) break;
                if (read == 0) break;
                ms.Write(buf, 0, (int)read);
            }
            return ms.ToArray();
        }
        catch { return null; }
        finally { try { session.Afc.afc_file_close(session.Client, handle); } catch { } }
    }

    private static string[] SplitLines(byte[] data)
        => System.Text.Encoding.UTF8.GetString(data)
            .Replace("\r\n", "\n").Replace('\r', '\n')
            .Split('\n');

    /// <summary>复原时原位置已有同名文件：同目录下补「恢复 N」，两份都留着。</summary>
    private static string UniqueNameForRestore(Session session, string devicePath)
    {
        string trimmed = devicePath.TrimEnd('/');
        int slash = trimmed.LastIndexOf('/');
        string dir = slash <= 0 ? "/" : trimmed.Substring(0, slash);
        string name = slash >= 0 && slash + 1 < trimmed.Length ? trimmed.Substring(slash + 1) : trimmed;

        string stem = name;
        string ext = "";
        int dot = name.LastIndexOf('.');
        if (dot > 0) { stem = name.Substring(0, dot); ext = name.Substring(dot); }

        for (int i = 1; i < 1000; i++)
        {
            string candidate = JoinPath(dir, $"{stem} (恢复 {i}){ext}");
            string? mapped = MapPath(candidate, session.Root);
            if (mapped != null && session.Afc.afc_get_file_info(session.Client, mapped, out _) != AfcError.Success)
                return candidate;
        }

        return JoinPath(dir, $"{stem} (恢复 {DateTime.Now:HHmmss}){ext}");
    }

    /// <summary>会话内路径的父目录（媒体域下没有前导 /）。</summary>
    private static string ParentMapped(string path)
    {
        if (path.Length <= 1) return "/";
        int slash = path.LastIndexOf('/');
        return slash <= 0 ? "/" : path.Substring(0, slash);
    }

    private static void DeleteCore(IAfcApi afc, AfcClientHandle client, string path, ref int ok, ref int fail)
    {
        // 符号链接只删链接本身：afc_read_directory 会跟到目标目录，
        // 照着递归等于把链接指向的真实目录清空。删错一次就是灾难。
        bool isLink = IsLink(afc, client, path);

        if (!isLink && afc.afc_read_directory(client, path, out ReadOnlyCollection<string> names) == AfcError.Success)
        {
            foreach (var raw in names)
            {
                if (string.IsNullOrEmpty(raw) || raw == "." || raw == "..") continue;
                DeleteCore(afc, client, JoinPath(path, raw.TrimEnd('/', '\\')), ref ok, ref fail);
            }
        }

        if (afc.afc_remove_path(client, path) == AfcError.Success) ok++;
        else fail++;
    }

    private static bool IsLink(IAfcApi afc, AfcClientHandle client, string path)
    {
        if (afc.afc_get_file_info(client, path, out ReadOnlyCollection<string> info) != AfcError.Success)
            return false;

        for (int i = 0; i + 1 < info.Count; i += 2)
        {
            if (info[i] != "st_ifmt") continue;
            return info[i + 1].Contains("LNK", StringComparison.OrdinalIgnoreCase);
        }
        return false;
    }

    /// <summary>把源目录/文件整个复制到目标（目标已存在则覆盖文件、复用目录）。返回是否全部成功。</summary>
    private static bool CopyTree(Session session, string src, string dst)
    {
        // 符号链接不跟：跟过去会把目标目录的内容搬进来，等于复制了完全不相干的东西
        if (!IsLink(session.Afc, session.Client, src) &&
            session.Afc.afc_read_directory(session.Client, src, out ReadOnlyCollection<string> names) == AfcError.Success)
        {
            if (session.Afc.afc_read_directory(session.Client, dst, out _) != AfcError.Success &&
                session.Afc.afc_make_directory(session.Client, dst) != AfcError.Success)
                return false;

            bool all = true;
            foreach (var raw in names)
            {
                if (string.IsNullOrEmpty(raw) || raw == "." || raw == "..") continue;
                string name = raw.TrimEnd('/', '\\');
                if (!CopyTree(session, JoinPath(src, name), JoinPath(dst, name))) all = false;
            }
            return all;
        }

        return CopyFile(session, src, dst);
    }

    private static bool CopyFile(Session session, string src, string dst)
    {
        ulong readHandle = 0;
        if (session.Afc.afc_file_open(session.Client, src, AfcFileMode.FopenRdonly, ref readHandle) != AfcError.Success)
            return false;

        ulong writeHandle = 0;
        if (session.Afc.afc_file_open(session.Client, dst, AfcFileMode.FopenWronly, ref writeHandle) != AfcError.Success)
        {
            try { session.Afc.afc_file_close(session.Client, readHandle); } catch { }
            return false;
        }

        bool ok = true;
        try
        {
            var buf = new byte[ReadChunk];
            while (true)
            {
                uint read = 0;
                if (session.Afc.afc_file_read(session.Client, readHandle, buf, (uint)buf.Length, ref read) != AfcError.Success)
                { ok = false; break; }
                if (read == 0) break;

                uint written = 0;
                if (session.Afc.afc_file_write(session.Client, writeHandle, buf, read, ref written) != AfcError.Success || written == 0)
                { ok = false; break; }
            }
        }
        catch { ok = false; }
        finally
        {
            try { session.Afc.afc_file_close(session.Client, writeHandle); } catch { }
            try { session.Afc.afc_file_close(session.Client, readHandle); } catch { }
        }
        return ok;
    }

    /// <summary>写一个 UTF-8 文本文件（回收站记录用）。</summary>
    private static void WriteText(Session session, string path, string text)
    {
        ulong handle = 0;
        if (session.Afc.afc_file_open(session.Client, path, AfcFileMode.FopenWronly, ref handle) != AfcError.Success)
            return;

        try
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes(text);
            uint written = 0;
            session.Afc.afc_file_write(session.Client, handle, bytes, (uint)bytes.Length, ref written);
        }
        catch { }
        finally { try { session.Afc.afc_file_close(session.Client, handle); } catch { } }
    }

    private static string BuildManifest(List<string> lines)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("iMag 设备回收站记录");
        sb.AppendLine("时间：" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
        sb.AppendLine("说明：本目录里的项目是从原位置移过来的；点数据管理里的「撤销删除」可以一键搬回去。");
        sb.AppendLine();
        foreach (var line in lines) sb.AppendLine(line);
        return sb.ToString();
    }

    /// <summary>程序读的清单：制表符分隔，一行一项，复原时按它搬回原位置。</summary>
    private static string BuildManifestTsv(List<string> lines)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("# iMag 回收站记录 v1");
        sb.AppendLine("# 原路径 <TAB> 回收站路径");
        foreach (var line in lines) sb.AppendLine(line);
        return sb.ToString();
    }

    /// <summary>回收站里重名时补 (2)(3)…，不覆盖上一批的同名项目。</summary>
    private static string UniqueInDirectory(Session session, string dir, string name)
    {
        string target = JoinPath(dir, name);
        if (session.Afc.afc_get_file_info(session.Client, target, out _) != AfcError.Success) return target;

        string stem = name;
        string ext = "";
        int dot = name.LastIndexOf('.');
        if (dot > 0)
        {
            stem = name.Substring(0, dot);
            ext = name.Substring(dot);
        }

        for (int i = 2; i < 1000; i++)
        {
            target = JoinPath(dir, $"{stem} ({i}){ext}");
            if (session.Afc.afc_get_file_info(session.Client, target, out _) != AfcError.Success) return target;
        }

        return JoinPath(dir, $"{stem} ({DateTime.Now:HHmmss}){ext}");
    }

    private static string LastSegment(string path)
    {
        string trimmed = path.TrimEnd('/');
        if (trimmed.Length == 0) return "根目录";
        int slash = trimmed.LastIndexOf('/');
        return slash >= 0 && slash + 1 < trimmed.Length ? trimmed.Substring(slash + 1) : trimmed;
    }

    /// <summary>改名 / 移动（AFC 的 rename 本身就是 move，目标可以是另一个目录）。</summary>
    public static FsOpResult Rename(string udid, string from, string to)
    {
        string detail = "";
        var result = WithSession(udid, false, session =>
        {
            string? a = MapPath(from, session.Root);
            string? b = MapPath(to, session.Root);
            if (a == null || b == null) return FsOpResult.Fail("当前无法访问这个位置");

            if (session.Afc.afc_rename_path(session.Client, a, b) != AfcError.Success)
                return FsOpResult.Fail("改名失败（目标已存在或没有权限）");

            DiagTracer.Trace("文件", $"改名 {from} → {to}");
            return FsOpResult.Success(to);
        }, out detail);

        return result ?? FsOpResult.Fail(detail.Length > 0 ? detail : "无法访问设备");
    }

    /// <summary>新建目录（中间层级会逐级补齐）。</summary>
    public static FsOpResult CreateFolder(string udid, string path)
    {
        string detail = "";
        var result = WithSession(udid, false, session =>
        {
            string? mapped = MapPath(path, session.Root);
            if (mapped == null) return FsOpResult.Fail("当前无法访问这个位置");

            if (session.Afc.afc_get_file_info(session.Client, mapped, out _) == AfcError.Success)
                return FsOpResult.Fail("同名项目已存在");

            return EnsureDirectory(session, mapped)
                ? FsOpResult.Success(path)
                : FsOpResult.Fail("创建目录失败（没有权限或空间不足）");
        }, out detail);

        return result ?? FsOpResult.Fail(detail.Length > 0 ? detail : "无法访问设备");
    }

    private static bool EnsureDirectory(Session session, string path)
    {
        if (string.IsNullOrEmpty(path) || path == "/") return true;
        if (session.Afc.afc_read_directory(session.Client, path, out _) == AfcError.Success) return true;

        // 逐级补齐
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        string current = session.Root ? "/" : "";
        foreach (var part in parts)
        {
            current = current.Length == 0 ? part : current.EndsWith("/", StringComparison.Ordinal) ? current + part : current + "/" + part;
            if (session.Afc.afc_read_directory(session.Client, current, out _) == AfcError.Success) continue;
            if (session.Afc.afc_make_directory(session.Client, current) != AfcError.Success)
                return false;
        }
        return true;
    }

    // ---------------------------------------------------------------- 写保护

    /// <summary>设备路径的写入 / 删除档位：规则见 <see cref="DeviceWriteGuard"/>（与原生库无关，可单独校验）。</summary>
    public static WriteVerdict CheckWritable(string path) => DeviceWriteGuard.Check(path);

    /// <summary>给用户的说明（只陈述事实）。</summary>
    public static string? DescribeWriteVerdict(WriteVerdict verdict) => DeviceWriteGuard.Describe(verdict);

    // ---------------------------------------------------------------- 内部

    private static T? WithSession<T>(string udid, bool requireRoot, Func<Session, T> work, out string detail)
    {
        detail = "";
        if (string.IsNullOrEmpty(udid))
        {
            detail = "未连接设备";
            return default;
        }

        NativeGate.EnsureLoaded();
        lock (NativeGate.Gate)
        {
            iDeviceHandle? device = null;
            Session? session = null;
            try
            {
                device = DeviceEnumerator.Open(udid);
                session = TryOpen(device, requireRoot, out detail);
                if (session == null) return default;
                return work(session);
            }
            catch (Exception ex)
            {
                detail = ex.GetType().Name + " " + ex.Message;
                return default;
            }
            finally
            {
                session?.Dispose();
                try { device?.Dispose(); } catch { }
            }
        }
    }

    private static Session? TryOpen(iDeviceHandle device, bool requireRoot, out string detail)
    {
        detail = "";
        var afc = LibiMobileDevice.Instance.Afc;

        if (afc.afc_client_start_service(device, out AfcClientHandle direct, "iMag") == AfcError.Success)
        {
            bool root = IsRootDomain(afc, direct);
            if (root || !requireRoot)
                return new Session { Afc = afc, Client = direct, Root = root };
            direct.Dispose();
        }

        // afc2add 提供的 com.apple.afc2：越狱设备上直接给根目录
        var ld = LibiMobileDevice.Instance.Lockdown;
        if (ld.lockdownd_client_new_with_handshake(device, out LockdownClientHandle lockdown, "iMag") != LockdownError.Success)
        {
            detail = "无法与设备建立 lockdown 会话";
            return null;
        }

        if (ld.lockdownd_start_service(lockdown, "com.apple.afc2", out LockdownServiceDescriptorHandle service) != LockdownError.Success)
        {
            lockdown.Dispose();
            detail = "设备没有提供 afc2（越狱后需要安装 afc2add）";
            return null;
        }

        if (afc.afc_client_new(device, service, out AfcClientHandle afc2) != AfcError.Success)
        {
            service.Dispose();
            lockdown.Dispose();
            detail = "无法启动 afc2 服务";
            return null;
        }

        return new Session { Afc = afc, Client = afc2, Root = true, Lockdown = lockdown, Service = service };
    }

    /// <summary>读得到 /private/var 才算拿到根域（媒体域被 chroot 在 /var/mobile/Media）。</summary>
    private static bool IsRootDomain(IAfcApi afc, AfcClientHandle client)
        => afc.afc_read_directory(client, "/private/var", out _) == AfcError.Success
        || afc.afc_read_directory(client, "/System", out _) == AfcError.Success;

    /// <summary>把设备绝对路径换成当前 AFC 会话能用的路径；null = 会话够不到。</summary>
    private static string? MapPath(string path, bool root)
    {
        if (string.IsNullOrEmpty(path)) return root ? "/" : "/";
        if (root) return path;

        string p = path.Replace('\\', '/');
        string media = MediaRoot;
        string privateMedia = "/private" + MediaRoot;

        if (p.Equals("/", StringComparison.Ordinal) || p.Equals(media, StringComparison.Ordinal) ||
            p.Equals(privateMedia, StringComparison.Ordinal))
            return "/";

        if (p.StartsWith(media + "/", StringComparison.Ordinal)) return p.Substring(media.Length + 1);
        if (p.StartsWith(privateMedia + "/", StringComparison.Ordinal)) return p.Substring(privateMedia.Length + 1);
        return null;
    }

    /// <summary>把会话内的相对路径换回设备绝对路径（媒体域补前缀）。</summary>
    private static string UnmapPath(string path, bool root)
    {
        if (root) return path;
        if (path.StartsWith("/", StringComparison.Ordinal)) return MediaRoot + path;
        return MediaRoot + "/" + path;
    }

    private static string JoinPath(string dir, string name)
        => string.IsNullOrEmpty(dir) || dir == "/" ? "/" + name : dir.TrimEnd('/') + "/" + name;

    /// <summary>
    /// st_mtime 可能是秒 / 毫秒 / 微秒 / 纳秒（iOS 8 实测是纳秒），按量级判断，不做假设。
    /// </summary>
    private static DateTime? ParseTime(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;

        if (long.TryParse(raw, out long v) && v > 0)
        {
            if (v > 100_000_000_000_000_000) v /= 1_000_000;        // 纳秒 → 毫秒
            else if (v > 100_000_000_000_000) v /= 1_000;           // 微秒 → 毫秒
            else if (v < 100_000_000_000) v *= 1000;                // 秒 → 毫秒
            try { return DateTimeOffset.FromUnixTimeMilliseconds(v).LocalDateTime; }
            catch { return null; }
        }

        return DateTime.TryParse(raw, out var parsed) ? parsed : null;
    }
}
