using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;
using static AlwaysOnTop.Native;

namespace AlwaysOnTop;

// EXPERIMENT - Settings.WindowNumbers (default on): when an app has two or more windows on the taskbar, each of them
// gets a number badge (1, 2, 3 ...) as its taskbar overlay, so the identical icons are easy to tell apart. Meant for
// separate taskbar buttons (TaskbarSplitter or the taskbar's own "never combine").
//   * Same app = TaskbarSplitter's group key (the window's own AppUserModelID, else the process image path); while the
//     splitter is on, its remembered key is used (a separated window carries our id instead).
//   * Left out - they show an overlay of their own: Edge browser windows while FaviconOverlay is on (tab icon) and every
//     Teams / Outlook window (presence, PopoutBadges). An overlay set by any other app cannot be read and would be replaced.
//   * Numbers: the lowest free number of the app when a window first appears; when a window closes, the app's
//     higher numbers move down (1 2 3, close 2 -> 1 2; a gap read as a fault). At start the window with the app's own identity (the pinned icon, leftmost) gets 1, then taskbar order
//     (z-order, the order the splitter separated them in). The badges show only while the app has 2+ windows.
//   * Tile colour = the dominant colour of the app's icon (window icon via WM_GETICON / class icon, else the exe's
//     icon): the most common saturated hue (24 hue bins, weighted by saturation x value, with its neighbours),
//     averaged; an icon without real colour gives a neutral grey, no icon at all the Windows accent. A light tile gets
//     a dark digit. Computed once per app.
//   * Triggers: HSHELL_WINDOWCREATED (evaluated 0.5 s later - an Edge window may not carry its title yet) and
//     HSHELL_WINDOWDESTROYED from the shell hook - no polling. Activation and title changes (HSHELL_WINDOWACTIVATED /
//     REDRAW) re-set a numbered window's badge (seen: one of four Word windows without its badge) and pick up a window
//     missed so far (e.g. not yet visible when it was created).
// Off / Exit removes the badges.
internal sealed class WindowNumbers : IDisposable
{
    private const int HSHELL_WINDOWCREATED = 1, HSHELL_WINDOWDESTROYED = 2, HSHELL_WINDOWACTIVATED = 4, HSHELL_REDRAW = 6,
        HSHELL_RUDEAPPACTIVATED = 0x8004;

    private readonly HostForm _ui;
    private readonly TaskbarSplitter _splitter;
    private readonly Func<IntPtr, bool> _hasOverlay;
    private readonly Dictionary<IntPtr, (string Key, int Number)> _windows = new();
    private readonly Dictionary<IntPtr, int> _badged = new();          // window -> number shown
    private readonly Dictionary<(int, int), IntPtr> _icons = new();     // (number, tile argb) -> icon
    private readonly Dictionary<string, Color> _colors = new();          // app -> tile colour
    private readonly HashSet<IntPtr> _ignored = new();                   // taskbar windows left out (own overlay ...)
    private FaviconOverlay.ITaskbarList3? _taskbar;
    private bool _enabled;
    private string _look = "";                                        // accent | icon size the icons were drawn with

