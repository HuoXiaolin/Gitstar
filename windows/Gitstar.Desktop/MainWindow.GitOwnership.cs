using System.Windows;

namespace Gitstar.Desktop;

public partial class MainWindow
{
    private readonly SemaphoreSlim ownershipPrompt = new(1,1);

    private void MarkProjectPending(ManagedProject project, string reason)
    {
        currentOperation.Value?.Results.Add("待处理："+reason);
        model.Status=project.Name+" · "+reason;
    }

    private async Task<T?> ReadWithOwnershipRepair<T>(Window owner, GitWorkspace git, Func<Task<T>> read,
        CancellationToken ct) where T : class
    {
        try { return await read(); }
        catch (GitOwnershipException ex)
        {
            await ownershipPrompt.WaitAsync(ct);
            try
            {
                if (quitting || !owner.IsVisible) return null;
                // A different queued project may already have resolved this trust request.
                try { return await read(); }
                catch (GitOwnershipException latest) when (ProjectAutomationPaths.SamePath(latest.RepositoryRoot,ex.RepositoryRoot))
                {
                    if (!GitOwnershipDialog(owner, git, latest, ct)) return null;
                }
                ct.ThrowIfCancellationRequested();
                return await read();
            }
            finally { ownershipPrompt.Release(); }
        }
    }

    private bool GitOwnershipDialog(Window owner, GitWorkspace git, GitOwnershipException error, CancellationToken ct,
        string? previewPath = null)
    {
        var form = new Form(owner, "修复 Git 仓库权限", 740, 430);
        form.Label("Git 检测到此仓库由其他 Windows 账号持有。请确认你信任这个仓库后再继续。");
        var folder = form.Text("仓库根目录", error.RepositoryRoot);
        folder.IsReadOnly = true;
        folder.ToolTip = error.RepositoryRoot;
        form.Value("当前账号", Environment.UserDomainName + "\\" + Environment.UserName);
        form.Label("确认后，Gitstar 会在当前账号的 Git 配置中信任此目录，并重新读取仓库。");
        var repaired = false;
        var cancel = form.Action("取消", () => { form.Close(); return Task.CompletedTask; });
        cancel.IsCancel = true;
        form.Action("信任此目录并重新检测", async () =>
        {
            cancel.IsEnabled = false;
            try
            {
                form.Footnote("正在写入 Git 信任记录并重新检测…");
                await git.TrustRepository(error, ct);
                repaired = true;
                if (form.IsVisible) form.Close();
            }
            catch (IOException ex) { form.Footnote(ex.Message); }
            finally { cancel.IsEnabled = true; }
        }, true);
        if (previewPath != null) form.RenderPreview(previewPath);
        form.ShowDialog();
        return repaired;
    }

    private async Task RepairProjectGitOwnership(ManagedProject project)
    {
        var workspace = Workspace(project) ?? throw new IOException("请先关联源码目录。");
        if (!await EnsureSourceGit(this)) return;
        var git = new GitWorkspace("");
        var root = await ReadWithOwnershipRepair(this, git,
            () => git.ReadRepositoryRoot(workspace.Folder, scanLifetime.Token), scanLifetime.Token);
        if (root == null) return;
        if (!ProjectAutomationPaths.SamePath(root, workspace.Folder))
            throw new IOException("关联目录已不是 Git 仓库根目录，请重新关联。");
        model.Status = project.Name + " · Git 已能读取仓库。";
    }
}
