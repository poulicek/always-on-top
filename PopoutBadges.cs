using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Automation;
using static AlwaysOnTop.Native;

namespace AlwaysOnTop;

// Settings.TeamsBadges (default on; new Outlook added as an EXPERIMENT): the taskbar buttons of the extra windows of
// new Outlook and new Teams show what they are, the main windows stay untouched.
// Outlook (class "Outlook Host", process olk): envelope on a popped-out message, pencil on a compose window (new mail,
// pop-out reply). UIA: main = the fixed "exfc_main" container (pop-outs have "exfc_<guid>"); compose = an Edit whose
// automation id ends in "_SUBJECT" (MSG_<id>_SUBJECT, the subject box); message = a Text/Group "..._SUBJECT"
// (CONV_<id>_SUBJECT, the shown subject). Blue tile (Outlook brand colour).
// Teams: the taskbar buttons of new Teams' extra windows show what they are -
// a phone (call) badge on meeting windows (incl. the compact meeting view), a chat bubble on popped-out chats. The main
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
internal sealed class PopoutBadges : IDisposable
{
    private const int HSHELL_WINDOWCREATED = 1, HSHELL_WINDOWDESTROYED = 2, HSHELL_WINDOWACTIVATED = 4, HSHELL_REDRAW = 6,
        HSHELL_RUDEAPPACTIVATED = 0x8004;
    private const int MaxAttempts = 8;

    // Built-in Teams app ids (the app bar buttons' automation ids): Activity, Chat, Calendar.
    private static readonly string[] AppBarIds =
        { "14d6962d-6eeb-4f48-8890-de55454bb136", "3b64df9d-7e97-4d9c-ac5c-2e0a5d8e6f40", "ef56c0de-36fc-4ef8-b417-3d82ba9d073c" };
    private static readonly string[] MeetingIds = { "hangup-button", "prejoin-join-button" };

    private enum Kind { Unknown, Main, Meeting, Chat, Other, Mail, Compose }   // Other = extra Teams window of another kind (channel ...)

    private static bool Badged(Kind kind) => kind is Kind.Meeting or Kind.Chat or Kind.Other or Kind.Mail or Kind.Compose;

    private sealed class State
    {
        public Kind Kind;
        public string? App;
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

    public PopoutBadges(HostForm ui, bool enabled)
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
                EnumWindows((h, _) => { if (IsTarget(h)) Track(h); return true; }, IntPtr.Zero);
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
            case HSHELL_WINDOWDESTROYED: Removed(hwnd); break;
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
            if (Badged(state.Kind) && IsWindow(hwnd)) Apply(hwnd, state);
    }

    // Unknown Teams windows get classified, known extra windows get their badge again. A title change may mean a new
    // kind (pre-join lobby -> meeting, chat -> call), so non-main windows are classified again then.
    private void Touch(IntPtr hwnd, bool reclassify)
    {
        if (!_enabled || hwnd == IntPtr.Zero) return;
        if (!_windows.TryGetValue(hwnd, out var state))
        {
            if (IsTarget(hwnd)) Track(hwnd);
            return;
        }
        if (Badged(state.Kind)) Apply(hwnd, state);
        if (state.Kind == Kind.Unknown || reclassify && state.Kind != Kind.Main) Later(hwnd, state, ++state.Generation, 400, 0);
        if (reclassify) Burst();
    }

