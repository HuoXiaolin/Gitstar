using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Gitstar.Desktop;

public partial class MainWindow
{
    private Action<string>? managedRestartSmoke;
    private Func<string, bool>? managedRunningSmoke;
    private const string ManagedUpdateNotice = "请先保存工作。Gitstar 会尝试正常关闭软件，更新后只重开原先运行的主程序。MSI 自动安装并显示进度，EXE 向导和系统授权仍需按提示操作。";

    internal static ProcessStartInfo BoundInstallerStart(string file, bool managed)
    {
        if (!managed || !file.EndsWith(".msi", StringComparison.OrdinalIgnoreCase))
            return new(file) { UseShellExecute = true };
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "msiexec.exe")) { UseShellExecute = true };
        start.ArgumentList.Add("/i");
        start.ArgumentList.Add(Path.GetFullPath(file));
        start.ArgumentList.Add("/passive");
        start.ArgumentList.Add("/norestart");
        return start;
    }

    private PendingInstallation? PendingForUpdate(Card card) => pendingInstallations.LastOrDefault(item =>
        item.NewInstall == null && PackageRules.SameRelease(item.Package, card.Release)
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

    private async Task ApplyManagedUpdate(PendingInstallation item, Card card, bool keepBackup, CancellationToken ct)
    {
        var update = card.Update!;
        var binding = update.Binding;
        var account = PackagesKey;
        var file = item.Package.Path;
        var program = binding.ExecutablePath.Length > 0 ? binding.ExecutablePath : update.App.ExecutablePath;
        var state = card.Transfer;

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
                || program.Length > 0 && !program.Equals(current.ExecutablePath, StringComparison.OrdinalIgnoreCase))
                throw new IOException("无法确认原程序位置或新版版本号，请先核对软件。");
        }

        ValidateTarget();
        if (!SupportsManagedPackage(item)) throw new IOException("请手动选择与当前软件匹配的 Windows 安装包或便携文件。");
        if (program.Equals(Environment.ProcessPath, StringComparison.OrdinalIgnoreCase))
            throw new IOException("请从「设置 → 关于」更新正在运行的 Gitstar。");
        if (program.Equals(file, StringComparison.OrdinalIgnoreCase))
            throw new IOException("安装包与主程序位于同一路径，请更换下载目录。");
        var attachment = card.Release.Assets.FirstOrDefault(asset => asset.Name == item.Package.AssetName);
        if (attachment?.Digest is {Length: > 0} digest && !digest.Equals("sha256:" + item.Package.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new IOException("发布附件已变化，请重新下载。");

        state.Stage("准备更新");
        PortableReplacementPlan? plan = null;
        if (update.App.Portable)
        {
            var extracted = file.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
                ? await Task.Run(() => WindowsServices.ExtractPortable(file), ct) : null;
            plan = await Task.Run(() => PortableReplacement.Prepare(program, file, extracted, allowLockedTargets:true), ct);
            if (!await PackageFiles.Matches(item.Package, ct)) throw new IOException("便携文件已变化，请重新下载。");
        }
        ValidateTarget();
        state.Stage("检查运行状态");
        var wasRunning = false;
        if (program.Length > 0)
        {
            var paths = plan != null ? PortableProcessControl.Paths(plan)
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Path.GetFullPath(program) };
            wasRunning = smokeMode ? managedRunningSmoke?.Invoke(program) == true
                : await PortableProcessControl.CloseForUpdate(program, paths, ct) == true;
        }
        ValidateTarget();
        if (plan == null)
        {
            // Closing an app may take several seconds. Recheck the installer immediately before launch.
            if (!await PackageFiles.Matches(item.Package, ct)) throw new IOException("安装包已被修改，请重新下载。");
            ValidateTarget();
            await RunBoundInstaller(card, settings.Account, ct, item, wasRunning ? program : "");
            return;
        }

        state.Stage("替换程序中");
        var result = await PortableProcessControl.ReplaceWhenReleased(plan, keepBackup, false, ct,
            (done, total) => Dispatcher.Invoke(() => state.Label = $"正在替换 {done}/{total}"),
            name => Dispatcher.Invoke(() => state.Label = $"等待 {name} 解除占用"));
        if (result.Backup != null) currentOperation.Value?.Results.Add("备份：" + result.Backup);
        if (wasRunning) await ReopenUpdatedProgram(program, plan.Program, ct);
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
