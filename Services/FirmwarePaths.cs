using System;
using System.IO;

namespace iMag.Services;

/// <summary>
/// 固件保存目录解析：用户自定义优先；留空时自动选（有 D 盘用 D，否则 C）。
/// </summary>
public static class FirmwarePaths
{
    /// <summary>默认保存目录：D:\iMag\Firmware（无 D 盘则 C:\iMag\Firmware）。</summary>
    public static string DefaultDownloadDir
    {
        get
        {
            foreach (var root in new[] { @"D:\", @"C:\" })
            {
                try
                {
                    if (Directory.Exists(root))
                        return Path.Combine(root, "iMag", "Firmware");
                }
                catch { }
            }
            try
            {
                return Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "iMag", "Firmware");
            }
            catch
            {
                return Path.Combine(AppContext.BaseDirectory, "Firmware");
            }
        }
    }

    /// <summary>实际使用的保存目录（自定义 > 自动），确保目录存在。</summary>
    public static string DownloadDir
    {
        get
        {
            var dir = (AppSettings.Instance.FirmwareDir ?? "").Trim();
            if (string.IsNullOrWhiteSpace(dir)) dir = DefaultDownloadDir;

            try { Directory.CreateDirectory(dir); } catch { }
            return dir;
        }
    }


}
