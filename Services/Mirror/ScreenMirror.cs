using iMag.Services.DeviceSupport;
using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using iMobileDevice;
using iMobileDevice.iDevice;
using iMobileDevice.Screenshotr;

namespace iMag.Services.Mirror;

/// <summary>建立截图会话失败的原因，决定界面下一步提示什么。</summary>
public enum MirrorOpenFailure
{
    None = 0,
    /// <summary>设备不在了（没插、没信任、刚断开）：等一会儿重试就行。</summary>
    DeviceGone,
    /// <summary>本机没有开发者镜像文件：要用户指定，光重试没用。</summary>
    NeedDeveloperImage,
    /// <summary>有镜像但版本和设备系统对不上：换成对应版本的镜像才有用。</summary>
    ImageMismatch,
    /// <summary>设备没有提供截图服务，或镜像与系统版本不匹配：重试也没用。</summary>
    ServiceUnavailable,
}

/// <summary>
/// 一次截图会话建立尝试的结果。Detail 只进日志，界面只看 Failure 与两个版本号。
/// </summary>
public sealed class MirrorOpenInfo
{
    public MirrorOpenFailure Failure { get; set; } = MirrorOpenFailure.ServiceUnavailable;
    public string Detail { get; set; } = "";
    /// <summary>设备系统版本，如 8.3（读不到就是 null）。</summary>
    public string? DeviceVersion { get; set; }
    /// <summary>本机镜像路径里带的版本，如 14.7.1。</summary>
    public string? ImageVersion { get; set; }
}

/// <summary>
/// 实时屏幕会话：一次 start_service，之后循环取帧。
///
/// 走的是设备的截图服务（com.apple.mobile.screenshotr），不是 QuickTime 投屏协议。
/// 为什么不用 QuickTime：那条路在 Windows 上要么替换 Apple 的 USB 驱动（会顶掉 iTunes /
/// 设备服务），要么根本不通；截图服务则是 lockdownd 正常发布的服务，已信任设备都能用。
/// 代价有两个：每帧都要设备端编码一张 PNG，实测 6 到 12 fps；而且它属于开发者服务，
/// 设备必须先挂载与系统版本一致的开发者镜像（见 <see cref="DeveloperImage"/>），
/// 没挂时 lockdownd 直接拒绝启动，库把这个拒绝统一报成 -256。
/// </summary>
public sealed class ScreenMirrorSession : IDisposable
{
    private iDeviceHandle? _device;
    private ScreenshotrClientHandle? _client;
    private bool _disposed;

    private ScreenMirrorSession(iDeviceHandle device, ScreenshotrClientHandle client)
    {
        _device = device;
        _client = client;
    }

