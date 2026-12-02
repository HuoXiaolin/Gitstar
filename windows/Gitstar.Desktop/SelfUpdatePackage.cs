using Microsoft.Win32;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace Gitstar.Desktop;

internal enum SelfUpdateMode { Installer, Portable }

internal sealed record SelfUpdatePackage(SelfUpdateMode Mode, string Version, long Size, string Hash)
{
    internal static string Name(SelfUpdateMode mode) => mode switch {
        SelfUpdateMode.Installer => "Gitstar-setup.exe", SelfUpdateMode.Portable => "Gitstar.exe", _ => throw new IOException("未知更新方式。")
    };

    internal static Asset? Select(Release release, SelfUpdateMode mode)
    {
        if (!release.Repository.Equals(AppInfo.Repository,StringComparison.OrdinalIgnoreCase) || release.Prerelease) return null;
        var matches=release.Assets.Where(asset=>asset.Name.Equals(Name(mode),StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        return matches.Length==1 && matches[0].Id>0 && matches[0].Size>0 ? matches[0] : null;
    }

    internal DownloadedPackage FileIn(string root)
    {
        if (Size<=0 || Hash is not {Length:64} || !Hash.All(Uri.IsHexDigit) || string.IsNullOrWhiteSpace(Version) || Rules.CompareVersions(Version,Version)!=0)
            throw new IOException("更新包记录无效。");
        var folder=Path.Combine(root,Hash.ToUpperInvariant());
        var name=Name(Mode);
        var path=Path.Combine(folder,name);
        SelfUpdateFiles.CheckPath(path);
        return new(AppInfo.Repository,0,Version,false,default,name,path,folder,Size,Hash,"windows/x64");
    }

    internal static async Task<SelfUpdatePackage> Download(GitHubClient api, Release release, SelfUpdateMode mode, string current,
        string root, Action<long,long> progress, Action verifying, CancellationToken ct)
    {
        var asset=Select(release,mode)??throw new IOException("此正式版没有可用的对应更新包。");
        if (Rules.CompareVersions(release.Tag,current) is not >0) throw new IOException("当前版本无需更新。");
        var digest=asset.Digest;
        if (string.IsNullOrEmpty(digest))
        {
            var manifests=release.Assets.Where(a=>a.Name.Equals("SHA256SUMS.txt",StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
            if (manifests.Length!=1 || manifests[0].Id<=0 || manifests[0].Size is <=0 or >65536)
                throw new IOException("此正式版缺少可用的 SHA-256 校验值，请查看发布版本。");
            using var response=await api.AssetResponse(AppInfo.Repository,manifests[0],ct);
            await response.Content.LoadIntoBufferAsync(65536,ct);
            var bytes=await response.Content.ReadAsByteArrayAsync(ct);
            if(bytes.LongLength!=manifests[0].Size)throw new IOException("发行校验清单不完整。");
            var entries=Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF').Split('\n')
                .Select(line=>Regex.Match(line.TrimEnd('\r'),@"^([A-Fa-f0-9]{64})\s+\*?(.+)$"))
                .Where(m=>m.Success && m.Groups[2].Value.Equals(asset.Name,StringComparison.OrdinalIgnoreCase)).ToArray();
            if(entries.Length!=1)throw new IOException("发行清单中缺少唯一匹配的安装包校验值。");
            digest="sha256:"+entries[0].Groups[1].Value;
        }
        if(!digest.StartsWith("sha256:",StringComparison.OrdinalIgnoreCase))throw new IOException("更新包没有可用的 SHA-256 校验值。");
        var spec=new SelfUpdatePackage(mode,release.Tag,asset.Size,digest[7..].ToUpperInvariant());
        var file=spec.FileIn(root);
        await WindowsServices.Download(api,release,asset with{Digest=digest},file.Root,progress,ct,verifying,targetPath:file.Path);
        VerifyProgram(file.Path,spec.Version,mode);
        return spec;
    }

    internal static void VerifyProgram(string path,string version,SelfUpdateMode mode=SelfUpdateMode.Portable)
    {
        if(!File.Exists(path))throw new IOException("未找到目标程序："+path);
        var info=FileVersionInfo.GetVersionInfo(path);
        var description=mode==SelfUpdateMode.Installer?"Gitstar Setup":"Gitstar";
        if(!string.Equals(info.ProductName?.Trim(),"Gitstar",StringComparison.OrdinalIgnoreCase)
            || !string.Equals(info.FileDescription?.Trim(),description,StringComparison.OrdinalIgnoreCase)
            || Rules.CompareVersions(info.ProductVersion?.Trim()??"",version)!=0 || !InstallerCompatibility.InspectExe(path,Environment.Is64BitOperatingSystem).Compatible)
            throw new IOException("Gitstar 文件类型或实际版本与所选正式版不一致："+Path.GetFileName(path));
    }
}

internal sealed record SelfUpdateLocation(string Current, string Installed, SelfUpdateMode DefaultMode)
{
    internal string Target(SelfUpdateMode mode) => mode==SelfUpdateMode.Portable?Current:Installed;
    internal static SelfUpdateLocation Detect(string current) => Choose(current,Registered(),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"Programs","Gitstar","Gitstar.exe"));
    internal static SelfUpdateLocation Choose(string current,IEnumerable<string> registered,string defaultProgram)
    {
        current=Path.GetFullPath(current);
        var programs=registered.ToArray();
        var same=programs.FirstOrDefault(p=>p.Equals(current,StringComparison.OrdinalIgnoreCase));
        return new(current,same??programs.FirstOrDefault()??defaultProgram,same!=null?SelfUpdateMode.Installer:SelfUpdateMode.Portable);
    }
    private static IEnumerable<string> Registered()
    {
        var paths=new List<string>();
        foreach(var hive in new[]{RegistryHive.CurrentUser,RegistryHive.LocalMachine})
        foreach(var view in new[]{RegistryView.Registry64,RegistryView.Registry32})
        {
            try{
                using var baseKey=RegistryKey.OpenBaseKey(hive,view);
                using var key=baseKey.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{84F12204-67B1-41E8-956B-63841E986B89}_is1");
                if(key?.GetValue("InstallLocation") is not string folder || !Path.IsPathFullyQualified(folder))continue;
                var path=Path.GetFullPath(Path.Combine(folder,"Gitstar.exe"));
                if(File.Exists(path))paths.Add(path);
            }catch(Exception e)when(e is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException){}
        }
        return paths;
    }
}
