using System.Windows;
using System.Windows.Controls;
using System.Windows.Shapes;

namespace Gitstar.Desktop;

public partial class MainWindow
{
    private NotificationInbox noticeInbox = null!;
    private bool noticeChecking;
    private long noticeRequest;
    private DateTimeOffset noticeRetryAfter;
    private DateTimeOffset? noticeLastAttempt;

    private void ResetNoticeAccount()
    {
        noticeInbox = new(store, settings.Account);
        noticeRequest++;
        noticeChecking = false;
        noticeRetryAfter = default;
        noticeLastAttempt = null;
        NotificationsDot.Visibility = Visibility.Collapsed;
        NotificationsButton.ToolTip = "GitHub 消息";
        if (ready && !smokeMode && NotificationSchedule.IsDue(settings.NotificationIntervalMinutes, noticeLastAttempt, DateTimeOffset.UtcNow))
            _ = RefreshNotificationBadge();
    }

    private void UpdateNotificationBadge()
    {
        NotificationsDot.Visibility = noticeInbox.HasReminder ? Visibility.Visible : Visibility.Collapsed;
        NotificationsButton.ToolTip = noticeInbox.HasReminder ? "GitHub 消息 · 有尚未查看的通知" : "GitHub 消息 · 暂无新提醒";
    }

    private void ObserveNotifications(GitHubNoticePage page, int number)
    {
        noticeRetryAfter = default;
        noticeInbox.Observe(page, number);
        UpdateNotificationBadge();
    }

    private async Task RefreshNotificationBadge(CancellationToken ct = default)
    {
        if (smokeMode || noticeChecking || exit || quitting || settings.Account.Length == 0 || api.Token.Length == 0
            || DateTimeOffset.UtcNow < noticeRetryAfter || DateTimeOffset.UtcNow < api.NotificationPollAfter) return;
        noticeChecking = true;
        noticeLastAttempt = DateTimeOffset.UtcNow;
        var inbox = noticeInbox;
        var client = api;
        var request = ++noticeRequest;
        bool Current() => !exit && !quitting && request == noticeRequest && client == api && inbox == noticeInbox;
        try
        {
            var page = await inbox.FirstReminderPage(client, ct, Current);
            if (Current()) ObserveNotifications(page, 1);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or HttpRequestException or OperationCanceledException or ObjectDisposedException or JsonException)
        {
            if (!Current()) return;
            noticeRetryAfter = DateTimeOffset.UtcNow.AddMinutes(15);
            NotificationsButton.ToolTip = "GitHub 消息暂未同步，" + error.Message;
        }
        finally { if (inbox == noticeInbox) noticeChecking = false; }
    }

    private void Notifications_Click(object sender, RoutedEventArgs e)
    {
        UseFeature(UsageFeature.Notifications);
        NotificationDialog();
    }

    private void NotificationDialog(string? previewPath = null)
    {
        var f = new Form(this, "GitHub 消息", 940, 690);
        var fixture = previewPath != null && smokeMode ? PrepareNotificationSmoke(f) : null;
        var account = settings.Account;
        var client = api;
        var inbox = noticeInbox;
        using var lifetime = new CancellationTokenSource();
        CancellationTokenSource? preview = null;
        bool closed = false, loading = false, rendering = false;
        var pageNumber = 1;
        var page = new GitHubNoticePage([], false);
        const string notificationsUrl = "https://github.com/notifications";
        var browser = notificationsUrl;
        const string hint = "点开通知只标为本地已读，GitHub 状态不变。有新动态时再提醒。";
        var help = new TextBlock { Text=hint, TextWrapping=TextWrapping.Wrap, FontSize=12, Margin=new Thickness(0,0,0,10) };
        help.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        f.Fields.Children.Add(help);
        var source = f.Select("查看内容", ["GitHub 通知","我的仓库 Issues"]);
        var all = f.Check("包含 GitHub 已读消息");
        f.InlineChoice(source, all);
        var search = f.Text("搜索本页消息或仓库");
        var mark = new Button { Content="本页标为本地已读", Padding=new Thickness(12,6,12,6), IsEnabled=false };
        f.FieldAction(search, mark);
        var status = new TextBlock { Text="正在读取消息…", TextWrapping=TextWrapping.Wrap, Margin=new Thickness(0,0,0,10) };
        status.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        f.Fields.Children.Add(status);
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new());
        grid.ColumnDefinitions.Add(new() { Width=new GridLength(1.15,GridUnitType.Star) });
        grid.RowDefinitions.Add(new());
        grid.RowDefinitions.Add(new() { Height=new GridLength(0) });
        var list = new ListBox { Margin=new Thickness(0,0,14,0), HorizontalContentAlignment=HorizontalAlignment.Stretch };
        list.SetResourceReference(BackgroundProperty, "Surface");
        list.SetResourceReference(ForegroundProperty, "Ink");
        list.SetResourceReference(Border.BorderBrushProperty, "Edge");
        list.SetResourceReference(ItemsControl.ItemContainerStyleProperty, "NotificationRow");
        ScrollViewer.SetHorizontalScrollBarVisibility(list,ScrollBarVisibility.Disabled);
        grid.Children.Add(list);
        const string prompt = "选择一条消息查看预览。";
        var body = new TextBox { Text=prompt, IsReadOnly=true, AcceptsReturn=true, TextWrapping=TextWrapping.Wrap,
            VerticalScrollBarVisibility=ScrollBarVisibility.Auto, Padding=new Thickness(12) };
        Grid.SetColumn(body,1);
        grid.Children.Add(body);
        f.Fields.Children.Add(grid);
        f.FitField(grid, 200);
        grid.SizeChanged += (_,_) =>
        {
            var stacked = grid.ActualWidth < 560;
            grid.RowDefinitions[1].Height = stacked ? new GridLength(1,GridUnitType.Star) : new GridLength(0);
            Grid.SetColumnSpan(list, stacked ? 2 : 1);
            list.Margin = stacked ? new Thickness(0,0,0,10) : new Thickness(0,0,14,0);
            Grid.SetRow(body, stacked ? 1 : 0);
            Grid.SetColumn(body, stacked ? 0 : 1);
            Grid.SetColumnSpan(body, stacked ? 2 : 1);
        };

