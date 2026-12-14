using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text;
using System.Threading;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using iMag.Helpers;
using iMag.Services;
using Windows.ApplicationModel.DataTransfer;

namespace iMag.Pages;

/// <summary>
/// 专业验机：批量查询激活锁（FMI）状态。
///
/// 这是开发者专属工具 —— 每次查询都要向上游付费下单，所以入口在工具箱里只对开发者显示，
/// 服务端还会再判一次 can_developer（入口只是壳，权限必须在服务端）。
///
/// 结果全部由服务端中转：48 小时内同一标识直接返回上次结果（cached = true），
/// 点两次「开始查询」也不会重复计费。
/// </summary>
public sealed partial class ProInspectionPage : Page, IMultiTaskHosted
{
    private readonly ObservableCollection<FmiLookup> _rows = new();
    private CancellationTokenSource? _cts;
    private bool _running;

    /// <summary>超过 20 个时的待确认列表：第二次点击「开始查询」才真正下单价。</summary>
    private List<string>? _pending;

    /// <summary>是否由多任务页承载（返回时关闭当前多任务会话）。</summary>
    public bool IsMultiTaskHosted { get; set; }

    public ProInspectionPage()
    {
        this.InitializeComponent();
        ResultList.ItemsSource = _rows;
        this.Loaded += (_, _) =>
        {
            Helpers.AnimationHelper.FadeIn(this, AppSettings.Instance.ReduceEffects);
            UpdateEmptyHint();
        };
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        UpdateEmptyHint();

        // 页面可能被缓存住：权限在别处被收回时，这里要能立刻反映出来
        if (!DeveloperAccess.Allowed)
        {
            RunBtn.IsEnabled = false;
            HistoryBtn.IsEnabled = false;
            StatusText.Text = DeveloperAccess.DenyReason;
        }
    }

    private void UpdateEmptyHint() =>
        EmptyHint.Visibility = _rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

    // ---------------------------------------------------------------- 查询

    private async void Run_Click(object sender, RoutedEventArgs e)
    {
        if (_running)
        {
            _cts?.Cancel();
            StatusText.Text = "正在停止…";
            return;
        }

        var list = ParseInput(InputBox.Text);
        if (list.Count == 0)
        {
            StatusText.Text = L.F("ProInspection.F.7a01a9a4", "请先填写序列号或 IMEI（8–20 位字母数字，单次最多 {0} 个）。", "", FmiService.MaxItems);
            return;
        }
        if (!DeveloperAccess.Allowed)
        {
            StatusText.Text = DeveloperAccess.DenyReason;
            return;
        }

        // 一大批是要花钱的：先让人看清数量，第二次点击才真正开始
        if (list.Count > 20 && (_pending == null || !_pending.SequenceEqual(list)))
        {
            _pending = list;
            StatusText.Text = L.F("ProInspection.F.bf12f013", "本次共 {0} 个标识，未缓存的每一个都会向上游计费（48 小时内查过的不会）。", "", list.Count) +
                              "确认无误请再点一次「开始查询」。";
            return;
        }
        _pending = null;

        _rows.Clear();
        UpdateEmptyHint();

        _running = true;
        _cts = new CancellationTokenSource();
        var cts = _cts;
        RunBtn.Content = "停止";
        ClearBtn.IsEnabled = false;
        CopyBtn.IsEnabled = false;
        Progress.Value = 0;

        int done = 0, on = 0, off = 0, fail = 0, used = 0, limit = 0;

        try
        {
            for (int i = 0; i < list.Count; i += FmiService.ChunkSize)
            {
                if (cts.IsCancellationRequested) break;

                var chunk = list.Skip(i).Take(FmiService.ChunkSize).ToList();
                StatusText.Text = L.F("ProInspection.F.50a5288f", "正在查询 {0}–{1} / {2}…", "", i + 1, i + chunk.Count, list.Count);

                var batch = await FmiService.QueryAsync(chunk, cts.Token);

                if (batch.Error != null && batch.Items.Count == 0)
                {
                    // 本页仅开发者可用：开发者模式下显示服务端原文，便于判断密钥、
                    // 额度还是标识本身的问题；其他情况一律通用文案。
                    StatusText.Text = ErrText.Detail(batch.ErrorDetail, batch.Error ?? "查询失败，请稍后重试。");
                    break;
                }

                foreach (var item in batch.Items)
                {
                    _rows.Add(item);
                    done++;
                    if (item.Failed || item.Fmi == "unknown") fail++;
                    else if (item.Fmi == "on") on++;
                    else if (item.Fmi == "off") off++;
                }
                UpdateEmptyHint();

                if (batch.Limit > 0)
                {
                    used = batch.Used;
                    limit = batch.Limit;
                    QuotaText.Text = L.F("ProInspection.F.8c769706", "今日已查询 {0} / {1}", "", used, limit);
                }

                Progress.Value = done * 100.0 / list.Count;
            }
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = "已停止。";
        }
        catch (Exception ex)
        {
            App.Log("专业验机查询异常: " + ex.Message);
            StatusText.Text = "查询失败，请稍后重试。";
        }
        finally
        {
            _running = false;
            bool cancelled = cts.IsCancellationRequested;
            cts.Dispose();
            _cts = null;

            RunBtn.Content = "开始查询";
            ClearBtn.IsEnabled = true;
            CopyBtn.IsEnabled = _rows.Count > 0;

            if (!cancelled || done > 0)
            {
                var summary = $"完成 {done} / {list.Count}，开启 {on}，关闭 {off}，失败 {fail}";
                if (_rows.Count > 0 && _rows.All(r => r.Cached))
                    summary += "，全部来自 48 小时缓存";
                StatusText.Text = summary;
            }
            Progress.Value = list.Count == 0 ? 0 : done * 100.0 / list.Count;
        }
    }

