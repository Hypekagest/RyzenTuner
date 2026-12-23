using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using RyzenTuner.Models;

namespace RyzenTuner.Views;

/// <summary>
/// Always-on-top, click-through gaming micro-HUD overlay (Radeon Metrics style, horizontal or vertical).
/// Reinforces Win32 SetWindowPos(HWND_TOPMOST) periodically so it ALWAYS stays above browsers,
/// desktop windows, and borderless fullscreen games without ever stealing focus!
/// </summary>
public partial class GamingOverlayWindow : Window
{
    private const int GwlExStyle = -20;
    private const int WsExTransparent = 0x00000020;
    private const int WsExToolWindow = 0x00000080;
    private const int WsExNoActivate = 0x08000000;
    private const int WsExTopMost = 0x00000008;

    private static readonly IntPtr HwndTopMost = new(-1);
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpShowWindow = 0x0040;

    private HudOverlaySettings _settings = new();
    private readonly DispatcherTimer _topmostWatchdog;
    private double _lastOverlayWidth;
    private double _lastOverlayHeight;
    private static readonly Dictionary<string, SolidColorBrush> FrozenBrushCache = new(StringComparer.OrdinalIgnoreCase);

    private static SolidColorBrush GetFrozenBrush(string? hex, Color fallback)
    {
        if (string.IsNullOrWhiteSpace(hex)) hex = $"#{fallback.R:X2}{fallback.G:X2}{fallback.B:X2}";
        if (FrozenBrushCache.TryGetValue(hex, out var cached)) return cached;
        try
        {
            var c = (Color)ColorConverter.ConvertFromString(hex);
            var br = new SolidColorBrush(c);
            br.Freeze();
            if (FrozenBrushCache.Count < 64) FrozenBrushCache[hex] = br;
            return br;
        }
        catch
        {
            var br = new SolidColorBrush(fallback);
            br.Freeze();
            return br;
        }
    }

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hwnd, int index);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hwnd, int index, int newStyle);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    public GamingOverlayWindow()
    {
        InitializeComponent();
        Owner = null; // Independent top-level z-order (never buried behind other apps when MainWindow is minimized!)
        SourceInitialized += (_, _) => { ApplyClickThroughAndTopmost(); RepositionOverlay(); };
        Loaded += (_, _) => { ApplyClickThroughAndTopmost(); RepositionOverlay(); };
        SizeChanged += (_, _) =>
        {
            if (Math.Abs(ActualWidth - _lastOverlayWidth) >= 8.0 || Math.Abs(ActualHeight - _lastOverlayHeight) >= 6.0)
            {
                _lastOverlayWidth = ActualWidth;
                _lastOverlayHeight = ActualHeight;
                RepositionOverlay();
            }
        };
        Deactivated += (_, _) => EnforceTopMost(force: true);

        // Gentle 3s topmost check (no SWP_SHOWWINDOW spam!) to avoid hammering Windows 11 DWM layered composition
        _topmostWatchdog = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _topmostWatchdog.Tick += (_, _) => EnforceTopMost(force: false);
        _topmostWatchdog.Start();
        Closed += (_, _) => _topmostWatchdog.Stop();
    }

    private void ApplyClickThroughAndTopmost()
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;
            int exStyle = GetWindowLong(hwnd, GwlExStyle);
            SetWindowLong(hwnd, GwlExStyle, exStyle | WsExTransparent | WsExToolWindow | WsExNoActivate | WsExTopMost);
            EnforceTopMost();
        }
        catch { }
    }

    public void EnforceTopMost(bool force = false)
    {
        try
        {
            if (!IsVisible) return;
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;
            if (!force && (GetWindowLong(hwnd, GwlExStyle) & WsExTopMost) != 0) return;
            SetWindowPos(hwnd, HwndTopMost, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate);
        }
        catch { }
    }

    public void ApplySettings(HudOverlaySettings settings)
    {
        _settings = settings ?? new HudOverlaySettings();

        // Background opacity (40..95%) — frozen brush to avoid MIL churn
        byte alpha = (byte)Math.Clamp((int)Math.Round(_settings.OpacityPercent * 2.55), 100, 245);
        var bgBrush = new SolidColorBrush(Color.FromArgb(alpha, 18, 20, 27));
        bgBrush.Freeze();
        RootHudBorder.Background = bgBrush;

        // Layout orientation (Horizontal strip vs Vertical Radeon Metrics card)
        MetricsHost.Orientation = _settings.IsVerticalLayout ? Orientation.Vertical : Orientation.Horizontal;
        Thickness itemMargin = _settings.IsVerticalLayout ? new Thickness(0, 0, 0, 4) : new Thickness(0, 0, 10, 0);
        foreach (var child in MetricsHost.Children.OfType<FrameworkElement>())
        {
            if (child != LimiterBadge) child.Margin = itemMargin;
        }

        // Font size scaling
        double fs = Math.Clamp(_settings.FontSize, 10, 15);
        TxtBrand.FontSize = fs + 0.5;
        TxtProfile.FontSize = fs;
        TxtClock.FontSize = fs;
        TxtCpuLoad.FontSize = fs;
        TxtTemp.FontSize = fs;
        TxtVdroop.FontSize = fs;
        TxtPpt.FontSize = fs;
        TxtGpuClockVram.FontSize = fs;
        TxtGpuTemp.FontSize = fs;
        TxtGpuPowerFan.FontSize = fs;
        TxtFrametime.FontSize = fs;
        TxtLimiter.FontSize = Math.Max(9.5, fs - 0.5);

        // Visibility toggles
        TxtProfile.Visibility = _settings.ShowProfile ? Visibility.Visible : Visibility.Collapsed;
        PillCpuClock.Visibility = _settings.ShowCpuClock ? Visibility.Visible : Visibility.Collapsed;
        PillCpuLoad.Visibility = _settings.ShowCpuLoad ? Visibility.Visible : Visibility.Collapsed;
        PillCpuTemp.Visibility = _settings.ShowCpuTemp ? Visibility.Visible : Visibility.Collapsed;
        PillVdroop.Visibility = _settings.ShowVdroop ? Visibility.Visible : Visibility.Collapsed;
        PillCpuPower.Visibility = _settings.ShowCpuPower ? Visibility.Visible : Visibility.Collapsed;
        PillGpuClock.Visibility = _settings.ShowGpuClockVram ? Visibility.Visible : Visibility.Collapsed;
        PillGpuTemp.Visibility = _settings.ShowGpuTemp ? Visibility.Visible : Visibility.Collapsed;
        PillGpuPower.Visibility = _settings.ShowGpuPowerFan ? Visibility.Visible : Visibility.Collapsed;
        PillFrametime.Visibility = _settings.ShowFrametime ? Visibility.Visible : Visibility.Collapsed;
        LimiterBadge.Visibility = _settings.ShowLimiter ? Visibility.Visible : Visibility.Collapsed;

        UpdateLayout();
        RepositionOverlay();
        EnforceTopMost();
    }

    private void RepositionOverlay()
    {
        try
        {
            Rect area = SystemParameters.WorkArea;
            double w = ActualWidth > 20 ? ActualWidth : 460;
            double h = ActualHeight > 16 ? ActualHeight : 34;
            const double pad = 16;

            switch (_settings.Position)
            {
                case HudPosition.TopCenter:
                    Left = area.Left + Math.Max(pad, (area.Width - w) / 2.0);
                    Top = area.Top + pad;
                    break;
                case HudPosition.TopRight:
                    Left = Math.Max(area.Left + pad, area.Right - w - pad);
                    Top = area.Top + pad;
                    break;
                case HudPosition.BottomLeft:
                    Left = area.Left + pad;
                    Top = Math.Max(area.Top + pad, area.Bottom - h - pad);
                    break;
                case HudPosition.BottomRight:
                    Left = Math.Max(area.Left + pad, area.Right - w - pad);
                    Top = Math.Max(area.Top + pad, area.Bottom - h - pad);
                    break;
                default: // TopLeft
                    Left = area.Left + pad;
                    Top = area.Top + pad;
                    break;
            }
        }
        catch { }
    }

    public void UpdateTelemetry(HudTelemetrySnapshot snap)
    {
        TxtProfile.Text = string.IsNullOrWhiteSpace(snap.Profile) ? "PBO2" : snap.Profile;
        TxtClock.Text = snap.CpuClock;
        TxtCpuLoad.Text = snap.CpuLoad;
        TxtTemp.Text = snap.CpuTemp;
        TxtVdroop.Text = snap.Vdroop;
        TxtPpt.Text = snap.CpuPower;
        TxtLimiter.Text = snap.Limiter;
        TxtGpuClockVram.Text = snap.GpuClockVram;
        TxtGpuTemp.Text = snap.GpuTemp;
        TxtGpuPowerFan.Text = snap.GpuPowerFan;
        TxtFrametime.Text = snap.FrametimeText;

        // Auto-hide GPU pills if user has no supported AMD Radeon GPU telemetry
        PillGpuClock.Visibility = (_settings.ShowGpuClockVram && snap.HasGpuData) ? Visibility.Visible : Visibility.Collapsed;
        PillGpuTemp.Visibility = (_settings.ShowGpuTemp && snap.HasGpuData) ? Visibility.Visible : Visibility.Collapsed;
        PillGpuPower.Visibility = (_settings.ShowGpuPowerFan && snap.HasGpuData) ? Visibility.Visible : Visibility.Collapsed;
        PillFrametime.Visibility = (_settings.ShowFrametime && !string.IsNullOrEmpty(snap.FrametimeText) && snap.FrametimeText != "-") ? Visibility.Visible : Visibility.Collapsed;

        TxtVdroop.Foreground = GetFrozenBrush(snap.VdroopHex, Color.FromRgb(0x43, 0xC4, 0x81));
        TxtLimiter.Foreground = GetFrozenBrush(snap.LimiterHex, Color.FromRgb(0x43, 0xC4, 0x81));
        TxtFrametime.Foreground = GetFrozenBrush(snap.FrametimeHex, Color.FromRgb(0x56, 0xC2, 0xD6));
    }

    public void UpdateFps(string text, string hex)
    {
        TxtFrametime.Text = text;
        PillFrametime.Visibility = (_settings.ShowFrametime && !string.IsNullOrEmpty(text) && text != "-")
            ? Visibility.Visible
            : Visibility.Collapsed;
        TxtFrametime.Foreground = GetFrozenBrush(hex, Color.FromRgb(0x56, 0xC2, 0xD6));
    }
}
