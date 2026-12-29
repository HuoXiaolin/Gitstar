using System.IO.Compression;
using System.Security.Cryptography;

namespace Gitstar.Desktop;

public sealed partial class GitHubClient
{
    internal async Task<HttpResponseMessage> OpenSource(Release release, CancellationToken ct)
    {
        Validate(release.Repository);
        var tag = release.Tag;
        if (string.IsNullOrWhiteSpace(tag) || tag.Split('/').Any(s => s is "" or "." or "..") || tag.Contains('\\'))
            throw new IOException("无法识别源码标签。");
        var reference = string.Join("/", tag.Split('/').Select(Uri.EscapeDataString));
        var sourceRef = release.Id == -1 ? "HEAD" : "refs/tags/" + reference;
        var auth = Token;
        var url = new Uri($"https://codeload.github.com/{release.Repository}/zip/{sourceRef}");
        if (auth.Length > 0)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get,
                $"https://api.github.com/repos/{release.Repository}/zipball/{sourceRef}");
            request.Headers.Authorization = new("Bearer", auth);
            using var redirect = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (redirect.StatusCode == System.Net.HttpStatusCode.Found)
            {
                if (redirect.Headers.Location is not { IsAbsoluteUri: true, Scheme: "https", Host: "codeload.github.com", IsDefaultPort: true } location)
                    throw new IOException("源码下载地址无效。");
                url = location;
            }
            else if ((int)redirect.StatusCode is not (403 or 429))
                throw new IOException($"获取源码地址失败（HTTP {(int)redirect.StatusCode}）。");
        }
        // Never forward the API credential to the archive host.
        return await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
    }
}

internal static class SourceArchive
{
    private record Receipt(string Repository, string Tag, DateTimeOffset Published, bool Preview, string Hash);

    internal static string SourceFolder(string folder)
    {
        if (!Path.IsPathFullyQualified(folder)) throw new IOException("请选择完整的下载目录。");
        var root = Path.GetFullPath(folder);
        var parent = Directory.GetParent(Path.TrimEndingDirectorySeparator(root))?.FullName ?? root;
        return Path.Combine(parent, "Gitstar_Source");
    }

    internal static string Target(string folder, Release release, bool versioned)
    {
        GitHubClient.Validate(release.Repository);
        var name = release.Repository.Replace('/', '_');
        if (release.Id == -1) name += "@HEAD";
        else if (versioned)
        {
            var tag = new string(release.Tag.Take(60).Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c).ToArray());
            name += $"@{tag}-{release.Id}";
        }
        return Path.Combine(SourceFolder(folder), PackageRules.OriginalFileName(name + ".zip"));
    }

    private static async Task<string> Hash(string path, CancellationToken ct)
    {
        await using var file = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(file, ct));
    }

    internal static async Task Save(GitHubClient api, LocalStore store, Release release, string target,
        Action<long,long> progress, Action verifying, CancellationToken ct)
    {
        string key = "source-zip/" + target.ToUpperInvariant();
        var old = store.Get<Receipt?>(key, null);
        bool exists = File.Exists(target);
        if (exists)
        {
            if (old == null || !string.Equals(old.Repository, release.Repository, StringComparison.OrdinalIgnoreCase))
                throw new IOException("同名文件未由此仓库保存，请先移走或重命名已有文件。");
            if (old.Tag != release.Tag && ReleaseSelection.Compare(release.Tag, release.Published, old.Tag, old.Published,
                prerelease: release.Prerelease, otherPrerelease: old.Preview) < 0)
                throw new IOException("已保留较新的源码。请关闭「只保留最新源码」后另存旧版。");
        }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        using var response = await Open();
        async Task<HttpResponseMessage> Open()
        {
            try { return await api.OpenSource(release, timeout.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new IOException("获取源码超时，请重试。"); }
        }
        response.EnsureSuccessStatusCode();
        var directory = Path.GetDirectoryName(target)!;
        Directory.CreateDirectory(directory);
        string temp = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".part");
        try
        {
            await using (var input = await response.Content.ReadAsStreamAsync(timeout.Token))
            await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
            {
                long total = response.Content.Headers.ContentLength ?? -1, received = 0, next = 0;
                byte[] buffer = new byte[81920];
                int count;
                while ((count = await input.ReadAsync(buffer, timeout.Token)) > 0)
                {
                    timeout.CancelAfter(TimeSpan.FromMinutes(2));
                    await output.WriteAsync(buffer.AsMemory(0, count), ct);
                    received += count;
                    if (Environment.TickCount64 >= next) { progress(received, total); next = Environment.TickCount64 + 120; }
                }
                if (total >= 0 && total != received) throw new IOException("源码下载不完整。");
            }
            verifying();
            await Task.Run(() => {
                using var zip = ZipFile.OpenRead(temp);
                if (!zip.Entries.Any(e => e.Name.Length > 0)) throw new InvalidDataException("源码压缩包为空。");
                var buffer = new byte[81920];
                foreach (var entry in zip.Entries)
                {
                    ct.ThrowIfCancellationRequested();
                    using var stream = entry.Open();

                    long size = 0;
                    int n;
                    while ((n = stream.Read(buffer)) > 0) { size += n; ct.ThrowIfCancellationRequested(); }
                    if (size != entry.Length) throw new InvalidDataException("源码压缩包不完整。");
                }
            }, ct);
            var receipt = new Receipt(release.Repository, release.Tag, release.Published, release.Prerelease, await Hash(temp, ct));
            if (exists && await Hash(target, ct) != old!.Hash) throw new IOException("本地源码 ZIP 已修改，已保留原文件。");
            ct.ThrowIfCancellationRequested();
            File.Move(temp, target, exists);
            store.Set(key, receipt);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new IOException("源码下载超时，请重试。"); }
        finally { File.Delete(temp); }
    }
}
