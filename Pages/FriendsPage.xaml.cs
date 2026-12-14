using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Navigation;
using System.Text.Json;
using iMag.Services;

namespace iMag.Pages;

/// <summary>
/// 好友中心：好友列表 / 收到的申请 / 通知 / 隐私设置。
/// - 好友：显示对方最后活跃时间，可查看其完整设备信息、删除好友。
/// - 申请：接受 / 拒绝 / 屏蔽。
/// - 设置：是否允许好友申请、已屏蔽列表（可解除）。
/// </summary>
public sealed partial class FriendsPage : Page
{
    public FriendsPage()
    {
        this.InitializeComponent();
        Helpers.OfflineOverlay.Attach(this);
    }

    /// <summary>当前用户是否为管理员（管理员看到的是「收到的提问」，并可主动给用户发消息）。</summary>
    private bool _isAdmin;

    /// <summary>
    /// 好友行里的「活跃状态」文本。列表打开期间定时刷新它，
    /// 避免一进页面就定格的旧快照和好友主页的实时值对不上。
    /// </summary>
    private readonly Dictionary<string, TextBlock> _presenceLabels = new(StringComparer.OrdinalIgnoreCase);
    private DispatcherTimer? _presenceTimer;

    /// <summary>
    /// 最近一次拿到的管理员名单。「消息」页里点「全部标为已读 / 删除 / 发完消息」都会局部重建，
    /// 复用这份缓存可以少发一次请求，也避免重建时列表短暂空掉再弹回来。
    /// </summary>
    private IReadOnlyList<AccountService.AdminEntry>? _admins;

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        Helpers.AnimationHelper.FadeSlideIn(this, AppSettings.Instance.ReduceEffects, offsetX: 0, offsetY: 16);
        _ = LoadAsync();
        StartPresenceTimer();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        StopPresenceTimer();
    }

    /// <summary>每分钟静默刷新一次好友的活跃状态（只改文字，不重建列表，不会闪）。</summary>
    private void StartPresenceTimer()
    {
        StopPresenceTimer();
        _presenceTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(60) };
        _presenceTimer.Tick += async (_, _) => await RefreshPresenceAsync();
        _presenceTimer.Start();
    }

    private void StopPresenceTimer()
    {
        try { _presenceTimer?.Stop(); } catch { }
        _presenceTimer = null;
    }

    private async System.Threading.Tasks.Task RefreshPresenceAsync()
    {
        if (_presenceLabels.Count == 0) return;
        try
        {
            var friends = await AccountService.Instance.GetFriendsAsync();
            var admins = _admins ?? await AccountService.Instance.GetAdminsAsync();
            foreach (var f in MergeAdminsAsFriends(friends, admins))
            {
                if (!_presenceLabels.TryGetValue(f.UserName, out var label)) continue;
                label.Text = f.IsAdmin
                    ? "平台管理员 | " + (string.IsNullOrWhiteSpace(f.LastActive) && f.LastActiveTs <= 0 ? "可随时联系" : f.SubText)
                    : f.SubText;
            }
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine("刷新好友活跃状态失败: " + ex.Message); }
    }

    private async System.Threading.Tasks.Task LoadAsync()
    {
        StatusText.Text = "正在加载…";
        var acc = AccountService.Instance;
        if (!acc.IsSignedIn)
        {
            StatusText.Text = "尚未登录，无法使用好友功能。";
            return;
        }

        var friends = await acc.GetFriendsAsync();
        var requests = await acc.GetFriendRequestsAsync();
        var notifs = await acc.GetNotificationsAsync();
        var blocked = await acc.GetBlockedAsync();
        var profile = await acc.GetProfileAsync();
        bool allowFriend = profile?.AllowFriendRequests ?? true;
        _isAdmin = profile?.IsAdmin ?? (AccountService.Instance.CurrentUser?.IsAdmin ?? false);

        // 管理员默认是每个人的好友：把管理员名单合并进好友列表（排除自己、排除已是真好友的），
        // 这样「好友」页直接能联系到管理员，无需绕到通知页的「联系管理员」。
        var admins = await acc.GetAdminsAsync();
        _admins = admins;
        var combined = MergeAdminsAsFriends(friends, admins);

        BuildFriends(combined);
        BuildRequests(requests);
        BuildNotifications(notifs, _isAdmin);
        BuildSettings(blocked, allowFriend);
        await BuildMessagesAsync(admins);

        // 通知里的未读项，看过后自动标为已读：本次仍按未读展示，服务端持久化为已读，
        // 确认成功后再以「已读」重建一遍，呈现「看过即变已读」的效果。
        if (notifs.Any(n => !n.Read))
        {
            var (ok, _) = await acc.MarkNotificationReadAsync(0);
            if (ok)
            {
                var read = notifs.Select(n => new AppNotification
                {
                    Id = n.Id,
                    Type = n.Type,
                    Read = true,
                    CreatedAt = n.CreatedAt,
                    Payload = n.Payload
                }).ToList();
                BuildNotifications(read, _isAdmin);
            }
        }

        StatusText.Text = "";
    }

    // ---- 好友列表 ----

    /// <summary>
    /// 把管理员名单合并进好友列表：管理员默认是每个人的好友，可直接在「好友」页联系。
    /// 排除自己、排除已是真实好友的用户，避免重复行。
    /// </summary>
    private static List<FriendItem> MergeAdminsAsFriends(IReadOnlyList<FriendItem> friends, IReadOnlyList<AccountService.AdminEntry> admins)
    {
        var list = new List<FriendItem>(friends);
        var selfName = AccountService.Instance.CurrentUser?.Id ?? "";
        var seen = new HashSet<string>(friends.Select(f => f.UserName), StringComparer.OrdinalIgnoreCase);
        foreach (var a in admins)
        {
            if (string.IsNullOrWhiteSpace(a.UserName)) continue;
            if (a.UserName.Equals(selfName, StringComparison.OrdinalIgnoreCase)) continue;
            if (seen.Contains(a.UserName)) continue;
            list.Add(new FriendItem
            {
                UserName = a.UserName,
                DisplayName = a.DisplayName,
                AvatarUrl = a.AvatarUrl,
                LastActive = a.LastActive,
                IsAdmin = true
            });
            seen.Add(a.UserName);
        }
        return list;
    }

    private void BuildFriends(IReadOnlyList<FriendItem> friends)
    {
        FriendsPanel.Children.Clear();
        _presenceLabels.Clear();
        if (friends.Count == 0)
        {
            FriendsPanel.Children.Add(EmptyHint("还没有好友。在他人的主页点\"加好友\"发送申请。"));
            return;
        }
        foreach (var f in friends)
            FriendsPanel.Children.Add(BuildFriendRow(f));
    }

    private FrameworkElement BuildFriendRow(FriendItem f)
    {
        var nameLine = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, VerticalAlignment = VerticalAlignment.Center };
        nameLine.Children.Add(BuildAvatar(f.AvatarUrl, 40));
        var text = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock { Text = f.DisplayName, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
        // 管理员也显示在线状态，而不是一句固定文案。
        // 文案统一走 FriendItem.SubText / PresenceText，与好友主页完全同源同措辞。
        var subText = f.IsAdmin
            ? "平台管理员 | " + (string.IsNullOrWhiteSpace(f.LastActive) && f.LastActiveTs <= 0 ? "可随时联系" : f.SubText)
            : f.SubText;
        var subLabel = new TextBlock { Text = subText, FontSize = 12, Foreground = new SolidColorBrush(Colors.Gray) };
        text.Children.Add(subLabel);
        _presenceLabels[f.UserName] = subLabel;
        nameLine.Children.Add(text);
        // 管理员默认是好友：加一个「管理员」徽章，和真实好友区分开
        if (f.IsAdmin)
            nameLine.Children.Add(MakeAdminBadge());
        // 点击好友进入 TA 的主页（与「我的好友」里点设备看详情一致的交互）
        nameLine.Tapped += (_, _) => this.Frame?.Navigate(typeof(UserProfilePage), f.UserName);
        ToolTipService.SetToolTip(nameLine, "点击查看 TA 的主页");

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        if (f.IsAdmin)
        {
            // 管理员不是真实好友关系，不提供「删除好友」，只提供「联系」入口
            var contactBtn = new Button { Content = L.T("Friends.Content.004227f7", "联系"), Padding = new Thickness(10, 4, 10, 4) };
            contactBtn.Click += async (_, _) => await ContactSpecificAdminAsync(f.UserName, f.DisplayName);
            actions.Children.Add(contactBtn);
        }
        else
        {
            var delBtn = new Button { Content = L.T("Friends.Content.28b4eda6", "删除好友"), Padding = new Thickness(10, 4, 10, 4) };
            delBtn.Click += async (_, _) => await RemoveFriendAsync(f.UserName);
            actions.Children.Add(delBtn);
        }

        var row = new Grid { ColumnSpacing = 10, Padding = new Thickness(10, 8, 10, 8) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(nameLine, 0);
        Grid.SetColumn(actions, 1);
        row.Children.Add(nameLine);
        row.Children.Add(actions);

        return Card(row);
    }

    private async System.Threading.Tasks.Task RemoveFriendAsync(string userName)
    {
        var confirm = new AppDialogContent
        {
            RequestedTheme = global::iMag.Helpers.ThemeHelper.DialogTheme(),
            Title = L.T("Friends.Content.28b4eda6", "删除好友"),
            Content = L.F("Friends.F.c8cee3c4", "确定删除与 {0} 的好友关系吗？", "", userName),
            PrimaryButtonText = L.T("Account.Content.002a9cc4", "删除"),
            CloseButtonText = L.T("ActivationDialog.CloseButtonText.002b540a", "取消"),
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = this.XamlRoot
        };
        if (await SafeShowResultAsync(confirm) != ContentDialogResult.Primary) return;

        var (ok, msg) = await AccountService.Instance.DeleteFriendAsync(userName);
        StatusText.Text = msg;
        if (ok) await LoadAsync();
    }

    // ---- 好友申请 ----

    private void BuildRequests(IReadOnlyList<FriendRequestItem> requests)
    {
        RequestsPanel.Children.Clear();
        if (requests.Count == 0)
        {
            RequestsPanel.Children.Add(EmptyHint(L.T("Friends.Empty.Requests", "暂时没有新的好友申请。", "No friend requests yet.")));
            return;
        }
        foreach (var r in requests)
            RequestsPanel.Children.Add(BuildRequestRow(r));
    }

    private FrameworkElement BuildRequestRow(FriendRequestItem r)
    {
        var nameLine = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, VerticalAlignment = VerticalAlignment.Center };
        nameLine.Children.Add(BuildAvatar(r.AvatarUrl, 40));
        var text = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock { Text = r.DisplayName, FontWeight = FontWeights.SemiBold });
        if (!string.IsNullOrWhiteSpace(r.Message))
            text.Children.Add(new TextBlock { Text = L.T("Friends.Request.Note", "留言：{0}", "Note: {0}").Replace("{0}", r.Message), FontSize = 12, Foreground = new SolidColorBrush(Colors.Gray), TextWrapping = TextWrapping.Wrap });
        nameLine.Children.Add(text);

        var accept = new Button { Content = L.T("Friends.Content.00335146", "接受"), Padding = new Thickness(10, 4, 10, 4) };
        accept.Click += async (_, _) => await RespondAsync(r.Id, "accept");
        var reject = new Button { Content = L.T("Friends.Content.00331053", "拒绝"), Padding = new Thickness(10, 4, 10, 4) };
        reject.Click += async (_, _) => await RespondAsync(r.Id, "reject");
        var block = new Button { Content = L.T("Friends.Content.002fc1aa", "屏蔽"), Padding = new Thickness(10, 4, 10, 4) };
        block.Click += async (_, _) => await RespondAsync(r.Id, "block");

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        actions.Children.Add(accept);
        actions.Children.Add(reject);
        actions.Children.Add(block);

        var row = new Grid { ColumnSpacing = 10, Padding = new Thickness(10, 8, 10, 8) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(nameLine, 0);
        Grid.SetColumn(actions, 1);
        row.Children.Add(nameLine);
        row.Children.Add(actions);

        return Card(row);
    }

    private async System.Threading.Tasks.Task RespondAsync(int requestId, string action)
    {
        var (ok, msg) = await AccountService.Instance.RespondFriendRequestAsync(requestId, action);
        StatusText.Text = msg;
        if (ok) await LoadAsync();
    }

    // ---- 通知 ----

    private void BuildNotifications(IReadOnlyList<AppNotification> notes, bool isAdmin)
    {
        NotifPanel.Children.Clear();

        // 私信统一放在「消息」页签里，这里只保留通知本身的操作（一键清空）
        var toolbar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        if (notes.Count > 0)
        {
            var clearBtn = new Button { Content = L.T("Friends.Content.9aee49a7", "一键清空"), Padding = new Thickness(10, 4, 10, 4) };
            clearBtn.Click += async (_, _) => await ClearNotificationsAsync();
            toolbar.Children.Add(clearBtn);
        }
        if (toolbar.Children.Count > 0)
            NotifPanel.Children.Add(Card(toolbar));

        if (notes.Count == 0)
        {
            NotifPanel.Children.Add(EmptyHint(L.T("Friends.Empty.Notifications", "暂无通知。", "No notifications yet.")));
            return;
        }

        foreach (var n in notes)
        {
            var body = new StackPanel { Spacing = 2 };
            body.Children.Add(new TextBlock
            {
                Text = n.Title,
                FontWeight = n.Read ? FontWeights.Normal : FontWeights.SemiBold
            });
            if (n.Payload.TryGetValue("fromName", out var fn) && fn.ValueKind == JsonValueKind.String)
                body.Children.Add(new TextBlock
                {
                    Text = "@" + (n.Payload.TryGetValue("from", out var f) && f.ValueKind == JsonValueKind.String ? f.GetString() : "") +
                           "（" + fn.GetString() + "）",
                    FontSize = 12,
                    Foreground = new SolidColorBrush(Colors.Gray)
                });
            if (!n.Read)
                body.Children.Add(new TextBlock { Text = L.T("Friends.Text.00355679", "未读"), FontSize = 11, Foreground = new SolidColorBrush(Colors.Orange) });

            var del = new Button
            {
                Content = L.T("Account.Content.002a9cc4", "删除"),
                Padding = new Thickness(8, 2, 8, 2),
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center
            };
            del.Click += async (_, _) => await DeleteNotificationAsync(n.Id);

            var row = new Grid { ColumnSpacing = 10, Padding = new Thickness(10, 8, 10, 8) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(body, 0);
            Grid.SetColumn(del, 1);
            row.Children.Add(body);
            row.Children.Add(del);

            NotifPanel.Children.Add(Card(row));
        }
    }

    private async System.Threading.Tasks.Task ReloadNotificationsAsync()
    {
        var notifs = await AccountService.Instance.GetNotificationsAsync();
        BuildNotifications(notifs, _isAdmin);
    }

    private async System.Threading.Tasks.Task DeleteNotificationAsync(int id)
    {
        var (ok, msg) = await AccountService.Instance.DeleteNotificationAsync(id);
        StatusText.Text = msg;
        if (ok) await ReloadNotificationsAsync();
    }

    private async System.Threading.Tasks.Task ClearNotificationsAsync()
    {
        var (ok, msg) = await AccountService.Instance.ClearNotificationsAsync();
        StatusText.Text = msg;
        if (ok) await ReloadNotificationsAsync();
    }

    /// <summary>普通用户：选择管理员并打开对话（无需好友关系）。</summary>
    private async System.Threading.Tasks.Task ContactAdminAsync()
    {
        var admins = await AccountService.Instance.GetAdminsAsync();
        if (admins.Count == 0)
        {
            StatusText.Text = "目前没有可联系的管理员。";
            return;
        }

        var combo = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var a in admins)
            combo.Items.Add(new ComboBoxItem
            {
                Content = a.DisplayName + "（@" + a.UserName + "）| " + a.PresenceText,
                Tag = a.UserName
            });
        if (combo.Items.Count > 0) combo.SelectedIndex = 0;

        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(new TextBlock { Text = L.T("Friends.Text.2b475e97", "选择管理员："), FontSize = 13 });
        panel.Children.Add(combo);

        var dialog = new AppDialogContent
        {
            RequestedTheme = global::iMag.Helpers.ThemeHelper.DialogTheme(),
            Title = L.T("Friends.Title.7d7caca0", "联系管理员"),
            Content = panel,
            PrimaryButtonText = L.T("Friends.PrimaryButtonText.45e47289", "打开对话"),
            CloseButtonText = L.T("ActivationDialog.CloseButtonText.002b540a", "取消"),
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = this.XamlRoot
        };
        if (await SafeShowResultAsync(dialog) != ContentDialogResult.Primary) return;

        var item = combo.SelectedItem as ComboBoxItem;
        var userName = item?.Tag as string ?? "";
        if (string.IsNullOrWhiteSpace(userName)) { StatusText.Text = "请选择管理员"; return; }
        var admin = admins.FirstOrDefault(a => string.Equals(a.UserName, userName, StringComparison.OrdinalIgnoreCase));
        await OpenThreadAsync(userName, admin?.DisplayName ?? userName);
    }

    /// <summary>在好友列表里点管理员的「联系」：直接打开与该管理员的对话。</summary>
    private System.Threading.Tasks.Task ContactSpecificAdminAsync(string userName, string displayName)
        => OpenThreadAsync(userName, displayName);

    // ---- 私信（双向）----

    /// <summary>
    /// 打开与某个用户的对话：左侧是对方发来的、右侧是自己发出的，底部输入框可直接回复。
    /// 普通用户 → 管理员、管理员 → 任意用户都走这里（都不需要好友关系）。
    /// </summary>
    private async System.Threading.Tasks.Task OpenThreadAsync(string userName, string displayName)
    {
        if (string.IsNullOrWhiteSpace(userName)) return;

        var thread = await AccountService.Instance.GetThreadAsync(userName);
        if (thread == null)
        {
            StatusText.Text = L.F("Friends.F.d368575a", "无法打开与 {0} 的对话，请检查网络或登录状态。", "", displayName);
            return;
        }

        string title = string.IsNullOrWhiteSpace(thread.DisplayName) ? displayName : thread.DisplayName;

        var peerLine = new TextBlock
        {
            Text = "@" + thread.UserName + (thread.IsAdmin ? " | 管理员" : "") + " | " + PresenceOf(thread.LastActive),
            FontSize = 12,
            Foreground = new SolidColorBrush(Colors.Gray),
            TextWrapping = TextWrapping.Wrap
        };

        var list = new StackPanel { Spacing = 8 };
        var scroll = new ScrollViewer
        {
            Content = list,
            MaxHeight = 320,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };

        var input = new TextBox
        {
            AcceptsReturn = true,
            Height = 84,
            TextWrapping = TextWrapping.Wrap,
            PlaceholderText = "输入消息…"
        };
        var send = new Button { Content = L.T("Friends.Content.002b73f4", "发送"), Padding = new Thickness(16, 6, 16, 6), VerticalAlignment = VerticalAlignment.Bottom };
        var tip = new TextBlock { Text = "", FontSize = 12, Foreground = new SolidColorBrush(Colors.Gray), TextWrapping = TextWrapping.Wrap };

        var editor = new Grid { ColumnSpacing = 8, Margin = new Thickness(0, 8, 0, 0) };
        editor.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        editor.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(input, 0);
        Grid.SetColumn(send, 1);
        editor.Children.Add(input);
        editor.Children.Add(send);

        var panel = new StackPanel { Spacing = 6, Width = 460 };
        panel.Children.Add(peerLine);
        panel.Children.Add(scroll);
        panel.Children.Add(editor);
        panel.Children.Add(tip);

        var dialog = new AppDialogContent
        {
            RequestedTheme = global::iMag.Helpers.ThemeHelper.DialogTheme(),
            Title = "与 " + title + " 的对话",
            Content = panel,
            CloseButtonText = L.T("ShareActions.CloseButtonText.002a43c6", "关闭"),
            XamlRoot = this.XamlRoot
        };

        // ---- 已读回执 ----
        // 每个「自己发出的」气泡右下角带一个状态文字：对方还没打开对话 = 未读，
        // 对方打开过（服务端把 is_read 置 1）= 已读。对话打开期间每 5 秒刷新一次，
        // 所以对方读到的瞬间这边就会变，不需要关掉重开。
        var readLabels = new Dictionary<int, TextBlock>();
        int renderedCount = -1;

        TextBlock TimeLine(string? time, bool outgoing, bool read)
        {
            var tb = new TextBlock
            {
                Text = outgoing ? ComposeTimeStatus(time, read) : (time ?? ""),
                FontSize = 10,
                Foreground = new SolidColorBrush(Colors.Gray),
                HorizontalAlignment = HorizontalAlignment.Right
            };
            return tb;
        }

        void Rebuild(IReadOnlyList<AccountService.ThreadMessage> items, bool keepScroll)
        {
            double before = 0;
            try { before = scroll.VerticalOffset; } catch { }

            list.Children.Clear();
            readLabels.Clear();

            if (items.Count == 0)
            {
                list.Children.Add(EmptyHint("还没有消息，说点什么吧。"));
            }
            else
            {
                foreach (var m in items)
                {
                    var bubble = MakeBubble(m.Content, m.Outgoing, m.CreatedAt,
                        m.Outgoing ? TimeLine(m.CreatedAt, true, m.Read) : null);
                    if (m.Outgoing && bubble is Border { Child: StackPanel body })
                    {
                        var label = body.Children.OfType<TextBlock>().LastOrDefault();
                        if (label != null) readLabels[m.Id] = label;
                    }
                    list.Children.Add(bubble);
                }
            }

            renderedCount = items.Count;
            try
            {
                if (keepScroll) scroll.ChangeView(null, before, null, true);
                else scroll.ChangeView(null, scroll.ScrollableHeight, null, true);
            }
            catch { }
        }

        void UpdateReadStates(IReadOnlyList<AccountService.ThreadMessage> items)
        {
            foreach (var m in items)
            {
                if (!m.Outgoing) continue;
                if (!readLabels.TryGetValue(m.Id, out var label)) continue;
                var text = ComposeTimeStatus(m.CreatedAt, m.Read);
                if (!string.Equals(label.Text, text, StringComparison.Ordinal)) label.Text = text;
            }
        }

        Rebuild(thread.Items, keepScroll: false);

        var timer = this.DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromSeconds(5);
        bool refreshing = false;
        timer.Tick += async (_, _) =>
        {
            if (refreshing) return;
            refreshing = true;
            try
            {
                var fresh = await AccountService.Instance.GetThreadAsync(userName);
                if (fresh == null) return;
                if (fresh.Items.Count != renderedCount) Rebuild(fresh.Items, keepScroll: true);
                else UpdateReadStates(fresh.Items);
            }
            catch (Exception ex) { App.Log("刷新对话失败（忽略）: " + ex.Message); }
            finally { refreshing = false; }
        };
        timer.Start();

        send.Click += async (_, _) =>
        {
            var text = (input.Text ?? "").Trim();
            if (text.Length == 0) return;
            send.IsEnabled = false;
            try
            {
                var (ok, msg) = await AccountService.Instance.SendMessageAsync(userName, text);
                tip.Text = msg;
                if (!ok) return;
                input.Text = "";
                // 立刻重新拉一次：拿回服务端分配的消息 id 与初始的「未读」状态
                var fresh = await AccountService.Instance.GetThreadAsync(userName);
                if (fresh != null) Rebuild(fresh.Items, keepScroll: false);
            }
            finally { send.IsEnabled = true; }
        };

        try { await SafeShowAsync(dialog); }
        finally { timer.Stop(); }
        // 打开对话时服务端会把对方发来的消息标为已读，关掉弹窗后刷新一次未读数
        await BuildMessagesAsync();
    }

    /// <summary>自己发出的消息时间行：「14:03 · 已读」/「14:03 · 未读」。</summary>
    private static string ComposeTimeStatus(string? time, bool read)
    {
        var t = string.IsNullOrWhiteSpace(time) ? "" : time!.Trim();
        var status = read ? "已读" : "未读";
        return string.IsNullOrEmpty(t) ? status : t + " | " + status;
    }

    /// <summary>
    /// 一条消息气泡：自己发的靠右、淡蓝底，对方发的靠左、卡片底。
    /// <paramref name="timeOverride"/> 用来放「时间 · 已读/未读」那一行 —— 它需要
    /// 在对话刷新时被就地改写，所以由调用方建好后传进来（其余场景传 null 走默认时间行）。
    /// </summary>
    private static FrameworkElement MakeBubble(string text, bool outgoing, string? time, TextBlock? timeOverride = null)
    {
        var body = new StackPanel { Spacing = 2 };
        body.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = 13 });
        if (timeOverride != null)
            body.Children.Add(timeOverride);
        else if (!string.IsNullOrWhiteSpace(time))
            body.Children.Add(new TextBlock
            {
                Text = time,
                FontSize = 10,
                Foreground = new SolidColorBrush(Colors.Gray),
                HorizontalAlignment = HorizontalAlignment.Right
            });

        return new Border
        {
            Child = body,
            Padding = new Thickness(10, 7, 10, 7),
            CornerRadius = new CornerRadius(10),
            MaxWidth = 320,
            HorizontalAlignment = outgoing ? HorizontalAlignment.Right : HorizontalAlignment.Left,
            Background = outgoing
                ? new SolidColorBrush(ColorHelper.FromArgb(40, 76, 194, 255))
                : ThemeBrush("CardBackgroundFillColorDefaultBrush", ColorHelper.FromArgb(255, 40, 40, 40)),
            BorderBrush = outgoing
                ? new SolidColorBrush(ColorHelper.FromArgb(90, 76, 194, 255))
                : ThemeBrush("CardStrokeColorDefaultBrush", ColorHelper.FromArgb(255, 70, 70, 70)),
            BorderThickness = new Thickness(1)
        };
    }

    /// <summary>把「最后活跃时间」翻成「在线 / X 分钟前活跃」，与好友主页用同一套文案。</summary>
    private static string PresenceOf(string? lastActive) => FriendItem.PresenceText(lastActive);

    // ---- 消息页签 ----

    /// <summary>
    /// 「消息」页签：
    /// · 所有人：我收到的消息（管理员看到的是用户提问），每条都能直接「回复」；
    /// · 普通用户：下面列出可联系的管理员 —— 点整行看 TA 的主页，右侧「发消息」直接开对话；
    /// · 管理员：额外可以主动给任意用户发消息（不用加好友）。
    /// </summary>
    private async System.Threading.Tasks.Task BuildMessagesAsync(
        IReadOnlyList<AccountService.AdminEntry>? admins = null)
    {
        MessagePanel.Children.Clear();

        var (msgs, err) = await AccountService.Instance.GetInboxAsync();
        BuildInboxSection(msgs, err);

        if (_isAdmin)
        {
            MessagePanel.Children.Add(BuildComposeToUserCard());
            return;
        }

        var list = admins ?? _admins ?? await AccountService.Instance.GetAdminsAsync();
        _admins = list;
        var selfName = AccountService.Instance.CurrentUser?.Id ?? "";
        var targets = list
            .Where(a => !string.IsNullOrWhiteSpace(a.UserName) &&
                        !a.UserName.Equals(selfName, StringComparison.OrdinalIgnoreCase))
            .ToList();

        var head = new StackPanel { Spacing = 4 };
        head.Children.Add(new TextBlock { Text = L.T("Friends.Title.7d7caca0", "联系管理员"), FontWeight = FontWeights.SemiBold, FontSize = 15 });
        head.Children.Add(new TextBlock
        {
            Text = L.T("Friends.Text.19ddcdaf", "点管理员可直接查看主页或发送消息。"),
            FontSize = 12,
            Foreground = new SolidColorBrush(Colors.Gray),
            TextWrapping = TextWrapping.Wrap
        });
        var compose = new Button { Content = L.T("Friends.Content.15965668", "写消息"), Padding = new Thickness(12, 4, 12, 4), Margin = new Thickness(0, 6, 0, 0) };
        compose.Click += async (_, _) => await ContactAdminAsync();
        head.Children.Add(compose);
        MessagePanel.Children.Add(Card(head));

        if (targets.Count == 0)
        {
            MessagePanel.Children.Add(EmptyHint("目前没有可联系的管理员。"));
            return;
        }

        MessagePanel.Children.Add(new TextBlock
        {
            Text = L.T("Friends.Text.209b2f13", "管理员"),
            FontSize = 12,
            Foreground = new SolidColorBrush(Colors.Gray),
            Margin = new Thickness(2, 8, 0, 0)
        });

        foreach (var a in targets)
            MessagePanel.Children.Add(BuildAdminMessageRow(a));
    }

    /// <summary>「我收到的消息」区块：标题 + 未读数 + 全部已读/清空 + 逐条消息。</summary>
    private void BuildInboxSection(IReadOnlyList<AccountService.MessageItem> msgs, string? err)
    {
        int unread = msgs.Count(m => !m.Read);

        var head = new StackPanel { Spacing = 4 };
        var titleLine = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        titleLine.Children.Add(new TextBlock
        {
            Text = _isAdmin ? "我收到的提问" : "我收到的消息",
            FontWeight = FontWeights.SemiBold,
            FontSize = 15
        });
        titleLine.Children.Add(new TextBlock
        {
            Text = !string.IsNullOrEmpty(err)
                ? err
                : msgs.Count == 0
                    ? "暂无消息"
                    : L.F("Friends.F.2c563b4a", "共 {0} 条", "", msgs.Count) + (unread > 0 ? L.F("Friends.F.384c035e", " | {0} 条未读", "", unread) : " | 全部已读"),
            FontSize = 12,
            Foreground = new SolidColorBrush(string.IsNullOrEmpty(err) ? Colors.Gray : Colors.Orange),
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap
        });
        head.Children.Add(titleLine);

        if (string.IsNullOrEmpty(err) && msgs.Count > 0)
        {
            var tools = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 6, 0, 0) };
            var markAll = new Button { Content = L.T("Friends.Content.adbc7738", "全部标为已读"), Padding = new Thickness(10, 4, 10, 4) };
            markAll.Click += async (_, _) =>
            {
                var (ok, msg) = await AccountService.Instance.MarkMessageReadAsync(0);
                StatusText.Text = msg;
                if (ok) await BuildMessagesAsync();
            };
            var clearAll = new Button { Content = L.T("Friends.Content.c019cbec", "清空收件箱"), Padding = new Thickness(10, 4, 10, 4) };
            clearAll.Click += async (_, _) =>
            {
                var (ok, msg) = await AccountService.Instance.ClearMessagesAsync();
                StatusText.Text = msg;
                if (ok) await BuildMessagesAsync();
            };
            tools.Children.Add(markAll);
            tools.Children.Add(clearAll);
            head.Children.Add(tools);
        }
        MessagePanel.Children.Add(Card(head));

        if (!string.IsNullOrEmpty(err)) return;
        if (msgs.Count == 0)
        {
            MessagePanel.Children.Add(EmptyHint(_isAdmin
                ? "还没有人给你发消息。"
                : "还没有收到消息。给管理员发一条试试。"));
            return;
        }

        foreach (var m in msgs)
            MessagePanel.Children.Add(BuildInboxRow(m));
    }

    /// <summary>收件箱的一条消息：点头像/名字可看对方主页，「回复」直接开对话。</summary>
    private FrameworkElement BuildInboxRow(AccountService.MessageItem m)
    {
        var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        head.Children.Add(BuildAvatar(m.AvatarUrl, 28));
        head.Children.Add(new TextBlock { Text = m.FromName, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        head.Children.Add(new TextBlock
        {
            Text = "@" + m.FromUser,
            FontSize = 12,
            Foreground = new SolidColorBrush(Colors.Gray),
            VerticalAlignment = VerticalAlignment.Center
        });
        if (m.FromAdmin) head.Children.Add(MakeAdminBadge());
        if (!m.Read)
            head.Children.Add(new TextBlock
            {
                Text = L.T("Friends.Text.00355679", "未读"),
                FontSize = 11,
                Foreground = new SolidColorBrush(Colors.Orange),
                VerticalAlignment = VerticalAlignment.Center
            });
        head.Children.Add(new TextBlock
        {
            Text = m.CreatedAt,
            FontSize = 11,
            Foreground = new SolidColorBrush(Colors.Gray),
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        });
        head.Tapped += (_, _) => this.Frame?.Navigate(typeof(UserProfilePage), m.FromUser);
        ToolTipService.SetToolTip(head, "点击查看 TA 的主页");

        var body = new StackPanel { Spacing = 2 };
        body.Children.Add(head);
        body.Children.Add(new TextBlock { Text = m.Content, TextWrapping = TextWrapping.Wrap, FontSize = 13 });

        var reply = new Button { Content = L.T("Friends.Content.002ccca7", "回复"), Padding = new Thickness(8, 2, 8, 2), FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
        var user = m.FromUser;
        var name = m.FromName;
        reply.Click += async (_, _) => await OpenThreadAsync(user, name);

        var del = new Button { Content = L.T("Account.Content.002a9cc4", "删除"), Padding = new Thickness(8, 2, 8, 2), FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
        del.Click += async (_, _) =>
        {
            var (ok, msg) = await AccountService.Instance.DeleteMessageAsync(m.Id);
            StatusText.Text = msg;
            if (ok) await BuildMessagesAsync();
        };

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        actions.Children.Add(reply);
        actions.Children.Add(del);

        var row = new Grid { ColumnSpacing = 10, Padding = new Thickness(10, 8, 10, 8) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(body, 0);
        Grid.SetColumn(actions, 1);
        row.Children.Add(body);
        row.Children.Add(actions);
        return Card(row);
    }

    /// <summary>「消息」页里的管理员条目：头像 + 昵称 + 用户 ID + 在线状态 + 「发消息」。</summary>
    private FrameworkElement BuildAdminMessageRow(AccountService.AdminEntry a)
    {
        string display = string.IsNullOrWhiteSpace(a.DisplayName) ? a.UserName : a.DisplayName;

        var info = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, VerticalAlignment = VerticalAlignment.Center };
        info.Children.Add(BuildAvatar(a.AvatarUrl, 40));

        var text = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        var nameLine = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        nameLine.Children.Add(new TextBlock
        {
            Text = display,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        nameLine.Children.Add(MakeAdminBadge());
        text.Children.Add(nameLine);

        text.Children.Add(new TextBlock
        {
            Text = "@" + a.UserName,
            FontSize = 12,
            Foreground = new SolidColorBrush(Colors.Gray)
        });

        // 在线状态：绿点 + 在线，否则显示上次上线时间
        var presence = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        if (a.IsOnline)
            presence.Children.Add(new Border
            {
                Width = 7,
                Height = 7,
                CornerRadius = new CornerRadius(3.5),
                Background = new SolidColorBrush(ColorHelper.FromArgb(255, 67, 209, 122)),
                VerticalAlignment = VerticalAlignment.Center
            });
        presence.Children.Add(new TextBlock
        {
            Text = a.PresenceText,
            FontSize = 11,
            Foreground = new SolidColorBrush(a.IsOnline
                ? ColorHelper.FromArgb(255, 67, 209, 122)
                : Colors.Gray)
        });
        text.Children.Add(presence);

        info.Children.Add(text);
        info.Tapped += (_, _) => this.Frame?.Navigate(typeof(UserProfilePage), a.UserName);
        ToolTipService.SetToolTip(info, "点击查看 TA 的主页");

        var send = new Button { Content = L.T("Friends.Content.162b1260", "发消息"), Padding = new Thickness(10, 4, 10, 4), VerticalAlignment = VerticalAlignment.Center };
        var user = a.UserName;
        send.Click += async (_, _) => await OpenThreadAsync(user, display);

        var row = new Grid { ColumnSpacing = 10, Padding = new Thickness(10, 8, 10, 8) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(info, 0);
        Grid.SetColumn(send, 1);
        row.Children.Add(info);
        row.Children.Add(send);
        return Card(row);
    }

    /// <summary>管理员：主动给任意用户发消息的入口卡。</summary>
    private FrameworkElement BuildComposeToUserCard()
    {
        var panel = new StackPanel { Spacing = 4 };
        panel.Children.Add(new TextBlock { Text = L.T("Friends.Text.11fd24d0", "给用户发消息"), FontWeight = FontWeights.SemiBold, FontSize = 15 });
        panel.Children.Add(new TextBlock
        {
            Text = L.T("Friends.Text.af62cbed", "填写用户 ID 即可发送消息。"),
            FontSize = 12,
            Foreground = new SolidColorBrush(Colors.Gray),
            TextWrapping = TextWrapping.Wrap
        });
        var btn = new Button { Content = L.T("Friends.Content.15965668", "写消息"), Padding = new Thickness(12, 4, 12, 4), Margin = new Thickness(0, 6, 0, 0) };
        btn.Click += async (_, _) => await ComposeToUserAsync();
        panel.Children.Add(btn);
        return Card(panel);
    }

    private async System.Threading.Tasks.Task ComposeToUserAsync()
    {
        var idBox = new TextBox { PlaceholderText = L.T("Friends.PlaceholderText.c37799a2", "用户 ID，例如 iMarth") };
        var content = new TextBox
        {
            AcceptsReturn = true,
            Height = 110,
            TextWrapping = TextWrapping.Wrap,
            PlaceholderText = "要发送的内容…"
        };

        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(new TextBlock { Text = L.T("Friends.Text.ccc27936", "用户 ID："), FontSize = 13 });
        panel.Children.Add(idBox);
        panel.Children.Add(new TextBlock { Text = L.T("Friends.Text.15889b72", "内容："), FontSize = 13, Margin = new Thickness(0, 4, 0, 0) });
        panel.Children.Add(content);

        var dialog = new AppDialogContent
        {
            RequestedTheme = global::iMag.Helpers.ThemeHelper.DialogTheme(),
            Title = L.T("Friends.Text.11fd24d0", "给用户发消息"),
            Content = panel,
            PrimaryButtonText = L.T("Friends.Content.002b73f4", "发送"),
            CloseButtonText = L.T("ActivationDialog.CloseButtonText.002b540a", "取消"),
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = this.XamlRoot
        };
        if (await SafeShowResultAsync(dialog) != ContentDialogResult.Primary) return;

        var to = (idBox.Text ?? "").Trim().TrimStart('@');
        if (to.Length == 0) { StatusText.Text = "请填写用户 ID"; return; }

        var (ok, msg) = await AccountService.Instance.SendMessageAsync(to, content.Text);
        StatusText.Text = msg;
        if (ok) await BuildMessagesAsync();
    }

    // ---- 设置 ----

    private void BuildSettings(IReadOnlyList<FriendItem> blocked, bool allowFriend)
    {
        SettingsPanel.Children.Clear();

        var toggle = new ToggleSwitch
        {
            Header = L.T("Friends.Header.e46af175", "允许其他人向我发送好友申请"),
            IsOn = allowFriend
        };
        // 初始值以服务器为准：先拉一次档案里的 allowFriendRequests
        SettingsPanel.Children.Add(toggle);
        SettingsPanel.Children.Add(new TextBlock
        {
            Text = L.T("Friends.Text.c290d042", "关闭后，其他人将无法向你发送好友申请（你已发出的申请不受影响）。"),
            FontSize = 12, Foreground = new SolidColorBrush(Colors.Gray), TextWrapping = TextWrapping.Wrap
        });

        var saveBtn = new Button { Content = L.T("Friends.Content.a9f15bc0", "保存隐私设置"), Padding = new Thickness(12, 6, 12, 6) };
        saveBtn.Click += async (_, _) =>
        {
            var (ok, msg) = await AccountService.Instance.SetAllowFriendRequestsAsync(toggle.IsOn);
            StatusText.Text = msg;
        };
        SettingsPanel.Children.Add(saveBtn);

        SettingsPanel.Children.Add(new Border { Height = 1, Background = ThemeBrush("CardStrokeColorDefaultBrush", ColorHelper.FromArgb(255, 70, 70, 70)), Margin = new Thickness(0, 6, 0, 6) });
        SettingsPanel.Children.Add(new TextBlock { Text = L.T("Friends.Text.247b89f7", "已屏蔽的用户"), FontSize = 15, FontWeight = FontWeights.SemiBold });

        if (blocked.Count == 0)
        {
            SettingsPanel.Children.Add(EmptyHint("你没有屏蔽任何人。屏蔽后对方将无法再向你发送好友申请。"));
        }
        else
        {
            foreach (var b in blocked)
            {
                var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, VerticalAlignment = VerticalAlignment.Center };
                line.Children.Add(BuildAvatar(b.AvatarUrl, 32));
                line.Children.Add(new TextBlock { Text = b.DisplayName, VerticalAlignment = VerticalAlignment.Center });
                var unblock = new Button { Content = L.T("Friends.Content.a183fa9f", "解除屏蔽"), Padding = new Thickness(10, 4, 10, 4), VerticalAlignment = VerticalAlignment.Center };
                unblock.Click += async (_, _) =>
                {
                    var (ok, msg) = await AccountService.Instance.UnblockUserAsync(b.UserName);
                    StatusText.Text = msg;
                    if (ok) await LoadAsync();
                };
                var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
                actions.Children.Add(unblock);
                var row = new Grid { ColumnSpacing = 10, Padding = new Thickness(10, 6, 10, 6) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                Grid.SetColumn(line, 0); Grid.SetColumn(actions, 1);
                row.Children.Add(line); row.Children.Add(actions);
                SettingsPanel.Children.Add(Card(row));
            }
        }
    }

    // ---- 通用 UI 小工具 ----

    private static FrameworkElement BuildAvatar(string? url, int size)
    {
        var b = new Border
        {
            Width = size,
            Height = size,
            CornerRadius = new CornerRadius(size / 2),
            Background = ThemeBrush("CardBackgroundFillColorDefaultBrush", ColorHelper.FromArgb(255, 40, 40, 40)),
            Child = new FontIcon
            {
                FontFamily = new FontFamily("Segoe MDL2 Assets"),
                Glyph = "\uE77B",
                FontSize = size * 0.45,
                Foreground = new SolidColorBrush(Colors.Gray),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        if (!string.IsNullOrWhiteSpace(url))
        {
            try
            {
                var img = new Image { Width = size, Height = size, Stretch = Stretch.UniformToFill, Source = new BitmapImage(new Uri(url!)) };
                b.Child = img;
            }
            catch { }
        }
        return b;
    }

    private static Border Card(UIElement child)
        => new()
        {
            Background = ThemeBrush("CardBackgroundFillColorDefaultBrush", ColorHelper.FromArgb(255, 32, 32, 32)),
            BorderBrush = ThemeBrush("CardStrokeColorDefaultBrush", ColorHelper.FromArgb(255, 70, 70, 70)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Child = child,
            Margin = new Thickness(0, 0, 0, 4)
        };

    /// <summary>好友列表里标记「管理员」的小徽章（蓝框蓝字）。</summary>
    private static Border MakeAdminBadge()
    {
        const byte blue = 120;
        return new Border
        {
            CornerRadius = new CornerRadius(4),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(5, 0, 5, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Background = new SolidColorBrush(ColorHelper.FromArgb(32, blue, 190, 255)),
            BorderBrush = new SolidColorBrush(ColorHelper.FromArgb(255, blue, 190, 255)),
            Child = new TextBlock { Text = L.T("Friends.Text.209b2f13", "管理员"), FontSize = 10, Foreground = new SolidColorBrush(ColorHelper.FromArgb(255, blue, 190, 255)) }
        };
    }

    private static FrameworkElement EmptyHint(string text)
        => new TextBlock { Text = text, Foreground = new SolidColorBrush(Colors.Gray), FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(4, 8, 4, 8) };

    private static Brush ThemeBrush(string key, Windows.UI.Color fallback)
    {
        try
        {
            if (Application.Current.Resources.TryGetValue(key, out var v) && v is Brush b) return b;
        }
        catch { }
        return new SolidColorBrush(fallback);
    }

    private async System.Threading.Tasks.Task SafeShowAsync(ContentDialog dialog)
    {
        try { await dialog.ShowAsync(); } catch { }
    }

    private async System.Threading.Tasks.Task<ContentDialogResult> SafeShowResultAsync(ContentDialog dialog)
    {
        try { return await dialog.ShowAsync(); }
        catch { return ContentDialogResult.None; }
    }

    private void Back_Click(object sender, RoutedEventArgs e)
    {
        if (this.Frame?.CanGoBack == true)
        {
            try { this.Frame.GoBack(); return; } catch { }
        }
        if (App.MainWindow is MainWindow mw) mw.CloseAccount();
    }
}
