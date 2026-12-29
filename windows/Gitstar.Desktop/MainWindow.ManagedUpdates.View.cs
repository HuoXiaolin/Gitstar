using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;

namespace Gitstar.Desktop;

public partial class MainWindow
{
    private sealed record UpdateJob(Card Card, Asset? Asset, PendingInstallation? Pending, string Problem)
    {
        public string FileName => Pending?.Package.AssetName ?? Asset?.Name ?? "";
        public bool UseBatchPermission { get; init; }
    }

    private UpdateJob PrepareJob(Card card, PendingInstallation? pending = null)
    {
        var update = card.Update!;
        var program = update.Binding.ExecutablePath.Length > 0 ? update.Binding.ExecutablePath : update.App.ExecutablePath;
        if (card.Transfer.Active || taskCoordinator.Uses("app:" + update.App.Id))
            return new(card, null, null, "正在处理");
        if (!update.Binding.Enabled(DateTimeOffset.UtcNow) || update.Binding.IgnoredTag == card.Release.Tag
            || FollowLists.IsRemoved(settings, update.Binding.Repository))
            return new(card, null, null, "已暂停、忽略或移除，请先核对关联");
        if (program.Equals(Environment.ProcessPath, StringComparison.OrdinalIgnoreCase))
            return new(card, null, null, "请在「设置 → 关于」更新 Gitstar");
        if (update.App.Portable && program.Length == 0)
            return new(card, null, null, "请先在软件管理中指定主程序");
        if (pending != null && !unavailablePendingPackages.Contains(pending.Id))
            return new(card, null, pending, SupportsManagedPackage(pending) ? "" : "请单独处理此安装包");
        if (pending != null && FindPackageRelease(pending.Package) == null)
            return new(card, null, null, "本地文件不可用，请重新检查更新");
        var preference = DownloadSelectionRules.Find(settings, card.Repository,
            DownloadSelectionRules.Purpose(true, update.App.Portable), packages);
        var asset = ManagedUpdateRules.Recommend(update, preference, RuntimeInformation.OSArchitecture);
        return new(card, asset, null, asset != null ? "" : "未找到合适的附件，请单独选择");
    }

    private async void UpdateAll_Click(object sender, RoutedEventArgs e)
    {
        if (!localPage || quitting || exit || taskCoordinator.Uses("managed-batch")) return;
        var account = PackagesKey;
        try
        {
            if (!installedFresh)
            {
                await ScanMatchedAsync();
                if (quitting || exit || account != PackagesKey || !localPage || projectsPage || rankingsPage) return;
                PlanUpdates();
                Display();
            }
            var jobs = model.Cards.Where(card => card.Update != null).Select(card => PrepareJob(card, PendingForUpdate(card))).ToArray();
            await ManagedUpdateDialog(this, jobs);
        }
        catch (Exception error) { if (!quitting && !exit) model.Status = "更新未完成，" + error.Message; }
    }

    private Task RequestPendingUpdate(PendingInstallation item)
    {
        if (item.NewInstall != null)
            return ContinueNewInstallation(item, silent:settings.ManageLocalUpdates);
        if (!settings.ManageLocalUpdates || unavailablePendingPackages.Contains(item.Id)
            || PendingCard(item) is not { } card)
            return ContinuePendingInstallation(item);
        return ManagedUpdateDialog(downloadDecisions is { IsVisible:true } owner ? owner : this, [PrepareJob(card, item)]);
    }

    private Task RunPendingSelection()
    {
        if (downloadDecisions == null || taskCoordinator.Uses("managed-batch")) return Task.CompletedTask;
        var jobs = pendingInstallations.Where(item => item.NewInstall == null && !pendingInstallationBusy.Contains(item.Id)
                && (selectedPendingInstallations.Count == 0 || selectedPendingInstallations.Contains(item.Id)))
            .Select(item => PendingCard(item) is { } card ? PrepareJob(card, item) : null)
            .OfType<UpdateJob>().ToArray();
        return ManagedUpdateDialog(downloadDecisions, jobs);
    }

