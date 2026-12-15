using System.Text.RegularExpressions;
namespace Gitstar.Core;

public static class InstallerVersionRules
{
    private static readonly Regex LabelledVersion = new(@"^[A-Za-z][A-Za-z0-9]*(?:[-_][A-Za-z][A-Za-z0-9]*)*[-_/](?<version>[vV]?\d+(?:\.\d+){1,3}(?:-[0-9A-Za-z.-]+)?(?:\+[0-9A-Za-z.-]+)?)$");
    public static string VersionFromTag(string tag, string prefix = "")
    {
        if (prefix.Length > 0) return tag.StartsWith(prefix, StringComparison.Ordinal) ? tag[prefix.Length..] : tag;
        var match = LabelledVersion.Match(tag);
        return match.Success ? match.Groups["version"].Value : tag;
    }
    private static string NumericVersion(string version) => version.Trim().TrimStart('v', 'V').Split('-', '+')[0];
    private static bool IsPreview(string version) => version.Split('+')[0].Contains('-');

    // A setup EXE can carry a more precise product version than its stable filename.
    // A numeric Windows file version is acceptable only for that same product line.
    private static readonly Regex NamedBuild = new(@"^\d+(?:\.\d+){1,3}-(?:alpha|beta|rc|preview|pre|nightly|dev|canary|snapshot)\d*(?:[.-][0-9A-Za-z]+)*$", RegexOptions.IgnoreCase);
    public static string? EmbeddedPreview(string product, string file)
    {
        var first = InstalledVersion.NormalizeVersion(product);
        var second = InstalledVersion.NormalizeVersion(file);
        var version = string.IsNullOrWhiteSpace(product) ? second : first;
        if (!NamedBuild.IsMatch(version)) return null;
        if (!string.IsNullOrWhiteSpace(file) && Rules.CompareVersions(version, second) != 0
            && Rules.CompareVersions(NumericVersion(version), second) != 0) return null;
        return version;
    }

    private static string ResolveBuild(string target, InstallerBuild? build) =>
        build != null && !IsPreview(target) && NamedBuild.IsMatch(build.Version)
        && Rules.CompareVersions(NumericVersion(build.Version), target) == 0 ? build.Version : target;