    /// <summary>
    /// 建立截图会话。失败返回 null，info 里带失败原因（给日志看，界面不要显示原文）
    /// 与可选的版本信息，界面据此给出下一步该做什么。
    ///
    /// 截图服务是开发者服务：设备没挂载开发者镜像时 lockdownd 直接拒绝启动，
    /// 库把这个拒绝统一报成 -256（看不出真实原因），所以失败后会先补挂一次再重试。
    /// </summary>
    public static ScreenMirrorSession? Open(string udid, MirrorOpenInfo info)
    {
        NativeGate.EnsureLoaded();
        lock (NativeGate.Gate)
        {
            iDeviceHandle? device = null;
            ScreenshotrClientHandle? client = null;
            bool handedOver = false;
            try
            {
                try
                {
                    device = DeviceEnumerator.Open(udid);
                }
                catch (Exception ex)
                {
                    info.Detail = "打开设备失败: " + ex.Message;
                    info.Failure = MirrorOpenFailure.DeviceGone;
                    return null;
                }

                var api = LibiMobileDevice.Instance.Screenshotr;
                var err = api.screenshotr_client_start_service(device, out client, "iMag");
                if (err == ScreenshotrError.Success && client != null)
                {
                    SupportLog.Trace("投屏", "截图会话已建立（com.apple.mobile.screenshotr）");
                    handedOver = true;
                    return new ScreenMirrorSession(device, client);
                }

                info.Detail = $"start_service 返回 {(int)err}";
                try { client?.Dispose(); } catch { }
                client = null;

                // 服务没起来最常见的两种原因：没挂开发者镜像，或镜像与系统版本不符。
                // 先按缓存挂一次（多数情况是本次运行已经挂过），不行再强制重挂 ——
                // 设备重启会让镜像掉，而我们这边还记着已挂，只有强制那一次能纠正过来。
                var mount = DeveloperImage.EnsureMounted(udid);
                info.DeviceVersion = mount.DeviceVersion;
                info.ImageVersion = mount.ImageVersion;

                if (mount.FromCache)
                {
                    var cachedRetry = api.screenshotr_client_start_service(device, out client, "iMag");
                    if (cachedRetry == ScreenshotrError.Success && client != null)
                    {
                        SupportLog.Trace("投屏", "截图会话已建立（开发者镜像在本次运行中已挂载）");
                        handedOver = true;
                        return new ScreenMirrorSession(device, client);
                    }
                    try { client?.Dispose(); } catch { }
                    client = null;
                    mount = DeveloperImage.EnsureMounted(udid, force: true);
                    info.DeviceVersion = mount.DeviceVersion;
                    info.ImageVersion = mount.ImageVersion;
                }

                if (mount.Ok)
                {
                    var retry = api.screenshotr_client_start_service(device, out client, "iMag");
                    if (retry == ScreenshotrError.Success && client != null)
                    {
                        SupportLog.Trace("投屏", "挂载开发者镜像后截图会话已建立");
                        handedOver = true;
                        return new ScreenMirrorSession(device, client);
                    }
                    info.Detail += $"；挂载镜像（{mount.Detail}）后仍返回 {(int)retry}";
                    try { client?.Dispose(); } catch { }
                    client = null;
                    info.Failure = MirrorOpenFailure.ServiceUnavailable;
                }
                else
                {
                    info.Detail += "；" + mount.Detail;
                    info.Failure = mount.Outcome switch
                    {
                        DevImageOutcome.NoImage => MirrorOpenFailure.NeedDeveloperImage,
                        DevImageOutcome.Mismatch => MirrorOpenFailure.ImageMismatch,
                        _ => MirrorOpenFailure.ServiceUnavailable,
                    };
                }

                SupportLog.Write("实时屏幕：打开截图会话失败，" + info.Detail);
                return null;
            }
            catch (Exception ex)
            {
                info.Detail = ex.GetType().Name + ": " + ex.Message;
                SupportLog.Write("实时屏幕：打开截图会话异常，" + info.Detail);
                return null;
            }
            finally
            {
                if (!handedOver)
                {
                    try { client?.Dispose(); } catch { }
                    try { device?.Dispose(); } catch { }
                }
            }
        }
    }

    /// <summary>
    /// 取一帧原始字节。会阻塞，必须在后台线程调用。
    /// 失败时返回 null，detail 进日志。
    /// </summary>
    public byte[]? GrabRaw(out long elapsedMs, out string detail)
    {
        elapsedMs = 0;
        detail = "";

        var sw = Stopwatch.StartNew();
        NativeGate.EnsureLoaded();
        lock (NativeGate.Gate)
        {
            if (_disposed || _client == null)
            {
                detail = "会话已关闭";
                return null;
            }

            IntPtr ptr = IntPtr.Zero;
            try
            {
                var api = LibiMobileDevice.Instance.Screenshotr;
                ulong size = 0;
                var err = api.screenshotr_take_screenshot(_client, ref ptr, ref size);
                if (err != ScreenshotrError.Success)
                {
                    detail = $"take_screenshot 返回 {(int)err}";
                    return null;
                }

                if (ptr == IntPtr.Zero || size == 0)
                {
                    detail = "设备返回空画面";
                    return null;
                }

                // 单帧上限：4K 的 PNG 也就几 MB，超过 64 MB 说明长度字段不可信
                if (size > 64UL * 1024 * 1024)
                {
                    detail = $"画面长度异常（{size} 字节）";
                    return null;
                }

                var buf = new byte[(int)size];
                Marshal.Copy(ptr, buf, 0, buf.Length);
                elapsedMs = sw.ElapsedMilliseconds;
                return buf;
            }
            catch (Exception ex)
            {
                detail = ex.GetType().Name + ": " + ex.Message;
                return null;
            }
            finally
            {
                // 这块内存是原生侧 malloc 的，必须用自己的 free 还回去
                if (ptr != IntPtr.Zero)
                {
                    try { LibiMobileDevice.Instance.Screenshotr.screenshotr_screenshot_free(ptr); } catch { }
                }
            }
        }
    }


    public void Dispose()
    {
        NativeGate.EnsureLoaded();
        lock (NativeGate.Gate)
        {
            if (_disposed) return;
            _disposed = true;
            try { _client?.Dispose(); } catch { }
            try { _device?.Dispose(); } catch { }
            _client = null;
            _device = null;
        }
        SupportLog.Trace("投屏", "截图会话已关闭");
    }
}
