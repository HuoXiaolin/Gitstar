using System.Text.Json;
using Gitstar.Core;

internal static class InstallerBuildChecks
{
    internal static void Run(Action<bool, string> check)
    {
        const string preview = "2.4.6-beta.20261214.1";
        var sha = new string('a', 64);
        var other = new string('b', 64);
        var offline = new Asset(19, "Editor_2.4.6_x64-offline-setup.exe", 456, "", "sha256:" + sha);
        var online = new Asset(20, "Editor_2.4.6_x64-setup.exe", 234, "", "sha256:" + other);
        var release = new Release(42, "org/editor", "v2.4.6", "", "", false, DateTimeOffset.UtcNow, "", [offline, online]);
        var package = new DownloadedPackage(release.Repository, release.Id, release.Tag, false, release.Published,
            offline.Name, @"C:\Downloads\" + offline.Name, @"C:\Downloads", offline.Size, sha.ToUpperInvariant(), "windows/x64");
        var app = new InstalledApp("id", "Editor", preview, @"C:\Editor", ExecutablePath: @"C:\Editor\editor.exe", VersionSource:"程序产品版本");
        var binding = new Binding {Repository = package.Repository, AppId = app.Id, ExecutablePath = app.ExecutablePath};
        var proof = InstallerBuild.FromMetadata(package, offline.Id, preview, preview)!;
        check(proof?.Version == preview && proof.Matches(package) && proof.Matches(release, offline),
            "the offline installer can declare its own build without a byte-identical preview alias");
        var saved = JsonSerializer.Deserialize<InstallerBuild>(JsonSerializer.Serialize(proof))!;
        string Target(Asset asset) => InstallerVersionRules.Target(release, binding, asset, [saved]);
        check(Target(offline) == preview && Target(online) == release.Tag && InstallerVersionRules.Target(release,binding,offline) == release.Tag,
            "only the verified installer changes the expected build");
        check(InstallerVersionRules.Compare(release.Tag, preview, false) > 0 && InstallerVersionRules.Compare(Target(offline), preview, false) == 0,
            "the verified build clears a stale reminder without changing stable versus beta ordering");
        check(InstallerVersionRules.Compare(Target(offline), "2.4.6-beta.20261212.3", false) > 0
            && InstallerVersionRules.Compare(Target(offline), "2.4.5", false) > 0,
            "an older build still needs the update");
        check(Target(offline with {Digest=online.Digest}) == release.Tag
            && Target(offline with {Size=offline.Size + 1}) == release.Tag
            && Target(offline with {Name="Other-Setup.exe"}) == release.Tag,
            "publisher replacements or different installer variants do not reuse evidence");
        check(!saved.Matches(package with {Sha256=other}) && !saved.Matches(package with {ReleaseId=43})
            && !saved.Matches(release with {Repository="other/editor"},offline)
            && !saved.Matches(release with {Tag="v2.4.7"},offline) && !saved.Matches(release with {Prerelease=true},offline),
            "build proof is scoped to the same project tag and channel");
        var missingDigest = offline with {Digest=null};
        check(Target(missingDigest) == preview && Target(missingDigest with {Id=21}) == release.Tag
            && !saved.Matches(release with {Id=52},missingDigest) && !saved.Matches(release,missingDigest with {SizeIsApproximate=true}),
            "an attachment without a digest needs both original positive IDs and the exact file size");
        var legacy = saved with {AssetId=0};
        check(!legacy.Matches(release,missingDigest) && legacy.Matches(release,offline)
            && !legacy.Matches(release,missingDigest with {Id=0}),
            "legacy downloads cannot guess the current attachment identifier");
        check(InstallerVersionRules.Target(package,binding,null,release.Tag,[legacy]) == preview
            && InstallerVersionRules.Target(package with {Sha256=other},binding,release,release.Tag,[legacy]) == release.Tag,
            "an older pending installation is corrected using its exact recorded package");
        check(InstallerVersionRules.EmbeddedPreview(preview + "+hash","2.4.6.0") == preview
            && InstallerVersionRules.EmbeddedPreview("",preview) == preview
            && InstallerVersionRules.EmbeddedPreview("2.4.6-rc.1","2.4.6") == "2.4.6-rc.1",
            "consistent named pre-release and Windows version metadata are recognized");
        check(InstallerVersionRules.EmbeddedPreview(preview,"2.4.7.0") == null
            && InstallerVersionRules.EmbeddedPreview(preview,"2.4.6-beta.2") == null
            && InstallerVersionRules.EmbeddedPreview("2.4.6",preview) == null
            && InstallerVersionRules.EmbeddedPreview("2.4.6-1-20261214","") == null,
            "conflicts and dated stable releases are not inferred as embedded previews");
        check(InstallerVersionRules.Target(release,binding,offline,[saved with {Version="2.4.5-beta.1"}]) == release.Tag
            && InstallerVersionRules.Target(release,binding,offline,[saved with {Sha256=""}]) == release.Tag,
            "unrelated build numbers or malformed evidence cannot suppress an update");
        check(InstallerBuild.FromMetadata(package with {AssetName="Editor.msi"},offline.Id,preview,"") != null
            && !InstallerBuild.CanInspect(package with {AssetName="Editor.zip"})
            && !InstallerBuild.CanInspect(package with {Prerelease=true}) && !InstallerBuild.CanInspect(package with {Sha256="unknown"}),
            "only recorded installers with a valid hash qualify for metadata inspection");
        check(InstallerBuild.VerifiedProgram(app,binding)
            && !InstallerBuild.VerifiedProgram(app with {ExecutablePath=@"D:\Editor\editor.exe"},binding)
            && !InstallerBuild.VerifiedProgram(app with {VersionSource="注册表"},binding)
            && !InstallerBuild.VerifiedProgram(app with {VersionNeedsReview=true},binding)
            && !InstallerBuild.VerifiedProgram(app with {Portable=true},binding),
            "the installed executable must be verified at the bound location");
        var pending = PendingInstallationRules.Create(package,app,binding,release) with {TargetVersion=Target(offline)};
        check(PendingInstallationRules.Installed(pending,[binding],[app],true)
            && !PendingInstallationRules.Installed(pending,[binding],[app],false)
            && !PendingInstallationRules.Installed(pending,[binding],[app with {Version="2.4.6-beta.1"}],true)
            && !PendingInstallationRules.Installed(pending,[binding],[app with {ExecutablePath=@"D:\Editor\editor.exe"}],true),
            "a resolved installer target still requires a fresh scan of the right application");
        check(PackageRules.Installed(package,[binding],[app],release,[saved])
            && !PackageRules.Installed(package,[binding],[app],release)
            && !PackageRules.Installed(package,[binding],[app with {Version="2.4.5"}],release,[saved]),
            "cleanup only considers the corrected package after verifying the installed version");
    }
}
