using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Renci.SshNet;
using Renci.SshNet.Sftp;

namespace iMag.Services;

/// <summary>
/// ramdisk 里的文件读写（SFTP）。
///
/// 和正常系统的 AFC 不同：ramdisk 没有 AFC 服务，能用的只有 SSH，
/// 所以这里用 SSH.NET 的 SFTP 做一套等价操作（列目录 / 下载 / 上传 / 删除 / 重命名）。
/// 连接走 UsbPortForward（我们自己实现的 iproxy），前置条件是设备端 usbmuxd 在跑
/// —— ramdisk 的 rc.boot 会在挂载系统分区之后把它拉起来。
/// </summary>
public sealed class RamdiskSftp : IDisposable
{
    private UsbPortForward? _forward;
    private SftpClient? _client;

    public bool Connected => _client?.IsConnected == true;

    public sealed class Entry
    {
        public string Name { get; init; } = "";
        public string FullPath { get; init; } = "";
        public bool IsDirectory { get; init; }
        public long Size { get; init; }
        public DateTime Modified { get; init; }
    }

    /// <summary>连上设备。udid 必须是 usbmux 里能看到的那个（ramdisk 起来后会有）。</summary>
    public async Task ConnectAsync(string udid, string password, CancellationToken ct)
    {
        Disconnect();

        var forward = await Task.Run(() => UsbPortForward.Open(udid, 22, out _), ct).ConfigureAwait(false);
        if (forward == null) throw new InvalidOperationException("端口转发失败：设备没有出现在 usbmux 里");

        _forward = forward;

        var info = new ConnectionInfo("127.0.0.1", forward.LocalPort, "root",
            new PasswordAuthenticationMethod("root", password))
        {
            Timeout = TimeSpan.FromSeconds(15),
        };

        var client = new SftpClient(info);
        await Task.Run(() => client.Connect(), ct).ConfigureAwait(false);
        _client = client;
    }

    public void Disconnect()
    {
        try { _client?.Dispose(); } catch { }
        try { _forward?.Dispose(); } catch { }
        _client = null;
        _forward = null;
    }

    public async Task<List<Entry>> ListAsync(string path, CancellationToken ct)
    {
        var client = _client ?? throw new InvalidOperationException("还没连接");
        var items = await Task.Run(() => client.ListDirectory(path), ct).ConfigureAwait(false);

        var list = new List<Entry>();
        foreach (var i in items)
        {
            if (i.Name == ".") continue;
            var e = new Entry
            {
                Name = i.Name,
                FullPath = i.FullName,
                IsDirectory = i.IsDirectory,
                Size = i.IsDirectory ? 0 : (long)i.Length,
                Modified = i.LastWriteTime,
            };
            list.Add(e);
        }

        list.Sort((a, b) =>
        {
            if (a.IsDirectory != b.IsDirectory) return a.IsDirectory ? -1 : 1;
            return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
        });
        return list;
    }

    public async Task DownloadAsync(string remote, string local, CancellationToken ct)
    {
        var client = _client ?? throw new InvalidOperationException("还没连接");
        await Task.Run(() =>
        {
            using var fs = File.Create(local);
            client.DownloadFile(remote, fs);
        }, ct).ConfigureAwait(false);
    }

    public async Task UploadAsync(string local, string remote, CancellationToken ct)
    {
        var client = _client ?? throw new InvalidOperationException("还没连接");
        await Task.Run(() =>
        {
            using var fs = File.OpenRead(local);
            client.UploadFile(fs, remote, true);
        }, ct).ConfigureAwait(false);
    }

    public async Task DeleteAsync(string remote, bool directory, CancellationToken ct)
    {
        var client = _client ?? throw new InvalidOperationException("还没连接");
        await Task.Run(() =>
        {
            if (directory) client.DeleteDirectory(remote);
            else client.DeleteFile(remote);
        }, ct).ConfigureAwait(false);
    }

    public async Task RenameAsync(string from, string to, CancellationToken ct)
    {
        var client = _client ?? throw new InvalidOperationException("还没连接");
        await Task.Run(() => client.RenameFile(from, to), ct).ConfigureAwait(false);
    }

    public void Dispose() => Disconnect();
}
