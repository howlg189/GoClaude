using System.Diagnostics;
using System.IO;

namespace GoClaude.App.Interop;

/// <summary>
/// Launches (or focuses, if already running) the Claude Desktop app. Tries claude://
/// URI protocol activation first; falls back to globbing the Squirrel-installed exe
/// under %LOCALAPPDATA%\AnthropicClaude\app-*\claude.exe. No-ops silently if neither
/// works — never throws/crashes the app.
/// </summary>
public static class ClaudeDesktopLauncher
{
    public static bool Launch()
    {
        if (TryLaunchViaUriProtocol())
        {
            return true;
        }

        return TryLaunchViaExeGlob();
    }

    private static bool TryLaunchViaUriProtocol()
    {
        try
        {
            var psi = new ProcessStartInfo("claude://")
            {
                UseShellExecute = true,
            };
            using var process = Process.Start(psi);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryLaunchViaExeGlob()
    {
        try
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var anthropicDir = Path.Combine(localAppData, "AnthropicClaude");

            if (!Directory.Exists(anthropicDir))
            {
                return false;
            }

            var appDirs = Directory.GetDirectories(anthropicDir, "app-*")
                .OrderByDescending(d => d, StringComparer.OrdinalIgnoreCase)
                .ToList();

            foreach (var appDir in appDirs)
            {
                var exePath = Path.Combine(appDir, "claude.exe");
                if (File.Exists(exePath))
                {
                    var psi = new ProcessStartInfo(exePath)
                    {
                        UseShellExecute = true,
                        WorkingDirectory = appDir,
                    };
                    using var process = Process.Start(psi);
                    return true;
                }
            }

            return false;
        }
        catch
        {
            return false;
        }
    }
}