    private void Track(IntPtr hwnd)
    {
        var state = new State { App = AppOf(hwnd) };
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
        if (!IsWindow(hwnd)) { Removed(hwnd); return; }
        if (state.Busy) { Later(hwnd, state, generation, 300, attempt); return; }
        state.Busy = true;
        Task.Run(() => Detect(hwnd, settled: attempt >= 2)).ContinueWith(t => _ui.BeginInvoke(() =>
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
            if (kind != state.Kind) Log.Write($"pop-out badges: '{Short(WindowTitle(hwnd))}' is {kind}");
            state.Kind = kind;
            Apply(hwnd, state);
        }));
    }

    private void Apply(IntPtr hwnd, State state)
    {
        _taskbar ??= FaviconOverlay.CreateTaskbar();
        if (_taskbar == null) return;
        if (state.Kind == Kind.Main || !Shared(state))
        {
            if (state.Badged) _taskbar.SetOverlayIcon(hwnd, IntPtr.Zero, null);   // misread earlier, or now alone
            state.Badged = false;
            return;
        }
        if (!Badged(state.Kind)) return;
        var hr = _taskbar.SetOverlayIcon(hwnd, Icon(state.Kind), state.Kind.ToString());
        if (hr != 0) Log.Write($"pop-out badges: SetOverlayIcon failed 0x{hr:X8}");
        state.Badged = hr == 0;
    }

    // Badges only tell windows of the same app apart: a window that is the app's only one (e.g. a message window left
    // after closing Outlook's main window) shows none.
    private bool Shared(State state) => _windows.Count(w => w.Value.App == state.App && IsWindowVisible(w.Key)) >= 2;

    private void Removed(IntPtr hwnd)
    {
        if (!_windows.Remove(hwnd, out var gone)) return;
        foreach (var (h, s) in _windows.ToArray())
            if (s.App == gone.App && s.Badged && IsWindow(h)) Apply(h, s);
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

    // A window of new Teams or new Outlook with a taskbar button.
    internal static bool IsTarget(IntPtr hwnd) => AppOf(hwnd) != null;

    private static string? AppOf(IntPtr hwnd)
    {
        if (!IsWindowVisible(hwnd) || GetWindow(hwnd, GW_OWNER) != IntPtr.Zero) return null;
        if ((GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64() & WS_EX_TOOLWINDOW) != 0) return null;
        var cls = new StringBuilder(32);
        GetClassName(hwnd, cls, cls.Capacity);
        var (app, exe) = cls.ToString() switch { "TeamsWebView" => ("teams", "ms-teams"), "Outlook Host" => ("outlook", "olk"), _ => ((string?)null, "") };
        if (app == null) return null;
        GetWindowThreadProcessId(hwnd, out var pid);
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById((int)pid);
            return string.Equals(process.ProcessName, exe, StringComparison.OrdinalIgnoreCase) ? app : null;
        }
        catch { return null; }
    }

    // Thread pool. UIA FindFirst by automation id runs in the provider (~60 ms on a Teams window).
    // settled: the window has had a few seconds to load; a Teams window with real content that is neither meeting,
    // main nor chat (a popped-out channel, ...) is then Other and gets the chat badge. A minimized window has no
    // content and stays Unknown.
    private static Kind Detect(IntPtr hwnd, bool settled)
    {
        var root = AutomationElement.FromHandle(hwnd);
        if (AppOf(hwnd) == "outlook") return DetectOutlook(root);
        if (root.FindFirst(TreeScope.Descendants, AnyId(MeetingIds)) != null) return Kind.Meeting;
        if (root.FindFirst(TreeScope.Descendants, AnyId(AppBarIds)) != null) return Kind.Main;
        var groups = root.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Group));
        foreach (AutomationElement group in groups)
            if (group.Current.AutomationId.StartsWith("chat-header-", StringComparison.Ordinal)) return Kind.Chat;
        if (settled && root.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button)).Count >= 5)
            return Kind.Other;
        return Kind.Unknown;
    }

    private static Kind DetectOutlook(AutomationElement root)
    {
        if (root.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, "exfc_main")) != null) return Kind.Main;
        var subjects = root.FindAll(TreeScope.Descendants, new OrCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit),
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text),
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Group)));
        var mail = false;
        foreach (AutomationElement el in subjects)
        {
            if (!el.Current.AutomationId.EndsWith("_SUBJECT", StringComparison.Ordinal)) continue;
            if (el.Current.ControlType == ControlType.Edit) return Kind.Compose;
            mail = true;
        }
        return mail ? Kind.Mail : Kind.Unknown;
    }

    private static Condition AnyId(string[] ids) =>
        new OrCondition(ids.Select(id => (Condition)new PropertyCondition(AutomationElement.AutomationIdProperty, id)).ToArray());

    // ---- badges ----

    private static readonly Color TeamsPurple = Color.FromArgb(0x5B, 0x5F, 0xC7), OutlookBlue = Color.FromArgb(0x0F, 0x6C, 0xBD);

    private IntPtr Icon(Kind kind)
    {
        if (_icons.TryGetValue(kind, out var icon)) return icon;
        var (glyph, tile) = kind switch
        {
            Kind.Meeting => ("", TeamsPurple),
            Kind.Chat or Kind.Other => ("", TeamsPurple),
            Kind.Mail => ("", OutlookBlue),
            _ => ("", OutlookBlue),
        };
        using var bmp = Draw(glyph, Theme.TrayIconSize(), tile);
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
    internal static Bitmap Draw(string glyph, int size, Color tile, string? fontName = null, float em = 0.68f, FontStyle style = FontStyle.Regular, Color? ink = null)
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
        using var brush = new SolidBrush(ink ?? Color.White);
        g.DrawString(glyph, font, brush, new RectangleF(0, 0, size, size), format);
        return bmp;
    }

    private const uint GW_OWNER = 4;
    private const int GWL_EXSTYLE = -20;
    private const long WS_EX_TOOLWINDOW = 0x80;
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr hwnd, StringBuilder name, int max);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr hwnd, uint cmd);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern IntPtr GetWindowLongPtr(IntPtr hwnd, int index);
}