    public WindowNumbers(HostForm ui, TaskbarSplitter splitter, Func<IntPtr, bool> hasOverlay, bool enabled)
    {
        _ui = ui;
        _splitter = splitter;
        _hasOverlay = hasOverlay;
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
                ScanSoon();
            }
            else
            {
                _ui.RemoveShellHook();
                Clear();
            }
        }
    }

    // Start over (another overlay feature was switched, or the accent colour changed).
    public void Refresh()
    {
        if (!_enabled) return;
        Clear();
        ScanSoon();
    }

    // A second later: a window whose AppUserModelID just changed (TaskbarSplitter) gets a new taskbar button, which
    // would drop an overlay set right away.
    private void ScanSoon()
    {
        var timer = new System.Windows.Forms.Timer { Interval = 1000 };
        timer.Tick += (_, _) =>
        {
            timer.Dispose();
            if (_enabled && _windows.Count == 0) Scan();
        };
        timer.Start();
    }

    // Redraw only when what the badges are drawn with changed (preference notifications are frequent).
    public void ThemeChanged()
    {
        if (_enabled && _look != Look()) Refresh();
    }

    private static string Look() => $"{Theme.Accent().ToArgb()}|{Theme.TrayIconSize()}";

    private void Scan()
    {
        _look = Look();
        var found = new List<IntPtr>();
        EnumWindows((h, _) => { found.Add(h); return true; }, IntPtr.Zero);
        // The window with the app's own identity first (it sits on the app's pinned icon), the rest in z-order.
        foreach (var hwnd in found.Where(h => !_splitter.IsSeparated(h)).Concat(found.Where(_splitter.IsSeparated)))
            Add(hwnd);
        foreach (var key in _windows.Values.Select(v => v.Key).Distinct().ToList()) Update(key);
        Log.Write($"window numbers: {_badged.Count} windows numbered");
    }

    private void OnShellMessage(int code, IntPtr hwnd)
    {
        if (!_enabled) return;
        if (code == HSHELL_WINDOWCREATED)
        {
            var timer = new System.Windows.Forms.Timer { Interval = 500 };
            timer.Tick += (_, _) =>
            {
                timer.Dispose();
                if (_enabled && Add(hwnd) is { } key) Update(key);
            };
            timer.Start();
        }
        else if (code == HSHELL_WINDOWDESTROYED)
        {
            _ignored.Remove(hwnd);
            if (!_windows.Remove(hwnd, out var entry)) return;
            _badged.Remove(hwnd);
            Update(entry.Key);
        }
        else if (code is HSHELL_WINDOWACTIVATED or HSHELL_RUDEAPPACTIVATED or HSHELL_REDRAW && hwnd != IntPtr.Zero)
        {
            if (_windows.TryGetValue(hwnd, out var known))
            {
                // Set again now and a moment later: cheap, and heals a badge the app or the taskbar dropped (seen:
                // the active Word window without its badge).
                Reapply(hwnd, known.Key);
                foreach (var delay in new[] { 600, 2000 })
                {
                    var timer = new System.Windows.Forms.Timer { Interval = delay };
                    timer.Tick += (_, _) => { timer.Dispose(); if (_enabled && _windows.TryGetValue(hwnd, out var k)) Reapply(hwnd, k.Key); };
                    timer.Start();
                }
            }
            // Not seen yet. Only with a title: a brand-new Edge window is activated before it has one, and without
            // the title it does not look like a browser window (which has an overlay of its own).
            else if (!_ignored.Contains(hwnd) && WindowTitle(hwnd).Length > 0 && Add(hwnd) is { } key) Update(key);
        }
    }

    private void Reapply(IntPtr hwnd, string key)
    {
        _badged.Remove(hwnd);
        Update(key);
    }

    // For --status.
    public string Describe() => string.Join(", ", _windows.GroupBy(p => p.Value.Key).Where(g => g.Count() > 1).Select(g =>
        $"{Path.GetFileName(g.Key)}: " + string.Join(" ", g.OrderBy(p => p.Value.Number).Select(p =>
            $"{p.Value.Number}={p.Key}{(_badged.ContainsKey(p.Key) ? "" : "(no badge)")}"))));

    private string? Add(IntPtr hwnd)
    {
        if (_windows.ContainsKey(hwnd) || !TaskbarSplitter.IsTaskbarWindow(hwnd)) return null;
        if (PopoutBadges.IsTarget(hwnd) || _hasOverlay(hwnd) || TaskbarSplitter.Excluded(hwnd)) { _ignored.Add(hwnd); return null; }
        var key = _splitter.KeyOf(hwnd) ?? TaskbarSplitter.GroupKey(hwnd);
        if (key == null) { _ignored.Add(hwnd); return null; }
        var used = _windows.Where(p => p.Value.Key == key && IsWindow(p.Key)).Select(p => p.Value.Number).ToHashSet();
        var number = 1;
        while (used.Contains(number)) number++;
        _windows[hwnd] = (key, number);
        if (!_colors.ContainsKey(key))
        {
            var color = IconColor(hwnd);
            _colors[key] = color ?? Theme.Accent();
            Log.Write($"window numbers: {Path.GetFileName(key)} tile {(color is { } c ? $"#{c.R:X2}{c.G:X2}{c.B:X2}" : "accent (no icon)")}");
        }
        return key;
    }

    // Badges on while the app has 2+ windows, off otherwise.
    private void Update(string key)
    {
        foreach (var dead in _windows.Keys.Where(h => !IsWindow(h)).ToList()) { _windows.Remove(dead); _badged.Remove(dead); }
        // Numbers without gaps: a closed window's higher numbers move down, order kept.
        var members = _windows.Where(p => p.Value.Key == key).OrderBy(p => p.Value.Number).ToList();
        for (var i = 0; i < members.Count; i++)
            if (members[i].Value.Number != i + 1)
            {
                members[i] = new(members[i].Key, (key, i + 1));
                _windows[members[i].Key] = (key, i + 1);
            }
        _taskbar ??= FaviconOverlay.CreateTaskbar();
        if (_taskbar == null) return;
        var tile = _colors.GetValueOrDefault(key, Theme.Accent());
        foreach (var (hwnd, (_, number)) in members)
        {
            if (members.Count >= 2)
            {
                if (_badged.TryGetValue(hwnd, out var shown) && shown == number) continue;
                var hr = _taskbar.SetOverlayIcon(hwnd, Icon(number, tile), $"Window {number}");
                if (hr == 0) _badged[hwnd] = number;
                else Log.Write($"window numbers: SetOverlayIcon {hwnd} failed 0x{hr:X8}");
            }
            else if (_badged.Remove(hwnd))
            {
                _taskbar.SetOverlayIcon(hwnd, IntPtr.Zero, null);
            }
        }
    }

    private void Clear()
    {
        foreach (var hwnd in _badged.Keys)
            if (IsWindow(hwnd)) _taskbar?.SetOverlayIcon(hwnd, IntPtr.Zero, null);
        _badged.Clear();
        _windows.Clear();
        _ignored.Clear();
        foreach (var icon in _icons.Values) FaviconOverlay.DestroyIcon(icon);
        _icons.Clear();
        _colors.Clear();
    }

    public void Dispose()
    {
        _ui.ShellMessage -= OnShellMessage;
        if (_enabled) _ui.RemoveShellHook();
        Clear();
    }

    // Bold digits on a tile in the app's colour: white, or near-black on a light tile.
    private IntPtr Icon(int number, Color tile)
    {
        if (_icons.TryGetValue((number, tile.ToArgb()), out var icon)) return icon;
        var text = number <= 99 ? number.ToString() : "+";
        var light = 0.2126 * tile.R + 0.7152 * tile.G + 0.0722 * tile.B > 165;
        using var bmp = PopoutBadges.Draw(text, Theme.TrayIconSize(), tile, "Segoe UI", text.Length > 1 ? 0.55f : 0.72f, FontStyle.Bold,
            light ? Color.FromArgb(27, 27, 27) : Color.White);
        icon = FaviconOverlay.ToIcon(bmp);
        _icons[(number, tile.ToArgb())] = icon;
        return icon;
    }

    // ---- icon colour ----

    private static Color? IconColor(IntPtr hwnd)
    {
        try
        {
            using var bmp = AppIcon(hwnd);
            return bmp == null ? null : Dominant(bmp);
        }
        catch (Exception ex) { Log.Write("window numbers: icon colour failed: " + ex.Message); return null; }
    }

    // The window's own icon (WM_GETICON, class icon), else the exe's icon. Handles from the window are not ours.
    private static Bitmap? AppIcon(IntPtr hwnd)
    {
        foreach (var kind in new[] { ICON_BIG, ICON_SMALL2, ICON_SMALL })
            if (SendMessageTimeout(hwnd, WM_GETICON, (IntPtr)kind, IntPtr.Zero, SMTO_ABORTIFHUNG, 200, out var h) != IntPtr.Zero && h != IntPtr.Zero)
                return System.Drawing.Icon.FromHandle(h).ToBitmap();
        var cls = GetClassLongPtr(hwnd, GCLP_HICON);
        if (cls != IntPtr.Zero) return System.Drawing.Icon.FromHandle(cls).ToBitmap();
        var exe = ExePath(hwnd);
        if (exe == null) return null;
        using var icon = System.Drawing.Icon.ExtractAssociatedIcon(exe);
        return icon?.ToBitmap();
    }

    internal static Color Dominant(Bitmap src)
    {
        using var bmp = new Bitmap(src.Width, src.Height, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp)) g.DrawImage(src, 0, 0, src.Width, src.Height);
        var data = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        var px = new int[bmp.Width * bmp.Height];
        Marshal.Copy(data.Scan0, px, 0, px.Length);
        bmp.UnlockBits(data);

        const int Bins = 24;
        var weight = new double[Bins];
        var sum = new double[Bins, 3];
        int opaque = 0, colourful = 0;
        foreach (var p in px)
        {
            if (((p >> 24) & 255) < 128) continue;
            opaque++;
            var c = Color.FromArgb(p);
            float max = Math.Max(c.R, Math.Max(c.G, c.B)) / 255f, min = Math.Min(c.R, Math.Min(c.G, c.B)) / 255f;
            var sat = max == 0 ? 0 : (max - min) / max;                    // HSV saturation, value = max
            if (sat < 0.3f || max < 0.25f) continue;
            colourful++;
            var bin = (int)(c.GetHue() / 360f * Bins) % Bins;
            var w = sat * max;
            weight[bin] += w;
            sum[bin, 0] += c.R * w; sum[bin, 1] += c.G * w; sum[bin, 2] += c.B * w;
        }
        if (opaque == 0 || colourful < opaque / 12) return Color.FromArgb(0x5A, 0x5A, 0x5A);   // monochrome icon
        // The best bin together with its neighbours (a hue on a bin edge must not split).
        var best = Enumerable.Range(0, Bins).MaxBy(i => weight[i] + 0.5 * (weight[(i + 1) % Bins] + weight[(i + Bins - 1) % Bins]));
        double tw = 0, r = 0, gr = 0, b = 0;
        foreach (var i in new[] { (best + Bins - 1) % Bins, best, (best + 1) % Bins })
        {
            tw += weight[i]; r += sum[i, 0]; gr += sum[i, 1]; b += sum[i, 2];
        }
        return Color.FromArgb((int)(r / tw), (int)(gr / tw), (int)(b / tw));
    }

    private static string? ExePath(IntPtr hwnd)
    {
        GetWindowThreadProcessId(hwnd, out var pid);
        var process = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (process == IntPtr.Zero) return null;
        try
        {
            var sb = new StringBuilder(1024);
            var size = sb.Capacity;
            return QueryFullProcessImageName(process, 0, sb, ref size) ? sb.ToString() : null;
        }
        finally { CloseHandle(process); }
    }

    private const uint WM_GETICON = 0x7F, SMTO_ABORTIFHUNG = 2, PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    private const int ICON_SMALL = 0, ICON_BIG = 1, ICON_SMALL2 = 2, GCLP_HICON = -14;
    [DllImport("user32.dll")] private static extern IntPtr SendMessageTimeout(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam, uint flags, uint timeout, out IntPtr result);
    [DllImport("user32.dll", EntryPoint = "GetClassLongPtrW")] private static extern IntPtr GetClassLongPtr(IntPtr hwnd, int index);
    [DllImport("kernel32.dll")] private static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool QueryFullProcessImageName(IntPtr process, uint flags, StringBuilder name, ref int size);
}
