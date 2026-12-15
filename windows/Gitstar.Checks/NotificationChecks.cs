using Gitstar.Desktop;
using Gitstar.Core;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;

internal static class NotificationChecks
{
    public static async Task Run(Action<bool,string> check)
    {
        var now=DateTimeOffset.UtcNow;
        check(NotificationSchedule.FollowsUpdates(new Settings().NotificationIntervalMinutes)&&NotificationSchedule.FollowsUpdates(999),"notification schedule defaults and invalid legacy values follow software updates");
        check(!NotificationSchedule.IsDue(0,null,now)&&!NotificationSchedule.IsDue(-1,null,now),"follow-update and manual-only notification modes never start standalone polling");
        check(NotificationSchedule.IsDue(15,null,now)&&!NotificationSchedule.IsDue(15,now.AddMinutes(-14),now)&&NotificationSchedule.IsDue(15,now.AddMinutes(-15),now),"independent notification interval starts once and respects exact due boundary");
        check(!NotificationSchedule.IsDue(5,now.AddMinutes(1),now),"future notification timestamps cannot cause rapid polling");
        var persisted=JsonSerializer.Deserialize<Settings>(JsonSerializer.Serialize(new Settings{NotificationIntervalMinutes=30,RefreshIntervalHours=24}))!;
        check(persisted.NotificationIntervalMinutes==30&&persisted.RefreshIntervalHours==24,"notification interval persists independently from software update frequency");
        var calls=new List<string>();var requests=new List<HttpMethod>();var conditionals=new List<bool>();var cached=false;var tokenChanged=false;
        object Item(int id)=>new{id=id.ToString(),unread=true,reason="mention",updated_at="2026-10-24T08:00:00Z",repository=new{full_name="example/editor"},subject=new{title="Update discussion",type="Issue",url="https://api.github.com/repos/example/editor/issues/42",latest_comment_url="https://api.github.com/repos/example/editor/issues/comments/9"}};
        HttpResponseMessage Json(object data)=>new(HttpStatusCode.OK){Content=new StringContent(JsonSerializer.Serialize(data))};
        using var handler=new FakeHttp((request,ct)=>{
            calls.Add(request.RequestUri!.PathAndQuery);requests.Add(request.Method);var conditional=request.Headers.Contains("If-Modified-Since");conditionals.Add(conditional);
            if(request.RequestUri.AbsolutePath=="/notifications"){
                if(cached&&conditional)return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotModified));
                var response=Json(request.RequestUri.Query.Contains("page=2")?Array.Empty<object>():Enumerable.Range(1,50).Select(Item).ToArray());response.Content.Headers.LastModified=new DateTimeOffset(2026,10,24,8,0,0,TimeSpan.Zero);response.Headers.TryAddWithoutValidation("X-Poll-Interval","600");cached=true;if(request.Headers.Authorization?.Parameter=="second-account")tokenChanged=true;return Task.FromResult(response);
            }
            if(request.RequestUri.AbsolutePath.EndsWith("/issues/42"))return Task.FromResult(Json(new{body="Issue body",html_url="https://github.com/example/editor/issues/42"}));
            if(request.RequestUri.AbsolutePath.EndsWith("/comments/9"))return Task.FromResult(Json(new{body="Latest reply",html_url="https://github.com/example/editor/issues/42#issuecomment-9"}));
            throw new IOException("Unexpected request");
        });
        using var api=new GitHubClient(new(),handler){Token="first-account"};
        var first=await api.Notifications(false,1,CancellationToken.None);
        check(first.Items.Count==50&&first.More&&first.Items[0].Unread&&first.Items[0].ReasonText=="提及了你","notifications parse title repository reason unread state and pagination");
        check(api.NotificationPollAfter>DateTimeOffset.UtcNow.AddMinutes(9),"notifications respect server polling minimum");
        var second=await api.Notifications(false,1,CancellationToken.None);check(second.Items.Count==50&&conditionals.Last(),"notification 304 reuses unread list with If-Modified-Since");
        ReadState(first, second, check);
        await PagedReminders(first, check);
        await api.Notifications(true,1,CancellationToken.None);check(!conditionals.Last()&&calls.Last().Contains("all=true"),"all-notification filter never reuses unread conditional cache");
        var next=await api.Notifications(false,2,CancellationToken.None);check(next.Items.Count==0&&!next.More&&!conditionals.Last(),"notification next page is independent from first page cache");
        api.Token="second-account";await api.Notifications(false,1,CancellationToken.None);check(tokenChanged&&!conditionals.Last(),"switching account token discards prior notification cache");
        var preview=await api.NotificationPreview(first.Items[0],CancellationToken.None);check(preview.Body.Contains("Latest reply")&&preview.Url.EndsWith("#issuecomment-9"),"notification preview reads latest reply and opens exact GitHub discussion");
        check(first.Items[0].BrowserUrl=="https://github.com/example/editor/issues/42"&&GitHubNoticeUrls.Browser("example/editor","https://api.github.com/repos/example/editor/pulls/7","PullRequest")=="https://github.com/example/editor/pull/7","notification issue and PR API subjects map to browser URLs");
        var count=calls.Count;var hostile=first.Items[0] with{SubjectUrl="https://evil.invalid/steal"};var fallback=await api.NotificationPreview(hostile,CancellationToken.None);check(calls.Count==count&&fallback.Url=="https://github.com/notifications","hostile subject URL cannot send credentials or open arbitrary domains");
        check(!GitHubNoticeUrls.Subject("example/editor","https://api.github.com/repos/other/private/issues/42")&&!GitHubNoticeUrls.Subject("example/editor","https://api.github.com/user")&&!GitHubNoticeUrls.Web("example/editor","https://github.com.evil.invalid/example/editor/issues/1"),"preview enforces repository and GitHub host boundaries");
        check(requests.All(method=>method==HttpMethod.Get),"notification polling and preview never mark messages read or mutate GitHub");
        using var deniedHandler=new FakeHttp((_,_)=>Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden){Content=new StringContent("unsupported token")}));using var denied=new GitHubClient(new(),deniedHandler){Token="fine-grained-fixture"};var rejected=false;try{await denied.Notifications(false,1,CancellationToken.None);}catch(IOException error){rejected=error.Message.Contains("细粒度")&&error.Message.Contains("浏览器");}check(rejected,"unsupported notification credentials explain permission and browser fallback");
        api.Token="";count=calls.Count;rejected=false;try{await api.Notifications(false,1,CancellationToken.None);}catch(IOException){rejected=true;}check(rejected&&calls.Count==count,"logged-out notifications require login before network request");
    }

    private static async Task PagedReminders(GitHubNoticePage first, Action<bool,string> check)
    {
        var folder = Directory.CreateTempSubdirectory("Gitstar-notice-pages-");
        try
        {
            using var store = new LocalStore(folder.FullName);
            var inbox = new NotificationInbox(store,"inbox");
            var calls = 0;
            var delay = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            HttpResponseMessage Response(IEnumerable<int> ids)
            {
                var items = ids.Select(id=>new {id=id.ToString(),unread=true,updated_at="2026-10-24T08:00:00Z",
                    repository=new {full_name="example/editor"},subject=new {title="Update discussion",type="Issue",
                    url="https://api.github.com/repos/example/editor/issues/42",latest_comment_url="https://api.github.com/repos/example/editor/issues/comments/9"}});
                var response = new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(JsonSerializer.Serialize(items))};
                response.Content.Headers.LastModified = DateTimeOffset.UtcNow;
                return response;
            }
            using var handler = new FakeHttp((message,_) =>
            {
                calls++;
                if (calls == 4) return delay.Task;
                if (calls == 5) return Task.FromResult(Response([77]));
                if (calls == 6 && message.Headers.Contains("If-Modified-Since")) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotModified));
                return Task.FromResult(Response(message.RequestUri!.Query.Contains("page=2") ? [51] : Enumerable.Range(1,50)));
            });
            using var api = new GitHubClient(new(),handler){Token="local-sample"};
            var page = await inbox.FirstReminderPage(api,CancellationToken.None,()=>true);
            check(calls==1 && page.Items.Count==50, "polling stops at the first page with unseen notifications");
            inbox.MarkViewed(first.Items);
            page = await inbox.FirstReminderPage(api,CancellationToken.None,()=>true);
            check(calls==3 && page.Items.Single().Id=="51", "locally viewing the first 50 does not hide an unseen notification on the next page");
            var late = api.Notifications(false,1,CancellationToken.None);
            await api.Notifications(false,1,CancellationToken.None);
            delay.SetResult(Response([23]));
            await late;
            var latest = await api.Notifications(false,1,CancellationToken.None);
            check(latest.Items.Single().Id=="77", "an older poll finishing late cannot replace the newer read-state snapshot");
        }
        finally { folder.Delete(true); }
    }

    private static void ReadState(GitHubNoticePage first, GitHubNoticePage cached, Action<bool,string> check)
    {
        var folder = Directory.CreateTempSubdirectory("Gitstar-notice-");
        try
        {
            using var store = new LocalStore(folder.FullName);
            var inbox = new NotificationInbox(store, "example");
            var a = first.Items[0];
            var b = first.Items[1];
            var remoteRead = a with { Id="remote-read", Unread=false };
            inbox.Observe(first,1);
            check(inbox.HasReminder && !inbox.Viewed(a) && !inbox.NeedsReminder(remoteRead),
                "only unseen GitHub-unread messages trigger a local reminder");
            inbox.MarkViewed([a]);
            check(inbox.HasReminder && inbox.Viewed(a) && !inbox.Viewed(b) && !inbox.NeedsReminder(a) && a.Unread,
                "preview is local to the selected thread and leaves the GitHub flag unchanged");
            inbox.MarkViewed(first.Items);
            inbox.Observe(cached,1);
            check(!inbox.HasReminder && cached.Items.All(n => n.Unread), "a conditional 304 does not restore viewed alerts");
            using var again = new LocalStore(folder.FullName);
            var reopened = new NotificationInbox(again,"EXAMPLE");
            reopened.Observe(first,1);
            check(!reopened.HasReminder && reopened.Viewed(a), "local read state survives reopening the database");
            check(!new NotificationInbox(store,"another").Viewed(a), "different accounts have independent receipts");
            var updated = a with {Updated=a.Updated!.Value.AddSeconds(1)};
            reopened.Observe(new([updated],false),1);
            check(reopened.HasReminder && !reopened.Viewed(updated), "a new thread revision triggers a new reminder");
            reopened.MarkViewed([a]);
            check(reopened.HasReminder, "a late preview of an earlier revision cannot dismiss a newer message");
            reopened.MarkViewed([updated]);
            reopened.Observe(first,1);
            check(!reopened.HasReminder && reopened.Viewed(a), "old responses cannot undo a more recent local read");
            check(reopened.NeedsReminder(updated with {CommentUrl="https://api.github.com/repos/example/editor/issues/comments/10"}),
                "a different latest reply is detected even at the same timestamp");
            var workflow = new GitHubNotice("workflow","example/actions","CI failed","CheckSuite","ci_activity",true,null,"","");
            reopened.MarkViewed([workflow]);
            check(!reopened.NeedsReminder(workflow) && reopened.NeedsReminder(workflow with {Title="CI rerun failed"}),
                "views of workflow notices without a body or timestamp persist by content");
            var onNextPage = b with {Id="unread-on-page-2"};
            reopened.Observe(new([onNextPage],false),2);
            reopened.Observe(first,1);
            check(reopened.HasReminder, "a partial first page cannot clear the next page's unread message");
            reopened.Observe(new([onNextPage with {Unread=false}],false),2);
            check(!reopened.HasReminder, "reading a notice on GitHub also removes its reminder on refresh");
            var issue = a with {Id="issue:12",Unread=false};
            reopened.MarkViewed([issue]);
            check(!reopened.Viewed(issue), "repository Issues are not recorded as viewed notification threads");
            var stored = JsonSerializer.Serialize(store.Get("notifications/example/viewed-v1",new Dictionary<string,NotificationInbox.Receipt>()));
            check(stored.Contains("workflow") && !stored.Contains(workflow.Title) && !stored.Contains(a.Repository)
                && !stored.Contains("github.com"), "local revision history contains no message text, URLs or repository names");
        }
        finally { folder.Delete(true); }
    }
}