    private async Task ManagedUpdateDialog(Window owner, UpdateJob[] jobs, Action<Form>? inspect = null)
    {
        if (jobs.Length == 0) { model.Status = "当前没有可托管更新的软件。"; return; }
        var account = PackagesKey;
        var root = settings.DownloadFolder;
        var form = new Form(owner, "托管更新", 760, Math.Min(680, 360 + jobs.Length * 85));
        form.Label(ManagedUpdateNotice);
        var rows = new List<(CheckBox Check, UpdateJob Job)>();
        var all = new CheckBox { Content = "全选可更新项", IsThreeState = true, Margin = new Thickness(0, 6, 0, 6) };
        if (jobs.Length > 1) form.Fields.Children.Add(all);
        foreach (var job in jobs)
        {
            var card = job.Card;
            var details = new StackPanel();
            var title = ProjectText($"{card.Title}   {card.Version}", 14);
            title.FontWeight = FontWeights.SemiBold;
            title.TextWrapping = TextWrapping.Wrap;
            details.Children.Add(title);
            var action = card.Update!.App.Portable ? "替换" : "静默安装";
            var source = job.Pending != null ? "已下载，直接" + action : "下载后" + action;
            var label = job.Problem.Length > 0 ? job.Problem : $"{source} · {job.FileName}";
            var info = ProjectText($"{card.Repository}  ·  {label}", 12, true);
            info.TextWrapping = TextWrapping.Wrap;
            info.Margin = new Thickness(0, 4, 0, 0);
            details.Children.Add(info);
            var app = card.Update.App;
            var path = card.Update.Binding.ExecutablePath.Length > 0 ? card.Update.Binding.ExecutablePath : app.ExecutablePath;
            if (app.ComponentPaths.Length > 0) path = app.Location;
            if (path.Length == 0 || jobs.Count(other => other.Card.Title.Equals(card.Title, StringComparison.OrdinalIgnoreCase)) > 1)
            {
                var location = ProjectText(path.Length == 0 ? "未识别主程序路径，无法自动关闭或重开。" : path, 12, true);
                location.TextWrapping = TextWrapping.Wrap;
                details.Children.Add(location);
            }
            var allowed = job.Problem.Length == 0;
            var check = new CheckBox { Content = details, IsChecked = allowed, IsEnabled = allowed,
                HorizontalContentAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 10, 0, 10),
                ToolTip = card.VersionEvidence };
            System.Windows.Automation.AutomationProperties.SetName(check, card.Title + " " + label);
            form.Fields.Children.Add(check);
            rows.Add((check, job));
        }
        var includeSource = form.Check("同时下载所选版本的源码 ZIP", settings.DownloadSourceByDefault);
        var share = form.Check("本批系统级安装只申请一次管理员权限", true);
        share.Visibility = jobs.Length > 1 && jobs.Any(job => !job.Card.Update!.App.Portable)
            ? Visibility.Visible : Visibility.Collapsed;
        share.ToolTip = "先下载并校验所选安装包。仅本批需要管理员权限的安装共用授权，结束后自动释放。取消授权不影响普通更新。";
        var backup = form.Check("备份便携软件旧程序（默认不备份）");
        backup.Visibility = jobs.Any(job => job.Card.Update!.App.Portable) ? Visibility.Visible : Visibility.Collapsed;
        if (jobs is [{ Pending: { } pendingItem }])
        {
            form.Action(pendingItem.App.Portable ? "手动替换" : "仅打开安装器", () =>
            {
                form.Tag = pendingItem;
                form.Close();
                return Task.CompletedTask;
            });
        }
        form.Action("取消", () => { form.Close(); return Task.CompletedTask; }).IsCancel = true;
        var start = form.Action("更新所选", () =>
        {
            var selected = Selected();
            if (selected.Length == 0) return Task.CompletedTask;
            var conflicts = PackageRules.OriginalNameConflicts(selected.Where(job => job.Asset != null)
                .Select(job => new ReleaseDownload(job.Card.Release, job.Asset!)));
            if (conflicts.Length > 0) throw new IOException("不同附件同名，请分开更新：" + string.Join("、", conflicts));
            form.Tag = selected;
            form.Close();
            return Task.CompletedTask;
        }, true);

