using System;
using System.Runtime.InteropServices;

namespace iMag.Helpers;

/// <summary>
/// 保证当前 UI 线程上存在一个「WinRT 版」的 Windows.System.DispatcherQueue。
///
/// 为什么必须有它：<c>DesktopAcrylicController.AddSystemBackdropTarget</c> 的文档写着
/// 「必须在具有 DispatcherQueue 的线程上调用」，而且这里说的是
/// <c>Windows.System.DispatcherQueue</c>（CoreMessaging 那套），**不是**
/// <c>Microsoft.UI.Dispatching.DispatcherQueue</c>（WinUI 3 自己的）。
/// 缺了它有两种失败形态：
///   ① 抛 0x80070005 “Must have a Windows.System.DispatcherQueue on the current thread”；
///   ② 更阴的一种 —— 不抛异常，直接返回 false，亚克力静默不生效，
///      窗口背景退化成「无材质 = 主题纯色」（浅色纯白 / 深色纯黑），
///      表现就是「透明度滑块怎么拉都是不透的纯色」。
/// 这个 helper 就是微软官方 Mica/Acrylic 示例里的 WindowsSystemDispatcherQueueHelper。
/// </summary>
internal static class WindowsSystemDispatcherQueueHelper
{
    // 必须保活：控制器一旦被 GC，线程上的 DispatcherQueue 会被销毁。
    private static object? _controller;

    /// <summary>在当前线程创建（或复用）WinRT DispatcherQueue。失败静默忽略。</summary>
    public static void Ensure()
    {
        try
        {
            if (Windows.System.DispatcherQueue.GetForCurrentThread() != null) return;
            if (_controller != null) return;

            var options = new DispatcherQueueOptions
            {
                dwSize = Marshal.SizeOf<DispatcherQueueOptions>(),
                threadType = 2,      // DQTYPE_THREAD_CURRENT
                apartmentType = 2,   // DQTAT_COM_STA
            };
            object? controller = null;
            CreateDispatcherQueueController(options, ref controller);
            _controller = controller;
        }
        catch
        {
            // 创建不出来也不影响主流程：上层会按「材质不可用」走 DWM 兜底。
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DispatcherQueueOptions
    {
        public int dwSize;
        public int threadType;
        public int apartmentType;
    }

    [DllImport("CoreMessaging.dll")]
    private static extern int CreateDispatcherQueueController(
        DispatcherQueueOptions options,
        [In, Out, MarshalAs(UnmanagedType.IUnknown)] ref object? dispatcherQueueController);
}
