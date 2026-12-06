using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using GlintBox.App.Helpers;
using GlintBox.Core.Models;

namespace GlintBox.App.Controls;

public partial class SpeedChartControl : UserControl
{
    private const int MaxSamples = 60;
    private readonly List<TrafficSample> _samples = new(64);
    private TrafficSample? _latestSample;

    private static readonly SolidColorBrush DownloadStrokeBrush = CreateFrozenSolid(Color.FromRgb(16, 185, 129));
    private static readonly LinearGradientBrush DownloadFillBrush = CreateFrozenGradient(Color.FromArgb(72, 16, 185, 129), Color.FromArgb(4, 16, 185, 129));
    private static readonly SolidColorBrush UploadStrokeBrush = CreateFrozenSolid(Color.FromRgb(99, 102, 241));
    private static readonly LinearGradientBrush UploadFillBrush = CreateFrozenGradient(Color.FromArgb(56, 99, 102, 241), Color.FromArgb(4, 99, 102, 241));
    private static readonly SolidColorBrush FallbackDividerBrush = CreateFrozenSolid(Color.FromArgb(40, 128, 128, 128));
    private static readonly DoubleCollection GridDashArray = CreateFrozenDashArray();

    private static SolidColorBrush CreateFrozenSolid(Color color)
    {
        var b = new SolidColorBrush(color);
        b.Freeze();
        return b;
    }

    private static LinearGradientBrush CreateFrozenGradient(Color top, Color bottom)
    {
        var g = new LinearGradientBrush(top, bottom, new Point(0, 0), new Point(0, 1));
        g.Freeze();
        return g;
    }

    private static DoubleCollection CreateFrozenDashArray()
    {
        var dc = new DoubleCollection { 4, 4 };
        dc.Freeze();
        return dc;
    }

