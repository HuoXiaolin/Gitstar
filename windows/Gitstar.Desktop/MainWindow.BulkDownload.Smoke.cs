using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;

namespace Gitstar.Desktop;

public partial class MainWindow
{
    private sealed class BulkSmokeTransport(byte[] bytes):HttpMessageHandler
    {
        public int Requests;
        public int Sources;
        public bool MockSources;
        private HttpResponseMessage Source()
        {
            Sources++;
            using var stream = new MemoryStream();
            using (var archive = new System.IO.Compression.ZipArchive(stream, System.IO.Compression.ZipArchiveMode.Create,true))
            using (var writer = new StreamWriter(archive.CreateEntry("repo/README.md").Open())) writer.Write("sample");
            return new HttpResponseMessage(HttpStatusCode.OK){Content=new ByteArrayContent(stream.ToArray())};
        }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct){if(MockSources && request.RequestUri?.Host=="codeload.github.com")return Task.FromResult(Source());Requests++;return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new ByteArrayContent(bytes)});}
    }
    private async Task BulkTransferSmoke(string path)
    {
        var bytes=Encoding.UTF8.GetBytes("bulk-download-fixture");var digest="sha256:"+Convert.ToHexString(SHA256.HashData(bytes));api.Dispose();var transport=new BulkSmokeTransport(bytes);api=new(settings,transport);settings.KeepLatestPackages=false;
        var root=Path.Combine(store.Root,"batch-downloads");var now=DateTimeOffset.UtcNow;
        var items=new[]{1,2}.Select(i=>{var asset=new Asset(i,$"Setup-v1.0.{i}.exe",bytes.Length,"https://api.github.com/repos/example/editor/releases/assets/"+i,digest);return new ReleaseDownload(new(i,"example/editor","v1.0."+i,"","",false,now,"",[asset]),asset);}).ToArray();
        await DownloadBatch(items,root,2,false);var saved=items.All(i=>File.ReadAllBytes(PackageTarget(i.Release,i.Asset,root)).SequenceEqual(bytes))&&Directory.GetFiles(root).Length==2&&!Directory.EnumerateDirectories(root).Any();
        var requests=transport.Requests;await DownloadBatch(items,root,2,false);var skipped=transport.Requests==requests&&operations.Last(o=>o.Kind=="批量下载").Results.All(r=>r.StartsWith("跳过"));
        transport.MockSources=true;
        settings.KeepLatestSource=true;
        await DownloadBatch(items,root,2,true);
        if (transport.Sources!=1 || !File.Exists(SourceArchive.Target(root,items[1].Release,false))) throw new IOException("批量最新源码异常");
        settings.KeepLatestSource=false;
        await DownloadBatch(items,root,2,true);
        if (transport.Sources!=3 || !items.All(i=>File.Exists(SourceArchive.Target(root,i.Release,true)))) throw new IOException("多版本源码异常");
        var blockedRoot=Path.Combine(store.Root,"blocked-downloads");var blocked=PackageTarget(items[0].Release,items[0].Asset,blockedRoot);
        using(var holder=taskCoordinator.Start("bulk-smoke-holder",["file:"+blocked])){
            await holder.WaitAsync();var batch=DownloadBatch([items[0]],blockedRoot,2,false);await Task.Delay(20);var parent=operations.Last(o=>o.Kind=="批量下载");taskCoordinator.Cancel(parent.Id);
            if(await Task.WhenAny(batch,Task.Delay(2000))!=batch)throw new IOException("Queued bulk child did not stop with its parent");await batch;
            var cancelled=parent.State=="已取消"&&operations.Last(o=>o.Kind=="下载").State=="已取消等待"&&!holder.Token.IsCancellationRequested&&!File.Exists(blocked);
            if(!saved||!skipped||!cancelled)throw new IOException("Bulk transfer regression");
            File.WriteAllText(Path.ChangeExtension(path,".bulk-transfer.json"),JsonSerializer.Serialize(new{FilesSavedAndVerified=saved,FlatDirectory=true,ExistingSameVersionSkipped=skipped,ParentCancelStopsQueuedChild=cancelled,IndependentTaskPreserved=!holder.Token.IsCancellationRequested}));
        }
    }
}
