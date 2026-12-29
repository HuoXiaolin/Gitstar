using System.Security.Cryptography;
using System.Reflection.PortableExecutable;
using System.Windows;
using System.Windows.Controls;

namespace Gitstar.Desktop;

public partial class MainWindow
{
    // This small simulated NSIS package is inspected only. Smoke mode intercepts the actual installation.
    internal static byte[] SilentPackageFixture()
    {
        using var stream = File.OpenRead(Path.Combine(Environment.SystemDirectory, "where.exe"));
        using var pe = new PEReader(stream, PEStreamOptions.LeaveOpen);
        var offset = pe.PEHeaders.SectionHeaders.Max(s => s.PointerToRawData + s.SizeOfRawData);
        var bytes = new byte[offset + 64];
        stream.Position = 0;
        stream.ReadExactly(bytes.AsSpan(0, offset));
        BitConverter.TryWriteBytes(bytes.AsSpan(offset + 4), 0xDEADBEEFu);
        "NullsoftInst"u8.CopyTo(bytes.AsSpan(offset + 8));
        BitConverter.TryWriteBytes(bytes.AsSpan(offset + 20), 32);
        BitConverter.TryWriteBytes(bytes.AsSpan(offset + 24), 64);
        return bytes;
    }

    private async Task ManagedUpdatesSmoke(string path)
    {
        if (!smokeMode) throw new InvalidOperationException("Requires isolated storage");
        var bytes = SilentPackageFixture();
        var digest = "sha256:" + Convert.ToHexString(SHA256.HashData(bytes));
        var transport = new BulkSmokeTransport(bytes) { MockSources = true };
        api.Dispose();
        api = new(settings, transport);
        settings.DownloadFolder = Path.Combine(store.Root, "packages");
        Directory.CreateDirectory(settings.DownloadFolder);
        settings.Bindings = [];
        settings.DeleteInstalledPackages = false;
        installed = []; releases = []; packages = []; pendingInstallations = []; installedFresh = true;
        InstalledApp Fixture(string name, bool portable, bool machine = false)
        {
            var root = Path.Combine(store.Root, "apps", name);
            Directory.CreateDirectory(root);
            var exe = Path.Combine(root, name + ".exe");
            File.WriteAllBytes(exe, [..bytes, 1]);
            var app = new InstalledApp(machine ? "LocalMachine/Registry64/" + name : name, name, "1.0.0", root, portable, ExecutablePath:exe, VersionSource:"程序产品版本");
            var repo = "example/" + name;
            installed.Add(app);
            settings.Bindings.Add(new() { AppId=app.Id, Repository=repo, ExecutablePath=exe });
            var id = installed.Count;
            var asset = new Asset(id, name + (portable ? "-portable-x64.exe" : "-x64-setup.exe"),
                bytes.Length, $"https://api.github.com/repos/{repo}/releases/assets/{id}", digest);
            releases.Add(new(id, repo, "v2.0.0", name, "", false, DateTimeOffset.UtcNow, "", [asset]));
            return app;
        }
        var editor = Fixture("Editor", false);
        var sync = Fixture("Sync", true);
        var skip = Fixture("Skipped", false);
        var launches = 0;
        var restarts = new List<string>();
        var runningChecks = new List<string>();
        managedRunningSmoke = exe => { runningChecks.Add(exe); return exe == editor.ExecutablePath; };
        managedRestartSmoke = exe => restarts.Add(exe);
        newInstallLaunchSmoke = (file, _) =>
        {
            if (Path.GetFileName(file) != "Editor-x64-setup.exe") throw new IOException("Unexpected installer");
            launches++;
            return Task.CompletedTask;
        };
        matchedScanSmoke = _ => Task.FromResult(installed.Select(app =>
            app.Id == editor.Id && launches > 0 || app.Id == sync.Id && new FileInfo(app.ExecutablePath).Length == bytes.Length
                ? app with { Version = "2.0.0" } : app).ToList());
        PlanUpdates();
        Page(true);
        var cached = model.Cards.Single(c => c.Title == editor.Name);
        var asset = cached.Release.Assets.Single();
        var file = Path.Combine(settings.DownloadFolder, asset.Name);
        File.WriteAllBytes(file, bytes);
        await RecordPackage(cached.Release, asset, file, settings.DownloadFolder, CancellationToken.None);
        AddPendingInstallation(cached, cached.Release, file);
        OpenDownloadDecisionList();
        if (pendingUpdateSelected?.IsEnabled != true || !settings.ManageLocalUpdates) throw new IOException("Missing managed update default");
        var pendingForm = downloadDecisions!;
        await Dispatcher.InvokeAsync(() => {}, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        Capture(pendingForm, Path.ChangeExtension(path, ".pending.png"));
        pendingForm.Close();
        var jobs = model.Cards.OrderBy(c => c.Update!.App.Id == skip.Id).Select(c => PrepareJob(c, PendingForUpdate(c))).ToArray();
        if (jobs.Length != 3 || jobs.Any(j=>j.Problem.Length > 0) || jobs.Count(j=>j.Pending!=null)!=1)
            throw new IOException("Unexpected preflight: " + string.Join(",", jobs.Select(j=>j.Card.Title + j.Problem)));
        await ManagedUpdateDialog(this, jobs, form =>
        {
            var rows = form.Fields.Children.OfType<CheckBox>().Where(c => c.Content is StackPanel).ToList();
            rows.Last().IsChecked = false;
            rows.Last().RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
            Capture(form, path);
            var start = form.Buttons.Children.OfType<Button>().SingleOrDefault(b=>Equals(b.Content, "更新所选（2）"));
            if (start == null) { form.Close(); return; }
            start.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        });
        var passed = transport.Sources == 0 && launches == 1 && restarts.SequenceEqual([editor.ExecutablePath]) && transport.Requests == 1
            && runningChecks.Count == 2 && runningChecks.Contains(sync.ExecutablePath) && File.Exists(file)
            && File.ReadAllBytes(sync.ExecutablePath).SequenceEqual(bytes) && pendingInstallations.Count == 0
            && model.Cards.Count == 1 && model.Cards.Single().Title == skip.Name && taskCoordinator.Count == 0;
        var shortcut = Path.Combine(ShortcutFolder, "Editor.lnk");
        if (!File.Exists(shortcut) || WindowsServices.SoftwareInputPath(shortcut) != editor.ExecutablePath ||
            WindowsServices.EnsureDesktopShortcut(editor with { Name="Other name" }, ShortcutFolder,"") ||
            WindowsServices.EnsureDesktopShortcut(skip with { Name="Editor" }, ShortcutFolder,"") ||
            WindowsServices.SoftwareInputPath(Path.Combine(ShortcutFolder,"Sync.lnk")) != sync.ExecutablePath) throw new IOException("Desktop shortcut regression");
        settings.CreateDesktopShortcut = false;
        settings.DownloadSourceByDefault = true;
        var batchRequests = transport.Requests;
        var batchRestarts = restarts.ToArray();
        var remaining = model.Cards.Single();
        var failedClose = false;
        managedRunningSmoke = _ => { failedClose = true; throw new IOException("测试软件未退出"); };
        await RunManagedBatch([PrepareJob(remaining)], settings.DownloadFolder, false);
        var failed = pendingInstallations.Single();
        if (settings.DownloadSelections.Any(p=>p.Repository == failed.Package.Repository))
            throw new IOException("Failed install changed the update preference");
        var retryable = failedClose && launches == 1 && restarts.Count == 1 && File.Exists(failed.Package.Path)
            && pendingInstallationMessages[failed.Id] == "测试软件未退出" && !remaining.Transfer.Active;
        var retryRequests = transport.Requests;
        managedRunningSmoke = _ => false;
        newInstallLaunchSmoke = (_,_) => { launches++; return Task.CompletedTask; };
        matchedScanSmoke = _ => Task.FromResult(installed.Select(app =>
            app.Id == skip.Id && launches == 2 ? app with {Version="2.0.0"} : app).ToList());
        await ManagedUpdateDialog(this, [PrepareJob(remaining, failed)], form =>
        {
            var start = form.Buttons.Children.OfType<Button>().Single(b=>Equals(b.Content, "开始更新"));
            start.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        });
        var retried = store.Get("settings",new Settings()).DownloadSelections.Any(p=>p.Repository == failed.Package.Repository &&
            p.Purpose == DownloadPurpose.Install && p.FileNames.Single() == failed.Package.AssetName) && transport.Requests == retryRequests && launches == 2 && restarts.Count == 1
            && pendingInstallations.Count == 0 && model.Cards.Count == 0;

        if (File.Exists(Path.Combine(ShortcutFolder,skip.Name+".lnk")) || !File.Exists(shortcut))
            throw new IOException("Desktop shortcut opt-out failed");
        var runningPortable = Fixture("RunningPortable", true);
        managedRunningSmoke = exe => exe == runningPortable.ExecutablePath;
        matchedScanSmoke = _ => Task.FromResult(installed.Select(app =>
            app.Id == runningPortable.Id && new FileInfo(app.ExecutablePath).Length == bytes.Length
                ? app with { Version = "2.0.0" } : app).ToList());
        PlanUpdates();
        Display();
        var single = model.Cards.Single();
        var defaultOn = false;
        _ = Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ApplicationIdle, new Action(() =>
        {
            var chooser = OwnedWindows.OfType<Form>().Single(f => f.IsVisible);
            var start = chooser.Buttons.Children.OfType<Button>().SingleOrDefault(b => Equals(b.Content, "下载并替换"));
            defaultOn = start?.IsEnabled == true;
            Capture(chooser, Path.ChangeExtension(path, ".single.png"));
            if (defaultOn) start!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            else chooser.Close();
        }));
        await DownloadCard(single);
        var singleVerified = !File.Exists(Path.Combine(ShortcutFolder,"RunningPortable.lnk")) && File.Exists(SourceArchive.Target(settings.DownloadFolder, single.Release, false)) && defaultOn && restarts.SequenceEqual([editor.ExecutablePath, runningPortable.ExecutablePath])
            && pendingInstallations.Count == 0 && model.Cards.Count == 0 && taskCoordinator.Count == 0;
        // Unknown EXEs must not close a running application or silently fall back to a wizard.
        var unsupported = Fixture("Unknown", false);
        var unrecognizedBytes = File.ReadAllBytes(Path.Combine(Environment.SystemDirectory, "where.exe"));
        var originalRelease = releases.Last();
        var unknownAsset = originalRelease.Assets.Single() with
        {
            Size=unrecognizedBytes.Length, Digest="sha256:" + Convert.ToHexString(SHA256.HashData(unrecognizedBytes))
        };
        releases[^1] = originalRelease with {Assets=[unknownAsset]};
        PlanUpdates();
        Display();
        var unknownCard = model.Cards.Single(c=>c.Update!.App.Id==unsupported.Id);
        var unknownFile = Path.Combine(settings.DownloadFolder, unknownAsset.Name);
        File.WriteAllBytes(unknownFile, unrecognizedBytes);
        await RecordPackage(unknownCard.Release, unknownAsset, unknownFile, settings.DownloadFolder, CancellationToken.None);
        var unknownItem = AddPendingInstallation(unknownCard, unknownCard.Release, unknownFile);
        var closeAttempted = false;
        managedRunningSmoke = _ => { closeAttempted=true; return true; };
        await RunManagedBatch([PrepareJob(unknownCard, unknownItem)], settings.DownloadFolder, false);
        var unknownSkipped = !closeAttempted && launches==2 && pendingInstallations.Any(p=>p.Id==unknownItem.Id)
            && pendingInstallationMessages.GetValueOrDefault(unknownItem.Id)?.Contains("静默安装") == true && File.Exists(unknownFile);
        passed &= retryable && retried && singleVerified && unknownSkipped;
        var firstMachine = Fixture("MachineOne", false, true);
        var secondMachine = Fixture("MachineTwo", false, true);
        var ordinary = Fixture("UserOnly", false);
        PlanUpdates();
        Display();
        var prompts = 0;
        var normalInstalls = 0;
        var inspected = new List<string>();
        batchConsentSmoke = start =>
        {
            if (start.Verb != "runas" || start.ArgumentList.Count != 4 || start.ArgumentList[0] != BatchInstallProtocol.Command)
                throw new IOException("Incorrect batch authorization");
            prompts++;
            throw new System.ComponentModel.Win32Exception(1223);
        };
        managedRunningSmoke = exe => { inspected.Add(exe); return false; };
        newInstallLaunchSmoke = (file, _) =>
        {
            if (Path.GetFileName(file) != "UserOnly-x64-setup.exe") throw new IOException("Unexpected install after denied consent");
            normalInstalls++;
            return Task.CompletedTask;
        };
        matchedScanSmoke = _ => Task.FromResult(installed.Select(app =>
            app.Id == ordinary.Id && normalInstalls > 0 ? app with {Version="2.0.0"} : app).ToList());
        var mixed = new[] { firstMachine, ordinary, secondMachine }.Select(app =>
            PrepareJob(model.Cards.Single(c=>c.Update!.App.Id==app.Id))).ToArray();
        await ManagedUpdateDialog(this, mixed, form =>
        {
            var option = form.Fields.Children.OfType<CheckBox>().Single(c=>c.Content is string text && text.Contains("管理员权限"));
            if (!option.IsEnabled || option.IsChecked != true) { form.Close(); return; }
            var start = form.Buttons.Children.OfType<Button>().Single(b=>Equals(b.Content,"更新所选（3）"));
            start.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        });
        var denied = pendingInstallations.Where(p=>p.App.Id==firstMachine.Id || p.App.Id==secondMachine.Id).ToArray();
        var deniedOnce = prompts == 1 && normalInstalls == 1 && inspected.SequenceEqual([ordinary.ExecutablePath])
            && denied.Length == 2 && denied.All(i=>File.Exists(i.Package.Path)
                && pendingInstallationMessages.GetValueOrDefault(i.Id)?.Contains("取消本批管理员授权") == true);
        passed &= deniedOnce;

        // The build is not known when the batch is queued. A scan discovers it before
        // verification and the final summary must use that build, not the old release tag.
        const string bundledVersion = "2.0.0-beta.20261214.1";
        var bundled = Fixture("Bundled", false);
        PlanUpdates();
        Display();
        var bundledCard = model.Cards.Single(c => c.Update!.App.Id == bundled.Id);
        var bundledLaunches = 0;
        managedRunningSmoke = _ => false;
        newInstallLaunchSmoke = (installer, _) =>
        {
            var package = packages.Single(p => p.Path == installer);
            var proof = InstallerBuild.FromMetadata(package,bundledCard.Release.Assets.Single().Id,bundledVersion,bundledVersion);
            RememberInstallerBuilds([proof ?? throw new IOException("Missing test build")]);
            bundledLaunches++;
            return Task.CompletedTask;
        };
        matchedScanSmoke = _ => Task.FromResult(installed.Select(app =>
            app.Id == bundled.Id && bundledLaunches > 0 ? app with {Version=bundledVersion} : app).ToList());
        await RunManagedBatch([PrepareJob(bundledCard)],settings.DownloadFolder,false);
        var bundledVerified = bundledLaunches == 1 && !pendingInstallations.Any(p => p.App.Id == bundled.Id)
            && !updates.Any(u => u.App.Id == bundled.Id)
            && operations.Any(o => o.Kind == "批量更新" && o.Results.Contains($"成功：{bundled.Name} · {bundledVersion}"));
        passed &= bundledVerified;
        File.WriteAllText(Path.ChangeExtension(path, ".managed.json"), JsonSerializer.Serialize(new {
            prompts, deniedOnce, normalInstalls, inspected, bundledVerified,
            passed, launches, restarts, runningChecks, batchRequests, batchRestarts, retryable, retried, singleVerified, unknownSkipped,
            transport.Requests, Pending=pendingInstallations.Count,
            Remaining=model.Cards.Select(c=>c.Title), Operations=operations.Select(o=>new{o.Kind,o.State,o.Results}),
            RealNetwork=false, RealInstaller=false
        }));
        if (!passed) throw new IOException("Managed update lifecycle failed");
    }
}
