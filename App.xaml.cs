using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.Windows.AppLifecycle;
using System;
using System.IO;
using System.Linq;
using iMag.Services;
using iMag.Helpers;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Windows.ApplicationModel.Activation;

// To learn more about WinUI, the WinUI project structure,
// and more about our project templates, see: http://aka.ms/winui-project-info.

namespace iMag
{
    /// <summary>
    /// Provides application-specific behavior to supplement the default Application class.
    /// </summary>
    public partial class App : Application
    {
        // 诊断日志统一写到「用户\AppData\Local\iMag\diag.log」，不依赖包标识，
        // 方便直接定位（资源管理器地址栏输入 %LOCALAPPDATA%\iMag 即可）。
        private static readonly string LogDir =
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "iMag");
        private static readonly string LogPath = Path.Combine(LogDir, "diag.log");

        /// <summary>
        /// Initializes the singleton application object.  This is the first line of authored code
        /// executed, and as such is the logical equivalent of main() or WinMain().
        /// </summary>
        public App()
        {
            _startupWatch = System.Diagnostics.Stopwatch.StartNew();
            Log($"App.ctor 开始（+{_startupWatch.ElapsedMilliseconds} ms）");

            // 设备支持层（开发者镜像等）由主程序与独立的投屏程序共用，日志出口在这里接上
            iMag.Services.DeviceSupport.SupportLog.Log = Log;

            // 说明：这里**不**设置 Application.RequestedTheme。
            // WinUI 3 里在 InitializeComponent 之前动全局主题，会让 Application.Resources 的
            // 内部状态异常（实测 ContainsKey 逐个抛 COMException）。深浅色统一走
            // RootGrid.RequestedTheme，弹层（ContentDialog）各自显式设 RequestedTheme。

            // 关键顺序：先把所有异常兜底全部挂上，再 InitializeComponent ——
            // 否则 App.xaml / 静态资源解析失败时处理器尚未挂接，异常直冲自动生成的
            // Program.Main()，进程以 0xC000027B（stowed exception）静默退出且毫无日志。
            this.UnhandledException += App_UnhandledException;
            this.DebugSettings.XamlResourceReferenceFailed += (_, args) =>
                Log("XAML 资源引用失败: " + args.Message);
            AppDomain.CurrentDomain.UnhandledException += OnAppDomainUnhandled;
            System.Threading.Tasks.TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;

            // 首查异常钩子：VS 输出里的「引发的异常: System.IO.IOException」只有类型没有消息和堆栈。
            // 这里把所有经过 iMag 代码栈的异常（含被 catch 吞掉的）完整记录下来，
            // 用于定位“日志写不进”“XAML 资源失败”等真实原因。重入保护防递归爆栈。
            AppDomain.CurrentDomain.FirstChanceException += OnFirstChanceException;

            // 原生崩溃过滤器：抓 0xC0000374 / 0xC0000005 / 0xC000027B 等托管侧看不到的致命异常码
            InstallNativeCrashFilter();

            try
            {
                this.InitializeComponent();
                Log($"App.InitializeComponent 完成（+{_startupWatch.ElapsedMilliseconds} ms）");
                VerifyResources();     // 关键资源自检：缺了就补兜底，避免页面加载时抛 0x802B000A

                // 界面语言必须在这里定下来：页面构造时就会按 L.T 取文案，晚了就半中半英
                iMag.Services.L.Initialize();
                Log($"界面语言：{iMag.Services.L.Current}（+{_startupWatch.ElapsedMilliseconds} ms）");
            }
            catch (Exception ex)
            {
                Log("App.InitializeComponent 失败: " + ex);
                ReportCrash("App 初始化（App.xaml 解析）失败\n" + ex, "init");
                throw; // 已记录并弹窗，仍抛出让进程退出
            }
        }

        private static int _fcBusy;

        // 布局循环的频率统计：用于「界面彻底卡死时不要每帧弹一个框」
        private static DateTime _layoutFailFirst;
        private static int _layoutFailCount;
        private static void OnFirstChanceException(object? sender, System.Runtime.ExceptionServices.FirstChanceExceptionEventArgs e)
        {
            // 重入保护：记录日志本身再抛异常时直接放弃，避免无限递归
            if (Interlocked.Exchange(ref _fcBusy, 1) == 1) return;
            try
            {
                var ex = e.Exception;
                var st = ex.StackTrace ?? "";

                // 取消类异常是**预期控制流**：切页、轮询刷新都会 Cancel 掉在途的 HTTP 请求，
                // 每次都会以 TaskCanceledException 的形式走一遍首查异常。记下来只会把日志刷满，
                // 真正要看的那条反而被埋掉（诊断日志里一屏都是它）。
                if (ex is OperationCanceledException) return;

                // 只记录栈里带 iMag 代码帧的异常，避免框架内部海量首查异常刷爆日志
                if (st.Contains("iMag."))
                    Log("[首查异常] " + ex.GetType().FullName + " (HResult=0x" +
                        ex.HResult.ToString("X8") + "): " + ex.Message + "\n" + st);
            }
            catch { }
            finally { Interlocked.Exchange(ref _fcBusy, 0); }
        }

