using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
using iMag.Helpers;
using iMag.Services;

namespace iMag.Pages;

/// <summary>工单列表项：显示字段都预先算好，模板零逻辑。</summary>
public sealed class FeedbackTicketItem
{
    public string StatusText { get; init; } = "";
    public Brush StatusBrush { get; init; } = new SolidColorBrush(Microsoft.UI.Colors.Gray);
    public string CategoryText { get; init; } = "";
    public string CreatedAt { get; init; } = "";
    public string Content { get; init; } = "";
    public string Reply { get; init; } = "";
    public Visibility ReplyVisibility { get; init; } = Visibility.Collapsed;
}

/// <summary>
/// 设置 → 帮助与反馈：提交工单（api/feedback），并列出本机提交过的工单与管理员回复。
/// </summary>
public sealed partial class FeedbackPage : Page
{
    private bool _submitting;

    public FeedbackPage()
    {
        this.InitializeComponent();
        this.Loaded += OnLoaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        AnimationHelper.FadeSlideIn(Root, AppSettings.Instance.ReduceEffects, offsetX: 0, offsetY: 16);
        _ = RefreshHistoryAsync();
    }

    private async void Submit_Click(object sender, RoutedEventArgs e)
    {
        if (_submitting) return;
        var content = (TxtContent.Text ?? "").Trim();
        if (content.Length == 0)
        {
            StatusText.Text = L.T("Feedback.NeedContent", "请先填写内容。", "Please write something first.");
            return;
        }

        var s = AppSettings.Instance;
        var baseUrl = (s.ApiBaseUrl ?? "").Trim();
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            StatusText.Text = L.T("Feedback.Offline", "当前不在线，无法提交。", "You are offline. Feedback could not be sent.");
            return;
        }

        _submitting = true;
        BtnSubmit.IsEnabled = false;
        StatusText.Text = L.T("Feedback.Submitting", "正在提交…", "Submitting...");
        try
        {
            string category = CmbCategory.SelectedIndex switch
            {
                1 => "suggest",
                2 => "other",
                _ => "bug",
            };
            var payload = JsonSerializer.Serialize(new
            {
                category,
                contact = (TxtContact.Text ?? "").Trim(),
                content,
            });
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            ClientInfo.Apply(client);
            using var body = new StringContent(payload, Encoding.UTF8, "application/json");
            var resp = await client.PostAsync(baseUrl.TrimEnd('/') + "/api/feedback", body);
            if (resp.IsSuccessStatusCode)
            {
                StatusText.Text = L.T("Feedback.Done",
                    "已提交，感谢你的反馈。处理结果会出现在下面的记录里。",
                    "Submitted. Thanks! The result will show up in your history below.");
                TxtContent.Text = "";
                TxtContact.Text = "";
                await RefreshHistoryAsync();
            }
            else
            {
                StatusText.Text = L.T("Feedback.Failed", "提交失败，请稍后重试。", "Could not submit. Try again later.");
            }
        }
        catch (Exception ex)
        {
            App.Log("反馈提交失败: " + ex.Message);
            StatusText.Text = L.T("Feedback.Failed", "提交失败，请稍后重试。", "Could not submit. Try again later.");
        }
        finally
        {
            _submitting = false;
            BtnSubmit.IsEnabled = true;
        }
    }

    private async Task RefreshHistoryAsync()
    {
        try
        {
            var s = AppSettings.Instance;
            var baseUrl = (s.ApiBaseUrl ?? "").Trim();
            if (string.IsNullOrWhiteSpace(baseUrl))
            {
                HistoryEmpty.Visibility = Visibility.Visible;
                HistoryEmpty.Text = L.T("Feedback.HistoryOffline",
                    "当前不在线，看不到历史记录。", "You are offline; history is unavailable.");
                return;
            }

            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            ClientInfo.Apply(client);
            var json = await client.GetStringAsync(baseUrl.TrimEnd('/') + "/api/feedback");

            var items = new List<FeedbackTicketItem>();
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in doc.RootElement.EnumerateArray())
                {
                    int status = el.TryGetProperty("status", out var st) && st.TryGetInt32(out var sv) ? sv : 0;
                    string category = el.TryGetProperty("category", out var c) ? c.GetString() ?? "other" : "other";
                    string reply = el.TryGetProperty("reply", out var r) ? r.GetString() ?? "" : "";
                    string content = el.TryGetProperty("content", out var cc) ? cc.GetString() ?? "" : "";
                    string createdAt = el.TryGetProperty("createdAt", out var t) ? t.GetString() ?? "" : "";

                    (string statusText, Color statusColor) = status switch
                    {
                        1 => (L.T("Feedback.Status.Processing", "处理中", "In progress"), Microsoft.UI.Colors.Orange),
                        2 => (L.T("Feedback.Status.Done", "已解决", "Resolved"), Microsoft.UI.Colors.SeaGreen),
                        _ => (L.T("Feedback.Status.Pending", "待处理", "Pending"), Microsoft.UI.Colors.DodgerBlue),
                    };
                    items.Add(new FeedbackTicketItem
                    {
                        StatusText = statusText,
                        StatusBrush = new SolidColorBrush(statusColor),
                        CategoryText = category switch
                        {
                            "bug" => L.T("Feedback.Cat.Bug", "问题反馈", "Bug report"),
                            "suggest" => L.T("Feedback.Cat.Suggest", "功能建议", "Suggestion"),
                            _ => L.T("Feedback.Cat.Other", "其它", "Other"),
                        },
                        CreatedAt = createdAt,
                        Content = content,
                        Reply = reply,
                        ReplyVisibility = string.IsNullOrWhiteSpace(reply) ? Visibility.Collapsed : Visibility.Visible,
                    });
                }
            }

            HistoryList.ItemsSource = items;
            HistoryEmpty.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            HistoryEmpty.Text = L.T("Feedback.HistoryEmpty", "还没有提交过反馈。", "No feedback yet.");
        }
        catch
        {
            // 拉取失败不打扰用户
        }
    }

    private void Back_Click(object sender, RoutedEventArgs e)
    {
        if (Frame.CanGoBack) Frame.GoBack();
    }
}
