using System.Diagnostics;
using Forms=System.Windows.Forms;
namespace Gitstar.Desktop;

public partial class MainWindow
{
    private async Task RefreshAsync(bool background=false,bool matchedOnly=false)
    {
        if(refreshing||quitting){if(refreshing&&!background)model.Status="正在检查，已完成的结果会陆续显示，可直接下载或安装。";return;}
        if(background&&!RefreshSchedule.CanStartAutomatic(refreshing,busy,batchPublishing,quitting,clearingCache))return;
        if(matchedOnly&&settings.Bindings.Count==0){model.Status="尚未关联本机软件，请先使用自动匹配 / 批量关联。";return;}
        if(!matchedOnly)lastAttempt=DateTimeOffset.UtcNow;
        await Execute("检查",matchedOnly?"检查已关联软件":background?"后台自动检查关注项目":"手动检查关注项目",async parent=>{
            using var lifetime=CancellationTokenSource.CreateLinkedTokenSource(parent);var ct=lifetime.Token;
            var account=CacheKey;var client=api;var clock=Stopwatch.StartNew();var warnings=new List<string>();
            var guest=client.Token.Length==0;
            var concurrency=guest?4:RepositoryChecks.DefaultConcurrency;
            using var repositorySlots=new SemaphoreSlim(concurrency);
            var checkedNames=new HashSet<string>(StringComparer.OrdinalIgnoreCase);var active=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var bindings=settings.Bindings.Select(binding=>binding.Snapshot()).ToArray();var shown=model.Cards.Select(card=>card.Repository).ToArray();
            var boundNames=bindings.Where(b=>!b.Disabled).Select(b=>b.Repository).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var explicitFollows=settings.ExtraRepositories.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var limitedVersions=0;var publicVersions=0;var verifiedVersions=0;GitHubRateLimitException? guestLimit=null;
            var completed=0;var renderedAt=TimeSpan.FromSeconds(-1);var savedAt=TimeSpan.Zero;var dirty=false;
            var localDone=false;var starsDone=matchedOnly||client.Token.Length==0;var groupsDone=starsDone;var starsSucceeded=starsDone;
            void Current(){ct.ThrowIfCancellationRequested();if(exit||quitting||account!=CacheKey||client!=api)throw new OperationCanceledException(ct);}
            void Publish(bool force=false)
            {
                Current();dirty=true;if(!force&&clock.Elapsed-renderedAt<TimeSpan.FromMilliseconds(600))return;renderedAt=clock.Elapsed;dirty=false;
                PlanUpdates();RebuildGroups(false);if(!projectsPage&&!rankingsPage)Display();
                model.Status=$"正在检查 {completed}/{checkedNames.Count} · {active.Count} 个仓库处理中 · 联网 {client.Traffic.Active}/{client.Traffic.Limit} · 已用 {clock.Elapsed.TotalSeconds:0} 秒"+(!localDone?" · 本机复检中":"")+(!starsDone?" · 收藏同步中":"")+(!groupsDone?" · 分组同步中":"")+" · 已完成结果可直接使用";
                if(clock.Elapsed-savedAt>=TimeSpan.FromSeconds(5)){SaveCache();savedAt=clock.Elapsed;}
            }
            var presentation=new System.Windows.Threading.DispatcherTimer{Interval=TimeSpan.FromMilliseconds(600)};
            presentation.Tick+=(_,_)=>{if(dirty&&!ct.IsCancellationRequested&&!exit&&!quitting&&account==CacheKey&&client==api)Publish();};presentation.Start();
            async Task Guard(Func<Task> work){try{await work();}catch{await lifetime.CancelAsync();throw;}}
            async Task CheckRepository(string name,CancellationToken token)
            {
                Current();
                if (FollowLists.IsRemoved(settings, name)) { completed++; Publish(); return; }
                var softwareOnly = guest && (matchedOnly || boundNames.Contains(name) && !explicitFollows.Contains(name));
                client.Traffic.CheckAvailable();
                active.Add(name);Publish();
                async Task Metadata()
                {
                    try
                    {
                        var known = repositories.Find(repo => repo.FullName.Equals(name, StringComparison.OrdinalIgnoreCase));
                        if (known != null && (matchedOnly || known.Starred && client.Token.Length > 0)) return;
                        var fresh = await client.Repo(name, token, background: true);
                        Current();
                        if (FollowLists.IsRemoved(settings, name) || FollowLists.IsRemoved(settings, fresh.FullName)) return;
                        known = repositories.Find(repo => repo.FullName.Equals(name, StringComparison.OrdinalIgnoreCase));
                        repositories.RemoveAll(repo => repo.FullName.Equals(name, StringComparison.OrdinalIgnoreCase));
                        repositories.Add(fresh with { Starred = known?.Starred ?? false });
                    }
                    catch (GitHubRateLimitException error) when (guest)
                    {
                        guestLimit ??= error;
                    }
                    catch (Exception error) when (error is not OperationCanceledException && error is not GitHubRateLimitException)
                    {
                        if (!FollowLists.IsRemoved(settings, name)) warnings.Add(name + "：项目资料未刷新，保留上次数据。" + error.Message);
                    }
                }
                async Task Versions()
                {
                    try
                    {
                        var started = DateTimeOffset.UtcNow;
                        var found = (guest || matchedOnly) && boundNames.Contains(name)
                            ? await client.CheckSoftwareReleases(name, token, bindings, includeHistory: !matchedOnly && !softwareOnly)
                            : new SoftwareReleaseCheck(await client.Releases(name, token, bindings));
                        Current();
                        if (FollowLists.IsRemoved(settings, name)) return;
                        ApplySoftwareReleases(name, found, started);
                        if (found.PublicVersion != null) publicVersions++;
                        verifiedVersions++;
                        Publish();
                    }
                    catch (GitHubRateLimitException error) when (guest)
                    {
                        guestLimit ??= error;
                        limitedVersions++;
                        if (boundNames.Contains(name)) ScheduleGuestSoftwareCheck(error.RetryAt);
                    }
                    catch (Exception error) when (error is not OperationCanceledException && error is not GitHubRateLimitException)
                    {
                        if (!FollowLists.IsRemoved(settings, name)) warnings.Add(name + "：" + error.Message);
                    }
                }
                try{
                    if(guest){await Versions();if(!softwareOnly&&guestLimit==null)await Metadata();}
                    else await Task.WhenAll(Guard(Metadata),Guard(Versions));
                }
                finally{active.Remove(name);completed++;if(!ct.IsCancellationRequested&&!quitting)Publish();}
            }
            Task CheckNames(IEnumerable<string> names)
            {
                var candidates=RepositoryChecks.Prioritize(names,boundNames,shown)
                    .Where(name=>!FollowLists.IsRemoved(settings,name) && checkedNames.Add(name));
                var pending=(guest?candidates.OrderBy(client.LastPublicSoftwareCheck):candidates).ToArray();
                return Guard(()=>RepositoryChecks.Run(pending,async(name,token)=>{
                    await repositorySlots.WaitAsync(token);
                    try{await CheckRepository(name,token);}finally{repositorySlots.Release();}
                },ct,concurrency));
            }
            async Task Local()
            {
                try{await ScanMatchedAsync(ct);Current();}
                catch(Exception error)when(error is not OperationCanceledException){warnings.Add("本机版本复检未完成，保留上次结果。"+error.Message);}
                localDone=true;Publish(true);
            }
            async Task Stars()
            {
                if(starsDone)return;
                var pageChecks=new List<Task>();
                try{
                    try{
                        var found=await client.Stars(ct,page=>{
                            Current();
                            foreach (var repo in page.Where(repo => !FollowLists.IsRemoved(settings, repo.FullName))) PutRepo(repo);
                            Publish();
                            pageChecks.Add(CheckNames(page.Select(repo=>repo.FullName)));
                        },background:true);
                        Current();var names=found.Select(repo=>repo.FullName).ToHashSet(StringComparer.OrdinalIgnoreCase);
                        // Keep local/bound metadata; only a complete response may remove a GitHub follow.
                        repositories=repositories.Where(repo=>!names.Contains(repo.FullName)).Select(repo=>repo with{Starred=false}).Concat(found)
                            .Where(repo => !FollowLists.IsRemoved(settings, repo.FullName)).ToList();starsSucceeded=true;
                    }catch(Exception error)when(error is not OperationCanceledException&&error is not GitHubRateLimitException){warnings.Add("收藏同步未完成，已继续检查已知项目。"+error.Message);}
                    starsDone=true;Publish(true);pageChecks.Add(CheckNames(RepositoryChecks.Targets(false,repositories.Where(repo=>repo.Starred),settings)));
                }catch{
                    await lifetime.CancelAsync();
                    // Observe every page task while retaining the listing error rather than a sibling cancellation.
                    try{await Task.WhenAll(pageChecks);}catch{}
                    throw;
                }
                await Task.WhenAll(pageChecks);
            }
            async Task Groups()
            {
                if(groupsDone)return;
                try{using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);timeout.CancelAfter(TimeSpan.FromSeconds(45));var found=await client.Lists(timeout.Token,background:true);Current();groups=found;}
                catch(OperationCanceledException)when(!ct.IsCancellationRequested){warnings.Add("分组同步超时，已保留原分组。");}
                catch(Exception error)when(error is not OperationCanceledException&&error is not GitHubRateLimitException){warnings.Add("分组同步未完成。"+error.Message);}
                groupsDone=true;Publish(true);
            }
            if(!matchedOnly)recentCacheCleared=false;
            var initial=RepositoryChecks.Targets(matchedOnly,repositories.Where(repo=>repo.Starred),settings);
            var local=Guard(Local);var stars=Guard(Stars);var versions=CheckNames(initial);var groupsTask=Guard(Groups);
            var messages=NotificationSchedule.FollowsUpdates(settings.NotificationIntervalMinutes)?RefreshNotificationBadge(ct):Task.CompletedTask;
            try{await Task.WhenAll(local,versions,stars,groupsTask,messages);}
            finally{presentation.Stop();if(!exit&&!quitting&&account==CacheKey){SaveCache();PlanUpdates();RebuildGroups(false);if(!projectsPage&&!rankingsPage)Display();}}
            Current();client.Traffic.CheckAvailable();var targets=RepositoryChecks.Targets(matchedOnly,repositories.Where(repo=>repo.Starred),settings);
            if(!matchedOnly&&starsSucceeded)releases.RemoveAll(release=>!targets.Contains(release.Repository,StringComparer.OrdinalIgnoreCase));
            SaveCache();Publish(true);if(!matchedOnly&&warnings.Count==0&&limitedVersions==0)settings.LastCheck=DateTimeOffset.UtcNow;
            var newUpdates=updates.Where(update=>!update.PublicPageOnly&&!settings.Notified.Contains($"{update.App.Id}/{update.Release.Id}")).ToList();
            if(newUpdates.Count>0){selfUpdateNotice=null;notificationLocal=true;tray.ShowBalloonTip(6000,"Gitstar",$"{newUpdates.Count} 个已关联软件有新版本，点击打开查看。",Forms.ToolTipIcon.Info);settings.Notified.AddRange(newUpdates.Select(update=>$"{update.App.Id}/{update.Release.Id}"));}
            if(guestLimit==null&&!matchedOnly&&!FollowLists.IsRemoved(settings,AppInfo.Repository)){Release? own=null;try{own=checkedNames.Contains(AppInfo.Repository)?Rules.SelectRelease(releases.Where(release=>release.Repository.Equals(AppInfo.Repository,StringComparison.OrdinalIgnoreCase)),new Binding()):await client.LatestGitstarRelease(ct,background:true);}catch(Exception error)when(error is IOException or HttpRequestException){}Current();if(own!=null&&!FollowLists.IsRemoved(settings,AppInfo.Repository)&&Rules.CompareVersions(own.Tag,typeof(Program).Assembly.GetName().Version?.ToString()??"1.0.0.0")>0&&!settings.Notified.Contains("self/"+own.Id)){selfUpdateNotice=own;notificationLocal=false;tray.ShowBalloonTip(6000,"Gitstar 有新版本",own.Tag+" · 点击查看更新，可直接安装或替换便携版。",Forms.ToolTipIcon.Info);settings.Notified.Add("self/"+own.Id);}}
            Save();
            if (limitedVersions > 0 || publicVersions > 0)
            {
                var detail = publicVersions > 0 ? $" · {publicVersions} 个正式版来自公开发布页" : "";
                var pending = limitedVersions > 0 ? $" · {limitedVersions} 个仓库待补查。{guestLimit!.Message}" : "";
                var other = warnings.Count > 0 ? $" · {warnings.Count} 项待核对：" + string.Join("；", warnings.Take(2)) : "";
                model.Status = $"已核对 {verifiedVersions}/{targets.Length} 个仓库" + detail + pending + other;
                if (verifiedVersions > 0) currentOperation.Value!.Results.Add($"成功：已核对 {verifiedVersions} 个仓库。");
                if (limitedVersions > 0) currentOperation.Value!.Results.Add($"待处理：{limitedVersions} 个仓库待补查。{guestLimit!.Message}");
            }
            else model.Status=warnings.Count==0?$"检查完成 · {targets.Length} 个项目 · 用时 {clock.Elapsed.TotalSeconds:0} 秒 · {updates.Count} 个软件可更新":$"检查完成 · 用时 {clock.Elapsed.TotalSeconds:0} 秒 · {warnings.Count} 项待处理 · "+string.Join("；",warnings.Take(3));
            if(matchedOnly&&!background)await CleanupInstalledPackages();
        },background);
    }
}
