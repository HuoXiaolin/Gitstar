using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;

namespace Gitstar.Desktop;

public partial class MainWindow
{
    private List<PendingInstallation> pendingInstallations=[];
    private readonly HashSet<string> pendingInstallationBusy=[];
    private readonly Dictionary<string,string> pendingInstallationMessages=[];
    private readonly HashSet<string> unavailablePendingPackages=[];
    private Func<PendingInstallation,Task>? pendingInstallationSmokeAction;
    private string PendingInstallationsKey=>PackagesKey+"/pending-installations-v1";
    private void SavePendingInstallations()=>store.Set(PendingInstallationsKey,pendingInstallations);

    private void LoadPendingInstallations()
    {
        var saved = store.Get(PendingInstallationsKey, new List<PendingInstallation>());
        pendingInstallations = saved.Select(ResolvePendingTarget).ToList();
        var targetsChanged = !saved.SequenceEqual(pendingInstallations);
        var importLegacy=!store.Get(PendingInstallationsKey+"/legacy-imported",false);
        // Older downloads have no pending-install flag. Recover ordinary bound packages, not batch archives.
        foreach(var package in packages.Where(package=>importLegacy&&!package.RetainForBatch)){
            if(pendingInstallations.Any(item=>item.Package.Path.Equals(package.Path,StringComparison.OrdinalIgnoreCase)))continue;
            if(PackagePreference.Select([new(0,package.AssetName,package.Size,"","")],System.Runtime.InteropServices.RuntimeInformation.OSArchitecture)==null)continue;
            foreach(var binding in settings.Bindings.Where(binding=>binding.Repository.Equals(package.Repository,StringComparison.OrdinalIgnoreCase)&&package.Tag.StartsWith(binding.TagPrefix,StringComparison.Ordinal))){
                var app=InstalledVersion.Find(installed,binding.AppId);if(app==null||PackagePreference.Select([new(0,package.AssetName,package.Size,"","")],System.Runtime.InteropServices.RuntimeInformation.OSArchitecture,portable:app.Portable)==null)continue;
                PendingInstallationRules.Upsert(pendingInstallations, ResolvePendingTarget(PendingInstallationRules.Create(package, app, binding, FindPackageRelease(package))));
            }
        }
        if (importLegacy || targetsChanged) SavePendingInstallations();
        if (importLegacy) store.Set(PendingInstallationsKey+"/legacy-imported", true);
        RefreshPendingInstallationRows();
        UpdatePendingDownloadBadge();
    }

    private void MarkPackageApplied(PendingInstallation item, bool automatic)
    {
        var index = pendingInstallations.FindIndex(p => p.Id == item.Id && p.Package == item.Package);
        if (index < 0) return;
        pendingInstallations[index] = pendingInstallations[index] with { Applied = true, CreateShortcut = automatic && settings.CreateDesktopShortcut };
        SavePendingInstallations();
    }

    private void CommitInstalledChoice(PendingInstallation item)
    {
        var package = item.Package;
        var purpose = DownloadSelectionRules.Purpose(true,item.App.Portable);
        DownloadSelectionRules.Remember(settings,PendingRelease(item),purpose,
            [new Asset(0,package.AssetName,package.Size,"",null)],item.UserSelected);
        store.Set("settings",settings);
    }

    private PendingInstallation AddPendingInstallation(Card card,Release release,string path,bool userSelected=false)
    {
        var package=packages.Single(item=>item.Path.Equals(path,StringComparison.OrdinalIgnoreCase));
        var pending = ResolvePendingTarget(PendingInstallationRules.Create(package, card.Update!.App, card.Update.Binding, release)) with {UserSelected=userSelected};
        PendingInstallationRules.Upsert(pendingInstallations,pending);SavePendingInstallations();
        var saved=pendingInstallations.Last(item=>item.Package.Path.Equals(path,StringComparison.OrdinalIgnoreCase)&&PendingInstallationRules.SameContext(item,pending));
        card.Transfer.Finish("继续安装");card.Transfer.Detail=path;
        RefreshPendingInstallationRows();UpdatePendingDownloadBadge();return saved;
    }

