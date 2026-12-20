using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using iMag.Pages;

namespace iMag.Services;

/// <summary>
/// 多任务：每个工具实例拥有独立的 Frame 与页面实例，可同时运行多个同类工具。
/// </summary>
public static class MultiTaskManager
{
    public sealed class Session
    {
        public string Id { get; } = Guid.NewGuid().ToString("N");
        public ToolDef Tool { get; init; } = default!;
        public string? Udid { get; init; }
        public string DisplayName { get; set; } = "";
        public Frame? Frame { get; set; }
    }

    public static ObservableCollection<Session> Sessions { get; } = new();
    public static Session? Current { get; private set; }

    /// <summary>保留字段：旧版单 Frame 切换用，现多 Frame 方案不再依赖，但工具页仍可安全读取。</summary>
    public static bool IsSwitching { get; set; }

    public static event Action? Changed;

    public static void OpenTool(ToolDef tool, string? udid)
    {
        // 兜底：开发者专用工具在未授权时不对任何入口开放（工具箱那边已经过滤过）
        if (tool.DeveloperOnly && !Helpers.DeveloperAccess.Allowed) return;

        int same = Sessions.Count(s => s.Tool.Id == tool.Id);
        var session = new Session
        {
            Tool = tool,
            Udid = udid,
            DisplayName = same == 0 ? tool.Title : $"{tool.Title} #{same + 1}"
        };

        // 每个实例独立 Frame + 独立页面实例，互不影响、可同时运行。
        // 注意：这里只创建 Frame，不立刻 Navigate —— 脱离可视树的 Frame 没有 XamlRoot，
        // 页面在无 XamlRoot 的环境下创建，很容易触发 XAML 层「invalid operation」(0x800F1000)。
        // 真正的导航由 MultiTaskPage.Refresh() 在把 Frame 挂进 HostGrid 之后调用 EnsureLoaded 完成。
        session.Frame = new Frame
        {
            // 不设这两个属性时，Frame 里的 Page 可能不被拉伸，页面高度会塌陷成内容高度
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch
        };

        Sessions.Add(session);
        Current = session;
        Changed?.Invoke();
    }

    /// <summary>
    /// 把工具页加载进 session 的 Frame —— 必须在 Frame 已挂进可视树之后调用。
    /// 重复调用安全（已有 Content 直接返回）。
    /// </summary>
    public static void EnsureLoaded(Session session)
    {
        var frame = session.Frame;
        if (frame == null || frame.Content != null) return;
        try
        {
            // 第三方插件工具页需要知道是哪个插件：传 PluginToolNavigation；内置工具保持传 UDID 字符串
            object? navParam = session.Tool.PluginId != null
                ? new PluginToolNavigation
                {
                    PluginId = session.Tool.PluginId,
                    ToolId = session.Tool.Id,
                    Udid = session.Udid,
                }
                : session.Udid;
            frame.Navigate(session.Tool.PageType, navParam);
            // 统一按接口置位：以前是逐个 is 判断，新加的工具页漏掉就会在返回时
            // 于自己的 Frame 里再压一层工具箱页（标题写着多任务、内容是工具箱）。
            if (frame.Content is IMultiTaskHosted hosted) hosted.IsMultiTaskHosted = true;
        }
        catch (Exception ex)
        {
            App.Log("打开工具失败（忽略）: " + ex);
            DiagTracer.Trace("MultiTask", $"工具页 {session.Tool.PageType.Name} 加载失败: {ex.Message}");
        }
    }

    public static void SwitchTo(Session session)
    {
        Current = session;
        Changed?.Invoke();
    }

    /// <summary>
    /// 关闭一个工具实例。返回 false 表示被拒绝 —— 目前只拦「下载任务」页：
    /// 还有任务在下载时不允许关闭，避免用户以为关掉就停了。
    /// </summary>
    public static bool Close(Session session)
    {
        if (session.Frame?.Content is DownloadManagerPage && DownloadManager.HasActiveTasks)
            return false;

        if (session.Frame?.Content is SyslogToolPage sp)
        {
            try { sp.StopFromHost(); } catch { }
        }
        Sessions.Remove(session);
        if (ReferenceEquals(Current, session))
            Current = Sessions.FirstOrDefault();
        Changed?.Invoke();
        return true;
    }

    public static void CloseCurrent()
    {
        if (Current != null) Close(Current);
    }

    /// <summary>清空所有实例；仍在下下载的任务页会被保留（返回 false 表示有被保留的）。</summary>
    public static bool CloseAll()
    {
        bool kept = false;
        for (int i = Sessions.Count - 1; i >= 0; i--)
        {
            var s = Sessions[i];
            if (s.Frame?.Content is DownloadManagerPage && DownloadManager.HasActiveTasks)
            {
                kept = true;
                continue;
            }
            if (s.Frame?.Content is SyslogToolPage sp) { try { sp.StopFromHost(); } catch { } }
            Sessions.RemoveAt(i);
        }

        if (!kept)
        {
            try { SyslogToolPage.StopAllInstances(); } catch { }
            Sessions.Clear();
        }

        if (Current == null || !Sessions.Contains(Current))
            Current = Sessions.FirstOrDefault();

        Changed?.Invoke();
        return !kept;
    }

    /// <summary>
    /// 关闭当前工具实例后回到该去的地方。
    /// 关掉的是最后一个工具时，多任务页已经没有内容可显示 —— 直接回工具箱；
    /// 还剩别的工具就留在多任务页继续切换。
    /// </summary>
    public static void CloseCurrentAndReturn()
    {
        var current = Current;
        if (current != null) Close(current);
        if (Sessions.Count == 0) ShowToolbox();
    }

    /// <summary>返回工具箱页（供工具页返回按钮与「最后一个工具被关闭」使用）。</summary>
    public static void ShowToolbox()
    {
        try
        {
            if (App.MainWindow is MainWindow mw) mw.ShowToolbox();
        }
        catch (Exception ex) { App.Log("返回工具箱失败（忽略）: " + ex.Message); }
    }

    /// <summary>关闭全部后台任务前的二次确认。</summary>
    public static async Task<bool> ConfirmCloseAllAsync(XamlRoot xamlRoot)
    {
        try
        {
            var dialog = new AppDialogContent
            {
                RequestedTheme = global::iMag.Helpers.ThemeHelper.DialogTheme(),
                Title = L.T("MultiTaskManager.Title.944dd26b", "关闭所有后台任务"),
                Content = L.T("MultiTaskManager.Content.1fe4245a", "确定要关闭所有已打开的工具吗？正在运行的日志会停止，未保存的内容会丢失。"),
                PrimaryButtonText = L.T("MultiTaskManager.PrimaryButtonText.0e99a5e6", "全部关闭"),
                CloseButtonText = L.T("ActivationDialog.CloseButtonText.002b540a", "取消"),
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = xamlRoot
            };
            return await dialog.ShowAsync() == ContentDialogResult.Primary;
        }
        catch (Exception ex)
        {
            App.Log("关闭全部任务确认框失败（忽略）: " + ex.Message);
            return false;
        }
    }
}
