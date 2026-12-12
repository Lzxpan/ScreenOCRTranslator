using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Windows.Forms;

namespace ScreenOCRTranslator.DetectionTraining;

// 2026-11-17 Steve Peng：把原 WPF 標註畫布轉接到 WinForms，儲存座標仍使用原圖像素。
internal sealed class AnnotationCanvas : ScrollableControl
{
    private Bitmap bitmap;
    private TrainingImage item;
    private readonly List<Point> quad = [];
    private readonly Stack<List<TrainingRegion>> undo = new(), redo = new();
    private Point? dragStart, dragEnd;
    private int selected = -1, corner = -1, zoom = 1;
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal string Mode { get; set; } = "矩形";
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal string Role { get; set; } = "text";
    internal event Action Changed;

    internal AnnotationCanvas()
    {
        DoubleBuffered = true;
        AutoScroll = true;
        BackColor = Color.FromArgb(32, 35, 41);
        Dock = DockStyle.Fill;
    }

    internal void ShowImage(TrainingImage current, Bitmap pixels)
    {
        bitmap?.Dispose();
        bitmap = pixels;
        item = current;
        quad.Clear(); undo.Clear(); redo.Clear();
        selected = -1; dragStart = dragEnd = null;
        AutoScrollPosition = Point.Empty;
        Fit();
    }

    private float ScaleFactor => bitmap == null ? 1 : zoom * Math.Min(
        Math.Max(1, ClientSize.Width - 20) / (float)bitmap.Width, Math.Max(1, ClientSize.Height - 20) / (float)bitmap.Height);

    private RectangleF ImageBounds => bitmap == null ? RectangleF.Empty : new RectangleF(
        Math.Max(0, (ClientSize.Width - bitmap.Width * ScaleFactor) / 2) + AutoScrollPosition.X,
        Math.Max(0, (ClientSize.Height - bitmap.Height * ScaleFactor) / 2) + AutoScrollPosition.Y,
        bitmap.Width * ScaleFactor, bitmap.Height * ScaleFactor);

    internal void Zoom(int delta)
    {
        zoom = Math.Clamp(zoom + delta, 1, 5);
        Fit();
    }

    private void Fit()
    {
        if (!IsHandleCreated) { Invalidate(); return; }
        AutoScrollMinSize = bitmap == null ? Size.Empty : new Size((int)(bitmap.Width * ScaleFactor), (int)(bitmap.Height * ScaleFactor));
        Invalidate();
    }

    protected override void OnResize(EventArgs e) { base.OnResize(e); Fit(); }
    protected override void OnScroll(ScrollEventArgs se) { base.OnScroll(se); Invalidate(); }