        UpdateJob[] Selected() => rows.Where(row => row.Check.IsEnabled && row.Check.IsChecked == true).Select(row => row.Job).ToArray();
        void SelectionChanged()
        {
            var selected = Selected();
            all.IsEnabled = rows.Any(row => row.Check.IsEnabled);
            all.IsChecked = selected.Length == 0 ? false : selected.Length == rows.Count(row => row.Check.IsEnabled) ? true : null;
            backup.IsEnabled = selected.Any(job => job.Card.Update!.App.Portable);
            share.IsEnabled = selected.Length > 1 && selected.Any(job => !job.Card.Update!.App.Portable);
            start.IsEnabled = selected.Length > 0;
            start.Content = jobs.Length == 1 ? "开始更新" : $"更新所选（{selected.Length}）";
            var pending = selected.Count(job => job.Pending != null);
            var size=PackageSize(selected.Where(j=>j.Pending==null).Sum(j=>j.Asset?.Size??0));
            form.Footnote(selected.Length == 0 ? "请选择要更新的软件。" :
                $"需下载 {selected.Length - pending} 项（{size}） · 已下载 {pending} 项" +
                (includeSource.IsChecked==true ? " + 源码 ZIP" : "") +
                (selected.Any(job => job.Asset is { Digest: null or "" }) ? "。部分附件未提供 SHA-256，只能核对下载大小。" : ""));
        }
        includeSource.Click += (_,_) => SelectionChanged();
        all.Click += (_, _) =>
        {
            var choose = rows.Any(row => row.Check.IsEnabled && row.Check.IsChecked != true);
            foreach (var row in rows.Where(row => row.Check.IsEnabled)) row.Check.IsChecked = choose;
            SelectionChanged();
        };
        foreach (var row in rows) row.Check.Click += (_, _) => SelectionChanged();
        SelectionChanged();
        if (inspect != null) form.ContentRendered += (_, _) => form.Dispatcher.BeginInvoke(() => inspect(form));
        form.ShowDialog();
        if (account != PackagesKey || exit || quitting) return;
        if (form.Tag is PendingInstallation manual)
        {
            await ContinuePendingInstallation(manual);
            return;
        }
        if (form.Tag is not UpdateJob[] chosen) return;
        if (chosen.Any(job => job.Pending == null) && !ConfirmDownloadSettings(root)) return;
        if (account != PackagesKey || exit || quitting) return;
        await RunManagedBatch(chosen, root, backup.IsChecked == true, share.IsEnabled && share.IsChecked == true, includeSource.IsChecked == true);
    }

    private async Task RunManagedBatch(UpdateJob[] jobs, string root, bool backup, bool sharePermission = true, bool? includeSource = null)
    {
        var account = PackagesKey;
        if (taskCoordinator.Uses("managed-batch")) { model.Status = "已有批量更新任务正在处理。"; return; }
        var withSource = includeSource ?? settings.DownloadSourceByDefault;
        UpdateAllButton.IsEnabled = false;
        try
        {
            await Execute("批量更新", $"{jobs.Length} 个软件", async ct =>
            {
                var parent = currentOperation.Value!;
                var verified = 0;
                RefreshPendingInstallationRows();
                var queue = jobs;
                BatchInstallTarget[] files = [];
                if (sharePermission && jobs.Length > 1 && (smokeMode || !BatchInstallScope.IsAdministrator()))
                    (queue, files) = await PrepareBatchInstallers(jobs, root, account, parent, ct);
                var sourceReleases = new List<Release>();
                await using (var session = files.Length == 0 ? null : new BatchInstallSession(files, smokeMode ? batchConsentSmoke : null))
                for (var index = 0; index < queue.Length; index++)
                {
                    ct.ThrowIfCancellationRequested();
                    if (account != PackagesKey || quitting || exit) return;
                    var job = queue[index];
                    var card = job.Card;
                    var update = card.Update!;
                    var label = $"{card.Title} · {update.TargetVersion}";
                    model.Status = $"批量更新 {index + 1}/{queue.Length} · {label}";
                    try
                    {
                        if (card.Transfer.Active || pendingInstallationBusy.Contains(job.Pending?.Id ?? ""))
                            throw new IOException("软件正在处理。");
                        if (job.Pending is { } item)
                        {
                            if (!pendingInstallations.Any(p => p.Id == item.Id && p.Package == item.Package))
                                throw new IOException("待办已变化，请重新核对。");
                            await ContinuePendingInstallation(item, backup, ct, job.UseBatchPermission
                                ? session ?? throw new IOException("本批授权已结束。") : null);
                        }
                        else
                        {
                            if (!updates.Any(u => TransferFor(u) == card.Transfer && u.Release.Tag == card.Release.Tag
                                && u.Release.Assets.Contains(job.Asset!))) throw new IOException("版本或关联已变化，已跳过。");
                            await DownloadCard(card, prepared:new(card.Release, [job.Asset!], root, false)
                                { Managed = true, Backup = backup }, batchToken:ct);
                        }
                        ct.ThrowIfCancellationRequested();
                        if (account != PackagesKey || quitting || exit) return;
                        if (job.Pending != null || PendingForUpdate(card) != null) sourceReleases.Add(card.Release);
                        var current = InstalledVersion.Find(installed, update.Binding.AppId);
                        // Download or legacy recovery may have identified the real build after the dialog opened.
                        var target = update.App.Portable ? update.TargetVersion : job.Pending != null
                            ? ResolvePendingTarget(job.Pending).TargetVersion
                            : InstallerVersionRules.Target(card.Release,update.Binding,job.Asset,installerBuilds);
                        if (installedFresh && current != null &&
                            (PendingInstallationRules.ConfirmedComponents(update.App, current, target, card.Release.Prerelease)
                            || current is { VersionNeedsReview:false, ExecutablePath.Length:>0 }
                            && !current.VersionSource.StartsWith("注册表", StringComparison.Ordinal)
                            && current.ExecutablePath.Equals(update.App.ExecutablePath, StringComparison.OrdinalIgnoreCase)
                            && InstallerVersionRules.Compare(current.Version, target, card.Release.Prerelease) is >= 0))
                        {
                            sourceReleases.Add(card.Release);
                            verified++;
                            parent.Results.Add($"成功：{card.Title} · {target}");
                        }
                        else
                        {
                            var pending = PendingForUpdate(card);
                            var reason = pending == null ? card.Transfer.Detail :
                                pendingInstallationMessages.GetValueOrDefault(pending.Id) ?? "请在下载待处理中继续。";
                            parent.Results.Add("待处理：" + label + " · " + reason);
                        }
                    }
                    catch (Exception error) when (error is not OperationCanceledException)
                    { parent.Results.Add($"待处理：{label} · {error.Message}"); }
                }
                var sourceSummary = withSource ? await BatchSources(sourceReleases, root, account, parent, ct) : "";
                model.Status = $"更新完成 · 已核对 {verified}/{jobs.Length} 项" +
                    (verified == jobs.Length ? "" : "，其余请在任务中查看。") + sourceSummary;
            }, resources:["managed-batch"]);
        }
        finally { if (!exit && !quitting) { Display(); RefreshPendingInstallationRows(); } }
    }
}
