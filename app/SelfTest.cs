using System.IO;
using System.Text;
using GoClaude.App.Projects;
using GoClaude.App.Pty;

namespace GoClaude.App;

/// <summary>
/// Debug-only verification harness (not part of the production message flow).
/// Run via `dotnet run --project app -- --selftest`. Exercises the two highest-risk
/// pieces end to end: ConPTY plumbing (PtySession) and ProjectStore persistence.
/// Writes results to a log file since this is a WinExe with no attached console.
/// </summary>
public static class SelfTest
{
    public static void Run()
    {
        var logPath = Path.Combine(Path.GetTempPath(), "goclaude-selftest.log");
        var sb = new StringBuilder();
        void Log(string msg)
        {
            sb.AppendLine(msg);
            File.WriteAllText(logPath, sb.ToString());
        }

        Log($"=== GoClaude SelfTest started {DateTime.Now:O} ===");
        PtySession.DebugLog = msg => Log($"[PtySession-debug] {msg}");

        // ---- 1. ProjectStore round-trip ----
        try
        {
            var storePath = Path.Combine(Path.GetTempPath(), "goclaude-selftest-projects.json");
            if (File.Exists(storePath)) File.Delete(storePath);
            if (File.Exists(storePath + ".bak")) File.Delete(storePath + ".bak");

            var testDir = Path.Combine(Path.GetTempPath(), "goclaude-selftest-dir");
            Directory.CreateDirectory(testDir);

            var store1 = new ProjectStore(storePath);
            var entry = store1.Add(testDir, null);
            Log($"[ProjectStore] Added project id={entry.Id} path={entry.Path} displayName={entry.DisplayName}");

            // Simulate restart: new instance loads from same file.
            var store2 = new ProjectStore(storePath);
            var all = store2.GetAll();
            Log($"[ProjectStore] After 'restart', project count={all.Count}");
            bool roundTripOk = all.Any(p => p.Id == entry.Id && p.Path == testDir);
            Log($"[ProjectStore] Round-trip OK: {roundTripOk}");

            // Duplicate rejection check.
            try
            {
                store2.Add(testDir, null);
                Log("[ProjectStore] FAIL: duplicate add did not throw");
            }
            catch (InvalidOperationException)
            {
                Log("[ProjectStore] OK: duplicate add correctly rejected");
            }

            // Corrupt-file resilience check.
            File.WriteAllText(storePath, "{ this is not valid json");
            var store3 = new ProjectStore(storePath);
            Log($"[ProjectStore] Corrupt file resilience: loaded with {store3.GetAll().Count} projects (expected 0), .bak exists = {File.Exists(storePath + ".bak")}");
        }
        catch (Exception ex)
        {
            Log($"[ProjectStore] EXCEPTION: {ex}");
        }

        // ---- 2a. PtySession / ConPTY raw plumbing smoke test (no auto claude agents) ----
        try
        {
            var testDir = Path.GetTempPath();
            Log($"[PtySession-raw] Starting session (autoLaunchClaudeAgents=false) in {testDir} ...");

            var outputBytes = new List<byte>();
            var outputReceivedEvent = new ManualResetEventSlim(false);

            int? exitedCode = null;
            var session = PtySession.Start(testDir, 80, 24, autoLaunchClaudeAgents: false);
            session.OutputReceived += chunk =>
            {
                lock (outputBytes)
                {
                    outputBytes.AddRange(chunk);
                }
                outputReceivedEvent.Set();
            };
            session.Exited += code => { exitedCode = code; Log($"[PtySession-raw] Exited event fired with code={code}"); };

            bool gotInitialOutput = outputReceivedEvent.Wait(TimeSpan.FromSeconds(5));
            Log($"[PtySession-raw] Got initial output within 5s: {gotInitialOutput}");
            Thread.Sleep(1000);
            Log($"[PtySession-raw] exitedCode so far (null=still running): {(exitedCode.HasValue ? exitedCode.Value.ToString() : "null")}");

            Log($"[PtySession-raw] Child process PID: {session.ProcessId}");
            try
            {
                var psi = new System.Diagnostics.ProcessStartInfo("tasklist", $"/FI \"PID eq {session.ProcessId}\"")
                {
                    RedirectStandardOutput = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                using var p = System.Diagnostics.Process.Start(psi);
                string tasklistOut = p!.StandardOutput.ReadToEnd();
                p.WaitForExit(2000);
                Log($"[PtySession-raw] tasklist output for PID {session.ProcessId}:\n{tasklistOut}");
            }
            catch (Exception tex)
            {
                Log($"[PtySession-raw] tasklist check failed: {tex.Message}");
            }

            session.WriteInput(Encoding.UTF8.GetBytes("echo GOCLAUDE_SELFTEST_MARKER\r\n"));

            string accumulated = "";
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (sw.Elapsed < TimeSpan.FromSeconds(8))
            {
                lock (outputBytes)
                {
                    accumulated = Encoding.UTF8.GetString(outputBytes.ToArray());
                }
                if (accumulated.Contains("GOCLAUDE_SELFTEST_MARKER"))
                {
                    break;
                }
                Thread.Sleep(200);
            }

            bool markerFound = accumulated.Contains("GOCLAUDE_SELFTEST_MARKER");
            Log($"[PtySession-raw] Marker echoed back found: {markerFound}");
            Log($"[PtySession-raw] Total bytes received: {accumulated.Length}");
            Log($"[PtySession-raw] First 800 chars of output:\n{Trunc(accumulated, 800)}");

            // Test arrow-key / raw escape passthrough: send an Up arrow after the echo
            // command to confirm cmd.exe's doskey history recall reacts (proves raw
            // escape sequences aren't being mangled/line-buffered).
            outputBytes.Clear();
            session.WriteInput(new byte[] { 0x1B, (byte)'[', (byte)'A' }); // ESC [ A = Up arrow
            Thread.Sleep(500);
            string afterArrow;
            lock (outputBytes) { afterArrow = Encoding.UTF8.GetString(outputBytes.ToArray()); }
            Log($"[PtySession-raw] Bytes received after Up-arrow keystroke: {afterArrow.Length} (nonzero suggests cmd.exe reacted to raw escape passthrough)");

            try
            {
                session.Resize(100, 30);
                Log("[PtySession-raw] Resize(100,30) OK, no exception");
            }
            catch (Exception ex)
            {
                Log($"[PtySession-raw] Resize FAILED: {ex}");
            }

            session.Dispose();
            Log("[PtySession-raw] Disposed session");
            Thread.Sleep(300);
        }
        catch (Exception ex)
        {
            Log($"[PtySession-raw] EXCEPTION: {ex}");
        }

        // ---- 2b. Real end-to-end path: cmd.exe + auto-typed "claude agents" ----
        try
        {
            var testDir = Path.GetTempPath();
            Log($"[PtySession-real] Starting session (autoLaunchClaudeAgents=true, real Start()) in {testDir} ...");

            var outputBytes = new List<byte>();
            var outputReceivedEvent = new ManualResetEventSlim(false);

            var session = PtySession.Start(testDir, 80, 24);
            session.OutputReceived += chunk =>
            {
                lock (outputBytes)
                {
                    outputBytes.AddRange(chunk);
                }
                outputReceivedEvent.Set();
            };

            // Give cmd.exe + "claude agents" time to start rendering its TUI.
            Thread.Sleep(6000);

            string accumulated;
            lock (outputBytes) { accumulated = Encoding.UTF8.GetString(outputBytes.ToArray()); }
            Log($"[PtySession-real] Total bytes received after 6s: {accumulated.Length}");
            Log($"[PtySession-real] Contains 'claude' text or ANSI activity: {accumulated.Length > 50}");
            Log($"[PtySession-real] First 1000 chars of output:\n{Trunc(accumulated, 1000)}");

            session.Dispose();
            Log("[PtySession-real] Disposed session");
            Thread.Sleep(300);
        }
        catch (Exception ex)
        {
            Log($"[PtySession-real] EXCEPTION: {ex}");
        }

        Log($"=== GoClaude SelfTest finished {DateTime.Now:O} ===");
        Log($"Log written to: {logPath}");
    }

    private static string Trunc(string s, int max) => s.Length <= max ? s : s.Substring(0, max) + "...";
}
