// ─── 笔迹 / 图形数据与几何 ────────────────────────────────────────────────
// 一条笔迹 = 若干采样点（位置 + 线宽）。为了「增量绘制」，笔迹按 64 点切块，
// 每块一旦封口就把几何算一次并缓存住；只有最后一块（tail）会随落笔不断重建。
//
// 几何构建：把中心线往两侧各偏移 width/2 得到"左岸/右岸"两条折线，
// 再用「二次贝塞尔过中点」把它们平滑成闭合填充区域，两端补两个圆（圆头笔帽）。
// 这样得到的是变宽的实心笔迹，不是等宽描边 —— 这是希沃那种笔锋观感的关键。

using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Media;
using ClassIsland.QuickActions.UI;

namespace ClassIsland.QuickActions.Ink;

/// <summary>画布上可以被画、被擦、被撤销的东西（笔迹或几何图形）。</summary>
public interface IInkItem
{
    void Draw(DrawingContext context);

    bool HitTest(Point point, double radius);
}

internal sealed class InkChunk
{
    private readonly List<Point> _points = new();
    private readonly List<double> _widths = new();

    public StreamGeometry? Geometry { get; private set; }

    private bool _geoStart;
    private bool _geoEnd;
    private bool _built;

    public int Count => _points.Count;

    public IReadOnlyList<Point> Points => _points;

    public IReadOnlyList<double> Widths => _widths;

    public Point First => _points[0];

    public Point Last => _points[^1];

    public double FirstWidth => _widths[0];

    public double LastWidth => _widths[^1];

    public void Add(Point point, double width)
    {
        _points.Add(point);
        _widths.Add(width);
        Geometry = null;
    }

    public StreamGeometry? GetGeometry(bool taperStart = false, bool taperEnd = false)
    {
        if (_built && Geometry is not null && _geoStart == taperStart && _geoEnd == taperEnd)
        {
            return Geometry;
        }

        if (_points.Count == 1)
        {
            return null;
        }

        _geoStart = taperStart;
        _geoEnd = taperEnd;
        _built = true;
        Geometry = Build(_points, _widths, taperStart, taperEnd);
        return Geometry;
    }

    public void Draw(DrawingContext context, IBrush brush, IPen? edgePen = null,
        bool taperStart = false, bool taperEnd = false)
    {
        var w0 = _widths[0] * (taperStart ? TaperStartFactor : 1.0);
        var wN = _widths[^1] * (taperEnd ? TaperEndFactor : 1.0);

        if (_points.Count == 1)
        {
            if (edgePen is not null)
            {
                context.DrawEllipse(null, edgePen, _points[0], _widths[0] / 2 + 0.6, _widths[0] / 2 + 0.6);
            }

            context.DrawEllipse(brush, null, _points[0], _widths[0] / 2, _widths[0] / 2);
            return;
        }

        var geometry = GetGeometry(taperStart, taperEnd);
        if (geometry is not null)
        {
            // 粉笔：先描一圈淡灰边，再盖近白主线 —— 白底可见、黑底也有质感。
            if (edgePen is not null)
            {
                context.DrawGeometry(null, edgePen, geometry);
            }

            context.DrawGeometry(brush, null, geometry);
        }

        if (edgePen is not null)
        {
            context.DrawEllipse(null, edgePen, _points[0], w0 / 2 + 0.6, w0 / 2 + 0.6);
            context.DrawEllipse(null, edgePen, _points[^1], wN / 2 + 0.6, wN / 2 + 0.6);
        }

        context.DrawEllipse(brush, null, _points[0], w0 / 2, w0 / 2);
        context.DrawEllipse(brush, null, _points[^1], wN / 2, wN / 2);
    }

    /// <summary>起笔/收笔收锋的比例（希沃式笔锋）。</summary>
    private const double TaperStartFactor = 0.34;
    private const double TaperEndFactor = 0.28;

    /// <summary>收锋长度（DIP）：从端点往里多少像素逐渐恢复全宽。</summary>
    private const double TaperLength = 11.0;

