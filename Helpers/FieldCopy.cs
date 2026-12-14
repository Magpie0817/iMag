using iMag.Services;
using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace iMag.Helpers;

/// <summary>
/// 信息网格里「复制一行」的统一实现。
///
/// 交互约定：**双击复制值，单击保留各行原有的动作**（ECID 切换十进制 / 十六进制、
/// 「电池信息」跳转等）。这样一来复制不需要右键，也不会和单击抢事件。
///
/// 复制后必须 <c>Clipboard.Flush()</c>：WinUI 的 Clipboard 是延迟读取的，
/// 进程退出或剪贴板服务提前释放时内容会丢（贴出来是空的）。
/// </summary>
internal static class FieldCopy
{
    /// <summary>把值写进剪贴板；成功返回 true。失败只进日志，不打断界面。</summary>
    public static bool Copy(string? text)
    {
        if (string.IsNullOrEmpty(text) || text == "—") return false;
        try
        {
            var dp = new Windows.ApplicationModel.DataTransfer.DataPackage();
            dp.SetText(text!);
            Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(dp);
            Windows.ApplicationModel.DataTransfer.Clipboard.Flush();
            return true;
        }
        catch (Exception ex)
        {
            App.Log("复制字段值失败（忽略）: " + ex.Message);
            return false;
        }
    }

    /// <summary>复制并在该行上方浮一个「已复制」提示，1 秒后自动消失。</summary>
    public static void CopyWithHint(FrameworkElement? anchor, string? text)
    {
        if (!Copy(text)) return;
        ShowHint(anchor);
    }

    /// <summary>
    /// 用 ToolTip 当轻提示：它不抢焦点、不进焦点环、也能在指针不动时程序化弹出。
    /// 用完立刻把工具提示摘掉，否则下次悬停还会弹出「已复制」。
    /// </summary>
    private static void ShowHint(FrameworkElement? anchor)
    {
        if (anchor == null) return;
        try
        {
            var tip = new ToolTip
            {
                Content = L.T("FieldCopy.Content.18c7875f", "已复制"),
                Placement = Microsoft.UI.Xaml.Controls.Primitives.PlacementMode.Top,
            };
            ToolTipService.SetToolTip(anchor, tip);
            tip.IsOpen = true;

            var timer = anchor.DispatcherQueue.CreateTimer();
            timer.Interval = TimeSpan.FromMilliseconds(1000);
            timer.IsRepeating = false;
            timer.Tick += (_, _) =>
            {
                try { tip.IsOpen = false; } catch { }
                try { ToolTipService.SetToolTip(anchor, null); } catch { }
            };
            timer.Start();
        }
        catch (Exception ex) { App.Log("显示复制提示失败（忽略）: " + ex.Message); }
    }
}
