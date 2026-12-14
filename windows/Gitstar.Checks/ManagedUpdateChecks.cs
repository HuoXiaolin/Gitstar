using System.Runtime.InteropServices;
using System.Text.Json;
using Gitstar.Core;
using Gitstar.Desktop;
using System.IO;

internal static class ManagedUpdateChecks
{
    public static void Run(Action<bool,string> check)
    {
        var settings = JsonSerializer.Deserialize<Settings>("{}")!;
        check(settings.AutoBindMatchedSoftware && settings.ManageLocalUpdates, "existing and new profiles default to reliable binding and managed updates");
        const string path = @"C:\Programs\Editor\Editor.exe";
        var app = new InstalledApp("installed", "Editor 1.2.0 (x64)", "1.2.0", @"C:\Programs\Editor", ExecutablePath:path);
        Repository[] source = [new("example/editor", "", false), new("example/Codex-manager","",false), new("example/markitdown", "Python document converter",false)];
        var apps = new[] {app, new("codex","Codex","1",""), new("py","Python","1",""), new("hint","其他","1","",RepositoryHint:"org/program")};
        var matches = SoftwareMatching.Discover(settings, apps, source);
        check(matches.Where(row=>row.Preselected).Select(row=>row.App.Id).SequenceEqual(["installed","hint"]),
            "only registered addresses and unique exact local names qualify for auto binding");
        check(!SoftwareMatching.Discover(settings,[app],[..source,new("other/editor","",false)]).Single().Preselected,
            "ambiguous authors stay manual");
        settings.HiddenRepositories.Add("Example/Editor");
        settings.RemovedRepositories.Add("org/program");
        check(SoftwareMatching.Discover(settings, apps, source).All(row=>!row.Preselected), "hidden and removed projects cannot be silently re-added");
        settings.HiddenRepositories.Clear();
        settings.RemovedRepositories.Clear();
        settings.AutoBindMatchedSoftware = settings.ManageLocalUpdates = false;
        var saved = JsonSerializer.Deserialize<Settings>(JsonSerializer.Serialize(settings))!;
        check(!saved.AutoBindMatchedSoftware && !saved.ManageLocalUpdates && SoftwareMatching.AddReliable(saved,matches).Count==0, "both opt-outs survive reload");
        settings.AutoBindMatchedSoftware = true;
        var added = SoftwareMatching.AddReliable(settings, matches);
        check(added.Count==2 && added[0].ExecutablePath==path && SoftwareMatching.AddReliable(settings,matches).Count==0,
            "reliable associations preserve program locations and do not duplicate");
        BindingManagement.Apply(settings,[added[0]],apps,[],BindingAction.Unlink,DateTimeOffset.UtcNow);
        var moved = app with { Id="new registration" };
        var second = app with { Id="other", ExecutablePath=@"D:\Editor\Editor.exe" };
        var rediscovered = SoftwareMatching.Discover(settings,[moved,second],source);
        check(!rediscovered[0].Preselected && rediscovered[1].Preselected, "unlinked path remains manual across registration changes, independent second copy is eligible");
        check(SoftwareMatching.Add(settings,[(moved,"example/editor")]).Count==1, "explicit rebind is still allowed");

        var setup = new Asset(1,"Editor-2.0.0-x64-setup.exe",10,"",null);
        var portable = new Asset(2,"Editor-portable-x64.zip",10,"",null);
        var other = new Asset(3,"Editor-arm64-setup.exe",10,"",null);
        var bare = new Asset(4,"Editor-x64.exe",10,"",null);
        var release = new Release(1,"example/editor","v2.0.0","","",false,DateTimeOffset.UtcNow,"",[other, bare, portable, setup]);
        var update = new UpdateCandidate(app,added[0],release,setup);
        const Architecture host = Architecture.X64;
        check(ManagedUpdateRules.Recommend(update, null,host)==setup,"batch selects native setup before bare executable");
        check(ManagedUpdateRules.Recommend(update with {App=app with{Portable=true}}, null,host)==portable,"portable replacement prefers the portable archive");
        check(!ManagedUpdateRules.Supported(setup,true,host) && !ManagedUpdateRules.Supported(other,false,host)
            && !ManagedUpdateRules.Supported(portable,false,host),"no installer as portable or incompatible attachment as installer");
        check(!ManagedUpdateRules.Supported(bare with{Name="Editor-linux-x64.zip"},true,host)
            && !ManagedUpdateRules.Supported(bare with{Name="Editor-portable.exe"},false,host),"foreign payloads and portable installer mismatches are excluded");
        check(ManagedUpdateRules.Recommend(update with{PublicPageOnly=true},null,host)==null,"page-only releases do not launch");
        update.Binding.AssetPattern="enterprise";
        check(ManagedUpdateRules.Recommend(update,null,host)==null,"batch respects explicit attachment filters");
        check(ManagedUpdateRules.ShouldReopen(path,path.ToLowerInvariant(),false),"previously running executable reopens only at the same location");
        check(!ManagedUpdateRules.ShouldReopen("",path,false) && !ManagedUpdateRules.ShouldReopen(path,path,true)
            && !ManagedUpdateRules.ShouldReopen(path,second.ExecutablePath,false),"inactive, self-restarted and alternate paths are not launched");
        const string msi = @"C:\Download Folder\App 2.0.msi";
        var managedMsi = MainWindow.BoundInstallerStart(msi,true);
        check(managedMsi.FileName == Path.Combine(Environment.SystemDirectory, "msiexec.exe")
            && managedMsi.ArgumentList.SequenceEqual(["/i",msi,"/passive","/norestart"]),
            "managed MSI uses system installer with progress, a single file argument, and no automatic reboot");
        check(MainWindow.BoundInstallerStart(msi,false).FileName == msi && MainWindow.BoundInstallerStart(path,true).ArgumentList.Count == 0,
            "manual installs and third party executables receive no speculative switches");
    }
}
