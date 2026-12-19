namespace Gitstar.Core;

public record PendingInstallation(string Id,DownloadedPackage Package,InstalledApp App,Binding Binding,string TargetVersion,DateTimeOffset Added)
{
    public bool UserSelected {get;init;}
    public bool CreateShortcut {get;init;}
    public bool Applied {get;init;}
    public NewInstallationState? NewInstall {get;init;}
}

public static class PendingInstallationRules
{
    public static PendingInstallation Create(DownloadedPackage package,InstalledApp app,Binding binding,Release? release=null)
    {
        var tag=InstallerVersionRules.Target(package,binding,release);
        return new(Guid.NewGuid().ToString("N"),package,app,binding.Snapshot(),tag,DateTimeOffset.UtcNow);
    }
    private static string PathKey(string path)
    {
        if(string.IsNullOrWhiteSpace(path))return "";
        try{return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)).ToUpperInvariant();}catch(Exception error)when(error is ArgumentException or NotSupportedException){return path.ToUpperInvariant();}
    }
    public static string ProgramPath(PendingInstallation item)=>item.Binding.ExecutablePath.Length>0?item.Binding.ExecutablePath:item.App.ExecutablePath;
    public static bool SameContext(PendingInstallation a,PendingInstallation b)
    {
        var path=PathKey(ProgramPath(a));var other=PathKey(ProgramPath(b));
        return a.Package.Repository.Equals(b.Package.Repository,StringComparison.OrdinalIgnoreCase)&&a.Binding.TagPrefix==b.Binding.TagPrefix&&a.Binding.AssetPattern==b.Binding.AssetPattern
            &&a.Binding.IncludePrerelease==b.Binding.IncludePrerelease&&(path.Length>0&&other.Length>0?path==other:a.App.Id.Equals(b.App.Id,StringComparison.OrdinalIgnoreCase));
    }
    public static void Upsert(List<PendingInstallation> items,PendingInstallation entry)
    {
        var previous=items.FirstOrDefault(item=>SameContext(item,entry)&&item.Package.Path.Equals(entry.Package.Path,StringComparison.OrdinalIgnoreCase)&&PackageRules.SameVersion(item.Package,
            new(entry.Package.ReleaseId,entry.Package.Repository,entry.Package.Tag,"","",entry.Package.Prerelease,entry.Package.Published,"",[]),new(0,entry.Package.AssetName,entry.Package.Size,"","")));
        if(previous!=null)entry=entry with{Id=previous.Id,Added=previous.Added,UserSelected=entry.UserSelected || previous.UserSelected && previous.Package.Sha256==entry.Package.Sha256};
        items.RemoveAll(item=>item.Id==entry.Id||SameContext(item,entry)&&InstallerVersionRules.Compare(entry.TargetVersion,item.TargetVersion,entry.Package.Prerelease,item.Package.Prerelease)>0);
        items.Add(entry);
    }
    public static PendingInstallation[] RemoveSelected(List<PendingInstallation> items,IEnumerable<string> selected,IEnumerable<string> busy)
    {
        var ids=selected.ToHashSet(StringComparer.Ordinal);var active=busy.ToHashSet(StringComparer.Ordinal);
        var removed=items.Where(item=>ids.Contains(item.Id)&&!active.Contains(item.Id)).ToArray();
        var removedIds=removed.Select(item=>item.Id).ToHashSet(StringComparer.Ordinal);items.RemoveAll(item=>removedIds.Contains(item.Id));return removed;
    }
    public static Binding? CurrentBinding(PendingInstallation item,IEnumerable<Binding> bindings,IEnumerable<InstalledApp> apps)
    {
        var path=PathKey(ProgramPath(item));
        var compatible=bindings.Where(binding=>binding.Repository.Equals(item.Package.Repository,StringComparison.OrdinalIgnoreCase)
            && binding.TagPrefix==item.Binding.TagPrefix && binding.AssetPattern==item.Binding.AssetPattern
            && binding.IncludePrerelease==item.Binding.IncludePrerelease).ToArray();
        if(path.Length>0)
            return compatible.FirstOrDefault(binding=>PathKey(binding.ExecutablePath.Length>0
                ?binding.ExecutablePath:InstalledVersion.Find(apps,binding.AppId)?.ExecutablePath??"")==path);

        var original=compatible.FirstOrDefault(binding=>binding.AppId.Equals(item.App.Id,StringComparison.OrdinalIgnoreCase));
        if(original!=null)return original;

        // Older pending items can predate executable discovery. Use the old registration ID
        // retained by identity reconciliation and require one verified current installation.
        var all=apps.ToArray();
        if(all.Any(app=>app.Id.Equals(item.App.Id,StringComparison.OrdinalIgnoreCase)))return null;
        var folder=PathKey(item.Binding.AppLocation.Length>0?item.Binding.AppLocation:item.App.Location);
        var migrated=compatible.Where(binding=>binding.AliasIds.Contains(item.App.Id,StringComparer.OrdinalIgnoreCase))
            .Where(binding=>{
                var app=InstalledVersion.Find(all,binding.AppId);
                if(app==null || !InstalledVersion.HasVerifiedExecutable(app) || app.Portable!=item.App.Portable)return false;
                if(binding.ExecutablePath.Length>0 && PathKey(binding.ExecutablePath)!=PathKey(app.ExecutablePath))return false;
                return folder.Length==0 || PathKey(Path.GetDirectoryName(app.ExecutablePath)??"")==folder;
            }).Take(2).ToArray();
        return migrated.Length==1?migrated[0]:null;
    }
    public static InstalledApp? CurrentApp(PendingInstallation item,IEnumerable<Binding> bindings,IEnumerable<InstalledApp> apps)
    {
        var all=apps.ToArray();var binding=CurrentBinding(item,bindings,all);
        return binding==null?null:InstalledVersion.Find(all,binding.AppId);
    }
    public static bool Installed(PendingInstallation item,IEnumerable<Binding> bindings,IEnumerable<InstalledApp> apps,bool fresh)
    {
        if(!fresh)return false;
        var app=CurrentApp(item,bindings,apps);if(app==null||app.VersionNeedsReview)return false;
        if (app.ComponentPaths.Length > 0 && ProgramPath(item).Length == 0)
            return ConfirmedComponents(item.App, app, item.TargetVersion, item.Package.Prerelease);
        if(!InstalledVersion.HasVerifiedExecutable(app))return false;
        var expected=PathKey(ProgramPath(item));if(expected.Length>0&&PathKey(app.ExecutablePath)!=expected)return false;
        return InstallerVersionRules.Compare(app.Version,item.TargetVersion,item.Package.Prerelease) is >=0;
    }
    public static bool ConfirmedComponents(InstalledApp original, InstalledApp current, string target, bool prerelease)
    {
        if (current.VersionNeedsReview || current.ComponentPaths.Length == 0 || current.Location.Length == 0
            || !original.Id.Equals(current.Id, StringComparison.OrdinalIgnoreCase)
            || !original.Name.Equals(current.Name, StringComparison.OrdinalIgnoreCase)
            || original.Location.Length > 0 && PathKey(original.Location) != PathKey(current.Location)
            || !original.ComponentPaths.All(path => current.ComponentPaths.Contains(path, StringComparer.OrdinalIgnoreCase))) return false;
        return InstallerVersionRules.Compare(current.RegisteredVersion, target, prerelease) is >= 0;
    }
    public static bool Superseded(PendingInstallation item,IEnumerable<Release> freshReleases)
    {
        var latest=Rules.SelectRelease(freshReleases.Where(release=>release.Repository.Equals(item.Package.Repository,StringComparison.OrdinalIgnoreCase)),item.Binding);
        if(latest==null||latest.Id==item.Package.ReleaseId||InstallerVersionRules.Compare(Rules.VersionTag(latest,item.Binding),item.TargetVersion,latest.Prerelease,item.Package.Prerelease)==0)return false;
        if(latest.IsLatest&&!latest.Prerelease&&!item.Package.Prerelease)return true;
        if(!item.Package.Tag.StartsWith(item.Binding.TagPrefix,StringComparison.Ordinal))return false;
        return ReleaseSelection.Compare(latest.Tag,latest.Published,item.Package.Tag,item.Package.Published,item.Binding.TagPrefix,latest.Prerelease,item.Package.Prerelease)>0;
    }
}
