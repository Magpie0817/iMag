using System;
using System.IO;
using System.Text.RegularExpressions;
using iMobileDevice;
using iMobileDevice.Usbmuxd;

namespace iMag.Services;

/// <summary>
/// 本机 Apple Lockdown 配对记录目录的辅助读取。
///
/// 为什么需要它：libimobiledevice 把「这台电脑」的 pair record 写成
/// <c>%ProgramData%\Apple\Lockdown\&lt;UDID&gt;.plist</c>。如果这个文件是
/// 其它工具（iTunes / Apple 设备 / 提权运行过的旧版 iMag）建的，普通权限进程
/// 往往只能写 <c>.plist.tmp</c> 而无法替换原文件 —— 结果是「手机上已经点了信任，
/// 电脑这边却存不下记录」，下次连接又回到「未信任」。
/// 这里还负责在设备“还原位置与隐私”后清理失效的旧配对记录，否则 iOS 会一直返回
/// InvalidHostId，重新连接也不会再弹“要信任此电脑吗”。
/// </summary>
public static class LockdownStore
{
    private static readonly object _sync = new();
    private static bool _buidRead;
    private static string? _buid;

    /// <summary>配对记录目录。目录不存在时返回默认路径（不会创建）。</summary>
    public static string DirectoryPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "Apple", "Lockdown");

    public static string RecordPath(string udid) => Path.Combine(DirectoryPath, udid + ".plist");

    /// <summary>
    /// 本机 SystemBUID —— iOS 用它在设备侧记住「这台电脑」。
    /// 仅用于诊断/兼容读取；当前信任判定不再凭它直接认定 HostRejected。
    /// 读不到返回 null（没装 Apple 驱动 / 从未配对过）。
    /// </summary>
    public static string? HostBuid
    {
        get
        {
            lock (_sync)
            {
                if (_buidRead) return _buid;
                _buidRead = true;
                _buid = ReadHostBuid();
                return _buid;
            }
        }
    }

    /// <summary>
    /// 该设备的配对记录文件当前是否可写。
    /// 文件不存在返回 true（新建文件只需要目录的「写」权限，ProgramData 默认允许）。
    /// </summary>
    public static bool IsRecordWritable(string? udid)
    {
        if (string.IsNullOrWhiteSpace(udid)) return true;
        try
        {
            var path = RecordPath(udid);
            if (!File.Exists(path)) return true;
            // 只验证「能不能拿到写句柄」，不写任何字节；共享读写避免和 iTunes 抢锁
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 该设备配对记录里的 <c>HostID</c>（主机身份）。
    ///
    /// 为什么必须用它：<c>lockdownd_start_session(host_id)</c> 不接受空值
    /// （实测返回 <c>MissingHostId</c>），也不接受 SystemBUID（返回 <c>InvalidHostId</c>），
    /// 必须传配对记录里那个 HostID —— 这才是「本机对这台设备」的身份。
    /// </summary>
    public static string? PairRecordHostId(string? udid)
    {
        if (string.IsNullOrWhiteSpace(udid)) return null;
        try
        {
            var path = RecordPath(udid);
            if (!File.Exists(path)) return null;
            return ExtractStringValue(File.ReadAllText(path), "HostID");
        }
        catch (Exception ex)
        {
            App.Log("读取配对记录 HostID 失败（忽略）: " + ex.Message);
            return null;
        }
    }

    /// <summary>
    /// 删除本机为某台设备保存的配对记录（设备已经撤销信任时清理陈旧记录）。
    /// 优先走 libusbmuxd，失败再直接删文件；没有记录也视为成功。
    /// </summary>
    public static bool DeleteRecord(string? udid, out string detail)
    {
        detail = "";
        if (string.IsNullOrWhiteSpace(udid))
        {
            detail = "empty udid";
            return false;
        }

        var path = RecordPath(udid);
        try
        {
            int rc = -1;
            try
            {
                rc = LibiMobileDevice.Instance.Usbmuxd.usbmuxd_delete_pair_record(udid);
            }
            catch (Exception ex)
            {
                detail = "usbmuxd=" + ex.GetType().Name + "; ";
            }

            if (!File.Exists(path))
            {
                detail += rc == 0 ? "deleted" : "no record";
                return true;
            }

            File.Delete(path);
            detail += "file deleted";
            return true;
        }
        catch (Exception ex)
        {
            detail += ex.GetType().Name + ": " + ex.Message;
            return false;
        }
    }

    private static string? ReadHostBuid()
    {
        try
        {
            var path = Path.Combine(DirectoryPath, "SystemConfiguration.plist");
            if (!File.Exists(path)) return null;
            return ExtractStringValue(File.ReadAllText(path), "SystemBUID");
        }
        catch (Exception ex)
        {
            App.Log("读取 SystemBUID 失败（忽略）: " + ex.Message);
            return null;
        }
    }

    private static string? ExtractStringValue(string text, string key)
    {
        var m = Regex.Match(text,
            "<key>\\s*" + Regex.Escape(key) + "\\s*</key>\\s*<string>([^<]*)</string>",
            RegexOptions.IgnoreCase);
        return m.Success ? m.Groups[1].Value.Trim() : null;
    }
}
