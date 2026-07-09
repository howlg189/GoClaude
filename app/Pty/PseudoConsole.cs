// Vendored/adapted from Microsoft's official ConPTY sample (MIT licensed):
// https://github.com/microsoft/terminal/tree/main/samples/ConPTY/GUIConsole/GUIConsole.ConPTY
// Thin IDisposable wrapper around the pseudo console (ConPTY) handle.

using Microsoft.Win32.SafeHandles;
using GoClaude.App.Pty.Native;

namespace GoClaude.App.Pty;

internal sealed class PseudoConsole : IDisposable
{
    public const uint PSEUDOCONSOLE_INHERIT_CURSOR = 0x1;

    public IntPtr Handle { get; private set; }

    private PseudoConsole(IntPtr handle)
    {
        Handle = handle;
    }

    public static PseudoConsole Create(SafeFileHandle inputReadSide, SafeFileHandle outputWriteSide, int width, int height)
    {
        var size = new COORD { X = (short)width, Y = (short)height };
        int hr = PseudoConsoleApi.CreatePseudoConsole(size, inputReadSide, outputWriteSide, 0, out IntPtr hPC);
        if (hr != 0)
        {
            throw new InvalidOperationException($"CreatePseudoConsole failed with HRESULT 0x{hr:X8}");
        }

        return new PseudoConsole(hPC);
    }

    public void Resize(int width, int height)
    {
        var size = new COORD { X = (short)width, Y = (short)height };
        int hr = PseudoConsoleApi.ResizePseudoConsole(Handle, size);
        if (hr != 0)
        {
            throw new InvalidOperationException($"ResizePseudoConsole failed with HRESULT 0x{hr:X8}");
        }
    }

    public void Dispose()
    {
        if (Handle != IntPtr.Zero)
        {
            PseudoConsoleApi.ClosePseudoConsole(Handle);
            Handle = IntPtr.Zero;
        }
    }
}
