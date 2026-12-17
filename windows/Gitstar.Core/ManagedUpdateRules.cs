using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace Gitstar.Core;

public static class ManagedUpdateRules
{
    public static bool Supported(Asset asset, bool portable, Architecture host)
    {
        if (!PackagePreference.CanRecommend(asset, host, portable)) return false;
        var extension = Path.GetExtension(asset.Name).ToLowerInvariant();
        if (portable) return extension == ".exe" || extension == ".zip"
            && !Regex.IsMatch(asset.Name, "setup|installer", RegexOptions.IgnoreCase);
        if (!Rules.IsWindowsInstallCandidate(asset, host is Architecture.X64 or Architecture.Arm64)) return false;
        if (extension == ".msi") return true;
        return extension == ".exe" && !Regex.IsMatch(asset.Name, @"portable|noinstall|standalone|(?:^|[._-])cli[._-]", RegexOptions.IgnoreCase);
    }

    public static Asset? Recommend(UpdateCandidate update, DownloadSelectionPreference? previous, Architecture host)
    {
        if (update.PublicPageOnly) return null;
        var binding = update.Binding;
        var portable = update.App.Portable;
        var release = update.Release;
        var eligible = release.Assets.Where(asset => Supported(asset, portable, host)
            && (binding.AssetPattern.Length == 0 || asset.Name.Contains(binding.AssetPattern, StringComparison.OrdinalIgnoreCase)));
        if (DownloadSelectionRules.ManualVariant(release, eligible, previous,
            portable ? DownloadPurpose.PortableUpdate : DownloadPurpose.Install) is {} manual) return manual;
        if (!portable && previous is { Purpose: DownloadPurpose.Install } &&
            DownloadSelectionRules.Match(release with { Assets = eligible.ToList() }, previous, host).Count == 1)
            return DownloadSelectionRules.SelectInstaller(release with { Assets = eligible.ToList() }, binding, previous, host);
        var candidates = InstallerVersionRules.Recommended(release, eligible, binding.AssetPattern, binding.TagPrefix);
        var remembered = DownloadSelectionRules.Match(release with { Assets = candidates }, previous, host, binding.AssetPattern);
        if (remembered.Count == 1) return remembered[0];

        // Prefer an installer to a bare executable, and the GUI to a companion command line tool.
        var preferred = candidates.Where(asset => portable
            ? !Regex.IsMatch(asset.Name, @"(?:^|[._-])cli[._-]", RegexOptions.IgnoreCase)
            : asset.Name.EndsWith(".msi", StringComparison.OrdinalIgnoreCase)
                || Regex.IsMatch(asset.Name, "setup|installer", RegexOptions.IgnoreCase)).ToList();
        return PackagePreference.Select(preferred.Count > 0 ? preferred : candidates, host, portable: portable);
    }

    public static bool ShouldReopen(string runningProgram, string verifiedProgram, bool alreadyRunning)
    {
        var path = InstalledIdentity.PathKey(runningProgram);
        return !alreadyRunning && path.Length > 0 && path == InstalledIdentity.PathKey(verifiedProgram);
    }
}
