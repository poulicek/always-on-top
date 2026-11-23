using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Automation;
using static AlwaysOnTop.Native;

namespace AlwaysOnTop;

// EXPERIMENT (branch experiment/favicon-overlay, Settings.FaviconOverlay): every Edge browser window shows the favicon
// of its current tab as the small overlay on its taskbar button (ITaskbarList3.SetOverlayIcon - accepted for windows of
// other processes), updated when the tab changes. Nothing is injected and the page is not touched or reloaded.
//   * Trigger: the window title changes (Edge shows the active tab's title) - an out-of-context
//     EVENT_OBJECT_NAMECHANGE hook limited to the Edge processes that own browser windows. Captures run 0.7 s, 2.5 s
//     and 6 s after the last change (the favicon can arrive after the title; a loading spinner is replaced later).
//   * Favicon: Edge does not expose it (UIA shows only the tab's buttons), so it is cut out of the window's own
//     rendering: UIA gives the selected TabItem's rect, PrintWindow(PW_RENDERFULLCONTENT) renders the window (works
//     when it is covered; not when minimized - the last overlay stays), and the first "ink" columns after the tab's
//     edge give the icon; it is cut as a 16 DIP square (the overlay's own size) and the tab background is turned into
//     transparency.
//   * Edge uses the same overlay for its profile badge (e.g. a work profile's briefcase); this replaces it.
// Off / Exit removes the overlays this class set.
internal sealed class FaviconOverlay : IDisposable
{
    private const uint EVENT_OBJECT_NAMECHANGE = 0x800C;
    private const uint PW_RENDERFULLCONTENT = 2;
    private static readonly int[] PassesMs = { 700, 2500, 6000 };

    private readonly WinEventProc _proc;
    private readonly Control _ui;
    private readonly Dictionary<uint, IntPtr> _hooks = new();          // Edge process id -> name-change hook
    private readonly Dictionary<IntPtr, State> _windows = new();       // tracked browser windows
    private ITaskbarList3? _taskbar;
    private bool _enabled;

    private sealed class State
    {
        public int Generation;
        public long Hash;
        public IntPtr Icon;
        public bool Busy;
    }

    public FaviconOverlay(Control ui, bool enabled)
    {
        _ui = ui;
        _proc = OnWinEvent;
        Enabled = enabled;
    }

    public bool Enabled
    {
        get => _enabled;
        set
        {
            if (_enabled == value) return;
            _enabled = value;
            if (value) EnumWindows((h, _) => { if (EdgeAppMode.IsBrowserWindow(h)) Track(h); return true; }, IntPtr.Zero);
            else Clear();
        }
    }

    // Foreground changes (from SystemMenuHook) discover new browser windows and new Edge processes.
    public void OnForeground(IntPtr hwnd)
    {
        if (_enabled && !_windows.ContainsKey(hwnd) && EdgeAppMode.IsBrowserWindow(hwnd)) Track(hwnd);
    }

    private void Track(IntPtr hwnd)
    {
        _windows[hwnd] = new State();
        GetWindowThreadProcessId(hwnd, out var pid);
        if (!_hooks.ContainsKey(pid))
        {
            var hook = SetWinEventHook(EVENT_OBJECT_NAMECHANGE, EVENT_OBJECT_NAMECHANGE, IntPtr.Zero, _proc, pid, 0, WINEVENT_OUTOFCONTEXT);
            if (hook != IntPtr.Zero) _hooks[pid] = hook;
        }
        Schedule(hwnd);
    }

