using System;

namespace iMag.Services.DeviceSupport;

/// <summary>
/// 设备支持层的日志出口。
///
/// 这套代码被两个程序集共用：主程序（iMag，MSIX）与独立的投屏程序（iMag.Mirror，裸 exe）。
/// 两边写日志的去处不一样，所以这里只留一个委托，由各自的入口赋值，共享代码不直接引用宿主类型。
/// 不赋值时静默丢弃，不会因为缺日志就崩。
/// </summary>
public static class SupportLog
{
    /// <summary>写一行日志。由宿主在启动时赋值。</summary>
    public static Action<string>? Log;

    /// <summary>带分类的日志，格式与主程序的诊断日志一致。</summary>
    public static void Trace(string category, string message) => Write("[" + category + "] " + message);

    public static void Write(string line)
    {
        var sink = Log;
        if (sink == null) return;
        try { sink(line); } catch { /* 日志失败不能影响主流程 */ }
    }
}