    private PointF ToView(Point point) => new(ImageBounds.X + ScaleFactor * point.X, ImageBounds.Y + ScaleFactor * point.Y);
    private Point ToPixel(Point point) => new(
        Math.Clamp((int)Math.Round((point.X - ImageBounds.X) / ScaleFactor), 0, bitmap.Width - 1),
        Math.Clamp((int)Math.Round((point.Y - ImageBounds.Y) / ScaleFactor), 0, bitmap.Height - 1));

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        if (bitmap == null) return;
        e.Graphics.InterpolationMode = InterpolationMode.NearestNeighbor;
        e.Graphics.DrawImage(bitmap, ImageBounds);
        for (int i = 0; i < item.Regions.Count; i++)
        {
            var region = item.Regions[i];
            Point[] polygon = i == selected && Mode == "選取／調整" ? Adjusted(region) : Points(region);
            Color color = region.Role == "guard" ? Color.Orange : region.Role == "ignore" ? Color.Gray : Color.SpringGreen;
            using var pen = new Pen(color, i == selected ? 3 : 2);
            var view = polygon.Select(ToView).ToArray();
            e.Graphics.DrawPolygon(pen, view);
            if (i == selected)
                foreach (var point in view) e.Graphics.FillRectangle(Brushes.White, point.X - 3, point.Y - 3, 6, 6);
        }
        if (quad.Count > 0)
        {
            var view = quad.Select(ToView).ToArray();
            if (view.Length > 1) e.Graphics.DrawLines(Pens.Yellow, view);
            foreach (var point in view) e.Graphics.FillEllipse(Brushes.Yellow, point.X - 3, point.Y - 3, 6, 6);
        }
        if (Mode == "矩形" && dragStart is { } start && dragEnd is { } end)
            e.Graphics.DrawPolygon(Pens.Yellow, RectanglePoints(start, end).Select(ToView).ToArray());
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left || bitmap == null || !ImageBounds.Contains(e.Location)) return;
        Point pixel = ToPixel(e.Location);
        if (Mode == "四邊形")
        {
            quad.Add(pixel);
            if (quad.Count == 4) { Add(quad.ToArray()); quad.Clear(); }
            Invalidate();
            return;
        }

        quad.Clear();
        if (Mode == "選取／調整")
        {
            selected = -1;
            for (int index = item.Regions.Count - 1; index >= 0; --index)
            {
                var points = Points(item.Regions[index]).Select(ToView).ToArray();
                corner = Array.FindIndex(points, point => Math.Abs(point.X - e.X) <= 8 && Math.Abs(point.Y - e.Y) <= 8);
                using var path = new GraphicsPath();
                path.AddPolygon(points);
                if (corner < 0 && !path.IsVisible(e.Location)) continue;
                selected = index;
                break;
            }
            if (selected < 0) { Invalidate(); return; }
        }
        dragStart = dragEnd = pixel;
        Capture = true;
        Invalidate();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!dragStart.HasValue) return;
        dragEnd = ToPixel(e.Location);
        Invalidate();
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button != MouseButtons.Left || dragStart is not { } start) return;
        dragEnd = ToPixel(e.Location);
        if (Mode == "矩形") Add(RectanglePoints(start, dragEnd.Value));
        if (Mode == "選取／調整" && selected >= 0 && start != dragEnd)
        {
            var original = item.Regions[selected];
            var updated = original with { Points = Arrays(Adjusted(original)) };
            if (TrainingProject.ValidRegion(updated, item.Width, item.Height)) Record(() => item.Regions[selected] = updated);
        }
        dragStart = dragEnd = null;
        Capture = false;
        Invalidate();
    }

    private Point[] Adjusted(TrainingRegion region)
    {
        var points = Points(region);
        if (dragStart is not { } start || dragEnd is not { } end) return points;
        if (corner >= 0) points[corner] = end;
        else
        {
            int dx = Math.Clamp(end.X - start.X, -points.Min(p => p.X), bitmap.Width - 1 - points.Max(p => p.X));
            int dy = Math.Clamp(end.Y - start.Y, -points.Min(p => p.Y), bitmap.Height - 1 - points.Max(p => p.Y));
            for (int i = 0; i < points.Length; i++) points[i].Offset(dx, dy);
        }
        return points;
    }

    private static Point[] Points(TrainingRegion region) => region.Points.Select(p => new Point(p[0], p[1])).ToArray();
    private static int[][] Arrays(Point[] points) => points.Select(p => new[] { p.X, p.Y }).ToArray();
    private static Point[] RectanglePoints(Point a, Point b) => [a, new Point(b.X, a.Y), b, new Point(a.X, b.Y)];

    private void Add(Point[] points)
    {
        var region = new TrainingRegion(Role, "", Arrays(points));
        if (!TrainingProject.ValidRegion(region, item.Width, item.Height)) return;
        Record(() => item.Regions.Add(region));
        selected = item.Regions.Count - 1;
    }

    internal void Replace(List<TrainingRegion> regions) { selected = -1; Record(() => item.Regions = regions); }
    internal void DeleteSelection()
    {
        if (selected < 0 || item == null || selected >= item.Regions.Count) return;
        Record(() => item.Regions.RemoveAt(selected));
        selected = -1;
    }

    private void Record(Action change)
    {
        undo.Push([.. item.Regions]);
        redo.Clear();
        change();
        Changed?.Invoke();
        Invalidate();
    }

    internal void Undo(bool forward)
    {
        var from = forward ? redo : undo;
        var to = forward ? undo : redo;
        if (!from.TryPop(out var previous)) return;
        to.Push(item.Regions);
        item.Regions = [.. previous];
        selected = -1;
        Changed?.Invoke();
        Invalidate();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) bitmap?.Dispose();
        base.Dispose(disposing);
    }
}
