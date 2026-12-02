using System.Diagnostics;
using System.Security.Cryptography;

namespace Gitstar.Desktop;

internal sealed record SelfUpdateCleanup(SelfUpdatePackage Package,string Source,string Target);
internal static class SelfUpdateFiles
{
    internal static void CheckPath(string path)
    {
        for(var p=Path.GetFullPath(path);p!=null;p=Path.GetDirectoryName(p))
        {
            try{if((File.GetAttributes(p)&FileAttributes.ReparsePoint)!=0)throw new IOException("更新路径包含文件链接："+p);}
            catch(FileNotFoundException){}catch(DirectoryNotFoundException){}
        }
    }
    internal static string HashFile(string path)
    {
        using var stream=File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }
    internal static void Write<T>(string path,T value)
    {
        CheckPath(path);
        var tmp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        try{File.WriteAllText(tmp,JsonSerializer.Serialize(value));File.Move(tmp,path,true);}
        finally{if(File.Exists(tmp))File.Delete(tmp);}
    }
    internal static string LastResult(string root)
    {
        try{var path=Path.Combine(root,"result.json");CheckPath(path);return File.Exists(path)?JsonSerializer.Deserialize<string>(File.ReadAllText(path))??"":"";}
        catch(Exception e)when(e is IOException or UnauthorizedAccessException or JsonException){return "";}
    }
    internal static string WorkerPath(string root)=>Path.Combine(root,"worker","Gitstar.exe");
    internal static void PrepareWorker(string root,string current)
    {
        var worker=WorkerPath(root);CheckPath(worker);Directory.CreateDirectory(Path.GetDirectoryName(worker)!);
        if(current.StartsWith(Path.TrimEndingDirectorySeparator(root)+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))
            throw new IOException("请从常用启动位置打开 Gitstar 后更新。");
        CopyIfChanged(current,worker);
        // Framework-dependent developer builds use the same worker entry as distributed single-file builds.
        if(typeof(Program).Assembly.Location.Length>0)
            foreach(var name in new[]{"Gitstar.dll","Gitstar.Core.dll","Gitstar.deps.json","Gitstar.runtimeconfig.json"})
                CopyIfChanged(Path.Combine(AppContext.BaseDirectory,name),Path.Combine(Path.GetDirectoryName(worker)!,name));
    }
    private static void CopyIfChanged(string source,string destination)
    {
        CheckPath(destination);
        var hash=HashFile(source);
        if(File.Exists(destination)&&HashFile(destination)==hash)return;
        var tmp=destination+"."+Guid.NewGuid().ToString("N")+".tmp";
        try{File.Copy(source,tmp);if(HashFile(tmp)!=hash)throw new IOException("更新助手复制校验失败。");File.Move(tmp,destination,true);}
        finally{if(File.Exists(tmp))File.Delete(tmp);}
    }

    internal static async Task<bool> CleanInstalled(string root,SelfUpdateCleanup receipt,CancellationToken ct)
    {
        var file=receipt.Package.FileIn(root);
        var marker=Path.Combine(file.Root,"installed.json");CheckPath(marker);
        for(var attempt=0;;attempt++)
        {
            try{
                await ManagedPackageFiles.Delete(file,[receipt.Source,receipt.Target,Environment.ProcessPath!],ct);
                try{
                    File.Delete(marker);File.Delete(Path.Combine(file.Root,"installing.json"));
                    if(!Directory.EnumerateFileSystemEntries(file.Root).Any())Directory.Delete(file.Root);
                }catch(IOException){}catch(UnauthorizedAccessException){}
                return true;
            }catch(IOException e)when(attempt<5 && (PortableReplacement.IsSharingViolation(e) || e.InnerException is System.ComponentModel.Win32Exception {NativeErrorCode:32 or 33})){
                await Task.Delay(250,ct);
            }catch(Exception e)when(e is IOException or UnauthorizedAccessException){return false;}
        }
    }

