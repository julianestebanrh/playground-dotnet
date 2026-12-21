using System.Runtime.InteropServices;

namespace Playground.App.Core;

/// <summary>
/// The published Windows exe is a GUI app (no console window). When it is started from a terminal, for example with
/// <c>--browser</c>, re-attach to that terminal so the URL and Ctrl+C hint still show up.
/// </summary>
static class WinConsole
{
    const uint AttachParentProcess = 0xFFFFFFFF;

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AttachConsole(uint processId);

    public static void AttachToParent()
    {
        if (OperatingSystem.IsWindows()) _ = AttachConsole(AttachParentProcess);
    }
}
