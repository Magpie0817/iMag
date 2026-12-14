using System;
using Windows.Networking.Connectivity;

namespace iMag.Services;

/// <summary>
/// 本机是否真的能上 Internet。
///
/// 用 Windows 的连接配置文件判断，而不是 ping 某个域名：不额外产生流量，
/// 也不受代理 / hosts 影响；判断失败时一律**当在线**处理 —— 宁可让请求自己失败，
/// 也不要把功能误锁成「需要Internet连接」。
/// </summary>
public static class NetworkState
{
    /// <summary>在线状态变化（已在 UI 线程触发）。</summary>
    public static event Action? Changed;

    private static bool _started;

    /// <summary>当前是否有 Internet 连接。</summary>
    public static bool Online
    {
        get
        {
            try
            {
                var profile = NetworkInformation.GetInternetConnectionProfile();
                return profile != null
                    && profile.GetNetworkConnectivityLevel() == NetworkConnectivityLevel.InternetAccess;
            }
            catch
            {
                return true;
            }
        }
    }

    /// <summary>启动时挂一次系统通知。重复调用安全。</summary>
    public static void Start()
    {
        if (_started) return;
        _started = true;
        try
        {
            NetworkInformation.NetworkStatusChanged += OnStatusChanged;
        }
        catch (Exception ex)
        {
            App.Log("订阅网络状态失败（忽略）: " + ex.Message);
        }
    }

    /// <summary>主动通知一次（用于刚打开页面时手动刷新）。</summary>
    public static void Notify() => Raise();

    private static void OnStatusChanged(object sender)
    {
        // 系统回调在后台线程：界面切换必须回 UI 线程
        try
        {
            var queue = App.MainWindow?.DispatcherQueue;
            if (queue == null) { Raise(); return; }
            queue.TryEnqueue(Raise);
        }
        catch { Raise(); }
    }

    private static void Raise()
    {
        try { Changed?.Invoke(); }
        catch (Exception ex) { App.Log("网络状态回调异常（忽略）: " + ex.Message); }
    }
}
