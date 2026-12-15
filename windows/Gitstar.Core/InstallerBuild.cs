namespace Gitstar.Core;

// Evidence belongs to one release attachment. Never replace the installed version or relax SemVer.
public sealed record InstallerBuild(string Repository, long ReleaseId, string Tag, string AssetName, long AssetId,
    long Size, string Sha256, string Version)
{
    public static bool VerifiedProgram(InstalledApp app, Binding binding) =>
        !app.Portable && InstalledVersion.HasVerifiedExecutable(app)
        && InstalledIdentity.PathKey(app.ExecutablePath) is {Length:>0} path
        && (binding.ExecutablePath.Length == 0 || path == InstalledIdentity.PathKey(binding.ExecutablePath));

    private bool Valid => Size > 0 && Sha256 is { Length: 64 } && Sha256.All(Uri.IsHexDigit);

    public bool Matches(DownloadedPackage package) =>
        !package.Prerelease && ReleaseId == package.ReleaseId && Tag == package.Tag && Size == package.Size
        && Repository.Equals(package.Repository, StringComparison.OrdinalIgnoreCase)
        && AssetName.Equals(package.AssetName, StringComparison.OrdinalIgnoreCase)
        && Valid && Sha256.Equals(package.Sha256, StringComparison.OrdinalIgnoreCase);

    public bool Matches(Release release, Asset asset)
    {
        if (release.Prerelease || release.Tag != Tag || !release.Repository.Equals(Repository, StringComparison.OrdinalIgnoreCase)
            || !asset.Name.Equals(AssetName, StringComparison.OrdinalIgnoreCase)
            || !asset.SizeIsApproximate && asset.Size != Size || !Valid) return false;

        // A publisher may replace an attachment under the same name and tag.
        if (!string.IsNullOrEmpty(asset.Digest))
            return asset.Digest.Equals("sha256:" + Sha256, StringComparison.OrdinalIgnoreCase);
        return !asset.SizeIsApproximate && ReleaseId > 0 && ReleaseId == release.Id && AssetId > 0 && AssetId == asset.Id;
    }

    public static bool CanInspect(DownloadedPackage package) =>
        !package.Prerelease && package.Size > 0 && package.Sha256.Length == 64 && package.Sha256.All(Uri.IsHexDigit)
        && (package.AssetName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            || package.AssetName.EndsWith(".msi", StringComparison.OrdinalIgnoreCase));

    public static InstallerBuild? FromMetadata(DownloadedPackage package, long assetId, string product, string file)
    {
        if (!CanInspect(package)) return null;
        var version = InstallerVersionRules.EmbeddedPreview(product, file);
        if (version == null) return null;
        return new(package.Repository, package.ReleaseId, package.Tag, package.AssetName, assetId,
            package.Size, package.Sha256, version);
    }
}
