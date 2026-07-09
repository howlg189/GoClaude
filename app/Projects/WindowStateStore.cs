using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace GoClaude.App.Projects;

/// <summary>
/// Persists the main window's last position/size at %APPDATA%\GoClaude\window-state.json,
/// so a tray app that gets shown/hidden constantly through the day doesn't reset to a
/// default rectangle on every launch - see improvements.md #3. Same atomic-save and
/// corrupt-file-resilience pattern as <see cref="ProjectStore"/>.
/// </summary>
public sealed class WindowStateStore
{
    public sealed class WindowRect
    {
        public double Left { get; set; }
        public double Top { get; set; }
        public double Width { get; set; }
        public double Height { get; set; }
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    private readonly string _filePath;

    public WindowStateStore()
        : this(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "GoClaude",
            "window-state.json"))
    {
    }

    public WindowStateStore(string filePath)
    {
        _filePath = filePath;
    }

    public WindowRect? Load()
    {
        try
        {
            if (!File.Exists(_filePath))
            {
                return null;
            }

            var json = File.ReadAllText(_filePath);
            return JsonSerializer.Deserialize<WindowRect>(json, JsonOptions);
        }
        catch
        {
            // Corrupt/unreadable: fall back to default window placement rather than crash.
            return null;
        }
    }

    public void Save(WindowRect rect)
    {
        try
        {
            var dir = Path.GetDirectoryName(_filePath)!;
            Directory.CreateDirectory(dir);

            var json = JsonSerializer.Serialize(rect, JsonOptions);
            var tempPath = _filePath + ".tmp";
            File.WriteAllText(tempPath, json);

            if (File.Exists(_filePath))
            {
                File.Replace(tempPath, _filePath, null);
            }
            else
            {
                File.Move(tempPath, _filePath);
            }
        }
        catch
        {
            // Best-effort; losing a window-position save is not worth surfacing to the user.
        }
    }
}
