using System;
using System.Collections.Generic;

namespace iMag.Services;

/// <summary>
/// 设备读取服务的抽象，方便后续做单元测试 / 替换实现
/// </summary>
public interface IDeviceService
{
    IReadOnlyList<DeviceInfo> GetDevices();

    /// <summary>
    /// 读取单台设备的完整详情（设备信息页展示用）。
    /// 内部使用 plist_to_xml 整树导出 + 托管侧解析，避免按节点 getter 类型不匹配导致的原生堆损坏。
    /// <paramref name="allowPair"/> = true 时，未配对会尝试让设备弹「信任此电脑」（自动流程只做一次）。
    /// <paramref name="progress"/> 不为空时，每完成一个阶段就在后台线程回调一次当前快照；
    /// 回调必须快速返回，不能直接碰 UI。
    /// <paramref name="fastTrust"/> = true 时走信任检查快速路径：未信任只读基础键、
    /// 已信任也不读诊断信息；真正进入设备信息页后再按默认方式完整读取。
    /// </summary>
    DeviceDetails? GetDeviceDetails(
        string udid,
        bool allowPair = true,
        Action<DeviceDetailsLoadStage, DeviceDetails>? progress = null,
        bool fastTrust = false);

    /// <summary>
    /// 仅判断当前是否有设备插入（只读 UDID 列表，不做握手/配对），用于门禁页与后台轮询的轻量探测。
    /// 比 GetDevices 便宜得多，避免后台反复创建 lockdown 会话导致原生堆损坏。
    /// </summary>
    bool HasAnyDevice();

    /// <summary>
    /// 读取「未信任设备」的精简信息（iOS 版本 / ECID / UDID / 序列号）。
    /// 使用不握手会话 —— 设备没点「信任此电脑」时也能拿到系统仍允许读的那部分基础键，
    /// 读不到的字段留「—」，绝不抛异常（精简模式必须能进入）。
    /// </summary>
    LimitedDeviceInfo GetLimitedInfo(string udid);

    /// <summary>通过 diagnostics_relay 重启设备（等待断开后执行）。</summary>
    void Restart(string udid);

    /// <summary>通过 diagnostics_relay 关机设备（等待断开后执行）。</summary>
    void Shutdown(string udid);
}