    internal static async Task RetryCleanup(string root,CancellationToken ct)
    {
        if(!Directory.Exists(root))return;
        try{
            CheckPath(root);
            using var lease=Lease(root);
            foreach(var folder in Directory.EnumerateDirectories(root))
            {
                ct.ThrowIfCancellationRequested();
                var id=Path.GetFileName(folder);if(id.Length!=64||!id.All(Uri.IsHexDigit))continue;
                try{
                    var marker=Path.Combine(folder,"installed.json");CheckPath(marker);
                    var interrupted=!File.Exists(marker);
                    if(interrupted){marker=Path.Combine(folder,"installing.json");CheckPath(marker);}
                    if(!File.Exists(marker)||new FileInfo(marker).Length>16384)continue;
                    var receipt=JsonSerializer.Deserialize<SelfUpdateCleanup>(File.ReadAllText(marker));
                    if(receipt?.Package?.Hash==null||!id.Equals(receipt.Package.Hash,StringComparison.OrdinalIgnoreCase))continue;
                    if(interrupted)VerifyTarget(receipt);
                    if(await CleanInstalled(root,receipt,ct))
                    {
                        var previous=LastResult(root);
                        if(interrupted||previous==CleanupMessage(receipt.Package,false))Write(Path.Combine(root,"result.json"),CleanupMessage(receipt.Package,true));
                    }
                }catch(Exception e)when(e is IOException or UnauthorizedAccessException or JsonException or ArgumentException){}
            }
        }catch(Exception e)when(e is IOException or UnauthorizedAccessException){}
    }
    internal static FileStream Lease(string root)
    {
        var lockPath=Path.Combine(root,"update.lock");CheckPath(lockPath);
        return new FileStream(lockPath,FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
    }
    internal static string CleanupMessage(SelfUpdatePackage package,bool deleted) =>
        $"Gitstar 已更新到 {package.Version}。"+(deleted?"本次更新包已删除。":"本次更新包仍待清理，将在下次启动时重试。");

    private static void VerifyTarget(SelfUpdateCleanup receipt)
    {
        CheckPath(receipt.Target);
        SelfUpdatePackage.VerifyProgram(receipt.Target,receipt.Package.Version);
        if(receipt.Package.Mode==SelfUpdateMode.Portable&&!HashFile(receipt.Target).Equals(receipt.Package.Hash,StringComparison.OrdinalIgnoreCase))
            throw new IOException("更新后的主程序校验未通过。");
    }

    internal static void CheckTarget(SelfUpdateLocation location,SelfUpdatePackage package,string root)
    {
        var target=Path.GetFullPath(location.Target(package.Mode));CheckPath(target);
        if(target.StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root))+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))
            throw new IOException("更新目标不能位于临时更新目录。");
        var folder=Path.GetDirectoryName(target)!;
        if(package.Mode==SelfUpdateMode.Installer&&Path.TrimEndingDirectorySeparator(folder)==Path.GetPathRoot(folder))
            throw new IOException("安装版需要独立的安装目录。");
        if(File.Exists(target)){
            var version=FileVersionInfo.GetVersionInfo(target).ProductVersion?.Trim()??"";
            SelfUpdatePackage.VerifyProgram(target,version);
            if(Rules.CompareVersions(version,package.Version)>0)throw new IOException("目标位置已经安装更高版本的 Gitstar："+version);
        }
    }

    internal static async Task Apply(string root,SelfUpdatePackage spec,SelfUpdateLocation location,CancellationToken ct,
        Func<ProcessStartInfo,Task<int>>? runInstaller=null)
    {
        var file=spec.FileIn(root);var target=location.Target(spec.Mode);
        var receipt=new SelfUpdateCleanup(spec,location.Current,target);
        var pending=Path.Combine(file.Root,"installing.json");var installed=Path.Combine(file.Root,"installed.json");
        CheckTarget(location,spec,root);
        try{
            using(var sourceLock=new FileStream(file.Path,FileMode.Open,FileAccess.Read,FileShare.Read)){
                await ManagedPackageFiles.Verify(file,ct);
                SelfUpdatePackage.VerifyProgram(file.Path,spec.Version,spec.Mode);
                Write(pending,receipt);
                if(spec.Mode==SelfUpdateMode.Portable){
                    var plan=PortableReplacement.Prepare(target,file.Path,allowLockedTargets:true);
                    await PortableProcessControl.ReplaceWhenReleased(plan,false,false,ct);
                }else{
                    var folder=Path.GetDirectoryName(target)!;
                    var start=new ProcessStartInfo(file.Path){UseShellExecute=true,WorkingDirectory=file.Root};
                    foreach(var argument in new[]{"/SP-","/SILENT","/NORESTART","/NOCLOSEAPPLICATIONS","/NORESTARTAPPLICATIONS","/DIR="+folder})start.ArgumentList.Add(argument);
                    int code;
                    if(runInstaller!=null)code=await runInstaller(start);
                    else{using var installer=Process.Start(start)??throw new IOException("安装器未启动。");await installer.WaitForExitAsync();code=installer.ExitCode;}
                    if(code!=0)throw new IOException($"安装器未完成（退出码 {code}）。");
                }
                VerifyTarget(receipt);
            }
        }catch{
            try{File.Delete(pending);}catch(IOException){}catch(UnauthorizedAccessException){}
            throw;
        }
        // A system shutdown between installation and this rename leaves a verifiable recovery record.
        try{File.Move(pending,installed,true);}catch(IOException){}catch(UnauthorizedAccessException){}
        var deleted=await CleanInstalled(root,receipt,ct);
        try{Write(Path.Combine(root,"result.json"),CleanupMessage(spec,deleted));}catch(IOException){}catch(UnauthorizedAccessException){}
    }
}
