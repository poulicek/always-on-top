using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Automation;
using static AlwaysOnTop.Native;

namespace AlwaysOnTop;

// Settings.FaviconOverlay (default on): every Edge browser window shows the favicon
// of its current tab as the small overlay on its taskbar button (ITaskbarList3.SetOverlayIcon - accepted for windows of
// other processes), updated when the tab changes. Nothing is injected and the page is not touched or reloaded.
//   * Trigger: the window title changes (Edge shows the active tab's title) - HSHELL_REDRAW from the shell hook (the
//     taskbar's own "button text changed" notification, top-level windows only). A WinEvent NAMECHANGE hook on the Edge
//     processes was dropped: Edge fires name changes for its whole UI (tab tooltips with memory usage, page content)
//     and every one of them reached this process. One capture 0.5 s after the last change - no polling. The icon is captured twice 150 ms apart: if the two differ, the tab is still loading
//     (spinner) and the previous overlay stays; only then follow-up captures run (1, 2, 3, 3 ... s) until the icon is
//     still, for at most ~20 s.
//   * Favicon: Edge does not expose it (UIA shows only the tab's buttons), so it is cut out of the window's own
//     rendering: UIA gives the selected TabItem's rect, PrintWindow(PW_RENDERFULLCONTENT) renders the window (works
//     when it is covered; not when minimized - the last overlay stays), and the first "ink" columns after the tab's
//     edge give the icon; it is cut as a 16 DIP square (the overlay's own size) and the tab background is turned into
//     transparency.
//   * The favicon sits on a rounded tile in the tab's own background colour (what the site designed it for), so it
//     stays visible on light and dark taskbars (no outline - it made the icon look cramped).
//   * Blank tab (empty address bar - new tab page -, about:blank, edge://newtab): no overlay.
//   * Only windows with a tab strip: app windows and installed sites manage their own icon - a tracked window without
//     tabs gets its overlay removed and is ignored from then on.
// Off / Exit removes the overlays this class set.
internal sealed class FaviconOverlay : IDisposable
{
    private const int HSHELL_WINDOWCREATED = 1, HSHELL_WINDOWDESTROYED = 2, HSHELL_REDRAW = 6;
    private const uint PW_RENDERFULLCONTENT = 2;
    private const int SettleMs = 500, MaxAttempts = 8;

    private readonly HostForm _ui;
    private readonly Dictionary<IntPtr, State> _windows = new();       // tracked browser windows
    private readonly HashSet<IntPtr> _ignored = new();                 // Edge windows without tabs (app windows)
    private ITaskbarList3? _taskbar;
    private bool _enabled;

    private sealed class State
    {
        public int Generation;
        public long Hash;
        public IntPtr Icon;
        public bool Busy;
    }

    public FaviconOverlay(HostForm ui, bool enabled)
    {
        _ui = ui;
        _ui.ShellMessage += OnShellMessage;
        Enabled = enabled;
    }

    public bool Enabled
    {
        get => _enabled;
        set
        {
            if (_enabled == value) return;
            _enabled = value;
            if (value)
            {
                _ui.AddShellHook();
                EnumWindows((h, _) => { if (EdgeAppMode.IsBrowserWindow(h)) Track(h); return true; }, IntPtr.Zero);
            }
            else
            {
                _ui.RemoveShellHook();
                Clear();
            }
        }
    }

    // Foreground changes (from SystemMenuHook) discover new browser windows and new Edge processes.
    public void OnForeground(IntPtr hwnd)
    {
        if (_enabled && !_windows.ContainsKey(hwnd) && !_ignored.Contains(hwnd) && EdgeAppMode.IsBrowserWindow(hwnd)) Track(hwnd);
    }

    private void Track(IntPtr hwnd)
    {
        _windows[hwnd] = new State();
        Schedule(hwnd);
    }

