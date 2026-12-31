using System.Net;
using System.Net.Http.Headers;
using System.Text;
namespace Gitstar.Desktop;

public sealed partial class GitHubClient : IDisposable
{
    public sealed record ReleasePage(string ETag,string Signature,int Count,List<Release> Candidates) {public int? LastPage {get;init;} public DateTimeOffset? CheckedAt {get;init;}}
    public Func<string,ReleasePage?>? ReadReleasePage {get;set;}
    public Action<string,ReleasePage>? SaveReleasePage {get;set;}
    private readonly HttpClient http;
    private readonly HttpClient uploadHttp;
    private readonly string clientId;
    internal const int ReadConcurrency=32;
    private readonly SemaphoreSlim readSlots=new(ReadConcurrency);
    private readonly HttpClient scanHttp;
    internal ScanTraffic Traffic { get; }
    private string token="";
    private string[]? oauthScopes;
    public const string OAuthScopes="repo user workflow delete_repo";
    public string Token { get{lock(credentialSync)return token;}set{lock(credentialSync){if(token!=value){oauthScopes=null;credential=null;credentialRevision++;}token=value;}} }
    public GitHubClient(Settings settings,HttpMessageHandler? transport=null)
        : this(settings,transport,new ScanTraffic(settings.LowImpactScan)) {}

