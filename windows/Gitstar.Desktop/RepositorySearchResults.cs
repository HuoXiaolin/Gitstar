using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace Gitstar.Desktop;

internal static class RepositorySearchResults
{
    internal record Candidate(Repository Repo, bool Online, RepositoryMatch Match);

    internal static Candidate[] Rank(IEnumerable<Repository> cached, IEnumerable<Repository> online,
        InstalledApp? app, string query, int limit)
    {
        var fresh = online.DistinctBy(repo => repo.FullName, StringComparer.OrdinalIgnoreCase).ToArray();
        var byName = fresh.ToDictionary(repo => repo.FullName, StringComparer.OrdinalIgnoreCase);
        return cached.Concat(fresh).DistinctBy(repo => repo.FullName, StringComparer.OrdinalIgnoreCase)
            .Select(repo =>
            {
                var current = byName.GetValueOrDefault(repo.FullName);
                var displayed = current == null ? repo : current with
                {
                    Updated = current.Updated ?? current.Metadata.Updated ?? repo.Updated ?? repo.Metadata.Updated,
                    Metadata = current.Metadata with { Stars = current.Metadata.Stars ?? repo.Metadata.Stars },
                    Description = current.Description.Length > 0 ? current.Description : repo.Description
                };
                return new Candidate(displayed, current != null, RepositoryLookup.MatchCandidate(displayed, app, query));
            })
            .OrderByDescending(candidate => candidate.Match.Score).Take(limit).ToArray();
    }

    internal static string MatchLabel(RepositoryMatch match) => match.Score is int score ? $"匹配度 {score}%" : "匹配度 —";

    internal static ListBoxItem Row(Candidate candidate)
    {
        var (repo, online, match) = candidate;
        var title = repo.FullName + (online ? " · GitHub" : " · 本机") + (repo.Private ? " · 私有" : "");
        var updated = repo.Updated ?? repo.Metadata.Updated;
        var date = updated is { } value ? value.ToLocalTime().ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) : "—";
        var stars = repo.Metadata.Stars is null ? "Stars —" : repo.Metadata.StarsLabel;
        var metrics = stars + "  ·  更新 " + date;
        var label = MatchLabel(match);

        var heading = new Grid();
        heading.ColumnDefinitions.Add(new ColumnDefinition());
        heading.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var name = Line(title, 13, "Ink");
        name.Margin = new Thickness(0, 0, 8, 0);
        heading.Children.Add(name);
        var score = Line(label, 12, match.Score is >= 80 ? "Accent" : "Muted");
        Grid.SetColumn(score, 1);
        heading.Children.Add(score);

        var body = new StackPanel();
        body.Children.Add(heading);
        var facts = Line(metrics, 12, "Muted");
        facts.Margin = new Thickness(0, 2, 0, 0);
        body.Children.Add(facts);
        if (repo.Description.Length > 0) body.Children.Add(Line(repo.Description, 12, "Muted"));

        var time = updated is { } timestamp ? timestamp.ToLocalTime().ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture) : "待同步";
        var item = new ListBoxItem
        {
            Content = body, Tag = repo, Padding = new Thickness(8, 5, 8, 5),
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            ToolTip = $"{title}\n{label} · {match.Reason}\n{stars} · 仓库更新 {time}" +
                (repo.Description.Length > 0 ? "\n" + repo.Description : "")
        };
        AutomationProperties.SetName(item, $"{title}，{label}，{metrics}");
        AutomationProperties.SetHelpText(item, match.Reason);
        return item;
    }

    private static TextBlock Line(string text, int size, string color)
    {
        var line = new TextBlock { Text = text, FontSize = size, TextTrimming = TextTrimming.CharacterEllipsis };
        line.SetResourceReference(TextBlock.ForegroundProperty, color);
        return line;
    }
}
