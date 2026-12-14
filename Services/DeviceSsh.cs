using System;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace iMag.Services;

/// <summary>
/// 走 USB 线的 SSH 客户端（设备上装了 OpenSSH 时可用）。
///
/// 链路：SSH.NET → 127.0.0.1:随机端口 → <see cref="UsbPortForward"/> → usbmuxd → 设备 22 端口。
/// 全程不需要 Wi-Fi、不需要知道设备 IP，插着线就能执行命令。
///
/// 账号只用越狱设备的出厂默认值（root/alpine、mobile/alpine）：改过密码的设备会认证失败，
/// 属于正常情况，静默跳过，不影响其它功能。
///
/// 算法不需要手工挑：SSH.NET 2024.2 的默认清单里已经带着 group1-sha1 / group14-sha1 /
/// ssh-rsa / hmac-sha1 这些老算法，正好覆盖 iOS 9 上那套 OpenSSH 6.x。
/// </summary>
public static class DeviceSsh
{
    private static readonly (string User, string Password)[] Credentials =
    {
        ("root", "alpine"),
        ("mobile", "alpine"),
    };

    /// <summary>
    /// 执行一段 shell 脚本。返回 false 表示没连上（端口没监听 / 认证失败 / 超时），
    /// 具体原因写在 detail 里，只进日志。
    /// </summary>
    public static bool TryRun(string udid, string script,
        out string stdout, out string stderr, out string detail)
        => TryRun(udid, script, TimeSpan.FromSeconds(20), out stdout, out stderr, out detail);

    /// <summary>
    /// 同上，但可以指定命令超时。安装 deb（dpkg -i 要解包、写几百个文件）需要比默认 20 秒更长的预算。
    /// </summary>
    public static bool TryRun(string udid, string script, TimeSpan timeout,
        out string stdout, out string stderr, out string detail)
    {
        stdout = "";
        stderr = "";
        detail = "";

        using var forward = UsbPortForward.Open(udid, 22, out var openDetail);
        if (forward == null)
        {
            detail = openDetail;
            return false;
        }

        bool ok = TryRunWithPort(forward.LocalPort, script, timeout, out stdout, out stderr, out detail);
        if (ok) SshSessions.Mark(udid);   // 记下这台设备 SSH 已连通（列表绿显 / 其它工具复用）
        return ok;
    }

    /// <summary>
    /// 直接连一个本机端口执行脚本。给 SSH ramdisk 的 iproxy 通道用（设备未必能用 UDID 枚举到）。
    /// 不在这里登记会话，由调用方决定登记的 UDID / 端口。
    /// </summary>
    public static bool TryRunPort(int localPort, string script, TimeSpan timeout,
        out string stdout, out string stderr, out string detail)
    {
        stdout = "";
        stderr = "";
        detail = "";
        if (localPort <= 0)
        {
            detail = "端口无效";
            return false;
        }
        return TryRunWithPort(localPort, script, timeout, out stdout, out stderr, out detail);
    }

    private static bool TryRunWithPort(int port, string script, TimeSpan timeout,
        out string stdout, out string stderr, out string detail)
    {
        stdout = "";
        stderr = "";
        detail = "";

        foreach (var (user, password) in Credentials)
        {
            SshClient? client = null;
            try
            {
                var info = new ConnectionInfo("127.0.0.1", port, user,
                    new PasswordAuthenticationMethod(user, password))
                {
                    Timeout = TimeSpan.FromSeconds(10),
                };

                client = new SshClient(info);
                client.HostKeyReceived += (_, e) => e.CanTrust = true;   // 越狱设备没有可信指纹，全部接受
                client.Connect();
                if (!client.IsConnected)
                {
                    detail = $"{user} 登录后连接已断开";
                    continue;
                }

                using var command = client.CreateCommand(script);
                command.CommandTimeout = timeout;
                stdout = command.Execute() ?? "";
                stderr = command.Error ?? "";
                detail = $"{user} 登录成功";
                return true;
            }
            catch (SshAuthenticationException ex)
            {
                detail = $"{user} 认证失败：{ex.Message}";
            }
            catch (Exception ex)
            {
                detail = $"{user} 连接失败：{ex.GetType().Name} {ex.Message}";
            }
            finally
            {
                try { client?.Dispose(); } catch { }
            }
        }

        return false;
    }
}
