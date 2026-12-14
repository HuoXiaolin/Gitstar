using Gitstar.Core;
using Gitstar.Desktop;
using System.Diagnostics;
using System.IO;
using System.Text.Json;

internal static class PortableProcessChecks
{
    private static async Task Ready(string path){for(var i=0;i<100;i++){if(File.Exists(path))try{using var parsed=JsonDocument.Parse(await File.ReadAllTextAsync(path));return;}catch(JsonException){}await Task.Delay(50);}throw new IOException("Headless process fixture did not start");}
    public static async Task Run(Action<bool,string> check,string root)
    {
        var target=Path.Combine(root,"process-target");var other=Path.Combine(root,"process-other");Directory.CreateDirectory(target);Directory.CreateDirectory(other);
        foreach(var file in Directory.GetFiles(AppContext.BaseDirectory).Where(file=>new[]{".dll",".json"}.Contains(Path.GetExtension(file)))){File.Copy(file,Path.Combine(target,Path.GetFileName(file)));File.Copy(file,Path.Combine(other,Path.GetFileName(file)));}
        var original=File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory,"Gitstar.Checks.exe"));var program=Path.Combine(target,"Editor.exe");var otherProgram=Path.Combine(other,"Editor.exe");File.WriteAllBytes(program,original);File.WriteAllBytes(otherProgram,original);
        var ready=Path.Combine(target,"ready.json");var otherReady=Path.Combine(other,"ready.json");
        var firstId=PortableProcessControl.Start(program,["--portable-process-fixture",ready],true)!.Value;var otherId=PortableProcessControl.Start(otherProgram,["--portable-process-fixture",otherReady],true)!.Value;
        using var first=Process.GetProcessById(firstId);using var unrelated=Process.GetProcessById(otherId);Process? restarted=null;
        try{
            await Ready(ready);await Ready(otherReady);var paths=new HashSet<string>(StringComparer.OrdinalIgnoreCase){program};var found=PortableProcessControl.Find(paths);
            try{check(found.Count==1&&found[0].Id==firstId,"portable close locates the exact executable path and excludes same-name other installations");}finally{foreach(var process in found)process.Dispose();}
            check(PortableProcessControl.IsRunning(program) && PortableProcessControl.IsRunning(otherProgram),
                "managed preflight detects running programs by full executable path");
            using (var cancelled = new CancellationTokenSource(TimeSpan.FromMilliseconds(450)))
            {
                var stopped = false;
                try { await PortableProcessControl.CloseForUpdate(program, paths, cancelled.Token); }
                catch (OperationCanceledException) { stopped = true; }
                check(stopped && !first.HasExited && !unrelated.HasExited,
                    "managed close waits for a windowless target and never force-stops either copy");
            }
            var rejected=false;try{await PortableProcessControl.Stop(unrelated,paths,true,CancellationToken.None);}catch(IOException){rejected=true;}check(rejected&&!unrelated.HasExited,"portable close refuses a process outside the reviewed replacement targets");
            using(var cancelled=new CancellationTokenSource()){cancelled.Cancel();rejected=false;try{await PortableProcessControl.Stop(first,paths,true,cancelled.Token);}catch(OperationCanceledException){rejected=true;}check(rejected&&!first.HasExited,"cancelling before portable auto-close leaves the target process running");}
            var previouslyRunning = await PortableProcessControl.CloseManagedPrograms(paths, paths, CancellationToken.None);
            check(first.HasExited && !unrelated.HasExited && previouslyRunning.SequenceEqual([program]),
                "managed close handles a windowless target and remembers only the running installation for restart");
            check((await PortableProcessControl.CloseManagedPrograms(paths, paths, CancellationToken.None)).Length == 0,
                "an inactive target is not scheduled for restart");
            check(await PortableProcessControl.CloseForUpdate(program, paths, CancellationToken.None) == false && !unrelated.HasExited,
                "a same-name copy elsewhere does not trigger a restart for the inactive target");
            var updated=original.Concat(new byte[]{42}).ToArray();
            var payload=Directory.CreateDirectory(Path.Combine(root,"portable-payload")).FullName;
            File.WriteAllBytes(Path.Combine(payload,"Editor.exe"),updated);
            var library=Path.Combine(target,"plugin.dll");
            File.WriteAllText(library,"old library");File.WriteAllText(Path.Combine(payload,"plugin.dll"),"new library");
            File.WriteAllText(Path.Combine(target,"settings.json"),"personal-data");
            var archive=Path.Combine(root,"editor.zip");File.WriteAllText(archive,"extracted fixture");
            using(var held=new FileStream(library,FileMode.Open,FileAccess.Read,FileShare.None))
            {
                var plan=PortableReplacement.Prepare(program,archive,payload,allowLockedTargets:true);
                var notified=new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                var replace=PortableProcessControl.ReplaceWhenReleased(plan,false,true,CancellationToken.None,waiting:name=>notified.TrySetResult(name));
                check(await notified.Task.WaitAsync(TimeSpan.FromSeconds(4))=="plugin.dll","first click reports the locked companion file even after the main process exits");
                var relaunchedReady=Path.Combine(target,"relaunched.json");
                using(var relaunched=Process.GetProcessById(PortableProcessControl.Start(program,["--portable-process-fixture",relaunchedReady],true)!.Value))
                {
                    try{await Task.Delay(6300);check(relaunched.HasExited&&!unrelated.HasExited,"the same click closes a relaunched target and preserves a running same-name program elsewhere");}
                    finally{if(!relaunched.HasExited){relaunched.Kill(entireProcessTree:false);await relaunched.WaitForExitAsync();}}
                }
                check(!replace.IsCompleted&&File.ReadAllBytes(program).SequenceEqual(original),"a lock beyond six seconds leaves all destination files untouched while waiting");
                held.Dispose();
                check((await replace.WaitAsync(TimeSpan.FromSeconds(5))).Replaced==2&&File.ReadAllText(library)=="new library","one portable replacement resumes automatically when the final file is released");
            }
            var restartedReady=Path.Combine(target,"restarted.json");var restartedId=PortableProcessControl.Start(program,["--portable-process-fixture",restartedReady],true)!.Value;restarted=Process.GetProcessById(restartedId);await Ready(restartedReady);
            using var state=JsonDocument.Parse(await File.ReadAllTextAsync(restartedReady));check(File.ReadAllBytes(program).SequenceEqual(updated)&&!restarted.HasExited&&state.RootElement.GetProperty("WorkingDirectory").GetString()==target,"closed portable executable is replaced and restarts from its original path and working directory");
            check(File.ReadAllText(Path.Combine(target,"settings.json"))=="personal-data"&&!Directory.Exists(Path.Combine(target,".gitstar-backups")),"automatic portable replacement preserves settings and keeps backup off by default");
            using var self=Process.GetCurrentProcess();rejected=false;try{await PortableProcessControl.Stop(self,new HashSet<string>{Environment.ProcessPath!},true,CancellationToken.None);}catch(IOException){rejected=true;}check(rejected&&!self.HasExited,"portable auto-close cannot terminate the updating Gitstar process itself");
            await PortableProcessControl.Stop(restarted,paths,true,CancellationToken.None);
            var resetSource=Path.Combine(root,"Editor-reset.exe");File.WriteAllBytes(resetSource,original);
            await PortableProcessControl.ReplaceWhenReleased(PortableReplacement.Prepare(program,resetSource,allowLockedTargets:true),false,true,CancellationToken.None);
            File.WriteAllText(library,"old library");
            var checkedPlan=PortableReplacement.Prepare(program,archive,payload);
            using(var held=new FileStream(library,FileMode.Open,FileAccess.Read,FileShare.None))
            {
                using var cancellation=new CancellationTokenSource();
                var cancelled=false;
                try{await PortableProcessControl.ReplaceWhenReleased(checkedPlan,false,false,cancellation.Token,waiting:_=>cancellation.Cancel());}
                catch(OperationCanceledException){cancelled=true;}
                check(cancelled&&File.ReadAllBytes(program).SequenceEqual(original),"cancelling a locked ZIP replacement preserves the original installation");
                var timedOut=false;
                try{await PortableProcessControl.ReplaceWhenReleased(checkedPlan,false,false,CancellationToken.None,timeout:TimeSpan.FromMilliseconds(100));}
                catch(IOException error){timedOut=error.Message.Contains("plugin.dll");}
                check(timedOut&&File.ReadAllBytes(program).SequenceEqual(original),"persistent locks identify the blocked destination and leave the original installation intact");
            }
            FileStream? racingLock=null;var retried=false;
            try{
                var result=await PortableProcessControl.ReplaceWhenReleased(checkedPlan,false,false,CancellationToken.None,progress:(done,_)=>{
                    if(done==1 && !retried && racingLock==null)
                        racingLock=new FileStream(checkedPlan.Files[1].Target,FileMode.Open,FileAccess.Read,FileShare.None);
                },waiting:_=>{retried=true;racingLock?.Dispose();});
                check(retried&&result.Replaced==2&&File.ReadAllBytes(program).SequenceEqual(updated)&&File.ReadAllText(library)=="new library","a new sharing violation during commit rolls back and completes from a single request");
            }finally{racingLock?.Dispose();}
        }finally{foreach(var process in new[]{first,unrelated,restarted})if(process!=null)try{if(!process.HasExited){process.Kill(entireProcessTree:false);await process.WaitForExitAsync();}}catch(InvalidOperationException){}restarted?.Dispose();}
    }
}