    private void OnWinEvent(IntPtr hook, uint ev, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
    {
        if (!_enabled || idObject != 0 || idChild != 0) return;              // only the window's own title
        if (_windows.ContainsKey(hwnd)) Schedule(hwnd);
        else if (EdgeAppMode.IsBrowserWindow(hwnd)) Track(hwnd);
    }

    private void Schedule(IntPtr hwnd)
    {
        if (!_windows.TryGetValue(hwnd, out var state)) return;
        var generation = ++state.Generation;
        foreach (var delay in PassesMs)
        {
            var timer = new System.Windows.Forms.Timer { Interval = delay };
            timer.Tick += (_, _) =>
            {
                timer.Dispose();
                if (state.Generation == generation) Update(hwnd, state);
            };
            timer.Start();
        }
    }

    private void Update(IntPtr hwnd, State state)
    {
        if (!_enabled || state.Busy) return;
        if (!IsWindow(hwnd)) { Forget(hwnd); return; }
        state.Busy = true;
        Task.Run(() => Capture(hwnd)).ContinueWith(t => _ui.BeginInvoke(() =>
        {
            state.Busy = false;
            using var icon = t.Status == TaskStatus.RanToCompletion ? t.Result : null;
            if (icon == null || !_enabled || !_windows.ContainsKey(hwnd)) return;
            var hash = Hash(icon);
            if (hash == state.Hash) return;
            var hicon = icon.GetHicon();
            _taskbar ??= CreateTaskbar();
            var hr = _taskbar?.SetOverlayIcon(hwnd, hicon, WindowTitle(hwnd)) ?? -1;
            if (hr != 0) { DestroyIcon(hicon); Log.Write($"favicon overlay: SetOverlayIcon failed 0x{hr:X8}"); return; }
            if (state.Icon != IntPtr.Zero) DestroyIcon(state.Icon);
            state.Icon = hicon;
            state.Hash = hash;
        }));
    }

    private void Forget(IntPtr hwnd)
    {
        if (!_windows.Remove(hwnd, out var state)) return;
        if (state.Icon != IntPtr.Zero) DestroyIcon(state.Icon);
    }

    private void Clear()
    {
        foreach (var hook in _hooks.Values) UnhookWinEvent(hook);
        _hooks.Clear();
        foreach (var (hwnd, state) in _windows)
        {
            state.Generation++;                                              // cancels pending passes
            if (state.Icon == IntPtr.Zero) continue;
            if (IsWindow(hwnd)) _taskbar?.SetOverlayIcon(hwnd, IntPtr.Zero, null);
            DestroyIcon(state.Icon);
        }
        _windows.Clear();
    }

    public void Dispose() => Clear();

    // ---- capture (thread pool) ----

    private static Bitmap? Capture(IntPtr hwnd)
    {
        if (!IsWindow(hwnd) || IsIconic(hwnd) || !GetWindowRect(hwnd, out var wr)) return null;
        var (tab, close) = SelectedTab(hwnd);
        if (tab is not { } t || t.IsEmpty || double.IsInfinity(t.Width)) return null;
        var scale = Edges.Scale(hwnd);

        using var shot = new Bitmap(wr.Width, wr.Height, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(shot))
        {
            var dc = g.GetHdc();
            var ok = PrintWindow(hwnd, dc, PW_RENDERFULLCONTENT);
            g.ReleaseHdc(dc);
            if (!ok) return null;
        }
        // Favicon box = the close button mirrored: same size and height, as far from the tab's left edge as the close
        // button is from its right edge. Without a close button: ink scan of the tab's left part.
        if (close is { } c && !c.IsEmpty && !double.IsInfinity(c.Width) && c.Width > 4)
        {
            var size = (int)Math.Round(c.Width);
            var margin = (int)Math.Round(4 * scale);
            var bx = (int)Math.Round(t.X + (t.Right - c.Right)) - wr.Left;
            var by = (int)Math.Round(c.Y) - wr.Top;
            var area = new Rectangle(bx - margin, by - margin, size + 2 * margin, size + 2 * margin);
            if (area.X < 0 || area.Y < 0 || area.Right > shot.Width || area.Bottom > shot.Height) return null;
            using var around = shot.Clone(area, PixelFormat.Format32bppArgb);
            return Cut(around, margin, margin, size, Background(Pixels(around)));
        }
        var x = (int)t.X - wr.Left;
        var y = (int)t.Y - wr.Top;
        var w = Math.Min((int)Math.Round(64 * scale), (int)t.Width);
        var h = (int)t.Height;
        if (x < 0 || y < 0 || w <= 0 || h <= 0 || x + w > shot.Width || y + h > shot.Height) return null;
        using var region = shot.Clone(new Rectangle(x, y, w, h), PixelFormat.Format32bppArgb);
        return ExtractIcon(region, (int)Math.Round(16 * scale), (int)Math.Round(6 * scale));
    }

    // The selected tab of the browser window and its close button (UIA, web content skipped).
    private static (System.Windows.Rect? Tab, System.Windows.Rect? Close) SelectedTab(IntPtr hwnd)
    {
        var walker = TreeWalker.ControlViewWalker;
        var queue = new Queue<(AutomationElement El, int Depth)>();
        queue.Enqueue((AutomationElement.FromHandle(hwnd), 0));
        var visited = 0;
        while (queue.Count > 0 && visited++ < 1500)
        {
            var (el, depth) = queue.Dequeue();
            var type = el.Current.ControlType;
            if (type == ControlType.Document) continue;
            if (type == ControlType.TabItem)
            {
                if (el.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var p) && ((SelectionItemPattern)p).Current.IsSelected)
                {
                    System.Windows.Rect? close = null;
                    var raw = TreeWalker.RawViewWalker;
                    for (var child = raw.GetFirstChild(el); child != null; child = raw.GetNextSibling(child))
                        if (child.Current.ClassName.Contains("CloseButton", StringComparison.Ordinal)) { close = child.Current.BoundingRectangle; break; }
                    return (el.Current.BoundingRectangle, close);
                }
                continue;
            }
            if (depth >= 14) continue;
            for (var child = walker.GetFirstChild(el); child != null; child = walker.GetNextSibling(child))
                queue.Enqueue((child, depth + 1));
        }
        return (null, null);
    }

