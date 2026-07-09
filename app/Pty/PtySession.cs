using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using GoClaude.App.Pty.Native;

namespace GoClaude.App.Pty;

/// <summary>
/// Owns one ConPTY pseudo console + child shell process. Spawns cmd.exe bare in the
/// given working directory, then synthesizes "claude agents\r\n" as input, mirroring
/// what a user would type by hand (see ipc-contract.md section 6).
/// </summary>
public sealed class PtySession : IDisposable
{
    public Guid Id { get; } = Guid.NewGuid();

    /// <summary>Diagnostic-only: OS process id of the spawned shell, or 0 if not started.</summary>
    public int ProcessId => _process?.ProcessInfo.dwProcessId ?? 0;

    /// <summary>Raised with raw byte chunks read from the PTY output pipe. Not line/UTF-8-boundary safe by design.</summary>
    public event Action<byte[]>? OutputReceived;

    /// <summary>Raised once the child process exits, with its exit code.</summary>
    public event Action<int>? Exited;

    private PseudoConsolePipe? _inputPipe;   // C# writes here -> PTY reads (child stdin)
    private PseudoConsolePipe? _outputPipe;  // PTY writes here -> C# reads (child stdout/stderr)
    private PseudoConsole? _pseudoConsole;
    private PseudoConsoleProcess? _process;

    private FileStream? _inputWriteStream;
    private FileStream? _outputReadStream;

    private CancellationTokenSource? _cts;
    private Task? _readLoopTask;
    private Task? _waitTask;
    private bool _disposed;

    private readonly object _writeLock = new();

    /// <summary>Diagnostic-only hook for the self-test harness; no-op in production.</summary>
    public static Action<string>? DebugLog;

    private PtySession() { }

    /// <summary>
    /// Starts cmd.exe bare in <paramref name="workingDirectory"/> via a new pseudo console,
    /// then writes "claude agents\r\n" as synthesized input once the process is up.
    /// </summary>
    public static PtySession Start(string workingDirectory, int cols, int rows)
    {
        return Start(workingDirectory, cols, rows, autoLaunchClaudeAgents: true);
    }

    /// <summary>
    /// Test-only overload: allows skipping the auto-typed "claude agents" command so
    /// raw ConPTY plumbing can be verified in isolation against a bare cmd.exe prompt.
    /// </summary>
    internal static PtySession Start(string workingDirectory, int cols, int rows, bool autoLaunchClaudeAgents)
    {
        if (!Directory.Exists(workingDirectory))
        {
            throw new DirectoryNotFoundException($"Directory not found: {workingDirectory}");
        }

        var session = new PtySession();
        session.StartInternal(workingDirectory, cols, rows, autoLaunchClaudeAgents);
        return session;
    }

    private void StartInternal(string workingDirectory, int cols, int rows, bool autoLaunchClaudeAgents = true)
    {
        // Pipe naming follows the ConPTY sample convention:
        // inputPipe: Read side handed to ConPTY (becomes child's stdin), Write side kept by us.
        // outputPipe: Write side handed to ConPTY (becomes child's stdout/stderr), Read side kept by us.
        _inputPipe = new PseudoConsolePipe();
        _outputPipe = new PseudoConsolePipe();

        _pseudoConsole = PseudoConsole.Create(_inputPipe.ReadSide, _outputPipe.WriteSide, cols, rows);

        _process = PseudoConsoleProcess.Start("cmd.exe", _pseudoConsole.Handle, workingDirectory);

        DebugLog?.Invoke($"CreateProcess succeeded: hProcess=0x{_process.ProcessInfo.hProcess:X}, pid={_process.ProcessInfo.dwProcessId}");
        PseudoConsoleApi.GetExitCodeProcess(_process.ProcessInfo.hProcess, out uint immediateExitCode);
        DebugLog?.Invoke($"Immediate GetExitCodeProcess after CreateProcess: {immediateExitCode} (STILL_ACTIVE={PseudoConsoleApi.STILL_ACTIVE})");

        // Keep our ends of the pipes open as FileStreams for read/write. Anonymous pipes
        // created via CreatePipe are synchronous (non-overlapped) handles, so isAsync
        // must be false here — ReadAsync/WriteAsync still work, just via a thread-pool
        // thread instead of true I/O completion ports.
        _inputWriteStream = new FileStream(_inputPipe.WriteSide, FileAccess.Write, bufferSize: 4096, isAsync: false);
        _outputReadStream = new FileStream(_outputPipe.ReadSide, FileAccess.Read, bufferSize: 4096, isAsync: false);

        _cts = new CancellationTokenSource();
        _readLoopTask = Task.Run(() => ReadLoopAsync(_cts.Token));
        _waitTask = Task.Run(() => WaitForExitAsync(_cts.Token));

        if (autoLaunchClaudeAgents)
        {
            // --cwd scopes the agents dashboard to just this project's sessions -
            // without it, `claude agents` shows every background session across
            // every project globally (its own documented default behavior, not
            // something GoClaude can change any other way). Quoted since project
            // paths may contain spaces.
            string command = $"claude agents --cwd \"{workingDirectory}\"\r\n";
            WriteInput(System.Text.Encoding.UTF8.GetBytes(command));
        }
    }

