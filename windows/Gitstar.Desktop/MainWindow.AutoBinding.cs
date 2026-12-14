using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using SoftwareBinding = Gitstar.Core.Binding;

namespace Gitstar.Desktop;

public partial class MainWindow
{
    private bool discoveringSoftware;

    private async void AutoBindingDialog(string? previewPath = null)
    {
        if (exit || quitting) return;
        var account = CacheKey;
        if (previewPath == null)
        {
            if (discoveringSoftware) return;
            discoveringSoftware = true;
            try
            {
                model.Status = "正在检测本机软件与用户程序位置…";
                await ScanInstalledAsync();
                if (exit || quitting || account != CacheKey) return;
            }
            catch (Exception error)
            {
                model.Status = "软件检测未完成：" + error.Message;
                DialogMessage.Show(this, model.Status, "Gitstar");
                return;
            }
            finally { discoveringSoftware = false; }
        }

        var source = RepositorySearchSource();
        var matches = SoftwareMatching.Discover(settings, installed, source);
        var added = SoftwareMatching.AddReliable(settings, matches);
        if (added.Count > 0)
        {
            try { PersistBatchBindings(added); }
            catch (Exception error)
            {
                model.Status = "自动关联保存失败，" + error.Message;
                DialogMessage.Show(this, model.Status, "Gitstar");
                return;
            }
            if (previewPath == null) ApplicationExit.Observe(CheckBatchBindings(added, account, automatic: true));
        }
        else model.Status = "本机软件检测完成。";

        var rows = matches.Where(match => !added.Any(binding => binding.AppId == match.App.Id))
            .Select(match => new MatchRow
            {
                App = match.App,
                Choices = match.Candidates.Select(candidate => candidate.Repository).ToArray(),
                Repository = match.First?.Repository ?? "",
                Selected = match.Preselected,
                Reason = match.First is { Reliable: true } && !match.Preselected ? "请手动确认" : match.First?.Reason ?? "待匹配"
            }).OrderByDescending(row => row.Selected).ThenBy(row => row.Repository.Length == 0)
            .ThenBy(row => row.Name, StringComparer.OrdinalIgnoreCase).ToList();

        var form = new Form(this, "自动匹配 / 批量关联", 1030, 700);
        if (added.Count > 0)
        {
            var details = form.Advanced($"已自动关联 {added.Count} 项，查看明细");
            form.Into(details, () => {
                foreach (var binding in added)
                {
                    var location = binding.ExecutablePath.Length > 0 ? binding.ExecutablePath : binding.AppLocation;
                    var suffix = location.Length > 0 ? "  ·  " + location : "";
                    form.Label($"{binding.AppName}  →  {binding.Repository}{suffix}");
                }
                form.Label("可在「软件管理」中修改或解除关联。");
            });
        }
        var searchStatus = ProjectText(settings.AutoBindMatchedSoftware
            ? "其余软件请确认仓库后关联。勾选后可批量搜索 GitHub。自动关联可在「设置 → 检查与消息」关闭。"
            : "自动关联已关闭。勾选软件后可批量搜索 GitHub，也可粘贴仓库地址。点击「关联所选」保存。", 12, true);
        searchStatus.Margin = new Thickness(0, 5, 0, 9);
        searchStatus.TextWrapping = TextWrapping.Wrap;
        System.Windows.Automation.AutomationProperties.SetLiveSetting(searchStatus, System.Windows.Automation.AutomationLiveSetting.Polite);
        form.Fields.Children.Add(searchStatus);
        var batch = new Button { Content = "批量搜索 GitHub", Padding = new Thickness(13, 7, 13, 7) };
        batch.ToolTip = "按已勾选软件的名称搜索 GitHub，包括被筛选隐藏的勾选项。";
        form.HeaderAction(batch);
        var filter = form.Text("搜索本机软件");
        var table = new DataGrid
        {
            AutoGenerateColumns = false, CanUserAddRows = false, CanUserDeleteRows = false,
            MinHeight = 180, MaxHeight = 410, Margin = new Thickness(0, 2, 0, 0),
            HeadersVisibility = DataGridHeadersVisibility.Column, RowHeaderWidth = 0,
            SelectionMode = DataGridSelectionMode.Single, EnableRowVirtualization = true
        };
        var checkBox = new FrameworkElementFactory(typeof(CheckBox));
        checkBox.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        checkBox.SetValue(FrameworkElement.MarginProperty, new Thickness(0));
        checkBox.SetValue(System.Windows.Automation.AutomationProperties.NameProperty, "加入本次关联");
        checkBox.SetBinding(System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty,
            new System.Windows.Data.Binding(nameof(MatchRow.Selected)) { Mode = BindingMode.TwoWay, UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged });
        table.Columns.Add(new DataGridTemplateColumn
        {
            Header = "关联", Width = 55, CellTemplate = new DataTemplate { VisualTree = checkBox }, IsReadOnly = true
        });
        table.Columns.Add(new DataGridTextColumn
        {
            Header = "本机软件", Width = new DataGridLength(1, DataGridLengthUnitType.Star), MinWidth = 95,
            Binding = new System.Windows.Data.Binding(nameof(MatchRow.Name)), IsReadOnly = true
        });
        var versionStyle = new Style(typeof(TextBlock));
        versionStyle.Setters.Add(new Setter(TextBlock.TextAlignmentProperty, TextAlignment.Right));
        versionStyle.Setters.Add(new Setter(TextBlock.MarginProperty, new Thickness(0, 0, 10, 0)));
        table.Columns.Add(new DataGridTextColumn
        {
            Header = "当前版本", Width = 90, Binding = new System.Windows.Data.Binding(nameof(MatchRow.Version)), IsReadOnly = true,
            ElementStyle = versionStyle,
            HeaderStyle = new Style(typeof(System.Windows.Controls.Primitives.DataGridColumnHeader),
                (Style)form.FindResource(typeof(System.Windows.Controls.Primitives.DataGridColumnHeader)))
            {
                Setters = { new Setter(Control.HorizontalContentAlignmentProperty, HorizontalAlignment.Right) }
            }
        });
        var repositoryColumn = new DataGridTemplateColumn
        {
            Header = "GitHub 仓库", Width = new DataGridLength(1.6, DataGridLengthUnitType.Star), MinWidth = 170,
            CellTemplate = BatchRepositoryPicker.CellTemplate(), IsReadOnly = true
        };
        table.Columns.Add(repositoryColumn);
        var reasonStyle = new Style(typeof(TextBlock));
        reasonStyle.Setters.Add(new Setter(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis));
        reasonStyle.Setters.Add(new Setter(ToolTipProperty, new System.Windows.Data.Binding(nameof(MatchRow.Reason))));
        var reasonColumn = new DataGridTextColumn
        {
            Header = "匹配依据", Width = 145, Binding = new System.Windows.Data.Binding(nameof(MatchRow.Reason)),
            IsReadOnly = true, ElementStyle = reasonStyle
        };
        table.Columns.Add(reasonColumn);
        form.SizeChanged += (_, _) => reasonColumn.Visibility = form.ActualWidth < 680 ? Visibility.Collapsed : Visibility.Visible;
        form.Fields.Children.Add(table);

        var empty = ProjectText("没有符合筛选条件的软件。", 13, true);
        empty.Margin = new Thickness(4, 12, 0, 0);
        form.Fields.Children.Add(empty);
        Func<string, CancellationToken, Task<GitHubClient.RepositorySearchPage>> search = previewPath == null ? api.SearchRepositories : BatchRepositorySmokeSearch;
        var picker = new BatchRepositoryPicker(form, table, source, search);
        var batchQueries = new Dictionary<string, GitHubClient.RepositorySearchPage>(StringComparer.OrdinalIgnoreCase);
        CancellationTokenSource? batchRequest = null;
        var closed = false;
        var clear = form.Action("取消勾选", () =>
        {
            foreach (var row in rows) row.Selected = false;
            return Task.CompletedTask;
        });
        clear.IsEnabled = false;
        form.Action("手动添加软件", () => { form.Close(); BindingDialog(); return Task.CompletedTask; });
        form.Action("关闭", () => { form.Close(); return Task.CompletedTask; });
        var save = form.Action("关联所选", async () =>
        {
            table.CommitEdit();
            table.CommitEdit(DataGridEditingUnit.Row, true);
            if (account != CacheKey) throw new IOException("账号已改变，请重新打开关联窗口。");
            var selected = RowsReadyForBinding().ToArray();
            if (selected.Length == 0) throw new IOException("请勾选需要关联的软件。");
            foreach (var row in selected)
            {
                var address = RepositoryLookup.Address(row.Repository);
                if (address.Length == 0) throw new IOException($"请为「{row.Name}」选择仓库或填写完整地址。");
                row.Repository = address;
            }
            form.Close();
            await ApplyBatchBindings(selected, account);
        }, true);

        var view = new ListCollectionView(rows);
        table.ItemsSource = view;
        IEnumerable<MatchRow> RowsReadyForBinding() => rows.Where(row => row.Selected && !row.AwaitingRepositoryChoice);

        void UpdateCount()
        {
            var selected = rows.Count(row => row.Selected);
            var ready = RowsReadyForBinding().ToArray();
            var awaiting = selected - ready.Length;
            var saveLabel = awaiting > 0 ? "关联已确认" : "关联所选";
            save.Content = ready.Length > 0 ? $"{saveLabel}（{ready.Length}）" : saveLabel;
            save.IsEnabled = ready.Length > 0 && ready.All(row => RepositoryLookup.Address(row.Repository).Length > 0);
            batch.IsEnabled = batchRequest == null ? selected > 0 : !batchRequest.IsCancellationRequested;
            batch.Content = batchRequest == null ? "批量搜索 GitHub" : batchRequest.IsCancellationRequested ? "正在取消…" : "取消搜索";
            clear.IsEnabled = selected > 0;
            var visibleSelected = view.Cast<MatchRow>().Count(row => row.Selected);
            var other = selected > visibleSelected ? $"，含筛选外 {selected - visibleSelected} 项" : "";
            var pending = awaiting > 0 ? $" · {awaiting} 项待选仓库" : "";
            form.Footnote($"显示 {view.Count}/{rows.Count} 项 · 已勾选 {selected} 项{other}{pending}");
        }
        form.Closed += (_, _) =>
        {
            closed = true;
            if (batchRequest != null) ApplicationExit.Cancel(batchRequest);
        };
        batch.Click += async (_, _) =>
        {
            if (batchRequest != null)
            {
                ApplicationExit.Cancel(batchRequest);
                UpdateCount();
                return;
            }

            var selected = rows.Where(row => row.Selected).ToArray();
            if (closed || selected.Length == 0) return;
            if (account != CacheKey)
            {
                searchStatus.Text = "账号已改变，请重新打开关联窗口。";
                return;
            }

            picker.Close();
            using var request = new CancellationTokenSource();
            batchRequest = request;
            UpdateCount();
            try
            {
                if (previewPath == null) UseFeature(UsageFeature.RepositorySearch);
                await SearchCheckedRepositories(selected, search, batchQueries, message =>
                {
                    if (!closed) searchStatus.Text = message;
                }, request.Token);
            }
            finally
            {
                batchRequest = null;
                if (!closed) UpdateCount();
            }
        };
        void Filter()
        {
            picker.Close();
            var query = filter.Text.Trim();
            view.Filter = item => item is MatchRow row && (query.Length == 0
                || SearchText.Score(row.Name, query) > 0 || row.Repository.Contains(query, StringComparison.OrdinalIgnoreCase));
            empty.Text = rows.Count == 0 ? "没有待关联的软件。" : "没有符合筛选条件的软件。";
            empty.Visibility = view.IsEmpty ? Visibility.Visible : Visibility.Collapsed;
            table.Visibility = view.IsEmpty ? Visibility.Collapsed : Visibility.Visible;
            UpdateCount();
        }
        filter.TextChanged += (_, _) => Filter();
        foreach (var row in rows) row.PropertyChanged += (_, e) =>
        {
            if (!closed && e.PropertyName is (nameof(MatchRow.Selected) or nameof(MatchRow.Repository) or nameof(MatchRow.AwaitingRepositoryChoice))) UpdateCount();
        };
        Filter();
        if (previewPath != null) AttachBatchBindingSmoke(form, table, repositoryColumn, filter, batch, searchStatus, save, picker, rows, previewPath);
        form.ShowDialog();
    }