    private static StreamGeometry Build(IReadOnlyList<Point> points, IReadOnlyList<double> widths,
        bool taperStart, bool taperEnd)
    {
        var n = points.Count;
        var left = new Point[n];
        var right = new Point[n];

        // ── 收锋：按累计弧长把首尾两段压细（三次平滑，不是线性生硬）──
        double[]? effectiveWidths = null;
        if (n > 1 && (taperStart || taperEnd))
        {
            var cum = new double[n];
            for (var i = 1; i < n; i++)
            {
                cum[i] = cum[i - 1] + Math.Sqrt(
                    Math.Pow(points[i].X - points[i - 1].X, 2) + Math.Pow(points[i].Y - points[i - 1].Y, 2));
            }

            var total = cum[n - 1];
            effectiveWidths = new double[n];
            for (var i = 0; i < n; i++)
            {
                var factor = 1.0;
                if (taperStart)
                {
                    var t = Math.Clamp(cum[i] / TaperLength, 0, 1);
                    factor = Math.Min(factor, TaperStartFactor + (1 - TaperStartFactor) * (t * t * (3 - 2 * t)));
                }

                if (taperEnd)
                {
                    var t = Math.Clamp((total - cum[i]) / TaperLength, 0, 1);
                    factor = Math.Min(factor, TaperEndFactor + (1 - TaperEndFactor) * (t * t * (3 - 2 * t)));
                }

                effectiveWidths[i] = widths[i] * factor;
            }
        }

        for (var i = 0; i < n; i++)
        {
            var prev = points[Math.Max(0, i - 1)];
            var next = points[Math.Min(n - 1, i + 1)];
            var dx = next.X - prev.X;
            var dy = next.Y - prev.Y;
            var length = Math.Sqrt(dx * dx + dy * dy);

            var normal = length < 1e-6
                ? new Vector(1, 0)
                : new Vector(-dy / length, dx / length);

            var half = (effectiveWidths?[i] ?? widths[i]) / 2;
            left[i] = points[i] + normal * half;
            right[i] = points[i] - normal * half;
        }

        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open())
        {
            // 关键（白洞 Bug）：自相交/回折的变宽多边形必须用 NonZero。
            // 默认 EvenOdd 会把「线条重叠/绕回来」的重叠区挖成空洞 → 白底上看起来就是
            // 重叠部分错误地变成白色。NonZero 下重叠仍算「在内部」，实心不变。
            ctx.SetFillRule(FillRule.NonZero);

            ctx.BeginFigure(left[0], isFilled: true);
            for (var i = 0; i < n - 1; i++)
            {
                ctx.QuadraticBezierTo(left[i], Mid(left[i], left[i + 1]));
            }

            ctx.LineTo(left[n - 1]);
            ctx.LineTo(right[n - 1]);

            for (var i = n - 1; i > 0; i--)
            {
                ctx.QuadraticBezierTo(right[i], Mid(right[i], right[i - 1]));
            }

            ctx.LineTo(right[0]);
            ctx.EndFigure(true);
        }

        return geometry;
    }

    private static Point Mid(Point a, Point b) => new((a.X + b.X) / 2, (a.Y + b.Y) / 2);
}

/// <summary>一条完整笔迹：颜色 + 分块点集 + 命中测试。</summary>
public sealed class InkStroke : IInkItem
{
    private const int ChunkSize = 64;
    private const double MinPointDistance = 1.2;

    private readonly List<InkChunk> _chunks = new();
    private InkChunk _tail = new();

    private InkStroke(Color color, double baseWidth, Point start, double width, InkStyle style)
    {
        Color = color;
        BaseWidth = baseWidth;
        Style = style;
        Brush = new SolidColorBrush(color);
        _tail.Add(start, width);
        _chunks.Add(_tail);
    }

    public Color Color { get; }

    public double BaseWidth { get; }

    public InkStyle Style { get; }

    public IBrush Brush { get; }

