using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Automation;
using static AlwaysOnTop.Native;

namespace AlwaysOnTop;

// Settings.TeamsBadges (default on): the taskbar buttons of new Teams' extra windows show what they are -
// a calendar badge on meeting windows (incl. the compact meeting view), a chat bubble on popped-out chats. The main
// window keeps its button untouched (Teams' own presence overlay stays there). Teams sets its presence overlay on every
// window it owns; our badge replaces it on the extra windows (ITaskbarList3.SetOverlayIcon, cross-process, nothing injected).
//   * Teams windows: class TeamsWebView, process ms-teams.exe, with a taskbar button (visible, unowned, no tool window).
//   * Kind from UI Automation (off the UI thread), language independent: meeting = a "hangup-button" (Leave) or the
//     pre-join "Join now" button; main = the app bar buttons, whose automation ids are the fixed ids of the built-in
//     Activity / Chat / Calendar apps; chat = a "chat-header-<thread>" group. Nothing found yet (still loading) ->
//     retried 1, 2, 3, 3 ... s, for at most ~20 s, and again on the next title change or activation.
//   * Triggers, no polling: HSHELL_WINDOWCREATED / HSHELL_REDRAW (title change) / activation from the shell hook, plus
//     foreground changes. Teams cannot be observed re-setting its overlay; it does so on all its windows shortly after
//     one of them gains or loses the focus, so then (and on a title change) all badges are re-applied at 0.15, 0.6,
//     1.5 and 3 s.
// Off / Exit removes the badges (the presence overlay comes back the next time Teams sets it).
internal sealed class TeamsBadges : IDisposable
{
    private const int HSHELL_WINDOWCREATED = 1, HSHELL_WINDOWDESTROYED = 2, HSHELL_WINDOWACTIVATED = 4, HSHELL_REDRAW = 6,
        HSHELL_RUDEAPPACTIVATED = 0x8004;
    private const int MaxAttempts = 8;

    // Built-in Teams app ids (the app bar buttons' automation ids): Activity, Chat, Calendar.
    private static readonly string[] AppBarIds =
        { "14d6962d-6eeb-4f48-8890-de55454bb136", "3b64df9d-7e97-4d9c-ac5c-2e0a5d8e6f40", "ef56c0de-36fc-4ef8-b417-3d82ba9d073c" };
    private static readonly string[] MeetingIds = { "hangup-button", "prejoin-join-button" };

    private enum Kind { Unknown, Main, Meeting, Chat }

    private sealed class State
    {
        public Kind Kind;
        public int Generation;
        public bool Busy;
        public bool Badged;
    }

    private readonly HostForm _ui;
    private readonly Dictionary<IntPtr, State> _windows = new();
    private readonly Dictionary<Kind, IntPtr> _icons = new();
    private static readonly int[] BurstDelays = { 150, 600, 1500, 3000 };
    private FaviconOverlay.ITaskbarList3? _taskbar;
    private IntPtr _lastForeground;
    private int _burst;
    private bool _enabled;

