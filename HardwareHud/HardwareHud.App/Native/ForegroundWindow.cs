using System.Runtime.InteropServices;

namespace HardwareHud.App.Native;

/// <summary>
/// Asks the OS which window currently has focus — the same information alt-tab uses.
/// Read-only, no access to the target process's memory or handles.
/// </summary>
internal static class ForegroundWindow
{
    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    public static int GetForegroundProcessId()
    {
        var hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero)
        {
            return -1;
        }

        GetWindowThreadProcessId(hwnd, out var pid);
        return (int)pid;
    }
}
