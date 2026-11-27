using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace TeamsFast.Platform;

/// <summary>
/// System tray icon via Shell_NotifyIcon on a hidden message-only HwndSource (no WinForms dependency).
/// Re-adds itself when Explorer restarts (TaskbarCreated).
/// </summary>
public sealed partial class TrayIcon : IDisposable
{
    private const int WmApp = 0x8000;
    private const int CallbackMessage = WmApp + 1;
    private const int WmLButtonUp = 0x0202;
    private const int WmRButtonUp = 0x0205;
    private const int WmContextMenu = 0x007B;
    private const int NimAdd = 0x0;
    private const int NimModify = 0x1;
    private const int NimDelete = 0x2;
    private const int NimSetVersion = 0x4;
    private const int NifMessage = 0x1;
    private const int NifIcon = 0x2;
    private const int NifTip = 0x4;
    private const int NotifyIconVersion4 = 4;
    private const int ImageIcon = 1;
    private const int LrLoadFromFile = 0x10;
    private const int LrDefaultSize = 0x40;

    private readonly HwndSource _source;
    private readonly uint _taskbarCreated;
    private IntPtr _icon;
    private string _tooltip;
    private bool _added;

    public TrayIcon(string icoPath, string tooltip)
    {
        _tooltip = tooltip;
        var p = new HwndSourceParameters("TeamsFastTray") { Width = 0, Height = 0, WindowStyle = 0, ParentWindow = new IntPtr(-3) /* HWND_MESSAGE */ };
        _source = new HwndSource(p);
        _source.AddHook(WndProc);
        _taskbarCreated = RegisterWindowMessageW("TaskbarCreated");
        _icon = File.Exists(icoPath) ? LoadImageW(IntPtr.Zero, icoPath, ImageIcon, 0, 0, LrLoadFromFile | LrDefaultSize) : IntPtr.Zero;
        Add();
    }

    public event EventHandler? LeftClick;

    /// <summary>Raised on right-click/context-menu; the handler should show a WPF ContextMenu at the cursor.</summary>
    public event EventHandler? RightClick;

    public IntPtr Handle => _source.Handle;

    public void SetTooltip(string tooltip)
    {
        _tooltip = tooltip;
        var data = CreateData(NifTip);
        _ = Shell_NotifyIconW(NimModify, ref data);
    }

    /// <summary>Required before showing a popup menu so it closes when the user clicks elsewhere.</summary>
    public void ActivateForMenu() => _ = SetForegroundWindow(_source.Handle);

    public void Dispose()
    {
        if (_added)
        {
            var data = CreateData(0);
            _ = Shell_NotifyIconW(NimDelete, ref data);
            _added = false;
        }

        if (_icon != IntPtr.Zero)
        {
            _ = DestroyIcon(_icon);
            _icon = IntPtr.Zero;
        }

        _source.RemoveHook(WndProc);
        _source.Dispose();
    }

    private void Add()
    {
        var data = CreateData(NifMessage | NifIcon | NifTip);
        _added = Shell_NotifyIconW(NimAdd, ref data);
        data.uTimeoutOrVersion = NotifyIconVersion4;
        _ = Shell_NotifyIconW(NimSetVersion, ref data);
    }

    private NotifyIconData CreateData(int flags) => new()
    {
        cbSize = Marshal.SizeOf<NotifyIconData>(),
        hWnd = _source.Handle,
        uID = 1,
        uFlags = flags,
        uCallbackMessage = CallbackMessage,
        hIcon = _icon,
        szTip = _tooltip.Length > 127 ? _tooltip[..127] : _tooltip,
        szInfo = string.Empty,
        szInfoTitle = string.Empty,
    };

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == CallbackMessage)
        {
            var evt = (int)(lParam.ToInt64() & 0xFFFF);
            switch (evt)
            {
                case WmLButtonUp:
                    LeftClick?.Invoke(this, EventArgs.Empty);
                    handled = true;
                    break;
                case WmRButtonUp or WmContextMenu:
                    RightClick?.Invoke(this, EventArgs.Empty);
                    handled = true;
                    break;
            }
        }
        else if (_taskbarCreated != 0 && msg == (int)_taskbarCreated)
        {
            Add();
        }

        return IntPtr.Zero;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public int cbSize;
        public IntPtr hWnd;
        public int uID;
        public int uFlags;
        public int uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
        public int dwState;
        public int dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;
        public int uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;
        public int dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

#pragma warning disable SYSLIB1054 // ByValTStr struct marshalling is not supported by LibraryImport.
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Shell_NotifyIconW(int message, ref NotifyIconData data);
#pragma warning restore SYSLIB1054

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint RegisterWindowMessageW(string message);

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial IntPtr LoadImageW(IntPtr hinst, string name, int type, int cx, int cy, int load);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyIcon(IntPtr hIcon);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(IntPtr hWnd);
}
