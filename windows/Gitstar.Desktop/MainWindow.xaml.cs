using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using Forms=System.Windows.Forms;
namespace Gitstar.Desktop;

public partial class MainWindow : Window
{
    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);WindowsServices.FitWindow(this,true);ConfigureNativeActivation();
    }
    private readonly LocalStore store;
    private Settings settings;
    private GitHubClient api;
    private readonly MainModel model=new();
    private List<Repository> repositories=[];
    private List<Release> releases=[];
    private List<StarGroup> groups=[];
    private List<InstalledApp> installed=[];
    private bool installedFresh;
    private Task<List<InstalledApp>>? installedScan;
    private string installedScanKey="";
    private long inventoryGeneration;
    private readonly SharedWork<List<InstalledApp>> matchedScans=new();
    private readonly CancellationTokenSource scanLifetime=new();
    private List<UpdateCandidate> updates=[];
    private readonly record struct TransferId(string Account,string Repository,long ReleaseId,bool Install,string Installation,
        string TagPrefix,string AssetPattern,bool IncludePrerelease);
    private readonly Dictionary<TransferId,TransferState> transfers=new();
    private TransferState TransferFor(Release release,bool install,InstalledApp? app=null,Binding? binding=null)
    {
        var path=binding?.ExecutablePath;
        if(string.IsNullOrEmpty(path))path=app?.ExecutablePath;
        var installation=!string.IsNullOrEmpty(path)?"file:"+path:app!=null?"app:"+app.Id:"";
        var key=new TransferId(settings.Account.ToUpperInvariant(),release.Repository.ToUpperInvariant(),release.Id,install,
            installation.ToUpperInvariant(),binding?.TagPrefix??"",binding?.AssetPattern??"",binding?.IncludePrerelease??false);
        if(!transfers.TryGetValue(key,out var transfer))transfers[key]=transfer=new();
        return transfer;
    }
    private TransferState TransferFor(UpdateCandidate update)=>TransferFor(update.Release,true,update.App,update.Binding);
    private void FinishVerifiedUpdate(TransferState state)=>state.Finish(updates.Any(update=>ReferenceEquals(TransferFor(update),state))?"":"已更新");
    private readonly List<Operation> operations;
    private readonly Forms.NotifyIcon tray;
    private readonly DispatcherTimer timer=new() {Interval=TimeSpan.FromMinutes(5)};
    private readonly TaskCoordinator taskCoordinator=new();
    private readonly AsyncLocal<Operation?> currentOperation=new();
    private readonly Dictionary<string,TransferState> taskTransfers=[];
    private bool busy=>taskCoordinator.Count>0;
    private bool clearingCache,recentCacheCleared;
    private bool refreshing,quitting;
    private bool localPage,exit,ready;
    private bool notificationLocal=true;
    private bool syncingGroups;
    private string? automaticCheckId;
    private DateTimeOffset? lastAttempt;
    private readonly bool smokeMode;
    private string CacheKey=>"cache/"+(settings.Account.Length>0?settings.Account:"guest");
    private string OperationsKey=>"operations/"+(settings.Account.Length>0?settings.Account:"guest");
    public MainWindow(bool smoke=false)
    {
        smokeMode=smoke;
        InitializeComponent();DataContext=model;
        SizeChanged+=(_,_)=>ArrangeMainLayout();
        store=new(smoke?Path.Combine(Path.GetTempPath(),"Gitstar-render-"+Guid.NewGuid().ToString("N")):null);
        GitInstallation.PreferredPath=store.Get(GitExecutableKey,"");
        settings=store.Get("settings",new Settings());settings.SelfRepository=AppInfo.Repository;SortFilter.SelectedIndex=settings.RecentSort==UpdateSort.RepositoryUpdated?1:0;ProjectSort.SelectedIndex=settings.ProjectsSort==UpdateSort.RepositoryUpdated?1:0;api=new(settings);AvatarCache.Configure(settings,smoke,api);LoadToken();
        operations=store.Get(OperationsKey,new List<Operation>());
        foreach(var o in operations.Where(x=>x.State is "执行中" or "等待执行"))o.State=o.State=="等待执行"?"已暂停等待":o.Kind=="下载"?"下载已暂停，请重新选择安装包重试":"结果待核实";
        SaveOperations();LoadCache();RebuildGroups();ApplyTheme();AccountLabel();
        InitializeUsage();InitializeRankings();
        tray=new Forms.NotifyIcon {Icon=new System.Drawing.Icon(Application.GetResourceStream(new Uri("pack://application:,,,/Assets/Gitstar.ico"))!.Stream),Text="Gitstar",Visible=!smoke};
        tray.DoubleClick+=(_,_)=>Dispatcher.Invoke(Reopen);
        tray.BalloonTipClicked+=(_,_)=>Dispatcher.Invoke(()=>{
            Reopen();
            if(selfUpdateNotice is {} release){
                var existing=OwnedWindows.OfType<Form>().FirstOrDefault(w=>w.Title=="Gitstar · 设置"&&w.IsVisible);
                if(existing!=null){existing.NavigateSection("关于");existing.Activate();}else SettingsDialog(updateNotice:release);
            }else Page(notificationLocal);
        });
        var menu=new Forms.ContextMenuStrip();menu.Items.Add("打开 Gitstar",null,(_,_)=>Dispatcher.Invoke(Reopen));
        menu.Items.Add("立即检查更新",null,async(_,_)=>await Dispatcher.InvokeAsync(()=>RefreshAsync()));
        menu.Items.Add("任务",null,(_,_)=>Dispatcher.Invoke(()=>Tasks_Click(this,new RoutedEventArgs())));
        menu.Items.Add("设置",null,(_,_)=>Dispatcher.Invoke(()=>Settings_Click(this,new RoutedEventArgs())));
        menu.Items.Add("彻底退出",null,(_,_)=>Dispatcher.Invoke(RequestExit));tray.ContextMenuStrip=menu;
        Closing+=OnClosing;
        ConfigureBackgroundMemory();
        timer.Tick+=async(_,_)=>{
            if(!RefreshSchedule.CanStartAutomatic(refreshing,busy,batchPublishing,quitting,clearingCache))return;
            var now=DateTimeOffset.UtcNow;
            if(NotificationSchedule.IsDue(settings.NotificationIntervalMinutes,noticeLastAttempt,now))_=RefreshNotificationBadge();
            if(api.Token.Length==0&&settings.RefreshIntervalHours>0&&guestSoftwareRetryAt<=now){
                guestSoftwareRetryAt=null;await RefreshAsync(true,matchedOnly:true);
            }else if(RefreshSchedule.IsDue(settings.RefreshIntervalHours,settings.LastCheck,lastAttempt,now))await RefreshAsync(true);
        };
        Loaded+=async(_,_)=>await InitializeSessionAsync();
    }
    internal async Task InitializeSessionAsync()
    {
            if(ready||exit)return;
            ready=true;if(IsVisible&&WindowState!=WindowState.Minimized)UsageOpen();PlanUpdates();Display();
            QueueBackgroundMemoryReclaim();
            if(smokeMode)return;
            ApplicationExit.Observe(Task.Run(()=>SelfUpdateFiles.RetryCleanup(SelfUpdateRoot,scanLifetime.Token)));
            var restartedForUpdate=Environment.GetCommandLineArgs().Contains("--self-update-result");
            if(restartedForUpdate)model.Status=SelfUpdateFiles.LastResult(SelfUpdateRoot);
            if(NotificationSchedule.IsDue(settings.NotificationIntervalMinutes,noticeLastAttempt,DateTimeOffset.UtcNow))_=RefreshNotificationBadge();
            if(exit)return;
            if(settings.Startup)WindowsServices.Startup(true);
            timer.Start();if(RefreshSchedule.IsDue(settings.RefreshIntervalHours,settings.LastCheck,lastAttempt,DateTimeOffset.UtcNow))await RefreshAsync(true);
            else if(settings.Bindings.Count>0||pendingInstallations.Any(item=>item.NewInstall is {Started:true}))await Execute("检测","启动时复检已关联软件",async ct=>{model.Status=$"正在复检 {settings.Bindings.Count} 个已关联软件，已有结果可继续使用…";await ScanMatchedAsync(ct);ct.ThrowIfCancellationRequested();PlanUpdates();Display();StartupCheckCompleted();},true,resources:["cache"]);
            else model.Status="已加载上次检查结果，可手动检查更新。";
            if(restartedForUpdate&&!exit&&!quitting)model.Status=SelfUpdateFiles.LastResult(SelfUpdateRoot);
    }
    private void StartupCheckCompleted()=>model.Status=$"启动复检完成 · {settings.Bindings.Count} 个已关联软件 · {updates.Count} 个可更新";
    private void LoadToken() {ConfigureApiCache();api.CredentialsChanged=auth=>CredentialStorage.Save(store,auth);try{api.SetCredentials(CredentialStorage.Load(store));}catch{model.Status="凭据不可读取，请重新登录。";}}
    private void ConfigureApiCache()
    {
        var accountKey=CacheKey;
        api.ReadReleasePage=key=>store.Get<GitHubClient.ReleasePage?>(accountKey+"/http-releases/"+key,null);
        api.SaveReleasePage=(key,page)=>store.Set(accountKey+"/http-releases/"+key,page);
    }
    private async Task ScanInstalledAsync(bool force=false,CancellationToken ct=default)
    {
        var accountKey=CacheKey;
        if(force && installedScan is {IsCompleted:false})await installedScan.WaitAsync(ct);
        ct.ThrowIfCancellationRequested();
        var generation=inventoryGeneration;var portable=settings.PortableApps.ToArray();var bindings=settings.Bindings.Select(b=>b.Snapshot()).ToArray();var known=installed.ToArray();var inputKey=accountKey+JsonSerializer.Serialize(new{generation,portable,bindings,known});
        if(installedScan==null || installedScan.IsCompleted || installedScanKey!=inputKey){installedScanKey=inputKey;installedScan=Task.Run(()=>WindowsServices.Scan(portable,bindings,known,scanLifetime.Token));}
        var detected=await installedScan.WaitAsync(ct);if(exit || quitting || accountKey!=CacheKey || generation!=inventoryGeneration)return;
        await RecoverInstallerBuilds(detected,ct);
        if(exit || quitting || accountKey!=CacheKey || generation!=inventoryGeneration)return;
        SetInstalled(detected,true);
    }
    private async Task ScanMatchedAsync(CancellationToken ct=default,bool afterChange=false)
    {
        if(afterChange)inventoryGeneration++;var generation=inventoryGeneration;
        if(pendingInstallations.Any(item=>item.NewInstall is {Started:true})){await ScanInstalledAsync(ct:ct);return;}
        var accountKey=CacheKey;var bindings=settings.Bindings.Select(b=>b.Snapshot()).ToArray();var known=installed.ToArray();var portable=settings.PortableApps.ToArray();
        if(bindings.Length==0)return;
        var scanKey=accountKey+JsonSerializer.Serialize(new{generation,bindings,portable,known});
        var fresh=smokeMode&&matchedScanSmoke!=null?await matchedScanSmoke(ct):await matchedScans.Run(scanKey,()=>Task.FromResult(WindowsServices.ScanMatched(bindings,portable,known,scanLifetime.Token)),ct);if(exit || quitting || accountKey!=CacheKey || generation!=inventoryGeneration)return;
        await RecoverInstallerBuilds(fresh,ct);
        if(exit || quitting || accountKey!=CacheKey || generation!=inventoryGeneration)return;
        SetInstalled(installed.Where(a=>!bindings.Any(b=>InstalledVersion.Find([a],b.AppId)!=null)).Concat(fresh).ToList());
    }
    private void SetInstalled(List<InstalledApp> detected,bool fullInventory=false){var repair=InstalledIdentity.Reconcile(settings,detected,installed);installed=repair.Apps;installedFresh=true;if(fullInventory)ReconcileNewInstallations(installed);store.Set("settings",settings);SaveInstalledSnapshot();}
    private void SaveInstalledSnapshot()=>store.Set(CacheKey+"/installed",InstalledSnapshot.Capture(installed,settings.Bindings));
    private void Save(){store.Set("settings",settings);if(installedFresh)SaveInstalledSnapshot();}
    private void SaveOperations()=>store.Set(OperationsKey,operations);
    private void SwitchOperations(){operations.Clear();operations.AddRange(store.Get(OperationsKey,new List<Operation>()));}
    private void LoadCache() {
        installerBuilds=store.Get(InstallerBuildsKey,new List<InstallerBuild>());
        publicSoftwareVersions.Clear();guestSoftwareRetryAt=null;
        if(api.Token.Length==0)
            foreach(var entry in store.Get(CacheKey+"/public-software-releases",new Dictionary<string,PublicReleaseVersion>()))
                if(settings.Bindings.Any(binding=>binding.Repository.Equals(entry.Key,StringComparison.OrdinalIgnoreCase))
                    && !FollowLists.IsRemoved(settings,entry.Key))publicSoftwareVersions.Add(entry.Key,entry.Value);
        PathPreferences.Migrate(settings);store.Set("settings",settings);repositories=store.Get(CacheKey+"/repos",new List<Repository>());recentCacheCleared=store.Get(CacheKey+"/recent-cleared",false);
        repositories.RemoveAll(repo => FollowLists.IsRemoved(settings, repo.FullName));
        var saved=store.Get(CacheKey+"/releases",new List<Release>()).Concat(store.Get(CacheKey+"/matched-releases",new List<Release>()))
            .Where(release => !FollowLists.IsRemoved(settings, release.Repository))
            .GroupBy(release=>(release.Repository.ToLowerInvariant(),release.Id)).Select(group=>group.First());releases=ReleaseRetention.Compact(saved,settings.Bindings);
        groups=store.Get(CacheKey+"/groups",new List<StarGroup>());packages=store.Get(PackagesKey,new List<DownloadedPackage>());var cachedApps=store.Get(CacheKey+"/installed",new InstalledSnapshot(DateTimeOffset.MinValue,[])).Apps;installed=InstalledSnapshot.Capture(InstalledIdentity.Reconcile(settings,cachedApps).Apps,settings.Bindings).Apps;store.Set("settings",settings);installedFresh=false;LoadProjects();LoadPendingInstallations();
    }
    private void SaveCache()
    {
        releases.RemoveAll(release => FollowLists.IsRemoved(settings, release.Repository));
        releases=ReleaseRetention.Compact(releases,settings.Bindings);
        PruneTransfers();
        var bound=settings.Bindings.Select(binding=>binding.Repository).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if(api.Token.Length==0)
            store.Set(CacheKey+"/public-software-releases",publicSoftwareVersions.Where(entry=>bound.Contains(entry.Key)
                && !FollowLists.IsRemoved(settings,entry.Key)).ToDictionary());
        store.Set(CacheKey+"/repos",repositories.Where(repo => !FollowLists.IsRemoved(settings, repo.FullName)).ToList());
        store.Set(CacheKey+"/releases",recentCacheCleared?new List<Release>():releases);
        store.Set(CacheKey+"/matched-releases",releases.Where(release=>bound.Contains(release.Repository)).ToList());
        store.Set(CacheKey+"/groups",groups);
        store.Set(CacheKey+"/recent-cleared",recentCacheCleared);
    }
    private void PruneTransfers()
    {
        var account=settings.Account.ToUpperInvariant();
        var retained=releases.Select(release=>(release.Repository.ToUpperInvariant(),release.Id))
            .Concat(publicSoftwareVersions.Values.Select(version=>version.Details).OfType<Release>().Select(release=>(release.Repository.ToUpperInvariant(),release.Id)))
            .Concat(pendingInstallations.Select(item=>(item.Package.Repository.ToUpperInvariant(),item.Package.ReleaseId))).ToHashSet();
        foreach(var key in transfers.Where(p=>!p.Value.Active && !p.Value.NeedsDetection && (p.Key.Account!=account
            || !retained.Contains((p.Key.Repository,p.Key.ReleaseId)))).Select(p=>p.Key).ToArray())transfers.Remove(key);
    }
    private void AccountLabel(){ConfigureApiCache();model.Account=settings.Account.Length==0?"登录 GitHub":settings.Account;ResetNoticeAccount();}
    private void RebuildGroups(bool refresh=true)
    {
        var selected=(GroupSidebar.SelectedItem as GroupEntry)?.Id??"all";var allGroups=groups.Concat(settings.LocalGroups).ToList();
        var repoNames=repositories.Select(r=>r.FullName).Concat(releases.Select(r=>r.Repository)).Concat(settings.ExtraRepositories).Where(r=>FollowLists.IsVisible(settings,r)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var githubFollowed=FollowLists.GitHub(repositories).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var nextGroups=new List<GroupEntry>{new("all","全部收藏","所有项目",repoNames.Count),new(SpecialFollows.GroupId,"特别关注","心形标记 · 仅保存在本机",SpecialFollows.Visible(settings,repoNames).Length),new("local-following","本地关注","仅保存在本机",FollowLists.Local(repositories,settings.ExtraRepositories,settings.HiddenRepositories).Count(r=>!FollowLists.IsRemoved(settings,r))),new("ungrouped","未分组","账号收藏中未分组",repoNames.Count(r=>githubFollowed.Contains(r)&&!allGroups.Any(g=>g.Repositories.Contains(r,StringComparer.OrdinalIgnoreCase))))};
        nextGroups.AddRange(allGroups.Select(g=>new GroupEntry(g.Source+"/"+g.Id,g.Name,g.Source,g.Repositories.Distinct(StringComparer.OrdinalIgnoreCase).Count(r=>FollowLists.IsVisible(settings,r)&&(g.Source!="GitHub"||githubFollowed.Contains(r))))));
        if(model.Groups.SequenceEqual(nextGroups)){if(refresh)Display();return;}
        syncingGroups=true;
        try{
            for(var position=0;position<nextGroups.Count;position++){if(position>=model.Groups.Count)model.Groups.Add(nextGroups[position]);else if(model.Groups[position]!=nextGroups[position])model.Groups[position]=nextGroups[position];}
            while(model.Groups.Count>nextGroups.Count)model.Groups.RemoveAt(model.Groups.Count-1);
            GroupFilter.ItemsSource=model.Groups.Select(g=>g.Name).ToArray();
            var index=model.Groups.ToList().FindIndex(g=>g.Id==selected);GroupFilter.SelectedIndex=Math.Max(index,0);GroupSidebar.SelectedIndex=GroupFilter.SelectedIndex;
        }finally{syncingGroups=false;}if(refresh)Display();
    }
    private void PlanUpdates()
    {
        ReconcilePendingInstallations();
        updates=[];
        var now = DateTimeOffset.UtcNow;
        foreach (var binding in settings.Bindings.Where(binding => binding.Enabled(now)))
        {
            if (FollowLists.IsRemoved(settings, binding.Repository)) continue;
            var app = InstalledVersion.Find(installed, binding.AppId);
            if (app == null || app.VersionNeedsReview) continue;
            var release = SelectSoftwareRelease(binding, out var publicPageOnly);
            if (release == null || release.Tag == binding.IgnoredTag) continue;

            var asset = app.Portable ? ManagedUpdateRules.Recommend(new(app,binding,release,null),
                DownloadSelectionRules.Find(settings,release.Repository,DownloadPurpose.PortableUpdate,packages),
                System.Runtime.InteropServices.RuntimeInformation.OSArchitecture) ?? Rules.SelectAsset(release, binding) : DownloadSelectionRules.SelectInstaller(release, binding,
                DownloadSelectionRules.Find(settings, release.Repository, DownloadPurpose.Install, packages), System.Runtime.InteropServices.RuntimeInformation.OSArchitecture);
            if (release.Id < 0)
                publicPageOnly = app.Portable
                    ? PackagePreference.Select(release.Assets, System.Runtime.InteropServices.RuntimeInformation.OSArchitecture, binding.AssetPattern, portable:true)==null
                    : asset==null;
            var target = InstallerVersionRules.Target(release, binding, app.Portable ? null : asset,
                InstallerBuild.VerifiedProgram(app,binding) ? installerBuilds : null);
            if (InstallerVersionRules.Compare(target, app.Version, release.Prerelease) > 0) updates.Add(new(app, binding, release, asset) { TargetVersion = target, PublicPageOnly = publicPageOnly });
        }
        if(tray!=null){tray.Text=$"Gitstar · {updates.Count} 个软件可更新";var old=tray.Icon;tray.Icon=TrayBadge.Create(updates.Count>0);old?.Dispose();}
        foreach(var update in updates)
        {
            var state=TransferFor(update);
            if(!state.Active && state.Label is "已更新" or "已安装并关联")
            {
                state.Finish("");
                state.Detail="";
            }
        }
    }
    private void Display()
    {
        if(!ready)return;
        if(IsInBackground){QueueBackgroundMemoryReclaim();return;}
        if(rankingsPage){RenderRankings();return;}
        if(projectsPage){RenderProjects();return;}
        Grid.SetColumn(AddButton,localPage ? 2 : 4);
        Grid.SetColumnSpan(AddButton,localPage ? 2 : 1);
        SortFilter.Visibility=localPage?Visibility.Collapsed:Visibility.Visible;
        BulkDownloadButton.Visibility=localPage?Visibility.Collapsed:Visibility.Visible;
        RemindersButton.Visibility=localPage?Visibility.Visible:Visibility.Collapsed;
        UpdateAllButton.Visibility=localPage?Visibility.Visible:Visibility.Collapsed;
        var search=Search.Text.Trim();var channel=ChannelFilter.SelectedIndex;
        var selectedGroup=(GroupSidebar.SelectedItem as GroupEntry)?.Id??"all";var allGroups=groups.Concat(settings.LocalGroups).ToList();
        var metadata=repositories.ToDictionary(r=>r.FullName,r=>r.Metadata,StringComparer.OrdinalIgnoreCase);
        var repositoryTimes=repositories.ToDictionary(r=>r.FullName,r=>r.Updated,StringComparer.OrdinalIgnoreCase);
        var githubFollowed=FollowLists.GitHub(repositories).ToHashSet(StringComparer.OrdinalIgnoreCase);var localFollowed=FollowLists.Local(repositories,settings.ExtraRepositories,settings.HiddenRepositories).ToHashSet(StringComparer.OrdinalIgnoreCase);
        IEnumerable<Card> cards=localPage?updates.Select(u=>new Card {Release=u.Release,Update=u,Metadata=metadata.GetValueOrDefault(u.Release.Repository)??new()}):releases.Select(r=>new Card {Release=r,Metadata=metadata.GetValueOrDefault(r.Repository)??new(),RepositoryUpdated=repositoryTimes.GetValueOrDefault(r.Repository),ShowRepositoryUpdated=settings.RecentSort==UpdateSort.RepositoryUpdated,FollowSource=githubFollowed.Contains(r.Repository)?"GitHub 关注":"本地关注"});
        if(!localPage&&recentCacheCleared)cards=[];
        cards=cards.Where(c=>channel==1 || (channel==2?c.Release.Prerelease:!c.Release.Prerelease));
        if(!localPage)cards=cards.Where(c=>FollowLists.IsVisible(settings,c.Repository));
        if(!localPage&&selectedGroup=="ungrouped")cards=cards.Where(c=>githubFollowed.Contains(c.Repository)&&!allGroups.Any(g=>g.Repositories.Contains(c.Repository,StringComparer.OrdinalIgnoreCase)));
        if(!localPage&&selectedGroup=="local-following")cards=cards.Where(c=>localFollowed.Contains(c.Repository));
        if(!localPage&&selectedGroup==SpecialFollows.GroupId)cards=cards.Where(c=>SpecialFollows.Contains(settings,c.Repository));
        if(!localPage&&allGroups.FirstOrDefault(g=>g.Source+"/"+g.Id==selectedGroup) is {} filterGroup)cards=cards.Where(c=>filterGroup.Repositories.Contains(c.Repository,StringComparer.OrdinalIgnoreCase)&&(filterGroup.Source!="GitHub"||githubFollowed.Contains(c.Repository)));
        cards=cards.Where(c=>(c.Title+" "+c.Repository+" "+c.Version).Contains(search,StringComparison.OrdinalIgnoreCase));
        if(!localPage)cards=cards.GroupBy(c=>c.Repository,StringComparer.OrdinalIgnoreCase).Select(g=>{var selectedRelease=Rules.SelectRelease(g.Select(c=>c.Release),new Binding{IncludePrerelease=channel!=0})!;return g.First(c=>ReferenceEquals(c.Release,selectedRelease));});
        var selected=model.Cards.Where(c=>c.IsSelected).Select(c=>(c.Repository,c.Release.Id)).Concat(backgroundSelections).ToHashSet();
        var desired=Card.Order(cards).ToList();foreach(var card in desired){card.Transfer=card.Update is {} update?TransferFor(update):TransferFor(card.Release,false);card.IsSpecial=SpecialFollows.Contains(settings,card.Repository);card.IsSelected=model.SelectionMode&&selected.Contains((card.Repository,card.Release.Id));}Card.Reconcile(model.Cards,desired);
        backgroundSelections.Clear();
        UpdateAllButton.IsEnabled=localPage && model.Cards.Count>0 && !taskCoordinator.Uses("managed-batch");
        var now=DateTimeOffset.UtcNow;
        model.CountCaption=localPage?"本机待更新软件":"最近 7 天更新";
        model.Count=localPage?$"{model.Cards.Count} 个可更新":$"{Rules.RecentProjectCount(model.Cards.Select(c=>c.Release),now)} 个项目";
        model.Empty=localPage?"没有已确认的软件更新":"还没有匹配的版本";
        model.Hint=localPage?$"已检测 {installed.Count} 个软件，已关联 {settings.Bindings.Count} 个。点击「自动匹配 / 批量关联」"+(settings.AutoBindMatchedSoftware?"自动添加可靠匹配，其余可手动确认。":"选择软件并确认仓库。"):"登录 GitHub 同步收藏，或添加仓库；也可调整左侧分组、搜索和版本通道。";
        if(search.Length>0)
        {
            model.Empty=localPage?"没有匹配的软件更新":"没有匹配的项目";
            model.Hint="可更换关键词，或在搜索框按 Esc 清空四个模块的搜索条件。";
        }
        else if(!localPage&&selectedGroup==SpecialFollows.GroupId){model.Empty="特别关注中没有匹配的项目";model.Hint="点击项目卡片右上角的心形加入特别关注，也可调整搜索和版本通道。";}
        EmptyPanel.Visibility=model.Cards.Count==0?Visibility.Visible:Visibility.Collapsed;
    }
    private void Filter_Changed(object sender,RoutedEventArgs e){if(sharingSearch||syncingGroups)return;if(GroupSidebar!=null && GroupFilter!=null){syncingGroups=true;try{GroupSidebar.SelectedIndex=GroupFilter.SelectedIndex;}finally{syncingGroups=false;}}Display();}
    private void Sort_Changed(object sender,SelectionChangedEventArgs e){if(!ready)return;settings.RecentSort=SortFilter.SelectedIndex==1?UpdateSort.RepositoryUpdated:UpdateSort.Published;store.Set("settings",settings);Display();}
    private void Sidebar_Changed(object sender,SelectionChangedEventArgs e){if(syncingGroups||GroupFilter==null)return;syncingGroups=true;try{GroupFilter.SelectedIndex=GroupSidebar.SelectedIndex;}finally{syncingGroups=false;}Display();}
    private void Recent_Click(object sender,RoutedEventArgs e)=>Page(false);
    private void Local_Click(object sender,RoutedEventArgs e)=>Page(true);
    private void Page(bool local) {LeaveRankings();UseFeature(local?UsageFeature.LocalPage:UsageFeature.RecentPage);projectsPage=false;ProjectsHost.Visibility=Visibility.Collapsed;UpdatesToolbar.Visibility=UpdatesContent.Visibility=Visibility.Visible;localPage=local;if(local)model.SelectionMode=false;BatchButton.Visibility=local?Visibility.Collapsed:Visibility.Visible;SidebarColumn.Width=new GridLength(local?0:208);GroupPanel.Visibility=local?Visibility.Collapsed:Visibility.Visible;AddButton.Content=local?"自动匹配 / 批量关联":"添加项目";model.Title=local?"本机更新":"最近更新";model.Subtitle=local?"查看已关联软件的新版本，按需下载并安装。":"按收藏分组查看更新内容，将所需安装包保存到指定文件夹。";GroupFilter.IsEnabled=!local;SetPageAccent(local?1:0);Display();}
    private async void Refresh_Click(object sender,RoutedEventArgs e)=>await RefreshAsync(matchedOnly:localPage);
    private async Task Execute(string kind,string description,Func<CancellationToken,Task> work,bool background=false,string[]? resources=null,TransferState? transfer=null,CancellationToken parentToken=default,Func<string?>? parentStopReason=null)
    {
        if(quitting)return;
        if((kind is "自动发布" or "发布" or "源码上传" or "项目删除" or "批量下载" or "发行包读取") && automaticCheckId is {} scanning)taskCoordinator.Pause(scanning);
        var op=new Operation {Kind=kind,Description=description,State="等待执行"};operations.Add(op);
        using var run=taskCoordinator.Start(op.Id,resources??["cache"]);if(transfer!=null)taskTransfers[op.Id]=transfer;SaveOperations();
        var parentCancellation=parentToken.Register(()=>{if(parentStopReason?.Invoke()=="取消")taskCoordinator.Cancel(op.Id);else taskCoordinator.Pause(op.Id);});
        var previous=currentOperation.Value;currentOperation.Value=op;var started=false;
        GitOwnershipException? blockedRepository=null;
        if(kind=="检查"){refreshing=true;if(background)automaticCheckId=op.Id;}
        try {await run.WaitAsync();started=true;UseTask(kind,background);op.State="执行中";SaveOperations();var runningStatus=kind+" · "+description+" · 正在处理…";model.Status=runningStatus;await work(run.Token);op.State=op.Results.Any(r=>r.StartsWith("待处理"))?(op.Results.Any(r=>r.StartsWith("成功"))?"部分完成，请核实待处理项":"未完成，请核实待处理项"):"完成";if(model.Status==runningStatus)model.Status=description+" · "+op.State;}        catch(OperationCanceledException){
            var remote=kind is "自动发布" or "发布" or "发布包管理" or "项目删除" or "源码上传" or "Star管理" or "分组管理" or "批量管理" or "项目管理";
            op.State=!started?"已"+run.StopReason+"等待":remote?"已"+run.StopReason+" · 远程结果待核实":run.StopReason=="取消"?"已取消":kind=="下载"?"已暂停（下载重试会重新开始）":"已暂停";
            model.Status=description+" · "+op.State;
        }        catch(Exception e){
            op.State=kind is "自动发布" or "发布" or "发布包管理" or "项目删除" or "源码上传" or "Star管理" or "分组管理" or "批量管理" or "项目管理"?"结果待核实："+e.Message:"失败："+e.Message;
            model.Status=e.Message;
            if(!background&&!quitting)
            {
                if(e is GitOwnershipException error)blockedRepository=error;
                else DialogMessage.Show(this,e.Message,"操作未完成",MessageBoxButton.OK,MessageBoxImage.Warning);
            }
        }
        finally{if(!ApplicationExit.IsSessionEnding){if(started && (kind is "Star管理" or "分组管理" or "批量管理" or "项目管理")){Save();SaveCache();RebuildGroups();PlanUpdates();Display();}op.Updated=DateTimeOffset.Now;SaveOperations();}taskTransfers.Remove(op.Id);currentOperation.Value=previous;if(kind=="检查"){refreshing=false;if(automaticCheckId==op.Id){automaticCheckId=null;if(run.Token.IsCancellationRequested)lastAttempt=null;}}if(ApplicationExit.IsSessionEnding)parentCancellation.Unregister();else parentCancellation.Dispose();run.Dispose();if(settings.KeepLatestPackages && !quitting && !exit)_=Dispatcher.BeginInvoke(async()=>await CleanupOldPackages());}
        QueueBackgroundMemoryReclaim();
        if(blockedRepository!=null&&!quitting&&GitOwnershipDialog(this,new GitWorkspace(""),blockedRepository,scanLifetime.Token))
            model.Status="Git 已能读取仓库。可重新执行“"+kind+"”。";
    }
    private void Login_Click(object sender,RoutedEventArgs e)
    {
        if(settings.Account.Length>0){AccountDialog();return;}
        if(busy||batchPublishing){DialogMessage.Show(this,"请先等待当前任务完成。","Gitstar");return;}
        AuthorizeGitHub();
    }
    private void AuthorizeGitHub()
    {
        if(settings.ClientId.Length==0){
            WindowsServices.Open("https://github.com/login");
            var setup=new Form(this,"GitHub 登录设置",640,480);
            setup.Label("已在默认浏览器打开 GitHub 登录。首次使用请创建自己的 OAuth App，启用 Device Flow，并填写 Client ID。网页登录后还需授权 Gitstar 才能同步收藏与私有仓库。");
            var client=setup.Text("OAuth App Client ID");
            setup.Action("创建 OAuth App",()=>{WindowsServices.Open("https://github.com/settings/applications/new");return Task.CompletedTask;});
            setup.Action("保存并授权",()=>{if(string.IsNullOrWhiteSpace(client.Text))throw new ArgumentException("请填写 Client ID。");settings.ClientId=client.Text.Trim();Save();setup.Close();return Task.CompletedTask;},true);
            setup.ShowDialog();if(settings.ClientId.Length==0)return;
        }
        var f=new Form(this,"GitHub 浏览器授权",600,390);f.Label("使用自己的 OAuth App Client ID；请在 GitHub 启用 Device Flow。权限 repo 用于私有仓库和发布，user 用于编辑 Star 分组，workflow 用于上传 Actions 文件。user 是较宽的用户读写权限，由浏览器授权页确认。");
        var code=f.Text("授权码","正在获取…");code.IsReadOnly=true;
        var verificationUrl="https://github.com/login/device";
        f.Action("打开浏览器登录",()=>{WindowsServices.Open(verificationUrl);return Task.CompletedTask;},true);
        using var loginCancel=new CancellationTokenSource();f.Action("取消",()=>{loginCancel.Cancel();f.Close();return Task.CompletedTask;});f.Closed+=(_,_)=>ApplicationExit.Cancel(loginCancel);
        f.Loaded+=async(_,_)=>{
            try {
                var authorization=await api.DeviceAuthorization(settings.ClientId,(c,u)=>{code.Text=c;verificationUrl=u;try{Clipboard.SetText(c);}catch(System.Runtime.InteropServices.ExternalException){code.ToolTip="自动复制不可用，请手动复制授权码。";}WindowsServices.Open(verificationUrl);},loginCancel.Token);
                var previous=api.Credentials;api.SetCredentials(authorization);string name;try{name=await api.Account(loginCancel.Token);}catch{api.SetCredentials(previous);throw;}var old=settings;
                if(old.Account.Length>0)store.Set("profile/"+old.Account,old);settings=name==old.Account?old:store.Get("profile/"+name,new Settings());settings.Account=name;settings.ClientId=old.ClientId;settings.Proxy=old.Proxy;settings.DirectConnection=old.DirectConnection;settings.LowImpactScan=old.LowImpactScan;settings.Startup=old.Startup;settings.Dark=old.Dark;settings.RecentSort=old.RecentSort;settings.ProjectsSort=old.ProjectsSort;
                CredentialStorage.Save(store,authorization);Save();SwitchOperations();LoadCache();RebuildGroups();AccountLabel();f.Close();if(projectsPage)await SyncProjects();else await RefreshAsync(matchedOnly:localPage);
            }catch(OperationCanceledException){}catch(Exception ex){code.Text=ex.Message;}
        };f.ShowDialog();
    }
    private async void Notes_Click(object sender,RoutedEventArgs e)
    {
        if((sender as Button)?.Tag is not Card card)return;
        if (card.Ranking is {} entry) { await FollowRankingStar(entry.Repository); return; }
        var text=card.Release.Body;
        if((card.Update?.PublicPageOnly==true||card.Release.Id<0)&&string.IsNullOrWhiteSpace(text))
            text="暂未读取到发布者的更新说明，可打开 GitHub 发布页查看。";
        Form.Notes(this,card.Repository+" · "+card.Release.Tag,text,
            card.Release.Id<=0&&Uri.TryCreate(card.Release.Url,UriKind.Absolute,out var url)&&PublicReleasePage.GitHubUrl(url)?url:null);
    }
    private void ProjectHome_Click(object sender,RoutedEventArgs e)
    {
        var repository=(sender as Button)?.Tag switch{Card card=>card.Repository,ManagedProject project=>project.FullName,_=>null};if(repository==null)return;
        GitHubClient.Validate(repository);WindowsServices.Open("https://github.com/"+repository);e.Handled=true;
    }
    private void CopyProjectAddress_Click(object sender,RoutedEventArgs e)
    {
        var repository=(sender as Button)?.Tag switch{Card card=>card.Repository,ManagedProject project=>project.FullName,_=>null};if(repository==null)return;
        GitHubClient.Validate(repository);var address="https://github.com/"+repository;
        try{Clipboard.SetText(address);model.Status="已复制项目地址："+address;}
        catch(System.Runtime.InteropServices.ExternalException){DialogMessage.Show(this,"剪贴板暂时被其他程序占用，请稍后再试。","复制未完成");}
        e.Handled=true;
    }
    private async void Download_Click(object sender,RoutedEventArgs e)
    {
        if((sender as Button)?.Tag is not Card card)return;
        await DownloadCard(card);
    }
    private async Task DownloadCard(Card card,bool bypassPending=false,PackageSelection? prepared=null,CancellationToken batchToken=default,
        Action<PendingInstallation>? collectForBatch=null)
    {
        if(card.Update?.PublicPageOnly==true){WindowsServices.Open(card.Release.Url);return;}
        if(card.Transfer.Active)return;
        if(quitting||exit)return;
        var downloadAccount=PackagesKey;
        var batch=prepared!=null;
        if(card.Update!=null && !installedFresh){await ScanMatchedAsync();PlanUpdates();Display();if(!updates.Any(u=>u.App.Id==card.Update.App.Id && u.Release.Id==card.Release.Id)){model.Status="已复检当前版本，此软件已不需要该更新。";return;}}
        if(!batch && card.Transfer.NeedsDetection){await ScanMatchedAsync();PlanUpdates();card.Transfer.Finish("");Display();model.Status="已重新检测实际版本，未完成的更新仍保留在列表。";return;}
        if(!batch && !bypassPending && card.Update!=null && PendingForUpdate(card) is {} existing)
        {
            if(settings.ManageLocalUpdates && !unavailablePendingPackages.Contains(existing.Id))
                await RequestPendingUpdate(existing);
            else OpenDownloadDecisionList();
            return;
        }
        var selection=prepared??await ChoosePackage(card);if(selection==null)return;var release=selection.Release;var install=card.Update!=null;
        if (selection.Assets.Count == 0 && selection.SourcePath is { } onlySource)
        {
            await SaveSource(release, onlySource, downloadAccount, card.Transfer);
            return;
        }
        if(!batch&&!ConfirmDownloadSettings(selection.Root,selection.Historical))return;
        if(downloadAccount!=PackagesKey||exit||quitting||batchToken.IsCancellationRequested)return;
        PendingInstallation? managedInstallation=null;
        void ReadyForInstallation(string path)
        {
            if (selection.Managed && (!updates.Any(current => TransferFor(current) == card.Transfer
                && current.Release.Tag == release.Tag && current.Release.Assets.Contains(selection.Asset))
                || TransferFor(card.Update!) != card.Transfer))
                throw new IOException("关联或最新版本已变化，已保存安装包，请重新检查更新。");
            var item = AddPendingInstallation(card,release,path,selection.UserSelected);
            unavailablePendingPackages.Remove(item.Id);
            pendingInstallationMessages.Remove(item.Id);
            if (selection.Managed) managedInstallation = item;
            else { model.Status="安装包已保存，可从下载待处理列表继续安装。";OpenDownloadDecisionList(); }
        }
        var purpose=DownloadSelectionRules.Purpose(install,card.Update?.App.Portable==true);var downloadedAssets=new List<Asset>();
        void RememberVerified(Asset file)
        {
            if (install || batch || downloadAccount != PackagesKey) return;
            downloadedAssets.Add(file);
            RememberPackageSelection(release,purpose,downloadedAssets,selection.UserSelected);
        }
        var stopDownloads=false;var savedCount=0;PendingInstallation? newInstallation=null;foreach(var asset in selection.Assets){
        Operation? fileOperation=null;var downloadTarget=PackageTarget(release,asset,selection.Root);card.Transfer.Stage("等待下载任务");
        await Execute("下载",card.Repository+" · "+asset.Name,async ct=>{
            if(downloadAccount!=PackagesKey)throw new OperationCanceledException("账号已变化，已停止本次下载处理。");
            var state=card.Transfer;var operation=currentOperation.Value!;fileOperation=operation;operation.Repository=card.Repository;operation.Tag=release.Tag;operation.File=downloadTarget;state.Percentage=0;state.Detail=asset.Name;state.Stage("下载中 0%",false);
            try{
                var progressAt=DateTime.MinValue;
                var replaceSame=false;var previousPackage=packages.FirstOrDefault(p=>p.Path.Equals(downloadTarget,StringComparison.OrdinalIgnoreCase)&&PackageRules.MatchesAttachment(p,release,asset));
                if(previousPackage!=null&&await PackageFiles.Matches(previousPackage,ct)){
                    if(downloadAccount!=PackagesKey)throw new OperationCanceledException("账号已变化，未创建其他账号的安装记录。");
                    if (!install && asset.Id == selection.InstallAssetId)
                    {
                        RememberVerified(asset);
                        newInstallation = QueueRecentInstallation(previousPackage, release);
                        savedCount++;
                        state.Finish("安装包已就绪");
                        return;
                    }
                    if(install&&(!bypassPending||selection.Managed)){ReadyForInstallation(downloadTarget);return;}
                    state.Stage("处理同版本安装包");var decision=settings.SameVersionDownload;
                    if(decision==0)decision=await ConfirmDownloadAction(card.Repository+" · "+release.Tag,downloadTarget,"同版本文件已存在，新文件校验成功后才会替换。","重新下载","跳过",ct)?1:2;
                    if(decision==2){RememberVerified(asset);state.Finish("已跳过下载");state.Detail=downloadTarget;operation.Results.Add("已存在同版本安装包，跳过下载和安装。");model.Status="已跳过同版本安装包："+asset.Name;return;}replaceSame=true;
                }
                // Download continuations run on the UI context; report directly to avoid queued percentages overwriting later stages.
                var path=await WindowsServices.Download(api,release,asset,selection.Root,(a,b)=>{if(a<b && DateTime.UtcNow-progressAt<TimeSpan.FromMilliseconds(100))return;progressAt=DateTime.UtcNow;state.Downloaded(a,b);model.Status=$"正在下载 {asset.Name} · {state.Detail}";},ct,()=>{state.Stage("校验中");model.Status="正在校验安装包："+asset.Name;},token=>CanReplacePackage(release,asset,downloadTarget,token,replaceSame),forceDownload:replaceSame,targetPath:downloadTarget);
                model.Status="安装包已保存："+path;
                if(downloadAccount!=PackagesKey)throw new OperationCanceledException("账号已变化，文件已保存，未创建其他账号的安装记录。");
                await RecordPackage(release,asset,path,selection.Root,ct,retainForBatch:selection.Historical);
                if (!install) RememberVerified(asset);
                if (!install)
                {
                    savedCount++;
                    if (asset.Id == selection.InstallAssetId)
                        newInstallation = QueueRecentInstallation(packages.Single(package => package.Path.Equals(path, StringComparison.OrdinalIgnoreCase)), release);
                    state.Finish("已保存文件");
                    state.Detail = $"{savedCount}/{selection.Assets.Count} · {path}";
                    return;
                }
                if(path.EndsWith(".exe",StringComparison.OrdinalIgnoreCase)){state.Stage("检测安装包架构");var platform=await Task.Run(()=>InstallerCompatibility.InspectExe(path,Environment.Is64BitOperatingSystem),ct);if(!platform.Compatible){state.Finish("安装包架构不兼容");state.Detail=platform.Name+" 与当前 Windows 不兼容；安装包已保存，未启动安装器。";throw new IOException(state.Detail);}state.Detail=platform.Name+" · 与当前 Windows 兼容";}
                if(path.EndsWith(".msi",StringComparison.OrdinalIgnoreCase)){state.Stage("检测安装包架构");var platform=await Task.Run(()=>WindowsServices.MsiPlatform(path),ct);if(!Rules.IsCompatibleMsiTemplate(platform,Environment.Is64BitOperatingSystem)){state.Finish("安装包架构不兼容");state.Detail="MSI 平台："+platform+"；安装包已保存，未启动安装器。";throw new IOException(state.Detail);}}
                ReadyForInstallation(path);
            }catch(OperationCanceledException){stopDownloads=true;if(!state.NeedsDetection){state.Finish("重新下载");state.Detail="下载已停止，后续文件不再下载。已保存文件保留。";}throw;}
            catch(Exception ex){stopDownloads=true;if(state.Label!="安装包架构不兼容")state.Finish("重试下载");state.Detail=ex.Message;throw;}
        },background:batch,resources:new[]{"file:"+downloadTarget}.Concat(install?new[]{"app:"+card.Update!.App.Id}:Array.Empty<string>()).ToArray(),transfer:card.Transfer,parentToken:batchToken);
        if(card.Transfer.Active)card.Transfer.Finish("重新下载");
        if(fileOperation==null||fileOperation.State!="完成")stopDownloads=true;if(stopDownloads||quitting)break;
        }
        // The download task must release the application and file locks before installation.
        if(managedInstallation!=null&&!stopDownloads&&downloadAccount==PackagesKey&&!batchToken.IsCancellationRequested)
        {
            if (collectForBatch != null) collectForBatch(managedInstallation);
            else await ContinuePendingInstallation(managedInstallation,selection.Backup,batchToken);
        }
        if(!install&&selection.Assets.Count>1)model.Status=$"所选 {selection.Assets.Count} 个文件，已保存 {savedCount} 个。"+(stopDownloads?"后续下载已停止。":"可在任务记录查看各文件结果。");
        if (!stopDownloads && selection.SourcePath is { } additionalSource)
            await SaveSource(release, additionalSource, downloadAccount, install ? new TransferState() : card.Transfer);
        if(newInstallation!=null&&downloadAccount==PackagesKey&&!quitting&&!exit)
        {
            if(stopDownloads) OpenDownloadDecisionList();
            else if(newInstallation.NewInstall!=null) await ContinueNewInstallation(newInstallation,true,selection.Managed);
            else await ContinuePendingInstallation(newInstallation, selection.Managed ? false : null);
        }
    }
    private static readonly int[] InstallerRecheckDelays = [0, 2000, 5000];

    private async Task<InstalledApp?> RecheckInstaller(PendingInstallation item, string account, TransferState state, CancellationToken ct)
    {
        foreach (var delay in InstallerRecheckDelays)
        {
            if (delay > 0)
            {
                state.Stage("等待安装文件就绪");
                await Task.Delay(delay, ct);
            }
            if (settings.Account != account || exit || quitting) return null;
            state.Stage("检测安装结果");
            await ScanMatchedAsync(ct, afterChange: true);
            ct.ThrowIfCancellationRequested();
            if (settings.Account != account || exit || quitting) return null;
            item = ResolvePendingTarget(item);
            PlanUpdates();
            if (PendingInstallationRules.Installed(item, settings.Bindings, installed, installedFresh))
                return PendingInstallationRules.CurrentApp(item, settings.Bindings, installed);
            if (pendingInstallations.All(entry => entry.Id != item.Id)) break;
        }
        return null;
    }

    private async Task RunBoundInstaller(Card card, string account, CancellationToken ct, PendingInstallation item,
        SilentInstaller? installer=null, string[]? reopen=null, BatchInstallSession.Lease? authorized=null)
    {
        var state=card.Transfer;
        ct.ThrowIfCancellationRequested();
        state.Stage(installer == null ? "安装器运行中" : "后台静默安装 · " + installer.Engine);
        var succeeded = true;
        try{
            if(smokeMode)await (newInstallLaunchSmoke??throw new IOException("Missing isolated installer fixture"))(item.Package.Path,ct);
            else if (authorized != null) await authorized.Run(ct);
            else if (installer != null) await installer.Run(ct);
            else
            {
                using var process = Process.Start(new ProcessStartInfo(item.Package.Path) { UseShellExecute = true })
                    ?? throw new IOException("无法跟踪安装器，请安装后重新核对版本。");
                await process.WaitForExitAsync(ct);
                succeeded = process.ExitCode == 0;
            }
            if (settings.Account != account || exit || quitting) return;
            if (succeeded) MarkPackageApplied(item, installer != null);
            var verified = await RecheckInstaller(item, account, state, ct);
            if (settings.Account != account || exit || quitting) return;
            if (verified != null)
            {
                FinishVerifiedUpdate(state);
                state.Detail = "检测到已安装版本：" + verified.Version;
                model.Status = card.Title + " 已核对安装版本 " + verified.Version;
                Display();
                var verifiedPaths = WindowsServices.UpdatePrograms(verified, verified.ExecutablePath);
                foreach (var program in reopen ?? [])
                    if (verifiedPaths.Contains(program)) await ReopenUpdatedProgram(program, program, ct);
                if (succeeded) await CleanupInstalledPackages(item.Package.Path, prompt:installer==null);
            }
            else if (pendingInstallations.Any(entry => entry.Id == item.Id))
            {
                var actual = PendingInstallationRules.CurrentApp(item, settings.Bindings, installed);
                state.Finish("重新检测版本", true);
                state.Detail = actual == null ? "未找到原安装位置的主程序，请核对安装位置。"
                    : $"本机检测到 {actual.Version}，待安装版本为 {ResolvePendingTarget(item).TargetVersion}。可在安装结束后重新检测本机。";
                pendingInstallationMessages[item.Id] = state.Detail;
                model.Status = card.Title + " · " + state.Detail;
                Display();
            }
            else state.Finish("");
        }catch(OperationCanceledException){state.Finish("重新检测版本",true);state.Detail="已停止等待安装器；安装器仍可继续运行，请稍后检测版本。";throw;}catch(Exception ex){if(state.Active){state.Finish("重新检测版本",true);state.Detail="无法确认安装结果："+ex.Message;}throw;}
    }
    private void Options_Click(object sender,RoutedEventArgs e)
    {
        if((sender as Button)?.Tag is not Card card)return;
        if(card.Ranking is {} entry)
        {
            var menu = new ContextMenu();
            var follow = new MenuItem { Header = "本地关注", IsEnabled = !card.RankingStarred && !HasLocalFollow(card.Repository) };
            follow.Click += (_,_) => FollowRankingLocal(entry.Repository);
            menu.Items.Add(follow);
            var groups = new MenuItem { Header = "关注与分组" };
            groups.Click += (_,_) => { FollowManagementDialog(card.Repository); RenderRankings(); };
            menu.Items.Add(groups);
            menu.PlacementTarget = (Button)sender;
            menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
            menu.IsOpen = true;
            return;
        }
        if(card.Update!=null)SoftwareManagementDialog(focus:card.Update.Binding);else FollowManagementDialog(card.Repository);
    }
    private void Add_Click(object sender,RoutedEventArgs e)
    {
        if(localPage){AutoBindingDialog();return;}
        AddProjectDialog();
    }
    private void Settings_Click(object sender,RoutedEventArgs e)=>SettingsDialog();
    private void SettingsDialog(string? previewPath=null,Release? updateNotice=null)
    {
        bool ActiveRequests()=>busy||batchPublishing||refreshing||noticeChecking||automaticPublishing.Count>0;
        UseFeature(UsageFeature.Settings);
        var f=new Form(this,"设置",940,730);f.Section("GitHub 账号与授权");var client=f.Text("GitHub OAuth App Client ID",settings.ClientId);f.Label("浏览器设备授权无需把 Client Secret 写入客户端。创建 OAuth App 后启用 Device Flow。");
        AddFollowSettings(f);
        f.Section("本地数据与清理");var dataFolder=f.Text("应用数据目录",Path.GetFullPath(store.Root));dataFolder.IsReadOnly=true;dataFolder.ToolTip=dataFolder.Text;var database=f.Text("数据库文件",Path.Combine(dataFolder.Text,"gitstar.db"));database.IsReadOnly=true;database.ToolTip=database.Text;
        var dataActions=new WrapPanel{Margin=new Thickness(0,0,0,8)};f.Fields.Children.Add(dataActions);var openData=f.Action("打开数据目录",()=>{WindowsServices.Open(dataFolder.Text);return Task.CompletedTask;});var copyData=f.Action("复制目录路径",()=>{Clipboard.SetText(dataFolder.Text);return Task.CompletedTask;});foreach(var button in new[]{openData,copyData}){f.Buttons.Children.Remove(button);button.Margin=new Thickness(0,0,8,0);dataActions.Children.Add(button);}
        var cleanCache=f.Action("按模块清理缓存",()=>{CacheCleanupDialog(f);return Task.CompletedTask;});f.Buttons.Children.Remove(cleanCache);cleanCache.Margin=new Thickness(0,0,8,0);dataActions.Children.Add(cleanCache);
        var compactDb=f.Action("整理数据库空间",()=>CompactDatabase(f));f.Buttons.Children.Remove(compactDb);compactDb.Margin=new Thickness(0,0,8,0);dataActions.Children.Add(compactDb);var storageUsage=store.StorageUsage();f.Label("数据库文件："+CacheBytes(storageUsage.Database)+"；有效内容："+CacheBytes(storageUsage.Content)+"；可回收空闲页："+CacheBytes(storageUsage.Free)+"。整理空间保留全部数据，按模块清理仅删除所选缓存。");f.Label("此目录保存登录凭据、设置、分组、软件与源码目录关联、缓存及任务记录。数据库运行时可能同时存在 gitstar.db-wal 和 gitstar.db-shm 文件。");f.Label("清理方法：从系统托盘选择“彻底退出”，再删除上面的应用数据目录。关闭窗口只会收起到托盘；删除数据后应用将恢复初始状态。下载目录中的安装包需单独整理。");
        f.Section("下载与更新");
        var folder = f.Text("默认下载目录",settings.DownloadFolder);
        f.FieldAction(folder, f.Action("浏览…", () => {
            var picker = new OpenFolderDialog { Title="选择默认下载目录" };
            if (Directory.Exists(folder.Text)) picker.InitialDirectory=folder.Text;
            if (picker.ShowDialog(f)==true) folder.Text=picker.FolderName;
            return Task.CompletedTask;
        }));
        var sameVersion = f.Select("同版本安装包已存在时",["每次询问替换或跳过","重新下载并替换","跳过下载和安装"],settings.SameVersionDownload);
        f.Section("源码下载");
        var defaultSource = f.Check("下载附件或更新软件时，同时下载源码 ZIP",settings.DownloadSourceByDefault);
        defaultSource.ToolTip = "适用于最近更新、项目排行、批量下载和本机更新。每次下载时也可以单独选择。";
        var sourceLocation = ProjectText("",12,true);
        sourceLocation.TextWrapping = TextWrapping.Wrap;
        sourceLocation.Margin = new Thickness(0,0,0,6);
        f.Fields.Children.Add(sourceLocation);
        void ShowSourceLocation()
        {
            try { sourceLocation.Text = "源码保存到 " + SourceArchive.SourceFolder(folder.Text); }
            catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException)
            { sourceLocation.Text = "请先填写完整的下载目录。"; }
        }
        folder.TextChanged += (_,_) => ShowSourceLocation();
        ShowSourceLocation();
        var keepSource = f.Check("只保留最新源码 ZIP，手动选择的历史版本单独保存",settings.KeepLatestSource);
        f.Section("安装包管理");
        var keepLatest = f.Check("按项目、平台和发行通道只保留最新安装包",settings.KeepLatestPackages);
        var autoDelete = f.Check("确认安装成功后自动删除安装包",settings.DeleteInstalledPackages);
        var promptDelete = f.Check("检查更新后，询问是否删除已安装的安装包",settings.PromptInstalledPackageCleanup);
        promptDelete.IsEnabled = autoDelete.IsChecked != true;
        autoDelete.Checked += (_,_) => promptDelete.IsEnabled=false;
        autoDelete.Unchecked += (_,_) => promptDelete.IsEnabled=true;
        f.Label("建议保留一份最新安装包，方便离线重装。即使项目下架或附件被撤回，仍可使用本地副本。");
        f.Label("安装包以原名保存在下载目录，校验成功后才替换同名文件。自动清理仅处理 Gitstar 记录中已核实安装成功的文件。");
        f.Section("网络与启动");var proxy=f.Text("应用代理地址（http/https/socks5，无用户名密码；留空使用系统代理）",settings.Proxy);var direct=f.Check("直连（不使用系统代理）",settings.DirectConnection);f.Section("开机静默启动");var startup=f.Check("登录 Windows 后静默启动到托盘",settings.Startup);RenderStartupSettings(f,startup,previewPath);f.Section("外观");var dark=f.Check("深色模式",settings.Dark);
        f.Section("自动检查");var frequency=f.Select("后台刷新频率",RefreshSchedule.Labels,Array.IndexOf(RefreshSchedule.Hours,RefreshSchedule.Normalize(settings.RefreshIntervalHours)));
        f.Label("默认每天刷新一次，也可设为仅手动。切换页面只显示缓存；点击「检查更新」或托盘「立即检查更新」可强制刷新，不受周期限制。后台不下载；关闭窗口收起托盘。");
        var gentleScan=f.Check("低占用扫描（适合共享网络或扫描时容易断网的电脑）",settings.LowImpactScan);
        f.Label("默认最多同时发送 4 个扫描请求，每秒最多启动 8 个。开启后同时最多 2 个，每秒最多启动 2 个。下载和上传速度不受此设置限制。");
        var autoBind=f.Check("自动关联可靠匹配的本机软件",settings.AutoBindMatchedSoftware);
        f.Label("打开「自动匹配 / 批量关联」时，自动添加软件登记的 GitHub 仓库或唯一同名仓库。相似名称、简介和在线搜索结果仍需确认。");
        var manageUpdates=f.Check("下载后静默安装或自动替换本机软件",settings.ManageLocalUpdates);
        f.Label(ManagedUpdateNotice + " 关闭后，单项更新默认只下载。");
        var desktopShortcut=f.Check("自动安装或便携自动替换后创建桌面快捷方式",settings.CreateDesktopShortcut);
        f.Label("核对主程序成功后补建，已有快捷方式会保留。关闭后部分安装器仍可能自行创建。");
        f.Section("消息提醒");var messageFrequency=f.Select("消息轮询周期",NotificationSchedule.Labels,Array.IndexOf(NotificationSchedule.Minutes,NotificationSchedule.Normalize(settings.NotificationIntervalMinutes)));
        f.Label("默认跟随软件更新检查，也可选择独立周期或仅手动刷新。红点只提醒 GitHub 未读且本机还没看过的通知。点开后仅标为本地已读，有新动态时再提醒。后台检查遵守服务器最短请求间隔，失败后暂缓重试。");
        RenderUsage(f,previewPath);
        RenderAbout(f,updateNotice);
        var reauthorize=f.Action("重新授权 GitHub",()=>{if(ActiveRequests())throw new IOException("当前有任务正在使用授权，请在任务结束后重新授权。其他设置仍可查看或保存。");settings.ClientId=client.Text.Trim();Save();f.Close();AuthorizeGitHub();return Task.CompletedTask;});
        var exportConfig=f.Action("导出公共配置",()=>{var d=new SaveFileDialog {Filter="JSON|*.json",FileName="Gitstar-settings.json"};if(d.ShowDialog(f)==true){var publicRepos=repositories.Where(r=>!r.Private).Select(r=>r.FullName).ToHashSet(StringComparer.OrdinalIgnoreCase);var payload=new {schemaVersion=1,repositories=settings.ExtraRepositories.Where(publicRepos.Contains).ToArray(),groups=settings.LocalGroups.Select(g=>g with {Repositories=g.Repositories.Where(publicRepos.Contains).ToList()}).Where(g=>g.Repositories.Count>0).ToArray()};File.WriteAllText(d.FileName,JsonSerializer.Serialize(payload,new JsonSerializerOptions {WriteIndented=true}));}return Task.CompletedTask;});
        var importGroups=f.Action("导入分组",()=>{var d=new OpenFileDialog {Filter="JSON|*.json"};if(d.ShowDialog(f)!=true)return Task.CompletedTask;using var doc=JsonDocument.Parse(File.ReadAllText(d.FileName));if(doc.RootElement.GetProperty("schemaVersion").GetInt32()!=1)throw new IOException("不支持的配置版本。");var incoming=JsonSerializer.Deserialize<List<StarGroup>>(doc.RootElement.GetProperty("groups").GetRawText())??[];if(incoming.Any(g=>g.Repositories.Any(r=>!Rules.ValidRepository(r))))throw new IOException("分组中的仓库格式无效。");if(DialogMessage.Show(f,$"导入 {incoming.Count} 个分组？会作为独立本地分组保留。","Gitstar",MessageBoxButton.OKCancel)==MessageBoxResult.OK){foreach(var g in incoming)settings.LocalGroups.Add(g with {Id=Guid.NewGuid().ToString("N"),Source="导入"});Save();RebuildGroups();}return Task.CompletedTask;});
        var managePackages=f.Action("管理已下载安装包",()=>{var before=(settings.KeepLatestPackages,settings.DeleteInstalledPackages,settings.PromptInstalledPackageCleanup,settings.DownloadFolder);PackageManagerDialog(f);if(before!=(settings.KeepLatestPackages,settings.DeleteInstalledPackages,settings.PromptInstalledPackageCleanup,settings.DownloadFolder)){keepLatest.IsChecked=settings.KeepLatestPackages;autoDelete.IsChecked=settings.DeleteInstalledPackages;promptDelete.IsChecked=settings.PromptInstalledPackageCleanup;folder.Text=settings.DownloadFolder;}return Task.CompletedTask;});managePackages.Name="PackageManagerEntry";managePackages.ToolTip="当前保存规则："+PackageStorageRule;
        f.SectionActions("安装包管理",managePackages);
        f.SectionActions("GitHub 账号与授权",reauthorize);f.SectionActions("关注列表",exportConfig,importGroups);
        f.Action("保存设置",()=>{
            if(proxy.Text.Trim().Length>0 && (!Uri.TryCreate(proxy.Text.Trim(),UriKind.Absolute,out var u)||u.Scheme is not ("http" or "https" or "socks5")||u.UserInfo.Length>0))throw new ArgumentException("代理请输入 http、https 或 socks5 地址，不能包含密码。");
            var networkChanged=(gentleScan.IsChecked==true)!=settings.LowImpactScan||client.Text.Trim()!=settings.ClientId||proxy.Text.Trim()!=settings.Proxy||(direct.IsChecked==true)!=settings.DirectConnection;if(networkChanged&&ActiveRequests())throw new IOException("当前任务正在使用账号与网络连接，请等待任务结束后再修改网络设置；其他设置可以正常保存。");
            settings.SelfRepository=AppInfo.Repository;settings.ClientId=client.Text.Trim();settings.DownloadFolder=Path.GetFullPath(folder.Text);settings.Proxy=proxy.Text.Trim();settings.LowImpactScan=gentleScan.IsChecked==true;settings.DirectConnection=direct.IsChecked==true;settings.Startup=startup.IsChecked==true;settings.Dark=dark.IsChecked==true;
            settings.NotificationIntervalMinutes=NotificationSchedule.Minutes[messageFrequency.SelectedIndex];
            settings.AutoBindMatchedSoftware=autoBind.IsChecked==true;
            settings.ManageLocalUpdates=manageUpdates.IsChecked==true;
            settings.CreateDesktopShortcut=desktopShortcut.IsChecked==true;
            settings.SameVersionDownload=sameVersion.SelectedIndex;settings.DownloadSourceByDefault=defaultSource.IsChecked==true;settings.KeepLatestSource=keepSource.IsChecked==true;settings.KeepLatestPackages=keepLatest.IsChecked==true;settings.DeleteInstalledPackages=autoDelete.IsChecked==true;settings.PromptInstalledPackageCleanup=promptDelete.IsChecked==true;settings.RefreshIntervalHours=RefreshSchedule.Hours[frequency.SelectedIndex];WindowsServices.Startup(settings.Startup);Save();if(networkChanged){var authorization=api.Credentials;api.Dispose();api=new(settings);ConfigureApiCache();api.CredentialsChanged=auth=>CredentialStorage.Save(store,auth);api.SetCredentials(authorization);AvatarCache.Configure(settings,false,api);}ApplyTheme();Display();f.Close();return Task.CompletedTask;
        },true);f.Action("取消",()=>{f.Close();return Task.CompletedTask;}).IsCancel=true;f.EnableEditGuard();f.SectionNavigation(previewPath!=null?(Environment.GetCommandLineArgs().Contains("--settings-usage")?"使用统计":Environment.GetCommandLineArgs().Contains("--settings-follow")?"关注列表":Environment.GetCommandLineArgs().Contains("--settings-about")?"关于":Environment.GetCommandLineArgs().Contains("--settings-appearance")?"外观":Environment.GetCommandLineArgs().Contains("--settings-auto")?"自动检查":Environment.GetCommandLineArgs().Contains("--settings-messages")?"消息提醒":Environment.GetCommandLineArgs().Contains("--settings-startup")?"开机静默启动":"下载与更新"):updateNotice!=null?"关于":null);if(previewPath!=null)f.RenderPreview(previewPath);f.ShowDialog();
    }
    private void SourceDialog(ManagedProject? project=null,string? previewPath=null)
    {
        var f=new Form(this,"上传更新",900,800);var workspace=project==null?null:Workspace(project);f.Label("目标项目："+(project?.FullName??"在高级操作中填写"));
        var folder=f.Text("源码目录",workspace?.Folder??"");folder.IsReadOnly=true;
        var status=new TextBlock{Text="正在读取本地变更…",TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,0,0,12),FontSize=12};status.SetResourceReference(TextBlock.ForegroundProperty,"Muted");f.Fields.Children.Add(status);
        var selected=new ObservableCollection<SourceChange>();var selection=new ListBox{ItemsSource=selected,MaxHeight=250,MinHeight=80,BorderThickness=new Thickness(0),Background=Brushes.Transparent,ItemContainerStyle=(Style)f.FindResource("SourceChangeRow")};ScrollViewer.SetHorizontalScrollBarVisibility(selection,ScrollBarVisibility.Disabled);
        var factory=new FrameworkElementFactory(typeof(CheckBox));var fileLabel=new FrameworkElementFactory(typeof(TextBlock));fileLabel.SetBinding(TextBlock.TextProperty,new System.Windows.Data.Binding("Label"));fileLabel.SetValue(TextBlock.TextTrimmingProperty,TextTrimming.CharacterEllipsis);factory.AppendChild(fileLabel);factory.SetBinding(FrameworkElement.ToolTipProperty,new System.Windows.Data.Binding("Label"));factory.SetBinding(CheckBox.IsCheckedProperty,new System.Windows.Data.Binding("Selected"){Mode=System.Windows.Data.BindingMode.TwoWay});factory.SetValue(FrameworkElement.MarginProperty,new Thickness(0,5,0,5));selection.ItemTemplate=new DataTemplate{VisualTree=factory};VirtualizingPanel.SetIsVirtualizing(selection,true);VirtualizingPanel.SetVirtualizationMode(selection,VirtualizationMode.Recycling);f.Fields.Children.Add(selection);
        var quick=new WrapPanel();f.Fields.Children.Add(quick);foreach(var option in new[]{("全选",true),("清空",false)}){var b=new Button{Content=option.Item1,Padding=new Thickness(10,5,10,5)};b.Click+=(_,_)=>{foreach(var row in selected)row.Selected=option.Item2;};quick.Children.Add(b);}
        var message=f.Text("提交说明（自动生成，可修改）");var advanced=f.Advanced();TextBox repo=null!,branch=null!,review=null!;
        f.Into(advanced,()=>{repo=f.Text("目标仓库",project?.FullName??"");repo.IsReadOnly=project!=null;branch=f.Text("分支",workspace?.Branch is {Length:>0}?workspace.Branch:project?.DefaultBranch is {Length:>0}?project.DefaultBranch:"main");review=f.Text("Git 状态与远程详情","",true);review.IsReadOnly=true;});
        var advancedActions=new WrapPanel();advanced.Children.Add(advancedActions);
        void Extra(string title,Func<Task> work){var button=f.Action(title,work);f.Buttons.Children.Remove(button);advancedActions.Children.Add(button);}
        string reviewedFolder="",reviewedRepo="",generatedMessage="";GitProjectState? state=null;bool scanning=false,closed=false;Button? upload=null,choose=null;
        f.Closed+=(_,_)=>closed=true;
        void Update(){var chosen=selected.Where(c=>c.Selected).Select(c=>c.Change).ToArray();var next=SourceWorkflow.CommitMessage(chosen);if(message.Text.Length==0||message.Text==generatedMessage)message.Text=next;generatedMessage=next;if(upload!=null){upload.Content=state?.Changes.Count==0?(state.SourceSynced?"重新核实":"推送已有提交"):"上传更新";upload.IsEnabled=!scanning&&state!=null&&(chosen.Length>0||state.Commit.Length>0&&state.Changes.Count==0);}if(choose!=null)choose.IsEnabled=!scanning;}
        void Apply(GitProjectState fresh){state=fresh;folder.Text=fresh.Folder;branch.Text=fresh.Branch;reviewedFolder=fresh.Folder;reviewedRepo=Rules.RepositoryName(repo.Text);selected.Clear();foreach(var change in fresh.Changes){var row=new SourceChange{Change=change,Selected=true};row.PropertyChanged+=(_,_)=>Update();selected.Add(row);}review.Text=$"分支：{fresh.Branch}\norigin：{fresh.Remote}\nHEAD：{fresh.Commit}\n\n{fresh.Summary}";status.Text=$"{fresh.Branch} · {fresh.Changes.Count} 个变更，已默认勾选，可取消不需要上传的文件。";status.Text=fresh.SyncSummary;if(project!=null&&previewPath==null)RememberWorkspace(project,fresh);Update();}
        async Task Scan(){if(scanning||closed)return;if(folder.Text.Length==0){status.Text="选择源码目录后会自动检查并准备上传。";return;}scanning=true;state=null;Update();status.Text="正在检查源码目录与变更…";try{var target=Rules.RepositoryName(repo.Text);GitHubClient.Validate(target);var model=project??new ManagedProject(target,"",false,"main",true,false,false,DateTimeOffset.MinValue);var fresh=await ResolveWorkspaceRoot(f,model,folder.Text,branch.Text.Trim());if(fresh!=null)fresh=await VerifySourceRemote(fresh,target,CancellationToken.None);if(!closed){if(fresh!=null)Apply(fresh);else status.Text="尚未关联此目录，可更换目录或重新检查。";}}catch(Exception ex){if(!closed)status.Text=ex.Message+" 可点击更换目录重试。";}finally{scanning=false;if(!closed)Update();}}
        choose=f.Action("更换目录",async()=>{var d=new OpenFolderDialog{Title="选择源码目录"};if(d.ShowDialog(f)==true){folder.Text=d.FolderName;await Scan();}});
        f.Action("重新检查",Scan);
        Extra("预览差异",async()=>{if(state==null)throw new IOException("请先选择有效的源码目录。");var paths=selected.Where(x=>x.Selected).SelectMany(x=>x.Change.Paths).Distinct().ToArray();if(paths.Length==0)throw new IOException("请先勾选文件。");var git=new GitWorkspace("");var diff=await git.Run(state.Folder,CancellationToken.None,["diff","--no-ext-diff","--",..paths]);Form.Notes(f,"选中变更",string.Join("\n",paths)+"\n\n"+diff+"\n\n新增文件可在本地目录查看原文件。");});
        Extra("提交身份",()=>{var identity=new Form(f,"本仓库提交身份",590,470);var name=identity.Text("提交者名称");var email=identity.Text("提交者邮箱");identity.Label("已配置的身份保持不变；缺失时上传将使用 GitHub 用户名与隐私邮箱。");identity.Action("保存",async()=>{if(string.IsNullOrWhiteSpace(name.Text)||string.IsNullOrWhiteSpace(email.Text))throw new IOException("请填写名称和邮箱。");var path=Path.GetFullPath(folder.Text);var git=new GitWorkspace("");var author=name.Text.Trim();var address=email.Text.Trim();var saved=false;await Execute("本地项目","设置提交身份",async ct=>{await git.Inspect(path,ct);await git.Run(path,ct,"config","--local","user.name",author);await git.Run(path,ct,"config","--local","user.email",address);saved=true;},resources:["git:"+path]);if(saved)identity.Close();},true);identity.ShowDialog();return Task.CompletedTask;});
        Extra("推送已有提交",async()=>{if(state==null)throw new IOException("请先选择有效源码目录。");var path=state.Folder;var target=Rules.RepositoryName(repo.Text);var targetBranch=branch.Text.Trim();if(project!=null)await api.VerifyProjectWrite(project,scanLifetime.Token);f.Close();await Execute("源码上传",target,async ct=>{currentOperation.Value!.Repository=target;await api.EnsureFreshToken(ct);var git=new GitWorkspace(api.Token);await git.Push(path,target,targetBranch,ct);if(project!=null)RememberWorkspace(project,await VerifySourceRemote(await git.Inspect(path,ct),target,ct));model.Status="已有提交已推送。";},resources:["repo:"+target,"git:"+path]);});
        upload=f.Action("上传更新",async()=>{
            if(api.Token.Length==0)throw new IOException("请先登录 GitHub。");if(state==null)throw new IOException("请先选择有效的源码目录。");var path=Path.GetFullPath(folder.Text);var target=Rules.RepositoryName(repo.Text);if(reviewedFolder!=path||reviewedRepo!=target)throw new IOException("目录或仓库改变，请重新检查。");var reviewedState=state;var current=await new GitWorkspace("").Inspect(path,CancellationToken.None);if(!SourceWorkflow.SameSnapshot(reviewedState,current)){Apply(await VerifySourceRemote(current,target,CancellationToken.None));status.Text="源码在上次检查后发生变化，列表已更新，请确认后上传。";return;}if(current.Changes.Count==0){current=await VerifySourceRemote(current,target,CancellationToken.None);Apply(current);if(current.SourceSynced){status.Text=current.SyncSummary;return;}}var chosen=selected.Where(x=>x.Selected).SelectMany(x=>x.Change.Paths).Distinct().ToArray();var pushOnly=current.Changes.Count==0&&current.Commit.Length>0;if(!pushOnly&&chosen.Length==0)throw new IOException("请勾选上传文件。");if(!pushOnly&&string.IsNullOrWhiteSpace(message.Text))throw new IOException("请填写提交说明。");var targetBranch=branch.Text.Trim();var commitMessage=message.Text;if(project!=null)await api.VerifyProjectWrite(project,scanLifetime.Token);f.Close();
            await Execute("源码上传",target,async ct=>{currentOperation.Value!.Repository=target;await api.EnsureFreshToken(ct);var git=new GitWorkspace(api.Token);var fresh=await git.Inspect(path,ct);if(!ProjectRules.MatchesRemote(fresh.Remote,target))throw new IOException("origin 已改变，请重新关联。");if(!SourceWorkflow.SameSnapshot(current,fresh))throw new IOException("源码在准备上传后发生变化，请重新检查并确认文件。");if(pushOnly)await git.Push(path,target,targetBranch,ct);else{await git.EnsureIdentity(path,api.CommitIdentity,ct);await git.Upload(path,target,targetBranch,commitMessage,chosen,ct);}if(project!=null)RememberWorkspace(project,await VerifySourceRemote(await git.Inspect(path,ct),target,ct));model.Status=pushOnly?"已有提交已推送。":"源码更新已上传。";},resources:["repo:"+target,"git:"+path]);
        },true);Update();
        if(previewPath!=null){if(project!=null){var fixture=projectStates.GetValueOrDefault(project.FullName)??new GitProjectState(workspace?.Folder??@"D:\Projects\Gitstar","main","https://github.com/"+project.FullName+".git",new string('a',40),[new(" M","windows/Gitstar.Desktop/MainWindow.xaml.cs")],"1 file changed");if(Environment.GetCommandLineArgs().Contains("--source-synced"))fixture=fixture with{Changes=[],RemoteCommit=fixture.Commit};Apply(fixture);}f.RenderPreview(previewPath);}else f.ContentRendered+=async(_,_)=>await Scan();f.ShowDialog();
    }
    private void PublishDialog(ManagedProject? project=null,ProjectVersion? version=null,string? previewPath=null)
    {
        var f=new Form(this,"更新发布版本",880,740);f.HeaderActions.Children.Add(ProjectText(project?.FullName??"在高级操作中填写目标仓库",13,true));var config=project==null?null:SuggestedAutomation(project);var account=ProjectsKey;Button? publishButton=null;var reading=previewPath==null&&project!=null&&version?.Draft!=true;
        f.Section("版本与附件");var releaseFolder=f.Text("本地发行目录",config?.ReleaseFolder??"");releaseFolder.IsReadOnly=true;var tag=f.Text("版本号（留空自动识别）","");tag.ToolTip="同版本更新需要确认覆盖，填写新版本号可发布新版本。";var beta=f.Check("测试版",version?.Prerelease??false);var readNotes=ReleaseNotesEditor(f,project,config,version?.Body??"",previewPath!=null);
        f.Label("上传文件（支持多选）");var assets=new ReleaseFilePicker();assets.Load(releaseFolder.Text,config?.SelectedAssets);f.Fields.Children.Add(assets);f.Label("默认全选。手工调整后按项目记住选择，后续自动更新也只上传勾选文件；新增文件不会自动加入已保存的选择。");
        var versionHint=new TextBlock{TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,0,0,10),FontSize=12};versionHint.SetResourceReference(TextBlock.ForegroundProperty,"Muted");f.Fields.Children.Insert(f.Fields.Children.IndexOf(beta),versionHint);
        var fileHeading=f.Fields.Children[f.Fields.Children.IndexOf(assets)-1];var fileHelp=f.Fields.Children[f.Fields.Children.IndexOf(assets)+1];foreach(var child in new UIElement[]{versionHint,fileHeading,assets,fileHelp})f.Fields.Children.Remove(child);var fileIndex=f.Fields.Children.IndexOf(beta)+1;foreach(var child in new UIElement[]{versionHint,fileHeading,assets,fileHelp})f.Fields.Children.Insert(fileIndex++,child);
        f.Closed+=(_,_)=>{if(project!=null&&account==ProjectsKey&&projectsPage&&selectedProject==project.FullName)RenderProjectDetails(project);};
        void PersistSelection(){if(project==null||previewPath!=null&&!Environment.GetCommandLineArgs().Contains("--release-selection"))return;if(account!=ProjectsKey)throw new IOException("账号已改变，请重新打开发布窗口。");RememberReleaseFileSelection(project,releaseFolder.Text,assets.SelectedNames);}
        void ReadVersionHint(){try{var resolved=ManualReleaseRules.Version(tag.Text,assets.SelectedPaths,releaseFolder.Text,project?.Name??"");versionHint.Text=(tag.Text.Trim().Length==0?"应用文件版本：":"使用填写版本：")+resolved;}catch(IOException ex){versionHint.Text=ex.Message;}if(publishButton!=null)publishButton.IsEnabled=!reading&&assets.SelectedPaths.Length>0;}
        assets.SelectionChanged+=()=>{PersistSelection();ReadVersionHint();};tag.TextChanged+=(_,_)=>ReadVersionHint();ReadVersionHint();
        f.Section("高级选项");var advanced=new StackPanel();f.Fields.Children.Add(advanced);TextBox repo=null!,commit=null!,id=null!;f.Into(advanced,()=>{repo=f.Text("目标仓库",project?.FullName??"");commit=f.Text("提交 SHA（自动读取，可手动指定）",project!=null&&projectStates.TryGetValue(project.FullName,out var localState)?localState.Commit:"");id=f.Text("草稿 ID（继续发布时自动填写）",version?.Draft==true?version.Id.ToString():"");});repo.IsReadOnly=project!=null;if(version?.Draft==true)id.IsReadOnly=true;
        var readiness=new TextBlock{Text=version?.Draft==true?"继续已有草稿，上传后核对并发布。":"将自动读取本地或远程默认分支提交。",TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,5,0,8),FontSize=12};readiness.SetResourceReference(TextBlock.ForegroundProperty,"Muted");f.Fields.Children.Add(readiness);

        if(reading)f.ContentRendered+=async(_,_)=>{try{var workspace=Workspace(project!);if(workspace!=null&&Directory.Exists(workspace.Folder)){var git=new GitWorkspace("");
                var local=await ReadWithOwnershipRepair(f,git,()=>git.Inspect(workspace.Folder,scanLifetime.Token),scanLifetime.Token);
                if(local==null){commit.Clear();readiness.Text="尚未信任源码目录，请在项目中检查并修复权限后重试。";return;}
                if(!ProjectRules.MatchesRemote(local.Remote,project!.FullName))throw new IOException("本地 origin 与项目不一致，请先关联正确的源码目录。");commit.Text=local.Commit;}else commit.Text=await api.BranchCommit(project!.FullName,project.DefaultBranch,CancellationToken.None);readiness.Text=commit.Text.Length>0?"提交已读取；发布前会验证已上传到 GitHub。":"源码还没有提交，请先上传更新。";}catch(Exception ex){commit.Text="";readiness.Text=ex.Message+" 可在高级操作指定提交。";}finally{reading=false;if(publishButton!=null)publishButton.IsEnabled=assets.SelectedPaths.Length>0;}};
        var chooseReleaseFolder=f.Action("选择文件夹",()=>{var d=new OpenFolderDialog{Title="选择发行文件夹"};if(Directory.Exists(releaseFolder.Text))d.InitialDirectory=releaseFolder.Text;if(d.ShowDialog(f)==true){releaseFolder.Text=d.FolderName;assets.Load(d.FolderName,project==null?null:SuggestedAutomation(project).SelectedAssets);PersistSelection();ReadVersionHint();}return Task.CompletedTask;});
        f.FieldAction(releaseFolder,chooseReleaseFolder);f.InlineChoice(tag,beta);
        var openRelease=f.Action("查看仓库",()=>{var r=Rules.RepositoryName(repo.Text);GitHubClient.Validate(r);WindowsServices.Open("https://github.com/"+r+"/releases");return Task.CompletedTask;});
        f.Buttons.Children.Remove(openRelease);advanced.Children.Add(openRelease);
        async Task Publish(bool releaseNow){
            if(reading)throw new IOException("正在读取提交，请稍候。");
            if(api.Token.Length==0)throw new IOException("请先登录 GitHub。");var r=Rules.RepositoryName(repo.Text);GitHubClient.Validate(r);
            var paths=assets.SelectedPaths.ToList();if(paths.Any(p=>!File.Exists(p)))throw new IOException("有安装包路径不存在。");if(paths.Select(Path.GetFileName).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=paths.Count)throw new IOException("安装包文件名重复。");
            if(paths.Count==0)throw new IOException("请选择需要上传的安装包。");
            var resolvedTag=ManualReleaseRules.Version(tag.Text,paths,releaseFolder.Text,project?.Name??r.Split('/').Last());
            var resume=long.TryParse(id.Text,out var existing);
            var t=resolvedTag;var sha=commit.Text.Trim();var body=readNotes();var pre=beta.IsChecked==true;
            if(project!=null)await api.VerifyProjectWrite(project,scanLifetime.Token);
            if(ProjectsKey!=account||!f.IsVisible)return;
            var found=await api.AutomationRelease(r,t,"",pre,CancellationToken.None);var overwrite=false;
            if(found.Release is {} prior){
                var confirmation=new Form(f,"版本已存在",650,530);confirmation.Label(r+" · "+prior.GetProperty("tag_name").GetString()+" 已存在。默认跳过上传；强制覆盖会更新所选附件和日志，保留版本标签。");var files=confirmation.Text("将上传的附件",string.Join(Environment.NewLine,paths.Select(p=>Path.GetFileName(p)+" · "+new FileInfo(p).Length.ToString("N0")+" 字节")),true);files.IsReadOnly=true;
                confirmation.Action("强制覆盖",()=>{overwrite=true;confirmation.Close();return Task.CompletedTask;},true);confirmation.Action("跳过",()=>{confirmation.Close();return Task.CompletedTask;});confirmation.ShowDialog();if(!overwrite){readiness.Text="同版本已存在，已跳过上传。";return;}
            }
            f.Close();
            var publishTransfer=new TransferState();publishTransfer.Stage("准备发行文件");
            await Execute("发布",r+" · "+t,async ct=>{
                var op=currentOperation.Value!;op.Repository=r;op.Tag=t;SaveOperations();
                void PublishProgress(string text){publishTransfer.Stage(text);publishTransfer.Detail="";model.Status=r+" · "+text;}
                void UploadProgress(ReleaseUploadProgress info){void Apply(){if(exit)return;publishTransfer.Stage(info.Label,info.AwaitingResponse);publishTransfer.Percentage=info.Percentage;publishTransfer.Detail=info.Detail;model.Status=r+" · "+info.Label+" · "+info.Detail;}if(Dispatcher.CheckAccess())Apply();else Dispatcher.BeginInvoke(Apply);}
                var stage=Path.Combine(store.Root,"release-staging",Guid.NewGuid().ToString("N"));try{
                var packages=await ReleaseAssetFiles.Stage(paths,stage,ct);
                var draft=await api.PrepareManualRelease(r,t,sha,body,pre,resume?existing:null,ct,overwrite);RememberProjectVersion(r,GitHubClient.ParseProjectVersion(draft));
                var releaseId=draft.GetProperty("id").GetInt64();op.RemoteId=releaseId;SaveOperations();
                var verifiedAssets=new HashSet<string>();var uploaded=0;var reused=0;foreach(var package in packages){PublishProgress("同步安装包："+package.OriginalName);if(await api.SyncReleaseAsset(r,releaseId,package.Path,package.Name,package.Size,package.Sha,ct,verifiedAssets,PublishProgress,UploadProgress))uploaded++;else reused++;}
                var verified=await api.ReleaseDetails(r,releaseId,ct);var assetNames=string.Join("\n",verified.GetProperty("assets").EnumerateArray().Select(a=>$"{a.GetProperty("name").GetString()} · {a.GetProperty("size").GetInt64()/1024.0/1024:F1} MB"));
                if(!draft.GetProperty("draft").GetBoolean()){await api.UpdateAutomationRelease(r,releaseId,draft.GetProperty("tag_name").GetString()!,sha,body.Length>0?body:draft.GetProperty("body").GetString()??"",pre,ct);}
                else if(releaseNow)await api.Publish(r,releaseId,ct);
                var latest=await api.ProjectVersionDetails(r,releaseId,ct);latest=latest with{LastUploadedAt=DateTimeOffset.UtcNow,LastUploadedCount=uploaded,LastReusedCount=reused,LastAction=latest.Draft?"更新草稿":overwrite?"强制覆盖":"发布版本"};RememberProjectVersion(r,latest);await RefreshReleaseDirectoryStatus(r,ct);
                if(releaseNow&&latest.Draft)throw new IOException("GitHub 尚未确认版本已发布，草稿记录已更新，可点击“核实状态”继续核实。");
                op.Results.Add($"成功：上传 {uploaded} 个，复用 {reused} 个附件");
                model.Status=latest.Draft?$"草稿已保留，Release ID：{releaseId}。":"版本已发布："+r+" · "+latest.Tag;
                }finally{try{Directory.Delete(stage,true);}catch(IOException){}catch(UnauthorizedAccessException){}}
            },resources:["repo:"+r],transfer:publishTransfer);
        }
        if(previewPath!=null&&Environment.GetCommandLineArgs().Contains("--release-selection"))ReleaseFileSelectionSmoke(project!,assets,previewPath);
        f.Action("取消",()=>{f.Close();return Task.CompletedTask;}).IsCancel=true;f.Footnote("附件选择按项目记忆；更新说明在上传时重新读取。");f.SectionNavigation(previewPath!=null&&Environment.GetCommandLineArgs().Contains("--release-notes")?"更新说明":null);publishButton=f.Action("发布更新",()=>Publish(true),true);publishButton.IsEnabled=!reading&&assets.SelectedPaths.Length>0;var saveDraft=f.Action("保存为草稿",()=>Publish(false));f.Buttons.Children.Remove(saveDraft);advanced.Children.Add(saveDraft);if(previewPath!=null){versionHint.Text="应用文件版本：1.0.0.0";File.WriteAllText(Path.ChangeExtension(previewPath,".version.json"),JsonSerializer.Serialize(new{Tag=tag.Text,Directory=releaseFolder.Text,Editable=!tag.IsReadOnly,DraftId=id.Text}));f.RenderPreview(previewPath);}f.ShowDialog();
    }
    private void OnClosing(object? sender,CancelEventArgs e) {if(exit)return;e.Cancel=true;Hide();model.Status="Gitstar 已收起到托盘，后台任务继续运行。";}
    public async void RenderSmoke(string path,bool cards=false,bool local=false,bool dark=false,bool firstGroup=false,bool matching=false,bool settingsPreview=false,bool avatars=false,bool progressPreview=false,bool groupPreview=false,bool addPreview=false,bool batchPreview=false,bool tasksPreview=false,bool projectsPreview=false,bool sourcePreview=false,bool createPreview=false,bool projectSettingsPreview=false,bool workspacePreview=false,bool publishPreview=false,bool automationPreview=false)
    {
        settings.Dark=dark;ApplyTheme();
        if(Environment.GetCommandLineArgs().Contains("--self-update")){await SelfUpdateSmoke(path);exit=true;tray.Dispose();api.Dispose();store.Dispose();Application.Current.Shutdown();return;}
        if(Environment.GetCommandLineArgs().Contains("--scan-pipeline")){await ScanningSmoke(path);exit=true;tray.Dispose();api.Dispose();store.Dispose();Application.Current.Shutdown();return;}
        if(Environment.GetCommandLineArgs().Contains("--managed-updates")){await ManagedUpdatesSmoke(path);exit=true;tray.Dispose();api.Dispose();store.Dispose();Application.Current.Shutdown();return;}
        if(Environment.GetCommandLineArgs().Contains("--guest-software")){await GuestSoftwareSmoke(path);exit=true;tray.Dispose();api.Dispose();store.Dispose();Application.Current.Shutdown();return;}
        if(Environment.GetCommandLineArgs().Contains("--session-shutdown")){await SessionShutdownSmoke(path);return;}
        if(Environment.GetCommandLineArgs().Contains("--manual-exit")){await ManualExitSmoke(path);return;}
        if(Environment.GetCommandLineArgs().Contains("--layout-compact")){Width=940;Height=740;}
        if(Environment.GetCommandLineArgs().Contains("--layout-check")){settings.Account="example-developer-with-a-long-account";AccountLabel();ArrangeMainLayout();}
        if(Environment.GetCommandLineArgs().Contains("--download-decisions")){await DownloadDecisionSmoke(path);exit=true;tray.Dispose();api.Dispose();store.Dispose();Application.Current.Shutdown();return;}
        if(Environment.GetCommandLineArgs().Contains("--dialog-ui")){await DialogDesignSmoke(path);exit=true;tray.Dispose();api.Dispose();store.Dispose();Application.Current.Shutdown();return;}
        if(Environment.GetCommandLineArgs().Contains("--software-audit")){SoftwareAuditDialog(this,path);exit=true;tray.Dispose();api.Dispose();store.Dispose();Application.Current.Shutdown();return;}
        if(Environment.GetCommandLineArgs().Contains("--download-settings-notice")){DownloadSettingsNoticeSmoke(path);exit=true;tray.Dispose();api.Dispose();store.Dispose();Application.Current.Shutdown();return;}
        if(Environment.GetCommandLineArgs().Contains("--download-selection")){await DownloadSelectionSmoke(path);exit=true;tray.Dispose();api.Dispose();store.Dispose();Application.Current.Shutdown();return;}
        if(Environment.GetCommandLineArgs().Contains("--pending-installations")){await PendingInstallationsSmoke(path);exit=true;tray.Dispose();api.Dispose();store.Dispose();Application.Current.Shutdown();return;}
        if(Environment.GetCommandLineArgs().Contains("--recent-install")){await RecentInstallationSmoke(path);exit=true;tray.Dispose();api.Dispose();store.Dispose();Application.Current.Shutdown();return;}
        if(Environment.GetCommandLineArgs().Contains("--package-manager")){await PackageManagerSmoke(path);exit=true;tray.Dispose();api.Dispose();store.Dispose();Application.Current.Shutdown();return;}
        if(Environment.GetCommandLineArgs().Contains("--upload-progress")){var state=new TransferState();state.Stage("上传中 42%",false);state.Percentage=42;state.Detail=new ReleaseUploadProgress("Example-Setup-x64.exe",7800000,18500000,TimeSpan.FromSeconds(25),false,TimeSpan.Zero).Detail;automaticPublishing["example/Gitstar"]=state;}
        if(Environment.GetCommandLineArgs().Contains("--account-info")){settings.Account="example-user";AccountDialog(path);exit=true;tray.Dispose();api.Dispose();store.Dispose();Application.Current.Shutdown();return;}
        if(Environment.GetCommandLineArgs().Contains("--notification-dot"))NotificationsDot.Visibility=Visibility.Visible;
        if(Environment.GetCommandLineArgs().Contains("--notifications")){NotificationDialog(path);exit=true;tray.Dispose();api.Dispose();store.Dispose();Application.Current.Shutdown();return;}
        if(Environment.GetCommandLineArgs().Contains("--portable-update")){await PortableUpdateSmoke(path);exit=true;tray.Dispose();api.Dispose();store.Dispose();Application.Current.Shutdown();return;}
        if(Environment.GetCommandLineArgs().Contains("--rankings")){await RankingsSmoke(path);return;}
        if(Environment.GetCommandLineArgs().Contains("--repository-search")){RepositorySearchDialog(this,"editor",value=>{},previewPath:path);exit=true;tray.Dispose();api.Dispose();store.Dispose();Application.Current.Shutdown();return;}
        if(Environment.GetCommandLineArgs().Contains("--manual-software")){BindingDialog(path);exit=true;tray.Dispose();api.Dispose();store.Dispose();Application.Current.Shutdown();return;}
        if(Environment.GetCommandLineArgs().Contains("--source-sync")){SourceSyncSmoke(path);exit=true;tray.Dispose();api.Dispose();store.Dispose();Application.Current.Shutdown();return;}
        if(Environment.GetCommandLineArgs().Contains("--workspace-git-setup")){GitSetupDialog(this,GitInstallation.MissingMessage,path);exit=true;tray.Dispose();api.Dispose();store.Dispose();Application.Current.Shutdown();return;}
        if(Environment.GetCommandLineArgs().Contains("--workspace-git-ownership")){GitOwnershipDialog(this,new GitWorkspace(""),new GitOwnershipException(@"C:\Agent\Github_Source\示例项目"),CancellationToken.None,path);exit=true;tray.Dispose();api.Dispose();store.Dispose();Application.Current.Shutdown();return;}
        if(Environment.GetCommandLineArgs().Contains("--follow-removal")){await FollowRemovalSmoke(path);exit=true;tray.Dispose();api.Dispose();store.Dispose();Application.Current.Shutdown();return;}
        if(Environment.GetCommandLineArgs().Contains("--follow-management")){await FollowManagementSmoke(path);exit=true;tray.Dispose();api.Dispose();store.Dispose();Application.Current.Shutdown();return;}
        if(Environment.GetCommandLineArgs().Contains("--reminders")){ReminderSmoke(path);exit=true;tray.Dispose();api.Dispose();store.Dispose();Application.Current.Shutdown();return;}
        var workArea=Forms.Screen.FromHandle(new System.Windows.Interop.WindowInteropHelper(this).Handle).WorkingArea;
        var dpi=VisualTreeHelper.GetDpi(this);
        File.WriteAllText(Path.ChangeExtension(path,".layout.json"),JsonSerializer.Serialize(new {Height=ActualHeight,Width=ActualWidth,WorkAreaHeight=workArea.Height,DpiScale=dpi.DpiScaleY,HeightRatio=ActualHeight*dpi.DpiScaleY/workArea.Height,State=WindowState.ToString()},new JsonSerializerOptions {WriteIndented=true}));
        if(cards){
            releases=[new(101,"example/editor","v2.4.0","编辑器","2026-10-08 · v2.4.0\n## 更新内容\n- 新增工作区搜索，支持按文件类型筛选。\n- 优化大文件打开性能，减少等待时间。\n- 修复窗口恢复后布局错位的问题。\n- 改善快捷键提示。",false,DateTimeOffset.Now,"",[new(1,"Editor-win-x64.exe",50000000,"","")]),new(102,"example/sync","v1.8.2","同步工具","2026-10-08 · v1.8.2",false,DateTimeOffset.Now.AddHours(-3),"",[new(2,"Sync-win-x64.zip",10000000,"","")]),new(103,"example/android","v3.0.0-beta.2","Android 客户端","测试版：调整导航与主题，欢迎试用并反馈问题。",true,DateTimeOffset.Now.AddDays(-1),"",[new(3,"Client.apk",6000000,"","")])];
            if(Environment.GetCommandLineArgs().Contains("--layout-long-version"))releases[0]=releases[0] with{Tag="v2.4.0-preview.20261105.desktop-x64"};
            repositories=releases.Select(r=>new Repository(r.Repository,"",false,true){Metadata=Environment.GetCommandLineArgs().Contains("--repository-facts")?new(12345,"GPL-3.0",DateTimeOffset.Now.AddHours(-2)):new()}).ToList();
            if(avatars){AvatarCache.Configure(settings,false,api);releases[0]=releases[0] with {Repository="x6nux/zed-globalization"};await AvatarCache.Load("x6nux");}
            settings.Dark=dark;ApplyTheme();if(local){installed=[new("fixture1","示例编辑器","2.3.0",""),new("fixture2","示例同步工具","1.8.0","")];settings.Bindings=[new(){AppId="fixture1",Repository="example/editor"},new(){AppId="fixture2",Repository="example/sync"}];PlanUpdates();}
            if(!local){groups=[new("fixture-tools","效率工具","GitHub",["example/editor","example/sync"]),new("fixture-android","Android","GitHub",["example/android"])];settings.LocalGroups=[new("fixture-local","我的常用","本地",["example/editor"])];RebuildGroups();}
            ChannelFilter.SelectedIndex=1;Page(local);
            if(firstGroup&&!local)GroupSidebar.SelectedIndex=model.Groups.ToList().FindIndex(g=>g.Id=="GitHub/fixture-tools");
            if(Environment.GetCommandLineArgs().Contains("--special-follows"))SpecialFollowsSmoke(path,local);
            if(Environment.GetCommandLineArgs().Contains("--external-activation"))await ExternalActivationSmoke(path);
            if(Environment.GetCommandLineArgs().Contains("--repository-facts")){UpdateLayout();IEnumerable<RepositoryFacts> Facts(DependencyObject node){if(node is RepositoryFacts facts)yield return facts;for(var i=0;i<VisualTreeHelper.GetChildrenCount(node);i++)foreach(var found in Facts(VisualTreeHelper.GetChild(node,i)))yield return found;}var visible=Facts(this).ToArray();if(visible.Length==0||visible.Any(row=>row.Metadata?.Stars!=12345))throw new IOException("Card metadata binding failed");bool Aligned(RepositoryFacts facts){var header=(Grid)facts.Parent;var card=(Grid)header.Parent;var action=card.Children.OfType<StackPanel>().First(panel=>Grid.GetColumn(panel)==2);var button=action.Children.OfType<Button>().First();var address=header.Children.OfType<DockPanel>().Single();var a=facts.TranslatePoint(new Point(),card);var b=button.TranslatePoint(new Point(),card);var c=address.TranslatePoint(new Point(),card);return Math.Abs(a.X+facts.ActualWidth-b.X-button.ActualWidth)<1.1&&Math.Abs(a.Y+facts.ActualHeight/2-c.Y-address.ActualHeight/2)<1.1&&facts.ActualHeight<=24.1;}var aligned=visible.All(Aligned);if(!aligned)throw new IOException("Repository facts must share the address row and align with the download button");File.WriteAllText(Path.ChangeExtension(path,".repository-facts.json"),JsonSerializer.Serialize(new{Local=local,SameRowAndRightAligned=aligned,Cards=visible.Length,AllBound=visible.All(row=>row.Metadata?.License=="GPL-3.0"),Labels=visible[0].Children.OfType<Button>().Select(button=>(button.Content as TextBlock)?.Text).ToArray()}));}
            if(batchPreview){model.SelectionMode=true;model.Cards[0].IsSelected=true;}
            if(progressPreview){model.Cards[0].Transfer.Stage("下载中 0%",false);model.Cards[0].Transfer.Downloaded(27000000,50000000);if(model.Cards.Count>1)model.Cards[1].Transfer.Stage("安装器运行中");var before=model.Cards[0].Transfer;Page(!local);Page(local);File.WriteAllText(Path.ChangeExtension(path,".progress.json"),JsonSerializer.Serialize(new{ProgressPreserved=ReferenceEquals(before,model.Cards[0].Transfer),Label=model.Cards[0].Transfer.Label,CountCaption=model.CountCaption,Count=model.Count},new JsonSerializerOptions{WriteIndented=true}));}
        }
        if(Environment.GetCommandLineArgs().Contains("--sorting"))SortingSmoke(path);
        if(Environment.GetCommandLineArgs().Contains("--version-selection"))VersionSelectionSmoke(path);
        if(Environment.GetCommandLineArgs().Contains("--follow-lists"))FollowListSmoke(path);
        if(Environment.GetCommandLineArgs().Contains("--bulk-transfer"))await BulkTransferSmoke(path);
        if(Environment.GetCommandLineArgs().Contains("--download-versions")){await DownloadVersionsSmoke(path);exit=true;tray.Dispose();api.Dispose();store.Dispose();Application.Current.Shutdown();return;}
        if(Environment.GetCommandLineArgs().Contains("--bulk-download")){await BulkDownloadDialog(path);exit=true;tray.Dispose();api.Dispose();store.Dispose();Application.Current.Shutdown();return;}
        if(Environment.GetCommandLineArgs().Contains("--tray-dot"))TrayDotSmoke(path);
        if(Environment.GetCommandLineArgs().Contains("--startup-completion")){
            await Execute("检测","启动时复检已关联软件",ct=>{ct.ThrowIfCancellationRequested();PlanUpdates();Display();StartupCheckCompleted();return Task.CompletedTask;},true,resources:["cache"]);
            var startupStatus=model.Status;var startupFinished=operations.Last().State=="完成"&&startupStatus.StartsWith("启动复检完成");
            await Execute("检测","无自定义提示的任务",ct=>Task.CompletedTask,true,resources:["cache"]);var fallback=model.Status=="无自定义提示的任务 · 完成";
            await Execute("检测","自定义完成提示的任务",ct=>{model.Status="自定义结果保留";return Task.CompletedTask;},true,resources:["cache"]);var preserved=model.Status=="自定义结果保留";
            if(!startupFinished||!fallback||!preserved)throw new IOException("Task completion status regression");model.Status=startupStatus;
            File.WriteAllText(Path.ChangeExtension(path,".completion.json"),JsonSerializer.Serialize(new{StartupFinished=startupFinished,Status=startupStatus,FallbackFinished=fallback,CustomStatusPreserved=preserved}));
        }
        if(projectsPreview){api.Token="offline-fixture";settings.Account="example";AccountLabel();settings.Dark=dark;ApplyTheme();myProjects=[new("example/Gitstar","跨设备 GitHub 项目管理与软件更新助手",false,"main",true,true,false,DateTimeOffset.Now),new("example/NotesKit","轻量笔记与知识库工具",true,"main",true,true,false,DateTimeOffset.Now.AddDays(-1)),new("team/CloudBridge","参与协作的服务连接组件",false,"develop",true,false,false,DateTimeOffset.Now.AddDays(-2))];projectAutomation["example/Gitstar"]=new("example/Gitstar",@"D:\Agant\Github_Source\Gitstar",@"D:\Agant\Github_Releases\Gitstar","windows/Directory.Build.props","main");if(Environment.GetCommandLineArgs().Contains("--repository-facts"))myProjects=myProjects.Select(project=>project with{Metadata=new(12345,"GPL-3.0",DateTimeOffset.Now)}).ToList();projectsSynced=DateTimeOffset.Now;projectWorkspaces=[new("example/Gitstar",@"D:\Agant\Github_Source\Gitstar","main")];projectStates["example/Gitstar"]=new(@"D:\Projects\Gitstar","main","https://github.com/example/Gitstar.git","8a72bd918e23f41c456789012345678901234567",[new(" M","src/MainWindow.xaml"),new("??","docs/Gitstar使用说明.md"),new("??","docs/Windows版本设计.md"),new("??","docs/产品与技术设计.md")],"2 files changed");projectVersions["example/Gitstar"]=[new(2,"v0.2.0-beta.1","工作区管理升级","新增项目工作台、源码变更选择与草稿管理。",true,true,2,DateTimeOffset.Now,""),new(1,"v0.1.1","正式版","优化扫描速度与本机更新体验。",false,false,2,DateTimeOffset.Now.AddDays(-2),"")];Projects_Click(this,new());}
        if(projectsPreview&&Environment.GetCommandLineArgs().Contains("--deleted-project-state")){
            var repo=myProjects.First().FullName;var folder=Path.Combine(store.Root,"retained-project-files");Directory.CreateDirectory(folder);var sourceFile=Path.Combine(folder,"source.txt");var releaseFile=Path.Combine(folder,"installer.exe");File.WriteAllText(sourceFile,"retained source");File.WriteAllText(releaseFile,"retained installer");projectWorkspaces=[new(repo,folder,"main")];projectAutomation[repo]=new(repo,folder,folder);settings.ExtraRepositories.Add(repo);settings.Bindings=[new(){AppId="fixture-app",Repository=repo}];releases=[new(9,repo,"1.0.0.0","","",false,DateTimeOffset.Now,"",[])];store.Set(CacheKey+"/http-releases/"+repo.ToLowerInvariant()+"/1",new{ETag="fixture"});Save();SaveProjects();SaveCache();ForgetDeletedProject(repo);
            using var reopened=new LocalStore(store.Root);var saved=reopened.Get(ProjectsKey,new List<ManagedProject>());var workspaces=reopened.Get(ProjectsKey+"/workspaces",new List<ProjectWorkspace>());var configs=reopened.Get(ProjectsKey+"/automation",new Dictionary<string,ProjectAutomation>());var preferences=reopened.Get("settings",new Settings());
            var cleared=!saved.Any(project=>project.FullName==repo)&&!workspaces.Any(workspace=>workspace.Repository==repo)&&!configs.ContainsKey(repo)&&!reopened.Get(CacheKey+"/releases",new List<Release>()).Any(release=>release.Repository==repo)&&!reopened.DocumentSizes().ContainsKey(CacheKey+"/http-releases/"+repo.ToLowerInvariant()+"/1");var filesRetained=File.ReadAllText(sourceFile)=="retained source"&&File.ReadAllText(releaseFile)=="retained installer";var bindingPaused=preferences.Bindings.Single().Disabled;
            if(!cleared||!filesRetained||!bindingPaused||saved.Count!=2)throw new IOException("Project deletion cleanup regression");File.WriteAllText(Path.ChangeExtension(path,".project-deleted.json"),JsonSerializer.Serialize(new{CacheAndAssociationsCleared=cleared,LocalFilesRetained=filesRetained,BindingPaused=bindingPaused,OtherProjectsRetained=saved.Count}));
        }
        if(projectsPreview&&Environment.GetCommandLineArgs().Contains("--repository-facts")){
            UpdateLayout();var section=(StackPanel)((Border)ProjectDetails.Children[0]).Child;var row=section.Children.OfType<Grid>().First();var facts=row.Children.OfType<RepositoryFacts>().Single();var address=row.Children.OfType<DockPanel>().Single();
            var a=facts.TranslatePoint(new Point(),row);var b=address.TranslatePoint(new Point(),row);var right=Math.Abs(a.X+facts.ActualWidth-row.ActualWidth)<1.1;var same=Math.Abs(a.Y+facts.ActualHeight/2-b.Y-address.ActualHeight/2)<1.1;var count=facts.Children.Count;
            if(!right||!same||count!=2)throw new IOException("Project facts must contain only license and stars on the address row");
            File.WriteAllText(Path.ChangeExtension(path,".project-facts.json"),JsonSerializer.Serialize(new{RightAligned=right,SameRow=same,Items=count}));
        }
        if(projectsPreview&&Environment.GetCommandLineArgs().Contains("--project-health")){await ProjectHealthSmoke(myProjects.First(),path);exit=true;tray.Dispose();api.Dispose();store.Dispose();Application.Current.Shutdown();return;}
        if(projectsPreview&&Environment.GetCommandLineArgs().Contains("--project-status"))await ProjectStatusSmoke(path);
        if(projectsPreview&&Environment.GetCommandLineArgs().Contains("--delete-project")){DeleteProjectDialog(myProjects.First() with{Id=100},path);exit=true;tray.Dispose();api.Dispose();store.Dispose();Application.Current.Shutdown();return;}
        if(projectsPreview&&Environment.GetCommandLineArgs().Contains("--release-directory")){LinkReleaseDirectoryDialog(myProjects.First(),path);exit=true;tray.Dispose();api.Dispose();store.Dispose();Application.Current.Shutdown();return;}
        if(projectsPreview&&Environment.GetCommandLineArgs().Contains("--published-state")){
            var repo="example/Gitstar";var confirmed=projectVersions[repo][0] with{Tag="1.0.0.0",Draft=false,Prerelease=false,AssetCount=4};RememberProjectVersion(repo,confirmed);
            using var reopened=new LocalStore(store.Root);var persisted=reopened.Get(ProjectsKey+"/versions",new Dictionary<string,List<ProjectVersion>>())[repo].Single(version=>version.Id==confirmed.Id);
            if(persisted!=confirmed)throw new IOException("Published state persistence failed");
            File.WriteAllText(Path.ChangeExtension(path,".release-state.json"),JsonSerializer.Serialize(new{persisted.Draft,persisted.Channel,persisted.AssetCount,Persisted=true}));
            ShowProjectTab(2);UpdateLayout();var versionSection=(FrameworkElement)ProjectDetails.Children[3];((ScrollViewer)ProjectDetails.Parent).ScrollToVerticalOffset(versionSection.TranslatePoint(new Point(),ProjectDetails).Y);
        }
        if(Environment.GetCommandLineArgs().Contains("--cache-clean-state")){
            var bindings=settings.Bindings.Count;store.Set("settings",settings);SaveCache();SaveInstalledSnapshot();var before=updates.Count;
            await CacheCleanupService.Clear(store,settings.Account,CacheModule.RecentUpdates,CancellationToken.None,ApplyCacheCleared);Page(false);var recentEmpty=model.Cards.Count==0;Page(true);var localPreserved=updates.Count==before&&installed.Count>0;
            await CacheCleanupService.Clear(store,settings.Account,CacheModule.InstalledApps,CancellationToken.None,ApplyCacheCleared);var localEmpty=updates.Count==0;LoadCache();PlanUpdates();Display();
            if(!recentEmpty||!localPreserved||!localEmpty||settings.Bindings.Count!=bindings||!recentCacheCleared||installed.Count!=0)throw new IOException("Module cache isolation failed");
            File.WriteAllText(Path.ChangeExtension(path,".cache-clean.json"),JsonSerializer.Serialize(new{RecentEmpty=recentEmpty,LocalPreserved=localPreserved,LocalEmpty=localEmpty,BindingsRetained=settings.Bindings.Count,ClearStatePersisted=recentCacheCleared}));
        }
        if(Environment.GetCommandLineArgs().Contains("--cache-cleanup")){
            store.Set("settings",settings);SaveCache();SaveProjects();SaveInstalledSnapshot();operations.AddRange([new(){State="完成",Description="已完成下载"},new(){State="已取消",Description="已取消任务"},new(){State="结果待核实",Description="需要核实的发布",RemoteId=1}]);SaveOperations();CacheCleanupDialog(previewPath:path);exit=true;tray.Dispose();api.Dispose();store.Dispose();Application.Current.Shutdown();return;
        }
        if(projectsPreview&&Environment.GetCommandLineArgs().Contains("--deleted-release-state")){
            var repo="example/Gitstar";var id=projectVersions[repo][0].Id;releases=[new(id,repo,"1.0.0.0","","",false,DateTimeOffset.Now,"",[])];ForgetProjectVersion(repo,id);
            using var reopened=new LocalStore(store.Root);var history=reopened.Get(ProjectsKey+"/versions",new Dictionary<string,List<ProjectVersion>>())[repo];var savedReleases=reopened.Get(CacheKey+"/releases",new List<Release>());
            if(history.Any(version=>version.Id==id)||savedReleases.Any(version=>version.Id==id))throw new IOException("Deleted release remains in persistent cache");File.WriteAllText(Path.ChangeExtension(path,".deleted-release.json"),JsonSerializer.Serialize(new{RemovedFromProjectCache=true,RemovedFromUpdateCache=true,OtherVersionsRetained=history.Count}));
        }
        if(projectsPreview&&Environment.GetCommandLineArgs().Contains("--release-assets")){
            var project=myProjects.First() with{Id=100};var version=projectVersions[project.FullName][0] with{Tag="1.0.0.0",Name="1.0.0.0",Draft=false,Prerelease=false,AssetCount=4};
            ReleaseManagerDialog(new(project,version,false,"fixture",[new(10,"Gitstar.exe",1141999,"sha256:fixture","fixture",""){CreatedAt=DateTimeOffset.Parse("2026-10-14T03:45:12Z")},new(20,"Gitstar-setup.exe",2655147,"sha256:fixture","fixture",""){CreatedAt=DateTimeOffset.Parse("2026-10-14T03:46:25Z")},new(30,"USAGE.md",24994,"sha256:fixture","fixture",""){CreatedAt=DateTimeOffset.Parse("2026-10-14T03:47:08Z")},new(40,"SHA256SUMS.txt",250,"sha256:fixture","fixture",""){CreatedAt=DateTimeOffset.Parse("2026-10-14T03:48:36Z")}]),path);exit=true;tray.Dispose();api.Dispose();store.Dispose();Application.Current.Shutdown();return;
        }
        if(automationPreview){AutomationConfigDialog(myProjects.First(),path);exit=true;tray.Dispose();api.Dispose();store.Dispose();Application.Current.Shutdown();return;}if(workspacePreview){await ResolveWorkspaceRoot(this,myProjects.First(),@"D:\Agant\github-update\outputs\Gitstar-source","main",previewPath:path);exit=true;tray.Icon?.Dispose();tray.Dispose();api.Dispose();store.Dispose();Application.Current.Shutdown();return;}
        if(sourcePreview || createPreview || projectSettingsPreview || publishPreview){if(publishPreview&&Environment.GetCommandLineArgs().Contains("--release-selection"))PrepareReleaseFileSelectionSmoke(myProjects.First());if(sourcePreview)SourceDialog(myProjects.First(),path);else if(publishPreview)PublishDialog(myProjects.First(),Environment.GetCommandLineArgs().Contains("--temporary-draft")?projectVersions["example/Gitstar"][0] with{Tag="untagged-abcd",Name="1.0.0.0"}:null,path);else if(projectSettingsPreview)EditProjectDialog(myProjects.First(),path);else CreateProjectDialog(path);exit=true;tray.Icon?.Dispose();tray.Dispose();api.Dispose();store.Dispose();Application.Current.Shutdown();return;}
        File.WriteAllText(Path.ChangeExtension(path,".layout.json"),JsonSerializer.Serialize(new {Height=ActualHeight,Width=ActualWidth,WorkAreaHeight=workArea.Height,DpiScale=dpi.DpiScaleY,HeightRatio=ActualHeight*dpi.DpiScaleY/workArea.Height,State=WindowState.ToString(),HeaderHeight=((FrameworkElement)Content).Margin.Top+BrandRow.ActualHeight+PageHeaderRow.ActualHeight+PageHeaderRow.Margin.Top+PageHeaderRow.Margin.Bottom,Cards=model.Cards.Count,SelectedGroup=(GroupSidebar.SelectedItem as GroupEntry)?.Id},new JsonSerializerOptions {WriteIndented=true}));
        if(tasksPreview){
            var a=new Operation{Kind="下载",Description="example/editor · Editor-x64.exe",State="执行中"};var b=new Operation{Kind="发布",Description="example/sync · v1.9.0",State="等待执行"};var c=new Operation{Kind="下载",Description="example/android · Client.apk",State="已暂停（下载重试会重新开始）"};operations.AddRange([a,b,c]);
            var failed=new Operation{Kind="自动发布",Repository="example/Gitstar",Description="example/Gitstar",State="结果待核实：安装包命名结果未确认。",RemoteId=411245039,Results=["成功：源码已同步"]};operations.Add(failed);projectAutomation[failed.Repository]=new(failed.Repository,"source","release");
            using var first=taskCoordinator.Start(a.Id,["file:a"]);using var second=taskCoordinator.Start(b.Id,["repo:b"]);var progress=new TransferState();progress.Stage("下载中 42%",false);progress.Percentage=42;progress.Detail="21.0 / 50.0 MB";taskTransfers[a.Id]=progress;TasksDialog(path);exit=true;tray.Dispose();api.Dispose();store.Dispose();Application.Current.Shutdown();return;
        }        if(settingsPreview){if(Environment.GetCommandLineArgs().Contains("--settings-busy"))batchPublishing=true;SettingsDialog(path);exit=true;tray.Icon?.Dispose();tray.Dispose();api.Dispose();store.Dispose();Application.Current.Shutdown();return;}
        if(groupPreview || addPreview){if(groupPreview)GroupEditor(settings.LocalGroups.FirstOrDefault(),path);else AddProjectDialog(path);exit=true;tray.Icon?.Dispose();tray.Dispose();api.Dispose();store.Dispose();Application.Current.Shutdown();return;}
        if(matching){
            settings.Bindings.Clear();
            if(!Environment.GetCommandLineArgs().Contains("--auto-binding"))settings.AutoBindMatchedSoftware=false;
            installedFresh=true;
            installed=[
                new("fixture1","示例编辑器","2.3.0","",RepositoryHint:"example/editor"),
                new("fixture2","Sync","1.8.0",""),
                new("fixture3","未识别的软件","1.0",""),
                new("fixture4","文析助手","2.0.0",""),
                new("fixture5","Sync","1.9.0",""),
                new("fixture6","星图工具 2.4.1 (x64)","2.4.1","",ExecutablePath:@"C:\Example\AstralOverlay.exe"),
                new("fixture7","星图工具 2.4.1 (x86)","2.4.1",""),
                new("fixture8","旧版文档助手 1.4.0 (x64)","1.4.0","",ExecutablePath:@"C:\Example\DocLight.exe"),
                new("fixture9","旧版文档助手 1.4.0 (x64)","1.4.0","",ExecutablePath:@"C:\Example\DocSide.exe")
            ];
            repositories=[new("example/editor","",false),new("example/sync","",false),new("z7786/wenxi","文析助手，跨平台网盘管理软件",false),new("example/wenxi-notes","笔记示例",false)];
            AutoBindingDialog(path);exit=true;tray.Icon?.Dispose();tray.Dispose();api.Dispose();store.Dispose();Application.Current.Shutdown();return;
        }
        if(Environment.GetCommandLineArgs().Contains("--background-memory"))await BackgroundMemorySmoke(path);
        if(Environment.GetCommandLineArgs().Contains("--status-bar")){StatusSmoke(path);if(Environment.GetCommandLineArgs().Contains("--status-details")){StatusButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));exit=true;tray.Dispose();api.Dispose();store.Dispose();Application.Current.Shutdown();return;}}
        if(!Environment.GetCommandLineArgs().Contains("--startup-completion")&&!Environment.GetCommandLineArgs().Contains("--status-bar"))model.Status=cards?"离线样例渲染 · 示例项目仅用于界面检查，不是已同步的 GitHub 数据":"离线界面渲染检查 · 未连接 GitHub";UpdateLayout();await Dispatcher.InvokeAsync(()=>{},DispatcherPriority.ApplicationIdle);if(Environment.GetCommandLineArgs().Contains("--layout-check"))await VerifyMainLayoutResize(path);var bitmap=new System.Windows.Media.Imaging.RenderTargetBitmap((int)ActualWidth,(int)ActualHeight,96,96,PixelFormats.Pbgra32);bitmap.Render(this);var root=(FrameworkElement)Content;var client=new System.Windows.Media.Imaging.CroppedBitmap(bitmap,new Int32Rect(0,0,Math.Min(bitmap.PixelWidth,(int)(root.ActualWidth+root.Margin.Left+root.Margin.Right)),Math.Min(bitmap.PixelHeight,(int)(root.ActualHeight+root.Margin.Top+root.Margin.Bottom))));var encoder=new System.Windows.Media.Imaging.PngBitmapEncoder();encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(client));using(var stream=File.Create(path))encoder.Save(stream);exit=true;tray.Icon?.Dispose();tray.Dispose();api.Dispose();store.Dispose();Application.Current.Shutdown();
    }
}






























