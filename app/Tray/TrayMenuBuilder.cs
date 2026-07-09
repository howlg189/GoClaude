using System.Windows;
using System.Windows.Controls;
using GoClaude.App.Bridge;
using GoClaude.App.Projects;

namespace GoClaude.App.Tray;

/// <summary>
/// Builds/rebuilds the dynamic project list section of the tray context menu from
/// ProjectStore, so the tray never drifts from the in-window list.
/// </summary>
public sealed class TrayMenuBuilder
{
    private readonly ContextMenu _menu;
    private readonly ProjectStore _projectStore;
    private readonly Func<BridgeRouter?> _getRouter;
    private readonly Action _showMainWindow;
    private readonly Action _onViewUsage;
    private readonly Action _onExit;

    private readonly MenuItem _viewUsageItem;
    private readonly MenuItem _exitItem;

    public TrayMenuBuilder(
        ContextMenu menu,
        ProjectStore projectStore,
        Func<BridgeRouter?> getRouter,
        Action showMainWindow,
        Action onViewUsage,
        Action onExit)
    {
        _menu = menu;
        _projectStore = projectStore;
        _getRouter = getRouter;
        _showMainWindow = showMainWindow;
        _onViewUsage = onViewUsage;
        _onExit = onExit;

        _viewUsageItem = new MenuItem { Header = "사용량 보기" };
        _viewUsageItem.Click += (_, _) => _onViewUsage();

        _exitItem = new MenuItem { Header = "종료" };
        _exitItem.Click += (_, _) => _onExit();

        Rebuild();
    }

    public void Rebuild()
    {
        _menu.Items.Clear();

        var projects = _projectStore.GetAll();
        if (projects.Count > 0)
        {
            foreach (var project in projects)
            {
                var item = new MenuItem { Header = project.DisplayName, Tag = project.Id };
                item.Click += (_, _) =>
                {
                    _showMainWindow();
                    _getRouter()?.PostTrayOpenProject(project.Id);
                };
                _menu.Items.Add(item);
            }
            _menu.Items.Add(new Separator());
        }

        _menu.Items.Add(_viewUsageItem);
        _menu.Items.Add(new Separator());
        _menu.Items.Add(_exitItem);
    }
}
