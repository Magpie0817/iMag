using System;

namespace iMag.Services;

/// <summary>设备文件的写入 / 删除口径。</summary>
public enum WriteVerdict
{
    /// <summary>普通位置：媒体区、插件注入目录这类用户自己的地方。</summary>
    Allowed,

    /// <summary>关键数据区：钥匙串、dpkg 数据库、短信库这类，删错会丢数据。</summary>
    Protected,

    /// <summary>系统分区：改错或删错会让设备无法启动。</summary>
    Critical,
}

/// <summary>
/// 设备文件的本地写保护。
///
/// 读一律不限制 —— 越狱设备上任何分区的文件都要能看见、能复制出来，
/// 这是救砖和取证的唯一途径，界面不该因为「只读」把导出也一起关掉。
///
/// 写与删分三档：
///   · <see cref="WriteVerdict.Allowed"/>：普通位置，二次确认后即可操作；
///   · <see cref="WriteVerdict.Protected"/>：关键数据区，二次确认并要逐字输入 YESyes；
///   · <see cref="WriteVerdict.Critical"/>：系统分区，同上，且删错可能直接白苹果。
///
/// 根目录本身（/、/private、/private/var、/private/var/jb）任何情况下都不允许删除：
/// 那不是「关键文件」，删掉设备当场就没了。
///
/// 独立成一个不依赖原生库的类，规则表可以单独校验。
/// </summary>
public static class DeviceWriteGuard
{
    /// <summary>删除系统分区 / 关键数据区内容时，必须逐字输入的确认词（大小写敏感）。</summary>
    public const string TypedConfirmWord = "YESyes";

    /// <summary>系统分区：可以写、可以删，但必须先过逐字确认。</summary>
    private static readonly string[] SystemRoots =
    {
        "/System",
        "/usr",
        "/bin",
        "/sbin",
        "/private/etc",
        "/private/preboot",
        "/private/var/staged_system_apps",
        "/Applications",
        "/dev",
        "/proc",
        "/sys",
        "/Developer",
        "/cores",
        "/AppleInternal",
    };

    /// <summary>关键数据：删错会丢钥匙串 / 丢掉包管理数据库 / 丢短信，操作前要逐字确认。</summary>
    private static readonly string[] CarefulRoots =
    {
        "/private/var/mobile",
        "/private/var/root",
        "/private/var/containers",
        "/private/var/db",
        "/private/var/Keychains",
        "/private/var/protected",
        "/private/var/stash",
        "/private/var/lib/dpkg",
        "/private/var/jb/var/lib/dpkg",
        "/private/var/Backups",
        "/private/var/mobile/Library/Preferences",
    };

    /// <summary>整个删掉设备当场就废的几个根：不走确认，永远拒绝。</summary>
    private static readonly string[] UndeletableRoots =
    {
        "/",
        "/private",
        "/private/var",
        "/private/var/jb",
    };

    /// <summary>/usr 整体算系统分区，只有这里（插件注入目录）是例外：插件本来就该能删。</summary>
    private const string UsrTweakDir = "/usr/lib/TweakInject";

    /// <summary>媒体区：用户可以自由读写的地方（AFC 的媒体域就是它）。</summary>
    private const string MediaRoot = "/private/var/mobile/Media";

    /// <summary>判断一个设备路径的写入 / 删除档位。只看路径本身，不信任调用方。</summary>
    public static WriteVerdict Check(string path)
    {
        string canon = Canonical(path);
        if (canon.Length == 0) return WriteVerdict.Critical;

        if (IsUndeletableRoot(canon)) return WriteVerdict.Critical;

        // /usr/lib/TweakInject 是插件目录，不算系统文件
        bool usrTweak = canon.Equals(UsrTweakDir, StringComparison.OrdinalIgnoreCase) ||
                        canon.StartsWith(UsrTweakDir + "/", StringComparison.OrdinalIgnoreCase);

        foreach (var root in SystemRoots)
        {
            if (usrTweak && root == "/usr") continue;
            if (canon.Equals(root, StringComparison.OrdinalIgnoreCase) ||
                canon.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase))
                return WriteVerdict.Critical;
        }

        // 媒体区（/var/mobile/Media）就是给用户放文件的地方，不受「用户数据区」限制
        if (canon.Equals(MediaRoot, StringComparison.OrdinalIgnoreCase) ||
            canon.StartsWith(MediaRoot + "/", StringComparison.OrdinalIgnoreCase))
            return WriteVerdict.Allowed;

        foreach (var root in CarefulRoots)
            if (canon.Equals(root, StringComparison.OrdinalIgnoreCase) ||
                canon.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase))
                return WriteVerdict.Protected;

        return WriteVerdict.Allowed;
    }

    /// <summary>删除这个路径要不要逐字输入 <see cref="TypedConfirmWord"/>。</summary>
    public static bool NeedsTypedConfirm(string path) => Check(path) != WriteVerdict.Allowed;

    /// <summary>是不是「删掉设备当场就废」的那个根目录本身（不是它下面的文件）。</summary>
    public static bool IsUndeletableRoot(string path)
    {
        string canon = Canonical(path);
        foreach (var root in UndeletableRoots)
            if (canon.Equals(root, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>给用户的说明（只陈述事实）。</summary>
    public static string? Describe(WriteVerdict verdict) => verdict switch
    {
        WriteVerdict.Critical => "系统分区：改错或删错会让设备无法启动，删除需要逐字输入 " + TypedConfirmWord + "。",
        WriteVerdict.Protected => "关键数据区：删错会丢数据，删除需要逐字输入 " + TypedConfirmWord + "。",
        _ => null,
    };

    /// <summary>iOS 上 /var、/etc、/tmp 都是指向 /private/... 的符号链接，先统一写法再比较。</summary>
    public static string Canonical(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        string p = path.Trim().Replace('\\', '/');
        while (p.Length > 1 && p.EndsWith("/", StringComparison.Ordinal)) p = p.Substring(0, p.Length - 1);

        if (p.Equals("/var", StringComparison.OrdinalIgnoreCase) || p.StartsWith("/var/", StringComparison.OrdinalIgnoreCase))
            p = "/private" + p;
        else if (p.Equals("/etc", StringComparison.OrdinalIgnoreCase) || p.StartsWith("/etc/", StringComparison.OrdinalIgnoreCase))
            p = "/private" + p;
        else if (p.Equals("/tmp", StringComparison.OrdinalIgnoreCase) || p.StartsWith("/tmp/", StringComparison.OrdinalIgnoreCase))
            p = "/private/var" + p;

        return p;
    }
}