    private static async Task SearchCheckedRepositories(IReadOnlyList<MatchRow> selected,
        Func<string, CancellationToken, Task<GitHubClient.RepositorySearchPage>> search,
        Dictionary<string, GitHubClient.RepositorySearchPage> batchQueries, Action<string> report, CancellationToken ct)
    {
        foreach (var row in selected) row.RequireRepositoryChoice();
        var completed = 0;
        var found = 0;
        var failed = 0;
        var heading = "批量搜索完成";
        foreach (var row in selected)
        {
            var reason = "GitHub 未找到匹配";
            var stopped = false;
            try
            {
                ct.ThrowIfCancellationRequested();
                var queries = RepositoryLookup.SoftwareSearchQueries(row.App);
                if (queries.Length == 0) reason = "没有可用的搜索词";
                foreach (var query in queries)
                {
                    if (!batchQueries.TryGetValue(query, out var page))
                    {
                        report($"正在搜索 GitHub · {completed}/{selected.Count} 项 · {query}");
                        page = await search(query, ct).WaitAsync(ct);
                        ct.ThrowIfCancellationRequested();
                        batchQueries.Add(query, page);
                    }
                    if (page.Items.Count == 0) continue;

                    row.SetBatchSearchPage(page);
                    reason = $"GitHub 找到 {page.Items.Count} 个候选";
                    if (!query.Equals(row.Name.Trim(), StringComparison.OrdinalIgnoreCase)) reason += $" · {query}";
                    found++;
                    break;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                reason = heading = "搜索已取消";
                stopped = true;
            }
            catch (GitHubRateLimitException error)
            {
                reason = error.Message;
                heading = "GitHub 搜索受限。" + reason + " 已知地址可直接粘贴关联。";
                stopped = true;
            }
            catch (Exception error)
            {
                reason = "搜索失败 · " + error.Message;
                failed++;
            }

            if (row.AwaitingRepositoryChoice) row.Reason = reason;
            if (stopped) break;
            completed++;
        }

        var missing = completed - found - failed;
        var details = $"{heading} · 已处理 {completed}/{selected.Count} 项，{found} 项有候选"
            + (missing > 0 ? $"，{missing} 项无匹配" : "") + (failed > 0 ? $"，{failed} 项失败" : "");
        report(details + (found > 0 ? "。点击软件行的「候选」选择仓库。" : "。"));
    }

    private async Task ApplyBatchBindings(IReadOnlyList<MatchRow> selected, string account)
    {
        if (quitting || exit || account != CacheKey) return;
        var saved = SoftwareMatching.Add(settings, selected.Select(row => (row.App, row.Repository)));
        if (saved.Count == 0)
        {
            model.Status = "所选软件已有本机关联。";
            return;
        }
        PersistBatchBindings(saved);
        await CheckBatchBindings(saved, account, automatic: false);
    }

    private void PersistBatchBindings(List<SoftwareBinding> saved)
    {
        try { store.Set("settings", settings); }
        catch { settings.Bindings.RemoveAll(saved.Contains); throw; }
        if (installedFresh) SaveInstalledSnapshot();
        PlanUpdates();
        Display();
    }

    private async Task CheckBatchBindings(List<SoftwareBinding> saved, string account, bool automatic)
    {
        var client = api;
        var guest = client.Token.Length == 0;
        var names = saved.Select(binding => binding.Repository).Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(name => !FollowLists.IsRemoved(settings, name)).ToArray();
        if (names.Length == 0)
        {
            model.Status = $"已保存 {saved.Count} 项关联。请从关注历史恢复相应仓库后检查更新。";
            return;
        }
        var savedStatus = automatic ? $"已自动关联 {saved.Count} 项" : $"已保存 {saved.Count} 项关联";
        model.Status = savedStatus + " · 等待检查版本";
        await Execute("关联", $"{savedStatus}，检查版本", async ct =>
        {
            if (exit || quitting || account != CacheKey || client != api) return;
            var operation = currentOperation.Value!;
            operation.Results.Add("成功：" + savedStatus);
            var rules = settings.Bindings.Select(binding => binding.Snapshot()).ToArray();
            var failures = new List<string>();
            GitHubRateLimitException? limit = null;
            var checkedCount = 0;
            var publicCount = 0;
            async Task Check(string name, CancellationToken token)
            {
                if (!guest && limit != null) return;
                model.Status = $"{savedStatus} · 正在检查 {checkedCount}/{names.Length} 个仓库";
                try
                {
                    var started = DateTimeOffset.UtcNow;
                    var check = await client.CheckSoftwareReleases(name, token, rules);
                    token.ThrowIfCancellationRequested();
                    if (exit || quitting || account != CacheKey || client != api) throw new OperationCanceledException(token);
                    ApplySoftwareReleases(name, check, started);
                    checkedCount++;
                    if (check.PublicVersion != null) publicCount++;
                }
                catch (GitHubRateLimitException error)
                {
                    limit ??= error;
                    if (guest) ScheduleGuestSoftwareCheck(error.RetryAt);
                }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    failures.Add(name + "：" + error.Message);
                }
            }
            try { await RepositoryChecks.Run(names, Check, ct, concurrency: 4); }
            finally
            {
                if (!quitting && account == CacheKey)
                {
                    SaveCache();
                    RebuildGroups(false);
                    PlanUpdates();
                    Display();
                }
            }
            var pending = names.Length - checkedCount - failures.Count;
            if (limit != null) operation.Results.Add($"待处理：{pending} 个仓库待检查。{limit.Message}");
            if (publicCount > 0) operation.Results.Add($"成功：从公开发布页核对 {publicCount} 个正式版。");
            foreach (var failure in failures) operation.Results.Add("待处理：" + failure);
            model.Status = savedStatus + (checkedCount > 0 ? $" · 已检查 {checkedCount} 个仓库" : "")
                + (publicCount > 0 ? $" · {publicCount} 个仓库的版本来自公开发布页" : "")
                + (limit != null ? $" · {pending} 个仓库待补查。{limit.Message}" : "")
                + (failures.Count > 0 ? $" · {failures.Count} 个仓库暂未核对，可点「检查更新」。" + string.Join("；", failures.Take(2)) : "");
        }, background: automatic);
    }
}