    // Fallback without a close button. Background = the most common colour of the tab's left part. The icon starts at the first column (after the tab's
    // own edge) with pixels clearly different from it; a size x size square is centred on the ink found within one icon
    // width from there. Alpha from the distance to the background, colour un-blended from it.
    private static Bitmap? ExtractIcon(Bitmap region, int size, int skip)
    {
        int w = region.Width, h = region.Height;
        var px = Pixels(region);
        var bg = Background(px);
        const int Ink = 60;
        int Dist(int p) => ColorDistance(p, bg);

        int top = Math.Max(2, h / 8), bottom = Math.Min(h - 2, h - h / 8);
        var xs = -1;
        for (var x = skip; x < w && xs < 0; x++)
            for (var y = top; y < bottom; y++)
                if (Dist(px[y * w + x]) > Ink) { xs = x; break; }
        if (xs < 0) return null;

        int x0 = w, x1 = -1, y0 = h, y1 = -1;
        for (var x = xs; x < Math.Min(w, xs + size); x++)
            for (var y = top; y < bottom; y++)
                if (Dist(px[y * w + x]) > Ink) { x0 = Math.Min(x0, x); x1 = Math.Max(x1, x); y0 = Math.Min(y0, y); y1 = Math.Max(y1, y); }
        if (x1 < 0) return null;
        var left = (x0 + x1 + 1) / 2 - size / 2;
        var upper = (y0 + y1 + 1) / 2 - size / 2;

        return Cut(region, left, upper, size, bg);
    }

    private static int[] Pixels(Bitmap bmp)
    {
        var px = new int[bmp.Width * bmp.Height];
        var data = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        Marshal.Copy(data.Scan0, px, 0, px.Length);
        bmp.UnlockBits(data);
        return px;
    }

    private static int Background(int[] px)
    {
        var counts = new Dictionary<int, int>();
        foreach (var p in px) { var k = p & 0xFFFFFF; counts[k] = counts.GetValueOrDefault(k) + 1; }
        return counts.MaxBy(kv => kv.Value).Key;
    }

