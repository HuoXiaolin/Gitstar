using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;

namespace Gitstar.Desktop;

public partial class MainWindow
{
    private async Task ManagedUpdatesSmoke(string path)
    {
        if (!smokeMode) throw new InvalidOperationException("Requires isolated storage");
        var bytes = File.ReadAllBytes(Path.Combine(Environment.SystemDirectory, "where.exe"));
        var digest = "sha256:" + Convert.ToHexString(SHA256.HashData(bytes));
        var transport = new BulkSmokeTransport(bytes);
        api.Dispose();
        api = new(settings, transport);
        settings.DownloadFolder = Path.Combine(store.Root, "packages");
        Directory.CreateDirectory(settings.DownloadFolder);
        settings.Bindings = [];
        settings.DeleteInstalledPackages = false;
        installed = []; releases = []; packages = []; pendingInstallations = []; installedFresh = true;
        InstalledApp Fixture(string name, bool portable)
        {
            var root = Path.Combine(store.Root, "apps", name);
            Directory.CreateDirectory(root);
            var exe = Path.Combine(root, name + ".exe");
            File.WriteAllBytes(exe, [..bytes, 1]);
            var app = new InstalledApp(name, name, "1.0.0", root, portable, ExecutablePath:exe, VersionSource:"程序产品版本");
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
        var passed = launches == 1 && restarts.SequenceEqual([editor.ExecutablePath]) && transport.Requests == 1
            && runningChecks.Count == 2 && runningChecks.Contains(sync.ExecutablePath) && File.Exists(file)
            && File.ReadAllBytes(sync.ExecutablePath).SequenceEqual(bytes) && pendingInstallations.Count == 0
            && model.Cards.Count == 1 && model.Cards.Single().Title == skip.Name && taskCoordinator.Count == 0;
        var batchRequests = transport.Requests;
        var batchRestarts = restarts.ToArray();
        var remaining = model.Cards.Single();
        var failedClose = false;
        managedRunningSmoke = _ => { failedClose = true; throw new IOException("测试软件未退出"); };
        await RunManagedBatch([PrepareJob(remaining)], settings.DownloadFolder, false);
        var failed = pendingInstallations.Single();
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
        var retried = transport.Requests == retryRequests && launches == 2 && restarts.Count == 1
            && pendingInstallations.Count == 0 && model.Cards.Count == 0;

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
        var singleVerified = defaultOn && restarts.SequenceEqual([editor.ExecutablePath, runningPortable.ExecutablePath])
            && pendingInstallations.Count == 0 && model.Cards.Count == 0 && taskCoordinator.Count == 0;
        passed &= retryable && retried && singleVerified;
        File.WriteAllText(Path.ChangeExtension(path, ".managed.json"), JsonSerializer.Serialize(new {
            passed, launches, restarts, runningChecks, batchRequests, batchRestarts, retryable, retried, singleVerified,
            transport.Requests, Pending=pendingInstallations.Count,
            Remaining=model.Cards.Select(c=>c.Title), Operations=operations.Select(o=>new{o.Kind,o.State,o.Results}),
            RealNetwork=false, RealInstaller=false
        }));
        if (!passed) throw new IOException("Managed update lifecycle failed");
    }
}