    public TeamsBadges(HostForm ui, bool enabled)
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
                EnumWindows((h, _) => { if (IsTeamsWindow(h)) Track(h); return true; }, IntPtr.Zero);
            }
            else
            {
                _ui.RemoveShellHook();
                Clear();
            }
        }
    }

    public void OnForeground(IntPtr hwnd) => Activated(hwnd);

    private void OnShellMessage(int code, IntPtr hwnd)
    {
        if (!_enabled) return;
        switch (code)
        {
            case HSHELL_WINDOWDESTROYED: _windows.Remove(hwnd); break;
            case HSHELL_WINDOWCREATED or HSHELL_REDRAW: Touch(hwnd, reclassify: true); break;
            case HSHELL_WINDOWACTIVATED or HSHELL_RUDEAPPACTIVATED: Activated(hwnd); break;
        }
    }

    // Teams re-sets its presence overlay on ALL its windows a moment after one of them gains or loses the focus (seen:
    // badges replaced right after activating a Teams window, our immediate re-apply lost the race). So a focus change
    // involving a Teams window re-applies every badge a few times over the next seconds.
    private void Activated(IntPtr hwnd)
    {
        if (!_enabled) return;
        var involved = _windows.ContainsKey(hwnd) || _windows.ContainsKey(_lastForeground);
        _lastForeground = hwnd;
        Touch(hwnd, reclassify: false);
        if (involved || _windows.ContainsKey(hwnd)) Burst();
    }

    private void Burst()
    {
        var generation = ++_burst;
        foreach (var delay in BurstDelays)
        {
            var timer = new System.Windows.Forms.Timer { Interval = delay };
            timer.Tick += (_, _) =>
            {
                timer.Dispose();
                if (_enabled && _burst == generation) ApplyAll();
            };
            timer.Start();
        }
    }

    private void ApplyAll()
    {
        foreach (var (hwnd, state) in _windows.ToArray())
            if (state.Kind is Kind.Meeting or Kind.Chat && IsWindow(hwnd)) Apply(hwnd, state);
    }

    // Unknown Teams windows get classified, known extra windows get their badge again. A title change may mean a new
    // kind (pre-join lobby -> meeting, chat -> call), so non-main windows are classified again then.
    private void Touch(IntPtr hwnd, bool reclassify)
    {
        if (!_enabled || hwnd == IntPtr.Zero) return;
        if (!_windows.TryGetValue(hwnd, out var state))
        {
            if (IsTeamsWindow(hwnd)) Track(hwnd);
            return;
        }
        if (state.Kind is Kind.Meeting or Kind.Chat) Apply(hwnd, state);
        if (state.Kind == Kind.Unknown || reclassify && state.Kind != Kind.Main) Later(hwnd, state, ++state.Generation, 400, 0);
        if (reclassify) Burst();
    }

    private void Track(IntPtr hwnd)
    {
        var state = new State();
        _windows[hwnd] = state;
        Later(hwnd, state, ++state.Generation, 300, 0);
    }

    private void Later(IntPtr hwnd, State state, int generation, int delay, int attempt)
    {
        var timer = new System.Windows.Forms.Timer { Interval = delay };
        timer.Tick += (_, _) =>
        {
            timer.Dispose();
            if (state.Generation == generation) Classify(hwnd, state, generation, attempt);
        };
        timer.Start();
    }

    private void Classify(IntPtr hwnd, State state, int generation, int attempt)
    {
        if (!_enabled || !_windows.ContainsKey(hwnd)) return;
        if (!IsWindow(hwnd)) { _windows.Remove(hwnd); return; }
        if (state.Busy) { Later(hwnd, state, generation, 300, attempt); return; }
        state.Busy = true;
        Task.Run(() => Detect(hwnd)).ContinueWith(t => _ui.BeginInvoke(() =>
        {
            state.Busy = false;
            if (!_enabled || !_windows.ContainsKey(hwnd)) return;
            var kind = t.Status == TaskStatus.RanToCompletion ? t.Result : Kind.Unknown;
            if (kind == Kind.Unknown)
            {
                if (attempt < MaxAttempts && state.Generation == generation)
                    Later(hwnd, state, generation, Math.Min(3000, 1000 * (attempt + 1)), attempt + 1);
                return;
            }
            if (kind != state.Kind) Log.Write($"teams badges: '{Short(WindowTitle(hwnd))}' is {kind}");
            state.Kind = kind;
            Apply(hwnd, state);
        }));
    }

    private void Apply(IntPtr hwnd, State state)
    {
        _taskbar ??= FaviconOverlay.CreateTaskbar();
        if (_taskbar == null) return;
        if (state.Kind == Kind.Main)
        {
            if (state.Badged) _taskbar.SetOverlayIcon(hwnd, IntPtr.Zero, null);   // was misread earlier
            state.Badged = false;
            return;
        }
        if (state.Kind is not (Kind.Meeting or Kind.Chat)) return;
        var hr = _taskbar.SetOverlayIcon(hwnd, Icon(state.Kind), state.Kind == Kind.Meeting ? "Meeting" : "Chat");
        if (hr != 0) Log.Write($"teams badges: SetOverlayIcon failed 0x{hr:X8}");
        state.Badged = hr == 0;
    }

    private void Clear()
    {
        foreach (var (hwnd, state) in _windows)
        {
            state.Generation++;                                              // cancels pending passes
            if (state.Badged && IsWindow(hwnd)) _taskbar?.SetOverlayIcon(hwnd, IntPtr.Zero, null);
        }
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

    private static string Short(string title) => title.Split('|')[0].Trim();

    // ---- windows ----

    internal static bool IsTeamsWindow(IntPtr hwnd)
    {
        if (!IsWindowVisible(hwnd) || GetWindow(hwnd, GW_OWNER) != IntPtr.Zero) return false;
        if ((GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64() & WS_EX_TOOLWINDOW) != 0) return false;
        var cls = new StringBuilder(32);
        GetClassName(hwnd, cls, cls.Capacity);
        if (cls.ToString() != "TeamsWebView") return false;
        GetWindowThreadProcessId(hwnd, out var pid);
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById((int)pid);
            return string.Equals(process.ProcessName, "ms-teams", StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    // Thread pool. UIA FindFirst by automation id runs in the provider (~60 ms on a Teams window).
    private static Kind Detect(IntPtr hwnd)
    {
        var root = AutomationElement.FromHandle(hwnd);
        if (root.FindFirst(TreeScope.Descendants, AnyId(MeetingIds)) != null) return Kind.Meeting;
        if (root.FindFirst(TreeScope.Descendants, AnyId(AppBarIds)) != null) return Kind.Main;
        var groups = root.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Group));
        foreach (AutomationElement group in groups)
            if (group.Current.AutomationId.StartsWith("chat-header-", StringComparison.Ordinal)) return Kind.Chat;
        return Kind.Unknown;
    }

    private static Condition AnyId(string[] ids) =>
        new OrCondition(ids.Select(id => (Condition)new PropertyCondition(AutomationElement.AutomationIdProperty, id)).ToArray());

    // ---- badges ----

    private IntPtr Icon(Kind kind)
    {
        if (_icons.TryGetValue(kind, out var icon)) return icon;
        using var bmp = Draw(kind == Kind.Meeting ? "" : "", Theme.TrayIconSize(), Color.FromArgb(0x5B, 0x5F, 0xC7));
        icon = FaviconOverlay.ToIcon(bmp);
        _icons[kind] = icon;
        return icon;
    }

    private static readonly string FontName = IsInstalled("Segoe Fluent Icons") ? "Segoe Fluent Icons" : "Segoe MDL2 Assets";

    private static bool IsInstalled(string family)
    {
        using var fonts = new InstalledFontCollection();
        return fonts.Families.Any(f => f.Name == family);
    }

    // White glyph (icon font by default) on a rounded tile (same shape as the favicon badges); also used by WindowNumbers.
    internal static Bitmap Draw(string glyph, int size, Color tile, string? fontName = null, float em = 0.68f, FontStyle style = FontStyle.Regular)
    {
        var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        var radius = size / 4f;
        var box = new RectangleF(0.5f, 0.5f, size - 1f, size - 1f);
        using (var path = new GraphicsPath())
        {
            path.AddArc(box.X, box.Y, 2 * radius, 2 * radius, 180, 90);
            path.AddArc(box.Right - 2 * radius, box.Y, 2 * radius, 2 * radius, 270, 90);
            path.AddArc(box.Right - 2 * radius, box.Bottom - 2 * radius, 2 * radius, 2 * radius, 0, 90);
            path.AddArc(box.X, box.Bottom - 2 * radius, 2 * radius, 2 * radius, 90, 90);
            path.CloseFigure();
            using var fill = new SolidBrush(Color.FromArgb(255, tile));
            g.FillPath(fill, path);
        }
        using var font = new Font(fontName ?? FontName, size * em, style, GraphicsUnit.Pixel);
        using var format = new StringFormat(StringFormat.GenericTypographic)
        {
            Alignment = StringAlignment.Center,
            LineAlignment = StringAlignment.Center,
            FormatFlags = StringFormatFlags.NoClip,
        };
        g.DrawString(glyph, font, Brushes.White, new RectangleF(0, 0, size, size), format);
        return bmp;
    }

    private const uint GW_OWNER = 4;
    private const int GWL_EXSTYLE = -20;
    private const long WS_EX_TOOLWINDOW = 0x80;
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr hwnd, StringBuilder name, int max);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr hwnd, uint cmd);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern IntPtr GetWindowLongPtr(IntPtr hwnd, int index);
}
