using System;
using System.Collections.Generic;
using System.Threading;

namespace iMag.Services;

public interface IAppService
{
    IReadOnlyList<AppInfo> GetApps(string udid);
    void Uninstall(string udid, string bundleId);
    /// <summary>
    /// 设备侧图标兜底：iTunes Lookup API 取不到图标（企业 / 自签 / 未上架应用）时，
    /// 依次尝试 sbservices 的 get_icon_pngdata 与 HouseArrest + AFC 读包内 AppIcon*.png。
    /// cacheTag 传应用版本号：版本一变缓存文件名就变，升级后不会继续用老图。
    /// 取不到返回 null（调用方回退占位图标）。
    /// </summary>
    byte[]? GetIconFromDevice(string? udid, string? bundleId, string? cacheTag = null);

    /// <summary>
    /// 批量取设备侧图标（应用管理页专用）：**一次设备会话**取完所有应用，
    /// 而不是每个应用重开一次会话。内部带失败短路与时间预算，
    /// 某条链路在当前固件上不可用时会立刻放弃，不会让页面等上几分钟。
    /// onIcon 在后台线程逐张回调；返回最终没取到图标的 bundleId（可再走在线兜底）。
    /// </summary>
    IReadOnlyList<string> FetchIcons(string? udid,
                                     IReadOnlyList<IconRequest> requests,
                                     Action<string, byte[]> onIcon,
                                     CancellationToken ct = default);
}
