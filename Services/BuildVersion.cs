using System;
using System.IO;
using System.Reflection;

namespace iMag;

/// <summary>
/// 运行时读取编译期生成的版本信息（嵌入资源 VersionInfo.txt，内容为 yy.MM.dd(编译次数)）。
/// 编译次数由 MSBuild 在每次编译时自增，与程序打开次数无关。
/// </summary>
public static class BuildVersion
{
    public static string Version
    {
        get
        {
            try
            {
                var asm = Assembly.GetExecutingAssembly();
                using var stream = asm.GetManifestResourceStream("iMag.VersionInfo.txt");
                if (stream == null) return "未知";
                using var reader = new StreamReader(stream);
                return reader.ReadToEnd().Trim();
            }
            catch
            {
                return "未知";
            }
        }
    }

    /// <summary>编译日期部分（yy.MM.dd）。</summary>
    public static string Date => Version.Length >= 8 ? Version.Substring(0, 8) : Version;

    /// <summary>编译时间部分（HH:mm:ss），由编译期写入嵌入资源 iMag.BuildTime.txt。</summary>
    public static string BuildTime
    {
        get
        {
            try
            {
                var asm = Assembly.GetExecutingAssembly();
                using var stream = asm.GetManifestResourceStream("iMag.BuildTime.txt");
                if (stream == null) return "未知";
                using var reader = new StreamReader(stream);
                return reader.ReadToEnd().Trim();
            }
            catch
            {
                return "未知";
            }
        }
    }
}
