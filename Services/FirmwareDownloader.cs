using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace iMag.Services;

/// <summary>
/// 固件下载器：HTTP 分段（Range）多线程并发下载，支持暂停 / 停止。
///
/// 说明：
/// - Apple 的 IPSW CDN 支持 Range，因此把文件切成 N 段并行拉取，
///   用 <see cref="RandomAccess"/> 按偏移写入同一个文件（线程安全，无需锁）。
/// - 暂停由 <see cref="DownloadTask.Gate"/> 门控：每个段在每次读取前 Wait 一次，
///   Reset 后所有段一起挂起，Set 后继续。
/// - P2P 加速需要额外的种子节点与协议栈，本项目不引入，这里只做多线程分段加速。
/// </summary>
public static class FirmwareDownloader
{
    private const int PartCount = 6;                       // 并发分段数
    private const long MinPartSize = 16L * 1024 * 1024;    // 小于 16MB 不分段

    public static async Task RunAsync(DownloadTask task, CancellationToken ct)
    {
        // 封禁态：不许发起任何固件下载请求
        if (!OnlineGate.Allowed)
        {
            task.State = DownloadState.Canceled;
            task.Error = OnlineGate.BlockedMessage;
            return;
        }
        var url = task.Url;
        var destPath = task.TargetPath;

        using var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("iMag/1.0");

        // 1) 探测大小与是否支持 Range
        long total = 0;
        bool rangeOk = false;
        using (var probe = new HttpRequestMessage(HttpMethod.Get, url))
        {
            probe.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 0);
            using var resp = await client.SendAsync(probe, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (resp.StatusCode == HttpStatusCode.PartialContent)
            {
                rangeOk = true;
                total = resp.Content.Headers.ContentRange?.Length ?? 0;
            }
            else
            {
                total = resp.Content.Headers.ContentLength ?? 0;
            }
        }
        task.SetTotal(total);

        var dir = Path.GetDirectoryName(destPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        // 2) 太小或服务器不支持分段：单流下载
        if (!rangeOk || total <= 0 || total < MinPartSize)
        {
            await DownloadSingleAsync(client, task, total, ct).ConfigureAwait(false);
            return;
        }

        // 3) 分段并发
        int parts = (int)Math.Min(PartCount, Math.Max(1, total / MinPartSize));
        long partSize = total / parts;

        var handle = File.OpenHandle(destPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite,
            FileOptions.None, preallocationSize: total);
        try
        {
            var tasks = new Task[parts];

            for (int i = 0; i < parts; i++)
            {
                long start = i * partSize;
                long end = (i == parts - 1) ? total - 1 : (start + partSize - 1);
                int idx = i;

                tasks[idx] = Task.Run(async () =>
                {
                    using var req = new HttpRequestMessage(HttpMethod.Get, url);
                    req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(start, end);
                    using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                    resp.EnsureSuccessStatusCode();

                    using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                    var buffer = new byte[81920];
                    long pos = start;

                    while (true)
                    {
                        ct.ThrowIfCancellationRequested();
                        task.Gate.Wait(ct);                 // 暂停点

                        int read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
                        if (read <= 0) break;

                        await RandomAccess.WriteAsync(handle, buffer.AsMemory(0, read), pos, ct).ConfigureAwait(false);
                        pos += read;
                        task.AddReceived(read);
                    }
                }, ct);
            }

            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        finally
        {
            handle.Dispose();
        }
    }

    private static async Task DownloadSingleAsync(HttpClient client, DownloadTask task, long total, CancellationToken ct)
    {
        using var resp = await client.GetAsync(task.Url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();

        if (total <= 0)
        {
            total = resp.Content.Headers.ContentLength ?? 0;
            task.SetTotal(total);
        }

        await using var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var dst = new FileStream(task.TargetPath, FileMode.Create, FileAccess.Write, FileShare.Read, 81920, true);

        var buffer = new byte[81920];
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            task.Gate.Wait(ct);                             // 暂停点

            int read = await src.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (read <= 0) break;
            await dst.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            task.AddReceived(read);
        }
    }
}
