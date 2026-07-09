using System.Windows;
using System.Windows.Controls;
using GoClaude.App.Bridge;
using GoClaude.App.Projects;
using GoClaude.App.Tray;
using H.NotifyIcon;

namespace GoClaude.App;

/// <summary>
/// Interaction logic for App.xaml
/// </summary>
public partial class App : System.Windows.Application
{
    private TaskbarIcon? _trayIcon;
    private TrayMenuBuilder? _trayMenuBuilder;
    private MainWindow? _mainWindow;
    private ProjectStore? _projectStore;

    public static ProjectStore ProjectStore { get; private set; } = null!;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        if (e.Args.Contains("--selftest"))
        {
            SelfTest.Run();
            Shutdown();
            return;
        }

        ShutdownMode = ShutdownMode.OnExplicitShutdown;

        _projectStore = new ProjectStore();
        ProjectStore = _projectStore;

        _mainWindow = new MainWindow();
        _mainWindow.Closing += MainWindow_Closing;
        _mainWindow.BridgeReady += OnBridgeReady;

        _trayIcon = (TaskbarIcon)FindResource("AppTrayIcon");
        _trayIcon.ForceCreate();

        _trayIcon.TrayLeftMouseUp += (_, _) => ShowMainWindow();

        // TrayMenuBuilder is the single owner of the context menu's contents
        // (dynamic project list + "사용량 보기" + "종료"), built entirely at
        // runtime - see bugs.md BUG-4 for why this used to also look up
        // static XAML MenuItems here (it never worked, they were discarded).
        var contextMenu = (ContextMenu)_trayIcon.ContextMenu!;

        _trayMenuBuilder = new TrayMenuBuilder(
            contextMenu,
            _projectStore,
            () => _mainWindow?.Router,
            ShowMainWindow,
            () => Interop.ClaudeDesktopLauncher.Launch(),
            ExitApplication);

        _mainWindow.Show();
    }

    private void OnBridgeReady(BridgeRouter router)
    {
        router.ProjectsChanged += () => _trayMenuBuilder?.Rebuild();
    }

    private void ShowMainWindow()
    {
        if (_mainWindow is null) return;

        if (_mainWindow.WindowState == WindowState.Minimized)
        {
            _mainWindow.WindowState = WindowState.Normal;
        }

        if (!_mainWindow.IsVisible)
        {
            _mainWindow.Show();
        }

        _mainWindow.Activate();
        _mainWindow.Topmost = true;
        _mainWindow.Topmost = false;
        _mainWindow.Focus();
    }

    private void MainWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        // Standard tray-app behavior: X button hides, only "종료" truly exits.
        e.Cancel = true;
        _mainWindow?.Hide();
    }

    private void ExitApplication()
    {
        _mainWindow?.DisposeSessions();
        _trayIcon?.Dispose();

        if (_mainWindow is not null)
        {
            _mainWindow.Closing -= MainWindow_Closing;
        }

        Shutdown();
    }
}
