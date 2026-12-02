using System.Runtime.InteropServices;
using Accessibility;

namespace DeskCal.App;

/// <summary>
/// Where the desktop icons are, in physical screen pixels — so the pinned board can leave a transparent hole at each one
/// (the icon then shows through and its clicks reach Explorer). Read through MSAA on the desktop's icon list
/// (Progman → SHELLDLL_DefView → SysListView32): documented, read-only, no code injected into Explorer.
/// </summary>
/// <remarks>
/// Why holes and not "draw the board behind the icons": on Windows 11 26H2 (build 26300) a window placed inside Progman or its
/// WorkerW — above or below SHELLDLL_DefView, per-pixel or constant-alpha layered, before or after the 0x052C message —
/// never appears on screen (measured 2026-12-03). Only top-level windows render, and a top-level window cannot go below Progman.
/// </remarks>
internal static class DesktopIcons
{
    /// <summary>The visible icons' rectangles; empty when the icons are hidden or the list cannot be read.</summary>
    public static List<DesktopHost.RectInt> GetScreenRects()
    {
        var result = new List<DesktopHost.RectInt>();
        var list = FindIconList();
        if (list == 0 || !IsWindowVisible(list)) return result;    // "Show desktop icons" is off
        IAccessible? acc = null;
        try
        {
            var iid = IID_IAccessible;
            if (AccessibleObjectFromWindow(list, OBJID_CLIENT, ref iid, out var obj) != 0 || obj is not IAccessible a) return result;
            acc = a;
            int count = acc.accChildCount;
            if (count <= 0) return result;
            var kids = new object[count];
            if (AccessibleChildren(acc, 0, count, kids, out int got) != 0) return result;
            for (int i = 0; i < got; i++)
            {
                if (kids[i] is not int child) continue;      // list items are simple children; the header control is an object
                acc.accLocation(out int x, out int y, out int w, out int h, child);
                if (w > 0 && h > 0) result.Add(new DesktopHost.RectInt(x, y, w, h));
            }
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or ArgumentException or UnauthorizedAccessException)
        {
            // Explorer restarting or busy: no holes this time, the next tick tries again
        }
        finally
        {
            if (acc is not null && Marshal.IsComObject(acc)) Marshal.ReleaseComObject(acc);
        }
        return result;
    }

    private static nint FindIconList()
    {
        var progman = FindWindow("Progman", null);
        var defView = progman == 0 ? 0 : FindWindowEx(progman, 0, "SHELLDLL_DefView", null);
        if (defView == 0)
        {
            // Older layout: the icons live in one of the top-level WorkerW windows.
            for (nint w = FindWindowEx(0, 0, "WorkerW", null); w != 0 && defView == 0; w = FindWindowEx(0, w, "WorkerW", null))
                defView = FindWindowEx(w, 0, "SHELLDLL_DefView", null);
        }
        return defView == 0 ? 0 : FindWindowEx(defView, 0, "SysListView32", null);
    }

    private const uint OBJID_CLIENT = 0xFFFFFFFC;
    private static readonly Guid IID_IAccessible = new("618736E0-3C3D-11CF-810C-00AA00389B71");

    [DllImport("oleacc.dll")]
    private static extern int AccessibleObjectFromWindow(nint hwnd, uint objectId, ref Guid iid, [MarshalAs(UnmanagedType.Interface)] out object? obj);

    [DllImport("oleacc.dll")]
    private static extern int AccessibleChildren(IAccessible container, int start, int count,
        [Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 2)] object[] children, out int obtained);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint FindWindow(string? cls, string? title);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint FindWindowEx(nint parent, nint after, string? cls, string? title);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint hwnd);
}