    /// <summary>
    /// 把用户粘贴的内容拆成标识列表：换行 / 空格 / 逗号 / 分号 / 冒号都当分隔符，
    /// 只保留 ASCII 字母数字并统一大写，再去重（同一台机器填两遍只查一次）。
    ///
    /// 只认 ASCII 是有意的：中文冒号、全角字母一律剔掉，否则「序列号：F17R…」
    /// 里混进汉字会被当成一个合法长度送去查询，白白花一次钱还查不到。
    /// </summary>
    private static List<string> ParseInput(string? text)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var parts = (text ?? "").Split(
            new[] { '\r', '\n', ',', '，', ';', '；', ' ', '\t', '|', ':', '：', '=' },
            StringSplitOptions.RemoveEmptyEntries);

        foreach (var part in parts)
        {
            var sn = new string(part.Where(IsAsciiAlnum).ToArray()).ToUpperInvariant();
            if (sn.Length < 8 || sn.Length > 20) continue;
            if (!seen.Add(sn)) continue;
            result.Add(sn);
            if (result.Count >= FmiService.MaxItems) break;
        }
        return result;
    }

    private static bool IsAsciiAlnum(char c) =>
        (c >= '0' && c <= '9') || (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z');

    // ---------------------------------------------------------------- 其它

    private void Clear_Click(object sender, RoutedEventArgs e)
    {
        if (_running) return;
        _pending = null;
        InputBox.Text = "";
        _rows.Clear();
        Progress.Value = 0;
        StatusText.Text = "等待输入。";
        CopyBtn.IsEnabled = false;
        UpdateEmptyHint();
        InputBox.Focus(FocusState.Programmatic);
    }

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        if (_rows.Count == 0) return;
        try
        {
            var sb = new StringBuilder();
            sb.AppendLine("标识\t激活锁\t型号/原因\t来源\t查询时间");
            foreach (var r in _rows)
                sb.AppendLine($"{r.Sn}\t{r.StatusText}\t{r.DetailText}\t{r.SourceText}\t{r.TimeText}");

            var package = new DataPackage();
            package.SetText(sb.ToString());
            Clipboard.SetContent(package);

            StatusText.Text = L.F("ProInspection.F.2ffba778", "已复制 {0} 条结果到剪贴板。", "", _rows.Count);
        }
        catch (Exception ex)
        {
            App.Log("复制验机结果失败: " + ex.Message);
            StatusText.Text = "复制失败，请重试。";
        }
    }

    private async void History_Click(object sender, RoutedEventArgs e)
    {
        if (_running) return;
        HistoryBtn.IsEnabled = false;
        StatusText.Text = "正在读取历史记录…";

        try
        {
            var batch = await FmiService.HistoryAsync(100);
            if (batch.Error != null)
            {
                StatusText.Text = ErrText.Detail(batch.ErrorDetail, batch.Error ?? "查询失败，请稍后重试。");
                return;
            }

            _rows.Clear();
            foreach (var r in batch.Items) _rows.Add(r);
            UpdateEmptyHint();
            CopyBtn.IsEnabled = _rows.Count > 0;
            Progress.Value = 100;
            StatusText.Text = _rows.Count == 0
                ? "服务端还没有查询记录。"
                : L.F("ProInspection.F.24046f00", "已加载最近 {0} 条记录（48 小时内可直接复用）。", "", _rows.Count);
        }
        catch (Exception ex)
        {
            App.Log("读取验机历史失败: " + ex.Message);
            StatusText.Text = "读取历史记录失败，请稍后重试。";
        }
        finally
        {
            HistoryBtn.IsEnabled = true;
        }
    }

    private void Back_Click(object sender, RoutedEventArgs e)
    {
        if (_running)
        {
            // 查询还在跑就退出，等于把结果丢掉；先停，再让用户自己按一次返回
            _cts?.Cancel();
            StatusText.Text = "正在停止… 停止后再返回。";
            return;
        }

        if (IsMultiTaskHosted)
        {
            MultiTaskManager.CloseCurrentAndReturn();
            return;
        }
        if (Frame?.CanGoBack == true) Frame.GoBack();
        else Frame?.Navigate(typeof(ToolboxPage));
    }
}
