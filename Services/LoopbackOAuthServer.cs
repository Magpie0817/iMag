using System;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace iMag.Services;

/// <summary>
/// OAuth 回环接收器：在本机高位端口起一个最小 HTTP 服务，等浏览器跳回来把 ?code=... 取走。
///
/// 为什么不用 HttpListener：它依赖 http.sys 的 URL ACL，非管理员/非打包环境经常
/// 抛 "Access is denied"。直接用 TcpListener 绑定 127.0.0.1 的高位端口没有这个限制。
/// </summary>
public sealed class LoopbackOAuthServer : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private int _port;

    public LoopbackOAuthServer()
    {
        // 端口 0 → 系统分配一个空闲端口
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        _port = ((IPEndPoint)_listener.LocalEndpoint).Port;
    }

    public int Port => _port;

    /// <summary>浏览器授权后跳回的地址，需与平台后台登记的 redirect_uri 一致。</summary>
    public string RedirectUri => $"http://127.0.0.1:{_port}/callback/";

    /// <summary>等待回调，返回 code（失败 / 超时返回 null）。</summary>
    public async Task<string?> WaitForCodeAsync(TimeSpan timeout, CancellationToken ct = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _cts.Token);
        // 不传 token：避免取消时这个 Task 抛异常却没人 await（产生未观察异常）
        var deadline = Task.Delay(timeout);

        while (!linked.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                var accept = _listener.AcceptTcpClientAsync(linked.Token).AsTask();
                var done = await Task.WhenAny(accept, deadline).ConfigureAwait(false);
                if (done == deadline) return null;      // 超时
                client = await accept.ConfigureAwait(false);
            }
            catch { return null; }

            using (client)
            {
                try
                {
                    var code = await HandleAsync(client, linked.Token).ConfigureAwait(false);
                    if (code != null) return code;
                    // 不是回调（比如浏览器来取 favicon），继续等
                }
                catch { }
            }
        }
        return null;
    }

    private static async Task<string?> HandleAsync(TcpClient client, CancellationToken ct)
    {
        using var stream = client.GetStream();
        stream.ReadTimeout = 5000;

        // 只读第一行请求行即可：GET /callback/?code=xxx&state=yyy HTTP/1.1
        var buffer = new byte[4096];
        int read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
        if (read <= 0) return null;

        var request = Encoding.ASCII.GetString(buffer, 0, read);
        var firstLine = request.Split('\n')[0].Trim();
        var parts = firstLine.Split(' ');
        if (parts.Length < 2) return null;

        var path = parts[1];
        var query = path.Contains('?') ? path[(path.IndexOf('?') + 1)..] : "";

        string? code = null;
        foreach (var kv in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = kv.IndexOf('=');
            if (eq <= 0) continue;
            var key = kv[..eq];
            var val = Uri.UnescapeDataString(kv[(eq + 1)..]);
            if (key.Equals("code", StringComparison.OrdinalIgnoreCase)) code = val;
        }

        // 回一个极简页面，告诉用户可以关掉了
        var body = code != null
            ? "<!doctype html><meta charset=\"utf-8\"><title>iMag</title>" +
              "<body style=\"font-family:system-ui;padding:48px;text-align:center\">" +
              "<h2>登录成功</h2><p>可以关闭此页面，回到 iMag 继续。</p></body>"
            : "<!doctype html><meta charset=\"utf-8\"><title>iMag</title>" +
              "<body style=\"font-family:system-ui;padding:48px;text-align:center\">" +
              "<h2>等待授权…</h2></body>";

        var bytes = Encoding.UTF8.GetBytes(body);
        var header = "HTTP/1.1 200 OK\r\nContent-Type: text/html; charset=utf-8\r\n" +
                     $"Content-Length: {bytes.Length}\r\nConnection: close\r\n\r\n";
        var head = Encoding.ASCII.GetBytes(header);
        await stream.WriteAsync(head, ct).ConfigureAwait(false);
        await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);

        return code;
    }

    public ValueTask DisposeAsync()
    {
        try { _cts.Cancel(); } catch { }
        try { _listener.Stop(); } catch { }
        _cts.Dispose();
        return ValueTask.CompletedTask;
    }
}