        private void App_UnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e)
        {
            // 关键：标记为“已处理”，避免 WinUI 把未处理异常包装成 0xC000027B（stowed exception）
            // 直接终止整个进程（表现为“iMag.exe 已退出，返回值为 3221226107”）。
            e.Handled = true;

            bool layoutFailure = IsLayoutFailure(e.Exception);
            var detail = DescribeEnvironment() + DescribeUiStateOfWindow() +
                         BuildCrashDetail(DescribeException(e.Exception, "UI 线程未处理异常"));
            Log("=== " + detail + " ===");

            // 布局循环如果每一帧都复现（界面已经被彻底卡死），一次一个模态框会把窗口堵死。
            // 60 秒内超过 3 次就只写日志与上报，不再弹框。
            bool popup = true;
            if (layoutFailure)
            {
                var now = DateTime.UtcNow;
                if (_layoutFailFirst == default || (now - _layoutFailFirst).TotalSeconds > 60)
                {
                    _layoutFailFirst = now;
                    _layoutFailCount = 0;
                }
                _layoutFailCount++;
                popup = _layoutFailCount <= 3;
                if (!popup) Log($"布局循环 60 秒内第 {_layoutFailCount} 次，已静默（只写日志）");
            }

            ReportCrash(detail, "ui", popup: popup);

            // ★ 崩溃之后必须把界面拉回来，否则「透明度」永久失效：
            //   异常被打断的那一次布局之后，WinUI 不再重排根元素；而这类异常几乎都发生在
            //   弹层里，弹层开着时系统一定会摘掉窗口的亚克力 target，弹层又因为异常没能
            //   正常关闭 → Closed 不触发 → 材质没人补挂。两条叠加就是「一块纯黑/纯白」。
            //   细节见 MainWindow.RecoverAfterUiFailure 的注释。
            TryRecoverUi(closeDialogs: layoutFailure);
        }

        /// <summary>判断是否为「布局循环」类致命异常（0x802B0014）。</summary>
        private static bool IsLayoutFailure(Exception? ex)
        {
            for (var cur = ex; cur != null; cur = cur.InnerException)
            {
                if (cur is Microsoft.UI.Xaml.LayoutCycleException) return true;
                if (cur.HResult == unchecked((int)0x802B0014)) return true;
                if (cur.GetType().Name.Contains("LayoutCycle", StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        /// <summary>取主窗口的界面状态快照（拿不到就返回空串）。</summary>
        private static string DescribeUiStateOfWindow()
        {
            try
            {
                if (MainWindow is MainWindow mw) return mw.DescribeUiState();
            }
            catch { }
            return string.Empty;
        }

        /// <summary>
        /// 崩完把界面拉回可用状态：重排根布局 + 补挂背景材质。
        /// 必须排到 UI 队列里做 —— 现在正处在异常抛出的调用栈里（甚至可能是布局过程中），
        /// 这时直接 UpdateLayout 会重入布局、再抛一次同样的异常。
        /// </summary>
        private static void TryRecoverUi(bool closeDialogs)
        {
            try
            {
                if (MainWindow is not MainWindow mw) return;
                mw.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
                {
                    try { mw.RecoverAfterUiFailure(closeDialogs); }
                    catch (Exception ex) { Log("崩溃自愈失败（忽略）: " + ex.Message); }
                });
            }
            catch (Exception ex) { Log("排入崩溃自愈失败（忽略）: " + ex.Message); }
        }

        /// <summary>
        /// 附上运行日志（diag.log）的最后若干行。这与 <see cref="WithDiagTail"/> 是两份不同的内容：
        /// 那边是设备 / 上报流程的过程追踪，这里是「页面切换、材质、主题、导航」这些
        /// 真正能看出「崩在哪一步」的普通日志。
        /// </summary>
        private static string WithLogTail(string detail, int take = 60)
        {
            try
            {
                string[] lines;
                lock (LogGate) lines = _logRing.ToArray();
                if (lines.Length == 0) return detail;

                int start = Math.Max(0, lines.Length - take);
                var sb = new System.Text.StringBuilder(detail);
                sb.AppendLine();
                sb.AppendLine(L.F("App.F.5d69bc01", "---- 运行日志尾部（共 {0} 行，取最后 {1} 行）----", "", lines.Length, lines.Length - start));
                for (int i = start; i < lines.Length; i++) sb.AppendLine(lines[i]);
                return sb.ToString();
            }
            catch { return detail; }
        }

        /// <summary>崩溃报告的固定拼装顺序：环境 → 界面状态 → 异常链 → 过程追踪 → 运行日志。</summary>
        private static string BuildCrashDetail(string detail, int diagTake = 40)
            => WithLogTail(WithDiagTail(detail, diagTake));

        /// <summary>
        /// 在崩溃详情后面附上诊断日志的尾部若干行 —— WinUI 的 COMException 经常只给出
        /// 一个 HResult（消息/堆栈全空），此时「崩溃前最后做了什么」才是唯一线索。
        /// </summary>
        private static string WithDiagTail(string detail, int take = 40)        {
            try
            {
                var snap = DiagTracer.Snapshot();
                if (snap == null || snap.Count == 0) return detail;
                int start = Math.Max(0, snap.Count - take);
                var sb = new System.Text.StringBuilder(detail);
                sb.AppendLine();
                sb.AppendLine(L.F("App.F.121b8f36", "---- 诊断日志尾部（共 {0} 行，取最后 {1} 行）----", "", snap.Count, snap.Count - start));
                for (int i = start; i < snap.Count; i++) sb.AppendLine(snap[i]);
                return sb.ToString();
            }
            catch { return detail; }
        }

        /// <summary>
        /// 关键资源自检。
        ///
        /// <c>XamlParseException / 0x802B000A</c> 最常见的成因就是 <c>{StaticResource}</c> / <c>{ThemeResource}</c>
        /// 引用了不存在的键。App.xaml 里的自定义画刷一旦缺失，任何用到它的页面都会在加载时崩掉，
        /// 且报错信息只有"无法找到与此错误代码关联的文本"。这里在启动时先核对一遍：
        /// 缺了就补一个中性色的等价物，保证界面还能起来。
        /// </summary>
        private static void VerifyResources()
        {
            (string Key, Microsoft.UI.Xaml.Media.Brush Fallback)[] required =
            {
                ("AppChromeBrush",    new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(255, 0xF3, 0xF3, 0xF3))),
                ("AppAccentBrush",    new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(255, 0x00, 0x78, 0xD4))),
                ("AppTextBrush",      new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(255, 0x1B, 0x1B, 0x1B))),
                ("GateAcrylicBrush",  new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(255, 0xF5, 0xF5, 0xF5))),
            };

            bool warned = false;
            foreach (var (key, fallback) in required)
            {
                try
                {
                    // ResourceDictionary.ContainsKey 在 WinUI 3 上会抛 COMException（本机实测 4 个 key
                    // 全都抛），这种失败只说明"查不了"，不代表资源缺失 —— 绝不能因此写入兜底画刷，
                    // 那会把 App.xaml 里的共享实例替换掉，主题动画就失效了。
                    if (Current?.Resources != null && !Current.Resources.ContainsKey(key))
                    {
                        Log("资源自检：缺少 " + key + "（已用兜底画刷补上）");
                        Current.Resources[key] = fallback;
                    }
                }
                catch (Exception ex)
                {
                    if (!warned)
                    {
                        warned = true;
                        Log("资源自检不可用（忽略，不影响运行）: " + ex.GetType().Name + " " + ex.Message);
                    }
                }
            }
        }

        /// <summary>
        /// 崩溃现场的环境信息。
        ///
        /// 排查「本地编译能跑、商店包一启动就崩」这类问题时，光看异常本身往往一无所获
        /// （<c>XamlParseException</c> 的 Message 只会是「无法找到与此错误代码关联的文本」）。
        /// 真正能定位的是：这是 MSIX 包还是未打包进程、包版本是多少、系统与位数 ——
        /// 例如 Release 打包若开了 IL 裁剪，Debug 却不会，只能靠这些上下文区分。
        /// </summary>
        private static string DescribeEnvironment()
        {
            try
            {
                var sb = new System.Text.StringBuilder();
                sb.AppendLine("---- 运行环境 ----");
                try { sb.AppendLine("程序版本: " + BuildVersion.Version); } catch { }
                // 版本号来自嵌入资源 VersionInfo.txt；万一某个包没带着它（BuildVersion 返回「未知」），
                // 至少还能靠程序集版本和安装位置认出是哪一个包。
                try
                {
                    var asm = System.Reflection.Assembly.GetExecutingAssembly();
                    sb.AppendLine("程序集版本: " + (asm.GetName().Version?.ToString() ?? "?"));
                    var loc = asm.Location;
                    if (!string.IsNullOrEmpty(loc)) sb.AppendLine("程序位置: " + loc);
                }
                catch { }
                try
                {
                    var id = Windows.ApplicationModel.Package.Current.Id;
                    sb.AppendLine("部署方式: MSIX 包");
                    sb.AppendLine("包标识: " + id.Name + " " + id.Version.Major + "." + id.Version.Minor +
                                  "." + id.Version.Build + "." + id.Version.Revision);
                }
                catch { sb.AppendLine("部署方式: 未打包（unpackaged）"); }
                sb.AppendLine("系统: " + Environment.OSVersion.VersionString +
                              (Environment.Is64BitProcess ? "  x64 进程" : "  x86 进程"));
                sb.AppendLine();
                return sb.ToString();
            }
            catch { return string.Empty; }
        }

        /// <summary>
        /// 递归展开异常链（含 InnerException、HResult、类型、消息、堆栈），
        /// 用于把 0x802B000A 这类“泛化、无资源名”的 XAML 解析错误，
        /// 尽量还原成可定位的具体信息（具体缺哪个资源/哪一行）。
        /// </summary>
        private static string DescribeException(Exception? ex, string title)
        {
            var sb = new System.Text.StringBuilder();
            sb.AppendLine(title);
            int depth = 0;
            for (var cur = ex; cur != null; cur = cur.InnerException)
            {
                sb.AppendLine("HResult=0x" + (cur.HResult != 0 ? cur.HResult.ToString("X8") : "0"));
                sb.AppendLine("类型: " + cur.GetType().FullName);
                sb.AppendLine("消息: " + cur.Message);
                // WinUI 3 的 XamlParseException 不带行号/列号（那是 UWP 版才有的属性），
                // Message 也往往只有一句通用文案 —— 这里补一条最可能的排查方向。
                if (cur is Microsoft.UI.Xaml.Markup.XamlParseException)
                    sb.AppendLine("提示: XAML 解析失败。若只有商店包（Release）复现、本地 Debug 正常，" +
                                  "优先检查 PublishTrimmed 是否被打开，WinUI 3 不支持 IL 裁剪。");
                // XamlParseException 常把出错 XAML 行/列塞在堆栈首行
                if (!string.IsNullOrWhiteSpace(cur.StackTrace))
                    sb.AppendLine("堆栈: " + cur.StackTrace.Trim());
                if (++depth >= 6) { sb.AppendLine("…(异常链过深，已截断)"); break; }
                sb.AppendLine("---- 内部异常 ----");
            }
            return sb.ToString().TrimEnd();
        }

        private static void OnAppDomainUnhandled(object? sender, System.UnhandledExceptionEventArgs e)
        {
            var detail = BuildCrashDetail(DescribeException(e.ExceptionObject as Exception, "AppDomain 未处理异常（进程即将终止）"));
            Log("=== " + detail + " ===");
            ReportCrash(detail, "appdomain");
        }

        private static void OnUnobservedTaskException(object? sender, System.Threading.Tasks.UnobservedTaskExceptionEventArgs e)
        {
            // 未观察的 Task 异常（典型：后台心跳 / 上报请求断网）**不会**终止进程，
            // 但以前这里同样弹了一个模态错误框，用户看到的就是「又崩了」——
            // 而且这个回调常常跑在终结器线程上，模态框还会把那个线程挂住。
            // 现在只记日志 + 上报，界面照常。
            var detail = WithLogTail(DescribeException(e.Exception, "未观察的 Task 异常"), 30);
            Log("=== " + detail + " ===");
            e.SetObserved();
            ReportCrash(detail, "task", popup: false);
        }

        // ---- 原生未处理异常过滤器 ----
        // 0xC0000374（堆损坏）/ 0xC0000005（访问冲突）等原生致命崩溃，托管处理器
        // （App.UnhandledException / AppDomain）完全收不到；JIT 弹窗只报
        // “An unhandled win32 exception occurred”。这里在进程终止前把异常代码记录下来，
        // 用于区分「托管异常」与「libimobiledevice / WinUI 原生层崩溃」。
        private static readonly TopLevelExceptionFilter NativeFilterDelegate = NativeFilterImpl;

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr SetUnhandledExceptionFilter(IntPtr lpTopLevelExceptionFilter);

        private delegate IntPtr TopLevelExceptionFilter(ref EXCEPTION_POINTERS info);

        [StructLayout(LayoutKind.Sequential)]
        private struct EXCEPTION_POINTERS { public IntPtr ExceptionRecord; public IntPtr ContextRecord; }

        private static void InstallNativeCrashFilter()
        {
            try
            {
                // 委托保存在静态字段防 GC 回收；返回旧过滤器不保留（诊断用，不拦截流程）
                SetUnhandledExceptionFilter(Marshal.GetFunctionPointerForDelegate(NativeFilterDelegate));
                Log("原生崩溃过滤器已安装");
            }
            catch (Exception ex) { Log("安装原生崩溃过滤器失败: " + ex.Message); }
        }

        private static IntPtr NativeFilterImpl(ref EXCEPTION_POINTERS info)
        {
            try
            {
                uint code = 0;
                IntPtr addr = IntPtr.Zero;
                if (info.ExceptionRecord != IntPtr.Zero)
                {
                    code = (uint)Marshal.ReadInt32(info.ExceptionRecord);                 // EXCEPTION_RECORD.ExceptionCode
                    addr = Marshal.ReadIntPtr(info.ExceptionRecord, IntPtr.Size * 2);     // ExceptionAddress（x64: 偏移 16）
                }
                Log("=== 原生未处理异常（托管处理器未收到）===");
                Log("ExceptionCode=0x" + code.ToString("X8") +
                    "  Address=0x" + addr.ToString("X") +
                    (code == 0xC0000374 ? "  ← 堆损坏（多为 libimobiledevice 原生调用写坏内存）"
                     : code == 0xC0000005 ? "  ← 访问冲突"
                     : code == 0xC000027B ? "  ← WinUI stowed exception"
                     : ""));
                ReportCrash("原生未处理异常  ExceptionCode=0x" + code.ToString("X8") +
                            "  Address=0x" + addr.ToString("X") +
                            "\n（托管处理器未收到该异常，多半为原生层崩溃：libimobiledevice / WinUI / 显卡驱动）", "native", upload: false);
            }
            catch { }
            return 1; // EXCEPTION_EXECUTE_HANDLER：放行让进程按原流程终止
        }

        /// <summary>
        /// 崩溃上报：把崩溃细节直接写到多个候选位置
        /// （桌面 → %LOCALAPPDATA%\iMag → %TEMP%），直到某一处成功为止；
        /// 然后把同样的内容（截断）直接显示在 Win32 弹窗里 ——
        /// 即便所有文件写入都失败（如 diag.log 写不进），截图弹窗也能拿到完整信息。
        /// 同时触发 <see cref="CrashReporter"/> 把崩溃日志写入本地队列并尝试上传到服务器
        /// （下次启动时还会补传离线/崩溃瞬间未上传成功的部分）。
        /// </summary>
        private static void ReportCrash(string detail, string? kind = null, bool upload = true, bool popup = true)
        {
            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");

            // 异步上报到崩溃日志服务（不阻塞当前崩溃处理流程；内部已吞掉所有异常）。
            // 原生崩溃过滤器处于进程即将终止的非法上下文，禁止在此访问 WinRT（ApplicationData 等），
            // 故该路径 upload:false，只保留本地文件 + 弹窗，由用户手动发送。
            // ★ 未同意隐私政策时同样只写本地文件：同意之前不上传任何东西。
            if (upload)
            {
                bool consented = false;
                try { consented = AppSettings.Instance.PrivacyAccepted; } catch { }
                if (consented) _ = CrashReporter.ReportAsync(detail, kind);
            }

            string? okPath = null;
            string? lastErr = null;
            var candidates = new[]
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Desktop), $"iMag-crash-{stamp}.log"),
                Path.Combine(LogDir, $"crash-{stamp}.log"),
                Path.Combine(Path.GetTempPath(), $"iMag-crash-{stamp}.log"),
            };
            foreach (var p in candidates)
            {
                try
                {
                    var dir = Path.GetDirectoryName(p);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    File.WriteAllText(p, detail);
                    okPath = p;
                    break;
                }
                catch (Exception wex) { lastErr = wex.Message; }
            }

            try
            {
                if (!popup) return;
                var head = okPath != null
                    ? "崩溃报告已写入:\n" + okPath
                    : "崩溃报告所有写入位置均失败!\n" + (lastErr ?? "");
                // 弹窗直接显示完整异常（类型/HResult/堆栈），最多 1200 字，超出截断
                var shown = detail.Length > 1200 ? detail.Substring(0, 1200) + " …(完整内容见崩溃报告文件)" : detail;
                MessageBoxW(IntPtr.Zero, head + "\n\n" + shown, "iMag 诊断", 0x10 /*MB_ICONERROR*/);
            }
            catch { }
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);

        /// <summary>待处理的分享码：窗口还没建好时先存着，建好后立刻消费。</summary>
        private static System.Diagnostics.Stopwatch _startupWatch = System.Diagnostics.Stopwatch.StartNew();

    private static string? _pendingProtocolCode;

        /// <summary>
        /// Invoked when the application is launched.
        /// </summary>
        /// <param name="args">Details about the launch request and process.</param>
        protected override void OnLaunched(Microsoft.UI.Xaml.LaunchActivatedEventArgs args)
        {
            Log($"--- 应用启动 OnLaunched 进入（+{_startupWatch.ElapsedMilliseconds} ms）---");

            // 单实例：任何启动方式（普通启动 / imag:// 协议）都先找/注册主实例；
            // 已有实例在跑时把这次激活交给它并退出，避免多开窗口 / 多个托盘图标。
            var activation = TryGetActivationArguments();
            _pendingProtocolCode = ExtractProtocolCode(activation);
            if (!PrepareInstance(activation))
            {
                // 已经把激活交给已在运行的实例，本次进程没有窗口，直接退出
                Environment.Exit(0);
                return;
            }

            // 启动即尝试补传上次遗留的崩溃日志（离线 / 崩溃瞬间未上传成功的部分）。
            // fire-and-forget：网络慢也不阻塞启动。
            // 政策版本变了但还没确认时先不传 —— 与设备轮询一致，确认后再由 StartupTasks 接手。
            if (!PolicyConsent.Blocking) _ = CrashReporter.FlushPendingAsync();
            // 系统通知（新设备连接 / 点击回到主窗口）：必须早于任何一次推送
            AppNotifier.Init();
            // 恢复上次的登录状态（token 在 PasswordVault，用户快照在 LocalSettings）
            AccountService.Instance.Init();
            // iBoot → iOS 对照表：先读本地缓存（纯文件读取，离线可用），
            // 联网刷新在 StartupTasksAsync 里做（受隐私政策 / 封禁 / 网络闸门约束）。
            IbootMapService.LoadCache();
            try
            {
                Log($"OnLaunched: 即将 new MainWindow()（+{_startupWatch.ElapsedMilliseconds} ms）");
                m_window = new MainWindow();
                Log($"OnLaunched: MainWindow 构造完成（+{_startupWatch.ElapsedMilliseconds} ms）");
                m_window!.Activate();
                MainWindow = m_window;
                Log($"OnLaunched: Activate 完成（+{_startupWatch.ElapsedMilliseconds} ms）");

                // 协议链接启动的：窗口建好后立刻把分享码送进去
                if (_pendingProtocolCode is { Length: 6 } pending)
                {
                    _pendingProtocolCode = null;
                    HandleProtocolCode(pending);
                }

                // 联网界面要按本机网络状态切「需要Internet连接」占位：订阅一次系统通知
                NetworkState.Start();

                // 启动时尝试下载数据线图片（若已配置 URL）。下载失败 / 未配置则保持矢量电缆回退，
                // 由 ConnectionGatePage 在图片就绪时自动换用。
                _ = TryDownloadCableImageAsync();
            }
            catch (Exception ex)
            {
                Log("OnLaunched 失败:\n" + ex);
                ReportCrash(DescribeEnvironment() + "OnLaunched 启动失败\n" + ex, "launch");
            }
        }

        /// <summary>
        /// 取本次启动的激活参数。未打包运行（没有包身份）时这个 API 会抛异常，
        /// 这里吞掉并返回 null —— 协议注册本来就只对打包版有效。
        /// </summary>
        private static AppActivationArguments? TryGetActivationArguments()
        {
            try { return AppInstance.GetCurrent().GetActivatedEventArgs(); }
            catch (Exception ex)
            {
                Log("读取激活参数失败（忽略）: " + ex.Message);
                return null;
            }
        }

        private const string InstanceMutexName = @"Local\iMarth.iMag-iOS.SingleInstance";
        private const string ActivationSignalName = @"Local\iMarth.iMag-iOS.Activate";
        private static Mutex? _instanceMutex;
        private static EventWaitHandle? _activationSignal;

        /// <summary>
        /// 单实例：普通启动 / 协议链接 / 再次双击图标都只保留一个主实例。
        /// 新进程把激活交给主实例后退出，由主实例前置窗口。
        /// </summary>
        private static bool PrepareInstance(AppActivationArguments? activation)
        {
            try
            {
                var primary = AppInstance.FindOrRegisterForKey("iMag-primary");
                if (primary.IsCurrent)
                {
                    // AppInstance 已保证同一包只启动一个主实例；互斥量再兜一层，
                    // 防止不同版本/不同启动入口同时留在后台。
                    if (!AcquireSingleInstanceMutex())
                    {
                        Log("单实例互斥量已被占用，退出本次启动");
                        SignalPrimaryForeground();
                        return false;
                    }
                    primary.Activated += OnPrimaryActivated;
                    StartActivationListener();
                    return true;
                }

                Log("检测到已运行的 iMag，转交激活并退出本次启动");
                if (activation != null)
                {
                    using var done = new ManualResetEventSlim(false);
                    _ = primary.RedirectActivationToAsync(activation).AsTask()
                        .ContinueWith(_ => done.Set(), TaskScheduler.Default);
                    done.Wait(TimeSpan.FromSeconds(4));
                }
                // 重定向是主路径；事件信号作为兜底，保证已有窗口一定被带到前台。
                SignalPrimaryForeground();
                return false;
            }
            catch (Exception ex)
            {
                Log("AppInstance 单实例处理失败: " + ex.Message);
                if (AcquireSingleInstanceMutex())
                {
                    Log("单实例改用互斥量兜底，继续启动");
                    StartActivationListener();
                    return true;
                }
                SignalPrimaryForeground();
                Log("iMag 已在运行（互斥量占用），退出本次启动");
                return false;
            }
        }

        /// <summary>互斥量兜底，兼容 AppInstance 不可用 / 未打包运行的情况。</summary>
        private static bool AcquireSingleInstanceMutex()
        {
            try
            {
                if (_instanceMutex != null) return true;
                var mutex = new Mutex(true, InstanceMutexName, out bool createdNew);
                if (!createdNew)
                {
                    mutex.Dispose();
                    return false;
                }
                _instanceMutex = mutex;
                return true;
            }
            catch (Exception ex)
            {
                Log("单实例互斥量不可用（忽略）: " + ex.Message);
                return true;
            }
        }

        /// <summary>主实例挂一个命名事件监听；后续启动的进程可以据此要求前置窗口。</summary>
        private static void StartActivationListener()
        {
            if (_activationSignal != null) return;
            try
            {
                var signal = new EventWaitHandle(false, EventResetMode.AutoReset, ActivationSignalName);
                _activationSignal = signal;
                _ = Task.Run(() =>
                {
                    try
                    {
                        while (signal.WaitOne()) RequestMainWindowForeground();
                    }
                    catch (Exception ex) { Log("单实例前置监听异常: " + ex.Message); }
                });
            }
            catch (Exception ex)
            {
                Log("单实例前置事件创建失败（忽略）: " + ex.Message);
            }
        }

        /// <summary>非主实例退出前通知主实例把自己带到前台。</summary>
        private static void SignalPrimaryForeground()
        {
            try
            {
                using var signal = EventWaitHandle.OpenExisting(ActivationSignalName);
                signal.Set();
            }
            catch (Exception ex) { Log("通知已有实例前置失败（忽略）: " + ex.Message); }
        }

        /// <summary>把已经在运行的主窗口带到前台（可能从托盘/最小化状态恢复）。</summary>
        private static void RequestMainWindowForeground()
        {
            try
            {
                var window = MainWindow;
                if (window == null) return;   // 主实例还在启动，OnLaunched 随后会显示窗口
                if (window.DispatcherQueue.HasThreadAccess)
                    BringMainWindowToFront();
                else
                    window.DispatcherQueue.TryEnqueue(() => BringMainWindowToFront());
            }
            catch (Exception ex) { Log("前置主窗口失败（忽略）: " + ex.Message); }
        }

        private static void BringMainWindowToFront()
        {
            try
            {
                if (MainWindow is MainWindow mw) mw.ShowFromTray();
                else MainWindow?.Activate();
            }
            catch (Exception ex) { Log("前置主窗口失败（忽略）: " + ex.Message); }
        }

        /// <summary>主实例收到被重定向过来的激活（回调不保证在 UI 线程）。</summary>
        private static void OnPrimaryActivated(object? sender, AppActivationArguments args)
        {
            RequestMainWindowForeground();
            string? code = ExtractProtocolCode(args);
            if (code != null) DispatchProtocolCode(code);
        }

        private static string? ExtractProtocolCode(AppActivationArguments? args)
        {
            try
            {
                if (args == null || args.Kind != ExtendedActivationKind.Protocol) return null;
                return ParseShareCode((args.Data as ProtocolActivatedEventArgs)?.Uri);
            }
            catch (Exception ex)
            {
                Log("解析协议链接失败: " + ex.Message);
                return null;
            }
        }

        /// <summary>
        /// 解析 imag://check?code=XXXXXX。只认 6 位字母数字，
        /// 其余一律忽略 —— 链接可能被聊天软件改写，宁可让用户手动输入。
        /// </summary>
        public static string? ParseShareCode(Uri? uri)
        {
            if (uri == null) return null;
            try
            {
                if (!string.Equals(uri.Scheme, "imag", StringComparison.OrdinalIgnoreCase)) return null;

                var query = uri.Query;
                if (string.IsNullOrEmpty(query)) return null;

                foreach (var pair in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
                {
                    int eq = pair.IndexOf('=');
                    if (eq <= 0) continue;
                    if (!pair[..eq].Equals("code", StringComparison.OrdinalIgnoreCase)) continue;

                    var value = Uri.UnescapeDataString(pair[(eq + 1)..]).Trim().ToUpperInvariant();
                    if (value.Length == 6 && value.All(char.IsLetterOrDigit)) return value;
                }
            }
            catch (Exception ex)
            {
                Log("解析分享码失败: " + ex.Message);
            }
            return null;
        }

        private static void DispatchProtocolCode(string code)
        {
            try
            {
                var window = MainWindow;
                if (window == null) { _pendingProtocolCode = code; return; }

                if (window.DispatcherQueue.HasThreadAccess) HandleProtocolCode(code);
                else window.DispatcherQueue.TryEnqueue(() => HandleProtocolCode(code));
            }
            catch (Exception ex) { Log("分发协议链接失败: " + ex.Message); }
        }

        private static void HandleProtocolCode(string code)
        {
            try
            {
                // 政策没确认时整个应用处于阻断态，分享链接也不能绕过去看报告
                if (PolicyConsent.Blocking)
                {
                    Log("政策未确认，忽略分享链接");
                    return;
                }

                if (MainWindow is not MainWindow mw) { _pendingProtocolCode = code; return; }
                mw.Activate();
                mw.OpenCloudCheck(code);
            }
            catch (Exception ex) { Log("打开分享链接失败: " + ex.Message); }
        }

        /// <summary>
        /// 数据线图片地址。留空（默认）则使用 XAML 矢量绘制的数据线（始终可见，不依赖外网）。
        /// 若填入一个 PNG 直链，应用会在启动后异步下载并缓存到 LocalCacheFolder；
        /// 下载成功则用图片替换矢量绘制，失败 / 超时自动回退到矢量。
        /// 例如：https://你的图床/lightning-cable.png
        /// </summary>
        public const string CableImageUrl = "";

        public const string CableImageFileName = "cable.png";

        /// <summary>下载完成后的本地路径；为 null 表示尚未下载或下载失败（用矢量回退）。</summary>
        public static string? CableImagePath { get; private set; }

        /// <summary>数据线图片下载完成时触发，供引导页在就绪后换用图片。</summary>
        public static event Action? CableImageReady;

        private static async Task TryDownloadCableImageAsync()
        {
            if (string.IsNullOrWhiteSpace(CableImageUrl)) return;
            try
            {
                var folder = Windows.Storage.ApplicationData.Current.LocalCacheFolder.Path;
                var path = Path.Combine(folder, CableImageFileName);
                if (File.Exists(path))
                {
                    CableImagePath = path;
                    CableImageReady?.Invoke();
                    return;
                }
                using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
                ClientInfo.Apply(client);
                var bytes = await client.GetByteArrayAsync(CableImageUrl).ConfigureAwait(false);
                await File.WriteAllBytesAsync(path, bytes).ConfigureAwait(false);
                CableImagePath = path;
                CableImageReady?.Invoke();
            }
            catch (Exception ex)
            {
                Log("数据线图片下载失败，使用矢量回退: " + ex.Message);
                CableImagePath = null;
            }
        }

        /// <summary>
        /// 追加一行诊断日志：写入 %LOCALAPPDATA%\iMag\diag.log（固定路径，易查找）；
        /// 同时输出到 Debug（VS 输出窗口可见 “[iMag]” 前缀行）。写失败则退回临时目录。
        /// </summary>
        // 日志会被 UI 线程、设备轮询线程、通知回调同时写入；
        // File.AppendAllText 并发时会抛「文件被占用」，异常被吞掉就等于日志凭空消失。
        private static readonly object LogGate = new();

        // 最近若干行运行日志的内存副本（环形）。崩溃报告要带「崩之前最后做了什么」——
        // 以前只带 DiagTracer 的尾部，而 DiagTracer 只记设备/上报流程，
        // 页面切换、材质、主题这些全在 diag.log 里，崩溃文件里一个字都看不到。
        private const int LogRingSize = 240;
        private static readonly System.Collections.Generic.Queue<string> _logRing = new();

        public static void Log(string line)
        {
            var text = DateTime.Now.ToString("HH:mm:ss.fff ") + line + Environment.NewLine;
            System.Diagnostics.Debug.WriteLine("[iMag] " + line);
            lock (LogGate)
            {
                try
                {
                    _logRing.Enqueue(text.TrimEnd());
                    while (_logRing.Count > LogRingSize) _logRing.Dequeue();
                }
                catch { }
                try
                {
                    Directory.CreateDirectory(LogDir);
                    File.AppendAllText(LogPath, text);
                }
                catch
                {
                    try
                    {
                        File.AppendAllText(Path.Combine(Path.GetTempPath(), "iMag-diag.log"), text);
                    }
                    catch { /* 连临时目录都写不进就只能放弃了 */ }
                }
            }
        }

        private Window? m_window;

        /// <summary>主窗口引用，供工具箱「拖出窗口分离 / 拖回吸附」做跨窗口边界判断。</summary>
        public static Window? MainWindow { get; private set; }

        // ---- 全局选中设备 ----
        // 边栏设备选择器与「设备信息」页共用同一份选中状态：任一处切换后，
        // 应用管理 / 刷机 / 工具箱 / 设备信息 等所有页面都即时以该设备为准。
        // 在主线程（UI 线程）触发，订阅者可直接操作 UI，无需自行回到 UI 线程。

        /// <summary>当前全局选中的设备 UDID（null 表示尚未选定 / 未连接设备）。</summary>
        public static string? SelectedDeviceUdid { get; private set; }

        /// <summary>
        /// 当前全局选中设备的实际链路（USB / Wi-Fi）。
        /// 同一台设备拔掉数据线后仍在（Wi-Fi 同步），UDID 不变但这里会变成 Wi-Fi。
        /// </summary>
        public static DeviceConnectionKind SelectedDeviceConnection { get; private set; } = DeviceConnectionKind.Usb;

        /// <summary>
        /// 当前选中的是不是 Wi-Fi（无线）设备。
        /// Wi-Fi 链路只允许「查看设备信息」：应用管理 / 刷机 / 工具箱等一律不可用，
        /// 判断统一走这里，避免各页面各写一套。
        /// </summary>
        public static bool SelectedDeviceIsWireless =>
            !string.IsNullOrEmpty(SelectedDeviceUdid) &&
            SelectedDeviceConnection == DeviceConnectionKind.Network;

        /// <summary>全局选中设备发生变化时触发。</summary>
        public static event Action? SelectedDeviceChanged;

        /// <summary>
        /// 当前选中设备是否已激活（null 表示还没读到）。
        /// 未激活的设备没有可用的应用列表与相册，边栏据此收起应用管理 / 数据管理。
        /// </summary>
        public static bool? SelectedDeviceActivated { get; private set; }

        /// <summary>选中设备的激活状态被读到时触发。</summary>
        public static event Action? SelectedDeviceActivationChanged;

        /// <summary>记录激活状态；与当前值相同则不变也不触发事件。</summary>
        public static void SetSelectedDeviceActivated(bool? activated)
        {
            if (SelectedDeviceActivated == activated) return;
            SelectedDeviceActivated = activated;
            SelectedDeviceActivationChanged?.Invoke();
        }

        /// <summary>同一台设备的连接方式在 USB / Wi-Fi 之间切换时触发（UDID 不变）。</summary>
        public static event Action? SelectedDeviceConnectionChanged;

        /// <summary>设置全局选中设备；值与当前相同则不变也不触发事件。</summary>
        public static void SetSelectedDevice(string? udid)
        {
            // 连接方式随手一起更新：调用方拿到设备时枚举结果一定是最新的
            var conn = string.IsNullOrEmpty(udid)
                ? DeviceConnectionKind.Usb
                : DeviceEnumerator.KindOf(udid);

            bool udidChanged = SelectedDeviceUdid != udid;
            bool connChanged = SelectedDeviceConnection != conn;
            if (!udidChanged && !connChanged) return;

            SelectedDeviceUdid = udid;
            SelectedDeviceConnection = conn;
            // 换了设备，激活状态一律先清空：新设备读到之前不拿上一台的结论收边栏
            if (udidChanged) SelectedDeviceActivated = null;

            if (udidChanged) SelectedDeviceChanged?.Invoke();
            // UDID 没变、只是拔了线（USB → Wi-Fi）时，也要让界面重新收窄可用功能
            if (connChanged) SelectedDeviceConnectionChanged?.Invoke();
        }

        /// <summary>
        /// 重新读取当前选中设备的连接方式（UDID 不变）。
        /// 轮询/刷新设备列表后调用：<see cref="DeviceEnumerator"/> 刚更新过枚举结果。
        /// </summary>
        public static void RefreshSelectedDeviceConnection()
        {
            if (string.IsNullOrEmpty(SelectedDeviceUdid)) return;

            var conn = DeviceEnumerator.KindOf(SelectedDeviceUdid);
            if (SelectedDeviceConnection == conn) return;

            SelectedDeviceConnection = conn;
            SelectedDeviceConnectionChanged?.Invoke();
        }
    }
}
