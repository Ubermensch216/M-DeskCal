using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace DeskCal.App;

/// <summary>
/// Keeps a WPF window "on the desktop": a normal top-level tool window pinned directly above the
/// desktop (Progman) in the Z-order, so every application window is above it, but it is above the
/// wallpaper and desktop icons. The window is never re-parented: re-parenting a WPF per-pixel-alpha
/// (layered) window under Progman/WorkerW leaves it permanently blank (verified on Windows 11 26200;
/// on 26300 no window of ours renders inside Progman or its WorkerW at all), and a child of the desktop
/// cannot receive mouse input anyway. The board lets the icons through instead (see <see cref="DesktopIcons"/>).
/// </summary>
internal static class DesktopHost
{
    public static string LastDiagnostics { get; private set; } = "";

    /// <summary>Pin the window just above the desktop. Rect is in physical screen pixels.</summary>
    public static bool Pin(Window window, RectInt screenRect)
    {
        var hwnd = new WindowInteropHelper(window).EnsureHandle();
        var state = Guard(window, hwnd);
        state.Floating = false;

        long ex = GetWindowLongPtr(hwnd, GWL_EXSTYLE);
        ex = (ex & ~WS_EX_TOPMOST) | WS_EX_TOOLWINDOW; // no taskbar button / Alt+Tab entry
        SetWindowLongPtr(hwnd, GWL_EXSTYLE, ex);

        // Position/size and Z-order are set in separate calls. Right after Windows starts, placing the window in the Z-order can be
        // refused (the window just above the desktop may belong to a process we may not order against); done in one call, that
        // refusal also dropped the move and resize, and the board came up at its default 640x480. Our own window can always be moved.
        bool moved = MoveTo(hwnd, screenRect);
        bool ordered = SetWindowPos(hwnd, ZOrderAboveDesktop(hwnd), 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW);
        int zErr = ordered ? 0 : Marshal.GetLastWin32Error();
        var now = GetScreenRect(window);
        LastDiagnostics = $"pin ok={moved} zorder={ordered}{(ordered ? "" : $" err={zErr}")} progman=0x{FindWindow("Progman", null):X} rect={screenRect}" +
                          (now == screenRect ? "" : $" actual={now}");
        return moved;   // the 1 s timer re-asserts the Z-order (Repin) if it was refused here
    }

    /// <summary>Move and size a window that is already shown, leaving its Z-order alone. Rect is in physical screen pixels.</summary>
    public static void Move(Window window, RectInt screenRect) => MoveTo(new WindowInteropHelper(window).EnsureHandle(), screenRect);

    /// <summary>Move and size without touching the Z-order. Moving onto a monitor with another DPI makes WPF resize the window
    /// to keep its scale (WM_DPICHANGED); the saved rect is in physical pixels, so it is applied once more in that case.</summary>
    private static bool MoveTo(nint hwnd, RectInt r)
    {
        const uint flags = SWP_NOZORDER | SWP_NOACTIVATE | SWP_SHOWWINDOW;
        bool ok = SetWindowPos(hwnd, 0, r.X, r.Y, r.Width, r.Height, flags);
        if (ok && GetWindowRect(hwnd, out var a) && (a.Left != r.X || a.Top != r.Y || a.Right - a.Left != r.Width || a.Bottom - a.Top != r.Height))
            ok = SetWindowPos(hwnd, 0, r.X, r.Y, r.Width, r.Height, flags);
        return ok;
    }

    /// <summary>Re-assert the Z-order only (no move/resize); cheap, safe to call from a timer.</summary>
    public static void Repin(Window window)
    {
        var hwnd = new WindowInteropHelper(window).EnsureHandle();
        Guard(window, hwnd).Floating = false;
        var progman = FindWindow("Progman", null);
        if (progman == 0) return;
        // Already directly above Progman? Nothing to do.
        if (GetWindow(hwnd, GW_HWNDNEXT) == progman) return;
        SetWindowPos(hwnd, ZOrderAboveDesktop(hwnd), 0, 0, 0, 0,
                     SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
    }

    /// <summary>Edit mode: float above all windows so it can be moved and resized.</summary>
    public static void Float(Window window)
    {
        var hwnd = new WindowInteropHelper(window).EnsureHandle();
        Guard(window, hwnd).Floating = true;
        SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_SHOWWINDOW);
    }