    private void ReconcilePendingInstallations(string? checkedRepository=null,IEnumerable<Release>? freshReleases=null,DateTimeOffset? checkStarted=null,bool latestOnly=false)
    {
        if (exit || quitting) return;
        var fresh = freshReleases?.ToArray();
        var removed = new List<PendingInstallation>();
        var targetsChanged = false;
        for (var index = pendingInstallations.Count - 1; index >= 0; index--)
        {
            var previous = pendingInstallations[index];
            var item = ResolvePendingTarget(previous);
            var superseded = fresh != null && (checkStarted == null || item.Added <= checkStarted)
                && (!latestOnly || (!item.Package.Prerelease && GitHubClient.UsesStandardRelease(item.Binding)))
                && item.Package.Repository.Equals(checkedRepository, StringComparison.OrdinalIgnoreCase) && PendingInstallationRules.Superseded(item, fresh);
            var confirmed = PendingInstallationRules.Installed(item, settings.Bindings, installed, installedFresh);
            if (confirmed && item.Applied && PendingInstallationRules.CurrentApp(item,settings.Bindings,installed) is {} detected)
            {
                if (InstallerVersionRules.Compare(detected.Version,item.TargetVersion,item.Package.Prerelease) == 0)
                    CommitInstalledChoice(item);
                CompleteDesktopShortcut(item, detected);
            }
            if (confirmed || superseded)
            {
                pendingInstallations.RemoveAt(index);
                removed.Add(item);
            }
            else if (item.TargetVersion != previous.TargetVersion)
            {
                pendingInstallations[index] = item;
                targetsChanged = true;
            }
        }
        var remaining = pendingInstallations.Select(TransferFor).ToHashSet();
        foreach (var item in removed)
        {
            pendingInstallationMessages.Remove(item.Id);
            unavailablePendingPackages.Remove(item.Id);
            var state = TransferFor(item);
            if (!state.Active && !remaining.Contains(state))
                state.Finish("");
        }
        if (removed.Count > 0 || targetsChanged) SavePendingInstallations();
        if (removed.Count > 0) RefreshPendingInstallationRows();
        foreach(var transfer in remaining)if(!transfer.Active&&!transfer.NeedsDetection)transfer.Finish("继续安装");
        UpdatePendingDownloadBadge();
    }

    private Release? FindPackageRelease(DownloadedPackage package)
    {
        var official = releases.FirstOrDefault(release => PackageRules.SameRelease(package, release));
        if (official != null) return official;
        return publicSoftwareVersions.TryGetValue(package.Repository, out var version) && version.Details is {} details
            && PackageRules.SameRelease(package, details) ? details : null;
    }

    private PendingInstallation ResolvePendingTarget(PendingInstallation item)
    {
        var version = InstallerVersionRules.Target(item.Package, item.Binding, FindPackageRelease(item.Package), item.TargetVersion,
            item.App.Portable ? null : installerBuilds);
        return version == item.TargetVersion ? item : item with { TargetVersion = version };
    }

    private Release PendingRelease(PendingInstallation item)
    {
        var package=item.Package;
        return FindPackageRelease(package)
            ??new(package.ReleaseId,package.Repository,package.Tag,package.Tag,"",package.Prerelease,package.Published,"https://github.com/"+package.Repository+"/releases",[new(0,package.AssetName,package.Size,"","sha256:"+package.Sha256)]);
    }
    private TransferState TransferFor(PendingInstallation item)
    {
        var release=PendingRelease(item);
        if(item.NewInstall!=null)return TransferFor(release,true);
        var binding=PendingInstallationRules.CurrentBinding(item,settings.Bindings,installed)??item.Binding;
        var app=InstalledVersion.Find(installed,binding.AppId)??item.App;
        return TransferFor(release,true,app,binding);
    }
    private Card? PendingCard(PendingInstallation item)
    {
        var binding=PendingInstallationRules.CurrentBinding(item,settings.Bindings,installed);
        var app=PendingInstallationRules.CurrentApp(item,settings.Bindings,installed);
        if(binding==null||app==null||app.VersionNeedsReview||app.Portable!=item.App.Portable)return null;
        var release=PendingRelease(item);
        var update=new UpdateCandidate(app,binding,release,release.Assets.FirstOrDefault(asset=>asset.Name==item.Package.AssetName)){TargetVersion=item.TargetVersion};
        return new(){Release=release,Update=update,Transfer=TransferFor(update)};
    }

