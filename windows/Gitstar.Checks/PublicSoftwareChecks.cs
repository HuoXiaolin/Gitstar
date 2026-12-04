using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Gitstar.Core;
using Gitstar.Desktop;

static class PublicSoftwareChecks
{
    private const string Repo = "example/editor";
    private static HttpResponseMessage Json(object data) => new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(data)) };
    private static object Release(long id, string tag, bool beta = false) =>
        new { id, tag_name = tag, name = tag, draft = false, prerelease = beta, published_at = "2026-11-15T00:00:00Z",
            body = "", html_url = $"https://github.com/{Repo}/releases/tag/{tag}", assets = Array.Empty<object>() };

    private static HttpResponseMessage Limited(HttpStatusCode code = HttpStatusCode.Forbidden)
    {
        var response = new HttpResponseMessage(code) { Content = new StringContent("rate limit") };
        response.Headers.TryAddWithoutValidation("X-RateLimit-Remaining", "0");
        response.Headers.TryAddWithoutValidation("X-RateLimit-Reset", DateTimeOffset.UtcNow.AddMinutes(30).ToUnixTimeSeconds().ToString());
        return response;
    }

    public static void ReadCapturedPages(string directory)
    {
        var cases=new[]{
            (File:"ems",Repo:"600888/ems_simulate",Tag:"v7.4.0",Installer:"EMS.Simulate_7.4.0_x64_zh-CN.msi",Portable:""),
            (File:"quickview",Repo:"justnullname/QuickView",Tag:"v6.59.2.1",Installer:"QuickView_Installer_v6.59.2.1_AMD64.exe",Portable:"QuickView_v6.59.2.1_AMD64.zip")
        };
        foreach(var fixture in cases)
        {
            var address=new Uri($"https://github.com/{fixture.Repo}/releases/tag/{fixture.Tag}");
            var page=File.ReadAllText(Path.Combine(directory,fixture.File+".html"));
            var fragment=PublicReleasePage.AttachmentsUri(page,address,fixture.Repo,fixture.Tag)
                ??throw new IOException("Missing public attachment fragment: "+fixture.Repo);
            var assets=PublicReleasePage.ReadAssets(fixture.Repo,fixture.Tag,fragment,File.ReadAllText(Path.Combine(directory,fixture.File+"-assets.html")));
            var release=PublicReleasePage.ReadRelease(fixture.Repo,fixture.Tag,address,page,assets);
            var installer=PackagePreference.Select(assets,Architecture.X64);
            var portable=fixture.Portable.Length==0?null:PackagePreference.Select(assets,Architecture.X64,portable:true);
            if(installer?.Name!=fixture.Installer||installer.Digest==null||release.Body.Length<20||release.Published==DateTimeOffset.MinValue
                ||fixture.Portable.Length>0&&portable?.Name!=fixture.Portable)
                throw new IOException("Public page evidence does not match the expected Windows installers and release notes: "+fixture.Repo);
            Console.WriteLine(JsonSerializer.Serialize(new{release.Repository,release.Tag,Installer=installer.Name,Portable=portable?.Name,
                release.Published,AssetCount=assets.Count,NotesLength=release.Body.Length,installer.Digest}));
        }
    }

    public static async Task Run(Action<bool,string> check, string root)
    {
        var defaultBinding = new Binding { Repository = Repo };
        var prefixed = new Binding { Repository = Repo, TagPrefix = "desktop-", IncludePrerelease = true };
        var labelled = new Release(0,Repo,"jdk-17.0.20+8","","",false,DateTimeOffset.MinValue,"",[]);
        check(InstallerVersionRules.Target(labelled,defaultBinding) == "17.0.20+8"
            && InstallerVersionRules.Compare(InstallerVersionRules.Target(labelled,defaultBinding),"17.0.19",false)>0
            && InstallerVersionRules.VersionFromTag("preview-2026-12-04")=="preview-2026-12-04",
            "labelled dotted release versions compare correctly without treating a dated label as a version");
        var trace = new List<string>();
        using (var api = new GitHubClient(new(), new FakeHttp((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;trace.Add(path);
            if (request.Headers.Authorization != null) throw new IOException("Guest request carried authorization");
            return Task.FromResult(path.EndsWith("/latest")
                ? Json(Release(12, "v2.3.0")) : Json(new[] { Release(13, "desktop-v2.4.0-beta.1", true) }));
        })))
        {
            var ordinary = await api.CheckSoftwareReleases(Repo, default, [defaultBinding]);
            check(ordinary.LatestOnly && ordinary.Releases.Single().IsLatest && trace.SequenceEqual(new[] { "/repos/example/editor/releases/latest" }),
                "anonymous ordinary software uses a single authoritative Latest request without repo metadata");
            trace.Clear();
            var specialized = await api.CheckSoftwareReleases(Repo, default, [defaultBinding, prefixed]);
            check(!specialized.LatestOnly && trace.Count == 2 && Rules.SelectRelease(specialized.Releases, prefixed)?.Tag == "desktop-v2.4.0-beta.1",
                "anonymous software preserves prefixed prerelease checks and complete release selection");
        }

        var apiCalls = 0;var webCalls = 0;
        using (var api = new GitHubClient(new(), new FakeHttp((request, _) =>
        {
            var url = request.RequestUri!;
            if (url.Host == "api.github.com") { apiCalls++;return Task.FromResult(Limited()); }
            webCalls++;
            check(url.Host == "github.com" && request.Headers.Authorization == null,
                "public release requests only use GitHub and send no credentials");
            if (url.AbsolutePath.Contains("/releases/tag/", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""
                    <relative-time datetime="2026-11-26T00:22:32Z"></relative-time>
                    <div data-test-selector="body-content" class="markdown-body tmp-my-3"><h2>版本说明</h2><div><ul><li>修复了读取 &amp; 保存问题</li></ul></div><p>发布者说明末行</p></div>
                    <include-fragment src="/example/editor/releases/expanded_assets/jdk-17.0.20%2B8"></include-fragment>
                    """,Encoding.UTF8,"text/html") });
            if (url.AbsolutePath.Contains("/releases/expanded_assets/", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""
                    <li class="Box-row"><a href="/example/editor/releases/download/jdk-17.0.20%2B8/Editor-x64.msi">安装包</a>
                    <clipboard-copy value="sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"></clipboard-copy>
                    <span class="color-fg-muted">5.6 MB</span></li>
                    <li class="Box-row"><a href="/example/editor/releases/download/jdk-17.0.21%2B1/Wrong.exe">错误版本</a><span>25 KB</span></li>
                    <li class="Box-row"><a href="https://outside.example/example/editor/releases/download/jdk-17.0.20%2B8/Other.exe">外链</a><span>2 MB</span></li>
                    <li class="Box-row"><a href="/example/editor/archive/refs/tags/jdk-17.0.20%2B8.zip">Source code (zip)</a><span>5 Bytes</span></li>
                    """,Encoding.UTF8,"text/html") });
            var target = url.AbsolutePath.StartsWith("/wrong/") ? "https://other.example/wrong/editor/releases/tag/v3.0.0"
                : $"/{Repo}/releases/tag/jdk-17.0.20%2B8";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Redirect) { Headers = { Location = new Uri(target, UriKind.RelativeOrAbsolute) } });
        })))
        {
            var publicRelease = await api.CheckSoftwareReleases(Repo, default, [defaultBinding]);
            var details=publicRelease.PublicVersion?.Details;
            var attachment=details?.Assets.Single();
            check(publicRelease.PublicVersion?.Tag == "jdk-17.0.20+8" && publicRelease.Releases.Count == 0 && publicRelease.PublicVersion.RetryAt > DateTimeOffset.UtcNow
                && details?.Id<0 && attachment is { Id:<0, SizeIsApproximate:true, Name:"Editor-x64.msi", Digest:not null },
                "quota-exhausted guest reads official attachments and excludes archive, foreign hosts and other tags");
            check(details?.Body.Contains("- 修复了读取 & 保存问题\n发布者说明末行")==true
                && details.Published==new DateTimeOffset(2026,11,26,0,22,32,TimeSpan.Zero),
                "public release changelog preserves author text, nested markup, and publication time");
            var otherRejected = false;try { await api.CheckSoftwareReleases("wrong/editor", default, []); } catch (GitHubRateLimitException) { otherRejected = true; }
            check(otherRejected && apiCalls == 1 && webCalls == 4, "API cooldown suppresses repeated requests and rejects foreign public redirects");
            var retainsRules = false;try { await api.CheckSoftwareReleases(Repo, default, [prefixed]); } catch (GitHubRateLimitException) { retainsRules = true; }
            check(retainsRules && apiCalls == 1 && webCalls == 4, "quota exhaustion does not substitute a stable tag for a configured prerelease line");
        }

        var calls = new List<string>();
        using (var api = new GitHubClient(new(), new FakeHttp((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;calls.Add(path);
            if (path.StartsWith("/search/")) return Task.FromResult(Limited((HttpStatusCode)429));
            if (path.EndsWith("/latest")) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}") });
            return Task.FromResult(Json(new[] { Release(3, "v2.4.0-beta.1", true) }));
        })))
        {
            for (var i = 0; i < 2; i++) try { await api.SearchRepositories("Editor", default); } catch (GitHubRateLimitException) { }
            var found = await api.CheckSoftwareReleases(Repo, default, [defaultBinding]);
            check(calls.Count == 3 && calls.Count(path => path.StartsWith("/search/")) == 1 && !found.LatestOnly && found.Releases.Single().Prerelease,
                "a depleted search quota preserves release checks and missing Latest falls back to one history request");
        }

        var data = Encoding.UTF8.GetBytes("public-release-asset");
        var digest = Convert.ToHexString(SHA256.HashData(data));
        var asset = new Asset(777, "Editor Setup.exe", data.Length, $"https://github.com/{Repo}/releases/download/v2.3.0/Editor%20Setup.exe", "sha256:" + digest);
        var release = new Release(12, Repo, "v2.3.0", "Editor", "", false, DateTimeOffset.UtcNow, "", [asset]);
        var hosts = new List<string>();
        using (var api = new GitHubClient(new(), new FakeHttp((request, _) =>
        {
            var host = request.RequestUri!.Host;hosts.Add(host);
            if (request.Headers.Authorization != null) throw new IOException("Public download carried credentials");
            if (host == "api.github.com") return Task.FromResult(Limited());
            return Task.FromResult(host == "github.com" ? new HttpResponseMessage(HttpStatusCode.Redirect)
                { Headers = { Location = new Uri("https://release-assets.githubusercontent.com/download/fixture") } }
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(data) });
        })))
        {
            try { await api.Repo(Repo); } catch (GitHubRateLimitException) { }
            var file = await WindowsServices.Download(api,release,asset,Path.Combine(root, "public-asset"),(_, _) => {},default);
            check(hosts.SequenceEqual(new[] { "api.github.com", "github.com", "release-assets.githubusercontent.com" }) && File.ReadAllBytes(file).SequenceEqual(data),
                "guest downloads an official cached attachment directly with normal digest verification");
        }
        using (var api = new GitHubClient(new(), new FakeHttp((request, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Redirect)
        {
            Headers = { Location = new Uri("https://outside.example/not-an-asset.exe") }
        }))))
        {
            var rejected = false;try { using var unused = await api.AssetResponse(Repo, asset, default); } catch (IOException) { rejected = true; }
            check(rejected, "public release downloads reject redirects outside GitHub attachment hosts");
        }
        var publicAsset=asset with{Id=-777,Size=90000,SizeIsApproximate=true};
        var publicVersion=release with{Id=-12,Assets=[publicAsset]};
        var publicRoot=Path.Combine(root,"web-fragment-asset");
        using (var api = new GitHubClient(new(), new FakeHttp((request,_) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new ByteArrayContent(data)}))))
        {
            long total=0;
            var file=await WindowsServices.Download(api,publicVersion,publicAsset,publicRoot,(_,length)=>total=length,default);
            check(File.ReadAllBytes(file).SequenceEqual(data)&&total==data.Length&&await WindowsServices.Verify(file,publicAsset,default),
                "public download verifies the exact response length and SHA-256 instead of the rounded page size");
            var installed=new DownloadedPackage(Repo,-12,release.Tag,false,release.Published,asset.Name,file,publicRoot,data.Length,digest,"windows/x64");
            check(PackageRules.SameRelease(installed,release)&&PackageRules.MatchesAttachment(installed,release,asset)
                && !PackageRules.MatchesAttachment(installed,release,asset with{Digest=null}),
                "API recovery keeps the same public download pending and reuses bytes only with the matching digest");
        }
        using (var api = new GitHubClient(new(), new FakeHttp((_,_) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent("<html>not an installer</html>",Encoding.UTF8,"text/html")}))))
        {
            var rejected=false;
            try{await WindowsServices.Download(api,publicVersion,publicAsset with{Digest=null},Path.Combine(root,"web-asset-error"),(_,_)=>{},default);}
            catch(IOException){rejected=true;}
            check(rejected&&!Directory.EnumerateFiles(Path.Combine(root,"web-asset-error")).Any(),
                "a public response with a web error page is never saved as an installer");
        }
    }
}
