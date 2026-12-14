using System.Diagnostics;
using System.ComponentModel;
namespace Gitstar.Desktop;

internal static class PortableProcessControl
{
    internal static readonly TimeSpan GracefulCloseTimeout=TimeSpan.FromSeconds(6);
    internal static readonly TimeSpan TerminationTimeout=TimeSpan.FromSeconds(8);
    internal static readonly TimeSpan FileReleaseTimeout=TimeSpan.FromSeconds(30);
    internal static HashSet<string> Paths(PortableReplacementPlan plan)=>plan.Files.Select(file=>Path.GetFullPath(file.Target)).ToHashSet(StringComparer.OrdinalIgnoreCase);
    internal static List<Process> Find(IReadOnlySet<string> paths)
    {
        var found=new List<Process>();foreach(var process in Process.GetProcesses())try{if(process.MainModule?.FileName is {} path&&paths.Contains(Path.GetFullPath(path))){found.Add(process);continue;}process.Dispose();}catch{process.Dispose();}return found;
    }
    internal static async Task<bool?> CloseForUpdate(string program, IReadOnlySet<string> paths,
        CancellationToken ct, bool terminate = false, Func<string, bool>? confirm = null)
    {
        var running = await Task.Run(() => Find(paths), ct);
        try
        {
            ct.ThrowIfCancellationRequested();
            if (running.Count == 0) return false;
            if (running.Any(p => p.Id == Environment.ProcessId))
                throw new IOException("请在 Gitstar 设置的「关于」页面更新当前正在运行的 Gitstar。");
            if (confirm != null && !confirm(string.Join("、", running.Select(p => p.ProcessName)))) return null;
            var wasRunning = running.Any(process => IsProgram(process, program));
            await Task.WhenAll(running.Select(process => Stop(process, paths, terminate, ct)));
            return wasRunning;
        }
        finally { foreach (var process in running) process.Dispose(); }
    }

