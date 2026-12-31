using Gitstar.Core;
using Gitstar.Desktop;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Text.Json;

internal static class ScanConcurrencyChecks
{
    private sealed class TestClock : TimeProvider
    {
        private long offset;
        public override long GetTimestamp()=>base.GetTimestamp()+offset;
        public void AdvanceSeconds(int seconds)=>offset+=seconds*TimestampFrequency;
    }

    private static object Release()=>new{id=1,tag_name="v2.0.0",name="v2.0.0",body="",prerelease=false,draft=false,published_at="2026-11-13T00:00:00Z",html_url="",assets=Array.Empty<object>()};
    private static HttpResponseMessage Response(HttpRequestMessage request)=>new(HttpStatusCode.OK){Content=new StringContent(JsonSerializer.Serialize(request.RequestUri!.AbsolutePath.EndsWith("/latest")?Release():request.RequestUri.AbsolutePath.EndsWith("/releases")?(object)Array.Empty<object>():new{full_name="owner/interactive",@private=false}))};
    public static async Task Run(Action<bool,string> check)
    {
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(30));var ct=timeout.Token;
        var scanEntered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);var allEntered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);var sync=new object();var active=0;var scans=0;var peak=0;var scanPeak=0;var total=0;
        using(var client=new GitHubClient(new(),new FakeHttp(async(request,token)=>{
            var scan=request.RequestUri!.AbsolutePath.Contains("/releases");
            lock(sync){active++;total++;if(scan)scans++;peak=Math.Max(peak,active);scanPeak=Math.Max(scanPeak,scans);if(scans==4)scanEntered.TrySetResult();if(active==32)allEntered.TrySetResult();}
            try{await gate.Task.WaitAsync(token);return Response(request);}finally{lock(sync){active--;if(scan)scans--;}}
        }),new ScanTraffic(false,spacingMilliseconds:0))){
            var bulk=Enumerable.Range(0,24).Select(i=>client.Releases("owner/bulk"+i,ct)).ToArray();await scanEntered.Task.WaitAsync(ct);
            var interactive=Enumerable.Range(0,28).Select(i=>client.Repo("owner/interactive"+i,ct)).ToArray();await allEntered.Task.WaitAsync(ct);
            check(scanPeak==4&&peak==32&&!gate.Task.IsCompleted,"four scan requests leave capacity for interactive reads");
            using var canceled=new CancellationTokenSource();var scanQueued=client.Repo("owner/canceled-scan",canceled.Token,background:true);var userQueued=client.Repo("owner/canceled-user",canceled.Token);canceled.Cancel();
            var stopped=0;foreach(var task in new[]{scanQueued,userQueued})try{await task;}catch(OperationCanceledException){stopped++;}
            gate.TrySetResult();await Task.WhenAll(bulk);await Task.WhenAll(interactive);
            check(stopped==2&&total==76&&active==0&&scans==0,"canceling queued scan and interactive reads does not send requests or leak occupied slots");
            await client.Releases("owner/retry",ct);check(total==78,"a scan can run again after queued cancellation");
        }

        // Exercise cancellation after a scan slot is acquired but the total read budget is full.
        var full=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);gate=new(TaskCreationOptions.RunContinuationsAsynchronously);active=0;total=0;
        using(var client=new GitHubClient(new(),new FakeHttp(async(request,token)=>{
            if(Interlocked.Increment(ref active)==32)full.TrySetResult();Interlocked.Increment(ref total);
            try{await gate.Task.WaitAsync(token);return Response(request);}finally{Interlocked.Decrement(ref active);}
        }),new ScanTraffic(false,spacingMilliseconds:0))){
            var users=Enumerable.Range(0,32).Select(i=>client.Repo("owner/user"+i,ct)).ToArray();await full.Task.WaitAsync(ct);
            using var canceled=new CancellationTokenSource();var queued=Enumerable.Range(0,24).Select(i=>client.Repo("owner/queued"+i,canceled.Token,background:true)).ToArray();canceled.Cancel();
            var stopped=0;foreach(var task in queued)try{await task;}catch(OperationCanceledException){stopped++;}
            gate.TrySetResult();await Task.WhenAll(users);await Task.WhenAll(Enumerable.Range(0,24).Select(i=>client.Repo("owner/retry"+i,ct,background:true)));
            check(stopped==24&&total==56&&active==0,"canceling at the shared read gate returns the acquired scan slots for the next batch");
        }

        check(RepositoryChecks.DefaultConcurrency==24,"24 repository workers still prioritize and stream results");
        foreach(var gentle in new[]{false,true})
        {
            var times=new List<long>();var timer=Stopwatch.StartNew();var max=0;int running=0;
            int cap=gentle?2:4, spacing=gentle?500:125;
            var held=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var client=new GitHubClient(new(){LowImpactScan=gentle}, new FakeHttp(async(request,token)=>{
                lock(times){
                    times.Add(timer.ElapsedMilliseconds);max=Math.Max(max,++running);
                    if(times.Count==cap)held.TrySetResult();
                }
                try{await held.Task.WaitAsync(token);return Response(request);}
                finally{lock(times)running--;}
            }));
            await Task.WhenAll(Enumerable.Range(0,cap+3).Select(i=>client.Repo("owner/r"+i,ct,background:true)));
            check(max==cap&&times.Count==cap+3&&client.Traffic.Active==0,$"scan ceiling {cap} holds and queue drains");
            check(times.Zip(times.Skip(1),(x,y)=>y-x).All(ms=>ms>=spacing-8),$"no burst on fast responses: {spacing}ms pacing");
            Console.WriteLine($"SCAN lowImpact={gentle} peak={max} starts(ms)={string.Join(",",times)}");
        }
        var sent=0;
        var recoveryClock=new TestClock();
        using(var client=new GitHubClient(new(),new FakeHttp((request,token)=>{
            Interlocked.Increment(ref sent);
            return request.RequestUri!.AbsolutePath.EndsWith("/interactive")?Task.FromResult(Response(request))
                :Task.FromException<HttpResponseMessage>(new HttpRequestException("offline"));
        }),new ScanTraffic(false,recoveryClock))){
            var attempts=Enumerable.Range(0,48).Select(async i=>{
                try{await client.Repo("owner/broken"+i,ct,background:true);}
                catch(Exception e) when(e is HttpRequestException or System.IO.IOException){}
            });
            await Task.WhenAll(attempts);
            check(sent==3&&client.Traffic.Active==0,"three network failures stop the queued scan before more requests leave");
            await client.Repo("owner/interactive",ct);
            check(sent==4,"foreground reads bypass scan cooldown");
            recoveryClock.AdvanceSeconds(31);
            await client.Repo("owner/interactive",ct,background:true);
            check(sent==5,"scan can recover after the cooldown without restarting Gitstar");
        }
        var seen=0;
        using(var client=new GitHubClient(new(){LowImpactScan=true},new FakeHttp((req,token)=>{
            seen++;
            return Task.FromResult(Response(req));
        }))){
            await client.Repo("owner/one",ct,background:true);
            using var stop=new CancellationTokenSource();
            var next=client.Repo("owner/two",stop.Token,background:true);
            stop.Cancel();
            try{await next;}catch(OperationCanceledException){}
            check(seen==1&&client.Traffic.Active==0,"pause during pacing releases the scan slot without another send");
        }
        var requests=0;
        using(var client=new GitHubClient(new(),new FakeHttp((request,token)=>{
            requests++;return Task.FromResult(Response(request));
        })){Token="fixture"}){
            var result=await client.CheckSoftwareReleases("owner/app",ct,[new Binding{Repository="owner/app"}]);
            check(result.LatestOnly&&requests==1,"signed-in stable-only local update uses one authoritative Latest request");
            await client.CheckSoftwareReleases("owner/app",ct,[new Binding{Repository="owner/app",IncludePrerelease=true}]);
            check(requests==3,"prerelease tracking still checks both Latest and release history");
        }
    }
}