        bool Current() => !closed && !exit && !quitting && account == settings.Account && client == api && inbox == noticeInbox;
        bool Issues() => source.SelectedIndex == 1;
        var rows = new List<(GitHubNotice Item, TextBlock Title, TextBlock Meta, Ellipse Dot)>();
        string? loadError = null;
        bool saveFailed = false;

        void UpdateRows()
        {
            var pending = 0;
            foreach (var (item,title,meta,dot) in rows)
            {
                var remind = !Issues() && inbox.NeedsReminder(item);
                if (remind) pending++;
                dot.Visibility = remind ? Visibility.Visible : Visibility.Hidden;
                title.FontWeight = remind ? FontWeights.SemiBold : FontWeights.Normal;
                var state = Issues() ? "" : $" · {(inbox.Viewed(item) ? "本地已读" : "本地未查看")} · GitHub {(item.Unread ? "未读" : "已读")}";
                meta.Text = item.Repository + state + "\n" + item.Kind + " · " + item.ReasonText + " · " + ProjectTimeRules.Time(item.Updated);
            }
            var filtered = !string.IsNullOrWhiteSpace(search.Text);
            mark.Content = filtered ? "将结果标为本地已读" : "本页标为本地已读";
            mark.IsEnabled = !loading && !Issues() && rows.Any(row => !inbox.Viewed(row.Item));
            var count = filtered ? $"匹配 {rows.Count}/{page.Items.Count} 条" : $"本页 {rows.Count} 条";
            status.Text = loadError ?? (loading ? (Issues() ? "正在读取我的仓库 Issues…" : "正在读取 GitHub 消息…") :
                $"第 {pageNumber} 页 · {count}" + (Issues() ? $" · 共 {page.Total} 个 Issue" : $"通知 · {pending} 条新提醒")
                + (rows.Count == 0 ? " · 暂无结果" : "") + (page.Incomplete ? " · GitHub 只返回了部分结果" : "")
                + (page.Total > 1000 ? " · 最多可浏览前 1000 条" : ""));
            if (saveFailed) status.Text += " · 本地已读记录保存失败，重启后可能再次提醒";
        }

        void View(IEnumerable<GitHubNotice> selected)
        {
            if (Issues() || !Current()) return;
            try { inbox.MarkViewed(selected); }
            catch (IOException) { saveFailed = true; }
            UpdateRows();
            UpdateNotificationBadge();
        }

        void Render()
        {
            var selected = (list.SelectedItem as ListBoxItem)?.Tag as GitHubNotice;
            rendering = true;
            list.Items.Clear();
            rows.Clear();
            foreach (var item in page.Items.Where(item => (item.Title+" "+item.Repository).Contains(search.Text.Trim(),StringComparison.OrdinalIgnoreCase)))
            {
                var dot = new Ellipse { Width=6, Height=6, VerticalAlignment=VerticalAlignment.Top, Margin=new Thickness(0,7,7,0) };
                dot.SetResourceReference(Shape.FillProperty, "HeartInk");
                var panel = new StackPanel();
                var title = new TextBlock { Text=item.Title, TextWrapping=TextWrapping.Wrap };
                var meta = new TextBlock { FontSize=11.5, Margin=new Thickness(0,4,0,0), TextWrapping=TextWrapping.Wrap };
                meta.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
                panel.Children.Add(title);
                panel.Children.Add(meta);
                var content = new DockPanel();
                if (!Issues()) content.Children.Add(dot);
                content.Children.Add(panel);
                var row = new ListBoxItem { Content=content, Tag=item };
                list.Items.Add(row);
                rows.Add((item,title,meta,dot));
                // Restoring a selection must never acknowledge a newer revision.
                if (item == selected) list.SelectedItem = row;
            }
            rendering = false;
            if (list.SelectedItem != null) list.ScrollIntoView(list.SelectedItem);
            else
            {
                preview?.Cancel();
                browser = notificationsUrl;
                body.Text = prompt;
            }
            UpdateRows();
        }

