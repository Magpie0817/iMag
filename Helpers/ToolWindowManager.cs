using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.Graphics;
using iMag.Pages;
using iMag.Services;

namespace iMag.Helpers;

/// <summary>
/// 把工具以「独立窗口」形态展现：不影响主应用操作；拖回主窗口重叠区域即吸附回去；
/// 关闭窗口（含分离态关闭）回调上层把工具重新放回工具箱列表。
/// </summary>
public static class ToolWindowManager
{
    public static void OpenDetached(ToolDef tool, Action<ToolDef> onReattach, Action<ToolDef> onClosed)
    {
        try
        {
            var win = new Window();
            win.Title = tool.Title;

            // 子窗口在鼠标释放处生成（GetCursorPos 返回物理像素，与 AppWindow 一致），
            // 而不是叠在主应用上。偏移一点让标题栏落在指针附近。
            try
            {
                GetCursorPos(out var cursor);
                win.AppWindow.MoveAndResize(new RectInt32(
                    Math.Max(0, cursor.X - 80),
                    Math.Max(0, cursor.Y - 20),
                    900, 600));
            }
            catch (Exception ex) { App.Log("设置分离窗口初始位置失败（忽略）: " + ex.Message); }

            var frame = new Frame();
            frame.Navigate(tool.PageType);
            if (frame.Content is SyslogToolPage sp)
            {
                sp.IsDetached = true;
                sp.HostWindow = win;
            }

            // 顶部拖动条：用于移动窗口；释放时若与主窗口重叠则吸附回去。
            // 颜色用 App 级画刷（AppChromeBrush / AppTextBrush），随主窗口深浅色实时同步。
            var dragBar = new Grid
            {
                Height = 36,
                Background = (SolidColorBrush)Application.Current.Resources["AppChromeBrush"],
                Padding = new Thickness(12, 0, 12, 0),
            };
            dragBar.Children.Add(new TextBlock
            {
                Text = tool.Title + "  ｜  拖回主窗口可吸附回去",
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = (SolidColorBrush)Application.Current.Resources["AppTextBrush"],
                FontSize = 13,
            });

            var root = new Grid();
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            Grid.SetRow(dragBar, 0);
            Grid.SetRow(frame, 1);
            root.Children.Add(dragBar);
            root.Children.Add(frame);
            win.Content = root;

            // 分离窗口深浅色与主窗口同步：根元素 RequestedTheme 跟随 AppSettings.Theme，
            // 其下所有 ThemeResource 自动按当前主题解析；AppChromeBrush/AppTextBrush 是全局画刷，
            // 主窗口切换主题时会一并更新，这里只负责让本窗口的 RequestedTheme 上下文跟上。
            ThemeHelper.SetRequestedTheme(root, AppSettings.Instance.Theme);
            void OnThemeChanged(object? s, PropertyChangedEventArgs e)
            {
                if (e?.PropertyName == nameof(AppSettings.Theme))
                    ThemeHelper.SetRequestedTheme(root, AppSettings.Instance.Theme);
            }
            AppSettings.Instance.PropertyChanged += OnThemeChanged;

            bool dragging = false;
            Point start = new();                       // 指针起点（Foundation.Point，用于计算位移增量）
            PointInt32 winStart = default;            // 窗口起点（AppWindow.Position 是 PointInt32）
            dragBar.PointerPressed += (s, e) =>
            {
                dragging = true;
                start = e.GetCurrentPoint(dragBar).Position;
                winStart = win.AppWindow.Position;
                try { dragBar.CapturePointer(e.Pointer); } catch { }
            };
            dragBar.PointerMoved += (s, e) =>
            {
                if (!dragging) return;
                var cur = e.GetCurrentPoint(dragBar).Position;
                int nx = (int)(winStart.X + (cur.X - start.X));
                int ny = (int)(winStart.Y + (cur.Y - start.Y));
                win.AppWindow.Move(new PointInt32(nx, ny));
            };
            dragBar.PointerReleased += (s, e) =>
            {
                if (!dragging) return;
                dragging = false;
                try { dragBar.ReleasePointerCapture(e.Pointer); } catch { }
                if (OverlapsMainWindow(win))
                {
                    onReattach?.Invoke(tool);   // 先回调（把工具放回列表）
                    // 延后到下一轮消息再关窗，避免在处理自身指针事件时关闭窗口
                    win.DispatcherQueue?.TryEnqueue(() => { try { win.Close(); } catch { } });
                }
            };
            dragBar.PointerCanceled += (_, _) => dragging = false;

            win.Closed += (_, _) =>
            {
                // 退订主题订阅，避免窗口关闭后残留引用
                AppSettings.Instance.PropertyChanged -= OnThemeChanged;
                onClosed?.Invoke(tool);
            };
            win.Activate();
        }
        catch (Exception ex)
        {
            App.Log("打开分离窗口失败（放回工具箱）: " + ex.Message);
            onClosed?.Invoke(tool);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT p);

    private static bool OverlapsMainWindow(Window win)
    {
        try
        {
            var main = App.MainWindow?.AppWindow;
            if (main == null) return false;
            var dr = new Rect(win.AppWindow.Position.X, win.AppWindow.Position.Y,
                win.AppWindow.Size.Width, win.AppWindow.Size.Height);
            var mr = new Rect(main.Position.X, main.Position.Y, main.Size.Width, main.Size.Height);
            // Windows.Foundation.Rect 没有 IntersectsWith，手动判断两矩形是否相交
            return !(dr.Right < mr.Left || dr.Left > mr.Right || dr.Bottom < mr.Top || dr.Top > mr.Bottom);
        }
        catch { return false; }
    }
}
