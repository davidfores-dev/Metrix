using System.Runtime.InteropServices;

namespace Metrix.App.Native;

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

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);

    private delegate void WinEventDelegate(IntPtr hWinEventHook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime);

    [DllImport("user32.dll")]
    private static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr hmodWinEventProc, WinEventDelegate lpfnWinEventProc, uint idProcess, uint idThread, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern bool UnhookWinEvent(IntPtr hWinEventHook);

    private const uint EventSystemForeground = 0x0003;
    private const uint WineventOutofcontext = 0x0000;

    // Kept alive as fields so the GC doesn't collect the delegate while the unmanaged hook still
    // holds a pointer to it (a classic native-interop leak: the hook would eventually call into
    // freed memory).
    private static WinEventDelegate? _foregroundChangedDelegate;
    private static IntPtr _foregroundHook = IntPtr.Zero;

    private static readonly IntPtr HwndTopmost = new(-1);
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoActivate = 0x0010;

    // Without this, SetWindowPos sends WM_WINDOWPOSCHANGING/CHANGED synchronously to every
    // affected window in the z-order and blocks the CALLING thread until each one's message
    // queue processes it. EnsureTopmost runs on the UI thread, every 500ms AND on every single
    // foreground-change event system-wide (see RegisterForegroundChangedHook) -- if the
    // foreground window at that moment (a fullscreen game under full GPU/CPU load) is slow to
    // pump its queue, that one call can stall for a long time, and since this is WPF's only UI
    // thread, EVERYTHING on it stalls with it: both DispatcherTimers, the graph, the FPS text,
    // the whole app. That's what "toda la app se congela hasta que llega otro cambio de foco"
    // actually was -- not the graph, not the data pipeline (which kept running fine on its own
    // background ETW thread the whole time), but this one blocking Win32 call shared by
    // everything that runs on the UI thread. SWP_ASYNCWINDOWPOS makes Windows post the request
    // and return immediately instead of waiting for those other windows.
    private const uint SwpAsyncWindowPos = 0x4000;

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
    /// Re-asserts this window at the top of the z-order without stealing focus. WPF's
    /// Topmost="True" only places the window once -- when another app (a game, a launcher,
    /// a UAC prompt) marks its own window topmost too, ours can end up buried behind it even
    /// though Topmost is still "true". Calling this on every tick keeps the overlay visible
    /// regardless of what else just grabbed the topmost band.
    /// </summary>
    public static void EnsureTopmost(IntPtr hwnd) =>
        SetWindowPos(hwnd, HwndTopmost, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate | SwpAsyncWindowPos);

    /// <summary>
    /// Fixes the HUD getting buried the instant a game (or any other window) launches and takes
    /// the foreground: instead of waiting for the next periodic EnsureTopmost tick (up to
    /// ~500ms, which reads as "the overlay vanished"), this reclaims the topmost spot the very
    /// moment any window becomes foreground. SetWinEventHook is a plain accessibility/automation
    /// API (the same one screen readers use) -- it only *observes* foreground-change
    /// notifications broadcast by the OS, it does not inject code into or hook the game's own
    /// process in any way.
    /// </summary>
    public static void RegisterForegroundChangedHook(Action onForegroundChanged)
    {
        _foregroundChangedDelegate = (_, _, _, _, _, _, _) => onForegroundChanged();
        _foregroundHook = SetWinEventHook(
            EventSystemForeground, EventSystemForeground,
            IntPtr.Zero, _foregroundChangedDelegate,
            0, 0, WineventOutofcontext);
    }

    public static void UnregisterForegroundChangedHook()
    {
        if (_foregroundHook != IntPtr.Zero)
        {
            UnhookWinEvent(_foregroundHook);
            _foregroundHook = IntPtr.Zero;
        }

        _foregroundChangedDelegate = null;
    }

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
