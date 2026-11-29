using System;
using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace AngleMonitorWPF.Realtime
{
    // The live plot is one WPF drawing, independent of the historical LiveCharts
    // series. Each contiguous span has its own fill and bounded Bézier stroke.
    public sealed class RealtimeAnglePlot : FrameworkElement
    {
        private static readonly Pen Wave = MakePen("#2563EB", 3);
        private static readonly Brush Area = MakeBrush("#332563EB");
        private static readonly Brush Label = MakeBrush("#6B7280");
        private static readonly Pen GridLine = MakePen("#E5E7EB", 1);
        private static readonly Pen Upper = MakePen("#F97316", 1.5, true);
        private static readonly Pen Lower = MakePen("#10B981", 1.5, true);
        private static readonly Typeface Typeface = new Typeface("Segoe UI");
        private static readonly string[] Labels = { "0", "20", "40", "60", "80", "100", "120", "140" };
        private readonly double[] displayAngles = new double[TrainingCapture.Capacity];
        private readonly double[] slopes = new double[TrainingCapture.Capacity];
        private PlotSample[] samples;
        private int count;
        private double end, upper, lower;
        private long renderStart = Stopwatch.GetTimestamp();
        private int renders;
        private DrawingGroup axisDrawing;
        private Rect previousBounds;
        private double previousUpper, previousLower, previousDpi;
        private double lastRenderRate;
        internal double RenderRate => TrainingCapture.Seconds(Stopwatch.GetTimestamp() - renderStart) > 6
            ? 0 : lastRenderRate;

        internal void Present(PlotSample[] data, int size, double windowEnd, double top, double bottom)
        {
            samples = data;
            count = size;
            end = windowEnd;
            upper = top;
            lower = bottom;
            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext dc)
        {
            base.OnRender(dc);
            if (ActualWidth <= 66 || ActualHeight <= 36) return;
            long now = Stopwatch.GetTimestamp();
            double interval = TrainingCapture.Seconds(now - renderStart);
            if (interval >= 5)
            {
                lastRenderRate = renders / interval;
                renderStart = now;
                renders = 0;
            }
            renders++;
            var bounds = new Rect(45, 10, ActualWidth - 56, ActualHeight - 33);
            double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            if (axisDrawing == null || bounds != previousBounds || upper != previousUpper ||
                lower != previousLower || dpi != previousDpi)
            {
                axisDrawing = DrawAxes(bounds, dpi);
                previousBounds = bounds;
                previousUpper = upper;
                previousLower = lower;
                previousDpi = dpi;
            }
            dc.DrawDrawing(axisDrawing);
            dc.PushClip(new RectangleGeometry(bounds));
            if (count > 0)
            {
                LiveAngleDisplay.PrepareCurve(samples, count, displayAngles, slopes);
                var fill = new StreamGeometry();
                var stroke = new StreamGeometry();
                using (var area = fill.Open())
                using (var line = stroke.Open())
                {
                    bool drawing = false;
                    Point point = default(Point);
                    for (int i = 0; i < count; i++)
                    {
                        var sample = samples[i].Data;
                        if (sample.Time < end - 10) continue;
                        if (sample.Discontinuity && drawing)
                        {
                            area.LineTo(new Point(point.X, bounds.Bottom), false, false);
                            drawing = false;
                        }
                        var next = new Point(bounds.Right - (end - sample.Time) * bounds.Width / 10,
                            Y(bounds, displayAngles[i]));
                        if (!drawing)
                        {
                            area.BeginFigure(new Point(next.X, bounds.Bottom), true, true);
                            area.LineTo(next, false, false);
                            line.BeginFigure(next, false, false);
                            drawing = true;
                        }
                        else
                        {
                            double third = (sample.Time - samples[i - 1].Data.Time) / 3;
                            double thirdWidth = (next.X - point.X) / 3;
                            var first = new Point(point.X + thirdWidth,
                                Y(bounds, displayAngles[i - 1] + slopes[i - 1] * third));
                            var second = new Point(next.X - thirdWidth,
                                Y(bounds, displayAngles[i] - slopes[i] * third));
                            area.BezierTo(first, second, next, false, true);
                            line.BezierTo(first, second, next, true, true);
                        }
                        point = next;
                    }
                    if (drawing) area.LineTo(new Point(point.X, bounds.Bottom), false, false);
                }
                dc.DrawGeometry(Area, null, fill);
                dc.DrawGeometry(null, Wave, stroke);
            }
            dc.Pop();
        }

        private DrawingGroup DrawAxes(Rect bounds, double dpi)
        {
            var drawing = new DrawingGroup();
            using (var dc = drawing.Open())
            {
                for (int i = 0; i < Labels.Length; i++)
                {
                    double y = Y(bounds, i * 20);
                    dc.DrawLine(GridLine, new Point(bounds.Left, y), new Point(bounds.Right, y));
                    DrawLabel(dc, Labels[i], new Point(15, y - 8), dpi);
                }
                DrawLabel(dc, "°", new Point(2, 0), dpi);
                DrawLabel(dc, "Thời gian (10 giây)", new Point(bounds.Left + bounds.Width / 2 - 45, bounds.Bottom + 4), dpi);
                dc.PushClip(new RectangleGeometry(bounds));
                DrawThreshold(dc, bounds, upper, Upper);
                DrawThreshold(dc, bounds, lower, Lower);
                dc.Pop();
            }
            drawing.Freeze();
            return drawing;
        }

        private static void DrawLabel(DrawingContext dc, string label, Point at, double dpi)
        {
            dc.DrawText(new FormattedText(label, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                Typeface, 11, Label, dpi), at);
        }

        private static void DrawThreshold(DrawingContext dc, Rect bounds, double value, Pen pen)
        {
            double y = Y(bounds, value);
            dc.DrawLine(pen, new Point(bounds.Left, y), new Point(bounds.Right, y));
        }

        private static double Y(Rect bounds, double angle) => bounds.Bottom - angle * bounds.Height / 140;

        private static Brush MakeBrush(string color)
        {
            var brush = (Brush)new BrushConverter().ConvertFromString(color);
            brush.Freeze();
            return brush;
        }

        private static Pen MakePen(string color, double width, bool dashed = false)
        {
            var pen = new Pen(MakeBrush(color), width);
            if (dashed) pen.DashStyle = DashStyles.Dash;
            pen.Freeze();
            return pen;
        }
    }
}
