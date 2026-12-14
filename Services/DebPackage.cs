using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace iMag.Services;

/// <summary>从 .deb 里读出来的控制信息（安装前给用户确认用）。</summary>
public sealed class DebPackageInfo
{
    public string FilePath { get; init; } = "";
    public string Package { get; set; } = "";
    public string Name { get; set; } = "";
    public string Version { get; set; } = "";
    public string Architecture { get; set; } = "";
    public string Depends { get; set; } = "";
    public string Section { get; set; } = "";
    public string Author { get; set; } = "";
    public string Description { get; set; } = "";
    public long FileSize { get; set; }

    /// <summary>control 是否真的解析出来了。false 时只能显示文件名，仍然允许安装。</summary>
    public bool Parsed { get; set; }

    public string? Error { get; set; }

    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? Package : Name;
    public string Title => string.IsNullOrWhiteSpace(DisplayName) ? Path.GetFileName(FilePath) : DisplayName;
    public string VersionText => string.IsNullOrWhiteSpace(Version) ? "" : "版本 " + Version;
    public string SizeText => DeviceFileEntry.FormatSize(FileSize);
}

/// <summary>
/// 读取 .deb（ar 归档 + control.tar.*）里的 control 字段。
///
/// .deb 是 ar 归档，第二个成员是 control.tar.gz / .xz / .zst。
/// .NET 只自带 gzip，所以：
///   ① gz / 未压缩 → 自己解压 + 自己读 tar；
///   ② xz / zstd → 落到临时文件后交给系统自带的 tar.exe（bsdtar，Win10 1803+ 都在），
///      它认这两种压缩；读不到就当没解析出来，不影响后面的安装流程。
/// </summary>
public static class DebPackage
{
    public static DebPackageInfo Read(string path)
    {
        var info = new DebPackageInfo { FilePath = path };
        try
        {
            var file = new FileInfo(path);
            info.FileSize = file.Exists ? file.Length : 0;
            if (!file.Exists) { info.Error = "文件不存在"; return info; }

            byte[]? controlTar = ExtractControlTar(path, out string compression);
            if (controlTar == null)
            {
                info.Error = "没有在包里找到 control.tar";
                return info;
            }

            byte[]? control = compression switch
            {
                "gz" => ReadFromTar(Gunzip(controlTar), "control"),
                "tar" => ReadFromTar(controlTar, "control"),
                _ => ReadViaSystemTar(controlTar, compression),
            };

            if (control == null)
            {
                info.Error = "无法解压 control（" + compression + "）";
                return info;
            }

            ParseControl(Encoding.UTF8.GetString(control), info);
            info.Parsed = !string.IsNullOrWhiteSpace(info.Package);
            if (!info.Parsed) info.Error = "control 里没有 Package 字段";
        }
        catch (Exception ex)
        {
            info.Error = ex.GetType().Name + " " + ex.Message;
        }
        return info;
    }

    /// <summary>从 ar 归档里取出 control.tar.* 的原始字节。</summary>
    private static byte[]? ExtractControlTar(string path, out string compression)
    {
        compression = "";
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);

        var magic = new byte[8];
        if (fs.Read(magic, 0, 8) != 8) return null;
        if (Encoding.ASCII.GetString(magic) != "!<arch>\n") return null;

        var header = new byte[60];
        while (fs.Position + 60 <= fs.Length)
        {
            if (fs.Read(header, 0, 60) != 60) return null;

            string name = Encoding.ASCII.GetString(header, 0, 16).Trim().TrimEnd('/');
            if (!long.TryParse(Encoding.ASCII.GetString(header, 48, 10).Trim(), out long size) || size < 0)
                return null;

            bool isControl = name.StartsWith("control.tar", StringComparison.Ordinal);
            if (isControl)
            {
                compression = name.EndsWith(".gz", StringComparison.OrdinalIgnoreCase) ? "gz"
                            : name.EndsWith(".xz", StringComparison.OrdinalIgnoreCase) ? "xz"
                            : name.EndsWith(".zst", StringComparison.OrdinalIgnoreCase) ? "zst"
                            : name.EndsWith(".bz2", StringComparison.OrdinalIgnoreCase) ? "bz2"
                            : "tar";

                var data = new byte[size];
                int read = 0;
                while (read < size)
                {
                    int n = fs.Read(data, read, (int)Math.Min(size - read, 1 << 20));
                    if (n <= 0) break;
                    read += n;
                }
                return read == size ? data : null;
            }

            // 跳到下一个成员（ar 成员按偶数对齐）
            fs.Position += size + (size % 2);
        }

