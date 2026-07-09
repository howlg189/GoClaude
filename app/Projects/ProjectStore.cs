using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace GoClaude.App.Projects;

/// <summary>
/// Loads/saves the registered-project list at %APPDATA%\GoClaude\projects.json.
/// Atomic save (temp file + replace), corrupt-file resilience (backs up to .bak and
/// starts empty rather than crashing), rejects duplicate paths (case-insensitive).
/// </summary>
public sealed class ProjectStore
{
    private sealed class ProjectsFile
    {
        public int Version { get; set; } = 1;
        public List<ProjectEntry> Projects { get; set; } = new();
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    private readonly string _filePath;
    private readonly object _lock = new();
    private List<ProjectEntry> _projects = new();

    public ProjectStore()
        : this(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "GoClaude",
            "projects.json"))
    {
    }

    public ProjectStore(string filePath)
    {
        _filePath = filePath;
        Load();
    }

    public IReadOnlyList<ProjectEntry> GetAll()
    {
        lock (_lock)
        {
            return _projects.ToList();
        }
    }

    public ProjectEntry? GetById(string id)
    {
        lock (_lock)
        {
            return _projects.FirstOrDefault(p => p.Id == id);
        }
    }

    /// <summary>Adds a project. Throws InvalidOperationException on duplicate path (case-insensitive).</summary>
    public ProjectEntry Add(string path, string? displayName)
    {
        lock (_lock)
        {
            var normalized = NormalizePath(path);
            if (_projects.Any(p => NormalizePath(p.Path).Equals(normalized, StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidOperationException($"Project path already registered: {path}");
            }

            var entry = new ProjectEntry
            {
                Id = Guid.NewGuid().ToString(),
                Path = path,
                DisplayName = string.IsNullOrWhiteSpace(displayName)
                    ? DeriveDisplayName(path)
                    : displayName,
                AddedUtc = DateTime.UtcNow,
                LastOpenedUtc = DateTime.UtcNow,
            };

            _projects.Add(entry);
            Save();
            return entry;
        }
    }

    public bool Remove(string id)
    {
        lock (_lock)
        {
            int removed = _projects.RemoveAll(p => p.Id == id);
            if (removed > 0)
            {
                Save();
                return true;
            }
            return false;
        }
    }

    public void TouchLastOpened(string id)
    {
        lock (_lock)
        {
            var entry = _projects.FirstOrDefault(p => p.Id == id);
            if (entry is not null)
            {
                entry.LastOpenedUtc = DateTime.UtcNow;
                Save();
            }
        }
    }

    private static string DeriveDisplayName(string path)
    {
        var trimmed = path.TrimEnd('\\', '/');
        var name = Path.GetFileName(trimmed);
        return string.IsNullOrEmpty(name) ? trimmed : name;
    }

    private static string NormalizePath(string path) => path.TrimEnd('\\', '/');

    private void Load()
    {
        lock (_lock)
        {
            try
            {
                var dir = Path.GetDirectoryName(_filePath);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                if (!File.Exists(_filePath))
                {
                    _projects = new List<ProjectEntry>();
                    return;
                }

                var json = File.ReadAllText(_filePath);
                var parsed = JsonSerializer.Deserialize<ProjectsFile>(json, JsonOptions);
                _projects = parsed?.Projects ?? new List<ProjectEntry>();
            }
            catch (Exception)
            {
                // Corrupt file: back it up, start fresh rather than crash.
                try
                {
                    if (File.Exists(_filePath))
                    {
                        var backupPath = _filePath + ".bak";
                        File.Copy(_filePath, backupPath, overwrite: true);
                    }
                }
                catch
                {
                    // Best-effort backup; ignore failures here too.
                }

                _projects = new List<ProjectEntry>();
            }
        }
    }

    private void Save()
    {
        // Caller already holds _lock.
        var dir = Path.GetDirectoryName(_filePath)!;
        Directory.CreateDirectory(dir);

        var payload = new ProjectsFile { Version = 1, Projects = _projects };
        var json = JsonSerializer.Serialize(payload, JsonOptions);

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
}
