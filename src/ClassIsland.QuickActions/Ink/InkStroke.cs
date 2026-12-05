// ─── 笔迹数据与几何 ──────────────────────────────────────────────────────
// 一条笔迹 = 若干采样点（位置 + 线宽）。为了「增量绘制」，笔迹按 64 点切块，
// 每块一旦封口就把几何算一次并缓存住；只有最后一块（tail）会随落笔不断重建。
//
// 几何构建：把中心线往两侧各偏移 width/2 得到"左岸/右岸"两条折线，
// 再用「二次贝塞尔过中点」把它们平滑成闭合填充区域，两端补两个圆（圆头笔帽）。
// 这样得到的是变宽的实心笔迹，不是等宽描边 —— 这是希沃那种笔锋观感的关键。
//
// 为什么要分块：一条长笔画可能有几百个点，若每个新点都重建整条几何，就是 O(n²)；
// 分块后每块只算一次，当前块最多 64 点，重建成本恒定。

using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Media;

namespace ClassIsland.QuickActions.Ink;

internal sealed class InkChunk
{
    private readonly List<Point> _points = new();
    private readonly List<double> _widths = new();

    public StreamGeometry? Geometry { get; private set; }

    public int Count => _points.Count;

    public IReadOnlyList<Point> Points => _points;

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

    /// <summary>需要时再构建几何（懒算，避免落笔时无谓重建）。</summary>
    public StreamGeometry? GetGeometry()
    {
        if (Geometry is not null)
        {
            return Geometry;
        }

        if (_points.Count == 1)
        {
            return null; // 单点只要圆头，由调用方画圆
        }

        Geometry = Build(_points, _widths);
        return Geometry;
    }

    public void Draw(DrawingContext context, IBrush brush)
    {
        if (_points.Count == 1)
        {
            context.DrawEllipse(brush, null, _points[0], _widths[0] / 2, _widths[0] / 2);
            return;
        }

        var geometry = GetGeometry();
        if (geometry is not null)
        {
            context.DrawGeometry(brush, null, geometry);
        }

        // 圆头笔帽：两端各补一个圆，多边形本身不用做端盖。
        context.DrawEllipse(brush, null, _points[0], _widths[0] / 2, _widths[0] / 2);
        context.DrawEllipse(brush, null, _points[^1], _widths[^1] / 2, _widths[^1] / 2);
    }

    private static StreamGeometry Build(IReadOnlyList<Point> points, IReadOnlyList<double> widths)
    {
        var n = points.Count;
        var left = new Point[n];
        var right = new Point[n];

        for (var i = 0; i < n; i++)
        {
            // 切线方向用前后邻居估，端点退回相邻点，避免零向量。
            var prev = points[Math.Max(0, i - 1)];
            var next = points[Math.Min(n - 1, i + 1)];
            var dx = next.X - prev.X;
            var dy = next.Y - prev.Y;
            var length = Math.Sqrt(dx * dx + dy * dy);

            var normal = length < 1e-6
                ? new Vector(1, 0)
                : new Vector(-dy / length, dx / length);

            var half = widths[i] / 2;
            left[i] = points[i] + normal * half;
            right[i] = points[i] - normal * half;
        }

        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open())
        {
            ctx.BeginFigure(left[0], isFilled: true);

            // 左岸正向
            for (var i = 0; i < n - 1; i++)
            {
                ctx.QuadraticBezierTo(left[i], Mid(left[i], left[i + 1]));
            }

            ctx.LineTo(left[n - 1]);
            ctx.LineTo(right[n - 1]);

            // 右岸逆向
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
public sealed class InkStroke
{
    private const int ChunkSize = 64;
    private const double MinPointDistance = 1.2;

    private readonly List<InkChunk> _chunks = new();
    private InkChunk _tail = new();

    private InkStroke(Color color, double baseWidth, Point start, double width)
    {
        Color = color;
        BaseWidth = baseWidth;
        Brush = new SolidColorBrush(color);
        _tail.Add(start, width);
        _chunks.Add(_tail);
    }

    public Color Color { get; }

    public double BaseWidth { get; }

    public IBrush Brush { get; }

    public int PointCount { get; private set; } = 1;

    public double LastWidth { get; private set; }

    public Point LastPoint => _tail.Last;

    public static InkStroke Start(Color color, double baseWidth, Point point, double width)
        => new(color, baseWidth, point, width);

    /// <summary>追加一个采样点。返回 false 表示这个点被丢弃（距离上一次太近）。</summary>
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
            // 已满的块从此不再改动（几何被缓存），新块从上一块的末点接着画，避免接缝。
            var carryWidth = _tail.LastWidth;
            _tail = new InkChunk();
            _tail.Add(last, carryWidth);
            _chunks.Add(_tail);
        }

        _tail.Add(point, width);
        LastWidth = width;
        PointCount++;
        return true;
    }

    /// <summary>落笔结束：把尾块几何算一次并缓存。</summary>
    public void Finish()
    {
        for (var i = 0; i < _chunks.Count; i++)
        {
            _chunks[i].GetGeometry();
        }
    }

    public void Draw(DrawingContext context)
    {
        for (var i = 0; i < _chunks.Count; i++)
        {
            _chunks[i].Draw(context, Brush);
        }
    }

    /// <summary>
    /// 点是否命中这条笔迹。容差 = 橡皮半径 + 半线宽。
    /// 逐段算距离（不是只看块端点），否则曲线段会漏擦。
    /// </summary>
    public bool HitTest(Point point, double radius)
    {
        var tolerance = radius + BaseWidth / 2;

        for (var c = 0; c < _chunks.Count; c++)
        {
            var points = _chunks[c].Points;
            if (points.Count == 1)
            {
                if (DistanceToPoint(point, points[0]) <= tolerance)
                {
                    return true;
                }

                continue;
            }

            for (var i = 1; i < points.Count; i++)
            {
                if (DistanceToSegment(point, points[i - 1], points[i]) <= tolerance)
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>笔迹是否与给定矩形有交集（粗筛用，减少逐段计算）。</summary>
    public Rect GetBounds()
    {
        var minX = double.MaxValue;
        var minY = double.MaxValue;
        var maxX = double.MinValue;
        var maxY = double.MinValue;
        var maxWidth = BaseWidth;

        foreach (var chunk in _chunks)
        {
            foreach (var p in chunk.Points)
            {
                minX = Math.Min(minX, p.X);
                minY = Math.Min(minY, p.Y);
                maxX = Math.Max(maxX, p.X);
                maxY = Math.Max(maxY, p.Y);
            }
        }

        if (minX > maxX)
        {
            return default;
        }

        var pad = maxWidth;
        return new Rect(minX - pad, minY - pad, maxX - minX + pad * 2, maxY - minY + pad * 2);
    }

    private static double DistanceToPoint(Point a, Point b)
    {
        var dx = a.X - b.X;
        var dy = a.Y - b.Y;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    private static double DistanceToSegment(Point p, Point a, Point b)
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