    private static int ColorDistance(int p, int bg) =>
        Math.Abs(((p >> 16) & 255) - ((bg >> 16) & 255)) + Math.Abs(((p >> 8) & 255) - ((bg >> 8) & 255)) + Math.Abs((p & 255) - (bg & 255));

    // size x size square at (left, upper) of src; the background colour becomes transparency (alpha from the distance
    // to it, colour un-blended from it).
    private static Bitmap Cut(Bitmap src, int left, int upper, int size, int bg)
    {
        int w = src.Width, h = src.Height;
        var px = Pixels(src);
        var outPx = new int[size * size];
        for (var y = 0; y < size; y++)
            for (var x = 0; x < size; x++)
            {
                int sx = left + x, sy = upper + y;
                if (sx < 0 || sy < 0 || sx >= w || sy >= h) continue;
                var p = px[sy * w + sx];
                var a = Math.Clamp((ColorDistance(p, bg) - 12) * 255 / 80, 0, 255);
                if (a < 24) continue;
                int Un(int c, int b) => Math.Clamp((c * 255 - b * (255 - a)) / a, 0, 255);
                outPx[y * size + x] = (a << 24) | (Un((p >> 16) & 255, (bg >> 16) & 255) << 16)
                                      | (Un((p >> 8) & 255, (bg >> 8) & 255) << 8) | Un(p & 255, bg & 255);
            }
        var icon = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        var od = icon.LockBits(new Rectangle(0, 0, size, size), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        Marshal.Copy(outPx, 0, od.Scan0, outPx.Length);
        icon.UnlockBits(od);
        return icon;
    }

    private static long Hash(Bitmap icon)
    {
        var data = icon.LockBits(new Rectangle(0, 0, icon.Width, icon.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        var px = new int[icon.Width * icon.Height];
        Marshal.Copy(data.Scan0, px, 0, px.Length);
        icon.UnlockBits(data);
        long hash = 17;
        foreach (var p in px) hash = hash * 31 + p;
        return hash;
    }

    private static ITaskbarList3? CreateTaskbar()
    {
        try
        {
            var taskbar = (ITaskbarList3)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("56FDF344-FD6D-11d0-958A-006097C9A090"))!)!;
            taskbar.HrInit();
            return taskbar;
        }
        catch (Exception ex) { Log.Write("favicon overlay: taskbar list unavailable: " + ex.Message); return null; }
    }

    [DllImport("user32.dll")] private static extern bool PrintWindow(IntPtr hwnd, IntPtr hdc, uint flags);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr icon);

    [ComImport, Guid("ea1afb91-9e28-4b86-90e9-9e9f8a5eefaf"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ITaskbarList3
    {
        void HrInit();
        void AddTab(IntPtr hwnd);
        void DeleteTab(IntPtr hwnd);
        void ActivateTab(IntPtr hwnd);
        void SetActiveAlt(IntPtr hwnd);
        void MarkFullscreenWindow(IntPtr hwnd, [MarshalAs(UnmanagedType.Bool)] bool fullscreen);
        void SetProgressValue(IntPtr hwnd, ulong completed, ulong total);
        void SetProgressState(IntPtr hwnd, int flags);
        void RegisterTab(IntPtr tab, IntPtr mdi);
        void UnregisterTab(IntPtr tab);
        void SetTabOrder(IntPtr tab, IntPtr insertBefore);
        void SetTabActive(IntPtr tab, IntPtr mdi, uint reserved);
        void ThumbBarAddButtons(IntPtr hwnd, uint count, IntPtr buttons);
        void ThumbBarUpdateButtons(IntPtr hwnd, uint count, IntPtr buttons);
        void ThumbBarSetImageList(IntPtr hwnd, IntPtr imageList);
        [PreserveSig] int SetOverlayIcon(IntPtr hwnd, IntPtr icon, [MarshalAs(UnmanagedType.LPWStr)] string? description);
    }
}