    /// <summary>粉笔描边笔：淡冷灰，只露 0.6px，刚好勾出粉笔的粗糙轮廓。</summary>
    private static readonly IPen ChalkEdgePen =
        new Pen(new SolidColorBrush(Color.FromArgb(95, 40, 48, 60)), 1.2, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);

    public int PointCount { get; private set; } = 1;

    public Point LastPoint => _tail.Last;

    public static InkStroke Start(Color color, double baseWidth, Point point, double width, InkStyle style = InkStyle.Normal)
        => new(color, baseWidth, point, width, style);

    public bool AddPoint(Point point, double width)
    {
        var last = _tail.Last;
        var dx = point.X - last.X;
        var dy = point.Y - last.Y;
        if (dx * dx + dy * dy < MinPointDistance * MinPointDistance)
        {
            return false;
        }

        if (_tail.Count >= ChunkSize)
        {
            var carryWidth = _tail.LastWidth;
            _tail = new InkChunk();
            _tail.Add(last, carryWidth);
            _chunks.Add(_tail);
        }

        _tail.Add(point, width);
        PointCount++;
        return true;
    }

    public void Finish()
    {
        for (var i = 0; i < _chunks.Count; i++)
        {
            _chunks[i].GetGeometry();
        }
    }

    public void Draw(DrawingContext context)
    {
        var last = _chunks.Count - 1;
        if (Style == InkStyle.Chalk)
        {
            for (var i = 0; i < _chunks.Count; i++)
            {
                _chunks[i].Draw(context, Brush, ChalkEdgePen, taperStart: i == 0, taperEnd: i == last);
            }

            return;
        }

        for (var i = 0; i < _chunks.Count; i++)
        {
            _chunks[i].Draw(context, Brush, null, taperStart: i == 0, taperEnd: i == last);
        }
    }

    /// <summary>
    /// 扁平化采样点（局部擦除用）。块之间本来有个重复的衔接点，这里去重后再返回。
    /// </summary>
    public List<(Point Point, double Width)> GetSamples()
    {
        var samples = new List<(Point Point, double Width)>(PointCount);
        foreach (var chunk in _chunks)
        {
            for (var i = 0; i < chunk.Count; i++)
            {
                var p = chunk.Points[i];
                var w = chunk.Widths[i];
                if (samples.Count > 0)
                {
                    var last = samples[^1].Point;
                    if (Math.Abs(last.X - p.X) < 0.01 && Math.Abs(last.Y - p.Y) < 0.01)
                    {
                        continue;   // 块间衔接的重复点
                    }
                }

                samples.Add((p, w));
            }
        }

        return samples;
    }

    /// <summary>局部擦除后把剩余的一段采样点重建为一条完整笔迹（保留颜色/笔型/基础宽度）。</summary>
    public static InkStroke? FromSamples(Color color, double baseWidth, InkStyle style,
        IReadOnlyList<(Point Point, double Width)> samples)
    {
        if (samples.Count == 0)
        {
            return null;
        }

        var stroke = new InkStroke(color, baseWidth, samples[0].Point, samples[0].Width, style);
        for (var i = 1; i < samples.Count; i++)
        {
            stroke.AppendRaw(samples[i].Point, samples[i].Width);
        }

        stroke.PointCount = samples.Count;
        stroke.Finish();
        return stroke;
    }

    private void AppendRaw(Point point, double width)
    {
        if (_tail.Count >= ChunkSize)
        {
            var carryWidth = _tail.LastWidth;
            var lastPoint = _tail.Last;
            _tail = new InkChunk();
            _tail.Add(lastPoint, carryWidth);
            _chunks.Add(_tail);
        }

        _tail.Add(point, width);
    }

    public bool HitTest(Point point, double radius)
    {
        var tolerance = radius + BaseWidth / 2;

        for (var c = 0; c < _chunks.Count; c++)
        {
            var points = _chunks[c].Points;
            if (points.Count == 1)
            {
                if (InkGeometry.DistanceToPoint(point, points[0]) <= tolerance)
                {
                    return true;
                }

                continue;
            }

            for (var i = 1; i < points.Count; i++)
            {
                if (InkGeometry.DistanceToSegment(point, points[i - 1], points[i]) <= tolerance)
                {
                    return true;
                }
            }
        }

        return false;
    }
}

