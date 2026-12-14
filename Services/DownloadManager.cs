using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI;

namespace iMag.Services;

public enum DownloadState { Queued, Downloading, Paused, Completed, Failed, Canceled }

/// <summary>
/// 一个固件下载任务。字节数用 Interlocked 累加，UI 侧每秒读一次即可（不需要跨线程事件）。
/// 暂停通过 <see cref="Gate"/> 门控：下载循环每次读之前等这个信号，全部线程一起挂起。
/// </summary>
public sealed class DownloadTask : INotifyPropertyChanged
{
    public string Id { get; } = Guid.NewGuid().ToString("N");
    public string FileName { get; init; } = "";
    public string Url { get; init; } = "";
    public string TargetPath { get; init; } = "";

    private long _total;
    private long _received;

    public long TotalBytes => Interlocked.Read(ref _total);
    public long ReceivedBytes => Interlocked.Read(ref _received);

    private DownloadState _state = DownloadState.Queued;
    public DownloadState State
    {
        get => _state;
        set
        {
            if (_state == value) return;
            _state = value;
            OnChanged(nameof(State));
            OnChanged(nameof(StateText));
            OnChanged(nameof(StatusBrush));
            OnChanged(nameof(CanPause));
            OnChanged(nameof(CanResume));
            OnChanged(nameof(CanStop));
            OnChanged(nameof(PauseText));
        }
    }

    public string? Error { get; set; }

    /// <summary>暂停门控：Set=运行，Reset=暂停。</summary>
    public ManualResetEventSlim Gate { get; } = new(true);
    public CancellationTokenSource? Cts { get; set; }

    /// <summary>任务结束（完成 / 失败 / 停止）时触发一次。</summary>
    public event Action<DownloadTask>? Finished;

    // ---- 派生的展示属性 ----

    public double Progress => TotalBytes > 0 ? Math.Clamp((double)ReceivedBytes / TotalBytes, 0, 1) : 0;
    public string ProgressText => TotalBytes > 0
        ? $"{Progress * 100:0.0}%"
        : (ReceivedBytes > 0 ? FormatSize(ReceivedBytes) : "—");

    public string SizeText => TotalBytes > 0 ? FormatSize(TotalBytes) : "—";

    public string StateText => State switch
    {
        DownloadState.Queued => "排队中",
        DownloadState.Downloading => "下载中",
        DownloadState.Paused => "已暂停",
        DownloadState.Completed => "已完成",
        DownloadState.Failed => "失败",
        _ => "已停止"
    };

    public Brush StatusBrush => State switch
    {
        DownloadState.Completed => new SolidColorBrush(Colors.SeaGreen),
        DownloadState.Failed => new SolidColorBrush(Colors.IndianRed),
        DownloadState.Canceled => new SolidColorBrush(Colors.Orange),
        DownloadState.Paused => new SolidColorBrush(Colors.Goldenrod),
        DownloadState.Downloading => new SolidColorBrush(Colors.DodgerBlue),
        _ => new SolidColorBrush(Colors.Gray)
    };

    public bool CanPause => State == DownloadState.Downloading;
    public bool CanResume => State == DownloadState.Paused;
    public bool CanStop => State is DownloadState.Downloading or DownloadState.Paused or DownloadState.Queued;
    public string PauseText => State == DownloadState.Paused ? "继续" : "暂停";

    // ---- 速度 ----

    private long _lastBytes;
    private long _lastTicks;

    private string _speedText = "";
    public string SpeedText
    {
        get => _speedText;
        private set { if (_speedText != value) { _speedText = value; OnChanged(nameof(SpeedText)); } }
    }

    /// <summary>由 UI 每秒调用一次：根据两次采样的差值算瞬时速度。</summary>
    public void SampleSpeed()
    {
        if (State != DownloadState.Downloading) { SpeedText = ""; return; }

        long now = Stopwatch.GetTimestamp();
        long bytes = ReceivedBytes;
        if (_lastTicks != 0)
        {
            double sec = (now - _lastTicks) / (double)Stopwatch.Frequency;
            if (sec > 0.2)
            {
                double bps = (bytes - _lastBytes) / sec;
                SpeedText = FormatSize((long)Math.Max(0, bps)) + "/s";
            }
        }
        _lastTicks = now;
        _lastBytes = bytes;
    }

    // ---- 内部 ----

    // 注意：下面这两个由**后台下载线程**调用，绝不能在这里触发 PropertyChanged
    //（WinUI 的绑定必须在 UI 线程更新）。UI 侧每秒调 Tick() → RaiseTick() 统一刷新。
    internal void AddReceived(long n) => Interlocked.Add(ref _received, n);

    internal void SetTotal(long total) => Interlocked.Exchange(ref _total, total);

    internal void RaiseTick()
    {
        OnChanged(nameof(Progress));
        OnChanged(nameof(ProgressText));
        OnChanged(nameof(SizeText));
        OnChanged(nameof(TotalBytes));
    }

