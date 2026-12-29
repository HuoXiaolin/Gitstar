namespace Gitstar.Desktop;

public sealed partial class GitHubClient
{
    internal string ProjectWriteBlocker(ManagedProject project)
    {
        if (Token.Length == 0) return "请先登录 GitHub。";
        if (project.Archived) return "仓库已归档，请在 GitHub 取消归档后刷新项目。";
        lock (credentialSync)
        {
            // Only restrict on a known OAuth grant. Other token types may not expose scopes.
            if (oauthScopes is { Length: > 0 } scopes && !scopes.Contains("repo", StringComparer.OrdinalIgnoreCase)
                && (project.Private || !scopes.Contains("public_repo", StringComparer.OrdinalIgnoreCase)))
                return "当前授权缺少仓库写入范围，请重新授权 GitHub。";
        }
        return project.CanPush ? "" : "当前账号只有读取权限，请联系仓库管理员授予写入权限后重新检测。";
    }

    internal static void CheckProjectIdentity(ManagedProject expected, ManagedProject current)
    {
        if (!expected.FullName.Equals(current.FullName, StringComparison.OrdinalIgnoreCase)
            || expected.Id > 0 && expected.Id != current.Id)
            throw new IOException("仓库已更名、转移或重建，请刷新项目列表，核对源码和发行目录后再操作。");
    }

    internal void CheckProjectWrite(ManagedProject expected, ManagedProject current)
    {
        CheckProjectIdentity(expected, current);
        var reason = ProjectWriteBlocker(current);
        if (reason.Length != 0) throw new IOException(reason);
    }

    internal async Task VerifyProjectWrite(ManagedProject expected, CancellationToken ct)
    {
        if (Token.Length == 0) throw new IOException("请先登录 GitHub。");
        var current = await Project(expected.FullName, ct);
        CheckProjectWrite(expected,current);
    }
}
