using System.Net;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace Gitstar.Desktop;

public partial class MainWindow
{
    private NoticeTransport PrepareNotificationSmoke(Form form)
    {
        if (!smokeMode) throw new InvalidOperationException("Requires isolated storage");
        if (Environment.GetCommandLineArgs().Contains("--narrow")) form.Width = 540;
        if (Environment.GetCommandLineArgs().Contains("--wide")) form.Width = 1100;
        settings.Account = "example";
        var transport = new NoticeTransport();
        api.Dispose();
        api = new(settings, transport) { Token = "notification-fixture" };
        AccountLabel();
        return transport;
    }

    private async Task NotificationSmoke(Form form, string path, NoticeTransport transport, ListBox list,
        TextBox search, ComboBox source, CheckBox all, Button mark, TextBox body, Func<int,Task> load)
    {
        Task Idle() => Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle).Task;
        bool Dot() => NotificationsDot.Visibility == Visibility.Visible;
        GitHubNotice Item(int index) => (GitHubNotice)((ListBoxItem)list.Items[index]).Tag;
        var initial = list.Items.Count == 3 && Dot() && mark.IsEnabled;
        if (!initial) throw new IOException("Missing unread fixtures");
        var first = Item(0);
        list.SelectedIndex = 0;
        await Idle();
        var workflow = Dot() && first.Unread && noticeInbox.Viewed(first) && body.Text.Contains("暂不支持");
        var issues = Environment.GetCommandLineArgs().Contains("--repository-issues");
        var showAll = Environment.GetCommandLineArgs().Contains("--include-read");
        if (!issues && !showAll) Capture(form,path);
        search.Text = "toolkit";
        var filtered = list.Items.Count == 1;
        mark.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        filtered &= Dot() && !mark.IsEnabled && noticeInbox.Viewed(Item(0));
        search.Text = "";
        list.SelectedIndex = 1;
        await Idle();
        var dismissed = !Dot() && !mark.IsEnabled && body.Text.Contains("最新回复") && Item(1).Unread;
        await load(1);
        var cached = !Dot() && transport.Reused && list.SelectedIndex == 1;
        var reload = new NotificationInbox(store,"Example");
        var persisted = reload.Viewed(first) && !new NotificationInbox(store,"another").Viewed(first);
        all.IsChecked = true;
        all.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Idle();
        var remoteRead = list.Items.Count == 4 && !Item(3).Unread && !noticeInbox.Viewed(Item(3)) && !Dot();
        if (!issues && showAll) Capture(form,path);
        all.IsChecked = false;
        transport.NewActivity = true;
        await load(1);
        var returned = Dot() && !noticeInbox.Viewed(Item(1)) && list.SelectedIndex == -1;
        source.SelectedIndex = 1;
        await Idle();
        list.SelectedIndex = 0;
        await Idle();
        var independent = Dot() && mark.Visibility == Visibility.Collapsed && list.Items.Count == 2
            && !noticeInbox.Viewed(Item(0)) && Item(0).Id.StartsWith("issue:");
        if (issues) Capture(form,path);
        var passed = initial && workflow && filtered && dismissed && cached && persisted && remoteRead && returned && independent && transport.Writes == 0;
        File.WriteAllText(Path.ChangeExtension(path, ".notifications.json"), JsonSerializer.Serialize(new {
            passed, initial, workflow, filtered, dismissed, cached, persisted, remoteRead, returned, independent, transport.Writes, RealNetwork=false
        }));
        if (!passed) throw new IOException("Notification read state regression");
    }

    private sealed class NoticeTransport : HttpMessageHandler
    {
        public bool NewActivity, Reused;
        public int Writes;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method != HttpMethod.Get) { Writes++; throw new IOException("Only reads allowed"); }
            var path = request.RequestUri!.AbsolutePath;
            HttpResponseMessage Json(object value) => new(HttpStatusCode.OK) { Content=new StringContent(JsonSerializer.Serialize(value)) };
            const string repo = "https://api.github.com/repos/example/editor";
            const string issue = repo + "/issues/42";
            object Notice(string id, string name, string title, string type, string reason, string url, string time) =>
                new {id, unread=true, reason, updated_at=time, repository=new {full_name="example/"+name},
                    subject=new {title, type, url, latest_comment_url=type=="Issue" ? repo+"/issues/comments/9" : ""}};
            if (path == "/notifications")
            {
                if (!NewActivity && request.Headers.Contains("If-Modified-Since"))
                {
                    Reused = true;
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotModified));
                }
                var notices = new List<object> {
                    Notice("1","editor","Update Windows release workflow run failed for main","CheckSuite","ci_activity","","2026-12-15T00:28:00Z"),
                    Notice("2","editor","更新后无法恢复上次打开的工作区","Issue","mention",issue,NewActivity ? "2026-12-15T01:00:00Z" : "2026-12-14T08:30:00Z"),
                    Notice("3","toolkit","Toolkit 2.1.0","Release","subscribed","","2026-12-13T10:42:00Z")};
                if (request.RequestUri.Query.Contains("all=true"))
                    notices.Add(new {id="4",unread=false,reason="comment",updated_at="2026-12-12T01:30:00Z",
                        repository=new {full_name="example/editor"},subject=new {title="为远程工作区增加断线重连选项",type="Issue",url=repo+"/issues/43"}});
                var result = Json(notices);
                result.Content.Headers.LastModified = new DateTimeOffset(2026,12,15,0,28,0,TimeSpan.Zero);
                return Task.FromResult(result);
            }
            if (path == "/search/issues")
            {
                object Issue(int id, string title) => new {id,title,state="open",repository_url=repo,url=repo+"/issues/"+id,updated_at="2026-12-14T08:30:00Z"};
                return Task.FromResult(Json(new { total_count=2, items=new[]{Issue(42,"更新后无法恢复上次打开的工作区"), Issue(43,"全屏状态下未识别快捷键")} }));
            }
            if (path == "/repos/example/editor/issues/42") return Task.FromResult(Json(new {body="重新打开软件后，工作区恢复为空白。",html_url="https://github.com/example/editor/issues/42"}));
            if (path == "/repos/example/editor/issues/comments/9") return Task.FromResult(Json(new {body="已修复工作区恢复问题。",html_url="https://github.com/example/editor/issues/42#issuecomment-9"}));
            throw new IOException("Unexpected smoke request");
        }
    }
}
