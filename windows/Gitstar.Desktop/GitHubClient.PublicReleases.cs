using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Gitstar.Desktop;

internal sealed record PublicReleaseVersion(string Tag, string Url, DateTimeOffset RetryAt, Release? Details = null);

public sealed partial class GitHubClient
{
    private DateTimeOffset publicReleasePageRetry;

    private async Task<PublicReleaseVersion?> PublicLatestRelease(string repo, DateTimeOffset retryAt, CancellationToken ct)
    {
        lock (publicQuotaSync)
            if (publicReleasePageRetry > DateTimeOffset.UtcNow) return null;

        var release = await ReadPublicRedirect(repo, ct).ConfigureAwait(false);
        if (release == null) return null;
        var prefix = $"/{repo}/releases/tag/";
        if (!PublicReleasePage.GitHubUrl(release) || !release.AbsolutePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return null;
        var tag = Uri.UnescapeDataString(release.AbsolutePath[prefix.Length..]);
        var number = InstallerVersionRules.VersionFromTag(tag);
        if (!ReleaseRules.ValidTag(tag) || Rules.CompareVersions(number, number) != 0) return null;
        var details = await ReadPublicRelease(repo, tag, release, ct).ConfigureAwait(false);
        return new(tag, release.AbsoluteUri, retryAt, details);
    }

    private async Task<Uri?> ReadPublicRedirect(string repo, CancellationToken ct)
    {
        using var slot=await Traffic.Enter(ct);
        // The documented public latest link provides a stable tag. It does not provide asset metadata.
        var url = new Uri($"https://github.com/{repo}/releases/latest");
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            using var response = await Traffic.Send(scanHttp, request, deadline.Token, ct).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
            {
                var now = DateTimeOffset.UtcNow;
                var until = QuotaRetryAt(response, now) ?? now.AddMinutes(1);
                lock (publicQuotaSync) if (until > publicReleasePageRetry) publicReleasePageRetry = until;
                return null;
            }

            if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308)
                || response.Headers.Location is not {} location) return null;
            return location.IsAbsoluteUri ? location : new Uri(url, location);
        }
        catch (HttpRequestException) { return null; }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
    }

    private async Task<Release?> ReadPublicRelease(string repo, string tag, Uri url, CancellationToken ct)
    {
        using var detailsDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        detailsDeadline.CancelAfter(TimeSpan.FromSeconds(20));
        string? page;
        try { page = await ReadReleaseHtml(url, detailsDeadline.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
        if (page == null) return null;
        var assets = new List<Asset>();
        try
        {
            if (PublicReleasePage.AttachmentsUri(page, url, repo, tag) is {} attachments
                && await ReadReleaseHtml(attachments, detailsDeadline.Token).ConfigureAwait(false) is {} fragment)
                assets = PublicReleasePage.ReadAssets(repo, tag, attachments, fragment);
        }
        catch (RegexMatchTimeoutException) { }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        ct.ThrowIfCancellationRequested();
        try { return PublicReleasePage.ReadRelease(repo, tag, url, page, assets); }
        catch (RegexMatchTimeoutException) { return null; }
    }

    private async Task<string?> ReadReleaseHtml(Uri url, CancellationToken ct)
    {
        lock (publicQuotaSync) if (publicReleasePageRetry > DateTimeOffset.UtcNow) return null;
        const long maxBytes = 4 * 1024 * 1024;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Accept.ParseAdd("text/html");
            using var slot=await Traffic.Enter(ct);
            using var response = await Traffic.Send(scanHttp, request, ct, ct).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
            {
                var now = DateTimeOffset.UtcNow;
                var retry = QuotaRetryAt(response, now) ?? now.AddMinutes(1);
                lock (publicQuotaSync) if (retry > publicReleasePageRetry) publicReleasePageRetry = retry;
            }
            if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentLength > maxBytes) return null;
            await using var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var buffer = new MemoryStream();
            var block = new byte[16384];
            int read;
            while ((read = await input.ReadAsync(block, ct).ConfigureAwait(false)) > 0)
            {
                if (buffer.Length + read > maxBytes) return null;
                buffer.Write(block, 0, read);
            }
            return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
        }
        catch (HttpRequestException) { return null; }
        catch (IOException) { return null; }
    }

    private static bool TryPublicAssetUrl(string repo, Asset asset, out Uri url)
    {
        url = null!;
        if (!Uri.TryCreate(asset.Url, UriKind.Absolute, out var candidate) || candidate.Scheme != "https" || candidate.Host != "github.com"
            || !candidate.IsDefaultPort || candidate.UserInfo.Length > 0 || candidate.Query.Length > 0 || candidate.Fragment.Length > 0) return false;
        var prefix = $"/{repo}/releases/download/";
        var slash = candidate.AbsolutePath.LastIndexOf('/');
        if (!candidate.AbsolutePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || slash <= prefix.Length
            || !Uri.UnescapeDataString(candidate.AbsolutePath[(slash + 1)..]).Equals(asset.Name, StringComparison.Ordinal)) return false;
        url = candidate;
        return true;
    }
}
