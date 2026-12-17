namespace Gitstar.Desktop;

public partial class MainWindow
{
    private async Task<bool> SaveSource(Release release, string path, string account, TransferState state,
        Operation? parent = null, CancellationToken token = default)
    {
        if (account != PackagesKey || exit || quitting) return false;
        var saved = false;
        await Execute("源码下载", $"{release.Repository} · {release.Tag}", async ct => {
            ct.ThrowIfCancellationRequested();
            if (account != PackagesKey) throw new OperationCanceledException();
            var op = currentOperation.Value!;
            op.Repository = release.Repository;
            op.Tag = release.Tag;
            op.File = path;
            state.Stage("正在下载源码");
            try
            {
                await SourceArchive.Save(api, store, release, path, (bytes, total) => {
                    state.Indeterminate = total <= 0;
                    state.Downloaded(bytes, total);
                    model.Status = $"正在下载源码 {release.Repository} · {state.Detail}";
                }, () => state.Stage("正在校验源码"), ct);
                op.Results.Add("成功：" + path);
                model.Status = "源码已保存：" + path;
                state.Detail = path;
                state.Finish("源码已保存");
                saved = true;
            }
            catch { state.Finish(""); throw; }
        }, background: parent != null, resources: ["file:" + path.ToUpperInvariant()], transfer: state,
            parentToken: token, parentStopReason: () => parent == null ? "取消" : taskCoordinator.StopReason(parent.Id));
        return saved;
    }

    private async Task<string> BatchSources(IEnumerable<Release> selected, string root, string account,
        Operation parent, CancellationToken ct)
    {
        var latestOnly = settings.KeepLatestSource;
        var versions = selected.DistinctBy(r => (r.Repository.ToUpperInvariant(), r.Tag));
        if (latestOnly)
            versions = versions.GroupBy(r => r.Repository, StringComparer.OrdinalIgnoreCase)
                .Select(group => DownloadVersionRules.Default(group)!);
        var list = versions.ToArray();
        int saved = 0;
        await RepositoryChecks.Run(Enumerable.Range(0,list.Length).Select(n=>n.ToString()).ToArray(), async (index, token) => {
            var release = list[int.Parse(index)];
            var label = $"源码 {release.Repository} · {release.Tag}";
            try
            {
                var path = SourceArchive.Target(root, release, !latestOnly);
                var ok = await SaveSource(release, path, account, new TransferState(), parent, token);
                token.ThrowIfCancellationRequested();
                if (ok) saved++;
                parent.Results.Add(ok ? $"成功：{label} · {path}" : $"待处理：{label} · 请查看源码下载任务");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            { parent.Results.Add($"待处理：{label} · {ex.Message}"); }
        }, ct, concurrency:4);
        return $" · 源码已保存 {saved}/{list.Length}";
    }
}
