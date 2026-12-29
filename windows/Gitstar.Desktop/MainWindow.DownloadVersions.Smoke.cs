using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Gitstar.Desktop;

public partial class MainWindow
{
    private sealed class SourceRedirectFixture : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri?.Host == "api.github.com" && request.Headers.Authorization?.Parameter == "fixture"
                && request.RequestUri.AbsolutePath.EndsWith("/zipball/refs/tags/team/v1"))
                return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.Found)
                    { Headers = { Location = new Uri("https://codeload.github.com/example/editor/zip/team/v1") } });
            if (request.RequestUri?.Host != "codeload.github.com" || request.Headers.Authorization != null)
                throw new IOException("源码重定向异常");
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK));
        }
    }

    private async Task DownloadVersionsSmoke(string path)
    {
        var bytes=Encoding.UTF8.GetBytes("historical-installer-fixture");var digest="sha256:"+Convert.ToHexString(SHA256.HashData(bytes));var now=DateTimeOffset.UtcNow;settings.DownloadFolder=Path.Combine(store.Root,"version-downloads");settings.KeepLatestPackages=true;ChannelFilter.SelectedIndex=0;
        Release Version(long id,string tag,int days,bool isLatest=false)=>new(id,"example/editor",tag,tag,"",false,now.AddDays(days),"",[new(id,$"Editor-{tag}-x64.exe",bytes.Length,"https://api.github.com/repos/example/editor/releases/assets/"+id,digest)]){IsLatest=isLatest};
        var current=Version(2,"v3.0.0",-5,true);var native=current.Assets[0];var arm=native with{Id=20,Name="Editor-v3.0.0-arm64.exe"};current=current with{Assets=[native with{Id=21,Name="Editor-arm64.delta"},arm,native,native with{Id=22,Name="Editor-v3.0.0-x64.msi"}]};var previous=Version(1,"v2.0.0",-15);previous=previous with{Assets=[..previous.Assets,previous.Assets[0] with{Id=45,Name="languages.json"}]};var older=Version(3,"v1.0.0",-30);var card=new Card{Release=previous};var phase=0;var pages=new List<int>();var defaults=false;var linked=false;var kept=false;var manual=false;var requests=0;var independentSummary=false;var multipleSummary=false;
        var selection=await ChoosePackage(card,(page,ct)=>{pages.Add(page);return Task.FromResult(new GitHubClient.DownloadVersionPage(page==1?30:1,page==1?[current,previous]:[older]));},ct=>Task.FromResult<Release?>(current),(id,ct)=>Task.FromResult<Release?>(null),null,(form,versions,assets,more,download)=>{
            if(phase++==0){
                independentSummary=(form.FindName("CurrentPackageSelection") as System.Windows.Controls.TextBlock)?.Text.Contains(native.Name)==true;
                defaults=versions.SelectedItem?.ToString()?.StartsWith(current.Tag)==true&&assets.SelectedItem?.ToString()?.Contains(native.Name)==true;
                form.UpdateLayout();var root=(FrameworkElement)form.Content;var bitmap=new RenderTargetBitmap((int)root.ActualWidth,(int)root.ActualHeight,96,96,PixelFormats.Pbgra32);bitmap.Render(root);var encoder=new PngBitmapEncoder();encoder.Frames.Add(BitmapFrame.Create(bitmap));using(var stream=File.Create(path))encoder.Save(stream);
                assets.UnselectAll();assets.SelectedIndex=Enumerable.Range(0,assets.Items.Count).First(index=>assets.Items[index].ToString()!.Contains(arm.Name));manual=assets.SelectedItem!.ToString()!.Contains(arm.Name);more.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            }else{
                kept=versions.SelectedItem!.ToString()!.StartsWith(current.Tag)&&assets.SelectedItem!.ToString()!.Contains(arm.Name)&&versions.Items.Count==3&&!more.IsEnabled;
                versions.SelectedIndex=Enumerable.Range(0,versions.Items.Count).First(index=>versions.Items[index].ToString()!.StartsWith(previous.Tag));linked=assets.SelectedItem!.ToString()!.Contains(previous.Assets[0].Name);
                assets.SelectAll();if(assets.SelectedItems.Count!=2)throw new IOException("Multiple assets were not selected");var summary=(form.FindName("CurrentPackageSelection") as System.Windows.Controls.TextBlock)?.Text??"";multipleSummary=previous.Assets.All(asset=>summary.Contains(asset.Name));requests++;_=((Func<Task>)download.Tag)();
            }
        });
        if(selection==null)throw new IOException("Version picker returned no selected package");
        api.Dispose();api=new(settings,new BulkSmokeTransport(bytes));var target=PackageTarget(selection.Release,selection.Asset,selection.Root);
        foreach(var extra in selection.Assets.Skip(1)){var extraPath=await WindowsServices.Download(api,selection.Release,extra,selection.Root,(_,_)=>{},CancellationToken.None);await RecordPackage(selection.Release,extra,extraPath,selection.Root,CancellationToken.None,retainForBatch:selection.Historical);}
        var saved=await WindowsServices.Download(api,selection.Release,selection.Asset,selection.Root,(_,_)=>{},CancellationToken.None,()=>{},_=>Task.FromResult(false),targetPath:target);
        await RecordPackage(selection.Release,selection.Asset,saved,selection.Root,CancellationToken.None,retainForBatch:selection.Historical);
        var recorded=packages.Single(package=>package.Path==saved);var rightVersion=selection.Release.Id==previous.Id&&recorded.Tag==previous.Tag&&recorded.ReleaseId==previous.Id&&File.ReadAllBytes(saved).SequenceEqual(bytes);
        var newer=new DownloadedPackage(current.Repository,current.Id,current.Tag,false,current.Published,current.Assets[0].Name,"fixture","fixture",bytes.Length,digest,"windows/x64");
        var protectedHistory=recorded.RetainForBatch&&!PackageRules.Outdated([recorded,newer]).Contains(recorded);var flat=!Directory.EnumerateDirectories(selection.Root).Any();var originalName=Path.GetFileName(saved)==selection.Asset.Name;
        var multi=selection.Assets.Count==2&&packages.Count==2&&File.ReadAllBytes(Path.Combine(selection.Root,"languages.json")).SequenceEqual(bytes);
        var empty = current with { Repository = "HuoXiaolin/PureRDP", Assets = [] };
        using (var client = new GitHubClient(settings,new SourceRedirectFixture()) { Token = "fixture" })
        using (var response = await client.OpenSource(empty with {Tag="team/v1"},CancellationToken.None))
            response.EnsureSuccessStatusCode();
        var ranked = RankingDownloadCard("example/no-releases");
        var head = await ChoosePackage(ranked, (_,_)=>Task.FromResult(new GitHubClient.DownloadVersionPage(0,[])),
            _=>Task.FromResult<Release?>(null), (_,_)=>throw new IOException("Unexpected release request"), null,
            (form,_,_,_,download) => {
                if (!download.IsEnabled && form.FindName("DownloadSource") is System.Windows.Controls.Button { IsEnabled:true } source)
                    source.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                else form.Close();
            });
        if (head?.SourcePath == null || !head.SourcePath.EndsWith("example_no-releases@HEAD.zip"))
            throw new IOException("排行榜默认分支下载异常");
        var sourceChoice = await ChoosePackage(new Card { Release = empty },
            (_,_) => Task.FromResult(new GitHubClient.DownloadVersionPage(1,[empty])),
            _ => Task.FromResult<Release?>(empty), (_,_) => Task.FromResult<Release?>(null), null,
            (form,_,_,_,download) => {
                if (form.FindName("DownloadSource") is System.Windows.Controls.Button { IsEnabled: true } source && !download.IsEnabled)
                    source.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                else form.Close();
            });
        if (selection.SourcePath != null || new Settings().DownloadSourceByDefault) throw new IOException("默认应仅下载附件");
        settings.DownloadSourceByDefault = true;
        var withSource = await ChoosePackage(card, (_,_)=>Task.FromResult(new GitHubClient.DownloadVersionPage(2,[current, previous])),
            _=>Task.FromResult<Release?>(current), (_,_)=>Task.FromResult<Release?>(null), null,
            (form,versions,_,_,download) => {
                versions.SelectedIndex = 1;
                if (form.FindName("IncludeSource") is System.Windows.Controls.CheckBox { IsChecked: true })
                    download.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                else form.Close();
            });
        if (withSource == null || withSource.SourcePath != SourceArchive.Target(withSource.Root,previous,true))
            throw new IOException("开启随包下载后未选择历史版本源码");
        var noSource = await ChoosePackage(RankingDownloadCard(current.Repository), (_,_)=>Task.FromResult(new GitHubClient.DownloadVersionPage(1,[current])),
            _=>Task.FromResult<Release?>(current), (_,_)=>Task.FromResult<Release?>(null), null,
            (form,_,_,_,download) => {
                if (form.FindName("IncludeSource") is System.Windows.Controls.CheckBox { IsChecked: true } checkbox)
                {
                    checkbox.IsChecked = false;
                    download.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                }
                else form.Close();
            });
        if (noSource == null || noSource.SourcePath != null || !settings.DownloadSourceByDefault) throw new IOException("临时关闭源码影响全局选项");
        settings.DownloadSourceByDefault = false;
        var zipPath = Path.Combine(store.Root,"Gitstar_Source","HuoXiaolin_PureRDP.zip");
        if (sourceChoice?.SourcePath != zipPath || sourceChoice.Assets.Count != 0 || !new Settings().KeepLatestSource
            || SourceArchive.Target(settings.DownloadFolder,empty,true) == zipPath) throw new IOException("源码选择异常");
        async Task Archive(Release item, string text)
        {
            using var stream = new MemoryStream();
            if (text != "bad")
            {
                using var zip = new System.IO.Compression.ZipArchive(stream,System.IO.Compression.ZipArchiveMode.Create,true);
                using var writer = new StreamWriter(zip.CreateEntry("example/README.md").Open());
                writer.Write(text);
            }
            using var fake = new GitHubClient(settings,new BulkSmokeTransport(stream.ToArray()));
            await SourceArchive.Save(fake,store,item,zipPath,(_,_)=>{},()=>{},CancellationToken.None);
        }
        async Task Reject(Release item,string text)
        {
            var before = File.ReadAllBytes(zipPath);
            try { await Archive(item,text); }
            catch (Exception e) when (e is IOException or InvalidDataException)
            {
                if (before.SequenceEqual(File.ReadAllBytes(zipPath))) return;
            }
            throw new IOException("源码保护异常");
        }
        await Archive(empty,"first");
        var next = empty with {Tag="v4.0.0"};
        await Reject(next,"bad");
        await Archive(next,"new");
        using (var zip = System.IO.Compression.ZipFile.OpenRead(zipPath))
        using (var reader = new StreamReader(zip.Entries.Single().Open()))
            if (reader.ReadToEnd() != "new") throw new IOException("源码更新异常");
        await Reject(empty,"downgrade");
        File.AppendAllText(zipPath,"local change");
        await Reject(next,"changed");
        if (Directory.GetFiles(Path.GetDirectoryName(zipPath)!).Length != 1) throw new IOException("源码文件残留");
        var report=new{SourceDownloadVerified=true,DefaultAndDisabledVerified=true,IndependentSelectionSummary=independentSummary,MultipleSelectionSummary=multipleSummary,MultipleFilesSavedAndVerified=multi,LatestDefault=defaults,NativeInstallerDefault=defaults,ManualOverrideAvailable=manual,VersionChangesPackages=linked,LoadMorePreservesSelection=kept,Pages=pages,SelectedVersionRecordedAndVerified=rightVersion,HistoricalPackageProtected=protectedHistory,FlatDirectory=flat,OriginalAttachmentName=originalName,DownloadSelections=requests};
        File.WriteAllText(Path.ChangeExtension(path,".download-versions.json"),JsonSerializer.Serialize(report));
        if(!independentSummary||!multipleSummary||!multi||!defaults||!manual||!linked||!kept||!rightVersion||!protectedHistory||!flat||!originalName||!pages.SequenceEqual(new[]{1,2}))throw new IOException("Download version selection regression");
    }
}
