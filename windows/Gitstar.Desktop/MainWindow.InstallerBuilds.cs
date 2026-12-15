namespace Gitstar.Desktop;

public partial class MainWindow
{
    // Keep the version proof when the user's retention rule removes a successfully installed file.
    private List<InstallerBuild> installerBuilds = [];
    private string InstallerBuildsKey => PackagesKey + "/installer-builds-v1";

    private void RememberInstallerBuilds(IEnumerable<InstallerBuild> verified)
    {
        var updated = verified.Concat(installerBuilds).Distinct().Take(512).ToList();
        if (installerBuilds.SequenceEqual(updated)) return;
        store.Set(InstallerBuildsKey, updated);
        installerBuilds = updated;
    }

    // Older downloads did not record the version inside a package. Only look for a
    // matching preview line, never read every installer during a scan or in PlanUpdates.
    private async Task RecoverInstallerBuilds(IReadOnlyList<InstalledApp> detected, CancellationToken ct)
    {
        var account = PackagesKey;
        if (pendingInstallations.Count == 0 && packages.Count == 0) return;
        var previews = detected.Where(app => !app.Portable && !app.VersionNeedsReview && app.ExecutablePath.Length > 0
            && InstallerVersionRules.EmbeddedPreview(app.Version, "") != null).ToArray();
        if (previews.Length == 0) return;
        bool SameLine(DownloadedPackage package, Binding binding, InstalledApp app) =>
            Rules.CompareVersions(InstallerVersionRules.VersionFromTag(package.Tag, binding.TagPrefix), app.Version.Split('-')[0]) == 0;
        var bindings = settings.Bindings.Select(b => (Binding:b, App:InstalledVersion.Find(previews,b.AppId)))
            .Where(pair => pair.App != null).ToArray();
        var candidates = pendingInstallations.Where(p => !p.App.Portable && previews.Any(a => SameLine(p.Package,p.Binding,a)))
            .Select(p => p.Package)
            .Concat(packages.Where(p => bindings.Any(pair =>
                pair.Binding.Repository.Equals(p.Repository, StringComparison.OrdinalIgnoreCase) && SameLine(p,pair.Binding,pair.App!))))
            .Where(p => InstallerBuild.CanInspect(p) && !installerBuilds.Any(build => build.Matches(p)))
            .DistinctBy(p => (p.Path, p.Sha256)).ToArray();
        if (candidates.Length == 0) return;

        var verified = await Task.Run(async () =>
        {
            var found = new List<InstallerBuild>();
            foreach (var package in candidates)
            {
                // Historical records never stored a GitHub asset ID. Only use a digest to
                // connect them to a current release, not a guessed ID from today's cache.
                var build = await ManagedPackageFiles.ReadBuild(package, 0, ct);
                if (build != null) found.Add(build);
            }
            return found;
        }, ct);
        ct.ThrowIfCancellationRequested();
        if (account == PackagesKey && !exit && !quitting && verified.Count != 0) RememberInstallerBuilds(verified);
    }
}
