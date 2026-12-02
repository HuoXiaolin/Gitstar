using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace Gitstar.Desktop;

internal sealed record SelfUpdateTicket(SelfUpdatePackage Package,int ParentId,long StartedUtc,string Target);

// The old process owns the decision to exit. EOF before APPLY leaves both it and the download intact.
internal sealed class SelfUpdateHandoff : IDisposable
{
    private readonly Process worker;
    private SelfUpdateHandoff(Process worker)=>this.worker=worker;
    internal static async Task<SelfUpdateHandoff> Start(string root,SelfUpdateLocation location,SelfUpdatePackage package,CancellationToken ct)
    {
        await Task.Run(()=>SelfUpdateFiles.PrepareWorker(root,location.Current),ct);
        using var parent=Process.GetCurrentProcess();
        var start=new ProcessStartInfo(SelfUpdateFiles.WorkerPath(root)){
            WorkingDirectory=Path.GetDirectoryName(SelfUpdateFiles.WorkerPath(root))!,UseShellExecute=false,CreateNoWindow=true,
            RedirectStandardInput=true,RedirectStandardOutput=true,StandardInputEncoding=new UTF8Encoding(false),StandardOutputEncoding=Encoding.UTF8
        };
        start.ArgumentList.Add("--self-update-worker");
        start.Environment.Remove("GITSTAR_ASKPASS_MODE");start.Environment.Remove("GITSTAR_OAUTH_TOKEN");
        var worker=Process.Start(start)??throw new IOException("更新助手未能启动。");
        try{
            var ticket=new SelfUpdateTicket(package,parent.Id,parent.StartTime.ToUniversalTime().Ticks,location.Target(package.Mode));
            await worker.StandardInput.WriteLineAsync(JsonSerializer.Serialize(ticket));await worker.StandardInput.FlushAsync();
            var reply=await worker.StandardOutput.ReadLineAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(30),ct);
            if(reply!="READY")throw new IOException(reply??"更新助手提前退出，请检查更新目录的运行权限。");
            ct.ThrowIfCancellationRequested();
            return new(worker);
        }catch{worker.StandardInput.Close();worker.Dispose();throw;}
    }
    internal void Commit(){worker.StandardInput.WriteLine("APPLY");worker.StandardInput.Flush();}
    public void Dispose(){try{worker.StandardInput.Close();}finally{worker.Dispose();}}
}

internal static class SelfUpdateWorker
{
    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInfo{internal IntPtr Reserved,Peb,Reserved1,Reserved2,Id,Parent;}
    [DllImport("ntdll.dll")] private static extern int NtQueryInformationProcess(IntPtr process,int informationClass,out ProcessInfo info,int size,out int returned);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);

    internal static async Task<int> Run()
    {
        using var input=new StreamReader(Console.OpenStandardInput(),Encoding.UTF8);
        using var output=new StreamWriter(Console.OpenStandardOutput(),new UTF8Encoding(false)){AutoFlush=true};
        string? root=null,reopen=null;
        var committed=false;
        try{
            var own=Environment.ProcessPath!;
            root=Path.GetDirectoryName(Path.GetDirectoryName(own))!;
            if(!Path.GetFileName(root).Equals("self-update",StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(own,SelfUpdateFiles.WorkerPath(root),StringComparison.OrdinalIgnoreCase))return 1;
            SelfUpdateFiles.CheckPath(own);
            var line=await input.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(30));
            var ticket=line is {Length:<8192}?JsonSerializer.Deserialize<SelfUpdateTicket>(line):null;
            using var self=Process.GetCurrentProcess();
            if(ticket?.Package==null || NtQueryInformationProcess(self.Handle,0,out var info,Marshal.SizeOf<ProcessInfo>(),out _)!=0 || info.Parent.ToInt64()!=ticket.ParentId)return 1;
            using var parent=Process.GetProcessById(ticket.ParentId);
            var current=parent.MainModule?.FileName??throw new IOException("无法核对当前运行的程序。");
            var originalHash=SelfUpdateFiles.HashFile(own);
            if(parent.StartTime.ToUniversalTime().Ticks!=ticket.StartedUtc || SelfUpdateFiles.HashFile(current)!=originalHash)
                throw new IOException("当前程序与更新助手不一致。");
            var location=SelfUpdateLocation.Detect(current);
            var spec=ticket.Package;
            var version=FileVersionInfo.GetVersionInfo(current).ProductVersion?.Trim()??"";
            SelfUpdatePackage.VerifyProgram(current,version);
            if(!string.Equals(location.Target(spec.Mode),ticket.Target,StringComparison.OrdinalIgnoreCase) || Rules.CompareVersions(spec.Version,version) is not >0)
                throw new IOException("安装位置或目标版本已变化，请重新检查更新。");
            using(var lease=SelfUpdateFiles.Lease(root)){
                var file=spec.FileIn(root);
                SelfUpdateFiles.CheckTarget(location,spec,root);
                await ManagedPackageFiles.Verify(file);SelfUpdatePackage.VerifyProgram(file.Path,spec.Version,spec.Mode);
                await output.WriteLineAsync("READY");
                if(await input.ReadLineAsync()!="APPLY")return 0;
                committed=true;
                await parent.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
                if(GetSystemMetrics(0x2000)!=0)return 0;
                var wait=Stopwatch.StartNew();
                while(true){
                    try{
                        if(SelfUpdateFiles.HashFile(current)!=originalHash)throw new IOException("原启动文件在更新前发生变化，请重新检查。");
                        break;
                    }catch(IOException e)when(PortableReplacement.IsSharingViolation(e)&&wait.Elapsed<PortableProcessControl.FileReleaseTimeout){await Task.Delay(250);}
                }
                reopen=current;
                await SelfUpdateFiles.Apply(root,spec,location,CancellationToken.None);
                reopen=ticket.Target;
            }
            return 0;
        }catch(Exception error){
            if(committed && root!=null)TryRecord(root,"Gitstar 更新未完成："+error.Message+" 可在检查更新页重试。");
            else try{await output.WriteLineAsync(error.Message.ReplaceLineEndings(" "));}catch(IOException){}
            return 1;
        }finally{
            if(reopen!=null && GetSystemMetrics(0x2000)==0){
                try{
                    var start=new ProcessStartInfo(reopen){UseShellExecute=false,WorkingDirectory=Path.GetDirectoryName(reopen)!};
                    start.ArgumentList.Add("--show");start.ArgumentList.Add("--self-update-result");Process.Start(start)?.Dispose();
                }catch(Exception error){if(root!=null)TryRecord(root,SelfUpdateFiles.LastResult(root)+" 请手动打开 Gitstar："+error.Message);}
            }
        }
    }
    private static void TryRecord(string root,string message){try{SelfUpdateFiles.Write(Path.Combine(root,"result.json"),message);}catch(IOException){}catch(UnauthorizedAccessException){}}
}
