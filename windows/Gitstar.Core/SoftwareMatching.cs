namespace Gitstar.Core;

public record SoftwareMatch(InstalledApp App, IReadOnlyList<AppMatch> Candidates, bool Preselected)
{
    public AppMatch? First => Candidates.FirstOrDefault();
}

public static class SoftwareMatching
{
    // A program can acquire a different registration ID on upgrade. Respect an
    // explicit unlink even after that happens, without excluding a second copy.
    private static IEnumerable<string> Keys(string id, string[]? aliases, string executable)
    {
        if (InstalledIdentity.PathKey(executable) is { Length: > 0 } path) yield return "file:" + path;
        foreach (var key in (aliases ?? []).Append(id))
            if (!string.IsNullOrWhiteSpace(key)) yield return "id:" + key;
    }

    private static IEnumerable<string> Keys(InstalledApp app) => Keys(app.Id, app.AliasIds, app.ExecutablePath);
    private static IEnumerable<string> Keys(Binding binding) => Keys(binding.AppId, binding.AliasIds, binding.ExecutablePath);

    internal static void RememberUnlink(Settings settings, Binding binding, InstalledApp? app)
    {
        var keys = Keys(binding).Concat(app == null ? [] : Keys(app));
        settings.UnlinkedSoftware = settings.UnlinkedSoftware.Union(keys, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static List<SoftwareMatch> Discover(Settings settings, IEnumerable<InstalledApp> installed, Repository[] source)
    {
        var suggest = AppMatcher.Prepare(source);
        var bound = settings.Bindings.SelectMany(Keys).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var unlinked = settings.UnlinkedSoftware.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var results = new List<SoftwareMatch>();
        foreach (var app in installed)
        {
            if (string.IsNullOrWhiteSpace(app.Id) || Keys(app).Any(bound.Contains)) continue;
            var candidates = suggest(app);
            if (candidates.Count == 0)
                candidates = source.Where(repo => RepositoryLookup.IsProjectMention(repo, app.Name)).Take(8)
                    .Select(repo => new AppMatch(repo.FullName, "简介包含软件名，请确认", false)).ToList();
            var reliable = candidates is [{ Reliable: true } match] && Rules.ValidRepository(match.Repository)
                && FollowLists.IsVisible(settings, match.Repository) && !Keys(app).Any(unlinked.Contains);
            results.Add(new(app, candidates, reliable));
        }
        return results;
    }

    public static List<Binding> AddReliable(Settings settings, IEnumerable<SoftwareMatch> matches) =>
        settings.AutoBindMatchedSoftware
            ? Add(settings, matches.Where(row => row.Preselected).Select(row => (row.App, row.First!.Repository)))
            : [];

    public static List<Binding> Add(Settings settings, IEnumerable<(InstalledApp App, string Repository)> selected)
    {
        var bound = settings.Bindings.SelectMany(Keys).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var added = new List<Binding>();
        foreach (var (app, repository) in selected)
        {
            var address = RepositoryLookup.Address(repository);
            if (address.Length == 0 || string.IsNullOrWhiteSpace(app.Id) || Keys(app).Any(bound.Contains)) continue;
            var binding = new Binding { AppId = app.Id, Repository = address };
            InstalledIdentity.Remember(binding, app);
            bound.UnionWith(Keys(binding));
            added.Add(binding);
        }
        settings.Bindings.AddRange(added);
        return added;
    }
}
