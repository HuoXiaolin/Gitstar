namespace Gitstar.Desktop;

public sealed partial class GitHubClient
{
    private enum PublicQuota { Core, Search, All }
    private readonly object publicQuotaSync = new();
    private readonly Dictionary<PublicQuota, DateTimeOffset> publicRetry = [];

    private static PublicQuota QuotaFor(Uri uri) =>
        uri.AbsolutePath.StartsWith("/search/", StringComparison.OrdinalIgnoreCase) ? PublicQuota.Search : PublicQuota.Core;

    private void CheckPublicQuota(Uri uri)
    {
        if (uri.Host != "api.github.com") return;
        DateTimeOffset until;
        lock (publicQuotaSync)
        {
            var resource = publicRetry.GetValueOrDefault(QuotaFor(uri));
            var global = publicRetry.GetValueOrDefault(PublicQuota.All);
            until = resource > global ? resource : global;
        }
        if (until > DateTimeOffset.UtcNow) throw new GitHubRateLimitException(QuotaMessage(until), until);
    }

    private static bool QuotaExhausted(HttpResponseMessage response) =>
        response.Headers.TryGetValues("X-RateLimit-Remaining", out var values) && values.FirstOrDefault() == "0";

    private static DateTimeOffset? QuotaRetryAt(HttpResponseMessage response, DateTimeOffset now)
    {
        var retry = response.Headers.RetryAfter;
        DateTimeOffset? until = retry?.Delta is {} delay && delay <= TimeSpan.FromDays(1) ? now + delay : retry?.Date;
        if (QuotaExhausted(response) && response.Headers.TryGetValues("X-RateLimit-Reset", out var values)
            && long.TryParse(values.FirstOrDefault(), out var epoch)
            && epoch > now.ToUnixTimeSeconds() && epoch <= now.AddDays(1).ToUnixTimeSeconds())
        {
            var reset = DateTimeOffset.FromUnixTimeSeconds(epoch);
            if (until == null || reset > until) until = reset;
        }
        return until > now ? until : null;
    }

    private static string QuotaMessage(DateTimeOffset until) =>
        $"GitHub 请求额度暂不可用，可在 {until.ToLocalTime():MM-dd HH:mm} 后重试。";

    private void RememberPublicQuota(Uri uri, HttpResponseMessage response, DateTimeOffset? until)
    {
        if (uri.Host != "api.github.com" || until == null) return;
        var resource = QuotaExhausted(response) ? QuotaFor(uri) : PublicQuota.All;
        lock (publicQuotaSync)
        {
            if (until.Value > publicRetry.GetValueOrDefault(resource)) publicRetry[resource] = until.Value;
        }
    }
}
