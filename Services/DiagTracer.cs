using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.UI.Dispatching;

namespace iMag.Services;

/// <summary>
/// 轻量原始过程追踪器：用于开发者模式「原始诊断输出」页。
/// 在设备信息 / 基带 / 验机等关键流程里埋点，把每一步的原始过程（URL、抓取长度、映射、期望值、
/// 异常等）按时间戳追加到环形缓冲，供 DevRawOutputPage 实时展示并复制。
/// 始终开启（开销极低），与是否打开诊断页无关；上限 4000 行防内存膨胀。
/// </summary>
public static class DiagTracer
{
    private static readonly object _gate = new();
    private static readonly List<string> _store = new();
    private static DispatcherQueue? _ui;
    public static event Action? Changed;

    public static void Init(DispatcherQueue ui) => _ui = ui;

    public static void Trace(string category, string message)
    {
        string line = $"[{DateTime.Now:HH:mm:ss.fff}] [{category}] {message}";
        lock (_gate)
        {
            _store.Add(line);
            if (_store.Count > 4000)
                _store.RemoveRange(0, _store.Count - 4000);
        }

        // ★ 必须落盘。以前只写内存环形缓冲，只有开发者模式那个页面能看到 ——
        //   于是「图标取不到」「AFC 通道失败」这类问题在 diag.log 里一条痕迹都没有，
        //   只能靠猜。
        //
        //   注意不要图省事去调 App.Log：那会把这些高频埋点（设备轮询每秒两条）
        //   塞进崩溃报告专用的 240 行环形缓冲，把「崩溃前最后做了什么」的页面
        //   切换记录全冲掉。这里自己追加到同一份 diag.log，格式也保持一致。
        AppendToFile($"[{category}] {message}");

        // 通过主窗口 UI 线程回调，保证订阅者（诊断页）在 UI 线程更新集合
        if (_ui != null)
            _ui.TryEnqueue(() => Changed?.Invoke());
    }

    private static readonly object _fileGate = new();

    private static void AppendToFile(string text)
    {
        try
        {
            string dir = System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "iMag");
            System.IO.Directory.CreateDirectory(dir);
            string line = DateTime.Now.ToString("HH:mm:ss.fff ") + text + Environment.NewLine;
            lock (_fileGate)
                System.IO.File.AppendAllText(System.IO.Path.Combine(dir, "diag.log"), line);
        }
        catch { /* 写不进去就算了，内存缓冲里还有 */ }
    }

    public static IReadOnlyList<string> Snapshot()
    {
        lock (_gate) return _store.ToArray();
    }

    public static void Clear()
    {
        lock (_gate) _store.Clear();
        if (_ui != null) _ui.TryEnqueue(() => Changed?.Invoke());
    }
}
