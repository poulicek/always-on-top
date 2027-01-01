using static AlwaysOnTop.Native;

namespace AlwaysOnTop;

internal enum Corner { None, TopRight, BottomRight }

// Compact size and placement shared by CornerShrinker and EdgeAppMode.
internal static class Compact
{
    // Window rect at 100 % scaling (618 x 768 px at 150 %), times the monitor's scale.
    public const int WidthAt96 = 412, HeightAt96 = 512;

    public static Corner DockedCorner(IntPtr hwnd)
    {
        if (!Edges.IsDockedRightCorner(hwnd) || !Edges.Frame(hwnd, out var f)) return Corner.None;
        var wa = Edges.WorkArea(f);
        var pad = Edges.Padding(Edges.Scale(hwnd));
        return Math.Abs(f.Top - (wa.Top + pad)) <= Math.Abs(f.Bottom - (wa.Bottom - pad)) ? Corner.TopRight : Corner.BottomRight;
    }

    // Compact size (never larger than `from` or the work area) at the top-right of `from`, then the visible frame is
    // aligned into the padded corner it was docked in, else kept inside the work area. Apps may enforce a minimum size;
    // the alignment uses the size the window actually took.
    public static void Place(IntPtr hwnd, RECT from, Corner corner)
    {
        var wa = Edges.WorkArea(from);
        var scale = Edges.Scale(hwnd);
        var width = Math.Min(Math.Min((int)Math.Round(WidthAt96 * scale), from.Width), wa.Width);
        var height = Math.Min(Math.Min((int)Math.Round(HeightAt96 * scale), from.Height), wa.Height);
        SetWindowPos(hwnd, IntPtr.Zero, from.Right - width, from.Top, width, height, SWP_NOZORDER | SWP_NOACTIVATE);
        if (corner == Corner.None) { KeepInWorkArea(hwnd); return; }

        if (!Edges.Frame(hwnd, out var f) || !GetWindowRect(hwnd, out var w)) return;
        var pad = Edges.Padding(Edges.Scale(hwnd));
        var dx = wa.Right - pad - f.Right;
        var dy = corner == Corner.TopRight ? wa.Top + pad - f.Top : wa.Bottom - pad - f.Bottom;
        if (dx != 0 || dy != 0) SetWindowPos(hwnd, IntPtr.Zero, w.Left + dx, w.Top + dy, 0, 0, SWP_NOZORDER | SWP_NOSIZE | SWP_NOACTIVATE);
    }

    public static void KeepInWorkArea(IntPtr hwnd)
    {
        if (!Edges.Frame(hwnd, out var f) || !GetWindowRect(hwnd, out var w)) return;
        var wa = Edges.WorkArea(f);
        var dx = f.Right > wa.Right ? wa.Right - f.Right : 0;
        var dy = f.Bottom > wa.Bottom ? wa.Bottom - f.Bottom : 0;
        if (f.Left + dx < wa.Left) dx = wa.Left - f.Left;                 // left/top win when it does not fit
        if (f.Top + dy < wa.Top) dy = wa.Top - f.Top;
        if (dx != 0 || dy != 0) SetWindowPos(hwnd, IntPtr.Zero, w.Left + dx, w.Top + dy, 0, 0, SWP_NOZORDER | SWP_NOSIZE | SWP_NOACTIVATE);
    }
}

// Settings.CompactCornerPins: a window pinned by DOCKING it into a right-hand corner (auto pin) shrinks to the compact
// size in that corner; when it leaves the pinned set the shrunk dimensions get their original value back:
//   - still docked (unpinned from a menu, Exit): anchored to the corner it sits in,
//   - dragged out of the corner: the point of the title bar under the cursor stays under the cursor,
//   - anything else (moved by keyboard, closed): top-left kept; always pulled back inside the work area,
//   - maximized/minimized meanwhile: the original size is applied as soon as it is restored.
// Pins from the title-bar menu never resize. Skipped: fixed-size windows (no WS_THICKFRAME - dialogs would be cut
// off), maximized/minimized windows, and Edge windows that EdgeAppMode turns into compact app windows (if it declines
// one - no address bar, app window failed - that window is shrunk here instead).
internal sealed class CornerShrinker : IDisposable
{
    private const long WS_THICKFRAME = 0x00040000;

    private readonly Pinner _pinner;
    private readonly EdgeAppMode _edge;
    private readonly Dictionary<IntPtr, (int? Width, int? Height)> _original = new();   // null = not shrunk
    private readonly Dictionary<IntPtr, (int? Width, int? Height)> _pending = new();    // released while maximized/minimized
    private readonly System.Windows.Forms.Timer _watch = new() { Interval = 500 };

    // Corner pins waiting for their app to finish its own reaction to being put on top (e.g. turning into a smaller
    // view): the shrink is applied to what the window has become, never before it.
    private sealed class Waiting
    {
        public Corner Corner;
        public RECT Last;
        public int Stable, Ticks;
    }

    private readonly Dictionary<IntPtr, Waiting> _waiting = new();
    private readonly System.Windows.Forms.Timer _settle = new() { Interval = 100 };

    public bool Enabled { get; set; }

    public CornerShrinker(Pinner pinner, EdgeAppMode edge, bool enabled)
    {
        _pinner = pinner;
        _edge = edge;
        Enabled = enabled;
        _pinner.Pinned += OnPinned;
        _pinner.Released += OnReleased;
        _edge.Declined += OnEdgeDeclined;
        _watch.Tick += (_, _) => OnWatch();
        _settle.Tick += (_, _) => OnSettle();
    }