/// <summary>几何图形（直线 / 矩形 / 椭圆），用等宽描边绘制。</summary>
public sealed class InkShape : IInkItem
{
    public InkShape(InkShapeKind kind, Point start, Point end, Color color, double width)
    {
        Kind = kind;
        Start = start;
        End = end;
        Color = color;
        Width = width;
        Pen = new Pen(new SolidColorBrush(color), width, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
    }

    public InkShapeKind Kind { get; }

    public Point Start { get; }

    public Point End { get; }

    public Color Color { get; }

    public double Width { get; }

    public IPen Pen { get; }

    public void Draw(DrawingContext context)
    {
        switch (Kind)
        {
            case InkShapeKind.Line:
                context.DrawLine(Pen, Start, End);
                break;

            case InkShapeKind.Rectangle:
                context.DrawRectangle(null, Pen, NormalizedRect());
                break;

            case InkShapeKind.Ellipse:
                var rect = NormalizedRect();
                context.DrawEllipse(null, Pen, rect.Center, rect.Width / 2, rect.Height / 2);
                break;
        }
    }

    public bool HitTest(Point point, double radius)
    {
        var tolerance = radius + Width / 2;
        switch (Kind)
        {
            case InkShapeKind.Line:
                return InkGeometry.DistanceToSegment(point, Start, End) <= tolerance;

            case InkShapeKind.Rectangle:
                var r = NormalizedRect();
                return InkGeometry.DistanceToSegment(point, r.TopLeft, r.TopRight) <= tolerance
                       || InkGeometry.DistanceToSegment(point, r.TopRight, r.BottomRight) <= tolerance
                       || InkGeometry.DistanceToSegment(point, r.BottomRight, r.BottomLeft) <= tolerance
                       || InkGeometry.DistanceToSegment(point, r.BottomLeft, r.TopLeft) <= tolerance;

            default:
                // 椭圆：沿圆周采样 48 段近似（擦除容差本来就大，不必解方程）
                var rect = NormalizedRect();
                var cx = rect.Center.X;
                var cy = rect.Center.Y;
                var rx = rect.Width / 2;
                var ry = rect.Height / 2;
                var previous = new Point(cx + rx, cy);
                for (var i = 1; i <= 48; i++)
                {
                    var angle = i * Math.PI * 2 / 48;
                    var current = new Point(cx + rx * Math.Cos(angle), cy + ry * Math.Sin(angle));
                    if (InkGeometry.DistanceToSegment(point, previous, current) <= tolerance)
                    {
                        return true;
                    }

                    previous = current;
                }

                return false;
        }
    }

    public Rect NormalizedRect()
    {
        var x = Math.Min(Start.X, End.X);
        var y = Math.Min(Start.Y, End.Y);
        return new Rect(x, y, Math.Abs(End.X - Start.X), Math.Abs(End.Y - Start.Y));
    }
}

public enum InkShapeKind
{
    Line,
    Rectangle,
    Ellipse,
}

internal static class InkGeometry
{
    public static double DistanceToPoint(Point a, Point b)
    {
        var dx = a.X - b.X;
        var dy = a.Y - b.Y;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    public static double DistanceToSegment(Point p, Point a, Point b)
    {
        var abx = b.X - a.X;
        var aby = b.Y - a.Y;
        var lengthSquared = abx * abx + aby * aby;
        if (lengthSquared < 1e-9)
        {
            return DistanceToPoint(p, a);
        }

        var t = ((p.X - a.X) * abx + (p.Y - a.Y) * aby) / lengthSquared;
        t = Math.Clamp(t, 0, 1);
        return DistanceToPoint(p, new Point(a.X + abx * t, a.Y + aby * t));
    }
}
