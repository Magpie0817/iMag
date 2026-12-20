using System;

namespace iMag.Services;

/// <summary>
/// DFU 模式退出步骤。DFU 下不能像恢复模式那样由软件直接重启，
/// 不同机型的按键组合也不一样；这里按 ProductType 生成对应提示。
/// </summary>
public static class DfuExitGuide
{
    public static string Build(string? productType)
    {
        string pt = (productType ?? "").Trim();

        if (pt.StartsWith("iPhone", StringComparison.OrdinalIgnoreCase))
        {
            int major = Major(pt, "iPhone");
            if (major == 9)
            {
                return "若要退出“DFU模式”，请同时按住设备的“音量减”键和“开机”键不要松开，" +
                       "直到设备屏幕出现“白色苹果”标志即可。";
            }

            if (major >= 10)
            {
                return "若要退出“DFU模式”，请先按一下设备的“音量加”键，再按一下“音量减”键，" +
                       "然后按住“开机”键不要松开，直到设备屏幕出现“白色苹果”标志即可。";
            }

            return "若要退出“DFU模式”，请同时按住设备的“主屏幕按钮”和“开机”键不要松开，" +
                   "直到设备屏幕出现“白色苹果”标志即可。";
        }

        if (pt.StartsWith("iPad", StringComparison.OrdinalIgnoreCase))
        {
            int major = Major(pt, "iPad");
            bool noHomeButton = major == 8 || major >= 13;
            if (noHomeButton)
            {
                return "若要退出“DFU模式”，请先按一下设备的“音量加”键，再按一下“音量减”键，" +
                       "然后按住“顶部按钮”不要松开，直到设备屏幕出现“白色苹果”标志即可。";
            }

            return "若要退出“DFU模式”，请同时按住设备的“主屏幕按钮”和“顶部按钮”不要松开，" +
                   "直到设备屏幕出现“白色苹果”标志即可。";
        }

        if (pt.StartsWith("iPod", StringComparison.OrdinalIgnoreCase))
        {
            return "若要退出“DFU模式”，请同时按住设备的“主屏幕按钮”和“开机”键不要松开，" +
                   "直到设备屏幕出现“白色苹果”标志即可。";
        }

        return "若要退出“DFU模式”，请按设备对应的按键组合强制重启：" +
               "带主屏幕按钮的机型按住主屏幕按钮 + 开机键；" +
               "iPhone 7 按住音量减 + 开机键；" +
               "iPhone 8 及更新机型先按音量加、再按音量减，然后按住开机键。";
    }

    private static int Major(string productType, string prefix)
    {
        if (!productType.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return 0;
        string rest = productType[prefix.Length..];
        int comma = rest.IndexOf(',');
        string majorText = comma >= 0 ? rest[..comma] : rest;
        return int.TryParse(majorText, out int major) ? major : 0;
    }
}
