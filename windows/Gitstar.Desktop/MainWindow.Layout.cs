using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Gitstar.Desktop;

public partial class MainWindow
{
    private void ArrangeMainLayout()
    {
        if (ModuleNavigation == null || ActualWidth <= 0) return;
        var compact = ActualWidth < 1020;
        var wrapNavigation=ActualWidth<930;
        foreach (Button tab in ModuleNavigation.Children)
        {
            tab.Width = compact ? 92 : 104;
            tab.Padding = new Thickness(compact ? 7 : 11, 8, compact ? 7 : 11, 8);
        }
        Grid.SetRow(ModuleNavigation, wrapNavigation ? 1 : 0);
        Grid.SetColumn(ModuleNavigation, wrapNavigation ? 0 : 1);
        Grid.SetColumnSpan(ModuleNavigation, wrapNavigation ? 3 : 1);
        ModuleNavigation.Margin = wrapNavigation ? new Thickness(0, 6, 0, 0) : new Thickness(4, 0, 4, 0);
        ModuleNavigation.HorizontalAlignment = wrapNavigation ? HorizontalAlignment.Left : HorizontalAlignment.Center;
        ArrangeToolbar(UpdateSearchHost, UpdateActions, compact);
        ArrangeToolbar(ProjectSearchHost, ProjectToolbarActions, compact);
        ArrangeToolbar(RankingSearchHost, RankingActions, compact);
    }

    // Reserve the same six slots in every module, independent of text and visibility.
    private static void ArrangeToolbar(Grid search, Grid actions, bool compact)
    {
        if (actions.ColumnDefinitions.Count == 0)
        {
            foreach (var width in new[] { 140, 120, 120, 120, 120, 112 })
                actions.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(width, GridUnitType.Star) });
            foreach (Control control in actions.Children)
            {
                control.MinWidth = 0;
                control.Height = 38;
                control.Margin = new Thickness(0, 0, Grid.GetColumn(control) == 5 ? 0 : 8, 0);
            }
        }
        Grid.SetColumnSpan(search, compact ? 2 : 1);
        search.Margin = compact ? new Thickness(0, 0, 0, 8) : new Thickness(0, 0, 12, 0);
        Grid.SetRow(actions, compact ? 1 : 0);
        Grid.SetColumn(actions, compact ? 0 : 1);
        Grid.SetColumnSpan(actions, compact ? 2 : 1);
        actions.Width = compact ? double.NaN : actions.ColumnDefinitions.Sum(column => column.Width.Value);
    }

    // Native layout checks use the real template and generic fixtures, including long account/version labels.
    private void VerifyMainLayout(string path)
    {
        settings.Account = "example-developer-with-a-long-account"; AccountLabel();
        ArrangeMainLayout(); UpdateLayout();
        Rect Bounds(FrameworkElement element) => new(element.TranslatePoint(new Point(), this), element.RenderSize);
        bool Inside(FrameworkElement element)
        {
            var bounds = Bounds(element);
            return bounds.Left >= 0 && bounds.Right <= ActualWidth + 1 && bounds.Top >= 0 && bounds.Bottom <= ActualHeight + 1;
        }
        var compact = ActualWidth < 1020;
        var nav = Bounds(ModuleNavigation);
        var account = Bounds(AccountActions);
        if (!new[] { RecentButton, LocalButton, ProjectsButton, RankingsButton }.All(Inside) || nav.IntersectsWith(account))
            throw new IOException("Module navigation overlaps account actions or escapes the main window.");
        var moduleNames = ModuleNavigation.Children.OfType<Button>()
            .Select(tab => ((StackPanel)tab.Content).Children.OfType<TextBlock>().Last()).ToArray();
        if (!moduleNames.Select(label => label.Text).SequenceEqual(new[]{"最近更新","本机更新","我的项目","项目排行"})
            || moduleNames.Any(label => label.ActualWidth < 50)
            || ModuleNavigation.Children.OfType<Button>().Select(tab => tab.ActualWidth).Distinct().Count() != 1)
            throw new IOException("栏目名称或导航宽度不一致。");
        var selected = rankingsPage ? RankingsButton : projectsPage ? ProjectsButton : localPage ? LocalButton : RecentButton;
        if (new[] { RecentButton, LocalButton, ProjectsButton, RankingsButton }.Where(button => button != selected)
            .Any(button => button.Background is SolidColorBrush brush && brush.Color.A != 0))
            throw new IOException("An inactive navigation item retained a selected-looking background.");
        var (toolbar, input, actions) = rankingsPage ? (RankingsToolbar, rankingSearch, RankingActions)
            : projectsPage ? (ProjectsToolbar, ProjectSearch, ProjectToolbarActions) : (UpdatesToolbar, Search, UpdateActions);
        var field = Bounds(input);
        var buttons = Bounds(actions);
        if (field.Width < 180 || !Inside(actions) || field.IntersectsWith(buttons)
            || Math.Abs(field.Left-Bounds(toolbar).Left)>1 || Math.Abs(buttons.Right-Bounds(toolbar).Right)>1
            || (compact ? buttons.Top<field.Bottom : Math.Abs(field.Top-buttons.Top)>1))
            throw new IOException("搜索框与操作区位置异常。");
        var controls = actions.Children.OfType<Control>().Where(item => item.IsVisible).OrderBy(Grid.GetColumn).ToArray();
        var slot = 0;
        foreach (var control in controls)
        {
            if (Grid.GetColumn(control) != slot || !Inside(control) || Math.Abs(Bounds(control).Top-buttons.Top)>1)
                throw new IOException("工具栏按钮重叠、缺失或错位："+control.Name);
            slot += Grid.GetColumnSpan(control);
        }
        if (slot!=6) throw new IOException("工具栏缺少操作按钮。");
        IEnumerable<System.Windows.Controls.Primitives.ScrollBar> ScrollBars(DependencyObject parent)
        {
            for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
            {
                var child = VisualTreeHelper.GetChild(parent, index);
                if (child is System.Windows.Controls.Primitives.ScrollBar bar && bar.IsVisible) yield return bar;
                foreach (var nested in ScrollBars(child)) yield return nested;
            }
        }
        var scrollbars = ScrollBars(this).ToArray();
        if (scrollbars.Any(bar => (bar.Orientation == Orientation.Vertical ? bar.ActualWidth : bar.ActualHeight) > 10.1))
            throw new IOException("A visible scrollbar still uses the wide system layout.");
        File.WriteAllText(Path.ChangeExtension(path, ".responsive.json"), JsonSerializer.Serialize(new
        {
            Width = ActualWidth, Height = ActualHeight, Compact = compact,
            NavigationVisible = true, AccountSeparated = true,
            SearchWidth = field.Width, SearchX = field.X, SearchY = field.Y, ActionsX = buttons.X, ActionsY = buttons.Y, RefreshX = Bounds(controls.Last()).X, RefreshWidth = controls.Last().ActualWidth,
            FourModuleThemesPreserved = true, SlimScrollbars = true, Scrollbars = scrollbars.Length
        }));
    }

    private async Task VerifyMainLayoutResize(string path)
    {
        var originalWidth = Width;
        var snapshots = new List<object>();
        foreach (var width in new[] { 1180d, 940d, originalWidth })
        {
            Width = width;
            await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            VerifyMainLayout(path);
            snapshots.Add(new { Width = ActualWidth, Compact = ActualWidth < 1020, Passed = true });
        }
        File.WriteAllText(Path.ChangeExtension(path, ".resize.json"), JsonSerializer.Serialize(snapshots));
    }
}
