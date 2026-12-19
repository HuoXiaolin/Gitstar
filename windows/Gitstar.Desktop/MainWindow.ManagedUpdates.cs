using System.Runtime.InteropServices;

namespace Gitstar.Desktop;

public partial class MainWindow
{
    private Action<string>? managedRestartSmoke;
    private Func<string, bool>? managedRunningSmoke;
    private const string ManagedUpdateNotice = "请先保存工作。更新会关闭目标软件，6 秒后仍未退出的进程将被结束。后台静默安装或替换后，只重开原先运行的程序。无法识别的安装包会保留待办。";

    private PendingInstallation? PendingForUpdate(Card card) => pendingInstallations.LastOrDefault(item =>
        item.NewInstall == null && PackageRules.SameRelease(item.Package, card.Release)
        && !card.Release.Assets.Any(a => a.Name.Equals(item.Package.AssetName, StringComparison.OrdinalIgnoreCase)
            && a.Digest is {Length:>0} && !PackageRules.MatchesAttachment(item.Package, card.Release, a))
        && PendingInstallationRules.CurrentBinding(item, settings.Bindings, installed) == card.Update?.Binding);

    private static bool SupportsManagedPackage(PendingInstallation item) =>
        item.NewInstall == null && ManagedUpdateRules.Supported(new(0, item.Package.AssetName, item.Package.Size, "", ""),
            item.App.Portable, RuntimeInformation.OSArchitecture);

    private async Task<bool> ReopenUpdatedProgram(string runningProgram, string verifiedProgram, CancellationToken ct)
    {
        if (exit || quitting || runningProgram.Length == 0) return false;
        var running = await Task.Run(() => PortableProcessControl.IsRunning(runningProgram), ct);
        ct.ThrowIfCancellationRequested();
        if (exit || quitting || !ManagedUpdateRules.ShouldReopen(runningProgram, verifiedProgram, running)) return false;
        if (smokeMode) managedRestartSmoke?.Invoke(runningProgram);
        else PortableProcessControl.Start(runningProgram);
        return true;
    }

    private async Task ApplyManagedUpdate(PendingInstallation item, Card card, bool keepBackup, CancellationToken ct,
        BatchInstallSession? session)
    {
        var update = card.Update!;
        var binding = update.Binding;
        var account = PackagesKey;
        var file = item.Package.Path;
        var program = binding.ExecutablePath.Length > 0 ? binding.ExecutablePath : update.App.ExecutablePath;
        var state = card.Transfer;
        var entries = WindowsServices.UpdatePrograms(update.App, program);

        void ValidateTarget()
        {
            ct.ThrowIfCancellationRequested();
            if (exit || quitting || account != PackagesKey) throw new OperationCanceledException(ct);
            if (!pendingInstallations.Any(entry => entry.Id == item.Id && entry.Package == item.Package)
                || PendingInstallationRules.CurrentBinding(item, settings.Bindings, installed) != binding
                || !binding.Enabled(DateTimeOffset.UtcNow) || binding.IgnoredTag == item.Package.Tag
                || FollowLists.IsRemoved(settings, binding.Repository))
                throw new IOException("软件关联、待办或检查状态已变化，已停止自动更新。");
            var current = PendingInstallationRules.CurrentApp(item, settings.Bindings, installed);
            if (current == null || current.Portable != item.App.Portable || current.VersionNeedsReview
                || InstallerVersionRules.Compare(item.TargetVersion, current.Version, item.Package.Prerelease) is not > 0
                || program.Length > 0 && !program.Equals(current.ExecutablePath, StringComparison.OrdinalIgnoreCase)
                || program.Length == 0 && !entries.SetEquals(current.ComponentPaths))
                throw new IOException("无法确认原程序位置或新版版本号，请先核对软件。");
        }

        ValidateTarget();
        if (!SupportsManagedPackage(item)) throw new IOException("请手动选择与当前软件匹配的 Windows 安装包或便携文件。");
        if (Environment.ProcessPath is { } self && entries.Contains(self))
            throw new IOException("请从「设置 → 关于」更新正在运行的 Gitstar。");
        if (entries.Contains(file))
            throw new IOException("安装包与主程序位于同一路径，请更换下载目录。");
        var attachment = card.Release.Assets.FirstOrDefault(asset => asset.Name == item.Package.AssetName);
        if (attachment?.Digest is {Length: > 0} digest && !digest.Equals("sha256:" + item.Package.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new IOException("发布附件已变化，请重新下载。");

        state.Stage("准备更新");
        PortableReplacementPlan? plan = null;
        SilentInstaller? installer = null;
        if (update.App.Portable)
        {
            var extracted = file.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
                ? await Task.Run(() => WindowsServices.ExtractPortable(file), ct) : null;
            plan = await Task.Run(() => PortableReplacement.Prepare(program, file, extracted, allowLockedTargets:true), ct);
            if (!await PackageFiles.Matches(item.Package, ct)) throw new IOException("便携文件已变化，请重新下载。");
        }
        else
        {
            state.Stage("识别静默安装方式");
            installer = await Task.Run(() => SilentInstaller.Prepare(file, settings.CreateDesktopShortcut), ct);
        }
        var paths = plan != null ? PortableProcessControl.Paths(plan) :
            await Task.Run(() => WindowsServices.UpdateProcessPaths(update.App, entries), ct);
        ValidateTarget();
        // Consent and the worker's independent package checks must finish before closing the application.
        if (session != null) model.Status = state.Detail = "正在核对本批管理员授权和安装包 · " + card.Title;
        await using var authorized = session == null ? null : await session.Stage(item.Id, item.Package,
            installer?.Engine ?? throw new IOException("便携替换不使用管理员安装进程。"), ct);
        ValidateTarget();
        state.Stage("检查并关闭运行中的软件");
        var reopen = smokeMode ? entries.Where(exe => managedRunningSmoke?.Invoke(exe) == true).ToArray()
            : await PortableProcessControl.CloseManagedPrograms(entries, paths, ct);
        ValidateTarget();
        if (plan == null)
        {
            // Closing an app may take several seconds. Recheck the installer immediately before launch.
            if (!await PackageFiles.Matches(item.Package, ct)) throw new IOException("安装包已被修改，请重新下载。");
            ValidateTarget();
            await RunBoundInstaller(card, settings.Account, ct, item, installer ?? throw new IOException("未识别静默安装方式。"), reopen, authorized);
            return;
        }

        state.Stage("替换程序中");
        var result = await PortableProcessControl.ReplaceWhenReleased(plan, keepBackup, false, ct,
            (done, total) => Dispatcher.Invoke(() => state.Label = $"正在替换 {done}/{total}"),
            name => Dispatcher.Invoke(() => state.Label = $"等待 {name} 解除占用"));
        MarkPackageApplied(item, automatic:true);
        if (result.Backup != null) currentOperation.Value?.Results.Add("备份：" + result.Backup);
        if (reopen.Length > 0) await ReopenUpdatedProgram(program, plan.Program, ct);
        await ScanMatchedAsync(ct, afterChange:true);
        PlanUpdates();
        Display();
        if (PendingInstallationRules.Installed(ResolvePendingTarget(item), settings.Bindings, installed, installedFresh))
        {
            FinishVerifiedUpdate(state);
            model.Status = state.Detail = card.Title + " 已替换并核对版本。";
            await CleanupInstalledPackages(file, prompt:false);
        }
        else
        {
            state.Finish("重新检测版本", true);
            model.Status = pendingInstallationMessages[item.Id] = state.Detail = "文件已替换，尚未确认达到目标版本，请重新检测。";
        }
    }
}
