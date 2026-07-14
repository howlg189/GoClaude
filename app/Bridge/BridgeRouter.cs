using System.IO;
using System.Text.Json.Nodes;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using GoClaude.App.Interop;
using GoClaude.App.Projects;
using GoClaude.App.Pty;

namespace GoClaude.App.Bridge;

/// <summary>
/// Single chokepoint implementing the section-4 IPC contract on the C# side.
/// Subscribes to CoreWebView2.WebMessageReceived, dispatches by "type", posts
/// responses/events back via PostWebMessageAsJson.
/// </summary>
public sealed class BridgeRouter
{
    private readonly CoreWebView2 _webView;
    private readonly ProjectStore _projectStore;
    private readonly Dispatcher _dispatcher;
    private readonly Dictionary<string, (PtySession Session, string ProjectId)> _sessions = new();
    private readonly object _sessionsLock = new();

    // Debounced ptyOutput batching: flush every ~8ms or when buffer > 4KB per session.
    private const int FlushIntervalMs = 8;
    private const int FlushSizeThreshold = 4096;

    private sealed class OutputBuffer
    {
        public readonly object Lock = new();
        public MemoryStream Pending = new();
        public System.Threading.Timer? Timer;

        // Stateful decoder so a multibyte UTF-8 sequence split across two flushes
        // (e.g. a 3-byte Hangul syllable straddling the 4KB/8ms boundary) is not
        // decoded as two independent broken halves (U+FFFD). GetChars(flush:false)
        // holds back any trailing incomplete bytes and prepends them next call.
        public readonly System.Text.Decoder Decoder = System.Text.Encoding.UTF8.GetDecoder();
    }

    private readonly Dictionary<string, OutputBuffer> _outputBuffers = new();

    public BridgeRouter(CoreWebView2 webView, ProjectStore projectStore)
    {
        _webView = webView;
        _projectStore = projectStore;
        // Captured here because the constructor always runs on the WPF UI
        // thread (called from MainWindow's CoreWebView2InitializationCompleted
        // handler). CoreWebView2 has thread affinity to this thread, but
        // PtySession's OutputReceived/Exited events fire from ConPTY's
        // background read loop - see Post() below.
        _dispatcher = Dispatcher.CurrentDispatcher;
        _webView.WebMessageReceived += OnWebMessageReceived;
    }

    private void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        string json;
        try
        {
            json = e.WebMessageAsJson;
        }
        catch
        {
            return;
        }

        WebMessage? message;
        try
        {
            message = WebMessage.FromJson(json);
        }
        catch
        {
            return;
        }

        if (message is null || string.IsNullOrEmpty(message.Type))
        {
            return;
        }

