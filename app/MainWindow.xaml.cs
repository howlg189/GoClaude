using System.IO;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using GoClaude.App.Bridge;
using GoClaude.App.Projects;

namespace GoClaude.App;

/// <summary>
/// Hosts a full-window WebView2 control, no extra chrome. Maps app/wwwroot to a
/// virtual host and navigates there once CoreWebView2 finishes initializing.
/// Also restores/persists window position+size across launches (improvements.md #3).
/// </summary>
public partial class MainWindow : Window
{
    public BridgeRouter? Router { get; private set; }

    /// <summary>Raised once the BridgeRouter is constructed and wired to CoreWebView2.</summary>
    public event Action<BridgeRouter>? BridgeReady;

    private readonly WindowStateStore _windowStateStore = new();
    private readonly DispatcherTimer _saveRectDebounce;

    public MainWindow()
    {
        InitializeComponent();
        Loaded += MainWindow_Loaded;

        _saveRectDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        _saveRectDebounce.Tick += (_, _) =>
        {
            _saveRectDebounce.Stop();
            SaveWindowRect();
        };

        RestoreWindowRect();
        LocationChanged += (_, _) => ScheduleSaveWindowRect();
        SizeChanged += (_, _) => ScheduleSaveWindowRect();
    }

    private void RestoreWindowRect()
    {
        var saved = _windowStateStore.Load();
        if (saved is null || saved.Width <= 0 || saved.Height <= 0)
        {
            return;
        }

        // Only restore if the saved rectangle still overlaps a currently-connected
        // monitor's working area, so a position from a since-unplugged second
        // monitor can't strand the window off-screen (improvements.md #3).
        var savedRect = new System.Drawing.Rectangle(
            (int)saved.Left, (int)saved.Top, (int)saved.Width, (int)saved.Height);
        bool fitsOnAScreen = System.Windows.Forms.Screen.AllScreens
            .Any(s => s.WorkingArea.IntersectsWith(savedRect));

        if (!fitsOnAScreen)
        {
            return;
        }

        Left = saved.Left;
        Top = saved.Top;
        Width = saved.Width;
        Height = saved.Height;
    }

    private void ScheduleSaveWindowRect()
    {
        if (WindowState != WindowState.Normal)
        {
            // Don't persist minimized/maximized dimensions - not a meaningful "restore to" rect.
            return;
        }
        _saveRectDebounce.Stop();
        _saveRectDebounce.Start();
    }

    private void SaveWindowRect()
    {
        if (WindowState != WindowState.Normal) return;
        _windowStateStore.Save(new WindowStateStore.WindowRect
        {
            Left = Left,
            Top = Top,
            Width = Width,
            Height = Height,
        });
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            await WebView.EnsureCoreWebView2Async();
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(
                $"WebView2 runtime initialization failed:\n{ex.Message}\n\nMake sure the WebView2 Runtime is installed.",
                "GoClaude", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void WebView_CoreWebView2InitializationCompleted(object? sender, CoreWebView2InitializationCompletedEventArgs e)
    {
        if (!e.IsSuccess || WebView.CoreWebView2 is null)
        {
            System.Windows.MessageBox.Show(
                $"CoreWebView2 initialization failed: {e.InitializationException?.Message}",
                "GoClaude", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        var core = WebView.CoreWebView2;

        // WebView2 denies navigator.clipboard.readText() by default unless the
        // host explicitly allows the ClipboardRead permission request - without
        // this, paste (Terminal.jsx's Ctrl+V / right-click handler) silently
        // fails even though the JS-side wiring is otherwise correct.
        core.PermissionRequested += (_, args) =>
        {
            if (args.PermissionKind == CoreWebView2PermissionKind.ClipboardRead)
            {
                args.State = CoreWebView2PermissionState.Allow;
            }
        };

        string wwwroot = Path.Combine(AppContext.BaseDirectory, "wwwroot");
        Directory.CreateDirectory(wwwroot);

        core.SetVirtualHostNameToFolderMapping(
            "appassets.example", wwwroot, CoreWebView2HostResourceAccessKind.Deny);

        Router = new BridgeRouter(core, App.ProjectStore);
        BridgeReady?.Invoke(Router);

        core.Navigate("https://appassets.example/index.html");
    }

    public void DisposeSessions()
    {
        Router?.DisposeAllSessions();
    }
}
