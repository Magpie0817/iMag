using System;
using System.Threading.Tasks;

namespace iMag.Services;

/// <summary>
/// 运行环境信息：区分「Microsoft Store 打包版」与「未打包 exe」。
/// Store 版的更新由商店统一管理，不再使用自建更新 / 下载安装逻辑。
/// </summary>
public static class AppEnvironment
{
    private static bool? _isPackaged;

    /// <summary>true = 以 MSIX 打包身份运行（商店 / 侧载包）；false = 未打包 exe。</summary>
    public static bool IsPackaged
    {
        get
        {
            if (_isPackaged.HasValue) return _isPackaged.Value;
            try
            {
                // 未打包进程访问 Package.Current 会抛异常；能取到 Id 即说明有包身份
                _ = Windows.ApplicationModel.Package.Current.Id.Name;
                _isPackaged = true;
            }
            catch
            {
                _isPackaged = false;
            }
            return _isPackaged.Value;
        }
    }

    /// <summary>商店产品 ID（Partner Center 里的 12 位 Store ID）。</summary>
    public const string StoreProductId = "9ND90XBQ8GHB";

    /// <summary>商店网页地址：系统没有 Store 客户端（LTSC / 精简版）时退回浏览器打开。</summary>
    public const string StoreWebUrl = "https://apps.microsoft.com/detail/9ND90XBQ8GHB";

    /// <summary>
    /// 打开本应用在 Microsoft Store 的页面。
    /// 先调 <c>ms-windows-store://</c> 协议直接落到「更新」按钮所在的详情页；
    /// 没有商店客户端时（LaunchUriAsync 返回 false 或抛异常）改用 https 链接。
    /// </summary>
    public static async Task OpenStorePageAsync()
    {
        if (!string.IsNullOrWhiteSpace(StoreProductId))
        {
            try
            {
                var deepLink = new Uri("ms-windows-store://pdp/?ProductId=" + StoreProductId);
                if (await Windows.System.Launcher.LaunchUriAsync(deepLink)) return;
                App.Log("打开 Microsoft Store 协议失败，改用网页链接");
            }
            catch (Exception ex)
            {
                App.Log("打开 Microsoft Store 失败（改用网页链接）: " + ex.Message);
            }
        }

        try
        {
            await Windows.System.Launcher.LaunchUriAsync(new Uri(StoreWebUrl));
        }
        catch (Exception ex)
        {
            App.Log("打开 Microsoft Store 网页失败（忽略）: " + ex.Message);
        }
    }
}
