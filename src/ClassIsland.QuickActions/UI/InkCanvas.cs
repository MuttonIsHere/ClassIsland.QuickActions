// ─── 画布控件：笔迹集合 + 实时笔 + 橡皮 ───────────────────────────────────
// 性能设计（对应「禁止高频全量重绘」这条红线）：
//   · 笔迹几何**按块缓存**（InkChunk 封口后几何只算一次），每帧只是把缓存的
//     StreamGeometry 画一遍，不重新三角化、不重新分配；
//   · 落笔过程中只有「尾块」几何会重建，最多 64 个点；
//   · 采样点做了 1.2px 去抖，避免触摸屏高频抖动把点数刷爆。
//
// 这个控件不做任何窗口/穿透相关的事，只负责画；穿透由 WhiteboardWindow 用
// WS_EX_TRANSPARENT 控制。

using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using ClassIsland.QuickActions.Ink;

namespace ClassIsland.QuickActions.UI;

public enum InkTool
{
    Pen,
    Eraser,
    SlideEraser,
}

public sealed class InkCanvas : Control
{
    public const double EraserRadius = 16;

    private readonly List<InkStroke> _strokes = new();
    private readonly List<Point> _eraseTrail = new();
    private readonly Pen _eraserPen = new(new SolidColorBrush(Color.FromArgb(200, 255, 196, 107)), 1.6);

    private InkStroke? _live;
    private InkTool _tool = InkTool.Pen;
    private Color _color = Color.Parse("#FF3B30");
    private int _widthLevel = 1;

    private double _lastTimestamp;
    private double _smoothedWidth;
    private Point _cursor;
    private bool _cursorVisible;

    /// <summary>笔迹数量（状态栏/诊断用）。</summary>
    public int StrokeCount => _strokes.Count;

    /// <summary>落笔开始 / 结束、笔迹被擦除或清空时触发。</summary>
    public event Action? StrokesChanged;

    public InkTool Tool => _tool;

    public Color Color => _color;

    public int WidthLevel => _widthLevel;

    public double BaseWidth => InkWidth.BaseWidthFor(_widthLevel);

    public void SetTool(InkTool tool)
    {
        _tool = tool;
        if (tool == InkTool.Pen)
        {
            _eraseTrail.Clear();
        }

        InvalidateVisual();
    }

    public void SetColor(Color color)
    {
        _color = color;
        InvalidateVisual();
    }

    public void SetWidthLevel(int level)
    {
        _widthLevel = Math.Clamp(level, 0, 2);
        InvalidateVisual();
    }

    // ── 落笔 ──────────────────────────────────────────────────────────────

    public void BeginStroke(Point point, double pressure, double timestampMs)
    {
        var width = InkWidth.Compute(BaseWidth, 0, pressure);
        _smoothedWidth = width;
        _lastTimestamp = timestampMs;
        _live = InkStroke.Start(_color, BaseWidth, point, width);
        InvalidateVisual();
    }

    public void ExtendStroke(Point point, double pressure, double timestampMs)
    {
        if (_live is null)
        {
            return;
        }

        var dt = Math.Max(1, timestampMs - _lastTimestamp);
        var last = _live.LastPoint;
        var dx = point.X - last.X;
        var dy = point.Y - last.Y;
        var distance = Math.Sqrt(dx * dx + dy * dy);

        // 速度：像素/毫秒
        var speed = distance / dt;
        var target = InkWidth.Compute(BaseWidth, speed, pressure);

        // 一阶低通：避免线宽随抖动跳变
        _smoothedWidth += (target - _smoothedWidth) * 0.35;

        if (_live.AddPoint(point, _smoothedWidth))
        {
            _lastTimestamp = timestampMs;
            InvalidateVisual();
        }
    }

    public void EndStroke()
    {
        if (_live is null)
        {
            return;
        }

        _live.Finish();
        _strokes.Add(_live);
        _live = null;
        StrokesChanged?.Invoke();
        InvalidateVisual();
    }

    // ── 橡皮 ──────────────────────────────────────────────────────────────

    /// <summary>擦掉命中的笔迹，返回被擦掉的条数。</summary>
    public int EraseAt(Point point)
    {
        var removed = 0;
        for (var i = _strokes.Count - 1; i >= 0; i--)
        {
            if (_strokes[i].HitTest(point, EraserRadius))
            {
                _strokes.RemoveAt(i);
                removed++;
            }
        }

        if (removed > 0)
        {
            StrokesChanged?.Invoke();
            InvalidateVisual();
        }

        return removed;
    }

    /// <summary>滑动擦除：沿上一点到当前点这一小段扫过的笔迹整条删除。</summary>
    public int EraseAlong(Point from, Point to)
    {
        var removed = 0;
        for (var i = _strokes.Count - 1; i >= 0; i--)
        {
            var stroke = _strokes[i];
            if (stroke.HitTest(from, EraserRadius) || stroke.HitTest(to, EraserRadius) || stroke.HitTest(Mid(from, to), EraserRadius))
            {
                _strokes.RemoveAt(i);
                removed++;
            }
        }

        if (removed > 0)
        {
            StrokesChanged?.Invoke();
            InvalidateVisual();
        }

        return removed;
    }

    public void Clear()
    {
        if (_strokes.Count == 0 && _live is null)
        {
            return;
        }

        _strokes.Clear();
        _live = null;
        StrokesChanged?.Invoke();
        InvalidateVisual();
    }

    public void UpdateCursor(Point point, bool visible)
    {
        _cursor = point;
        _cursorVisible = visible;
        if (_tool != InkTool.Pen)
        {
            InvalidateVisual();
        }
    }

    // ── 渲染 ──────────────────────────────────────────────────────────────

    public override void Render(DrawingContext context)
    {
        for (var i = 0; i < _strokes.Count; i++)
        {
            _strokes[i].Draw(context);
        }

        _live?.Draw(context);

        if (_tool != InkTool.Pen && _cursorVisible)
        {
            context.DrawEllipse(null, _eraserPen, _cursor, EraserRadius, EraserRadius);
        }
    }

    /// <summary>
    /// 自检用：不经过指针事件，直接喂一条按速度生成的点序列。
    /// 点间距随速度变化，用来验证"快细慢粗"。
    /// </summary>
    public void FeedSyntheticStroke(IReadOnlyList<Point> points, IReadOnlyList<double> timestamps, double pressure = 0.5)
    {
        if (points.Count == 0)
        {
            return;
        }

        BeginStroke(points[0], pressure, timestamps[0]);
        for (var i = 1; i < points.Count; i++)
        {
            ExtendStroke(points[i], pressure, timestamps[i]);
        }

        EndStroke();
    }

    private static Point Mid(Point a, Point b) => new((a.X + b.X) / 2, (a.Y + b.Y) / 2);
}