    internal void RaiseFinished()
    {
        OnChanged(nameof(State));
        Finished?.Invoke(this);
    }

    public static string FormatSize(long bytes)
        => bytes >= 1024L * 1024 * 1024 ? (bytes / 1024.0 / 1024 / 1024).ToString("0.00") + " GB"
         : bytes >= 1024L * 1024 ? (bytes / 1024.0 / 1024).ToString("0.0") + " MB"
         : bytes >= 1024 ? (bytes / 1024.0).ToString("0.0") + " KB"
         : bytes + " B";

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnChanged(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>
/// 一个「已签名」的本地 IPA。它不参与下载队列（文件已经在本地了），
/// 只在「下载」页里单独列一组，右侧给一个「安装」按钮 —— 签名完成后立刻能装上。
/// </summary>
public sealed class SignedIpaItem : INotifyPropertyChanged
{
    public string Id { get; } = Guid.NewGuid().ToString("N");
    public string FilePath { get; init; } = "";
    public string FileName { get; init; } = "";
    public string AppName { get; init; } = "";
    public string BundleId { get; init; } = "";
    public string Version { get; init; } = "";
    public long Size { get; init; }
    public DateTimeOffset SignedAt { get; init; } = DateTimeOffset.Now;
    public string CertName { get; init; } = "";

    public string Subtitle => string.Join(" | ", new[]
    {
        BundleId,
        string.IsNullOrEmpty(Version) ? "" : "v" + Version,
        Size > 0 ? DownloadTask.FormatSize(Size) : "",
        SignedAt.ToLocalTime().ToString("MM-dd HH:mm")
    }.Where(s => !string.IsNullOrEmpty(s)));

    public string CertText => string.IsNullOrEmpty(CertName) ? "" : "证书：" + CertName;

    private string _stateText = "已签名";
    public string StateText
    {
        get => _stateText;
        private set { if (_stateText != value) { _stateText = value; Raise(nameof(StateText)); } }
    }

    private Brush _stateBrush = new SolidColorBrush(Colors.SeaGreen);
    public Brush StateBrush
    {
        get => _stateBrush;
        private set { _stateBrush = value; Raise(nameof(StateBrush)); }
    }

    private bool _installing;
    public bool IsInstalling
    {
        get => _installing;
        private set
        {
            _installing = value;
            Raise(nameof(IsInstalling));
            Raise(nameof(ButtonText));
            Raise(nameof(CanInstall));
            Raise(nameof(ProgressVisibility));
        }
    }

    private double _progress;
    public double Progress
    {
        get => _progress;
        private set { _progress = value; Raise(nameof(Progress)); }
    }

    public string ButtonText => IsInstalling ? "安装中…" : "安装";
    public bool CanInstall => !IsInstalling && File.Exists(FilePath);
    public Microsoft.UI.Xaml.Visibility ProgressVisibility
        => IsInstalling ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;

    public void BeginInstall()
    {
        IsInstalling = true;
        Progress = 0;
        StateText = "正在安装…";
        StateBrush = new SolidColorBrush(Colors.DodgerBlue);
    }

    public void ReportProgress(int percent)
    {
        Progress = percent / 100.0;
        StateText = $"正在安装 {percent}%";
    }

    public void EndInstall(bool ok, string? message)
    {
        IsInstalling = false;
        Progress = ok ? 1 : 0;
        StateText = ok ? "安装成功" : (message ?? "安装失败");
        StateBrush = ok ? new SolidColorBrush(Colors.SeaGreen) : new SolidColorBrush(Colors.IndianRed);
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>
/// 全局固件下载队列。刷机页点「下载」后把任务交给它，真正的进度 / 暂停 / 停止
/// 在「固件下载」工具页（多任务里）统一查看与操作。
/// </summary>
public static class DownloadManager
{
    public static ObservableCollection<DownloadTask> Tasks { get; } = new();

    /// <summary>签名完成、等待安装的本地 IPA（最新在最前）。</summary>
    public static ObservableCollection<SignedIpaItem> SignedIpas { get; } = new();

    /// <summary>把签名结果加入「下载」页；同一路径只保留一条。</summary>
    public static SignedIpaItem AddSigned(SignedIpaItem item)
    {
        for (int i = SignedIpas.Count - 1; i >= 0; i--)
            if (string.Equals(SignedIpas[i].FilePath, item.FilePath, StringComparison.OrdinalIgnoreCase))
                SignedIpas.RemoveAt(i);

        SignedIpas.Insert(0, item);
        HasUnseenCompleted = true;      // 边栏「下载」显示红点
        return item;
    }


    /// <summary>
    /// 任一任务**成功**下载完成时触发一次，供系统通知使用（失败 / 取消不触发）。
    /// 订阅者抛异常不能影响下载流程，所以内部包了 try/catch。
    /// </summary>
    public static event Action<DownloadTask>? OneCompleted;

    private static void RaiseOneCompleted(DownloadTask task)
    {
        try { OneCompleted?.Invoke(task); }
        catch (Exception ex) { DiagTracer.Trace("Download", "完成通知回调异常: " + ex.Message); }
    }

    private static readonly object Gate = new();   // Start 需要原子性：连点不能建出多个任务

    /// <summary>
    /// 创建并启动一个下载任务（同一文件全局只会有一个实例）。
    /// 连点 / 多页面同时点同一个固件时，直接复用已有任务，不会重复创建。
    /// </summary>
    public static DownloadTask Start(string url, string fileName, string targetDir)
    {
        var path = Path.Combine(targetDir, fileName);
        DownloadTask task;

        lock (Gate)
        {
            // 已有同路径任务：进行中的直接复用；已完成的且文件还在，也复用
            foreach (var t in Tasks)
            {
                if (!string.Equals(t.TargetPath, path, StringComparison.OrdinalIgnoreCase)) continue;

                if (t.State is DownloadState.Queued or DownloadState.Downloading or DownloadState.Paused)
                    return t;
                if (t.State == DownloadState.Completed && File.Exists(path))
                    return t;
            }

            // 清掉同路径的失败 / 已停止记录，避免列表里堆一堆重复项
            for (int i = Tasks.Count - 1; i >= 0; i--)
                if (string.Equals(Tasks[i].TargetPath, path, StringComparison.OrdinalIgnoreCase))
                    Tasks.RemoveAt(i);

            task = new DownloadTask { FileName = fileName, Url = url, TargetPath = path };
            task.Cts = new CancellationTokenSource();

            try { if (File.Exists(path)) File.Delete(path); } catch { }

            Tasks.Insert(0, task);
        }

        _ = RunAsync(task);
        return task;
    }

    private static async Task RunAsync(DownloadTask task)
    {
        task.State = DownloadState.Downloading;
        try
        {
            await FirmwareDownloader.RunAsync(task, task.Cts!.Token).ConfigureAwait(true);
            task.State = DownloadState.Completed;
            HasUnseenCompleted = true;      // 边栏「下载」显示红点
            DiagTracer.Trace("Download", $"完成 {task.FileName}（{task.SizeText}）");
            RaiseOneCompleted(task);
        }
        catch (OperationCanceledException)
        {
            task.State = DownloadState.Canceled;
            TryDelete(task.TargetPath);
        }
        catch (Exception ex)
        {
            task.Error = ex.Message;
            task.State = DownloadState.Failed;
            DiagTracer.Trace("Download", $"失败 {task.FileName}: {ex.Message}");
            TryDelete(task.TargetPath);
        }
        finally
        {
            task.RaiseFinished();
        }
    }

    public static void Pause(DownloadTask task)
    {
        if (task.State != DownloadState.Downloading) return;
        task.Gate.Reset();
        task.State = DownloadState.Paused;
    }

    public static void Resume(DownloadTask task)
    {
        if (task.State != DownloadState.Paused) return;
        task.State = DownloadState.Downloading;
        task.Gate.Set();
    }

    public static void Stop(DownloadTask task)
    {
        if (task.State is DownloadState.Completed or DownloadState.Canceled or DownloadState.Failed) return;

        try { task.Gate.Set(); } catch { }
        try { task.Cts?.Cancel(); } catch { }

        // 立即标记为已停止：HasActiveTasks 马上变 false，工具就能关了
        // （RunAsync 的 catch 里还会再设一次，setter 内部有相等判断，不会重复通知）
        task.State = DownloadState.Canceled;
    }

    public static void PauseAll()
    {
        foreach (var t in Tasks) Pause(t);
    }

    public static void ResumeAll()
    {
        foreach (var t in Tasks) Resume(t);
    }

    /// <summary>清掉已完成 / 已停止 / 失败的记录（不动正在进行的）。</summary>
    public static void ClearFinished()
    {
        for (int i = Tasks.Count - 1; i >= 0; i--)
        {
            var t = Tasks[i];
            if (t.State is DownloadState.Completed or DownloadState.Canceled or DownloadState.Failed)
                Tasks.RemoveAt(i);
        }
    }

    /// <summary>有已完成的下载、但用户还没打开过「下载任务」页 —— 用于边栏红点提示。</summary>
    public static bool HasUnseenCompleted { get; private set; }

    /// <summary>用户已查看下载任务，清掉红点。</summary>
    public static void MarkSeen() => HasUnseenCompleted = false;

    /// <summary>是否还有未结束（排队 / 下载中 / 已暂停）的任务。</summary>
    public static bool HasActiveTasks
        => Tasks.Any(t => t.State is DownloadState.Queued or DownloadState.Downloading or DownloadState.Paused);

    /// <summary>UI 每秒调用一次（必须在 UI 线程）：刷新速度采样与进度绑定。</summary>
    public static void Tick()
    {
        foreach (var t in Tasks)
        {
            t.SampleSpeed();
            t.RaiseTick();
        }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
