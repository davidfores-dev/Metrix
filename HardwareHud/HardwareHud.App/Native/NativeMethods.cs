using System.Runtime.InteropServices;

namespace HardwareHud.App.Native;

internal static class NativeMethods
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_LAYERED = 0x00080000;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_NOACTIVATE = 0x08000000;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    private const uint ModControl = 0x0002;
    private const uint ModAlt = 0x0001;
    private const uint VkH = 0x48;

    public const int ToggleVisibilityHotkeyId = 1;
    public const int WmHotkey = 0x0312;

    /// <summary>
    /// Registers Ctrl+Alt+H as a system-wide hotkey so the overlay can be shown/hidden even
    /// while a game has keyboard focus. Only affects this process's own hotkey registration --
    /// doesn't hook, inject into, or otherwise touch any other process.
    /// </summary>
    public static bool RegisterToggleVisibilityHotkey(IntPtr hwnd) =>
        RegisterHotKey(hwnd, ToggleVisibilityHotkeyId, ModControl | ModAlt, VkH);

    public static void UnregisterToggleVisibilityHotkey(IntPtr hwnd) =>
        UnregisterHotKey(hwnd, ToggleVisibilityHotkeyId);

    /// <summary>
    /// Makes the window click-through (mouse input passes to whatever is behind it, e.g. the game)
    /// and hides it from the taskbar / alt-tab switcher. This never touches another process —
    /// it only changes this window's own extended style flags.
    /// </summary>
    public static void SetClickThrough(IntPtr hwnd, bool clickThrough)
    {
        var style = GetWindowLong(hwnd, GWL_EXSTYLE);
        style |= WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
        style = clickThrough ? style | WS_EX_TRANSPARENT : style & ~WS_EX_TRANSPARENT;
        SetWindowLong(hwnd, GWL_EXSTYLE, style);
    }
}