    public SpeedChartControl()
    {
        InitializeComponent();
        MotionHelper.EnabledChanged += _ => Dispatcher.BeginInvoke(Redraw);
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible)
            {
                SyncLegendTexts();
                Redraw();
            }
        };
    }

    public void UpdateSamples(IEnumerable<TrafficSample> samples, TrafficSample latest)
    {
        _samples.Clear();
        _samples.AddRange(samples.TakeLast(MaxSamples));
        _latestSample = latest;
        if (!IsVisible) return;

        SyncLegendTexts();
        Redraw();
    }

    private void SyncLegendTexts()
    {
        if (_latestSample is null) return;
        DownLegend.Text = $"↓ {ByteFormatHelper.FormatSpeed(_latestSample.DownloadBytesPerSec)}";
        UpLegend.Text = $"↑ {ByteFormatHelper.FormatSpeed(_latestSample.UploadBytesPerSec)}";
    }

    private void OnSizeChanged(object sender, SizeChangedEventArgs e) => Redraw();

    private void Redraw()
    {
        if (!IsVisible) return;

        ChartCanvas.Children.Clear();
        var w = ChartCanvas.ActualWidth;
        var h = ChartCanvas.ActualHeight;
        if (w <= 20 || h <= 30) return;

        var topPad = 28.0;
        var drawH = h - topPad - 4.0;
        if (drawH <= 12) return;

        var dividerBrush = TryFindResource("DividerBrush") as Brush ?? FallbackDividerBrush;

        for (var i = 0; i <= 2; i++)
        {
            var y = topPad + drawH * (i / 2.0);
            ChartCanvas.Children.Add(new Line
            {
                X1 = 0, X2 = w, Y1 = y, Y2 = y,
                Stroke = dividerBrush,
                StrokeThickness = 1,
                StrokeDashArray = GridDashArray
            });
        }

        long maxVal = 64 * 1024;
        foreach (var s in _samples)
        {
            if (s.DownloadBytesPerSec > maxVal) maxVal = s.DownloadBytesPerSec;
            if (s.UploadBytesPerSec > maxVal) maxVal = s.UploadBytesPerSec;
        }
        maxVal = (long)(maxVal * 1.15);

        PeakLabel.Text = ByteFormatHelper.FormatSpeed(maxVal);
        MidLabel.Text = ByteFormatHelper.FormatSpeed(maxVal / 2);

        if (_samples.Count == 0) return;

        var useSmooth = MotionHelper.IsEnabled;

        DrawSeries(
            _samples.Select(s => s.DownloadBytesPerSec).ToList(),
            maxVal, w, topPad, drawH,
            DownloadStrokeBrush,
            DownloadFillBrush,
            useSmooth);

        DrawSeries(
            _samples.Select(s => s.UploadBytesPerSec).ToList(),
            maxVal, w, topPad, drawH,
            UploadStrokeBrush,
            UploadFillBrush,
            useSmooth);
    }

    private void DrawSeries(
        IList<long> values,
        long maxVal,
        double width,
        double topPad,
        double drawH,
        Brush strokeBrush,
        Brush fillBrush,
        bool smoothCurve)
    {
        var count = values.Count;
        var stepX = width / Math.Max(1, MaxSamples - 1);
        var startIdx = MaxSamples - count;

        var pts = new List<Point>(count);
        for (var i = 0; i < count; i++)
        {
            var x = (startIdx + i) * stepX;
            var ratio = Math.Clamp((double)values[i] / maxVal, 0.0, 1.0);
            var y = topPad + drawH * (1.0 - ratio);
            pts.Add(new Point(x, y));
        }

        if (pts.Count == 1)
        {
            pts.Insert(0, new Point(Math.Max(0, pts[0].X - stepX), pts[0].Y));
        }

        var bottomY = topPad + drawH;

        if (!smoothCurve || pts.Count < 3)
        {
            var polyPts = new PointCollection(pts) { new Point(pts[^1].X, bottomY), new Point(pts[0].X, bottomY) };
            ChartCanvas.Children.Add(new Polygon { Points = polyPts, Fill = fillBrush });
            ChartCanvas.Children.Add(new Polyline
            {
                Points = new PointCollection(pts),
                Stroke = strokeBrush,
                StrokeThickness = 2.0,
                StrokeLineJoin = PenLineJoin.Round
            });
            return;
        }

        var strokeSegs = BuildSmoothBezierSegments(pts, topPad, bottomY);
        var strokeFig = new PathFigure { StartPoint = pts[0], Segments = strokeSegs, IsClosed = false };
        ChartCanvas.Children.Add(new Path
        {
            Data = new PathGeometry(new[] { strokeFig }),
            Stroke = strokeBrush,
            StrokeThickness = 2.2,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round
        });

        var areaSegs = new PathSegmentCollection(strokeSegs)
        {
            new LineSegment(new Point(pts[^1].X, bottomY), false),
            new LineSegment(new Point(pts[0].X, bottomY), false)
        };
        var areaFig = new PathFigure { StartPoint = pts[0], Segments = areaSegs, IsClosed = true };
        ChartCanvas.Children.Add(new Path
        {
            Data = new PathGeometry(new[] { areaFig }),
            Fill = fillBrush
        });
    }

    private static PathSegmentCollection BuildSmoothBezierSegments(IList<Point> pts, double minY, double maxY)
    {
        var segs = new PathSegmentCollection();
        var bezierPts = new PointCollection();

        for (var i = 0; i < pts.Count - 1; i++)
        {
            var p0 = i == 0 ? pts[0] : pts[i - 1];
            var p1 = pts[i];
            var p2 = pts[i + 1];
            var p3 = i + 2 < pts.Count ? pts[i + 2] : pts[^1];

            var cp1 = new Point(
                p1.X + (p2.X - p0.X) / 6.0,
                Math.Clamp(p1.Y + (p2.Y - p0.Y) / 6.0, minY, maxY));
            var cp2 = new Point(
                p2.X - (p3.X - p1.X) / 6.0,
                Math.Clamp(p2.Y - (p3.Y - p1.Y) / 6.0, minY, maxY));

            bezierPts.Add(cp1);
            bezierPts.Add(cp2);
            bezierPts.Add(p2);
        }

        segs.Add(new PolyBezierSegment(bezierPts, true));
        return segs;
    }
}