    private void OnPinned(IntPtr hwnd, bool auto)
    {
        _pending.Remove(hwnd);
        if (auto && !_edge.Handles(hwnd)) Schedule(hwnd);
    }

    private void OnEdgeDeclined(IntPtr hwnd)
    {
        if (_pinner.IsAutoPinned(hwnd)) Schedule(hwnd);
    }

    private void Schedule(IntPtr hwnd)
    {
        if (!Enabled || _original.ContainsKey(hwnd) || !GetWindowRect(hwnd, out var rect)) return;
        _waiting[hwnd] = new Waiting { Corner = Compact.DockedCorner(hwnd), Last = rect };   // corner read before the app moves
        _pinner.Settling.Add(hwnd);
        _settle.Start();
    }

    // Applied once the window has kept its place for 300 ms, at the latest after 1.5 s.
    private void OnSettle()
    {
        foreach (var (hwnd, wait) in _waiting.ToList())
        {
            if (!IsWindow(hwnd) || !GetWindowRect(hwnd, out var rect)) { Cancel(hwnd); continue; }
            var same = rect.Left == wait.Last.Left && rect.Top == wait.Last.Top && rect.Width == wait.Last.Width && rect.Height == wait.Last.Height;
            wait.Stable = same ? wait.Stable + 1 : 0;
            wait.Last = rect;
            if (wait.Stable < 3 && ++wait.Ticks < 15) continue;
            Shrink(hwnd, wait.Corner);
            Cancel(hwnd);
        }
        if (_waiting.Count == 0) _settle.Stop();
    }

    private void Cancel(IntPtr hwnd)
    {
        _waiting.Remove(hwnd);
        _pinner.Settling.Remove(hwnd);
    }

    // Also puts a window that its app resized away from the corner back into it.
    private void Shrink(IntPtr hwnd, Corner corner)
    {
        if (!Enabled || _original.ContainsKey(hwnd) || !IsWindow(hwnd) || IsZoomed(hwnd) || IsIconic(hwnd)) return;
        if ((GetWindowLongPtr(hwnd, GWL_STYLE).ToInt64() & WS_THICKFRAME) == 0) return;
        if (!GetWindowRect(hwnd, out var before)) return;
        Compact.Place(hwnd, before, corner);
        if (!GetWindowRect(hwnd, out var after) || (after.Width == before.Width && after.Height == before.Height)) return;
        // Only shrunk dimensions are remembered; the others stay whatever they are at release.
        _original[hwnd] = (after.Width < before.Width ? before.Width : null, after.Height < before.Height ? before.Height : null);
        Log.Write($"compact {hwnd} '{WindowTitle(hwnd)}' {before.Width}x{before.Height} -> {after.Width}x{after.Height}");
    }

    private void OnReleased(IntPtr hwnd)
    {
        Cancel(hwnd);
        if (_original.Remove(hwnd, out var size)) Restore(hwnd, size);
    }

    private void Restore(IntPtr hwnd, (int? Width, int? Height) original)
    {
        if (!IsWindow(hwnd)) return;
        if (IsZoomed(hwnd) || IsIconic(hwnd)) { _pending[hwnd] = original; _watch.Start(); return; }
        if (!GetWindowRect(hwnd, out var cur)) return;
        var size = (Width: original.Width ?? cur.Width, Height: original.Height ?? cur.Height);

        int left = cur.Left, top = cur.Top;
        var corner = Compact.DockedCorner(hwnd);
        if (corner != Corner.None)
        {
            left = cur.Right - size.Width;
            if (corner == Corner.BottomRight) top = cur.Bottom - size.Height;
        }
        else
        {
            var pt = Cursor.Position;
            var titleDepth = (int)Math.Round(48 * Edges.Scale(hwnd));
            if (pt.X >= cur.Left && pt.X < cur.Right && pt.Y >= cur.Top && pt.Y < cur.Top + titleDepth)
                left = pt.X - (int)Math.Round((pt.X - cur.Left) * (double)size.Width / Math.Max(1, cur.Width));
        }
        SetWindowPos(hwnd, IntPtr.Zero, left, top, size.Width, size.Height, SWP_NOZORDER | SWP_NOACTIVATE);
        Compact.KeepInWorkArea(hwnd);
        Log.Write($"compact {hwnd} restored to {size.Width}x{size.Height}");
    }

    // Maximized or minimized when released: the original size is applied once it is restored. (Changing its restore
    // rect with SetWindowPlacement is not reliable - WinForms re-applies its own cached bounds, DPI-unaware apps take
    // the rect in scaled coordinates.) Polled every 500 ms, only while such a window exists.
    private void OnWatch()
    {
        foreach (var (hwnd, size) in _pending.ToList())
        {
            if (!IsWindow(hwnd)) { _pending.Remove(hwnd); continue; }
            if (IsZoomed(hwnd) || IsIconic(hwnd)) continue;
            _pending.Remove(hwnd);
            Restore(hwnd, size);
        }
        if (_pending.Count == 0) _watch.Stop();
    }

    // Exit: everything back to its original size (the windows are still docked, so anchored to their corner).
    public void Dispose()
    {
        _pinner.Pinned -= OnPinned;
        _pinner.Released -= OnReleased;
        _edge.Declined -= OnEdgeDeclined;
        foreach (var (hwnd, size) in _original) Restore(hwnd, size);     // maximized/minimized ones cannot wait - kept as they are
        _original.Clear();
        _watch.Dispose();
        _settle.Dispose();
        _waiting.Clear();
        _pending.Clear();
    }
}
