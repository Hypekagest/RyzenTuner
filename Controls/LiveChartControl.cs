using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace RyzenTuner.Controls;

/// <summary>
/// Lightweight hardware-accelerated real-time dual-series telemetry chart for WPF.
/// </summary>
public sealed class LiveChartControl : FrameworkElement
{
    private readonly List<double> _primarySamples = new();
    private readonly List<double> _secondarySamples = new();
    private const int MaxSamples = 60;

    public static readonly DependencyProperty TitleProperty =
        DependencyProperty.Register(nameof(Title), typeof(string), typeof(LiveChartControl),
            new FrameworkPropertyMetadata("Telemetria", FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty UnitProperty =
        DependencyProperty.Register(nameof(Unit), typeof(string), typeof(LiveChartControl),
            new FrameworkPropertyMetadata("MHz", FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty PrimaryLabelProperty =
        DependencyProperty.Register(nameof(PrimaryLabel), typeof(string), typeof(LiveChartControl),
            new FrameworkPropertyMetadata("Serie 1", FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty SecondaryLabelProperty =
        DependencyProperty.Register(nameof(SecondaryLabel), typeof(string), typeof(LiveChartControl),
            new FrameworkPropertyMetadata("", FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty PrimaryColorProperty =
        DependencyProperty.Register(nameof(PrimaryColor), typeof(Color), typeof(LiveChartControl),
            new FrameworkPropertyMetadata(Color.FromRgb(0xE8, 0x76, 0x35), FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty SecondaryColorProperty =
        DependencyProperty.Register(nameof(SecondaryColor), typeof(Color), typeof(LiveChartControl),
            new FrameworkPropertyMetadata(Color.FromRgb(0x56, 0xC2, 0xD6), FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty FixedMaxYProperty =
        DependencyProperty.Register(nameof(FixedMaxY), typeof(double), typeof(LiveChartControl),
            new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public string Title { get => (string)GetValue(TitleProperty); set => SetValue(TitleProperty, value); }
    public string Unit { get => (string)GetValue(UnitProperty); set => SetValue(UnitProperty, value); }
    public string PrimaryLabel { get => (string)GetValue(PrimaryLabelProperty); set => SetValue(PrimaryLabelProperty, value); }
    public string SecondaryLabel { get => (string)GetValue(SecondaryLabelProperty); set => SetValue(SecondaryLabelProperty, value); }
    public Color PrimaryColor { get => (Color)GetValue(PrimaryColorProperty); set => SetValue(PrimaryColorProperty, value); }
    public Color SecondaryColor { get => (Color)GetValue(SecondaryColorProperty); set => SetValue(SecondaryColorProperty, value); }
    public double FixedMaxY { get => (double)GetValue(FixedMaxYProperty); set => SetValue(FixedMaxYProperty, value); }

    public void AddSample(double primaryValue, double? secondaryValue = null)
    {
        _primarySamples.Add(primaryValue);
        if (_primarySamples.Count > MaxSamples) _primarySamples.RemoveAt(0);

        if (secondaryValue.HasValue)
        {
            _secondarySamples.Add(secondaryValue.Value);
            if (_secondarySamples.Count > MaxSamples) _secondarySamples.RemoveAt(0);
        }

        InvalidateVisual();
    }

    private static readonly SolidColorBrush BgBrush = FreezeRgb(0x1D, 0x20, 0x27);
    private static readonly Pen BorderPen = FreezePen(Color.FromRgb(0x2E, 0x33, 0x40), 1.0);
    private static readonly Pen GridPen = FreezePen(Color.FromArgb(48, 0x98, 0xA2, 0xB3), 1.0);
    private static readonly SolidColorBrush LabelBrush = FreezeRgb(0x8C, 0x96, 0xA8);
    private static readonly SolidColorBrush TitleBrush = FreezeRgb(0xE4, 0xE7, 0xEC);
    private static readonly FontFamily UiFontFamily = new("Segoe UI Variable Text, Segoe UI");
    private static readonly Typeface NormalTypeface = new(UiFontFamily, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
    private static readonly Typeface SemiBoldTypeface = new(UiFontFamily, FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

    private static SolidColorBrush FreezeRgb(byte r, byte g, byte b)
    {
        var br = new SolidColorBrush(Color.FromRgb(r, g, b));
        br.Freeze();
        return br;
    }

    private static Pen FreezePen(Color c, double thickness)
    {
        var br = new SolidColorBrush(c);
        br.Freeze();
        var pen = new Pen(br, thickness);
        pen.Freeze();
        return pen;
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth;
        double h = ActualHeight;
        if (w < 40 || h < 40) return;

        dc.DrawRoundedRectangle(BgBrush, BorderPen, new Rect(0, 0, w, h), 8, 8);

        double padLeft = 46;
        double padRight = 12;
        double padTop = 26;
        double padBottom = 14;
        double plotW = Math.Max(10, w - padLeft - padRight);
        double plotH = Math.Max(10, h - padTop - padBottom);

        double maxY = FixedMaxY > 0
            ? FixedMaxY
            : Math.Max(100, Math.Max(
                _primarySamples.Count > 0 ? _primarySamples.Max() : 100,
                _secondarySamples.Count > 0 ? _secondarySamples.Max() : 100) * 1.15);

        double minY = 0;
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;

        for (int i = 0; i <= 3; i++)
        {
            double frac = i / 3.0;
            double y = padTop + plotH * (1.0 - frac);
            dc.DrawLine(GridPen, new Point(padLeft, y), new Point(padLeft + plotW, y));

            double val = minY + (maxY - minY) * frac;
            var txt = new FormattedText($"{val:F0}", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, NormalTypeface, 10, LabelBrush, dpi);
            dc.DrawText(txt, new Point(6, y - txt.Height / 2));
        }

        var titleTxt = new FormattedText(Title ?? string.Empty, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            SemiBoldTypeface, 11.5, TitleBrush, dpi);
        dc.DrawText(titleTxt, new Point(10, 6));

        double legendX = w - 10;
        if (!string.IsNullOrEmpty(SecondaryLabel) && _secondarySamples.Count > 0)
        {
            string sText = $"{SecondaryLabel}: {_secondarySamples[^1]:F0} {Unit}";
            var sBrush = new SolidColorBrush(SecondaryColor);
            sBrush.Freeze();
            var ft = new FormattedText(sText, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, NormalTypeface, 10.5, sBrush, dpi);
            legendX -= ft.Width;
            dc.DrawText(ft, new Point(legendX, 7));
            legendX -= 14;
        }

        if (_primarySamples.Count > 0)
        {
            string pText = $"{PrimaryLabel}: {_primarySamples[^1]:F0} {Unit}";
            var pBrush = new SolidColorBrush(PrimaryColor);
            pBrush.Freeze();
            var ft = new FormattedText(pText, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, NormalTypeface, 10.5, pBrush, dpi);
            legendX -= ft.Width;
            dc.DrawText(ft, new Point(legendX, 7));
        }

        if (_secondarySamples.Count >= 2)
        {
            DrawSeries(dc, _secondarySamples, padLeft, padTop, plotW, plotH, minY, maxY, SecondaryColor, fillArea: false);
        }

        if (_primarySamples.Count >= 2)
        {
            DrawSeries(dc, _primarySamples, padLeft, padTop, plotW, plotH, minY, maxY, PrimaryColor, fillArea: true);
        }
    }

    private static void DrawSeries(
        DrawingContext dc,
        List<double> samples,
        double padLeft,
        double padTop,
        double plotW,
        double plotH,
        double minY,
        double maxY,
        Color color,
        bool fillArea)
    {
        double range = Math.Max(1.0, maxY - minY);
        int count = samples.Count;
        double stepX = plotW / Math.Max(1, MaxSamples - 1);
        double startX = padLeft + (MaxSamples - count) * stepX;

        var lineGeo = new StreamGeometry();
        var fillGeo = new StreamGeometry();

        using (var ctx = lineGeo.Open())
        using (var fillCtx = fillGeo.Open())
        {
            for (int i = 0; i < count; i++)
            {
                double x = startX + i * stepX;
                double norm = Math.Clamp((samples[i] - minY) / range, 0.0, 1.0);
                double y = padTop + plotH * (1.0 - norm);
                var pt = new Point(x, y);

                if (i == 0)
                {
                    ctx.BeginFigure(pt, isFilled: false, isClosed: false);
                    if (fillArea)
                    {
                        fillCtx.BeginFigure(new Point(x, padTop + plotH), isFilled: true, isClosed: true);
                        fillCtx.LineTo(pt, isStroked: false, isSmoothJoin: false);
                    }
                }
                else
                {
                    ctx.LineTo(pt, isStroked: true, isSmoothJoin: true);
                    if (fillArea)
                    {
                        fillCtx.LineTo(pt, isStroked: false, isSmoothJoin: true);
                    }
                }

                if (fillArea && i == count - 1)
                {
                    fillCtx.LineTo(new Point(x, padTop + plotH), isStroked: false, isSmoothJoin: false);
                }
            }
        }

        lineGeo.Freeze();
        fillGeo.Freeze();

        if (fillArea)
        {
            var areaBrush = new LinearGradientBrush(
                Color.FromArgb(50, color.R, color.G, color.B),
                Color.FromArgb(4, color.R, color.G, color.B),
                90);
            dc.DrawGeometry(areaBrush, null, fillGeo);
        }

        var pen = new Pen(new SolidColorBrush(color), 1.8) { LineJoin = PenLineJoin.Round };
        dc.DrawGeometry(null, pen, lineGeo);
    }
}
