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
        check(settings.CreateDesktopShortcut && new Settings().CreateDesktopShortcut, "desktop shortcuts default on for old and new profiles");
        settings.CreateDesktopShortcut = false;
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
        check(!saved.CreateDesktopShortcut, "desktop shortcut opt-out survives reload");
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
        var managedMsi = SilentInstaller.Prepare(msi).Start;
        check(managedMsi.FileName == Path.Combine(Environment.SystemDirectory, "msiexec.exe")
            && managedMsi.ArgumentList.SequenceEqual(["/i",msi,"/quiet","/norestart"]),
            "MSI uses unattended installation without progress UI or automatic restart");
        var root = Directory.CreateTempSubdirectory("Gitstar-silent-");
        try
        {
            var file = Path.Combine(root.FullName, "App-x64-setup.exe");
            var bytes = MainWindow.SilentPackageFixture();
            File.WriteAllBytes(file,bytes);
            var plan = SilentInstaller.Prepare(file);
            check(plan.Engine=="NSIS" && plan.Start.FileName==file && plan.Start.ArgumentList.SequenceEqual(["/S"]),
                "NSIS uses case-sensitive silent mode with no launch option");
            bool Refused()
            {
                try { SilentInstaller.Prepare(file); return false; } catch (IOException) { return true; }
            }
            File.WriteAllBytes(file, bytes[..^1]);
            check(Refused(), "truncated installers are not launched");
            bytes[^64]=1;
            File.WriteAllBytes(file,bytes);
            check(Refused(), "NSIS uninstaller does not run as an update");
            File.Copy(Environment.ProcessPath!,file,true);
            check(Refused(), "a generic executable with setup in the filename cannot fall back to a wizard");
            var suite = Directory.CreateDirectory(Path.Combine(root.FullName,"Demo Suite")).FullName;
            var uninstaller = Path.Combine(suite,"uninstall.exe");
            var first = Path.Combine(Directory.CreateDirectory(Path.Combine(suite,"DemoDoc")).FullName,"demo-doc.exe");
            var worker = Path.Combine(Path.GetDirectoryName(first)!,"demo-render-worker.exe");
            var secondEntry = Path.Combine(Directory.CreateDirectory(Path.Combine(suite,"DemoTable")).FullName,"demo-table.exe");
            var unrelated = Path.Combine(Path.GetDirectoryName(first)!,"other-worker.exe");
            foreach (var pathToCreate in new[]{uninstaller,first,secondEntry,worker,unrelated}) File.WriteAllBytes(pathToCreate, []);
            var old = new InstalledApp("CurrentUser/Registry64/Demo Suite","Demo Suite","1.0","", RegisteredVersion:"1.0");
            var suiteApp = WindowsServices.DetectRegisteredComponents(old with {Version="2.0",RegisteredVersion="2.0"}, uninstaller,default);
            var entries = WindowsServices.UpdatePrograms(suiteApp, "");
            check(entries.SetEquals([first,secondEntry]) && suiteApp.Location==suite, "suite entry points resolved without picking an arbitrary primary executable");
            check(WindowsServices.UpdateProcessPaths(suiteApp,entries).SetEquals([first,secondEntry,worker]),
                "only verified adjacent suite workers close and helpers are not restart targets");
            check(PendingInstallationRules.ConfirmedComponents(old,suiteApp,"v2.0",false)
                && !PendingInstallationRules.ConfirmedComponents(old with{Location=@"D:\Other"},suiteApp,"v2.0",false)
                && !PendingInstallationRules.ConfirmedComponents(old,suiteApp,"v3.0",false),
                "suite completion requires the original registration, component files and expected version");
            check(WindowsServices.DetectRegisteredComponents(old with{Name="Other App"},uninstaller,default).ComponentPaths.Length==0,
                "shared or unrelated folders cannot provide automatic close targets");
        }
        finally { root.Delete(true); }
    }
}