    private async Task ContinuePendingInstallation(PendingInstallation item, bool? managedBackup=null, CancellationToken batchToken=default,
        BatchInstallSession? session=null)
    {
        if(exit||quitting||batchToken.IsCancellationRequested||pendingInstallationBusy.Contains(item.Id))return;
        var managed = managedBackup.HasValue;
        var account = PackagesKey;
        item = ResolvePendingTarget(item);
        if(item.NewInstall!=null){await ContinueNewInstallation(item);return;}
        var card=PendingCard(item);
        if(managed && (card==null || unavailablePendingPackages.Contains(item.Id)))return;
        if(card==null){model.Status="原软件关联或安装位置已变化，请在软件管理中核对匹配。";Reminders_Click(this,new RoutedEventArgs());return;}
        if(unavailablePendingPackages.Contains(item.Id)){await DownloadCard(card,true);return;}
        pendingInstallationBusy.Add(item.Id);RefreshPendingInstallationRows();
        try{
            await Execute("安装",item.App.Name+" · "+item.Package.Tag,async ct=>{
                if (account!=PackagesKey || !pendingInstallations.Any(p=>p.Id==item.Id && p.Package==item.Package)) return;
                if(!await PackageFiles.Matches(item.Package,ct)){
                    unavailablePendingPackages.Add(item.Id);pendingInstallationMessages[item.Id]="安装包不存在或内容已改变，请重新下载。";model.Status=pendingInstallationMessages[item.Id];
                    currentOperation.Value!.Results.Add("待处理："+model.Status);return;
                }
                if(smokeMode&&pendingInstallationSmokeAction!=null){await pendingInstallationSmokeAction(item);return;}
                await ScanMatchedAsync(ct,afterChange:true);PlanUpdates();Display();
                if(pendingInstallations.All(entry=>entry.Id!=item.Id))return;
                item=ResolvePendingTarget(item);
                if(PendingInstallationRules.Installed(item,settings.Bindings,installed,installedFresh))return;
                ct.ThrowIfCancellationRequested();card=PendingCard(item)??throw new IOException("软件关联已变化，请重新核对安装位置。");
                var package=item.Package.Path;var state=card.Transfer;
                if(package.EndsWith(".exe",StringComparison.OrdinalIgnoreCase)){
                    var platform=await Task.Run(()=>InstallerCompatibility.InspectExe(package,Environment.Is64BitOperatingSystem),ct);
                    if(!platform.Compatible){unavailablePendingPackages.Add(item.Id);pendingInstallationMessages[item.Id]="安装包与当前 Windows 架构不兼容，请重新下载。";return;}
                }
                if(package.EndsWith(".msi",StringComparison.OrdinalIgnoreCase)&&!Rules.IsCompatibleMsiTemplate(await Task.Run(()=>WindowsServices.MsiPlatform(package),ct),Environment.Is64BitOperatingSystem))throw new IOException("MSI 与当前 Windows 架构不兼容，请重新选择下载文件。");
                if(managedBackup is bool keepBackup){
                    try { await ApplyManagedUpdate(item,card,keepBackup,ct,session); }
                    catch(Exception error)
                    {
                        if (pendingInstallations.Any(entry => entry.Id == item.Id))
                        {
                            state.Finish("继续安装");
                            state.Detail = pendingInstallationMessages[item.Id] = error is OperationCanceledException ? "更新已停止，请核对版本后继续。" : error.Message;
                        }
                        throw;
                    }
                    finally
                    {
                        if (state.Active) state.Finish(pendingInstallations.Any(entry => entry.Id == item.Id) ? "继续安装" : "");
                    }
                }else if(PortableUpdateRules.ReplaceFiles(card.Update!.App,package)){
                    string? extracted=null;if(package.EndsWith(".zip",StringComparison.OrdinalIgnoreCase))extracted=await Task.Run(()=>WindowsServices.ExtractPortable(package),ct);
                    state.Finish("替换后核对版本",true);await PortableUpdateDialog(card,package,extracted,ct:ct,pending:item);
                }else{
                    await RunBoundInstaller(card, settings.Account, ct, item);
                }
                if (pendingInstallations.Any(entry => entry.Id == item.Id))
                {
                    pendingInstallationMessages.TryAdd(item.Id, "尚未确认达到目标版本，可继续处理或重新检测。");
                    currentOperation.Value!.Results.Add("待处理："+pendingInstallationMessages[item.Id]);
                }
            },background:managed || batchToken.CanBeCanceled,resources:managed
                ? ["file:"+item.Package.Path,"app:"+card.Update!.App.Id,"managed-install"]
                : ["file:"+item.Package.Path,"app:"+card.Update!.App.Id],transfer:card.Transfer,parentToken:batchToken);
        }finally{
            pendingInstallationBusy.Remove(item.Id);ReconcilePendingInstallations();RefreshPendingInstallationRows();
        }
    }

    private int PendingDownloadCount=>pendingInstallations.Count+(downloadDecisions?.Fields.Children.OfType<Border>().Count(row=>row.Tag is DownloadDecisionRow)??0);
    private void UpdatePendingDownloadBadge()
    {
        if(TasksPendingDot==null)return;
        TasksPendingDot.Visibility=PendingDownloadCount>0?Visibility.Visible:Visibility.Collapsed;
        TasksButton.ToolTip=PendingDownloadCount>0?$"{PendingDownloadCount} 项下载待处理；已保存的安装包可继续安装。":"任务记录";
    }
}