        var previous = new Button {Content="上一页",IsEnabled=false,Margin=new Thickness(8,6,0,0),Padding=new Thickness(16,9,16,9)};
        var next = new Button {Content="下一页",IsEnabled=false,Margin=new Thickness(8,6,0,0),Padding=new Thickness(16,9,16,9)};
        f.Buttons.Children.Add(previous);
        f.Buttons.Children.Add(next);
        var refresh = new Button { Content="刷新", Padding=new Thickness(13,7,13,7), Margin=new Thickness(8,4,0,0) };
        refresh.Click += async (_,_) => await Load(1);
        f.Buttons.Children.Add(refresh);
        async Task Load(int number)
        {
            if (loading || closed) return;
            if (!Current()) { status.Text="账号已改变，请关闭后重新打开消息。"; return; }
            if (account.Length==0 || client.Token.Length==0) { status.Text="请先登录 GitHub，也可以在浏览器打开消息页面。"; return; }
            loading = true;
            all.IsEnabled = source.IsEnabled = previous.IsEnabled = next.IsEnabled = refresh.IsEnabled = false;
            loadError = null;
            UpdateRows();
            try
            {
                var issues = Issues();
                var request = issues ? 0 : ++noticeRequest;
                var result = issues ? await client.RepositoryIssues(account,all.IsChecked==true,number,lifetime.Token)
                    : await client.Notifications(all.IsChecked==true,number,lifetime.Token);
                if (!Current()) return;
                page = result;
                pageNumber = number;
                if (!issues && request == noticeRequest) ObserveNotifications(page, number);
                Render();
            }
            catch (OperationCanceledException) when (closed) { }
            catch (Exception error) when (error is IOException or HttpRequestException or ObjectDisposedException or JsonException or OperationCanceledException)
            {
                if (Current()) loadError = "读取失败，" + error.Message;
            }
            finally
            {
                loading = false;
                if (Current())
                {
                    all.IsEnabled = source.IsEnabled = refresh.IsEnabled = true;
                    previous.IsEnabled = pageNumber > 1;
                    next.IsEnabled = page.More;
                    UpdateRows();
                }
            }
        }

        previous.Click += async (_,_) => { if (pageNumber > 1) await Load(pageNumber-1); };
        next.Click += async (_,_) => { if (page.More) await Load(pageNumber+1); };
        var open = f.Action("在浏览器查看", () =>
        {
            if (!Current()) throw new IOException("账号已改变，请重新打开消息。");
            WindowsServices.Open(browser);
            return Task.CompletedTask;
        }, true);
        f.Action("关闭", () => { f.Close(); return Task.CompletedTask; });
        mark.Click += (_,_) => View(rows.Select(row => row.Item));
        search.TextChanged += (_,_) => Render();
        all.Click += async (_,_) => await Load(1);
        source.SelectionChanged += async (_,_) =>
        {
            help.Text = Issues() ? "这里也会列出未触发 GitHub 通知的 Issue。查看问题不会改变消息提醒。" : hint;
            mark.Visibility = Issues() ? Visibility.Collapsed : Visibility.Visible;
            all.Content = Issues() ? "包含已关闭 Issue" : "包含 GitHub 已读消息";
            all.IsChecked = false;
            page = new([],false);
            pageNumber = 1;
            search.Text = "";
            Render();
            await Load(1);
        };
        list.SelectionChanged += async (_,_) =>
        {
            if (rendering || !Current()) return;
            preview?.Cancel();
            preview?.Dispose();
            preview = null;
            if (list.SelectedItem is not ListBoxItem { Tag:GitHubNotice item }) return;
            browser = item.BrowserUrl;
            var heading = item.Title + "\n\n" + item.Repository + " · " + item.ReasonText + "\n\n";
            body.Text = heading + "正在读取正文…";
            // A workflow without a previewable body still has a readable title and status.
            View([item]);
            preview = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            var selected = preview;
            try
            {
                var detail = await client.NotificationPreview(item, selected.Token);
                if (!Current() || selected.IsCancellationRequested) return;
                body.Text = heading + detail.Body;
                browser = detail.Url;
            }
            catch (OperationCanceledException) when (selected.IsCancellationRequested) { }
            catch (Exception error) when (error is IOException or HttpRequestException or ObjectDisposedException or JsonException or OperationCanceledException)
            {
                if (Current() && !selected.IsCancellationRequested) body.Text = heading + "预览暂不可用，" + error.Message + "\n\n可在浏览器查看完整消息。";
            }
        };
        list.MouseDoubleClick += (_,_) => { if (list.SelectedItem is ListBoxItem && Current() && open.IsEnabled) open.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); };
        f.Closed += (_,_) => { closed=true; ApplicationExit.Cancel(lifetime); ApplicationExit.Cancel(preview); preview?.Dispose(); };
        if (fixture == null) f.Loaded += async (_,_) => await Load(1);
        else f.ContentRendered += async (_,_) =>
        {
            try
            {
                await Load(1);
                await NotificationSmoke(f, previewPath!, fixture, list, search, source, all, mark, body, Load);
            }
            finally { f.Close(); }
        };
        f.ShowDialog();
    }
}
