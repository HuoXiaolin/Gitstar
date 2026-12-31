using System.Security.Cryptography;
using System.Text;

namespace Gitstar.Desktop;

// GitHub owns Unread. A local receipt only applies to the revision actually displayed.
internal sealed class NotificationInbox
{
    internal sealed record Receipt(long? Updated, string Fingerprint, long SeenAt);
    private const int Limit = 4096;
    private readonly LocalStore store;
    private readonly string key;
    private readonly Dictionary<string, Receipt> seen;
    private readonly Dictionary<string, GitHubNotice> waiting = new();

    internal NotificationInbox(LocalStore store, string account)
    {
        this.store = store;
        key = account.Length == 0 ? "" : "notifications/" + account.ToLowerInvariant() + "/viewed-v1";
        try { seen = key.Length == 0 ? [] : store.Get(key, new Dictionary<string, Receipt>()); }
        catch (JsonException) { seen = []; }
    }

    // Two replies can share a timestamp. Some workflow notifications have no timestamp
    // or comment link at all. Retain only a fingerprint, never the title, URL or body.
    private static string Fingerprint(GitHubNotice item) => Convert.ToHexString(SHA256.HashData(
        Encoding.UTF8.GetBytes(string.Join('\n', item.Repository, item.Type, item.SubjectUrl, item.CommentUrl, item.Title))));

    internal bool Viewed(GitHubNotice item)
    {
        if (!seen.TryGetValue(item.Id, out var receipt)) return false;
        if (receipt.Updated is long viewed && item.Updated is {} updated && viewed != updated.UtcTicks)
            return viewed > updated.UtcTicks;
        return receipt.Fingerprint == Fingerprint(item);
    }

    internal bool NeedsReminder(GitHubNotice item) => item.Unread && !Viewed(item);
    internal bool HasReminder => waiting.Count > 0;

    // GitHub still counts locally viewed rows toward its 50-item pages. If the first
    // page is completely viewed, continue only until one unseen notification is found.
    internal async Task<GitHubNoticePage> FirstReminderPage(GitHubClient client, CancellationToken ct, Func<bool> current)
    {
        var visited = new HashSet<string>();
        for (var number = 1; ; number++)
        {
            var page = await client.Notifications(false, number, ct, background:true);
            if (!current() || !page.More || page.Incomplete || page.Items.Any(NeedsReminder)) return page;
            var previous = visited.Count;
            foreach (var item in page.Items) visited.Add(item.Id);
            if (visited.Count == previous || visited.Count > Limit) return page;
        }
    }

    // Search, changing pages and including GitHub-read rows must not dismiss hidden notices.
    internal void Observe(GitHubNoticePage page, int number)
    {
        if (number == 1 && !page.More && !page.Incomplete) waiting.Clear();
        foreach (var item in page.Items)
        {
            if (waiting.TryGetValue(item.Id, out var current) && current.Updated > item.Updated) continue;
            if (NeedsReminder(item)) waiting[item.Id] = item;
            else waiting.Remove(item.Id);
        }
    }

    internal void MarkViewed(IEnumerable<GitHubNotice> notifications)
    {
        if (key.Length == 0) return;
        var changed = false;
        foreach (var item in notifications)
        {
            if (item.Id.Length == 0 || item.Id.StartsWith("issue:", StringComparison.Ordinal) || Viewed(item)) continue;
            seen[item.Id] = new(item.Updated?.UtcTicks, Fingerprint(item), DateTimeOffset.UtcNow.UtcTicks);
            if (waiting.TryGetValue(item.Id, out var current) && Viewed(current)) waiting.Remove(item.Id);
            changed = true;
        }
        if (!changed) return;
        if (seen.Count > Limit)
            foreach (var id in seen.OrderBy(p => p.Value.SeenAt).Take(seen.Count - Limit).Select(p => p.Key).ToArray())
                seen.Remove(id);
        store.Set(key, seen);
    }
}