    /// <summary>Raise <paramref name="window"/> above background windows while keeping it directly behind <paramref name="frontWindow"/> (without stealing focus).</summary>
    public static void FloatBehind(Window window, Window frontWindow)
    {
        var hwnd = new WindowInteropHelper(window).EnsureHandle();
        var frontHwnd = new WindowInteropHelper(frontWindow).Handle;
        if (frontHwnd == 0 || frontHwnd == hwnd) { Float(window); return; }
        Guard(window, hwnd).Floating = true;
        if ((GetWindowLongPtr(hwnd, GWL_EXSTYLE) & WS_EX_TOPMOST) != 0)
            SetWindowPos(hwnd, HWND_NOTOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        SetWindowPos(hwnd, frontHwnd, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW);
    }

    // ---- Z-order guard ------------------------------------------------------
    // Clicking or activating a window makes Windows raise it above every other normal window. For a pinned
    // board that is exactly the bug: after a click it would cover (and swallow clicks meant for) other apps.
    // The hook rewrites every Z-order change of a pinned window back to "directly above the desktop".

    private sealed class PinState { public volatile bool Floating; }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Window, PinState> States = new();

    private static PinState Guard(Window window, nint hwnd)
    {
        if (States.TryGetValue(window, out var s)) return s;
        s = new PinState();
        States.Add(window, s);
        var state = s;
        HwndSource.FromHwnd(hwnd)?.AddHook((nint h, int msg, nint wParam, nint lParam, ref bool handled) =>
        {
            if (msg != WM_WINDOWPOSCHANGING || state.Floating) return 0;
            var pos = Marshal.PtrToStructure<WINDOWPOS>(lParam);
            if ((pos.flags & SWP_NOZORDER) != 0) return 0;
            pos.hwndInsertAfter = ZOrderAboveDesktop(h);
            Marshal.StructureToPtr(pos, lParam, false);
            return 0;
        });
        return s;
    }

    /// <summary>True while the window floats above other windows (edit mode, "bring to front"), i.e. not pinned on the desktop.</summary>
    public static bool IsFloating(Window window) => States.TryGetValue(window, out var s) && s.Floating;

    /// <summary>Let every mouse event (and drag-and-drop) pass through the window to whatever is under it.</summary>
    public static void SetClickThrough(Window window, bool on)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == 0) return;
        long ex = GetWindowLongPtr(hwnd, GWL_EXSTYLE);
        long next = on ? ex | WS_EX_TRANSPARENT : ex & ~WS_EX_TRANSPARENT;
        if (next != ex) SetWindowLongPtr(hwnd, GWL_EXSTYLE, next);
    }

    /// <summary>Current window rect in physical screen pixels.</summary>
    public static RectInt GetScreenRect(Window window)
    {
        var hwnd = new WindowInteropHelper(window).EnsureHandle();
        GetWindowRect(hwnd, out var r);
        return new RectInt(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);
    }

    // The handle to pass as "insert after" so that we end up directly above Progman.
    private static nint ZOrderAboveDesktop(nint self)
    {
        var progman = FindWindow("Progman", null);
        if (progman == 0) return HWND_BOTTOM;
        // Window currently directly above Progman; placing ourselves after it puts us between.
        var above = GetWindow(progman, GW_HWNDPREV);
        while (above == self && above != 0) above = GetWindow(above, GW_HWNDPREV);
        return above == 0 ? HWND_TOP : above;
    }

    // ---- P/Invoke ---------------------------------------------------------

    public readonly record struct RectInt(int X, int Y, int Width, int Height);

    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct WINDOWPOS { public nint hwnd, hwndInsertAfter; public int x, y, cx, cy; public uint flags; }

    private const int WM_WINDOWPOSCHANGING = 0x0046;
    private const int GWL_EXSTYLE = -20;
    private const long WS_EX_TOPMOST = 0x8, WS_EX_TRANSPARENT = 0x20, WS_EX_TOOLWINDOW = 0x80;
    private const uint SWP_NOSIZE = 0x1, SWP_NOMOVE = 0x2, SWP_NOZORDER = 0x4, SWP_NOACTIVATE = 0x10, SWP_SHOWWINDOW = 0x40;
    private const uint GW_HWNDNEXT = 2, GW_HWNDPREV = 3;
    private static readonly nint HWND_TOP = 0, HWND_BOTTOM = 1, HWND_TOPMOST = -1, HWND_NOTOPMOST = -2;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint FindWindow(string? cls, string? title);
    [DllImport("user32.dll")] private static extern nint GetWindow(nint hwnd, uint cmd);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint hwnd, out RECT rect);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern long GetWindowLongPtr(nint hwnd, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] private static extern long SetWindowLongPtr(nint hwnd, int index, long value);
}