        try
        {
            Dispatch(message);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[BridgeRouter] Error handling '{message.Type}': {ex}");
        }
    }

    private void Dispatch(WebMessage message)
    {
        switch (message.Type)
        {
            case "createSession":
                HandleCreateSession(message);
                break;
            case "ptyInput":
                HandlePtyInput(message);
                break;
            case "resize":
                HandleResize(message);
                break;
            case "closeSession":
                HandleCloseSession(message);
                break;
            case "listProjects":
                HandleListProjects(message);
                break;
            case "pickFolder":
                HandlePickFolder(message);
                break;
            case "addProject":
                HandleAddProject(message);
                break;
            case "removeProject":
                HandleRemoveProject(message);
                break;
            case "openUsage":
                HandleOpenUsage(message);
                break;
            default:
                System.Diagnostics.Debug.WriteLine($"[BridgeRouter] Unknown message type: {message.Type}");
                break;
        }
    }

    // ---------------- Session lifecycle ----------------

    private sealed class CreateSessionPayload
    {
        public string ProjectId { get; set; } = string.Empty;
        public int Cols { get; set; } = 80;
        public int Rows { get; set; } = 24;
    }

    private void HandleCreateSession(WebMessage message)
    {
        var payload = message.GetPayload<CreateSessionPayload>();
        if (payload is null)
        {
            return;
        }

        var project = _projectStore.GetById(payload.ProjectId);
        if (project is null)
        {
            Post("sessionCreateFailed", message.Id, new { projectId = payload.ProjectId, error = "Project not found" });
            return;
        }

        if (!Directory.Exists(project.Path))
        {
            Post("sessionCreateFailed", message.Id, new { projectId = payload.ProjectId, error = $"Directory not found: {project.Path}" });
            return;
        }

        PtySession session;
        try
        {
            session = PtySession.Start(project.Path, payload.Cols, payload.Rows);
        }
        catch (Exception ex)
        {
            Post("sessionCreateFailed", message.Id, new { projectId = payload.ProjectId, error = ex.Message });
            return;
        }

        var sessionId = session.Id.ToString();

        lock (_sessionsLock)
        {
            _sessions[sessionId] = (session, payload.ProjectId);
            _outputBuffers[sessionId] = new OutputBuffer();
        }

        session.OutputReceived += bytes => OnPtyOutput(sessionId, bytes);
        session.Exited += exitCode => OnPtyExited(sessionId, exitCode);

        _projectStore.TouchLastOpened(payload.ProjectId);

        Post("sessionCreated", message.Id, new { sessionId, projectId = payload.ProjectId });
    }

    private void OnPtyOutput(string sessionId, byte[] chunk)
    {
        OutputBuffer? buf;
        lock (_sessionsLock)
        {
            if (!_outputBuffers.TryGetValue(sessionId, out buf))
            {
                return;
            }
        }

        lock (buf.Lock)
        {
            buf.Pending.Write(chunk, 0, chunk.Length);

            if (buf.Pending.Length >= FlushSizeThreshold)
            {
                FlushOutputBuffer(sessionId, buf);
            }
            else if (buf.Timer is null)
            {
                buf.Timer = new System.Threading.Timer(_ =>
                {
                    lock (buf.Lock)
                    {
                        FlushOutputBuffer(sessionId, buf);
                    }
                }, null, FlushIntervalMs, System.Threading.Timeout.Infinite);
            }
        }
    }

    // Caller must hold buf.Lock.
    private void FlushOutputBuffer(string sessionId, OutputBuffer buf)
    {
        if (buf.Pending.Length == 0)
        {
            buf.Timer?.Dispose();
            buf.Timer = null;
            return;
        }

        var bytes = buf.Pending.ToArray();
        buf.Pending.SetLength(0);
        buf.Timer?.Dispose();
        buf.Timer = null;

        // flush:false keeps a partial trailing sequence inside the decoder for
        // the next flush instead of emitting a replacement char mid-glyph.
        var chars = new char[buf.Decoder.GetCharCount(bytes, 0, bytes.Length, flush: false)];
        int charCount = buf.Decoder.GetChars(bytes, 0, bytes.Length, chars, 0, flush: false);
        if (charCount == 0)
        {
            // Whole chunk was an incomplete sequence held back for next flush.
            return;
        }

        var text = new string(chars, 0, charCount);
        Post("ptyOutput", sessionId, new { sessionId, data = text });
    }

    private void OnPtyExited(string sessionId, int exitCode)
    {
        // Flush any remaining buffered output before announcing exit.
        lock (_sessionsLock)
        {
            if (_outputBuffers.TryGetValue(sessionId, out var buf))
            {
                lock (buf.Lock)
                {
                    FlushOutputBuffer(sessionId, buf);
                }
            }
        }

        Post("sessionExit", sessionId, new { sessionId, exitCode });
    }

    private sealed class PtyInputPayload
    {
        public string SessionId { get; set; } = string.Empty;
        public string Data { get; set; } = string.Empty;
    }

    private void HandlePtyInput(WebMessage message)
    {
        var payload = message.GetPayload<PtyInputPayload>();
        if (payload is null) return;

        PtySession? session = GetSession(payload.SessionId);
        session?.WriteInput(System.Text.Encoding.UTF8.GetBytes(payload.Data));
    }

    private sealed class ResizePayload
    {
        public string SessionId { get; set; } = string.Empty;
        public int Cols { get; set; }
        public int Rows { get; set; }
    }

    private void HandleResize(WebMessage message)
    {
        var payload = message.GetPayload<ResizePayload>();
        if (payload is null) return;

        PtySession? session = GetSession(payload.SessionId);
        session?.Resize(payload.Cols, payload.Rows);
    }

    private sealed class CloseSessionPayload
    {
        public string SessionId { get; set; } = string.Empty;
    }

    private void HandleCloseSession(WebMessage message)
    {
        var payload = message.GetPayload<CloseSessionPayload>();
        if (payload is null) return;

        RemoveAndDisposeSession(payload.SessionId);
    }

    private void RemoveAndDisposeSession(string sessionId)
    {
        PtySession? session = null;
        lock (_sessionsLock)
        {
            if (_sessions.TryGetValue(sessionId, out var entry))
            {
                session = entry.Session;
                _sessions.Remove(sessionId);
            }
            if (_outputBuffers.TryGetValue(sessionId, out var buf))
            {
                lock (buf.Lock)
                {
                    buf.Timer?.Dispose();
                }
                _outputBuffers.Remove(sessionId);
            }
        }
        session?.Dispose();
    }

    private PtySession? GetSession(string sessionId)
    {
        lock (_sessionsLock)
        {
            return _sessions.TryGetValue(sessionId, out var entry) ? entry.Session : null;
        }
    }

    /// <summary>Disposes all active PTY sessions. Called on app shutdown ("종료").</summary>
    public void DisposeAllSessions()
    {
        List<PtySession> sessions;
        lock (_sessionsLock)
        {
            sessions = _sessions.Values.Select(v => v.Session).ToList();
            _sessions.Clear();
            foreach (var buf in _outputBuffers.Values)
            {
                lock (buf.Lock)
                {
                    buf.Timer?.Dispose();
                }
            }
            _outputBuffers.Clear();
        }

        foreach (var session in sessions)
        {
            try { session.Dispose(); } catch { /* best effort */ }
        }
    }

    // ---------------- Project registry ----------------

    private void HandleListProjects(WebMessage message)
    {
        PostProjectsList(message.Id);
    }

    private void PostProjectsList(string id)
    {
        var projects = _projectStore.GetAll()
            .Select(p => new { id = p.Id, path = p.Path, displayName = p.DisplayName })
            .ToArray();
        Post("projectsList", id, new { projects });
    }

    private void HandlePickFolder(WebMessage message)
    {
        string? path = FolderPicker.PickFolder();
        Post("folderPicked", message.Id, new { path });
    }

    private sealed class AddProjectPayload
    {
        public string Path { get; set; } = string.Empty;
        public string? DisplayName { get; set; }
    }

    private void HandleAddProject(WebMessage message)
    {
        var payload = message.GetPayload<AddProjectPayload>();
        if (payload is null)
        {
            Post("addProjectResult", message.Id, new { success = false });
            return;
        }

        try
        {
            var entry = _projectStore.Add(payload.Path, payload.DisplayName);
            Post("addProjectResult", message.Id, new
            {
                success = true,
                project = new { id = entry.Id, path = entry.Path, displayName = entry.DisplayName },
            });
            PostProjectsList(""); // unsolicited broadcast to keep UI in sync
            ProjectsChanged?.Invoke();
        }
        catch (Exception ex)
        {
            Post("addProjectResult", message.Id, new { success = false, error = ex.Message });
        }
    }

    private sealed class RemoveProjectPayload
    {
        public string ProjectId { get; set; } = string.Empty;
    }

    private void HandleRemoveProject(WebMessage message)
    {
        var payload = message.GetPayload<RemoveProjectPayload>();
        if (payload is null)
        {
            Post("removeProjectResult", message.Id, new { success = false });
            return;
        }

        bool removed = _projectStore.Remove(payload.ProjectId);
        Post("removeProjectResult", message.Id, new { success = removed, projectId = payload.ProjectId });
        if (removed)
        {
            PostProjectsList("");
            ProjectsChanged?.Invoke();
        }
    }

    /// <summary>Raised after add/remove so the tray menu can rebuild.</summary>
    public event Action? ProjectsChanged;

    // ---------------- Usage viewer ----------------

    private void HandleOpenUsage(WebMessage message)
    {
        bool success = ClaudeDesktopLauncher.Launch();
        Post("openUsageResult", message.Id, new { success });
    }

    // ---------------- Tray-driven unsolicited events ----------------

    public void PostTrayOpenProject(string projectId)
    {
        Post("trayOpenProject", "", new { projectId });
    }

    // ---------------- low-level send ----------------

    private void Post(string type, string id, object payload)
    {
        var json = WebMessage.BuildJson(type, id, payload);

        // CoreWebView2 has thread affinity to the UI thread. Callers that are
        // already on it (WebMessageReceived handlers) hit the fast path;
        // callers from PtySession's background read/wait threads (ptyOutput,
        // sessionExit) get marshaled via BeginInvoke so the call never throws
        // a cross-thread COM exception (which used to be silently swallowed
        // below, dropping all terminal output - see bugs.md BUG-1).
        if (_dispatcher.CheckAccess())
        {
            PostOnUiThread(type, json);
        }
        else
        {
            _dispatcher.BeginInvoke(() => PostOnUiThread(type, json));
        }
    }

    private void PostOnUiThread(string type, string json)
    {
        try
        {
            _webView.PostWebMessageAsJson(json);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[BridgeRouter] Failed to post '{type}': {ex}");
        }
    }
}
