namespace AlwaysOnTop;

// Invisible window: owns the UI thread (BeginInvoke), receives IPC commands, owns the tray menu. Never shown.
internal sealed class HostForm : Form
{
    public event Action<IpcCommand, IntPtr>? CommandReceived;
    public event Action<int, IntPtr>? ShellMessage;                 // RegisterShellHookWindow notifications (raw code, hwnd)
    private static readonly uint ShellHookMessage = RegisterWindowMessage("SHELLHOOK");
    private int _shellHookUsers;

    // Shell hook notifications are shared by several features: registered while at least one of them needs it.
    public void AddShellHook()
    {
        if (_shellHookUsers++ == 0) RegisterShellHookWindow(Handle);
    }

    public void RemoveShellHook()
    {
        if (_shellHookUsers > 0 && --_shellHookUsers == 0) DeregisterShellHookWindow(Handle);
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool RegisterShellHookWindow(IntPtr hwnd);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool DeregisterShellHookWindow(IntPtr hwnd);

    public HostForm()
    {
        Text = Ipc.HostTitle;                             // second instances find this window by title
        ShowInTaskbar = false;
        FormBorderStyle = FormBorderStyle.FixedToolWindow;
        StartPosition = FormStartPosition.Manual;
        Bounds = new Rectangle(-32000, -32000, 1, 1);
        Opacity = 0;
        _ = Handle;                                       // create the HWND now (needed for BeginInvoke before any Show)
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string name);

    protected override void SetVisibleCore(bool value) => base.SetVisibleCore(false);

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= 0x80;                           // WS_EX_TOOLWINDOW: never in Alt+Tab
            return cp;
        }
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == Ipc.Message)
        {
            CommandReceived?.Invoke((IpcCommand)(int)m.WParam, m.LParam);
            return;
        }
        if (m.Msg == ShellHookMessage)
        {
            ShellMessage?.Invoke((int)m.WParam.ToInt64(), m.LParam);
            return;
        }
        base.WndProc(ref m);
    }
}
