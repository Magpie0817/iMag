using System.Text;

namespace iMag.Services;

/// <summary>
/// 走 SSH 执行在设备上的几条系统脚本（照搬 32 位降级工具 bat 里的做法）。
///
/// 根分区定位：正常越狱系统直接用 /；ramdisk 里把 /dev/disk0s1s1 挂到 /mnt1
/// （先看是不是已经挂好了，没有就 mount_hfs / mount.sh）。
/// </summary>
public static class SshToolOps
{
    private const string PathPrefix =
        "PATH=/usr/bin:/bin:/usr/sbin:/sbin:/usr/local/bin:$PATH; ";

    /// <summary>设置 ROOT 变量：正常系统为 /，ramdisk 里为挂载后的 /mnt1，失败留空。</summary>
    private const string RootResolve =
        "ROOT=''; " +
        "if [ -f /System/Library/CoreServices/SystemVersion.plist ] && [ -d /private/var/mobile ]; then ROOT=/; " +
        "elif [ -f /mnt1/System/Library/CoreServices/SystemVersion.plist ]; then ROOT=/mnt1; " +
        "else mkdir -p /mnt1 >/dev/null 2>&1; " +
        "mount_hfs /dev/disk0s1s1 /mnt1 >/dev/null 2>&1 || mount.sh root >/dev/null 2>&1 || mount.sh >/dev/null 2>&1; " +
        "[ -f /mnt1/System/Library/CoreServices/SystemVersion.plist ] && ROOT=/mnt1; fi; ";

    /// <summary>读系统版本：打印 SystemVersion.plist 原文。</summary>
    public static string BuildReadVersionScript()
        => PathPrefix + RootResolve
           + "if [ -z \"$ROOT\" ]; then echo 'ERR:NO_ROOT'; exit 0; fi; "
           + "cat \"$ROOT/System/Library/CoreServices/SystemVersion.plist\"; ";

    /// <summary>
    /// 屏蔽 / 还原基带：把 firmware/Baseband 与 firmware/Baseband2 互相改名（bat 原逻辑，含 chmod -R 777）。
    /// 输出标记：MASKED / RESTORED / ALREADY_MASKED / ALREADY_RESTORED / ERR:NO_ROOT / ERR:NOT_FOUND / ERR:MOVE。
    /// </summary>
    public static string BuildBasebandScript(bool mask)
    {
        string src = mask ? "Baseband" : "Baseband2";
        string dst = mask ? "Baseband2" : "Baseband";
        string done = mask ? "MASKED" : "RESTORED";
        string already = mask ? "ALREADY_MASKED" : "ALREADY_RESTORED";

        var sb = new StringBuilder();
        sb.Append(PathPrefix).Append(RootResolve);
        sb.Append("if [ -z \"$ROOT\" ]; then echo 'ERR:NO_ROOT'; exit 0; fi; ");
        sb.Append("N=0; A=0; ");
        sb.Append("for D in \"$ROOT/usr/local/standalone\" \"$ROOT/usr/standalone\"; do ");
        sb.Append("if [ -d \"$D/firmware/").Append(src).Append("\" ]; then ");
        sb.Append("chmod -R 777 \"$D/firmware/").Append(src).Append("\" >/dev/null 2>&1; ");
        sb.Append("if mv -f \"$D/firmware/").Append(src).Append("\" \"$D/firmware/").Append(dst)
          .Append("\" >/dev/null 2>&1; then echo '").Append(done).Append(":'\"$D\"; N=1; ");
        sb.Append("else echo 'ERR:MOVE:'\"$D\"; fi; ");
        sb.Append("elif [ -d \"$D/firmware/").Append(dst).Append("\" ]; then echo '")
          .Append(already).Append(":'\"$D\"; A=1; fi; ");
        sb.Append("done; ");
        sb.Append("[ \"$N$A\" = \"00\" ] && echo 'ERR:NOT_FOUND'; ");
        return sb.ToString();
    }

    /// <summary>重启设备（延后 1 秒执行，先把 ok 回给主机）。</summary>
    public static string BuildRebootScript()
        => PathPrefix
           + "( sleep 1; reboot >/dev/null 2>&1 || reboot_bak >/dev/null 2>&1 ) >/dev/null 2>&1 & echo ok";

    /// <summary>
    /// 探测架构：输出 CT=hw.cputype（12=ARM 32 位，16777228=ARM64）和 UM=uname -m，用于 32 位门禁兜底。
    /// </summary>
    public static string BuildArchProbeScript()
        => PathPrefix
           + "echo \"CT=$(sysctl -n hw.cputype 2>/dev/null)\"; "
           + "echo \"UM=$(uname -m 2>/dev/null)\";";
}
