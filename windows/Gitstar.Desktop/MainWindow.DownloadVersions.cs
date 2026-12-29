using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace Gitstar.Desktop;

public partial class MainWindow
{
    private sealed record DownloadFileRow(Asset Asset, string Size)
    {
        public string Name => Asset.Name;
        public override string ToString() => $"{Name}  ·  {Size}";
    }
    private static string PackageSize(long bytes) => bytes >= 1L << 30 ? $"{bytes / 1073741824d:F2} GB" : CacheBytes(bytes);
    private static string SizeText(Asset asset) => (asset.SizeIsApproximate ? "约 " : "") + PackageSize(asset.Size);

    private sealed record PackageSelection(Release Release,List<Asset> Assets,string Root,bool Historical)
    {
        public string? SourcePath { get; init; }
        public Asset Asset=>Assets[0];
        public long? InstallAssetId { get; init; }
        public bool UserSelected {get;init;}
        public bool Managed { get; init; }
        public bool Backup { get; init; }
    }
    private void RememberPackageSelection(Release release,DownloadPurpose purpose,IEnumerable<Asset> downloaded,bool userSelected=false)
    {
        DownloadSelectionRules.Remember(settings,release,purpose,downloaded,userSelected);Save();
    }
    private Task<PackageSelection?> ChoosePackage(Card card,string? previewPath=null)=>ChoosePackage(card,(page,ct)=>api.DownloadVersions(card.Repository,page,ct),ct=>api.LatestDownloadVersion(card.Repository,ct),(id,ct)=>api.DownloadVersionById(card.Repository,id,ct),previewPath);
    private async Task<PackageSelection?> ChoosePackage(Card card,Func<int,CancellationToken,Task<GitHubClient.DownloadVersionPage>> readPage,Func<CancellationToken,Task<Release?>> readLatest,Func<long,CancellationToken,Task<Release?>> readVersion,string? previewPath,Action<Form,ComboBox,ListBox,Button,Button>? inspect=null)
    {
        var install=card.Update!=null;var purpose=DownloadSelectionRules.Purpose(install,card.Update?.App.Portable==true);
        var preference=DownloadSelectionRules.Find(settings,card.Repository,purpose,packages);
        var f=new Form(this,card.Action,736,install?560:668);
        var repository = ProjectText(card.Repository + (install ? "  ·  " + card.Release.Tag : ""), 13, true);
        repository.MaxWidth=320;
        repository.TextTrimming=TextTrimming.CharacterEllipsis;
        repository.TextWrapping=TextWrapping.NoWrap;
        repository.ToolTip=repository.Text;
        f.HeaderActions.Children.Add(repository);
        var selectionLabel=new TextBlock{Text="当前选择",VerticalAlignment=VerticalAlignment.Center,Margin=new Thickness(0,0,10,0),FontWeight=FontWeights.SemiBold};
        var selectionText=new TextBlock{Name="CurrentPackageSelection",Text="尚未选择文件",VerticalAlignment=VerticalAlignment.Center,TextTrimming=TextTrimming.CharacterEllipsis};NameScope.SetNameScope(f,new NameScope());f.RegisterName(selectionText.Name,selectionText);
        var selectionRow=new Grid();selectionRow.ColumnDefinitions.Add(new(){Width=GridLength.Auto});selectionRow.ColumnDefinitions.Add(new());selectionRow.Children.Add(selectionLabel);Grid.SetColumn(selectionText,1);selectionRow.Children.Add(selectionText);
        var volume = ProjectText("",12,true);
        volume.Margin = new Thickness(12,0,0,0);
        volume.VerticalAlignment = VerticalAlignment.Center;
        var detailsButton = new Button { Content="明细", Margin=new Thickness(6,0,0,0), MinHeight=26, Padding=new Thickness(6,3,6,3),
            ToolTip="查看所有选中的文件", Style=(Style)f.FindResource("TertiaryButton") };
        selectionRow.ColumnDefinitions.Add(new(){Width=GridLength.Auto});
        selectionRow.ColumnDefinitions.Add(new(){Width=GridLength.Auto});
        Grid.SetColumn(volume,2);
        Grid.SetColumn(detailsButton,3);
        selectionRow.Children.Add(volume);
        selectionRow.Children.Add(detailsButton);
        var selectionBox=new Border{Child=selectionRow,Padding=new Thickness(12,10,12,10),Margin=new Thickness(18,10,18,0),BorderThickness=new Thickness(1),CornerRadius=new CornerRadius(8)};selectionBox.SetResourceReference(Border.BackgroundProperty,"Surface");selectionBox.SetResourceReference(Border.BorderBrushProperty,"Edge");
        f.FixedSummary(selectionBox);
        detailsButton.Click+=(_,_)=>{var details=new Form(f,"当前选择的下载文件",700,480);details.Label(selectionText.ToolTip as string??selectionText.Text);details.Action("关闭",()=>{details.Close();return Task.CompletedTask;});details.ShowDialog();};
        using var lifetime=new CancellationTokenSource();var closed=false;f.Closed+=(_,_)=>{closed=true;ApplicationExit.Cancel(lifetime);};
        var channel=card.Release.Id == -1 ? 1 : ChannelFilter.SelectedIndex;var known=card.Release.Id == -1 ? new List<Release>() : new List<Release>{card.Release};var current=card.Release;Release? latest=null;
        var version=f.Select("选择版本",[]);
        if(install)((FrameworkElement)f.Fields.Children[f.Fields.Children.Count-2]).Visibility=Visibility.Collapsed;
        f.Fields.Children.Remove(version);var versionRow=new Grid{Margin=new Thickness(0,6,0,6),Visibility=install?Visibility.Collapsed:Visibility.Visible};versionRow.ColumnDefinitions.Add(new());versionRow.ColumnDefinitions.Add(new(){Width=GridLength.Auto});version.Margin=new Thickness(0);versionRow.Children.Add(version);
        var more=new Button{Content="加载更多版本",Margin=new Thickness(12,0,0,0),MinHeight=40};Grid.SetColumn(more,1);versionRow.Children.Add(more);f.Fields.Children.Add(versionRow);
        var note=new TextBlock{Text=install?"": "正在读取最新版本…",TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,0,0,10),FontSize=12,Visibility=install?Visibility.Collapsed:Visibility.Visible};note.SetResourceReference(TextBlock.ForegroundProperty,"Muted");f.Fields.Children.Add(note);
        var filesHeader = new DockPanel { Margin=new Thickness(0,0,0,6) };
        var filesHeading = new TextBlock { FontWeight=FontWeights.SemiBold, VerticalAlignment=VerticalAlignment.Center };
        CheckBox? selectAll = null;
        var choices = new ListBox {
            SelectionMode=install ? SelectionMode.Single : SelectionMode.Multiple, MaxHeight=install ? 218 : 186,
            BorderThickness=new Thickness(0), Padding=new Thickness(0), ItemContainerStyle=(Style)f.FindResource("DownloadFileItem")
        };
        ScrollViewer.SetHorizontalScrollBarVisibility(choices, ScrollBarVisibility.Disabled);
        choices.SetResourceReference(Control.BackgroundProperty,"Surface");
        if (!install)
        {
            selectAll = new CheckBox { Content="全选", ToolTip="选择当前版本的所有附件" };
            selectAll.Click += (_,_) => {
                if (choices.SelectedItems.Count==choices.Items.Count) choices.UnselectAll();
                else choices.SelectAll();
            };
            DockPanel.SetDock(selectAll,Dock.Right);
            filesHeader.Children.Add(selectAll);
        }
        filesHeader.Children.Add(filesHeading);
        f.Fields.Children.Add(filesHeader);
        var listFrame = new Border { Child=choices, CornerRadius=new CornerRadius(8), BorderThickness=new Thickness(1),
            Padding=new Thickness(3), Margin=new Thickness(0,0,0,12) };
        listFrame.SetResourceReference(Border.BorderBrushProperty,"Edge");
        f.Fields.Children.Add(listFrame);
        var folder=f.Text("保存目录",settings.DownloadFolder);
        folder.Margin = new Thickness(0,6,0,0);
        f.FieldAction(folder, f.Action("浏览…", () => {
            var dialog = new OpenFolderDialog { Title="选择安装包保存目录" };
            if (Directory.Exists(folder.Text)) dialog.InitialDirectory=folder.Text;
            if (dialog.ShowDialog(f)==true) folder.Text=dialog.FolderName;
            return Task.CompletedTask;
        }));
        var options = new WrapPanel { Margin = new Thickness(0,8,0,0) };
        List<Release> ordered=[];List<Asset> assets=[];var filling=false;var fillingAssets=false;var loading=false;var nextPage=1;var hasMore=true;var initialAssets=new Dictionary<long,HashSet<long>>();var chosenAssets=new Dictionary<long,HashSet<long>>();Button download=null!;
        CheckBox? installAfter=null;ComboBox? installFile=null;var installChoices=new List<Asset>();
        if(!install){installAfter=f.Check("下载后安装并关联到本机");installAfter.Name="InstallAfterDownload";f.RegisterName(installAfter.Name,installAfter);installAfter.ToolTip="可选择一个 Windows EXE/MSI。安装后核对实际路径与版本；无法唯一识别时保留待确认入口。";installFile=f.Select("用于安装的文件（其他所选文件只保存）",[]);installFile.Name="InstallAfterDownloadFile";f.RegisterName(installFile.Name,installFile);var installLabel=(FrameworkElement)f.Fields.Children[f.Fields.Children.Count-2];f.Fields.Children.Remove(installAfter);f.Fields.Children.Remove(installLabel);f.Fields.Children.Remove(installFile);selectionBox.Child=null;var summary=new StackPanel();summary.Children.Add(selectionRow);installAfter.Margin=new Thickness(0,0,20,0);ToolTipService.SetShowOnDisabled(installAfter,true);options.Children.Add(installAfter);summary.Children.Add(options);summary.Children.Add(installLabel);installFile.Margin=new Thickness(0,5,0,0);summary.Children.Add(installFile);selectionBox.Child=summary;installFile.Visibility=installLabel.Visibility=Visibility.Collapsed;installAfter.Checked+=(_,_)=>RefreshInstallChoice();installAfter.Unchecked+=(_,_)=>RefreshInstallChoice();}
        CheckBox? manage = null, backup = null;
        var closeNotice = ProjectText("请先保存工作。更新会关闭目标程序，6 秒后仍未退出的进程将被结束。", 12, true);
        closeNotice.TextWrapping = TextWrapping.Wrap;
        closeNotice.Margin = new Thickness(0, 6, 0, 0);
        closeNotice.Visibility = Visibility.Collapsed;
        if (installAfter != null && settings.ManageLocalUpdates && selectionBox.Child is StackPanel recent)
        {
            recent.Children.Add(closeNotice);
            installAfter.Checked += (_, _) => closeNotice.Visibility = Visibility.Visible;
            installAfter.Unchecked += (_, _) => closeNotice.Visibility = Visibility.Collapsed;
        }
        if (install)
        {
            var portable = card.Update!.App.Portable;
            manage = f.Check(portable ? "下载后自动替换便携软件" : "下载后后台静默安装", settings.ManageLocalUpdates);
            if (portable) backup = f.Check("备份旧程序（默认不备份）");
            foreach (var control in new[] { manage, backup }.OfType<CheckBox>())
            {
                f.Fields.Children.Remove(control);
                control.Margin = new Thickness(0, 0, 16, 0);
                options.Children.Add(control);
            }
            selectionBox.Child = null;
            var summary = new StackPanel();
            summary.Children.Add(selectionRow);
            summary.Children.Add(options);
            summary.Children.Add(closeNotice);
            selectionBox.Child = summary;
            manage.Checked += (_, _) => UpdateMode();
            manage.Unchecked += (_, _) => UpdateMode();
            manage.ToolTip="仅重开更新前正在运行的程序。关闭自动处理后可从「下载待处理」继续。";
            ToolTipService.SetShowOnDisabled(manage,true);
        }
        void UpdateMode()
        {
            if (manage == null || download == null) return;
            manage.IsEnabled = choices.SelectedIndex >= 0 && choices.SelectedIndex < assets.Count
                && ManagedUpdateRules.Supported(assets[choices.SelectedIndex], card.Update!.App.Portable, System.Runtime.InteropServices.RuntimeInformation.OSArchitecture);
            var enabled = manage.IsEnabled && manage.IsChecked == true;
            closeNotice.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
            if (backup != null) backup.IsEnabled = enabled;
            download.Content = enabled ? (backup == null ? "下载并安装" : "下载并替换") : "开始下载";
        }
        var includeSource = new CheckBox { Content="同时下载源码 ZIP", IsChecked=settings.DownloadSourceByDefault };
        options.Children.Add(includeSource);
        var sourcePath = ProjectText("",12,true);
        sourcePath.Margin=new Thickness(0,6,0,0);
        sourcePath.TextWrapping=TextWrapping.NoWrap;
        sourcePath.TextTrimming=TextTrimming.CharacterEllipsis;
        ((StackPanel)selectionBox.Child).Children.Add(sourcePath);
        Button? source = null;
        includeSource.Checked+=(_,_)=>UpdateSource();
        includeSource.Unchecked+=(_,_)=>UpdateSource();
        f.Action("取消",()=>{f.Close();return Task.CompletedTask;}).IsCancel=true;
        void UpdateSource()
        {
            if (source == null) return;
            source.IsEnabled = false;
            options.Visibility = assets.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            sourcePath.Visibility = Visibility.Collapsed;
            if (loading || version.SelectedIndex < 0) return;
            try
            {
                var path = SourceArchive.Target(folder.Text, current, !settings.KeepLatestSource || !install && current.Id != latest?.Id);
                sourcePath.Text = "源码将保存到 " + path;
                sourcePath.ToolTip = includeSource.ToolTip = path;
                if (includeSource.IsChecked == true && assets.Count > 0) sourcePath.Visibility=Visibility.Visible;
                source.ToolTip = $"单独下载 {current.Tag} 的源码 ZIP\n{path}";
                source.IsEnabled = true;
            }
            catch (Exception ex) { source.ToolTip = ex.Message; }
        }
        {

            f.RegisterName("IncludeSource", includeSource);
            source = f.Action("仅下载源码", () => {
                if (loading || version.SelectedIndex < 0) return Task.CompletedTask;
                var history = !install && current.Id != latest?.Id;
                var path = SourceArchive.Target(folder.Text, current, !settings.KeepLatestSource || history);
                f.Tag = new PackageSelection(current, [], Path.GetFullPath(folder.Text), history) { SourcePath = path };
                f.Close();
                return Task.CompletedTask;
            });
            f.RegisterName("DownloadSource", source);
            folder.TextChanged += (_, _) => UpdateSource();
        }
        void RefreshInstallChoice(){if(installAfter==null||installFile==null)return;var previous=(installFile.SelectedItem as string);installChoices=choices.SelectedItems.Cast<DownloadFileRow>().Select(item=>item.Asset).Where(NewInstallationRules.Installable).OrderByDescending(asset=>asset.Name.EndsWith(".msi",StringComparison.OrdinalIgnoreCase)||asset.Name.Contains("setup",StringComparison.OrdinalIgnoreCase)||asset.Name.Contains("installer",StringComparison.OrdinalIgnoreCase)).ToList();installFile.ItemsSource=installChoices.Select(asset=>asset.Name).ToArray();installFile.SelectedIndex=Math.Max(0,installChoices.FindIndex(asset=>asset.Name==previous));installAfter.IsEnabled=installChoices.Count>0;if(installChoices.Count==0)installAfter.IsChecked=false;var enabled=installAfter.IsChecked==true;var visible=enabled&&installChoices.Count>1;installFile.Visibility=visible?Visibility.Visible:Visibility.Collapsed;if(installFile.Parent is Panel panel){var labelIndex=panel.Children.IndexOf(installFile)-1;if(labelIndex>=0)((FrameworkElement)panel.Children[labelIndex]).Visibility=visible?Visibility.Visible:Visibility.Collapsed;}if(download!=null)download.Content=install?"开始下载":enabled?$"下载并安装（{choices.SelectedItems.Count} 个文件）":$"下载所选文件（{choices.SelectedItems.Count}）";}
        void Assets()
        {
            fillingAssets=true;assets=!install&&ordered.Count==0?[]:current.Assets.Where(asset=>asset.Size>0).ToList();choices.ItemsSource=assets.Select(asset=>new DownloadFileRow(asset,SizeText(asset))).ToArray();
            filesHeading.Text=install ? "选择安装包" : $"下载文件（{assets.Count}）";
            listFrame.Visibility=filesHeader.Visibility=assets.Count==0 ? Visibility.Collapsed : Visibility.Visible;
            selectionBox.Visibility=download.Visibility=assets.Count==0 ? Visibility.Collapsed : Visibility.Visible;
            if (!chosenAssets.TryGetValue(current.Id, out var selection))
            {
                var host = System.Runtime.InteropServices.RuntimeInformation.OSArchitecture;
                var pattern = card.Update?.Binding.AssetPattern ?? "";
                if (card.Update is { } target && (settings.ManageLocalUpdates || target.App.Portable && preference?.UserSelected == true)
                    && ManagedUpdateRules.Recommend(target with {Release=current}, preference, host) is { } managed)
                {
                    selection = [managed.Id];
                }
                else if (card.Update is { App.Portable: false } update)
                {
                    var installer = DownloadSelectionRules.SelectInstaller(current, update.Binding, preference, host);
                    selection = installer == null ? [] : [installer.Id];
                }
                else
                {
                    var recommended = InstallerVersionRules.Recommended(current, assets, pattern, card.Update?.Binding.TagPrefix ?? "");
                    var preferred = PackagePreference.Select(recommended, host, pattern, card.Update?.App.Portable == true);
                    var previous = DownloadSelectionRules.Match(current with { Assets = recommended }, preference, host, pattern);
                    if (preferred != null && (previous.Count == 0 || previous.All(asset => !Rules.IsWindowsInstallCandidate(asset))
                        && preference?.FileNames.Any(name => Rules.IsWindowsInstallCandidate(new(0, name, 1, "", ""))) == true)) previous.Add(preferred);
                    selection = previous.Select(asset => asset.Id).ToHashSet();
                }
            }
            initialAssets.TryAdd(current.Id,selection.ToHashSet());
            choices.SelectedIndex = assets.FindIndex(asset => selection.Contains(asset.Id));
            if (!install)
                foreach (var i in Enumerable.Range(0, assets.Count).Where(i => selection.Contains(assets[i].Id)))
                    if (!choices.SelectedItems.Contains(choices.Items[i])) choices.SelectedItems.Add(choices.Items[i]);
            fillingAssets=false;choices.IsEnabled=assets.Count>0;download.IsEnabled=!loading&&choices.SelectedIndex>=0;
            if (choices.SelectedItem != null) choices.ScrollIntoView(choices.SelectedItem);
            if(!loading)note.Text=current.Id == -1 ? "此项目暂无发行版，可下载默认分支源码。" : assets.Count==0?"此版本没有安装包，可单独下载源码。":$"发布于 {current.Published.ToLocalTime():yyyy-MM-dd HH:mm}";
            if(!loading&&assets.Count>0&&choices.SelectedIndex<0)note.Text="未识别出适合当前电脑的安装包，可展开列表手动选择其他文件保存。";
            SelectionState();
        }
        void SelectionState()
        {
            var selected=choices.SelectedItems.Cast<DownloadFileRow>().Select(row=>row.Asset).ToArray();
            selectionLabel.Text=selected.Length>1 ? $"已选 {selected.Length} 项" : "当前选择";
            selectionText.Text=selected.Length==0 ? "尚未选择文件" : string.Join("、",selected.Select(asset=>asset.Name));
            selectionText.ToolTip=selected.Length==0 ? "" : string.Join("\n",selected.Select(asset=>$"{asset.Name} · {SizeText(asset)}"));
            detailsButton.Visibility=selected.Length>1 ? Visibility.Visible : Visibility.Collapsed;
            volume.Text=selected.Length==0 ? "" : (selected.Any(asset=>asset.SizeIsApproximate) ? "约 " : "") + PackageSize(selected.Sum(asset=>asset.Size));
            volume.ToolTip="所选附件大小，不含源码";
            download.IsEnabled=!loading&&selected.Length>0;
            if (selectAll!=null) selectAll.IsChecked=selected.Length==0 ? false : selected.Length==choices.Items.Count ? true : null;
            RefreshInstallChoice();
            UpdateMode();
        }
        choices.SelectionChanged+=(_,_)=>{
            if(fillingAssets)return;
            chosenAssets[current.Id]=choices.SelectedItems.Cast<DownloadFileRow>().Select(row=>row.Asset.Id).ToHashSet();
            SelectionState();
        };
        void Versions(long selected)
        {
            filling=true;ordered=DownloadVersionRules.Order(known,channel);version.ItemsSource=ordered.Select(release=>release.Id == -1 ? "默认分支 · 仅源码" : $"{release.Tag}  ·  {release.Channel}"+(release.Id==latest?.Id?"  ·  最新":"")).ToArray();version.SelectedIndex=ordered.FindIndex(release=>release.Id==selected);if(version.SelectedIndex<0&&ordered.Count>0)version.SelectedIndex=0;filling=false;
            if(version.SelectedIndex>=0)current=ordered[version.SelectedIndex];Assets();UpdateSource();
        }
        version.SelectionChanged+=(_,_)=>{if(filling||version.SelectedIndex<0)return;current=ordered[version.SelectedIndex];Assets();UpdateSource();};
        async Task Load(bool first)
        {
            if(loading||closed)return;loading=true;UpdateSource();version.IsEnabled=more.IsEnabled=download.IsEnabled=false;note.Text=first?"正在读取最新版本…":"正在加载更多版本…";
            try{
                var pageTask=readPage(nextPage,lifetime.Token);var latestTask=first?readLatest(lifetime.Token):Task.FromResult<Release?>(null);await Task.WhenAll(pageTask,latestTask);if(closed)return;
                var page=await pageTask;var remoteLatest=await latestTask;
                if(first){known.Clear();if(remoteLatest!=null)known.Add(remoteLatest);}
                foreach(var release in page.Versions){if(known.All(item=>item.Id!=release.Id))known.Add(release);}
                // Keep a higher cached testing candidate outside page one only after fresh verification.
                if(first&&card.Release.Id != -1&&known.All(item=>item.Id!=card.Release.Id)&&DownloadVersionRules.Default(known.Append(card.Release with{IsLatest=false}),channel)?.Id==card.Release.Id){var verified=await readVersion(card.Release.Id,lifetime.Token);if(closed)return;if(verified!=null)known.Add(verified);}
                if (first && known.Count == 0 && card.Release.Id == -1 && page.Count < 30) known.Add(card.Release);
                nextPage++;hasMore=page.Count==30;latest=DownloadVersionRules.Default(known,channel);var selected=first?latest?.Id??known.FirstOrDefault()?.Id??0:current.Id;
                loading=false;Versions(selected);note.Text=ordered.Count==0?"没有可下载的已发布版本。":note.Text;
                more.Content="加载更多版本";if(inspect!=null)_=f.Dispatcher.BeginInvoke(()=>inspect(f,version,choices,more,download));
            }catch(OperationCanceledException)when(lifetime.IsCancellationRequested){}
            catch(Exception ex){if(closed)return;loading=false;Versions(current.Id);note.Text="版本读取未完成，可重试："+ex.Message;more.Content="重试读取版本";hasMore=true;}
            finally{loading=false;if(!closed){UpdateSource();version.IsEnabled=ordered.Count>0;more.IsEnabled=hasMore;download.IsEnabled=choices.SelectedIndex>=0&&ordered.Count>0;}}
        }
        more.Click+=async(_,_)=>await Load(nextPage==1);
        download=f.Action("开始下载",()=>{
            if(loading||choices.SelectedIndex<0||choices.SelectedIndex>=assets.Count)return Task.CompletedTask;
            var selected=choices.SelectedItems.Cast<DownloadFileRow>().Select(item=>item.Asset).ToList();var asset=selected[0];var root=Path.GetFullPath(folder.Text);
            if(selected.GroupBy(item=>PackageRules.OriginalFileName(item.Name),StringComparer.OrdinalIgnoreCase).Any(group=>group.Count()>1))throw new IOException("所选附件包含同名文件，请分开下载到不同目录。");
            if(install&&!Rules.IsWindowsInstallCandidate(asset)&&!(card.Update!.App.Portable&&PackagePreference.Select([asset],System.Runtime.InteropServices.RuntimeInformation.OSArchitecture,portable:true)!=null)){DialogMessage.Show(f,"此安装包与当前电脑不兼容，请选择 Windows 安装包。","Gitstar");return Task.CompletedTask;}
            if(selected.Any(item=>string.IsNullOrEmpty(item.Digest))&&DialogMessage.Show(f,"部分文件未提供 SHA-256 摘要，这些文件只能核对大小。仍要下载所选文件吗？","Gitstar",MessageBoxButton.YesNo,MessageBoxImage.Warning)!=MessageBoxResult.Yes)return Task.CompletedTask;
            long? installId=null;if(installAfter?.IsChecked==true){if(installFile!.SelectedIndex<0||installFile.SelectedIndex>=installChoices.Count)throw new IOException("请选择用于安装的 Windows EXE/MSI 文件。");installId=installChoices[installFile.SelectedIndex].Id;}
            settings.DownloadFolder=root;Save();f.Tag=new PackageSelection(current,selected,root,!install&&current.Id!=latest?.Id)
            {
                SourcePath = includeSource.IsChecked == true ? SourceArchive.Target(root,current,!settings.KeepLatestSource || !install && current.Id != latest?.Id) : null,
                UserSelected = !initialAssets[current.Id].SetEquals(selected.Select(a=>a.Id)),
                InstallAssetId = installId,
                Managed = manage is { IsEnabled: true, IsChecked: true } || installId != null && settings.ManageLocalUpdates,
                Backup = backup is { IsEnabled: true, IsChecked: true }
            };f.Close();return Task.CompletedTask;
        },true);
        latest=install?current:null;Versions(current.Id);if(!install){download.IsEnabled=false;f.Loaded+=async(_,_)=>await Load(true);}
        else if(inspect!=null)f.Loaded+=(_,_)=>_=f.Dispatcher.BeginInvoke(()=>inspect(f,version,choices,more,download));
        if(previewPath!=null)f.RenderPreview(previewPath);
        f.ShowDialog();await Task.CompletedTask;return f.Tag as PackageSelection;
    }
}
