using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace iMag.Services;

/// <summary>一份本机备份（iTunes / 访达 / Apple Devices 生成的 MobileSync 备份）。</summary>
public sealed class BackupInfo
{
    public string Root { get; init; } = "";
    public string Udid { get; init; } = "";
    public DateTime Modified { get; init; }

    public string ModifiedText => Modified.ToString("yyyy-MM-dd HH:mm");
    public string Display => $"{Udid}　{ModifiedText}";
}

/// <summary>
/// 备份读取器。
///
/// 为什么通讯录 / 书签要从备份读：这两份数据库都在设备的 <c>HomeDomain</c>
/// （<c>/var/mobile/Library/…</c>），而 iOS 只把媒体域（Media）通过 AFC 暴露出来 ——
/// 实测 <c>afc_read_directory("..")</c> 直接返回 <c>PermDenied</c>，
/// <c>house_arrest</c> 的 VendContainer 又只能进 App 自己的容器，都够不到 HomeDomain。
/// 所以未越狱设备上，读这两类数据的可靠办法就是解析本机备份里的同名文件：
/// 备份目录结构是 <c>&lt;根&gt;/&lt;UDID&gt;/&lt;fileID 前两位&gt;/&lt;fileID&gt;</c>，
/// 文件名与相对路径的对应关系记在 <c>Manifest.db</c>。这里全程**只读**。
/// </summary>
public static class BackupReader
{
    private static readonly string CacheRoot = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "iMag", "backup-cache");

    /// <summary>手动指定备份根目录（备份放在移动硬盘 / 自定义位置时用）；null 表示用默认三处。</summary>
    public static string? CustomRoot { get; set; }

    /// <summary>iTunes（旧版）/ 访达 + Apple Devices（新版）可能放的三个位置。</summary>
    public static IReadOnlyList<string> SearchRoots { get; } = new[]
    {
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                     "Apple Computer", "MobileSync", "Backup"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                     "Apple", "MobileSync", "Backup"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                     "Apple", "MobileSync", "Backup"),
    };

    private static IEnumerable<string> EffectiveRoots()
    {
        if (!string.IsNullOrWhiteSpace(CustomRoot))
        {
            yield return CustomRoot!;
            yield break;
        }
        foreach (var root in SearchRoots) yield return root;
    }

    public static string DescribeSearchRoots()
        => string.Join("；", EffectiveRoots().Where(Directory.Exists).DefaultIfEmpty(EffectiveRoots().FirstOrDefault() ?? ""));

    /// <summary>列出本机所有备份，最新的排前面。</summary>
    public static List<BackupInfo> List()
    {
        var list = new List<BackupInfo>();
        foreach (var root in EffectiveRoots())
        {
            try
            {
                if (!Directory.Exists(root)) continue;
                foreach (var dir in Directory.EnumerateDirectories(root))
                {
                    var manifest = Path.Combine(dir, "Manifest.db");
                    var legacy = Path.Combine(dir, "Manifest.mbdb");
                    if (!File.Exists(manifest) && !File.Exists(legacy)) continue;

                    var stamp = File.Exists(manifest) ? File.GetLastWriteTime(manifest) : File.GetLastWriteTime(legacy);
                    list.Add(new BackupInfo
                    {
                        Root = dir,
                        Udid = Path.GetFileName(dir),
                        Modified = stamp
                    });
                }
            }
            catch (Exception ex)
            {
                App.Log("枚举备份目录失败（忽略）: " + ex.Message);
            }
        }

        return list.OrderByDescending(b => b.Modified).ToList();
    }

    /// <summary>
    /// 找一份可用备份：优先与当前设备 UDID 同名的那份；没有就退回最新的一份
    /// （用户可能只备份过同一台机器，但换了数据线 / 重装系统导致目录名不同）。
    /// </summary>
    public static BackupInfo? Find(string? udid)
    {
        var all = List();
        if (all.Count == 0) return null;

        if (!string.IsNullOrEmpty(udid))
        {
            var exact = all.FirstOrDefault(b => string.Equals(b.Udid, udid, StringComparison.OrdinalIgnoreCase));
            if (exact != null) return exact;
        }

        var newest = all[0];
        App.Log($"备份：没有与当前设备匹配的 UDID，改用最新的备份 {newest.Udid}（{newest.ModifiedText}）");
        return newest;
    }

    /// <summary>
    /// 把备份里的某个文件解到本机缓存，返回本地路径（失败返回 null）。
    /// 缓存键含备份时间，用户重新备份后会自动换新文件。
    /// </summary>
    public static string? ExtractToCache(BackupInfo backup, string domain, string relativePath, out string error)
    {
        error = "";

        string key;
        using (var sha = SHA1.Create())
        {
            var raw = Encoding.UTF8.GetBytes(backup.Root + "|" + backup.Modified.Ticks + "|" + domain + "|" + relativePath);
            key = Convert.ToHexString(sha.ComputeHash(raw), 0, 8).ToLowerInvariant();
        }

        var dest = Path.Combine(CacheRoot, key, Path.GetFileName(relativePath));
        if (File.Exists(dest) && new FileInfo(dest).Length > 0) return dest;

        return Extract(backup, domain, relativePath, dest, out error) ? dest : null;
    }

    /// <summary>按 Manifest.db 的映射把备份文件复制到指定位置。</summary>
    public static bool Extract(BackupInfo backup, string domain, string relativePath,
                               string destPath, out string error)
    {
        error = "";
        var manifest = Path.Combine(backup.Root, "Manifest.db");
        if (!File.Exists(manifest))
        {
            error = "这份备份是旧格式（没有 Manifest.db），请用较新的 iTunes / 访达重新备份一次";
            return false;
        }

        string? fileId = null;
        long flags = 0;
        using (var db = SqliteDb.Open(manifest))
        {
            if (db == null)
            {
                error = "打不开备份清单 Manifest.db（备份可能已加密或正被 iTunes 占用）";
                return false;
            }

            db.Query("SELECT fileID, flags FROM Files WHERE domain = ? AND relativePath = ? LIMIT 1", row =>
            {
                fileId = row.Text(0);
                flags = row.Int(1);
            }, domain, relativePath);
        }

        if (string.IsNullOrEmpty(fileId))
        {
            error = $"备份里没有 {relativePath}";
            return false;
        }

        // 绝大多数文件的正文是独立文件；flags & 1 表示内容内嵌在 Manifest.db 里（极少见）
        if ((flags & 1) != 0)
        {
            error = $"{Path.GetFileName(relativePath)} 的内容内嵌在备份清单里，暂不支持";
            return false;
        }

        var candidates = new List<string>();
        if (fileId.Length >= 2) candidates.Add(Path.Combine(backup.Root, fileId[..2], fileId));
        candidates.Add(Path.Combine(backup.Root, fileId));

        var source = candidates.FirstOrDefault(File.Exists);
        if (source == null)
        {
            error = $"{Path.GetFileName(relativePath)} 的备份文件缺失（备份可能不完整）";
            return false;
        }

        try
        {
            var dir = Path.GetDirectoryName(destPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.Copy(source, destPath, true);
            return true;
        }
        catch (Exception ex)
        {
            error = "复制备份文件失败: " + ex.Message;
            return false;
        }
    }
}
