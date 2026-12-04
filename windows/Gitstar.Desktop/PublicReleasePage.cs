using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Gitstar.Desktop;

// These selectors describe GitHub's rendered release and its separate attachment fragment.
// The fragment is the only source of download links; links in author-written notes are text.
internal static class PublicReleasePage
{
    private static readonly TimeSpan MatchLimit = TimeSpan.FromSeconds(2);
    private const RegexOptions Html = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline;
    private const string Attributes = """(?:"[^"]*"|'[^']*'|[^"'<>])*""";
    private static readonly Regex Div = new(@"<(?<closing>/?)div(?=\s|>)(?<attributes>" + Attributes + ")>", Html, MatchLimit);
    private static readonly Regex RelativeTime = new(@"<relative-time\b(?<attributes>" + Attributes + ")>", Html, MatchLimit);
    private static readonly Regex Fragment = new(@"<include-fragment\b(?<attributes>" + Attributes + ")>", Html, MatchLimit);
    private static readonly Regex Item = new(@"<li\b(?<attributes>" + Attributes + @")>(?<content>.*?)</li\s*>", Html, MatchLimit);
    private static readonly Regex Link = new(@"<a\b(?<attributes>" + Attributes + ")>", Html, MatchLimit);
    private static readonly Regex Copy = new(@"<clipboard-copy\b(?<attributes>" + Attributes + ")>", Html, MatchLimit);
    private static readonly Regex SizeText = new(@"<span\b" + Attributes + @">\s*(?<amount>[\d.]+)\s*(?<unit>bytes?|[KMGT]i?B)\s*</span\s*>", Html, MatchLimit);
    private static readonly Regex Hidden = new(@"<!--.*?-->|<(?<tag>script|style|template|svg)\b" + Attributes + @">.*?</\k<tag>\s*>", Html, MatchLimit);
    private static readonly Regex Tag = new(@"<(?<closing>/?)\s*(?<name>[a-z][\w-]*)\b(?<attributes>" + Attributes + ")>", Html, MatchLimit);
    private static readonly Regex Attribute = new("""(?:^|\s)(?<name>[\w:-]+)\s*=\s*(?:"(?<value>[^"]*)"|'(?<value>[^']*)'|(?<value>[^"'=<>\s]+))""", Html, MatchLimit);

    internal static bool GitHubUrl(Uri url) =>
        url.Scheme == "https" && url.Host == "github.com" && url.IsDefaultPort && url.UserInfo.Length == 0
        && url.Query.Length == 0 && url.Fragment.Length == 0;

    private static string Value(Match element, string name)
    {
        foreach (Match match in Attribute.Matches(element.Groups["attributes"].Value))
            if (match.Groups["name"].Value.Equals(name, StringComparison.OrdinalIgnoreCase))
                return WebUtility.HtmlDecode(match.Groups["value"].Value);
        return "";
    }

    internal static Uri? AttachmentsUri(string html, Uri releaseUrl, string repo, string tag)
    {
        var prefix = "/" + repo + "/releases/expanded_assets/";
        foreach (Match fragment in Fragment.Matches(html))
        {
            var source = Value(fragment, "src");
            if (Uri.TryCreate(releaseUrl, source, out var uri) && GitHubUrl(uri)
                && uri.AbsolutePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                && Uri.UnescapeDataString(uri.AbsolutePath[prefix.Length..]) == tag) return uri;
        }
        return null;
    }

