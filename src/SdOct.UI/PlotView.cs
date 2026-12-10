using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace SdOct.UI;

public sealed class PlotSeries
{
    public string Name = "";
    public Color Color = Colors.LimeGreen;
    public double[] Y = Array.Empty<double>();
    /// <summary>X values; null = sample index.</summary>
    public double[]? X;
}

/// <summary>
/// Light-weight line plot (auto-scaled, optional two vertical cursors). Left click places cursor A, right click cursor B,
/// double click clears them. Cursor positions are in X data units.
/// </summary>
public sealed class PlotView : FrameworkElement
{
    readonly List<PlotSeries> _series = new();
    public string Title { get; set; } = "";
    public double? CursorA { get; private set; }
    public double? CursorB { get; private set; }
    public bool CursorsEnabled { get; set; }
    public event Action? CursorsChanged;

    double _xmin, _xmax, _ymin, _ymax;
    const double L = 52, R = 8, T = 18, B = 18;

    public void SetSeries(params PlotSeries[] series)
    {
        _series.Clear();
        _series.AddRange(series);
        InvalidateVisual();
    }

    public void SetCursors(double? a, double? b)
    {
        CursorA = a; CursorB = b;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(17, 17, 17)), null, new Rect(0, 0, w, h));
        if (w < L + R + 10 || h < T + B + 10) return;
        var typeface = new Typeface("Segoe UI");
        FormattedText Text(string s, Brush b, double size = 11) =>
            new(s, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, size, b, VisualTreeHelper.GetDpi(this).PixelsPerDip);

        double xmin = double.MaxValue, xmax = double.MinValue, ymin = double.MaxValue, ymax = double.MinValue;
        foreach (var s in _series)
        {
            for (int i = 0; i < s.Y.Length; i++)
            {
                double y = s.Y[i];
                if (double.IsFinite(y)) { if (y < ymin) ymin = y; if (y > ymax) ymax = y; }
                double x = s.X is null ? i : s.X[i];
                if (double.IsFinite(x)) { if (x < xmin) xmin = x; if (x > xmax) xmax = x; }
            }
        }
        if (xmin > xmax) { xmin = 0; xmax = 1; }
        if (ymin > ymax) { ymin = 0; ymax = 1; }
        if (xmax <= xmin) xmax = xmin + 1;
        if (ymax <= ymin) { ymax = ymin + 1; }
        double pad = (ymax - ymin) * 0.05; ymin -= pad; ymax += pad;
        _xmin = xmin; _xmax = xmax; _ymin = ymin; _ymax = ymax;

        double pw = w - L - R, ph = h - T - B;
        double X(double x) => L + (x - xmin) / (xmax - xmin) * pw;
        double Y(double y) => T + ph - (y - ymin) / (ymax - ymin) * ph;

        var gridPen = new Pen(new SolidColorBrush(Color.FromRgb(50, 50, 50)), 1);
        var axisBrush = Brushes.Gray;
        for (int i = 0; i <= 4; i++)
        {
            double gy = T + ph * i / 4, gx = L + pw * i / 4;
            dc.DrawLine(gridPen, new Point(L, gy), new Point(L + pw, gy));
            dc.DrawLine(gridPen, new Point(gx, T), new Point(gx, T + ph));
            double yv = ymax - (ymax - ymin) * i / 4, xv = xmin + (xmax - xmin) * i / 4;
            dc.DrawText(Text(Fmt(yv), axisBrush, 10), new Point(2, gy - 7));
            dc.DrawText(Text(Fmt(xv), axisBrush, 10), new Point(gx - 14, T + ph + 2));
        }
        if (Title.Length > 0) dc.DrawText(Text(Title, Brushes.LightGray, 11), new Point(L + 4, 1));

        double lx = L + pw - 4;
        foreach (var s in _series)
        {
            var brush = new SolidColorBrush(s.Color); brush.Freeze();
            var pen = new Pen(brush, 1.2);
            var g = new StreamGeometry();
            using (var ctx = g.Open())
            {
                bool open = false;
                // decimate very long series to ~2 samples per pixel
                int step = Math.Max(1, (int)(s.Y.Length / (2 * pw)));
                for (int i = 0; i < s.Y.Length; i += step)
                {
                    double y = s.Y[i], x = s.X is null ? i : s.X[i];
                    if (!double.IsFinite(y) || !double.IsFinite(x)) { open = false; continue; }
                    var p = new Point(X(x), Y(y));
                    if (!open) { ctx.BeginFigure(p, false, false); open = true; } else ctx.LineTo(p, true, false);
                }
            }
            g.Freeze();
            dc.DrawGeometry(null, pen, g);
            if (s.Name.Length > 0)
            {
                var t = Text(s.Name, brush, 10);
                dc.DrawText(t, new Point(lx - t.Width, T + 2));
                lx -= t.Width + 12;
            }
        }
        DrawCursor(dc, CursorA, Colors.Yellow, "A");
        DrawCursor(dc, CursorB, Colors.Cyan, "B");

        void DrawCursor(DrawingContext d, double? c, Color col, string label)
        {
            if (c is null || c < xmin || c > xmax) return;
            var pen = new Pen(new SolidColorBrush(col), 1) { DashStyle = DashStyles.Dash };
            d.DrawLine(pen, new Point(X(c.Value), T), new Point(X(c.Value), T + ph));
            d.DrawText(Text($"{label}={c.Value:F0}", new SolidColorBrush(col), 10), new Point(X(c.Value) + 3, T + ph - 14));
        }
    }

    static string Fmt(double v)
    {
        double a = Math.Abs(v);
        if (a != 0 && (a >= 100000 || a < 0.01)) return v.ToString("0.##e0", CultureInfo.InvariantCulture);
        return a >= 100 ? v.ToString("F0", CultureInfo.InvariantCulture) : v.ToString("G4", CultureInfo.InvariantCulture);
    }

    double DataX(Point p) => _xmin + (p.X - L) / Math.Max(ActualWidth - L - R, 1) * (_xmax - _xmin);

    protected override void OnMouseDown(MouseButtonEventArgs e)
    {
        if (!CursorsEnabled) return;
        var p = e.GetPosition(this);
        if (p.X < L) return;
        double x = Math.Round(DataX(p));
        if (e.ClickCount >= 2) { CursorA = CursorB = null; }
        else if (e.ChangedButton == MouseButton.Left) CursorA = x;
        else if (e.ChangedButton == MouseButton.Right) CursorB = x;
        InvalidateVisual();
        CursorsChanged?.Invoke();
    }

    protected override Size MeasureOverride(Size availableSize) =>
        new(double.IsInfinity(availableSize.Width) ? 300 : availableSize.Width, double.IsInfinity(availableSize.Height) ? 200 : availableSize.Height);
}
