using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
namespace Gitstar.Desktop;
public partial class MainWindow
{
    private bool rankingsPage,rankingControls;
    private RankingKind rankingKind=RankingKind.Trending;
    private int rankingPeriod,rankingPage=1,rankingGeneration;
    private string rankingQuery="";
    private string? rankingProgress, rankingError, rankingSearchRoute;
    private RankingPage? rankingData;
    private CancellationTokenSource? rankingRequest;
    private string rankingLoadKey="";
    private Task? rankingLoad;
    private readonly Dictionary<string,RankingPage> rankingMemory=new();
    private StackPanel rankingCards=null!;
    private TextBlock rankingHint=null!,rankingPageLabel=null!;
    private StackPanel rankingNotice=null!;
    private TextBlock rankingNoticeText=null!;
    private ProgressBar rankingProgressBar=null!;
    private Button rankingPrevious=null!,rankingNext=null!;
    private readonly List<Button> rankingTabs=[];
    private bool sharingSearch;
    private int inputRevision;
    private Func<Task> searchRanking = null!;

    private void ConfigureSearch(Grid host, TextBox input)
    {
        input.MinHeight = 38;
        input.Padding = new Thickness(35,7,34,7);
        input.ToolTip = input.ToolTip + "  ·  Ctrl+F 聚焦，Esc 清空";
        var icon = new System.Windows.Shapes.Path {
            Data=Geometry.Parse("M12,7 A5,5 0 1 1 2,7 A5,5 0 1 1 12,7 M10.5,10.5 L15,15"),
            Stretch=Stretch.Uniform,Width=14,Height=14,StrokeThickness=1.5,
            HorizontalAlignment=HorizontalAlignment.Left,VerticalAlignment=VerticalAlignment.Center,
            IsHitTestVisible=false,Margin=new Thickness(12,0,0,0)
        };
        icon.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty,"Muted");
        host.Children.Add(icon);
        input.KeyDown+=(_,e)=>{if(e.Key==Key.Escape && input.Text.Length>0){input.Clear();e.Handled=true;}};
        var hint = host.Children.OfType<TextBlock>().Single();
        hint.FontSize = 13;
        hint.Margin = new Thickness(36,0,10,0);
        hint.TextTrimming = TextTrimming.CharacterEllipsis;
        var clear = new Button { Content = "×", ToolTip = "清空搜索", Width = 26, Height = 26,
            MinWidth = 0, MinHeight = 0, Margin = new Thickness(0,0,6,0), Padding = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center,
            Style = (Style)FindResource("TertiaryButton"), Visibility = Visibility.Collapsed };
        System.Windows.Automation.AutomationProperties.SetName(clear, "清空搜索");
        clear.Click += (_,_) => { input.Clear(); input.Focus(); };
        host.Children.Add(clear);
        input.TextChanged += async (_,_) => {
            clear.Visibility = input.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            if (sharingSearch) return;
            sharingSearch = true;
            try
            {
                foreach (var other in new[] { Search, ProjectSearch, rankingSearch })
                    if (other.Text != input.Text) other.Text = input.Text;
            }
            finally { sharingSearch = false; }
            var revision = ++inputRevision;
            if (!rankingsPage || input != rankingSearch) return;
            if (input.Text.Trim().Length == 0 && rankingKind != RankingKind.Search) return;
            rankingGeneration++;
            rankingRequest?.Cancel();
            await Task.Delay(450);
            if (revision == inputRevision && rankingsPage && !quitting && !exit)
                await searchRanking();
        };
    }

    private void InitializeRankings()
    {
        rankingRefresh.Click+=async(_,_)=>await LoadRankings(true);
        rankingPeriodChoice.SelectionChanged+=async(_,_)=>{
            if(rankingControls||rankingPeriodChoice.SelectedIndex<0)return;
            rankingPeriod=rankingPeriodChoice.SelectedIndex;
            rankingPage=1;
            rankingData=null;
            await LoadRankings();
        };
        foreach(var (button,kind) in new[]{(TrendingButton,RankingKind.Trending),(NewProjectsButton,RankingKind.New),(PopularButton,RankingKind.Popular)})
        {
            button.Tag=kind;
            button.Click+=async(_,_)=>{
                rankingKind=kind;
                rankingPage=1;
                rankingPeriod=kind==RankingKind.New?1:0;
                rankingQuery="";
                rankingSearch.Clear();
                rankingData=null;
                await LoadRankings();
            };
            rankingTabs.Add(button);
        }
        PreviewKeyDown+=(_,e)=>{
            if (e.Key!=Key.F || Keyboard.Modifiers!=ModifierKeys.Control) return;
            var input=rankingsPage ? rankingSearch : projectsPage ? ProjectSearch : this.Search;
            input.Focus();
            input.SelectAll();
            e.Handled=true;
        };
        ConfigureSearch(UpdateSearchHost, this.Search);
        ConfigureSearch(ProjectSearchHost, ProjectSearch);
        ConfigureSearch(RankingSearchHost, rankingSearch);
        searchRanking = Search;
        async Task Search()
        {
            inputRevision++;
            var text = rankingSearch.Text.Trim();
            if (text.Length == 0)
            {
                rankingKind = RankingKind.Trending;
                rankingPage = 1;
                rankingPeriod = 0;
                rankingQuery = "";
                rankingSearchRoute = null;
                rankingData = null;
                await LoadRankings();
                return;
            }
            try { RepositoryRankings.SearchSteps(text); }
            catch (IOException error)
            {
                rankingProgress = null;
                rankingError = error.Message;
                model.Status = error.Message;
                RenderRankingStatus();
                return;
            }

            rankingQuery = text;
            rankingSearchRoute = null;
            rankingKind = RankingKind.Search;
            rankingPeriod = 0;
            rankingPage = 1;
            rankingData = null;
            await LoadRankings();
        }
        RankingFind.Click+=async(_,_)=>await Search();rankingSearch.KeyDown+=async(_,e)=>{if(e.Key==Key.Enter){e.Handled=true;await Search();}};rankingReturn.Click+=async(_,_)=>{rankingKind=RankingKind.Trending;rankingPeriod=0;rankingPage=1;rankingQuery="";rankingSearch.Clear();rankingData=null;await LoadRankings();};
        var results = new Grid();
        results.RowDefinitions.Add(new() { Height = GridLength.Auto });
        results.RowDefinitions.Add(new());
        Grid.SetRow(results, 1);
        RankingsHost.Children.Add(results);
        rankingNotice = new StackPanel { Margin = new Thickness(0, 4, 0, 12), Visibility = Visibility.Collapsed };
        rankingNoticeText = ProjectText("", 14, true);
        rankingProgressBar = new ProgressBar { Height = 4, Width = 220, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 10, 0, 0) };
        rankingProgressBar.SetResourceReference(Control.ForegroundProperty, "Accent");
        rankingProgressBar.SetResourceReference(Control.BackgroundProperty, "AccentSoft");
        rankingNotice.Children.Add(rankingNoticeText);
        rankingNotice.Children.Add(rankingProgressBar);
        results.Children.Add(rankingNotice);
        rankingCards = new StackPanel();
        var viewport = new ScrollViewer { Content = rankingCards, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        Grid.SetRow(viewport, 1);
        results.Children.Add(viewport);

        var footer=new DockPanel{Margin=new Thickness(0,9,0,0)};Grid.SetRow(footer,2);RankingsHost.Children.Add(footer);var pages=new StackPanel{Orientation=Orientation.Horizontal};DockPanel.SetDock(pages,Dock.Right);footer.Children.Add(pages);rankingPrevious=new Button{Content="上一页",Margin=new Thickness(4,0,0,0)};rankingNext=new Button{Content="下一页",Margin=new Thickness(4,0,0,0)};rankingPageLabel=ProjectText("",12,true);rankingPageLabel.VerticalAlignment=VerticalAlignment.Center;rankingPageLabel.Margin=new Thickness(10,0,10,0);pages.Children.Add(rankingPrevious);pages.Children.Add(rankingPageLabel);pages.Children.Add(rankingNext);var browser=new Button{Content="在 GitHub 查看",Margin=new Thickness(8,0,0,0)};pages.Children.Add(browser);
        browser.Click += (_, _) =>
        {
            if (rankingKind == RankingKind.Trending)
            {
                WindowsServices.Open("https://github.com/trending?since=" + RepositoryRankings.Period(rankingPeriod));
                return;
            }

            var query = rankingKind == RankingKind.Search && rankingSearchRoute is { Length: > 0 } effective ? effective
                : RepositoryRankings.SearchQuery(rankingKind, rankingPeriod, rankingQuery, DateTimeOffset.UtcNow);
            if (rankingData?.StarsFloor > 0) query += " stars:>=" + rankingData.StarsFloor;
            var sort = rankingKind == RankingKind.Search ? "" : "&s=stars&o=desc";
            WindowsServices.Open("https://github.com/search?type=repositories&q=" + Uri.EscapeDataString(query) + sort);
        };
        rankingPrevious.Click += async (_, _) => await ChangeRankingPage(-1);
        rankingNext.Click += async (_, _) => await ChangeRankingPage(1);
        rankingHint=new TextBlock{TextWrapping=TextWrapping.Wrap,FontSize=11,Margin=new Thickness(0,0,8,0),VerticalAlignment=VerticalAlignment.Center};rankingHint.SetResourceReference(TextBlock.ForegroundProperty,"Muted");footer.Children.Add(rankingHint);
    }
    private static Card RankingDownloadCard(string repository) => new()
    {
        Release = new(-1, repository, "HEAD", "", "", false, DateTimeOffset.MinValue, "", [])
    };

    private async void Rankings_Click(object sender,RoutedEventArgs e)
    {
        rankingsPage=true;projectsPage=false;localPage=false;model.SelectionMode=false;UpdatesToolbar.Visibility=UpdatesContent.Visibility=ProjectsHost.Visibility=Visibility.Collapsed;RankingsHost.Visibility=Visibility.Visible;SetPageAccent(3);UseFeature(UsageFeature.Rankings);
        if (rankingSearch.Text.Trim() != rankingQuery) await searchRanking();
        else await LoadRankings();
    }
    private void LeaveRankings()
    {
        inputRevision++;
        rankingsPage = false;
        RankingsHost.Visibility = Visibility.Collapsed;
        rankingGeneration++;
        rankingRequest?.Cancel();
        rankingProgress = rankingError = null;
    }

    private Task ChangeRankingPage(int change)
    {
        rankingPage += change;
        rankingData = null;
        return LoadRankings(searchQuery: rankingKind == RankingKind.Search ? rankingSearchRoute : null);
    }

    private Task LoadRankings(bool force = false, string? searchQuery = null)
    {
        if (rankingKind == RankingKind.Search && rankingPage > 1) searchQuery ??= rankingSearchRoute;
        inputRevision++;
        var key = $"{CacheKey}/{rankingKind}/{rankingPeriod}/{rankingPage}/{rankingQuery.Trim()}";
        if (rankingKind == RankingKind.Search && rankingPage > 1) key += "|" + searchQuery;
        if (!force && rankingLoadKey == key && rankingLoad is { IsCompleted: false } && rankingRequest?.IsCancellationRequested == false)
            return rankingLoad;
        rankingLoadKey = key;
        return rankingLoad = LoadRankingsCore(force, key, searchQuery);
    }

    private async Task LoadRankingsCore(bool force, string memoryKey, string? searchQuery)
    {
        if (!rankingsPage || quitting) return;
        var generation = ++rankingGeneration;
        rankingRequest?.Cancel();
        using var request = new CancellationTokenSource();
        rankingRequest = request;
        var account = CacheKey;
        var kind = rankingKind;
        var period = rankingPeriod;
        var page = rankingPage;
        var query = rankingQuery;
        var key = $"rankings/v1/{kind}/{period}";
        var searching = kind == RankingKind.Search;
        bool Current() => !request.IsCancellationRequested && generation == rankingGeneration && account == CacheKey
            && rankingsPage && !quitting;

        rankingProgress = rankingError = null;
        if (rankingData == null && rankingMemory.TryGetValue(memoryKey, out var memory)) rankingData = memory;
        if (rankingData == null && !searching && page == 1)
        {
            try
            {
                var cached = store.Get<RankingPage?>(key, null);
                if (cached?.Kind == kind && cached.Period == period && cached.Page == page) rankingData = cached;
            }
            catch (Exception error) when (error is JsonException or IOException) { }
        }

        try
        {
            var lifetime = searching ? TimeSpan.FromMinutes(10) : TimeSpan.FromHours(1);
            if (!force && rankingData is { Incomplete: false } fresh && fresh.Kind == kind && fresh.Period == period && fresh.Page == page
                && (searchQuery == null || fresh.SearchQuery == searchQuery)
                && DateTimeOffset.UtcNow - fresh.Fetched is var age && age >= TimeSpan.Zero && age < lifetime)
            {
                if (searching) rankingSearchRoute = fresh.SearchQuery;
                RenderRankings();
                return;
            }

            rankingProgress = searching ? "正在搜索 GitHub 公开项目…" : "正在读取 GitHub 榜单…";
            RenderRankings();
            var data = await api.Rankings(kind, period, page, query, request.Token, searchQuery, message =>
            {
                if (!Current()) return;
                rankingProgress = message;
                RenderRankingStatus();
            });
            if (!Current()) return;

            rankingData = data;
            if (searching) rankingSearchRoute = data.SearchQuery;
            rankingMemory[memoryKey] = data;
            while (rankingMemory.Count > 24) rankingMemory.Remove(rankingMemory.MinBy(entry => entry.Value.Fetched).Key);
            if (!searching && page == 1) store.Set(key, data);
            rankingProgress = null;
            RenderRankings();
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (!Current()) return;
            rankingProgress = null;
            rankingError = (searching ? "搜索未完成。 " : "榜单读取未完成。 ") + error.Message
                + (rankingData != null ? " 已保留上次结果。" : " 可刷新重试。");
            RenderRankings();
        }
        finally
        {
            if (ReferenceEquals(rankingRequest, request))
            {
                rankingRequest = null;
                if (generation == rankingGeneration && rankingProgress != null)
                {
                    rankingProgress = null;
                    if (account != CacheKey)
                    {
                        rankingData = null;
                        rankingSearchRoute = null;
                        rankingError = "账号已切换，可刷新重新读取。";
                        RenderRankings();
                    }
                    else RenderRankingStatus();
                }
            }
        }
    }

    private void RenderRankings()
    {
        if (!rankingsPage || rankingCards == null || IsInBackground) return;
        model.Title=rankingKind==RankingKind.Search?"项目搜索":"项目排行";
        model.Subtitle=rankingKind switch
        {
            RankingKind.Trending=>"查看 GitHub "+new[]{"今日","本周","本月"}[rankingPeriod]+"趋势项目，按官方榜单排序。",
            RankingKind.New=>$"查看近 {RepositoryRankings.NewDays(rankingPeriod)} 天新建的公开项目，按 Stars 排序。",
            RankingKind.Popular=>"查看 GitHub 热门项目，按累计 Stars 排序。",
            _=>"搜索 GitHub 公开仓库，支持项目名、关键词和作者账号。"
        };
        rankingReturn.Visibility=rankingKind==RankingKind.Search?Visibility.Visible:Visibility.Collapsed;
        rankingControls=true;
        rankingPeriodChoice.ItemsSource=rankingKind switch
        {
            RankingKind.New => new[]{"近 7 天","近 30 天","近 90 天"},
            RankingKind.Popular => new[]{"全部时间"},
            _ => new[]{"今日","本周","本月"}
        };
        rankingPeriodChoice.SelectedIndex=rankingPeriod;
        rankingPeriodChoice.Visibility=rankingKind==RankingKind.Search?Visibility.Collapsed:Visibility.Visible;
        rankingPeriodChoice.IsEnabled=rankingKind!=RankingKind.Popular;
        rankingControls=false;
        foreach(var button in rankingTabs){var selected=(RankingKind)button.Tag==rankingKind;button.SetResourceReference(Control.BackgroundProperty,selected?"AccentSoft":"Surface");button.SetResourceReference(Control.ForegroundProperty,selected?"AccentInk":"Ink");}
        rankingCards.Children.Clear();
        foreach(var item in rankingData?.Items??[]){
            var repo=item.Repository;var starred=repositories.Any(known=>known.Starred&&known.FullName.Equals(repo.FullName,StringComparison.OrdinalIgnoreCase));var local=HasLocalFollow(repo.FullName);
            var release = RankingDownloadCard(repo.FullName).Release;
            var card = new Card {
                Release = release, Ranking = item, Metadata = repo.Metadata,
                RankingStarred = starred, IsSpecial = SpecialFollows.Contains(settings,repo.FullName),
                FollowSource = starred ? "GitHub 关注" : local ? "本地关注" : "",
                Transfer = TransferFor(release,false)
            };
            rankingCards.Children.Add(new ContentPresenter { Content = card, ContentTemplate = ReleaseList.ItemTemplate });
        }
        RenderRankingStatus();
    }

    private void RenderRankingStatus()
    {
        if (!rankingsPage || IsInBackground) return;
        var searching = rankingKind == RankingKind.Search;
        var loading = rankingProgress != null;
        var unresolved = rankingData is { Items.Count: 0, Incomplete: true } || rankingData == null && rankingError != null;

        model.CountCaption = searching ? loading ? "搜索进度" : unresolved ? "搜索状态" : "搜索结果" : "当前榜单";
        model.Count = loading && (searching || rankingData == null) ? searching ? "搜索中…" : "读取中…"
            : unresolved ? "未完成" : rankingData == null ? searching ? "待搜索" : "待读取" : $"{rankingData.Items.Count} 个项目";

        string EmptyMessage()
        {
            if (rankingData == null) return searching ? "输入关键词搜索 GitHub 公开项目。" : "点击刷新读取 GitHub 榜单。";
            if (rankingData.Items.Count > 0) return "";
            if (rankingData.Incomplete) return "GitHub 返回了不完整的结果，可刷新重试。";
            if (rankingPage > 1 || rankingData.Total > 0) return "本页暂无可显示的公开项目。";
            return searching ? "没有匹配的公开项目，可换个关键词再搜索。" : "当前榜单暂无项目，可刷新重试。";
        }

        rankingNoticeText.Text = rankingProgress ?? rankingError ?? EmptyMessage();
        rankingNotice.Visibility = rankingNoticeText.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        rankingProgressBar.Visibility = loading ? Visibility.Visible : Visibility.Collapsed;
        rankingProgressBar.IsIndeterminate = loading;
        rankingRefresh.Content = searching ? "刷新搜索" : "刷新榜单";
        rankingRefresh.IsEnabled = !loading;
        rankingPrevious.IsEnabled = !loading && rankingPage > 1;
        rankingNext.IsEnabled = !loading && rankingData?.More == true;
        rankingPageLabel.Text = $"第 {rankingPage} 页";
        rankingHint.Text = rankingData == null ? "" : loading ? "暂时显示上次结果。"
            : $"GitHub · {rankingData.Fetched.ToLocalTime():MM-dd HH:mm} 更新"
                + (searching ? $" · 共 {rankingData.Total:N0} 项（最多浏览前 1000 项）" : rankingKind == RankingKind.Trending ? "" : " · 按 Stars 排序，最多浏览前 1000 项")
                + (rankingData.Incomplete ? " · 返回结果可能不完整，可刷新重试。" : "");
    }

    private void FollowRankingLocal(Repository repo)
    {
        if(!repositories.Any(known=>known.FullName.Equals(repo.FullName,StringComparison.OrdinalIgnoreCase)))PutRepo(repo);SetLocalFollow(repo.FullName,true,false);RebuildGroups();RenderRankings();model.Status="已加入本地关注，可检查更新获取发行版本。";
    }
    private async Task FollowRankingStar(Repository repo)
    {
        if(!ManageReady(true))return;await Execute("Star管理","Star · "+repo.FullName,async ct=>{await SetManagedStar(repo.FullName,true,ct);RebuildGroups();model.Status="GitHub Star 已保存，可在关注与分组中管理。";},resources:["repo:"+repo.FullName]);RenderRankings();
    }
    private async Task RankingsSmoke(string path)
    {
        rankingsPage=true;projectsPage=false;localPage=false;UpdatesToolbar.Visibility=UpdatesContent.Visibility=ProjectsHost.Visibility=Visibility.Collapsed;RankingsHost.Visibility=Visibility.Visible;SetPageAccent(3);
        var examples=new[]{new RankingEntry(new("example/desk-tools","一套简洁的桌面工具，让日常窗口管理、文件处理和快捷操作更顺手。",false){Metadata=new(25431,"MIT",null)},1,"C#",512),new RankingEntry(new("sample/local-notes","Local-first notes with Markdown, fast search and synchronization. 项目介绍显示在这里。",false){Metadata=new(12830,"Apache-2.0",null)},2,"TypeScript",231),new RankingEntry(new("demo/industrial-view","用于设备状态展示与数据分析的可视化工具，提供图表和可配置的工作区。",false){Metadata=new(7621,"GPL-3.0",null)},3,"Python",128)};
        settings.Account="example-user";AccountLabel();var transport=new RankingSmokeTransport();api.Dispose();api=new(settings,transport){Token="fixture"};
        rankingData=new(RankingKind.Trending,0,1,DateTimeOffset.UtcNow,examples.ToList(),3,false);RenderRankings();FollowRankingLocal(examples[0].Repository);var localSaved=settings.ExtraRepositories.Contains("example/desk-tools");await FollowRankingStar(examples[0].Repository);var starSaved=transport.Starred&&repositories.Any(repo=>repo.FullName=="example/desk-tools"&&repo.Starred);var precedence=!FollowLists.Local(repositories,settings.ExtraRepositories,settings.HiddenRepositories).Contains("example/desk-tools");
        rankingKind=RankingKind.Search;rankingQuery="desk";rankingData=null;await LoadRankings(true);var searchWorks=rankingData?.Kind==RankingKind.Search&&rankingData.Items.Count==1&&rankingData.Items[0].Repository.Description=="Search result project introduction";
        var searchCount=transport.SearchRequests;rankingData=null;await LoadRankings();var queryCache=transport.SearchRequests==searchCount&&rankingData?.Kind==RankingKind.Search;rankingQuery="another";rankingData=null;await LoadRankings();var queryIsolated=transport.SearchRequests==searchCount+1;await LoadRankings(true);var forced=transport.SearchRequests==searchCount+2;if(!queryCache||!queryIsolated||!forced)throw new IOException("Ranking cache identity or force-refresh regression");
        await CheckRankingSearchFeedback(path, transport);
        if (Search.Text != "@new-fixture" || ProjectSearch.Text != Search.Text) throw new IOException("排行榜关键词同步失败");
        var beforeSwitch = transport.SearchRequests;
        var positions = new Dictionary<string, double[]>();
        void MeasureToolbar(string page, TextBox input, Grid buttons)
        {
            UpdateLayout();
            var controls = buttons.Children.OfType<Control>().Where(c=>c.IsVisible).OrderBy(Grid.GetColumn).ToArray();
            var values = new[] { input, controls.First(), controls.Last() }.SelectMany(c=>{
                var point=c.TranslatePoint(new Point(),this);
                return new[]{point.X, point.Y, c.ActualWidth, c.ActualHeight};
            }).ToArray();
            if (positions.Count>0 && !values.SequenceEqual(positions.First().Value))
                throw new IOException("切换栏目时搜索框或操作按钮发生偏移："+page);
            positions.Add(page,values);
        }
        Page(false);
        MeasureToolbar("recent",Search,UpdateActions);
        Projects_Click(this,new RoutedEventArgs());
        MeasureToolbar("projects",ProjectSearch,ProjectToolbarActions);
        ProjectSearch.Text = "desk";
        if (Search.Text != "desk" || rankingSearch.Text != "desk") throw new IOException("项目关键词同步失败");
        Page(true);
        MeasureToolbar("local",Search,UpdateActions);
        if (Search.Text != "desk" || transport.SearchRequests != beforeSwitch) throw new IOException("本机筛选意外联网");
        Rankings_Click(this,new RoutedEventArgs());
        if (rankingLoad != null) await rankingLoad;
        if (rankingQuery != "desk" || rankingData?.Kind != RankingKind.Search) throw new IOException("切换模块未应用关键词");
        rankingSearch.Text = "sync-a";
        rankingSearch.Text = "sync-b";
        for (int attempt=0;attempt<40 && rankingQuery!="sync-b";attempt++) await Task.Delay(50);
        if (rankingLoad != null) await rankingLoad;
        if (rankingQuery != "sync-b" || transport.SearchRequests != beforeSwitch+1) throw new IOException("连续输入没有合并搜索");
        UpdateLayout();
        MeasureToolbar("search",rankingSearch,RankingActions);
        if (rankingReturn.Visibility != Visibility.Visible || rankingPeriodChoice.Visibility != Visibility.Collapsed)
            throw new IOException("搜索状态的榜单操作异常。");
        Search.Clear();
        if (ProjectSearch.Text != "" || rankingSearch.Text != "") throw new IOException("清空搜索未同步");
        Page(false);var left=!rankingsPage&&RankingsHost.Visibility==Visibility.Collapsed;Projects_Click(this,new RoutedEventArgs());var projects=!rankingsPage&&projectsPage;rankingsPage=true;projectsPage=false;UpdatesToolbar.Visibility=UpdatesContent.Visibility=ProjectsHost.Visibility=Visibility.Collapsed;RankingsHost.Visibility=Visibility.Visible;rankingKind=RankingKind.Trending;rankingPeriod=0;rankingQuery="";rankingSearch.Clear();rankingData=new(RankingKind.Trending,0,1,DateTimeOffset.UtcNow,examples.ToList(),3,false);SetPageAccent(3);RenderRankings();if(!localSaved||!starSaved||!precedence||!searchWorks||!left||!projects)throw new IOException("Rankings interaction regression");
        UpdateLayout();
        foreach (var kind in new[]{RankingKind.Popular, RankingKind.New, RankingKind.Trending})
        {
            rankingKind=kind;
            RenderRankings();
            MeasureToolbar(kind.ToString(),rankingSearch,RankingActions);
        }
        File.WriteAllText(Path.ChangeExtension(path,".toolbar.json"),JsonSerializer.Serialize(positions));
        int avatarCount=0, iconCount=0;
        var aligned=true;
        foreach (ContentPresenter presenter in rankingCards.Children)
        {
            var template = ReleaseList.ItemTemplate;
            if (template.FindName("CardAvatar",presenter) is OwnerAvatar) avatarCount++;
            var address = (DockPanel)template.FindName("CardAddress",presenter);
            var text = address.Children.OfType<TextBlock>().Single();
            var center = text.TranslatePoint(new Point(0,text.ActualHeight/2),address).Y;
            foreach (var button in address.Children.OfType<StackPanel>().Single().Children.OfType<Button>())
            {
                if (button.Content is System.Windows.Shapes.Path) iconCount++;
                aligned &= Math.Abs(button.TranslatePoint(new Point(0,button.ActualHeight/2),address).Y-center)<=1;
            }
            var primary = (Button)template.FindName("CardDownload",presenter);
            var secondary = (Button)template.FindName("CardSecondary",presenter);
            if (Math.Abs(primary.ActualWidth - 142) > 1 || !secondary.Content.ToString()!.Contains("Star") ||
                presenter.Content is not Card { Ranking: {} ranking } card || card.Summary != ranking.Repository.Description)
                throw new IOException($"排行榜卡片模板异常 {primary.ActualWidth} / {secondary.Content} / {((Card)presenter.Content).Summary}");
        }
        if(avatarCount!=3||iconCount!=6||!aligned)throw new IOException("Ranking avatar or address icon alignment regression");
        File.WriteAllText(Path.ChangeExtension(path,".rankings.json"),JsonSerializer.Serialize(new{SharedCardTemplate=true,SharedSearch=true,DebouncedSearch=true,AvatarCount=avatarCount,VectorIconCount=iconCount,AddressIconsAligned=aligned,LocalFollowSaved=localSaved,StarSaved=starSaved,GitHubFollowPrecedence=precedence,SearchVerified=searchWorks,NavigationVerified=left&&projects,TopLevelVisible=RankingsButton.IsVisible,OnlyIntroductions=rankingCards.Children.Count==3,SearchAvailable=rankingSearch.IsVisible,FollowAndStar=true,QueryCache=queryCache,QueryIsolation=queryIsolated,ForceRefresh=forced}));
        _=Dispatcher.BeginInvoke(()=>{UpdateLayout();if(Environment.GetCommandLineArgs().Contains("--layout-check"))VerifyMainLayout(path);SaveRankingScreenshot(path);exit=true;tray.Dispose();api.Dispose();store.Dispose();Application.Current.Shutdown();},System.Windows.Threading.DispatcherPriority.ApplicationIdle);
    }
}
