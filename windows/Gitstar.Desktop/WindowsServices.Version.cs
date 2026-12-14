using System.Diagnostics;
using System.Text.RegularExpressions;
using Microsoft.Win32;
namespace Gitstar.Desktop;

public static partial class WindowsServices
{
    internal record RegisteredProgram(InstalledApp App,string Icon="",string Uninstall="",string MsiProductCode="");
    internal static bool IsSystemComponent(object? value)=>value switch{
        int number=>number==1,
        long number=>number==1,
        string text=>int.TryParse(text,System.Globalization.NumberStyles.Integer,System.Globalization.CultureInfo.InvariantCulture,out var number)&&number==1,
        _=>false
    };
    private static List<RegisteredProgram> RegisteredPrograms(Action<string>? warning=null,CancellationToken ct=default)
    {
        var list=new List<RegisteredProgram>();
        foreach(var hive in new[]{RegistryHive.LocalMachine,RegistryHive.CurrentUser})foreach(var view in new[]{RegistryView.Registry64,RegistryView.Registry32}){
            try{
                using var root=RegistryKey.OpenBaseKey(hive,view);using var uninstall=root.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
                if(uninstall==null)continue;
                foreach(var key in uninstall.GetSubKeyNames())try{
                    ct.ThrowIfCancellationRequested();
                    using var entry=uninstall.OpenSubKey(key);var name=entry?.GetValue("DisplayName") as string;
                    // Uninstall entries are written by third-party installers. A malformed
                    // optional flag must not abort discovery of unrelated applications.
                    if(string.IsNullOrWhiteSpace(name)||IsSystemComponent(entry?.GetValue("SystemComponent")))continue;
                    var hint=new[]{"URLInfoAbout","URLUpdateInfo","HelpLink"}.Select(field=>AppMatcher.GitHubRepository(entry?.GetValue(field) as string??"")).FirstOrDefault(value=>value.Length>0)??"";
                    var icon=entry?.GetValue("DisplayIcon") as string??"";var candidate=ProgramPath(icon);
                    if(warning!=null&&candidate.StartsWith(@"\\",StringComparison.Ordinal)){warning("网络主程序位置暂不自动核对。");candidate="";}
                    if(candidate.Length>0&&(!File.Exists(candidate)||candidate.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.Windows)+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase)||Regex.IsMatch(Path.GetFileNameWithoutExtension(candidate),@"^(unins|uninstall|setup|update|crash|helper|rundll)",RegexOptions.IgnoreCase)))candidate="";
                    var msiProduct=entry?.GetValue("WindowsInstaller") is 1 && Guid.TryParse(key,out var product)?product.ToString("B"):"";
                    list.Add(new(new($"{hive}/{view}/{key}",name,entry?.GetValue("DisplayVersion") as string??"未知",entry?.GetValue("InstallLocation") as string??"",RepositoryHint:hint,ExecutablePath:candidate),icon,entry?.GetValue("UninstallString") as string??"",msiProduct));
                }catch(Exception ex)when(ex is System.Security.SecurityException or IOException or UnauthorizedAccessException){warning?.Invoke("部分软件安装登记无法读取："+ex.Message);}
            }catch(Exception ex)when(ex is System.Security.SecurityException or IOException or UnauthorizedAccessException){warning?.Invoke("部分安装登记范围无法读取："+ex.Message);}
        }
        return list;
    }
    private static List<InstalledApp> ScanCurrentPrograms(IEnumerable<Binding> bindings,IEnumerable<InstalledApp> portable,IEnumerable<InstalledApp> known,bool matchedOnly,CancellationToken ct=default)
    {
        var subscriptions=bindings.ToArray();var apps=ScanInventory(RegisteredPrograms(ct:ct),subscriptions,portable,known,matchedOnly,RelatedRunningPrograms(subscriptions),ct);return matchedOnly?apps:SoftwareInventory.Combine(apps,UserPrograms(ct),subscriptions);
    }
    public static List<InstalledApp> ScanMatched(IEnumerable<Binding> bindings,IEnumerable<InstalledApp> portable,IEnumerable<InstalledApp>? known=null,CancellationToken ct=default)
    {
        var targets=bindings.ToArray();ct.ThrowIfCancellationRequested();return targets.Length==0?[]:ScanCurrentPrograms(targets,portable,known??[],true,ct);
    }
    internal static List<InstalledApp> ScanInventory(IEnumerable<RegisteredProgram> registry,IEnumerable<Binding> bindings,IEnumerable<InstalledApp> portable,IEnumerable<InstalledApp> known,bool matchedOnly,IEnumerable<ProgramVersion>? running=null,CancellationToken ct=default)
    {
        var explicitPortable=portable.ToArray();var records=registry.Concat(explicitPortable.Select(app=>new RegisteredProgram(app))).Select(record=>explicitPortable.Any(app=>app.Portable&&(app.Id.Equals(record.App.Id,StringComparison.OrdinalIgnoreCase)||app.ExecutablePath.Length>0&&app.ExecutablePath.Equals(record.App.ExecutablePath,StringComparison.OrdinalIgnoreCase)))?record with{App=record.App with{Portable=true}}:record).ToList();var apps=records.Select(record=>record.App).ToArray();
        var subscriptions=bindings.ToArray();var saved=known.ToArray();var targets=new Dictionary<string,List<Binding>>(StringComparer.OrdinalIgnoreCase);
        var previousIds=subscriptions.SelectMany(binding=>binding.AliasIds.Append(binding.AppId)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach(var binding in subscriptions){
            ct.ThrowIfCancellationRequested();
            var target=InstalledIdentity.Target(binding,apps,saved);
            if(target==null){
                var previous=InstalledVersion.Find(saved,binding.AppId);
                var path=binding.ExecutablePath.Length>0?binding.ExecutablePath:previous?.ExecutablePath??"";
                if(!File.Exists(path))continue;
                var fallback=previous??new InstalledApp(binding.AppId,binding.AppName.Length>0?binding.AppName:Path.GetFileNameWithoutExtension(path),"未知",Path.GetDirectoryName(path)??"");
                target=fallback with{ExecutablePath=path};records.Add(new(target));
            }
            if(!targets.TryGetValue(target.Id,out var choices))targets[target.Id]=choices=[];
            choices.Add(binding);
        }
        var cache=new Dictionary<string,ProgramVersion?>(StringComparer.OrdinalIgnoreCase);var list=new List<InstalledApp>();
        foreach(var record in records.DistinctBy(record=>record.App.Id,StringComparer.OrdinalIgnoreCase)){
            ct.ThrowIfCancellationRequested();
            targets.TryGetValue(record.App.Id,out var matches);if(matchedOnly&&matches==null&&!previousIds.Contains(record.App.Id))continue;
            var preferred=(matches??[]).Select(binding=>binding.ExecutablePath).Where(path=>path.Length>0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var app=preferred.Length==1?record.App with{ExecutablePath=preferred[0]}:record.App;
            var locations=(matches??[]).Select(binding=>binding.AppLocation).Where(path=>path.Length>0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if(app.Location.Length==0&&locations.Length==1)app=app with{Location=locations[0]};
            list.Add(ApplyConfirmedVersion(NoteOtherRunningCopies(DetectVersion(record with{App=app},cache,ct),running??[]),matches??[]));
        }
        return MergeInstallRecords(list);
    }
    private static string ProgramPath(string command)
    {
        var match=Regex.Match(Environment.ExpandEnvironmentVariables(command.Trim()),"^(?:\"(?<path>[^\"]+\\.exe)\"|(?<path>.+?\\.exe)(?:,|\\s|$))",RegexOptions.IgnoreCase);
        var path=match.Groups["path"].Value;return Path.IsPathFullyQualified(path)?path:"";
    }
    private static InstalledApp DetectVersion(RegisteredProgram record,Dictionary<string,ProgramVersion?> cache,CancellationToken ct)
    {
        var app=record.App;
        if(app.ExecutablePath.Length>0&&!File.Exists(app.ExecutablePath))return app with{Version="未知",VersionSource="指定安装位置的主程序不存在或无法访问，请核对路径",RegisteredVersion=app.RegisteredVersion.Length>0?app.RegisteredVersion:app.Version,VersionNeedsReview=true};
        var paths=new HashSet<string>(StringComparer.OrdinalIgnoreCase);var preferred=app.ExecutablePath.Length>0?app.ExecutablePath:ProgramPath(record.Icon);
        if(preferred.Length>0)paths.Add(preferred);
        var location=Environment.ExpandEnvironmentVariables(app.Location.Trim().Trim('"'));
        var folders=new[]{location,Path.GetDirectoryName(ProgramPath(record.Uninstall))??"",Path.GetDirectoryName(preferred)??""}.Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase);
        foreach(var folder in folders){
            var full=Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar);
            if(full.Equals(Environment.GetFolderPath(Environment.SpecialFolder.System),StringComparison.OrdinalIgnoreCase)||full.Equals(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),StringComparison.OrdinalIgnoreCase)||full.Equals(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),StringComparison.OrdinalIgnoreCase))continue;
            try{foreach(var file in Directory.EnumerateFiles(full,"*.exe",SearchOption.TopDirectoryOnly).Take(100))paths.Add(file);}catch(Exception ex)when(ex is IOException or UnauthorizedAccessException){}
        }
        var declared=app.Portable?app.Version:app.RegisteredVersion.Length>0?app.RegisteredVersion:app.Version;
        var iconIsProgram=preferred.Length>0 && !preferred.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.Windows)+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase);
        VersionEvidence ResolvePaths()
        {
            foreach(var path in paths){
                ct.ThrowIfCancellationRequested();
                if(cache.ContainsKey(path))continue;
                try{if(!File.Exists(path)){cache[path]=null;continue;}var info=FileVersionInfo.GetVersionInfo(path);cache[path]=ReadApplicationVersion(new(path,info.ProductName??"",info.FileDescription??"",info.ProductVersion??"",info.FileVersion??""));}
                catch(Exception ex)when(ex is IOException or UnauthorizedAccessException){cache[path]=null;}
            }
            return InstalledVersion.Resolve(app.Name,declared,paths.Select(path=>cache.GetValueOrDefault(path)).OfType<ProgramVersion>(),preferred,app.ExecutablePath.Length>0 || iconIsProgram,ProgramPath(record.Icon));
        }

        var evidence=ResolvePaths();
        if(evidence.Path.Length==0 && app.ExecutablePath.Length==0 && !app.Portable && record.MsiProductCode.Length>0)
        {
            var state=MsiQueryProductState(record.MsiProductCode);
            if(state==MsiInstallState.Installed)
            {
                paths.UnionWith(MsiInstalledExecutables(record.MsiProductCode,ct));
                evidence=ResolvePaths();
            }
            else if(state is MsiInstallState.Unknown or MsiInstallState.Absent or MsiInstallState.Advertised)
                evidence=new("未知","当前用户下未找到可用的 MSI 安装，请核对安装位置",""){NeedsReview=true};
        }
        if(!evidence.NeedsReview && evidence.Path.Length==0 && location.Length>0 && !Directory.Exists(location))evidence=new("未知","登记安装路径已失效，需确认当前主程序",""){NeedsReview=true};
        else if(!evidence.NeedsReview && evidence.Path.Length==0&&app.ExecutablePath.Length>0)evidence=new("未知","原安装位置的主程序缺失或无法读取版本，需核对路径",""){NeedsReview=true};
        var detected=app with{Version=evidence.Version,ExecutablePath=evidence.Path,VersionSource=evidence.Source,RegisteredVersion=declared,VersionDetails=evidence.Details,VersionNeedsReview=evidence.NeedsReview,ComponentPaths=[]};
        return !app.Portable && !evidence.NeedsReview && evidence.Path.Length==0 && app.ExecutablePath.Length==0
            ? DetectRegisteredComponents(detected,ProgramPath(record.Uninstall),ct) : detected;
    }
    private static List<InstalledApp> MergeInstallRecords(IEnumerable<InstalledApp> source)
    {
        // Merge only proven identical executables; never use the highest version from a different installation.
        return InstalledIdentity.Merge(source);
    }
}


