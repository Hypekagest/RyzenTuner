using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;

namespace RyzenTuner.Services;

/// <summary>
/// Pure Win32 Shell_NotifyIconW System Tray service (zero WinForms dependency in WPF!).
/// Displays RyzenTuner's icon in the Windows notification area with a dark WPF ContextMenu
/// for instant profile switching, HUD toggle, restore, and clean exit.
/// </summary>
public sealed class SystemTrayService : IDisposable
{
    private const int WmTrayCallback = 0x8000 + 0x42;
    private const int WmLButtonDblClk = 0x0203;
    private const int WmLButtonUp = 0x0202;
    private const int WmRButtonUp = 0x0205;

    private const uint NimAdd = 0x00000000;
    private const uint NimModify = 0x00000001;
    private const uint NimDelete = 0x00000002;
    private const uint NifMessage = 0x00000001;
    private const uint NifIcon = 0x00000002;
    private const uint NifTip = 0x00000004;
    private const uint ImageIcon = 1;
    private const uint LrLoadFromFile = 0x00000010;
    private const uint LrDefaultSize = 0x00000040;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATA
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;
        public uint uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIconW(uint dwMessage, ref NOTIFYICONDATA lpData);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadImageW(IntPtr hInst, string lpszName, uint uType, int cxDesired, int cyDesired, uint fuLoad);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr ExtractIconW(IntPtr hInst, string lpszExeFileName, int nIconIndex);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    private HwndSource? _hwndSource;
    private IntPtr _hwnd;
    private IntPtr _hIcon;
    private bool _added;
    private ContextMenu? _contextMenu;

    public event EventHandler? RestoreRequested;
    public event EventHandler? ToggleHudRequested;
    public event EventHandler? SwitchPbo2Requested;
    public event EventHandler? SwitchHybridRequested;
    public event EventHandler? RevertStockRequested;
    public event EventHandler? ExitRequested;

    public bool IsAttached => _added;

    public void Attach(Window window)
    {
        if (_added) return;
        _hwnd = new WindowInteropHelper(window).Handle;
        if (_hwnd == IntPtr.Zero) return;

        _hwndSource = HwndSource.FromHwnd(_hwnd);
        _hwndSource?.AddHook(WndProc);

        _hIcon = LoadTrayIcon();
        _contextMenu = BuildContextMenu();

        var data = new NOTIFYICONDATA
        {
            cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATA>(),
            hWnd = _hwnd,
            uID = 101,
            uFlags = NifMessage | NifIcon | NifTip,
            uCallbackMessage = WmTrayCallback,
            hIcon = _hIcon,
            szTip = $"RyzenTuner v{AutoUpdateService.GetCurrentAppVersion()} © Hypekagest"
        };

        _added = Shell_NotifyIconW(NimAdd, ref data);
        if (!_added)
        {
            // Clean up hook and icon handle on registration failure so window won't hide with no tray icon!
            _hwndSource?.RemoveHook(WndProc);
            _hwndSource = null;
            if (_hIcon != IntPtr.Zero) { try { DestroyIcon(_hIcon); } catch { } _hIcon = IntPtr.Zero; }
            _hwnd = IntPtr.Zero;
        }
    }

    public void UpdateTooltip(string tooltip)
    {
        if (!_added || _hwnd == IntPtr.Zero) return;
        string clean = string.IsNullOrWhiteSpace(tooltip) ? "RyzenTuner" : tooltip;
        if (clean.Length > 125) clean = clean[..125];
        var data = new NOTIFYICONDATA
        {
            cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATA>(),
            hWnd = _hwnd,
            uID = 101,
            uFlags = NifTip,
            szTip = clean
        };
        Shell_NotifyIconW(NimModify, ref data);
    }

