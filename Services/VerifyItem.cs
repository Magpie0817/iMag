using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using System;

namespace iMag.Services;

/// <summary>
/// 验机报告中的一行：检测项目 / 出厂值 / 读出值 / 检测结果。
/// 出厂值取自服务器首次验机记录（历史基线）；有基线且可比对时用「一致 / 异常」判定，
/// 没有基线但读到了值记「正常」，读不到记「未获取」。
/// </summary>
public sealed class VerifyItem
{
    public string Label { get; }
    public string FactoryValue { get; }   // 出厂值（取自服务器基线；无则「—」）
    public string ReadValue { get; }      // 读出值（设备侧读取；读不到显示「—」）
    public string Result { get; }         // 检测结果文案：一致 / 异常 / 正常 / 未获取
    public string IconGlyph { get; }      // 对勾 / 叉号字形
    public Brush ResultBrush { get; }     // 结果文字与图标颜色
    public Visibility IconVisibility { get; }
    public Visibility UnreadVisibility { get; }

    public VerifyItem(string label, string? readValue, string? factoryValue = null, bool maskSensitive = false)
    {
        Label = label;

        var readRaw = string.IsNullOrWhiteSpace(readValue) ? null : readValue!.Trim();
        var facRaw = string.IsNullOrWhiteSpace(factoryValue) ? null : factoryValue!.Trim();

        // 掩码只作用于显示：一致 / 异常的判定必须用原值，
        // 否则两边都糊掉、长度一不同就会被判成「异常」。
        bool mask = maskSensitive && Helpers.SensitiveMask.IsSensitive(label);
        FactoryValue = facRaw == null ? "—"
            : (mask ? Helpers.SensitiveMask.Mask(facRaw) : facRaw);
        ReadValue = readRaw == null ? "—"
            : (mask ? Helpers.SensitiveMask.Mask(readRaw) : readRaw);

        bool ok = readRaw != null;
        if (!ok)
        {
            // 设备侧读不到该值（iOS 限制，如部件串号）
            Result = "未获取";
            IconGlyph = "\uE73E";
            IconVisibility = Visibility.Collapsed;
            UnreadVisibility = Visibility.Visible;
            ResultBrush = new SolidColorBrush(ColorHelper.FromArgb(255, 150, 150, 150));
        }
        else if (facRaw == null)
        {
            // 有读出值，但无出厂值可比对（如派生值 / 基线未收录字段）。
            // 报告里不出现「已读取」这种过程词：读到了且没有相反证据就是「正常」，
            // 读不到才是「未获取」，与基线不一致才是「异常」。
            Result = "正常";
            IconGlyph = "\uE73E";
            IconVisibility = Visibility.Visible;
            UnreadVisibility = Visibility.Collapsed;
            ResultBrush = new SolidColorBrush(ColorHelper.FromArgb(255, 16, 124, 16));
        }
        else
        {
            // 出厂值 vs 读出值
            bool same = string.Equals(readRaw, facRaw, StringComparison.OrdinalIgnoreCase);
            Result = same ? "一致" : "异常";
            IconGlyph = same ? "\uE73E" : "\uE711";   // CheckMark : Cancel
            IconVisibility = Visibility.Visible;
            UnreadVisibility = Visibility.Collapsed;
            ResultBrush = new SolidColorBrush(same
                ? ColorHelper.FromArgb(255, 16, 124, 16)    // 绿 #107C10
                : ColorHelper.FromArgb(255, 196, 43, 28));  // 红 #C42B1C
        }
    }
}
