using static AlwaysOnTop.Native;

namespace AlwaysOnTop;

// EXPERIMENT - Settings.WindowNumbers (default on): when an app has two or more windows on the taskbar, each of them
// gets a number badge (1, 2, 3 ...) as its taskbar overlay, so the identical icons are easy to tell apart. Meant for
// separate taskbar buttons (TaskbarSplitter or the taskbar's own "never combine").
//   * Same app = TaskbarSplitter's group key (the window's own AppUserModelID, else the process image path); while the
//     splitter is on, its remembered key is used (a separated window carries our id instead).
//   * Left out - they show an overlay of their own: Edge browser windows while FaviconOverlay is on (tab icon) and every
//     Teams / Outlook window (presence, PopoutBadges). An overlay set by any other app cannot be read and would be replaced.
//   * Numbers: the lowest free number of the app when a window first appears; a window keeps its number while it
//     lives. At start the window with the app's own identity (the pinned icon, leftmost) gets 1, then taskbar order
//     (z-order, the order the splitter separated them in). The badges show only while the app has 2+ windows.
//   * Triggers: HSHELL_WINDOWCREATED (evaluated 0.5 s later - an Edge window may not carry its title yet) and
//     HSHELL_WINDOWDESTROYED from the shell hook - no polling. Ordinary apps never touch their overlay, so a badge is
//     set once.
// Off / Exit removes the badges.
internal sealed class WindowNumbers : IDisposable
{
    private const int HSHELL_WINDOWCREATED = 1, HSHELL_WINDOWDESTROYED = 2;

    private readonly HostForm _ui;
    private readonly TaskbarSplitter _splitter;
    private readonly Func<IntPtr, bool> _hasOverlay;
    private readonly Dictionary<IntPtr, (string Key, int Number)> _windows = new();
    private readonly Dictionary<IntPtr, int> _badged = new();          // window -> number shown
    private readonly Dictionary<int, IntPtr> _icons = new();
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
        else if (code == HSHELL_WINDOWDESTROYED && _windows.Remove(hwnd, out var entry))
        {
            _badged.Remove(hwnd);
            Update(entry.Key);
        }
    }

    private string? Add(IntPtr hwnd)
    {
        if (_windows.ContainsKey(hwnd) || !TaskbarSplitter.IsTaskbarWindow(hwnd)) return null;
        if (PopoutBadges.IsTarget(hwnd) || _hasOverlay(hwnd)) return null;
        var key = _splitter.KeyOf(hwnd) ?? TaskbarSplitter.GroupKey(hwnd);
        if (key == null) return null;
        var used = _windows.Where(p => p.Value.Key == key && IsWindow(p.Key)).Select(p => p.Value.Number).ToHashSet();
        var number = 1;
        while (used.Contains(number)) number++;
        _windows[hwnd] = (key, number);
        return key;
    }

    // Badges on while the app has 2+ windows, off otherwise.
    private void Update(string key)
    {
        foreach (var dead in _windows.Keys.Where(h => !IsWindow(h)).ToList()) { _windows.Remove(dead); _badged.Remove(dead); }
        var members = _windows.Where(p => p.Value.Key == key).ToList();
        _taskbar ??= FaviconOverlay.CreateTaskbar();
        if (_taskbar == null) return;
        foreach (var (hwnd, (_, number)) in members)
        {
            if (members.Count >= 2)
            {
                if (_badged.TryGetValue(hwnd, out var shown) && shown == number) continue;
                if (_taskbar.SetOverlayIcon(hwnd, Icon(number), $"Window {number}") == 0) _badged[hwnd] = number;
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
        foreach (var icon in _icons.Values) FaviconOverlay.DestroyIcon(icon);
        _icons.Clear();
    }

    public void Dispose()
    {
        _ui.ShellMessage -= OnShellMessage;
        if (_enabled) _ui.RemoveShellHook();
        Clear();
    }

    // White bold digits on a tile in the Windows accent colour.
    private IntPtr Icon(int number)
    {
        if (_icons.TryGetValue(number, out var icon)) return icon;
        var text = number <= 99 ? number.ToString() : "+";
        using var bmp = PopoutBadges.Draw(text, Theme.TrayIconSize(), Theme.Accent(), "Segoe UI", text.Length > 1 ? 0.55f : 0.72f, FontStyle.Bold);
        icon = FaviconOverlay.ToIcon(bmp);
        _icons[number] = icon;
        return icon;
    }
}