    private async Task ReadLoopAsync(CancellationToken token)
    {
        var buffer = new byte[4096];
        try
        {
            while (!token.IsCancellationRequested)
            {
                int read;
                try
                {
                    read = await _outputReadStream!.ReadAsync(buffer.AsMemory(0, buffer.Length), token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (IOException)
                {
                    // Pipe broken (child exited / handle closed) — end the loop.
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }

                if (read <= 0)
                {
                    break;
                }

                var chunk = new byte[read];
                Buffer.BlockCopy(buffer, 0, chunk, 0, read);
                OutputReceived?.Invoke(chunk);
            }
        }
        finally
        {
            // Once output stops, treat the session as finished from the read side.
            // WaitForExitAsync handles firing the Exited event with the real exit code.
        }
    }

    private async Task WaitForExitAsync(CancellationToken token)
    {
        if (_process is null) return;

        var handle = _process.ProcessInfo.hProcess;
        try
        {
            await Task.Run(() =>
            {
                // WaitForSingleObject via .NET-friendly Process wait: use a raw wait loop
                // since we only have the native handle, not a System.Diagnostics.Process.
                const int WAIT_TIMEOUT = 0x00000102;
                while (!token.IsCancellationRequested)
                {
                    uint waitResult = NativeWaitForSingleObject(handle, 250);
                    if (waitResult != WAIT_TIMEOUT)
                    {
                        DebugLog?.Invoke($"WaitForSingleObject returned {waitResult} (not timeout) for handle 0x{handle:X}");
                        break;
                    }
                }
            }, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            DebugLog?.Invoke($"WaitForExitAsync EXCEPTION: {ex}");
            return;
        }

        if (token.IsCancellationRequested)
        {
            return;
        }

        PseudoConsoleApi.GetExitCodeProcess(handle, out uint exitCode);
        Exited?.Invoke(unchecked((int)exitCode));
    }

    // EntryPoint must be set explicitly - the real Win32 function is WaitForSingleObject;
    // without this, P/Invoke silently fails to bind and throws EntryPointNotFoundException
    // on the background wait thread, which nobody observes (see bugs.md BUG-6).
    [DllImport("kernel32.dll", EntryPoint = "WaitForSingleObject", SetLastError = true)]
    private static extern uint NativeWaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

    /// <summary>Writes raw UTF-8 bytes to the child process's stdin (via the PTY input pipe).</summary>
    public void WriteInput(byte[] utf8Bytes)
    {
        if (_disposed || _inputWriteStream is null) return;

        lock (_writeLock)
        {
            try
            {
                _inputWriteStream.Write(utf8Bytes, 0, utf8Bytes.Length);
                _inputWriteStream.Flush();
            }
            catch (IOException)
            {
                // Pipe closed — session likely exiting/exited; ignore.
            }
            catch (ObjectDisposedException)
            {
                // Disposed concurrently; ignore.
            }
        }
    }

    /// <summary>Resizes the pseudo console. ConPTY synthesizes the console resize signal to the child.</summary>
    public void Resize(int cols, int rows)
    {
        if (_disposed || _pseudoConsole is null) return;
        try
        {
            _pseudoConsole.Resize(cols, rows);
        }
        catch (InvalidOperationException)
        {
            // Best-effort; ignore if the pseudo console is already gone.
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try { _cts?.Cancel(); } catch { /* ignore */ }

        // Terminate the child process tree if still alive.
        if (_process is not null)
        {
            try
            {
                var handle = _process.ProcessInfo.hProcess;
                if (handle != IntPtr.Zero &&
                    PseudoConsoleApi.GetExitCodeProcess(handle, out uint exitCode) &&
                    exitCode == PseudoConsoleApi.STILL_ACTIVE)
                {
                    PseudoConsoleApi.TerminateProcess(handle, 1);
                }
            }
            catch { /* best effort */ }
        }

        try { _inputWriteStream?.Dispose(); } catch { /* ignore */ }
        try { _outputReadStream?.Dispose(); } catch { /* ignore */ }

        try { _pseudoConsole?.Dispose(); } catch { /* ignore */ }
        try { _process?.Dispose(); } catch { /* ignore */ }
        try { _inputPipe?.Dispose(); } catch { /* ignore */ }
        try { _outputPipe?.Dispose(); } catch { /* ignore */ }

        try { _cts?.Dispose(); } catch { /* ignore */ }
    }
}
