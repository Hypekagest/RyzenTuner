using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace RyzenTuner.Controls;

/// <summary>
/// AMD Ryzen Master / Hydra inspired circular radial arc gauge for top telemetry strip.
/// </summary>
public sealed class ArcGaugeControl : FrameworkElement
{
    public static readonly DependencyProperty TitleProperty =
        DependencyProperty.Register(nameof(Title), typeof(string), typeof(ArcGaugeControl),
            new FrameworkPropertyMetadata("METRIC", FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ValueProperty =
        DependencyProperty.Register(nameof(Value), typeof(double), typeof(ArcGaugeControl),
            new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty MaximumProperty =
        DependencyProperty.Register(nameof(Maximum), typeof(double), typeof(ArcGaugeControl),
            new FrameworkPropertyMetadata(100.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty DisplayTextProperty =
        DependencyProperty.Register(nameof(DisplayText), typeof(string), typeof(ArcGaugeControl),
            new FrameworkPropertyMetadata("0", FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty SubTextProperty =
        DependencyProperty.Register(nameof(SubText), typeof(string), typeof(ArcGaugeControl),
            new FrameworkPropertyMetadata("", FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty AccentColorProperty =
        DependencyProperty.Register(nameof(AccentColor), typeof(Color), typeof(ArcGaugeControl),
            new FrameworkPropertyMetadata(Color.FromRgb(0xE8, 0x76, 0x35), FrameworkPropertyMetadataOptions.AffectsRender));

    public string Title { get => (string)GetValue(TitleProperty); set => SetValue(TitleProperty, value); }
    public double Value { get => (double)GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
    public double Maximum { get => (double)GetValue(MaximumProperty); set => SetValue(MaximumProperty, value); }
    public string DisplayText { get => (string)GetValue(DisplayTextProperty); set => SetValue(DisplayTextProperty, value); }
    public string SubText { get => (string)GetValue(SubTextProperty); set => SetValue(SubTextProperty, value); }
    public Color AccentColor { get => (Color)GetValue(AccentColorProperty); set => SetValue(AccentColorProperty, value); }

    private static readonly SolidColorBrush CardBgBrush = FreezeBrush(0x1D, 0x20, 0x27);
    private static readonly Pen CardBorderPen = FreezePen(0x2E, 0x33, 0x40, 1.0, false);
    private static readonly Pen TrackArcPen = FreezePen(0x2B, 0x30, 0x3D, 5.5, true);
    private static readonly SolidColorBrush TitleBrush = FreezeBrush(0x98, 0xA2, 0xB3);
    private static readonly SolidColorBrush ValueBrush = FreezeBrush(0xE4, 0xE7, 0xEC);
    private static readonly FontFamily UiFontFamily = new("Segoe UI Variable Text, Segoe UI");
    private static readonly Typeface FontTitle = new(UiFontFamily, FontStyles.Normal, FontWeights.Medium, FontStretches.Normal);
    private static readonly Typeface FontValue = new(UiFontFamily, FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
    private static readonly Typeface FontSub = new(UiFontFamily, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);

    private static SolidColorBrush FreezeBrush(byte r, byte g, byte b)
    {
        var br = new SolidColorBrush(Color.FromRgb(r, g, b));
        br.Freeze();
        return br;
    }

    private static Pen FreezePen(byte r, byte g, byte b, double thickness, bool roundCaps)
    {
        var pen = new Pen(FreezeBrush(r, g, b), thickness);
        if (roundCaps)
        {
            pen.StartLineCap = PenLineCap.Round;
            pen.EndLineCap = PenLineCap.Round;
        }
        pen.Freeze();
        return pen;
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth;
        double h = ActualHeight;
        if (w < 60 || h < 60) return;

        dc.DrawRoundedRectangle(CardBgBrush, CardBorderPen, new Rect(0, 0, w, h), 8, 8);

        double cx = w / 2.0;
        double cy = h * 0.56;
        double radius = Math.Min(w, h) * 0.36;

        const double startDeg = 150.0;
        const double sweepDeg = 240.0;

        DrawArc(dc, cx, cy, radius, startDeg, sweepDeg, TrackArcPen);

        var accentBrush = new SolidColorBrush(AccentColor);
        accentBrush.Freeze();

        double frac = Maximum > 0 ? Math.Clamp(Value / Maximum, 0.0, 1.0) : 0.0;
        if (frac > 0.005)
        {
            var accentPen = new Pen(accentBrush, 5.5)
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round
            };
            accentPen.Freeze();
            DrawArc(dc, cx, cy, radius, startDeg, sweepDeg * frac, accentPen);
        }

        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;

        var titleFt = new FormattedText(Title ?? string.Empty, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            FontTitle, 10.0, TitleBrush, dpi);
        dc.DrawText(titleFt, new Point(cx - titleFt.Width / 2.0, 5));

        var valFt = new FormattedText(DisplayText ?? "0", CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            FontValue, 17.0, ValueBrush, dpi);
        dc.DrawText(valFt, new Point(cx - valFt.Width / 2.0, cy - valFt.Height / 2.0 - 2));

        if (!string.IsNullOrEmpty(SubText))
        {
            var subFt = new FormattedText(SubText, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                FontSub, 10.5, accentBrush, dpi);
            dc.DrawText(subFt, new Point(cx - subFt.Width / 2.0, h - subFt.Height - 4));
        }
    }

    private static void DrawArc(DrawingContext dc, double cx, double cy, double r, double startDeg, double sweepDeg, Pen pen)
    {
        if (sweepDeg <= 0.1) return;
        double startRad = startDeg * Math.PI / 180.0;
        double endRad = (startDeg + sweepDeg) * Math.PI / 180.0;

        var startPt = new Point(cx + r * Math.Cos(startRad), cy + r * Math.Sin(startRad));
        var endPt = new Point(cx + r * Math.Cos(endRad), cy + r * Math.Sin(endRad));
        bool isLargeArc = sweepDeg > 180.0;

        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            ctx.BeginFigure(startPt, isFilled: false, isClosed: false);
            ctx.ArcTo(endPt, new Size(r, r), 0, isLargeArc, SweepDirection.Clockwise, isStroked: true, isSmoothJoin: true);
        }
        geo.Freeze();
        dc.DrawGeometry(null, pen, geo);
    }
}
