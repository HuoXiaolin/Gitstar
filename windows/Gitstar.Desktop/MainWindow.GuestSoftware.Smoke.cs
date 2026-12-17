using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Gitstar.Desktop;

public partial class MainWindow
{
    private async Task GuestSoftwareSmoke(string path)
    {
        var artifact=File.ReadAllBytes(Environment.ProcessPath!);
        var transport = new GuestSoftwareTransport(artifact);
        api.Dispose();api = new(settings, transport);
        settings.Account = "";settings.Notified.Clear();settings.Bindings.Clear();
        settings.DownloadSourceByDefault = false;
        settings.ManageLocalUpdates = false; // Exercise the opt-out path and retained pending item.
        settings.DownloadFolder=Path.Combine(store.Root,"downloads");
        AccountLabel();Page(true);
        installed =
        [
            new("guest-one", "示例编辑器", "1.0.0", @"C:\Tools\Editor"),
            new("guest-two", "示例编辑器便携版", "1.0.1", @"C:\Portable\Editor", true),
            new("guest-three", "示例工具", "1.0.0", @"C:\Tools\Other")
        ];
        installedFresh = true;
        matchedScanSmoke = _ => Task.FromResult(installed.ToList());
        var selected = installed.Select(app => new MatchRow
        {
            App = app, Selected = true, Repository = app.Id == "guest-three" ? "example/tool" : "https://github.com/example/editor"
        }).ToArray();

        var work = ApplyBatchBindings(selected, CacheKey);
        await transport.Requested.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using var readback = new LocalStore(store.Root);
        var savedBeforeNetwork = readback.Get("settings", new Settings()).Bindings;
        var saved = savedBeforeNetwork.Count == 3 && savedBeforeNetwork.Count(binding => binding.Repository == "example/editor") == 2;
        transport.Gate.TrySetResult();
        await work.WaitAsync(TimeSpan.FromSeconds(6));
        var afterBatch = model.Status;
        var visible = model.Cards.Count == 2 && model.Cards.All(card => card.Update?.PublicPageOnly == false
            && card.Update.TargetVersion == "2.0.0+4" && card.Release.Body.Contains("修复示例显示") && card.Release.Assets.Count==2);
        var savedDuringLimit = afterBatch.Contains("已保存 3 项关联") && afterBatch.Contains("1 个仓库待补查")
            && guestSoftwareRetryAt > DateTimeOffset.UtcNow;
        var requestsAfterBinding = transport.Web.Count;

        await RefreshAsync(matchedOnly:true).WaitAsync(TimeSpan.FromSeconds(6));
        var noRepeatedApi = transport.ApiCalls == 2;
        var distinctQueries = requestsAfterBinding == 4 && transport.Web.Count == 8 &&
            transport.Web.Count(url => url.EndsWith("/releases/latest", StringComparison.Ordinal)) == 4;
        var versionCheckContinued = model.Status.Contains("已核对 1/2 个仓库") && model.Cards.Count == 2;
        UpdateLayout();
        var bitmap = new RenderTargetBitmap((int)ActualWidth, (int)ActualHeight, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(this);
        var encoder = new PngBitmapEncoder();encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using (var output = File.Create(path)) encoder.Save(output);

        LoadCache();PlanUpdates();Display();
        var cached = model.Cards.Count==2 && model.Cards.All(card=>card.Release.Assets.Count==2);
        var installerCard=model.Cards.Single(card=>card.Update!.App.Id=="guest-one");
        var portableCard=model.Cards.Single(card=>card.Update!.App.Id=="guest-two");
        var notesShown=false;
        _=Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle,new Action(()=>{
            var notes=OwnedWindows.OfType<Form>().Single(form=>form.IsVisible);
            notesShown=notes.Fields.Children.OfType<TextBox>().Any(box=>box.Text.Contains("修复示例显示"));
            Capture(notes,Path.ChangeExtension(path,".notes.png"));notes.Close();
        }));
        Notes_Click(new Button{Tag=installerCard},new RoutedEventArgs());

        var installerSelected=false;var portableSelected=false;
        void ChooseCurrent(Action<Form,string> inspect)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle,new Action(()=>{
                var chooser=OwnedWindows.OfType<Form>().Single(form=>form.IsVisible &&
                    (form.Title.Contains("新版")||form.Title=="Gitstar · 下载并安装"));
                var choice=(TextBlock)chooser.FindName("CurrentPackageSelection");
                inspect(chooser,choice.Text);
            }));
        }
        ChooseCurrent((form,selectedName)=>{
            portableSelected=selectedName=="Editor-2.0.0-portable-x64.zip";
            form.Close();
        });
        await DownloadCard(portableCard);
        ChooseCurrent((form,selectedName)=>{
            installerSelected=selectedName=="Editor-2.0.0-setup-x64.exe" && form.FindName("IncludeSource") is CheckBox { IsChecked:false };
            var start=form.Buttons.Children.OfType<Button>().Single(button=>Equals(button.Content,"开始下载"));
            start.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        });
        await DownloadCard(installerCard).WaitAsync(TimeSpan.FromSeconds(6));
        var pending=pendingInstallations.SingleOrDefault();
        var downloadReady=pending!=null&&pending.Package.Size==artifact.LongLength&&File.Exists(pending.Package.Path)
            && pending.Package.ReleaseId<0&&await PackageFiles.Matches(pending.Package);
        var publicBinary=transport.Web.Last().EndsWith("/Editor-2.0.0-setup-x64.exe")&&transport.ApiCalls==2;
        if(downloadDecisions?.IsVisible==true)downloadDecisions.Close();

        api.Dispose();api = new(settings, new GuestSoftwareTransport(artifact,recovered:true));ConfigureApiCache();
        await RefreshAsync(matchedOnly:true).WaitAsync(TimeSpan.FromSeconds(6));
        var recovered = model.Cards.Count == 3 && model.Cards.All(card => card.Update?.PublicPageOnly == false && card.Release.Id > 0)
            && pending!=null&&pendingInstallations.Any(item=>item.Id==pending.Id);
        var evidence = new
        {
            SavedBeforeNetwork = saved, BindingSurvivedLimit = savedDuringLimit, OneLookupPerRepository = distinctQueries,
            PublicFallbackVisible = visible, ApiRequestsStopped = noRepeatedApi, GuestCheckContinuesDuringLimit = versionCheckContinued,
            DetailsResumeAfterLimit = recovered, CachedReleaseDetails=cached, AppNotesShown=notesShown,
            InstallerSelected=installerSelected, PortableSelected=portableSelected, DownloadWaitingForInstall=downloadReady, PublicBinaryRequest=publicBinary
        };
        File.WriteAllText(Path.ChangeExtension(path,".guest-software.json"),JsonSerializer.Serialize(evidence));
        if (!saved || !savedDuringLimit || !distinctQueries || !visible || !noRepeatedApi || !versionCheckContinued || !recovered
            || !cached || !notesShown || !installerSelected || !portableSelected || !downloadReady || !publicBinary)
            throw new IOException("访客关联与版本检查验证未通过。"+JsonSerializer.Serialize(evidence));
    }

    private sealed class GuestSoftwareTransport(byte[] artifact,bool recovered = false) : HttpMessageHandler
    {
        internal readonly TaskCompletionSource Requested = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly List<string> Web = [];
        internal int ApiCalls;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var url = request.RequestUri!;
            if (request.Headers.Authorization != null) throw new IOException("Guest software fixture received credentials");
            if (url.Host == "github.com")
            {
                Web.Add(url.AbsolutePath);
                if (!url.AbsolutePath.Contains("/editor/", StringComparison.Ordinal)) return new(HttpStatusCode.NotFound);
                if (url.AbsolutePath.EndsWith("/latest")) return new(HttpStatusCode.Redirect)
                    { Headers = { Location = new Uri("/example/editor/releases/tag/release-2.0.0%2B4", UriKind.Relative) } };
                if (url.AbsolutePath.Contains("/tag/")) return Html("""
                    <relative-time datetime="2026-12-04T00:00:00Z"></relative-time>
                    <div data-test-selector="body-content" class="markdown-body"><h2>更新说明</h2><p>修复示例显示</p></div>
                    <include-fragment src="/example/editor/releases/expanded_assets/release-2.0.0%2B4"></include-fragment>
                    """);
                if (url.AbsolutePath.Contains("/expanded_assets/"))
                {
                    var hash=Convert.ToHexString(SHA256.HashData(artifact));
                    return Html($"""
                        <li class="Box-row"><a href="/example/editor/releases/download/release-2.0.0%2B4/Editor-2.0.0-setup-x64.exe">安装版</a><clipboard-copy value="sha256:{hash}"></clipboard-copy><span>2.34 MB</span></li>
                        <li class="Box-row"><a href="/example/editor/releases/download/release-2.0.0%2B4/Editor-2.0.0-portable-x64.zip">便携版</a><clipboard-copy value="sha256:{hash}"></clipboard-copy><span>2.2 MB</span></li>
                        """);
                }
                if(url.AbsolutePath.Contains("/download/")) return new(HttpStatusCode.OK){Content=new ByteArrayContent(artifact)};
                return new(HttpStatusCode.NotFound);
            }
            if (url.Host != "api.github.com" || !url.AbsolutePath.EndsWith("/releases/latest", StringComparison.Ordinal))
                throw new IOException("Unexpected guest software request: "+url);
            ApiCalls++;
            if (recovered) return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new
            {
                id = url.AbsolutePath.Contains("/editor/", StringComparison.Ordinal) ? 8 : 9,
                tag_name = url.AbsolutePath.Contains("/editor/", StringComparison.Ordinal) ? "release-2.0.0+4" : "v2.0.0",
                name = "示例新版", body = "发布附件已可核对。", draft = false, prerelease = false,
                published_at = "2026-12-04T00:00:00Z", html_url = "", assets = Array.Empty<object>()
            })) };
            Requested.TrySetResult();
            await Gate.Task.WaitAsync(ct);
            var response = new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("API rate limit exceeded") };
            response.Headers.TryAddWithoutValidation("X-RateLimit-Remaining", "0");
            response.Headers.TryAddWithoutValidation("X-RateLimit-Reset", DateTimeOffset.UtcNow.AddMinutes(20).ToUnixTimeSeconds().ToString());
            return response;
        }
        private static HttpResponseMessage Html(string text)=>new(HttpStatusCode.OK){Content=new StringContent(text,Encoding.UTF8,"text/html")};
    }
}
