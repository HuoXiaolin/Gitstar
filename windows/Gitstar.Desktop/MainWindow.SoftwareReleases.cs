namespace Gitstar.Desktop;

public partial class MainWindow
{
    private readonly Dictionary<string, PublicReleaseVersion> publicSoftwareVersions = new(StringComparer.OrdinalIgnoreCase);
    private DateTimeOffset? guestSoftwareRetryAt;

    private void ScheduleGuestSoftwareCheck(DateTimeOffset? when)
    {
        var retry = when ?? DateTimeOffset.UtcNow.AddMinutes(1);
        if (guestSoftwareRetryAt == null || retry > guestSoftwareRetryAt) guestSoftwareRetryAt = retry;
    }

    private void ApplySoftwareReleases(string repo, SoftwareReleaseCheck check, DateTimeOffset started)
    {
        if (FollowLists.IsRemoved(settings, repo)) return;
        if (check.PublicVersion is {} version)
        {
            if (publicSoftwareVersions.TryGetValue(repo, out var old) && old.Tag == version.Tag && old.Details is {} details)
            {
                var fresh = version.Details;
                version = version with { Details = fresh == null ? details : fresh with
                {
                    Body = string.IsNullOrWhiteSpace(fresh.Body) ? details.Body : fresh.Body,
                    Published = fresh.Published == DateTimeOffset.MinValue ? details.Published : fresh.Published,
                    Assets = fresh.Assets.Count == 0 ? details.Assets : fresh.Assets
                } };
            }
            publicSoftwareVersions[repo] = version;
            if (version.Details is { Assets.Count: > 0 } release)
                ReconcilePendingInstallations(repo, [release], started, latestOnly: true);
            ScheduleGuestSoftwareCheck(version.RetryAt);
            return;
        }

        publicSoftwareVersions.Remove(repo);
        releases.RemoveAll(release => release.Repository.Equals(repo, StringComparison.OrdinalIgnoreCase)
            && (!check.LatestOnly || !release.Prerelease));
        releases.AddRange(check.Releases);
        ReconcilePendingInstallations(repo, check.Releases, started, latestOnly: check.LatestOnly);
        if (api.Token.Length == 0)
        {
            api.RecordPublicSoftwareCheck(repo);
            if (!repositories.Any(item => item.FullName.Equals(repo, StringComparison.OrdinalIgnoreCase)))
                repositories.Add(new(repo, "", false));
        }
    }

    private Release? SelectSoftwareRelease(Binding binding, out bool publicPageOnly)
    {
        publicPageOnly = false;
        var available = releases.Where(release => release.Repository.Equals(binding.Repository, StringComparison.OrdinalIgnoreCase));
        if (api.Token.Length > 0 || !GitHubClient.UsesStandardRelease(binding) || !publicSoftwareVersions.TryGetValue(binding.Repository, out var publicVersion))
            return Rules.SelectRelease(available, binding);

        var cached = available.FirstOrDefault(release => !release.Prerelease && release.Tag == publicVersion.Tag);
        var details = publicVersion.Details;
        if (cached != null)
        {
            var merged = cached with
            {
                Body = string.IsNullOrWhiteSpace(cached.Body) ? details?.Body ?? "" : cached.Body,
                Assets = cached.Assets.Count == 0 && details != null ? details.Assets : cached.Assets
            };
            publicPageOnly = merged.Assets.Count == 0;
            return merged;
        }
        publicPageOnly = details == null || details.Assets.Count == 0;
        return details ?? new(0, binding.Repository, publicVersion.Tag, publicVersion.Tag, "",
            false, DateTimeOffset.MinValue, publicVersion.Url, []) { IsLatest = true };
    }
}