    // Some stable releases include an ordered build date in both the tag and the Windows version.
    // Named previews, and numeric prereleases without a date, keep their normal SemVer ordering.
    private static readonly Regex DatedVersion = new(@"^[vV]?(?<core>\d+(?:\.\d+){1,3})-(?:(?<revision>[0-9]{1,7})-(?<day>[0-9]{8})|(?<day>[0-9]{8})(?:-(?<revision>[0-9]{1,7}))?)(?:\+[a-zA-Z0-9.-]+)?$");
    private static (string Core, DateOnly Date, int Revision)? Dated(string value)
    {
        var match = DatedVersion.Match(value.Trim());
        if (!match.Success || !DateOnly.TryParseExact(match.Groups["day"].Value, "yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out var date)) return null;
        int.TryParse(match.Groups["revision"].Value, out var revision);
        return (match.Groups["core"].Value, date, revision);
    }

    internal static bool DetailsSameBase(string detail, string version) => !IsPreview(version) && Dated(detail) is {} build
        && Rules.CompareVersions(build.Core, version) == 0;

    public static int? Compare(string left, string right, bool prerelease, bool? rightPrerelease = null)
    {
        var ordinary = Rules.CompareVersions(left, right);
        if (ordinary is null or 0) return ordinary;
        var a = prerelease ? null : Dated(left);
        var b = (rightPrerelease ?? prerelease) ? null : Dated(right);
        if (a == null && b == null || Rules.CompareVersions(NumericVersion(left), NumericVersion(right)) != 0) return ordinary;
        if (a is {} first && b is {} second)
        {
            var day = first.Date.CompareTo(second.Date);
            return day != 0 ? day : first.Revision.CompareTo(second.Revision);
        }
        return a != null ? 1 : -1;
    }

    public static string? Declared(string file,string releaseVersion)
    {
        if(Rules.CompareVersions(releaseVersion,releaseVersion)==null)return null;
        var name=Path.GetFileNameWithoutExtension(file);var matches=Regex.Matches(name,@"(?<![\d.])\d+\.\d+(?:\.\d+){0,2}");if(matches.Count!=1)return null;
        var match=matches[0];var numeric=match.Value;if(Rules.CompareVersions(numeric,NumericVersion(releaseVersion))!=0)return null;
        var suffix=name[(match.Index+match.Length)..];
        var literal = releaseVersion.Trim().TrimStart('v', 'V').Split('+')[0];
        if (IsPreview(literal) && Regex.IsMatch(name[match.Index..], "^" + Regex.Escape(literal) + @"(?=$|[-_](?:x64|x86|amd64|arm64|aarch64|win32|win64|windows|win|setup|installer|portable)(?:[-_.]|$))", RegexOptions.IgnoreCase))
            return literal;
        var dated = Regex.Match(suffix, @"^-(?:[0-9]{1,7}-[0-9]{8}|[0-9]{8}(?:-[0-9]{1,7})?)(?=$|[-_](?:x64|x86|amd64|arm64|aarch64|win32|win64|windows|win|setup|installer|portable)(?:[-_.]|$))", RegexOptions.IgnoreCase);
        if (dated.Success && Dated(numeric + dated.Value) != null) return numeric + dated.Value;
        var preview=Regex.Match(suffix,@"^-(?<pre>(?:alpha|beta|rc|preview|pre|nightly|dev|canary|snapshot)(?:[.-][0-9A-Za-z]+)*)",RegexOptions.IgnoreCase);
        var version=numeric;if(preview.Success){var pre=Regex.Replace(preview.Groups["pre"].Value,@"(?:[-.](?:x64|x86|amd64|arm64|aarch64|win32|win64|windows|win|setup|installer|portable))+$","",RegexOptions.IgnoreCase);version+="-"+pre;}
        return Rules.CompareVersions(version,version)==null?null:version;
    }
    private static string? AttachmentVersion(Asset asset, string releaseVersion, IReadOnlyList<Asset> attachments)
    {
        var declared = Declared(asset.Name, releaseVersion);
        if (declared == null || IsPreview(declared) || asset.Size <= 0 || !Rules.IsWindowsInstallCandidate(asset)) return declared;
        var digest = asset.Digest;
        if (digest is not {Length: 71} || !digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) || !digest[7..].All(Uri.IsHexDigit)) return declared;

        // The publisher can attach the same installer under a stable name and its original preview name.
        var extension = Path.GetExtension(asset.Name);
        var previews = attachments.Where(other => other.Size == asset.Size && string.Equals(other.Digest, digest, StringComparison.OrdinalIgnoreCase)
                && Path.GetExtension(other.Name).Equals(extension, StringComparison.OrdinalIgnoreCase))
            .Select(other => Declared(other.Name, releaseVersion))
            .OfType<string>().Where(IsPreview).Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
        return previews.Length == 1 ? previews[0] : declared;
    }

    public static string Target(Release release, Binding binding, Asset? asset = null, IEnumerable<InstallerBuild>? builds = null)
    {
        var raw = VersionFromTag(release.Tag, binding.TagPrefix);
        if (asset != null)
        {
            var target = PreferDeclared(AttachmentVersion(asset, raw, release.Assets), raw);
            return ResolveBuild(target, builds?.FirstOrDefault(build => build.Matches(release, asset)));
        }

        var versions = release.Assets.Where(Rules.IsWindowsInstallCandidate)
            .Where(item => binding.AssetPattern.Length == 0 || item.Name.Contains(binding.AssetPattern, StringComparison.OrdinalIgnoreCase))
            .Select(item => AttachmentVersion(item, raw, release.Assets)).Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
        return versions.Length == 1 ? PreferDeclared(versions[0], raw) : raw;
    }

    private static string PreferDeclared(string? declared, string raw) =>
        declared != null && Rules.CompareVersions(declared, raw) != 0 && (IsPreview(declared) || Dated(raw) == null) ? declared : raw;

    public static string Target(DownloadedPackage package, Binding binding, Release? release = null, string? savedTarget = null,
        IEnumerable<InstallerBuild>? builds = null)
    {
        var raw = VersionFromTag(package.Tag, binding.TagPrefix);
        var attachments = release != null && release.Id == package.ReleaseId && release.Tag == package.Tag
            && release.Repository.Equals(package.Repository, StringComparison.OrdinalIgnoreCase) ? release.Assets : [];
        var asset = new Asset(0, package.AssetName, package.Size, "", "sha256:" + package.Sha256);
        var declared = AttachmentVersion(asset, raw, attachments);
        var target = ResolveBuild(PreferDeclared(declared, raw), builds?.FirstOrDefault(build => build.Matches(package)));

        // Keep a target already resolved for this saved package when the release cache is pruned.
        if (savedTarget != null && !IsPreview(target) && IsPreview(savedTarget)
            && Rules.CompareVersions(savedTarget, target) is < 0 && Rules.CompareVersions(NumericVersion(savedTarget), NumericVersion(target)) == 0)
            return savedTarget;
        return target;
    }

    public static List<Asset> Recommended(Release release, IEnumerable<Asset> assets, string pattern = "", string tagPrefix = "", bool? host64Bit = null)
    {
        var all = assets.ToList();
        var raw = VersionFromTag(release.Tag, tagPrefix);
        if (release.Prerelease || IsPreview(raw) || Rules.CompareVersions(raw, raw) == null) return all;

        var candidates = all.Select(asset => (Asset: asset, Version: AttachmentVersion(asset, raw, release.Assets))).ToArray();
        var hasStable = candidates.Any(item => Rules.IsWindowsInstallCandidate(item.Asset, host64Bit ?? Environment.Is64BitOperatingSystem) && Compare(item.Version ?? "", raw, false) == 0
            && (pattern.Length == 0 || item.Asset.Name.Contains(pattern, StringComparison.OrdinalIgnoreCase)));
        return hasStable ? candidates.Where(item => Compare(item.Version ?? "", raw, false) is not < 0).Select(item => item.Asset).ToList() : all;
    }
}
