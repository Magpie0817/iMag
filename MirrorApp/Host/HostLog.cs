using System;
using System.IO;

namespace iMag.MirrorApp;

/// <summary>
/// 日志。与主程序写同一个文件（%LOCALAPPDATA%\iMag\diag.log），
/// 这样「主程序下载 → 启动投屏 → 投屏报错」是一条完整的时间线，排查时不用来回翻。
/// </summary>
internal static class HostLog
{
    private static readonly object Gate = new();

    public static string LogPath
        => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                        "iMag", "diag.log");

    public static void Write(string line)
    {
        string text = DateTime.Now.ToString("HH:mm:ss.fff ") + "[投屏程序] " + line + Environment.NewLine;
        lock (Gate)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
                File.AppendAllText(LogPath, text);
            }
            catch
            {
                try { File.AppendAllText(Path.Combine(Path.GetTempPath(), "iMag-mirror.log"), text); }
                catch { /* 写不进去就放弃，日志不能影响功能 */ }
            }
        }
    }
}