    // Exact codes only: HSHELL_FLASH (0x8006) is a flashing button, not a title change.
    private void OnShellMessage(int code, IntPtr hwnd)
    {
        if (!_enabled) return;
        if (code == HSHELL_WINDOWDESTROYED) { Forget(hwnd); _ignored.Remove(hwnd); return; }
        if (code != HSHELL_REDRAW && code != HSHELL_WINDOWCREATED) return;
        if (_windows.ContainsKey(hwnd)) Schedule(hwnd);
        else if (!_ignored.Contains(hwnd) && EdgeAppMode.IsBrowserWindow(hwnd)) Track(hwnd);
    }

    private void Schedule(IntPtr hwnd)
    {
        if (!_windows.TryGetValue(hwnd, out var state)) return;
        Later(hwnd, state, ++state.Generation, SettleMs, attempt: 0);
    }

    private void Later(IntPtr hwnd, State state, int generation, int delay, int attempt)
    {
        var timer = new System.Windows.Forms.Timer { Interval = delay };
        timer.Tick += (_, _) =>
        {
            timer.Dispose();
            if (state.Generation == generation) Update(hwnd, state, generation, attempt);
        };
        timer.Start();
    }

    private void Update(IntPtr hwnd, State state, int generation, int attempt)
    {
        if (!_enabled) return;
        if (!IsWindow(hwnd)) { Forget(hwnd); return; }
        if (state.Busy) { Later(hwnd, state, generation, 300, attempt); return; }
        state.Busy = true;
        Task.Run(() => Capture(hwnd)).ContinueWith(t => _ui.BeginInvoke(() =>
        {
            state.Busy = false;
            var (captured, noTabs, blank, loading) = t.Status == TaskStatus.RanToCompletion ? t.Result : (null, false, false, false);
            using var icon = captured;
            if (!_enabled || !_windows.ContainsKey(hwnd)) return;
            if (loading)
            {
                if (attempt < MaxAttempts && state.Generation == generation)
                    Later(hwnd, state, generation, Math.Min(3000, 1000 * (attempt + 1)), attempt + 1);
                return;
            }
            if (noTabs)
            {
                if (state.Icon != IntPtr.Zero) _taskbar?.SetOverlayIcon(hwnd, IntPtr.Zero, null);
                Forget(hwnd);
                if (_ignored.Count > 256) _ignored.RemoveWhere(h => !IsWindow(h));
                _ignored.Add(hwnd);
                Log.Write($"favicon overlay: '{WindowTitle(hwnd)}' has no tabs - left alone");
                return;
            }
            if (blank)
            {
                if (state.Icon != IntPtr.Zero)
                {
                    _taskbar?.SetOverlayIcon(hwnd, IntPtr.Zero, null);
                    DestroyIcon(state.Icon);
                    state.Icon = IntPtr.Zero;
                }
                state.Hash = 0;
                return;
            }
            if (icon == null) return;
            var hash = Hash(icon);
            if (hash == state.Hash) return;
            var hicon = ToIcon(icon);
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
        foreach (var (hwnd, state) in _windows)
        {
            state.Generation++;                                              // cancels pending passes
            if (state.Icon == IntPtr.Zero) continue;
            if (IsWindow(hwnd)) _taskbar?.SetOverlayIcon(hwnd, IntPtr.Zero, null);
            DestroyIcon(state.Icon);
        }
        _windows.Clear();
    }

    public void Dispose()
    {
        _ui.ShellMessage -= OnShellMessage;
        if (_enabled) _ui.RemoveShellHook();
        Clear();
    }

    // ---- capture (thread pool) ----

    private static (Bitmap? Icon, bool NoTabs, bool Blank, bool Loading) Capture(IntPtr hwnd)
    {
        if (!IsWindow(hwnd) || IsIconic(hwnd) || !GetWindowRect(hwnd, out var wr)) return (null, false, false, false);
        var (tab, close, address, strip) = SelectedTab(hwnd);
        // No tab strip at all = app window / installed site. A strip without a usable selected tab (seen: the active
        // tab inside a collapsed tab group) is NOT that - try again a little later, keep the overlay meanwhile.
        if (tab == null) return (null, !strip, false, strip);
        if (address != null && IsBlank(address)) return (null, false, true, false);
        var first = CaptureTab(hwnd, wr, tab.Value, close);
        if (first == null) return (null, false, false, false);
        Thread.Sleep(150);                                                   // a loading spinner moves, a favicon does not
        using var second = CaptureTab(hwnd, wr, tab.Value, close);
        if (second == null || Hash(second) != Hash(first)) { first.Dispose(); return (null, false, false, true); }
        return (first, false, false, false);
    }

    private static bool IsBlank(string address)
    {
        var a = address.Trim();
        return a.Length == 0 || a.StartsWith("about:blank", StringComparison.OrdinalIgnoreCase)
               || a.StartsWith("edge://newtab", StringComparison.OrdinalIgnoreCase)
               || a.StartsWith("chrome://newtab", StringComparison.OrdinalIgnoreCase);
    }

    private static Bitmap? CaptureTab(IntPtr hwnd, RECT wr, System.Windows.Rect t, System.Windows.Rect? close)
    {
        if (t.IsEmpty || double.IsInfinity(t.Width)) return null;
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
            var bg = Background(Pixels(around));
            using var cut = Cut(around, margin, margin, size, bg);
            return Plate(cut, bg);
        }
        var x = (int)t.X - wr.Left;
        var y = (int)t.Y - wr.Top;
        var w = Math.Min((int)Math.Round(64 * scale), (int)t.Width);
        var h = (int)t.Height;
        if (x < 0 || y < 0 || w <= 0 || h <= 0 || x + w > shot.Width || y + h > shot.Height) return null;
        using var region = shot.Clone(new Rectangle(x, y, w, h), PixelFormat.Format32bppArgb);
        return ExtractIcon(region, (int)Math.Round(16 * scale), (int)Math.Round(6 * scale));
    }

    // The selected tab of the browser window, its close button, the address bar's text (UIA, web content skipped;
    // address null when no address bar was found) and whether the window has a tab strip at all.
    private static (System.Windows.Rect? Tab, System.Windows.Rect? Close, string? Address, bool Strip) SelectedTab(IntPtr hwnd)
    {
        System.Windows.Rect? tab = null, close = null;
        string? address = null;
        var strip = false;
        var walker = TreeWalker.ControlViewWalker;
        var queue = new Queue<(AutomationElement El, int Depth)>();
        queue.Enqueue((AutomationElement.FromHandle(hwnd), 0));
        var visited = 0;
        while (queue.Count > 0 && visited++ < 1500 && (tab == null || address == null))
        {
            var (el, depth) = queue.Dequeue();
            var type = el.Current.ControlType;
            if (type == ControlType.Document) continue;
            if (type == ControlType.Tab && !el.Current.BoundingRectangle.IsEmpty) strip = true;   // a visible tab bar (the vertical one is empty when off)
            if (type == ControlType.TabItem)
            {
                strip = true;
                if (tab == null && el.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var p) && ((SelectionItemPattern)p).Current.IsSelected)
                {
                    var raw = TreeWalker.RawViewWalker;
                    for (var child = raw.GetFirstChild(el); child != null; child = raw.GetNextSibling(child))
                        if (child.Current.ClassName.Contains("CloseButton", StringComparison.Ordinal)) { close = child.Current.BoundingRectangle; break; }
                    tab = el.Current.BoundingRectangle;
                }
                continue;
            }
            if (address == null && type == ControlType.Edit && el.TryGetCurrentPattern(ValuePattern.Pattern, out var v))
                address = ((ValuePattern)v).Current.Value ?? "";
            if (depth >= 14) continue;
            for (var child = walker.GetFirstChild(el); child != null; child = walker.GetNextSibling(child))
                queue.Enqueue((child, depth + 1));
        }
        return (tab, close, address, strip);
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

        using var cut = Cut(region, left, upper, size, bg);
        return Plate(cut, bg);
    }

    // Rounded tile in the tab's background colour (no outline - an outline made the icon look cramped; the
    // icon is made by ToIcon); the favicon is drawn inside with a small inset.
    private static Bitmap Plate(Bitmap icon, int bg)
    {
        var size = icon.Width;
        var tile = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(tile);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        int r = (bg >> 16) & 255, gr = (bg >> 8) & 255, b = bg & 255;
        var radius = size / 4f;
        var box = new RectangleF(0.5f, 0.5f, size - 1f, size - 1f);
        using var path = new GraphicsPath();
        path.AddArc(box.X, box.Y, 2 * radius, 2 * radius, 180, 90);
        path.AddArc(box.Right - 2 * radius, box.Y, 2 * radius, 2 * radius, 270, 90);
        path.AddArc(box.Right - 2 * radius, box.Bottom - 2 * radius, 2 * radius, 2 * radius, 0, 90);
        path.AddArc(box.X, box.Bottom - 2 * radius, 2 * radius, 2 * radius, 90, 90);
        path.CloseFigure();
        using (var fill = new SolidBrush(Color.FromArgb(255, r, gr, b))) g.FillPath(fill, path);
        var inset = Math.Max(2, size / 8);
        g.DrawImage(icon, new Rectangle(inset, inset, size - 2 * inset, size - 2 * inset));
        return tile;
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

    internal static ITaskbarList3? CreateTaskbar()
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
    // 32-bit icon from the exact pixels (straight alpha, as GDI+ holds them) in a top-down DIB section plus an empty
    // mask. Bitmap.GetHicon - and GetHbitmap + CreateIconIndirect - blend semi-transparent pixels against black, which
    // put a grey fringe around the tile's rounded corners (looked like an outline drawn by the taskbar; it was not).
    internal static IntPtr ToIcon(Bitmap src)
    {
        int w = src.Width, h = src.Height;
        var header = new BITMAPINFOHEADER { biSize = Marshal.SizeOf<BITMAPINFOHEADER>(), biWidth = w, biHeight = -h, biPlanes = 1, biBitCount = 32 };
        var dib = CreateDIBSection(IntPtr.Zero, ref header, 0, out var bits, IntPtr.Zero, 0);
        if (dib == IntPtr.Zero) return src.GetHicon();
        var px = Pixels(src);
        Marshal.Copy(px, 0, bits, px.Length);
        var mask = CreateBitmap(w, h, 1, 1, IntPtr.Zero);
        var info = new ICONINFO { fIcon = true, hbmMask = mask, hbmColor = dib };
        var icon = CreateIconIndirect(ref info);
        DeleteObject(dib);
        DeleteObject(mask);
        return icon != IntPtr.Zero ? icon : src.GetHicon();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public int biSize, biWidth, biHeight;
        public short biPlanes, biBitCount;
        public int biCompression, biSizeImage, biXPelsPerMeter, biYPelsPerMeter, biClrUsed, biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ICONINFO
    {
        [MarshalAs(UnmanagedType.Bool)] public bool fIcon;
        public int xHotspot, yHotspot;
        public IntPtr hbmMask, hbmColor;
    }

    [DllImport("user32.dll")] internal static extern bool DestroyIcon(IntPtr icon);
    [DllImport("user32.dll")] private static extern IntPtr CreateIconIndirect(ref ICONINFO info);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFOHEADER header, uint usage, out IntPtr bits, IntPtr section, uint offset);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateBitmap(int width, int height, uint planes, uint bitCount, IntPtr bits);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);

    [ComImport, Guid("ea1afb91-9e28-4b86-90e9-9e9f8a5eefaf"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface ITaskbarList3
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
