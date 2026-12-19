using System.Diagnostics;

namespace Gitstar.Desktop;

public partial class MainWindow
{
    private Func<ProcessStartInfo, Process?> batchConsentSmoke = _ =>
        throw new IOException("隔离测试禁止请求真实管理员权限。");

    private async Task<(UpdateJob[] Queue, BatchInstallTarget[] Files)> PrepareBatchInstallers(
        UpdateJob[] jobs, string root, string account, Operation operation, CancellationToken ct)
    {
        var standard = new List<UpdateJob>();
        var system = new List<UpdateJob>();
        var files = new List<BatchInstallTarget>();
        var installers = jobs.Count(j => !j.Card.Update!.App.Portable);
        var index = 0;
        foreach (var job in jobs)
        {
            ct.ThrowIfCancellationRequested();
            if (account != PackagesKey || quitting || exit) throw new OperationCanceledException(ct);
            var card = job.Card;
            var update = card.Update!;
            if (update.App.Portable) { standard.Add(job); continue; }
            var item = job.Pending;
            model.Status = $"准备安装包 {++index}/{installers} · {card.Title}";
            try
            {
                if (card.Transfer.Active || pendingInstallationBusy.Contains(item?.Id ?? ""))
                    throw new IOException("软件正在处理。");
                if (item == null)
                {
                    if (!updates.Any(u => TransferFor(u) == card.Transfer && u.Release.Tag == card.Release.Tag
                        && u.Release.Assets.Contains(job.Asset!))) throw new IOException("版本或关联已变化，已跳过。");
                    await DownloadCard(card, prepared:new(card.Release, [job.Asset!], root, false) { Managed = true },
                        batchToken:ct, collectForBatch:download => item = download);
                    ct.ThrowIfCancellationRequested();
                    if (item == null) throw new IOException(card.Transfer.Detail.Length > 0 ? card.Transfer.Detail : "下载未完成。");
                }
                if (!pendingInstallations.Any(p => p.Id == item.Id && p.Package == item.Package)
                    || !SupportsManagedPackage(item) || account != PackagesKey || exit || quitting)
                    throw new IOException("待办或安装包已变化，请重新核对。");

                var package = item.Package;
                var target = await Task.Run(async () =>
                {
                    await ManagedPackageFiles.Verify(package, ct);
                    var installer = SilentInstaller.Prepare(package.Path);
                    return BatchInstallScope.NeedsAdministrator(update.App, installer, package.Path)
                        ? new BatchInstallTarget(item.Id, package, installer.Engine, settings.CreateDesktopShortcut) : null;
                }, ct);
                if (target == null) standard.Add(job with { Pending=item });
                else
                {
                    if (files.Any(f => f.PendingId == item.Id)) throw new IOException("待办已列入本批更新。");
                    files.Add(target);
                    system.Add(job with { Pending=item, UseBatchPermission=true });
                }
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                operation.Results.Add($"待处理：{card.Title} · {update.TargetVersion} · {error.Message}");
                if (item != null && account == PackagesKey && pendingInstallations.Any(p => p.Id == item.Id))
                {
                    pendingInstallationMessages[item.Id] = error.Message;
                    RefreshPendingInstallationRows();
                }
            }
        }
        // Keep privileged work contiguous, with no waiting for the network between packages.
        return ([..system, ..standard], files.ToArray());
    }
}