        return null;
    }

    private static byte[]? Gunzip(byte[] data)
    {
        try
        {
            using var input = new MemoryStream(data);
            using var gz = new GZipStream(input, CompressionMode.Decompress);
            using var output = new MemoryStream();
            gz.CopyTo(output);
            return output.ToArray();
        }
        catch { return null; }
    }

    /// <summary>最小 tar 解析：只取指定名字的文件内容。</summary>
    private static byte[]? ReadFromTar(byte[]? tar, string wanted)
    {
        if (tar == null) return null;

        int offset = 0;
        while (offset + 512 <= tar.Length)
        {
            string name = Encoding.ASCII.GetString(tar, offset, 100).TrimEnd('\0', ' ');
            if (name.Length == 0) break;

            if (!long.TryParse(Encoding.ASCII.GetString(tar, offset + 124, 12).Trim().TrimEnd('\0'), out long size))
                return null;

            char type = (char)tar[offset + 156];
            long dataStart = offset + 512L;

            if (type is '0' or '\0' && Matches(name, wanted))
            {
                if (dataStart + size > tar.Length) return null;
                var result = new byte[size];
                Array.Copy(tar, dataStart, result, 0, (int)size);
                return result;
            }

            offset = (int)(dataStart + ((size + 511) / 512) * 512);
        }
        return null;
    }

    private static bool Matches(string entryName, string wanted)
    {
        string name = entryName.TrimStart('.', '/');
        return string.Equals(name, wanted, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>xz / zstd / bz2：交给系统 tar.exe 解，Windows 自带的 bsdtar 认这些格式。</summary>
    private static byte[]? ReadViaSystemTar(byte[] data, string compression)
    {
        string ext = compression switch { "xz" => ".xz", "zst" => ".zst", "bz2" => ".bz2", _ => ".tar" };
        string tempDir = Path.Combine(Path.GetTempPath(), "iMag-deb");
        try
        {
            Directory.CreateDirectory(tempDir);
            string tarPath = Path.Combine(tempDir, Guid.NewGuid().ToString("N") + ".tar" + ext);
            string outPath = Path.Combine(tempDir, Guid.NewGuid().ToString("N") + ".control");
            File.WriteAllBytes(tarPath, data);

            foreach (var member in new[] { "control", "./control" })
            {
                if (RunTar(tarPath, member, outPath) && File.Exists(outPath))
                {
                    var bytes = File.ReadAllBytes(outPath);
                    try { File.Delete(outPath); } catch { }
                    try { File.Delete(tarPath); } catch { }
                    if (bytes.Length > 0) return bytes;
                }
            }

            try { File.Delete(tarPath); } catch { }
            return null;
        }
        catch { return null; }
    }

    private static bool RunTar(string tarPath, string member, string outPath)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "tar.exe"),
                Arguments = $"-xOf \"{tarPath}\" {member}",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };

            using var process = Process.Start(psi);
            if (process == null) return false;

            using var output = new FileStream(outPath, FileMode.Create, FileAccess.Write, FileShare.None);
            process.StandardOutput.BaseStream.CopyTo(output);
            output.Flush();

            if (!process.WaitForExit(8000))
            {
                try { process.Kill(true); } catch { }
                return false;
            }
            return process.ExitCode == 0;
        }
        catch { return false; }
    }

    /// <summary>解析 control 文本：`Key: Value`，续行以空格开头。</summary>
    public static void ParseControl(string text, DebPackageInfo info)
    {
        var fields = ParseFields(text);
        info.Package = Get(fields, "Package");
        info.Name = Get(fields, "Name");
        info.Version = Get(fields, "Version");
        info.Architecture = Get(fields, "Architecture");
        info.Depends = Get(fields, "Depends") ?? Get(fields, "Pre-Depends") ?? "";
        info.Section = Get(fields, "Section");
        info.Author = Get(fields, "Author") ?? Get(fields, "Maintainer") ?? "";
        info.Description = Get(fields, "Description");
    }

    private static string Get(Dictionary<string, string> fields, string key)
        => fields.TryGetValue(key, out var v) ? v : "";

    /// <summary>与 dpkg status 同一套语法，供插件列表复用。</summary>
    public static Dictionary<string, string> ParseFields(string text)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string? current = null;
        var value = new StringBuilder();

        foreach (var raw in (text ?? "").Replace("\r\n", "\n").Split('\n'))
        {
            if (raw.Length == 0) { Flush(); continue; }

            if (raw[0] == ' ' || raw[0] == '\t')
            {
                if (current != null)
                {
                    // Debian 的长描述第一行是摘要，后续空行用 " ." 表示
                    string line = raw.TrimStart(' ', '\t');
                    value.Append('\n').Append(line == "." ? "" : line);
                }
                continue;
            }

            Flush();

            int colon = raw.IndexOf(':');
            if (colon <= 0) continue;
            current = raw.Substring(0, colon).Trim();
            value.Clear();
            value.Append(raw.Substring(colon + 1).TrimStart());
        }
        Flush();

        void Flush()
        {
            if (current == null) return;
            result[current] = value.ToString().Trim();
            current = null;
        }

        return result;
    }
}