    internal GitHubClient(Settings settings, HttpMessageHandler? transport, ScanTraffic traffic)
    {
        Traffic=traffic;
        clientId=settings.ClientId;
        HttpClientHandler CreateHandler()
        {
            var handler = new HttpClientHandler { AllowAutoRedirect=false, UseProxy=!settings.DirectConnection };
            if (settings.Proxy.Length > 0) { var u = new Uri(settings.Proxy); if (u.UserInfo.Length > 0) throw new ArgumentException("代理地址中不要包含密码。"); handler.Proxy = new WebProxy(u); }
            return handler;
        }
        var common=transport??CreateHandler();
        http = new HttpClient(common) { Timeout=TimeSpan.FromMinutes(3) };
        uploadHttp=new HttpClient(common,disposeHandler:false){Timeout=Timeout.InfiniteTimeSpan};
        if (transport == null)
        {
            var handler=CreateHandler();
            handler.MaxConnectionsPerServer=traffic.Limit;
            handler.AutomaticDecompression=DecompressionMethods.GZip|DecompressionMethods.Deflate|DecompressionMethods.Brotli;
            scanHttp=new HttpClient(handler){Timeout=TimeSpan.FromSeconds(30)};
            scanHttp.DefaultRequestHeaders.UserAgent.ParseAdd("Gitstar/"+AppInfo.Version);
        }
        else scanHttp=http;
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Gitstar/"+AppInfo.Version);
        uploadHttp.DefaultRequestHeaders.UserAgent.ParseAdd("Gitstar/"+AppInfo.Version);
    }
    private async Task<JsonElement> Request(string url, HttpMethod? method=null, object? body=null, CancellationToken ct=default,Action<JsonElement>? consume=null,string? etag=null,Action<string,bool>? cacheResult=null,bool fresh=false,string? modifiedSince=null,Action<HttpResponseMessage>? headers=null,bool background=false)
    {
        var read=(method??HttpMethod.Get)==HttpMethod.Get;
        using var slot=background ? await Traffic.Enter(ct) : null;
        if (read) await readSlots.WaitAsync(ct);
        try{return await RequestCore(url,method,body,ct,consume,etag,cacheResult,fresh,modifiedSince,headers,background);}
        finally{if(read)readSlots.Release();}
    }
    private async Task<JsonElement> RequestCore(string url,HttpMethod? method,object? body,CancellationToken ct,Action<JsonElement>? consume,string? etag,Action<string,bool>? cacheResult,bool fresh,string? modifiedSince,Action<HttpResponseMessage>? headers,bool background)
    {
        await EnsureFreshToken(ct);
        string requestToken;long requestCredentialRevision;lock(credentialSync){requestToken=token;requestCredentialRevision=credentialRevision;}
        using var msg = new HttpRequestMessage(method ?? HttpMethod.Get, url.StartsWith("https://",StringComparison.Ordinal) ? url : "https://api.github.com/" + url);
        if (msg.RequestUri!.Host is not ("api.github.com" or "uploads.github.com")) throw new ArgumentException("无效的 GitHub API 主机。");
        if(requestToken.Length==0)CheckPublicQuota(msg.RequestUri);
        msg.Headers.Accept.ParseAdd("application/vnd.github+json"); msg.Headers.Add("X-GitHub-Api-Version","2022-11-28");
        if(etag!=null && EntityTagHeaderValue.TryParse(etag,out var tag))msg.Headers.IfNoneMatch.Add(tag);
        if(modifiedSince!=null)msg.Headers.TryAddWithoutValidation("If-Modified-Since",modifiedSince);
        if(fresh)msg.Headers.CacheControl=new CacheControlHeaderValue{NoCache=true,NoStore=true};
        if (requestToken.Length > 0) msg.Headers.Authorization = new AuthenticationHeaderValue("Bearer",requestToken);
        if (body != null) msg.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8,"application/json");
        else if(msg.Method==HttpMethod.Put)msg.Content=new ByteArrayContent([]);
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);
        if(msg.Method==HttpMethod.Get)deadline.CancelAfter(TimeSpan.FromSeconds(30));
        HttpResponseMessage received;
        try{received=background
            ? await Traffic.Send(scanHttp,msg,deadline.Token,ct)
            : await http.SendAsync(msg,HttpCompletionOption.ResponseHeadersRead,deadline.Token);}catch(OperationCanceledException ex)when(!ct.IsCancellationRequested){throw new IOException("GitHub 请求超时，请检查网络或代理后重试。",ex);}
        using var response = received;
        headers?.Invoke(response);
        var now=DateTimeOffset.UtcNow;
        var limit=QuotaRetryAt(response,now);
        if(requestToken.Length==0 && QuotaExhausted(response))RememberPublicQuota(msg.RequestUri,response,limit);
        if(response.Headers.TryGetValues("X-OAuth-Scopes",out var scopes)){lock(credentialSync)if(credentialRevision==requestCredentialRevision)oauthScopes=string.Join(",",scopes).Split(',',StringSplitOptions.TrimEntries|StringSplitOptions.RemoveEmptyEntries);}
        if(response.StatusCode==HttpStatusCode.NotModified && msg.Headers.IfNoneMatch.Count>0){cacheResult?.Invoke(etag!,true);return default;}
        if(response.StatusCode==HttpStatusCode.NotModified&&modifiedSince!=null)return default;
        if (!response.IsSuccessStatusCode) {
            var content=await response.Content.ReadAsStringAsync(deadline.Token);
            var reason = response.StatusCode switch { HttpStatusCode.Unauthorized=>"登录已失效，请重新授权。", HttpStatusCode.Forbidden=>response.Headers.Contains("X-GitHub-SSO") ? "组织要求单点登录，请在 GitHub 完成该组织的 SSO 授权后重试。" : "GitHub 拒绝此操作，请检查账号授权、仓库权限和组织策略。", HttpStatusCode.NotFound=>"仓库/版本不存在，或当前账号没有权限。", _=>$"GitHub 请求失败：{(int)response.StatusCode}" };
            if(url.StartsWith("notifications?",StringComparison.Ordinal)&&response.StatusCode==HttpStatusCode.Forbidden)reason="GitHub 消息接口不可用：请核对凭据是否支持 notifications 或 repo 权限；细粒度令牌与 GitHub App 令牌不支持此接口。可在浏览器查看消息。";
            if(response.StatusCode==(HttpStatusCode)429 || (response.StatusCode==HttpStatusCode.Forbidden
                && (content.Contains("rate limit",StringComparison.OrdinalIgnoreCase)||response.Headers.Contains("Retry-After")||QuotaExhausted(response))))
            {
                var retry=limit??now.AddMinutes(1);
                if(requestToken.Length==0)RememberPublicQuota(msg.RequestUri,response,retry);
                throw new GitHubRateLimitException(limit!=null||requestToken.Length==0?QuotaMessage(retry):$"GitHub 请求受限（HTTP {(int)response.StatusCode}），请稍后重试。",retry);
            }
            if(response.StatusCode==HttpStatusCode.NotFound)throw new GitHubNotFoundException(reason);
            throw new IOException(reason);
        }
        cacheResult?.Invoke(response.Headers.ETag?.ToString()??"",false);
        if(response.StatusCode==HttpStatusCode.NoContent || response.Content.Headers.ContentLength==0)return default;
        try{using var input=await response.Content.ReadAsStreamAsync(deadline.Token);using var doc=await JsonDocument.ParseAsync(input,cancellationToken:deadline.Token);if(consume!=null){consume(doc.RootElement);return default;}return doc.RootElement.Clone();}
        catch(OperationCanceledException ex)when(!ct.IsCancellationRequested){throw new IOException("GitHub 响应读取超时，请稍后重试。",ex);}
    }
    private static string S(JsonElement e,string key) => e.TryGetProperty(key,out var v) && v.ValueKind==JsonValueKind.String ? v.GetString()! : "";
    public async Task<string> Account(CancellationToken ct) => S(await Request("user",ct:ct),"login");
    public async Task<List<Repository>> Stars(CancellationToken ct,Action<IReadOnlyList<Repository>>? received=null,bool background=false)
    {
        List<Repository> list=[];
        for (var page=1;;page++) { var data=await Request($"user/starred?per_page=100&page={page}",ct:ct,background:background); var items=data.EnumerateArray().ToArray();
            var pageItems=items.Select(e=>ParseRepository(e,true)).ToArray();list.AddRange(pageItems);received?.Invoke(pageItems);if(items.Length<100) return list;
        }
    }
    public async Task<Repository> Repo(string repo,CancellationToken ct=default,bool background=false)
    {
        Validate(repo); var e=await Request("repos/"+repo,ct:ct,background:background); return ParseRepository(e,false);
    }
    private static Repository ParseRepository(JsonElement e,bool starred)=>new(S(e,"full_name"),S(e,"description"),e.GetProperty("private").GetBoolean(),starred,S(e,"node_id")) {Updated=DateTimeOffset.TryParse(S(e,"updated_at"),out var updated)?updated:null,Metadata=ParseMetadata(e)};
    private static Release ParseRelease(string repo,JsonElement e,bool includeBody=true) => new(e.GetProperty("id").GetInt64(),repo,S(e,"tag_name"),S(e,"name"),includeBody?S(e,"body"):"",e.GetProperty("prerelease").GetBoolean(),DateTimeOffset.TryParse(S(e,"published_at"),out var date)?date:DateTimeOffset.MinValue,S(e,"html_url"),e.GetProperty("assets").EnumerateArray().Select(a=>new Asset(a.GetProperty("id").GetInt64(),S(a,"name"),a.GetProperty("size").GetInt64(),S(a,"browser_download_url"),S(a,"digest"))).ToList());
    public async Task<List<StarGroup>> Lists(CancellationToken ct,bool background=false)
    {
        List<StarGroup> groups=[]; string? cursor=null;
        do {
            var result=await Request("graphql",HttpMethod.Post,new { query="query($cursor:String){viewer{lists(first:100,after:$cursor){nodes{id name description isPrivate items(first:100){nodes{... on Repository{nameWithOwner}} pageInfo{hasNextPage endCursor}}} pageInfo{hasNextPage endCursor}}}}",variables=new {cursor}},ct,background:background);
            if(result.TryGetProperty("errors",out _)) throw new IOException("GitHub Lists 读取受限，可导入或补充本地分组。");
            var conn=result.GetProperty("data").GetProperty("viewer").GetProperty("lists");
            foreach(var g in conn.GetProperty("nodes").EnumerateArray()) {
                List<string> repos=[]; string? after=null;
                var items=g.GetProperty("items");
                do {
                    repos.AddRange(items.GetProperty("nodes").EnumerateArray().Select(x=>S(x,"nameWithOwner")).Where(Rules.ValidRepository));
                    after=items.GetProperty("pageInfo").GetProperty("hasNextPage").GetBoolean()?S(items.GetProperty("pageInfo"),"endCursor"):null;
                    if(after!=null){var r=await Request("graphql",HttpMethod.Post,new {query="query($id:ID!,$after:String){node(id:$id){... on UserList{items(first:100,after:$after){nodes{... on Repository{nameWithOwner}} pageInfo{hasNextPage endCursor}}}}}",variables=new {id=S(g,"id"),after}},ct,background:background);
                        if(r.TryGetProperty("errors",out _))throw new IOException("GitHub Lists 内容读取受限。");items=r.GetProperty("data").GetProperty("node").GetProperty("items");}
                } while(after!=null);
                groups.Add(new(S(g,"id"),S(g,"name"),"GitHub",repos,S(g,"description"),g.TryGetProperty("isPrivate",out var privacy)&&privacy.GetBoolean()));
            }
            cursor=conn.GetProperty("pageInfo").GetProperty("hasNextPage").GetBoolean()?S(conn.GetProperty("pageInfo"),"endCursor"):null;
        } while(cursor!=null); return groups;
    }
    public async Task<string> DeviceLogin(string clientId,Action<string,string> show,CancellationToken ct)=>(await DeviceAuthorization(clientId,show,ct)).AccessToken;
    public async Task<GitHubCredential> DeviceAuthorization(string clientId,Action<string,string> show,CancellationToken ct)
    {
        if(string.IsNullOrWhiteSpace(clientId)) throw new ArgumentException("请先在设置填写 OAuth App Client ID，并在 GitHub 启用 Device Flow。");
        var d=await OAuthPost("device/code",new() {{"client_id",clientId},{"scope",OAuthScopes}},ct);
        if(!d.TryGetProperty("device_code",out _)) throw new IOException("OAuth App 未启用 Device Flow，或 Client ID 无效。");
        show(S(d,"user_code"),S(d,"verification_uri"));
        var interval=d.GetProperty("interval").GetInt32(); var expires=DateTimeOffset.UtcNow.AddSeconds(d.GetProperty("expires_in").GetInt32());
        while(DateTimeOffset.UtcNow<expires) {
            await Task.Delay(TimeSpan.FromSeconds(interval),ct);
            var token=await OAuthPost("oauth/access_token",new() {{"client_id",clientId},{"device_code",S(d,"device_code")},{"grant_type","urn:ietf:params:oauth:grant-type:device_code"}},ct);
            if(token.TryGetProperty("access_token",out _)) return ParseCredential(token,clientId);
            var error=S(token,"error"); if(error=="slow_down") interval+=5; else if(error!="authorization_pending") throw new IOException("授权未完成："+error);
        }
        throw new IOException("授权码已过期，请重新登录。");
    }
    public async Task<HttpResponseMessage> AssetResponse(string repo,Asset asset,CancellationToken ct)
    {
        await EnsureFreshToken(ct);Validate(repo);
        var downloadToken=Token;
        Uri? publicUrl=null;
        var direct=(downloadToken.Length==0 || asset.Id<0) && TryPublicAssetUrl(repo,asset,out publicUrl);
        if(asset.Id<0&&!direct)throw new IOException("无法核对公开发布附件的下载地址。");
        Uri url=direct?publicUrl!:new($"https://api.github.com/repos/{repo}/releases/assets/{asset.Id}");
        for(var i=0;i<6;i++) {
            using var req=new HttpRequestMessage(HttpMethod.Get,url);
            if(direct && (!url.IsDefaultPort || url.UserInfo.Length>0 ||
                url.Host is not ("github.com" or "release-assets.githubusercontent.com" or "objects.githubusercontent.com" or "github-releases.githubusercontent.com")))
                throw new IOException("公开安装包跳转到了未知的下载地址。");
            if(!direct && url.Host=="api.github.com") {
                if(downloadToken.Length==0)CheckPublicQuota(url);
                req.Headers.Accept.ParseAdd("application/octet-stream");
                if(downloadToken.Length>0)req.Headers.Authorization=new("Bearer",downloadToken);
            }
            var res=await http.SendAsync(req,HttpCompletionOption.ResponseHeadersRead,ct);
            if((int)res.StatusCode is 301 or 302 or 303 or 307 or 308) { var next=res.Headers.Location; res.Dispose(); if(next==null)throw new IOException("下载重定向为空。"); url=next.IsAbsoluteUri?next:new Uri(url,next); if(url.Scheme!="https")throw new IOException("拒绝不安全的下载地址。"); continue; }
            if(!res.IsSuccessStatusCode) { var code=(int)res.StatusCode; res.Dispose(); throw new IOException($"安装包下载失败：{code}"); } return res;
        } throw new IOException("下载重定向次数过多。");
    }
    public async Task<string> CreateRepository(string name,bool privateRepo,CancellationToken ct)
    {
        if(!Rules.ValidRepository("owner/"+name))throw new ArgumentException("仓库名称不合法。");
        var e=await Request("user/repos",HttpMethod.Post,new {name,@private=privateRepo,auto_init=false},ct); return S(e,"full_name");
    }
    public async Task<JsonElement> CreateDraft(string repo,string tag,string commit,string notes,bool beta,CancellationToken ct)
    { Validate(repo); return await Request($"repos/{repo}/releases",HttpMethod.Post,new {tag_name=tag,target_commitish=commit,name=tag,body=notes,draft=true,prerelease=beta},ct); }
    public async Task VerifyCommit(string repo,string sha,CancellationToken ct)
    { Validate(repo); var e=await Request($"repos/{repo}/commits/{Uri.EscapeDataString(sha)}",ct:ct);if(!string.Equals(S(e,"sha"),sha,StringComparison.OrdinalIgnoreCase))throw new IOException("目标 commit 未能在远程确认。"); }
    public async Task Upload(string repo,long id,string path,CancellationToken ct)=>await UploadAutomationAsset(repo,id,path,Path.GetFileName(path),ct);
    public Task<JsonElement> ReleaseDetails(string repo,long id,CancellationToken ct){Validate(repo);return Request($"repos/{repo}/releases/{id}",ct:ct,fresh:true);}
    public Task<JsonElement> Publish(string repo,long id,CancellationToken ct)=>Request($"repos/{repo}/releases/{id}",HttpMethod.Patch,new {draft=false},ct);
    public static void Validate(string repo) { if(!Rules.ValidRepository(repo))throw new ArgumentException("请输入 owner/repository 格式的 GitHub 仓库。"); }
    public void Dispose(){if(scanHttp!=http)scanHttp.Dispose();uploadHttp.Dispose();http.Dispose();}
}

public sealed class GitHubRateLimitException(string message,DateTimeOffset? retryAt=null):IOException(message)
{
    public DateTimeOffset? RetryAt {get;}=retryAt;
}