    private static IntPtr LoadTrayIcon()
    {
        try
        {
            string icoPath = Path.Combine(AppContext.BaseDirectory, "Assets", "app.ico");
            if (File.Exists(icoPath))
            {
                IntPtr h = LoadImageW(IntPtr.Zero, icoPath, ImageIcon, 16, 16, LrLoadFromFile | LrDefaultSize);
                if (h != IntPtr.Zero) return h;
            }
            string? exe = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exe) && File.Exists(exe))
            {
                IntPtr h = ExtractIconW(IntPtr.Zero, exe, 0);
                if (h != IntPtr.Zero && h != new IntPtr(1)) return h;
            }
        }
        catch { }
        return IntPtr.Zero;
    }

    private static readonly SolidColorBrush MenuBgBrush = FreezeBrush(0x18, 0x1C, 0x24);
    private static readonly SolidColorBrush MenuBorderBrush = FreezeBrush(0x34, 0x3B, 0x4B);
    private static readonly SolidColorBrush MenuTextBrush = FreezeBrush(0xED, 0xF1, 0xF7);
    private static readonly SolidColorBrush MenuExitBrush = FreezeBrush(0xF2, 0x8B, 0x82);

    private static SolidColorBrush FreezeBrush(byte r, byte g, byte b)
    {
        var br = new SolidColorBrush(Color.FromRgb(r, g, b));
        br.Freeze();
        return br;
    }

    private ContextMenu BuildContextMenu()
    {
        var menu = new ContextMenu
        {
            Background = MenuBgBrush,
            BorderBrush = MenuBorderBrush,
            Foreground = MenuTextBrush,
            Placement = PlacementMode.MousePoint
        };
        AddItem(menu, "🖥  Apri RyzenTuner", () => RestoreRequested?.Invoke(this, EventArgs.Empty), isBold: true);
        menu.Items.Add(new Separator());
        AddItem(menu, "📊  Mostra / Nascondi Micro-HUD (Ctrl+Alt+H)", () => ToggleHudRequested?.Invoke(this, EventArgs.Empty));
        AddItem(menu, "⚡  Modalità PBO2 + CO", () => SwitchPbo2Requested?.Invoke(this, EventArgs.Empty));
        AddItem(menu, "🔥  Attiva Hybrid OC", () => SwitchHybridRequested?.Invoke(this, EventArgs.Empty));
        AddItem(menu, "🛡  Ripristina Stock Sicuro (Ctrl+Alt+S)", () => RevertStockRequested?.Invoke(this, EventArgs.Empty));
        menu.Items.Add(new Separator());
        AddItem(menu, "✕  Esci completamente", () => ExitRequested?.Invoke(this, EventArgs.Empty), foreground: MenuExitBrush, isBold: true);
        return menu;
    }

    private static void AddItem(ContextMenu menu, string header, Action onClick, SolidColorBrush? foreground = null, bool isBold = false)
    {
        var item = new MenuItem
        {
            Header = header,
            Foreground = foreground ?? MenuTextBrush,
            FontWeight = isBold ? FontWeights.SemiBold : FontWeights.Normal
        };
        item.Click += (_, _) => onClick();
        menu.Items.Add(item);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmTrayCallback)
        {
            int mouseMsg = unchecked((int)lParam.ToInt64()) & 0xFFFF;
            if (mouseMsg == WmLButtonDblClk || mouseMsg == WmLButtonUp)
            {
                RestoreRequested?.Invoke(this, EventArgs.Empty);
                handled = true;
            }
            else if (mouseMsg == WmRButtonUp && _contextMenu != null)
            {
                SetForegroundWindow(_hwnd);
                _contextMenu.IsOpen = true;
                handled = true;
            }
        }
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        if (_added && _hwnd != IntPtr.Zero)
        {
            var data = new NOTIFYICONDATA
            {
                cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATA>(),
                hWnd = _hwnd,
                uID = 101
            };
            try { Shell_NotifyIconW(NimDelete, ref data); } catch { }
            _added = false;
        }
        if (_hwndSource != null)
        {
            _hwndSource.RemoveHook(WndProc);
            _hwndSource = null;
        }
        if (_hIcon != IntPtr.Zero)
        {
            try { DestroyIcon(_hIcon); } catch { }
            _hIcon = IntPtr.Zero;
        }
    }
}