    internal static Release ReadRelease(string repo, string tag, Uri url, string html, List<Asset> assets)
    {
        var usableHtml = Hidden.Replace(html, "");
        var body = Div.Matches(usableHtml).FirstOrDefault(div =>
            Value(div, "data-test-selector") == "body-content" &&
            Value(div, "class").Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains("markdown-body"));
        var notes = "";
        if (body != null)
        {
            var start = body.Index + body.Length;
            var depth = 1;
            for (var node = Div.Match(usableHtml, start); node.Success; node = node.NextMatch())
            {
                depth += node.Groups["closing"].Length == 0 ? 1 : -1;
                if (depth != 0) continue;
                notes = ReadNotes(usableHtml[start..node.Index]);
                break;
            }
        }
        var published = DateTimeOffset.MinValue;
        if (body != null)
        {
            var time = RelativeTime.Matches(usableHtml[..body.Index]).LastOrDefault();
            if (time != null && DateTimeOffset.TryParse(Value(time, "datetime"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
                published = parsed;
        }
        // A stable negative ID has no meaning in the REST API. It keeps saved download entries specific to this tag.
        return new(Identity(repo, tag, ""), repo, tag, tag, notes, false, published, url.AbsoluteUri, assets) { IsLatest = true };
    }

    private static string ReadNotes(string html)
    {
        var text = Tag.Replace(html, element =>
        {
            var tag = element.Groups["name"].Value.ToLowerInvariant();
            if (tag == "li" && element.Groups["closing"].Length == 0) return "\n- ";
            if (tag == "img") return Value(element, "alt");
            if (tag is "br" or "p" or "li" or "h1" or "h2" or "h3" or "h4" or "h5" or "h6" or "div" or "pre" or "tr" or "summary") return "\n";
            if (tag is "td" or "th") return " ";
            return "";
        });
        var lines = WebUtility.HtmlDecode(text).ReplaceLineEndings("\n").Split('\n').Select(line => line.Trim());
        var result = string.Join("\n", lines.Where(line => line.Length > 0));
        return result.Length <= 100000 ? result : result[..100000].TrimEnd() + "\n…";
    }

    internal static List<Asset> ReadAssets(string repo, string tag, Uri location, string html)
    {
        var assets = new List<Asset>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match item in Item.Matches(Hidden.Replace(html, "")))
        {
            if (!Value(item, "class").Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains("Box-row")) continue;
            var content = item.Groups["content"].Value;
            foreach (Match link in Link.Matches(content))
            {
                var address = Value(link, "href");
                var prefix = "/" + repo + "/releases/download/";
                if (!Uri.TryCreate(location, address, out var url) || !GitHubUrl(url) ||
                    !url.AbsolutePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                var tail = url.AbsolutePath[prefix.Length..];
                var split = tail.LastIndexOf('/');
                if (split < 1 || Uri.UnescapeDataString(tail[..split]) != tag) continue;
                var name = Uri.UnescapeDataString(tail[(split + 1)..]);
                try { PackageRules.OriginalFileName(name); } catch (ArgumentException) { continue; }
                var sizes = SizeText.Match(content);
                if (!sizes.Success || !double.TryParse(sizes.Groups["amount"].Value, CultureInfo.InvariantCulture, out var number) || number <= 0) continue;
                var unit = sizes.Groups["unit"].Value.ToUpperInvariant()[0];
                var estimated = number * (unit switch { 'K' => 1024d, 'M' => 1048576d, 'G' => 1073741824d, 'T' => 1099511627776d, _ => 1d });
                if (estimated >= long.MaxValue || !names.Add(name)) continue;
                var digest = Copy.Matches(content).Select(copy => Value(copy, "value")).FirstOrDefault(ValidDigest);
                assets.Add(new(Identity(repo, tag, name), name, Math.Max(1, (long)estimated), url.AbsoluteUri, digest) { SizeIsApproximate = true });
                break;
            }
            if (assets.Count == 1024) break;
        }
        return assets;
    }

    private static bool ValidDigest(string value) => value.Length == 71 && value.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)
        && value.Skip(7).All(Uri.IsHexDigit);

    private static long Identity(string repo, string tag, string filename) =>
        BinaryPrimitives.ReadInt64LittleEndian(SHA256.HashData(Encoding.UTF8.GetBytes(repo.ToLowerInvariant() + "\n" + tag + "\n" + filename))) | long.MinValue;
}