    private static bool IsProgram(Process process, string program)
    {
        try { return program.Equals(process.MainModule?.FileName, StringComparison.OrdinalIgnoreCase); }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException) { return false; }
    }

    internal static bool IsRunning(string program)
    {
        var running = Find(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { program });
        try { return running.Count > 0; }
        finally { foreach (var process in running) process.Dispose(); }
    }

    // Snapshot before any close request. A tray application can have no main window,
    // and a multi-process application may have several processes at the same path.
    internal static async Task<string[]> CloseManagedPrograms(IReadOnlySet<string> entries,
        IReadOnlySet<string> targets, CancellationToken ct)
    {
        if (targets.Count == 0) return [];
        using var self = Process.GetCurrentProcess();
        var running = await Task.Run(() => Find(targets), ct);
        string[] reopen;
        try
        {
            ct.ThrowIfCancellationRequested();
            if (running.Count == 0) return [];
            if (running.Any(p => p.Id == Environment.ProcessId || !p.HasExited && p.SessionId != self.SessionId))
                throw new IOException("当前程序或其他会话正在使用此安装位置，已跳过更新。");
            reopen = entries.Where(entry => running.Any(p => IsProgram(p, entry))).ToArray();
            await Task.WhenAll(running.Select(p => Stop(p, targets, true, ct, waitForHelpers:true)));
        }
        finally { foreach (var process in running) process.Dispose(); }

        var remaining = await Task.Run(() => Find(targets), ct);
        try
        {
            if (remaining.Any(p => !p.HasExited))
                throw new IOException("程序已重新运行，未覆盖正在使用的文件，请稍后重试。");
        }
        finally { foreach (var process in remaining) process.Dispose(); }
        return reopen;
    }
    internal static async Task Stop(Process process,IReadOnlySet<string> paths,bool terminate,CancellationToken ct,bool waitForHelpers=false)
    {
        ct.ThrowIfCancellationRequested();if(process.Id==Environment.ProcessId)throw new IOException("当前 Gitstar 不能在运行中替换自身，请使用安装包或退出后替换。");
        try{
            if(process.HasExited)return;var started=process.StartTime;
            if(process.MainModule?.FileName is not {} path||!paths.Contains(Path.GetFullPath(path)))throw new IOException("运行中的程序位置已变化，未关闭其他程序。");
            var requested=process.CloseMainWindow();
            // Windowless helper processes often exit only after the main window has closed.
            if(requested || !terminate || waitForHelpers){using var graceful=CancellationTokenSource.CreateLinkedTokenSource(ct);graceful.CancelAfter(GracefulCloseTimeout);try{await process.WaitForExitAsync(graceful.Token);}catch(OperationCanceledException)when(!ct.IsCancellationRequested){}}
            ct.ThrowIfCancellationRequested();if(process.HasExited)return;
            if(!terminate)throw new IOException("软件仍在运行，请从窗口或托盘彻底退出后重试。");
            using var current=Process.GetProcessById(process.Id);
            if(current.StartTime!=started||current.MainModule?.FileName is not {} actual||!paths.Contains(Path.GetFullPath(actual)))throw new IOException("进程标识或程序位置已变化，已停止自动关闭。");
            current.Kill(entireProcessTree:false);
            using var stopping=CancellationTokenSource.CreateLinkedTokenSource(ct);stopping.CancelAfter(TerminationTimeout);try{await current.WaitForExitAsync(stopping.Token);}catch(OperationCanceledException)when(!ct.IsCancellationRequested){throw new IOException("目标软件尚未退出，文件未替换。");}
        }catch(ArgumentException){if(!process.HasExited)throw;}
        catch(InvalidOperationException)when(process.HasExited){}
        catch(Win32Exception)when(process.HasExited){}
        catch(Win32Exception error){throw new IOException("无法关闭目标软件，请核对权限或手动退出后重试："+error.Message,error);}
    }
    internal static async Task<PortableReplacementResult> ReplaceWhenReleased(PortableReplacementPlan plan, bool keepBackup, bool automatic,
        CancellationToken ct, Action<int,int>? progress=null, Action<string>? waiting=null, TimeSpan? timeout=null)
    {
        var limit=timeout??FileReleaseTimeout;
        var paths=Paths(plan);
        var existing=plan.Files.Where(file=>file.Exists).Select(file=>file.Target).ToArray();
        var nextProcessCheck=TimeSpan.FromSeconds(1);
        var timer=new Stopwatch();
        string? blocked=null;
        while(true)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                return await Task.Run(()=>{
                    // Check every destination before hashing or staging a multi-file package.
                    // Check the last blocker first so a long lock does not repeat a full pass.
                    if(blocked!=null)Probe(blocked);
                    foreach(var path in existing){ct.ThrowIfCancellationRequested();blocked=path;Probe(path);}
                    blocked=null;
                    return PortableReplacement.Apply(plan,keepBackup,ct,progress);
                },ct).ConfigureAwait(false);
            }
            catch(IOException error)when(PortableReplacement.IsSharingViolation(error))
            {
                // Apply rethrows the original sharing error only after a successful rollback.
                // A different failure, including an incomplete rollback, must leave this loop.
                timer.Start();
                var name=blocked==null?"更新文件":Path.GetFileName(blocked);
                waiting?.Invoke(name);
                var remaining=limit-timer.Elapsed;
                if(remaining<=TimeSpan.Zero)throw new IOException(name+" 仍被占用，已停止替换。",error);
                if(automatic && timer.Elapsed>=nextProcessCheck)
                {
                    using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);
                    deadline.CancelAfter(remaining);
                    var running=Find(paths);
                    try{await Task.WhenAll(running.Select(process=>Stop(process,paths,true,deadline.Token))).ConfigureAwait(false);}
                    catch(OperationCanceledException)when(!ct.IsCancellationRequested){throw new IOException(name+" 仍被占用，已停止替换。",error);}
                    finally{foreach(var process in running)process.Dispose();}
                    nextProcessCheck=timer.Elapsed+TimeSpan.FromSeconds(2);
                }
                await Task.Delay(TimeSpan.FromMilliseconds(Math.Clamp((limit-timer.Elapsed).TotalMilliseconds,1,250)),ct).ConfigureAwait(false);
            }
        }
        static void Probe(string path){using var file=new FileStream(path,FileMode.Open,FileAccess.ReadWrite,FileShare.None);}
    }
    internal static int? Start(string program,IReadOnlyList<string>? arguments=null,bool headless=false)
    {
        program=Path.GetFullPath(program);if(!File.Exists(program)||!program.EndsWith(".exe",StringComparison.OrdinalIgnoreCase))throw new IOException("更新后的主程序不存在，未启动软件。");
        try{var start=new ProcessStartInfo(program){UseShellExecute=!headless,CreateNoWindow=headless,WorkingDirectory=Path.GetDirectoryName(program)!};foreach(var argument in arguments??[])start.ArgumentList.Add(argument);using var process=Process.Start(start);return process?.Id;}
        catch(Win32Exception error){throw new IOException("文件已更新，但启动失败，请手动打开原主程序："+error.Message,error);}
    }
}
