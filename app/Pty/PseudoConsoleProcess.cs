// Vendored/adapted from Microsoft's official ConPTY sample (MIT licensed):
// https://github.com/microsoft/terminal/tree/main/samples/ConPTY/GUIConsole/GUIConsole.ConPTY
// Builds a STARTUPINFOEX with the PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE attribute set and
// launches a child process attached to the given pseudo console.

using System.Runtime.InteropServices;
using GoClaude.App.Pty.Native;

namespace GoClaude.App.Pty;

internal sealed class PseudoConsoleProcess : IDisposable
{
    public PROCESS_INFORMATION ProcessInfo { get; }
    private STARTUPINFOEX _startupInfo;
    private bool _disposed;

    private PseudoConsoleProcess(STARTUPINFOEX startupInfo, PROCESS_INFORMATION processInfo)
    {
        _startupInfo = startupInfo;
        ProcessInfo = processInfo;
    }

    /// <summary>
    /// Starts <paramref name="commandLine"/> attached to the given pseudo console.
    /// </summary>
    public static PseudoConsoleProcess Start(string commandLine, IntPtr hPC, string? workingDirectory)
    {
        var startupInfo = ConfigureProcessThread(hPC, out IntPtr attributeListPtr);
        var success = PseudoConsoleApi.CreateProcess(
            lpApplicationName: null,
            lpCommandLine: commandLine,
            lpProcessAttributes: IntPtr.Zero,
            lpThreadAttributes: IntPtr.Zero,
            bInheritHandles: false,
            dwCreationFlags: (uint)ProcessCreationFlags.EXTENDED_STARTUPINFO_PRESENT,
            lpEnvironment: IntPtr.Zero,
            lpCurrentDirectory: workingDirectory,
            lpStartupInfo: ref startupInfo,
            lpProcessInformation: out PROCESS_INFORMATION processInfo);

        if (!success)
        {
            int err = Marshal.GetLastWin32Error();
            if (attributeListPtr != IntPtr.Zero)
            {
                PseudoConsoleApi.DeleteProcThreadAttributeList(attributeListPtr);
                Marshal.FreeHGlobal(attributeListPtr);
            }
            throw new InvalidOperationException($"CreateProcess failed with Win32 error {err}");
        }

        return new PseudoConsoleProcess(startupInfo, processInfo);
    }

    private static STARTUPINFOEX ConfigureProcessThread(IntPtr hPC, out IntPtr attributeListPtr)
    {
        var lpSize = IntPtr.Zero;
        attributeListPtr = IntPtr.Zero;

        // First call (with null list) determines required buffer size.
        PseudoConsoleApi.InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref lpSize);

        attributeListPtr = Marshal.AllocHGlobal(lpSize);

        if (!PseudoConsoleApi.InitializeProcThreadAttributeList(attributeListPtr, 1, 0, ref lpSize))
        {
            int err = Marshal.GetLastWin32Error();
            Marshal.FreeHGlobal(attributeListPtr);
            throw new InvalidOperationException($"InitializeProcThreadAttributeList failed with Win32 error {err}");
        }

        if (!PseudoConsoleApi.UpdateProcThreadAttribute(
                attributeListPtr,
                dwFlags: 0,
                Attribute: (IntPtr)PseudoConsoleApi.PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE,
                lpValue: hPC,
                cbSize: (IntPtr)IntPtr.Size,
                lpPreviousValue: IntPtr.Zero,
                lpReturnSizePtr: IntPtr.Zero))
        {
            int err = Marshal.GetLastWin32Error();
            PseudoConsoleApi.DeleteProcThreadAttributeList(attributeListPtr);
            Marshal.FreeHGlobal(attributeListPtr);
            throw new InvalidOperationException($"UpdateProcThreadAttribute failed with Win32 error {err}");
        }

        var startupInfo = new STARTUPINFOEX();
        startupInfo.StartupInfo.cb = Marshal.SizeOf<STARTUPINFOEX>();
        startupInfo.lpAttributeList = attributeListPtr;
        return startupInfo;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (_startupInfo.lpAttributeList != IntPtr.Zero)
        {
            PseudoConsoleApi.DeleteProcThreadAttributeList(_startupInfo.lpAttributeList);
            Marshal.FreeHGlobal(_startupInfo.lpAttributeList);
            _startupInfo.lpAttributeList = IntPtr.Zero;
        }

        if (ProcessInfo.hProcess != IntPtr.Zero)
        {
            PseudoConsoleApi.CloseHandle(ProcessInfo.hProcess);
        }
        if (ProcessInfo.hThread != IntPtr.Zero)
        {
            PseudoConsoleApi.CloseHandle(ProcessInfo.hThread);
        }
    }
}
