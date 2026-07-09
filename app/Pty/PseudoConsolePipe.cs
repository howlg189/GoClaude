// Vendored/adapted from Microsoft's official ConPTY sample (MIT licensed):
// https://github.com/microsoft/terminal/tree/main/samples/ConPTY/GUIConsole/GUIConsole.ConPTY
// Wraps an anonymous pipe pair (CreatePipe) as a disposable read/write handle pair.

using Microsoft.Win32.SafeHandles;
using GoClaude.App.Pty.Native;

namespace GoClaude.App.Pty;

/// <summary>
/// Wraps an anonymous pipe pair created via Win32 CreatePipe.
/// </summary>
internal sealed class PseudoConsolePipe : IDisposable
{
    public SafeFileHandle ReadSide { get; }
    public SafeFileHandle WriteSide { get; }

    public PseudoConsolePipe()
    {
        if (!PseudoConsoleApi.CreatePipe(out var readSide, out var writeSide, IntPtr.Zero, 0))
        {
            throw new InvalidOperationException(
                "Failed to create anonymous pipe. Error: " + Marshal2.GetLastWin32Error());
        }

        ReadSide = readSide;
        WriteSide = writeSide;
    }

    public void Dispose()
    {
        ReadSide.Dispose();
        WriteSide.Dispose();
    }
}

internal static class Marshal2
{
    public static int GetLastWin32Error() => System.Runtime.InteropServices.Marshal.GetLastWin32Error();
}
