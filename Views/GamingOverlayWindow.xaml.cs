using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace RyzenTuner.Views;

/// <summary>
/// Zero-stutter, click-through in-game micro-HUD overlay (Feature #11).
/// Uses WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE so it never steals focus
/// or intercepts mouse/keyboard input during fullscreen/borderless gaming.
/// </summary>
public partial class GamingOverlayWindow : Window
{
    private const int GwlExStyle = -20;
    private const int WsExTransparent = 0x00000020;
    private const int WsExToolWindow = 0x00000080;
    private const int WsExNoActivate = 0x08000000;

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hwnd, int index);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hwnd, int index, int newStyle);

    public GamingOverlayWindow()
    {
        InitializeComponent();
        SourceInitialized += (_, _) => ApplyClickThroughStyle();
    }

    private void ApplyClickThroughStyle()
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;
            int exStyle = GetWindowLong(hwnd, GwlExStyle);
            SetWindowLong(hwnd, GwlExStyle, exStyle | WsExTransparent | WsExToolWindow | WsExNoActivate);
        }
        catch { }
    }

    public void UpdateTelemetry(
        string profileName,
        string clockText,
        string vdroopText,
        string vdroopColorHex,
        string tempText,
        string pptText,
        string limiterText,
        string limiterColorHex)
    {
        TxtProfile.Text = string.IsNullOrWhiteSpace(profileName) ? "PBO2" : profileName;
        TxtClock.Text = clockText;
        TxtVdroop.Text = vdroopText;
        TxtTemp.Text = tempText;
        TxtPpt.Text = pptText;
        TxtLimiter.Text = limiterText;

        try
        {
            var vBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(vdroopColorHex));
            TxtVdroop.Foreground = vBrush;
            var lBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(limiterColorHex));
            TxtLimiter.Foreground = lBrush;
        }
        catch { }
    }
}
