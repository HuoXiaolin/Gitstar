namespace Gitstar.Desktop;

internal sealed class GitOwnershipException(string repositoryRoot) :
    IOException("Git 检测到此仓库由其他 Windows 账号持有。请核对仓库目录并修复 Git 权限。")
{
    public string RepositoryRoot { get; } = repositoryRoot;
}

public sealed partial class GitWorkspace
{
    private const string DubiousOwnershipPrefix = "fatal: detected dubious ownership in repository at '";
    private static readonly SemaphoreSlim TrustWriteLock = new(1, 1);

    private static string? FindRepositoryFolder(string folder)
    {
        for (var directory = new DirectoryInfo(folder); directory != null; directory = directory.Parent)
        {
            var marker = Path.Combine(directory.FullName, ".git");
            if (Directory.Exists(marker) || File.Exists(marker)) return directory.FullName;
        }
        return null;
    }

    internal static GitOwnershipException? IdentifyOwnershipError(string folder, string error)
    {
        using var lines = new StringReader(error);
        while (lines.ReadLine() is string line)
        {
            if (line.Length <= DubiousOwnershipPrefix.Length + 1 ||
                !line.StartsWith(DubiousOwnershipPrefix, StringComparison.Ordinal) || !line.EndsWith('\''))
                continue;
            var reported = line[DubiousOwnershipPrefix.Length..^1];
            if (reported.Contains('*') || reported.Any(char.IsControl) || !Path.IsPathFullyQualified(reported))
                return null;

            string root;
            try { root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(reported)); }
            catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException) { return null; }

            var expected = FindRepositoryFolder(folder);
            return expected != null && ProjectAutomationPaths.SamePath(root, expected) ? new GitOwnershipException(root) : null;
        }
        return null;
    }

    internal async Task<string> ReadRepositoryRoot(string folder, CancellationToken ct) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(await Run(folder, ct, "rev-parse", "--show-toplevel")));

    internal async Task TrustRepository(GitOwnershipException request, CancellationToken ct)
    {
        var root = request.RepositoryRoot;
        if (!Path.IsPathFullyQualified(root) || root.Contains('*') || root.Any(char.IsControl))
            throw new IOException("无法核对要信任的仓库路径。");

        await TrustWriteLock.WaitAsync(ct);
        try
        {
            // Recheck after confirmation. An existing trust entry may already have unblocked the repository.
            try
            {
                await VerifyRoot();
                return;
            }
            catch (GitOwnershipException current) when (ProjectAutomationPaths.SamePath(current.RepositoryRoot, root)) { }

            try
            {
                await Run(Path.GetTempPath(), ct, "config", "--global", "--add", "safe.directory", root.Replace('\\', '/'));
            }
            catch (GitCommandException ex)
            {
                throw new IOException("写入当前账号的 Git 信任记录失败。请检查 Git 全局配置是否可写。\n" + ex.Message, ex);
            }
            try { await VerifyRoot(); }
            catch (IOException ex)
            {
                throw new IOException("Git 信任记录已保存，重新读取仓库失败。\n" + ex.Message, ex);
            }
        }
        finally { TrustWriteLock.Release(); }

        async Task VerifyRoot()
        {
            var actual = await ReadRepositoryRoot(root, ct);
            if (!ProjectAutomationPaths.SamePath(actual, root))
                throw new IOException("实际 Git 仓库根目录已变化，请重新选择目录。");
        }
    }
}
