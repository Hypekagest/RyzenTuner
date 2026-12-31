using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace RyzenTuner.Services;

/// <summary>
/// Global Win32 Hotkey manager (RegisterHotKey / UnregisterHotKey):
/// - Ctrl + Alt + S: Emergency Safe Stock Revert
/// (Ctrl + Alt + H is intentionally reserved for companion HypeBoost Micro-HUD!)
/// </summary>
public sealed class GlobalHotkeyService : IDisposable
{
    private const int WmHotKey = 0x0312;
    private const uint ModAlt = 0x0001;
    private const uint ModControl = 0x0002;
    private const uint ModNoRepeat = 0x4000;
    private const uint VkS = 0x53;

    public const int HotkeyIdEmergencyStock = 0x7102;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    private HwndSource? _hwndSource;
    private IntPtr _hwnd;
    private bool _registeredStock;

    public event EventHandler? EmergencyStockPressed;
    public bool IsEmergencyHotkeyActive => _registeredStock;

    public void Attach(Window window, bool enableHotkeys)
    {
        Detach();
        if (!enableHotkeys) return;

        var helper = new WindowInteropHelper(window);
        _hwnd = helper.Handle;
        if (_hwnd == IntPtr.Zero) return;

        _hwndSource = HwndSource.FromHwnd(_hwnd);
        _hwndSource?.AddHook(WndProc);

        _registeredStock = RegisterHotKey(_hwnd, HotkeyIdEmergencyStock, ModControl | ModAlt | ModNoRepeat, VkS);
    }

    public void Detach()
    {
        if (_hwnd != IntPtr.Zero)
        {
            if (_registeredStock) { try { UnregisterHotKey(_hwnd, HotkeyIdEmergencyStock); } catch { } _registeredStock = false; }
        }
        if (_hwndSource != null)
        {
            _hwndSource.RemoveHook(WndProc);
            _hwndSource = null;
        }
        _hwnd = IntPtr.Zero;
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmHotKey)
        {
            int id = unchecked((int)wParam.ToInt64());
            if (id == HotkeyIdEmergencyStock)
            {
                EmergencyStockPressed?.Invoke(this, EventArgs.Empty);
                handled = true;
            }
        }
        return IntPtr.Zero;
    }

    public void Dispose() => Detach();
}
