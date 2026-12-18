// ─── 画布控件：笔迹/图形集合 + 实时笔 + 橡皮 + 撤销重做 ───────────────────
// 性能设计（对应「禁止高频全量重绘」这条红线）：
//   · 笔迹几何按块缓存（InkChunk 封口后只算一次），每帧只画缓存好的 StreamGeometry；
//   · 落笔过程中只有「尾块」几何会重建，最多 64 个点；
//   · 采样点 1.2px 去抖 + 线宽一阶低通，避免触摸抖动把点数刷爆。
//
// v0.3.1 新增：
//   · 三种笔：普通 / 荧光笔（半透明加粗）/ 粉笔（纯白）；
//   · 撤销重做（新增、擦除、清空都可撤销）；
//   · 直线 / 矩形 / 椭圆，按住 Shift 约束为正方/正圆/45°。
//
// 这个控件不做任何窗口/穿透相关的事，只负责画；穿透由 WhiteboardWindow 控制。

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
    Line,
    Rectangle,
    Ellipse,
}

public enum InkStyle
{
    Normal,
    Highlighter,
    Chalk,
}

public sealed class InkCanvas : Control
{
    public const double EraserRadius = 24;

    private readonly List<IInkItem> _items = new();
    private readonly Stack<InkAction> _undo = new();
    private readonly Stack<InkAction> _redo = new();
    private readonly Pen _eraserPen = new(new SolidColorBrush(Color.FromArgb(200, 255, 196, 107)), 1.6);

    private InkStroke? _live;
    private InkShape? _preview;
    private Point _shapeStart;

    private InkTool _tool = InkTool.Pen;
    private InkStyle _style = InkStyle.Normal;
    private Color _color = Color.Parse("#FF3B30");
    private int _widthLevel = 1;

    private double _lastTimestamp;
    private double _smoothedWidth;
    private Point _cursor;
    private bool _cursorVisible;

    public int ItemCount => _items.Count;

    public event Action? StrokesChanged;

    public event Action? HistoryChanged;

    public InkTool Tool => _tool;

    public InkStyle Style => _style;

    public Color Color => _color;

    public int WidthLevel => _widthLevel;

    public bool CanUndo => _undo.Count > 0;

    public bool CanRedo => _redo.Count > 0;

    /// <summary>实际用于落笔的基础线宽（含笔型倍率）。</summary>
    public double EffectiveBaseWidth => InkWidth.BaseWidthFor(_widthLevel) * (_style switch
    {
        InkStyle.Highlighter => 2.6,
        InkStyle.Chalk => 1.15,
        _ => 1.0,
    });

    /// <summary>
    /// 实际用于落笔的颜色。整条笔迹只用一个纯色画刷，绝不逐点做颜色渐变插值。
    /// · 荧光笔半透明（透过它仍能看到下面的课件，alpha 168 在白色课件上也清晰）；
    /// · 粉笔用「近白 + 冷灰」(#EBF5F6F8)，并额外描一圈淡灰边（见 InkStroke.Draw），
    ///   否则纯白画在白底 PPT 上等于隐形 —— 这正是之前「粉笔没效果」的根因。
    /// </summary>
    public Color EffectiveColor => _style switch
    {
        InkStyle.Chalk => Color.FromArgb(235, 245, 246, 248),
        InkStyle.Highlighter => Color.FromArgb(168, _color.R, _color.G, _color.B),
        _ => Color.FromArgb(255, _color.R, _color.G, _color.B),
    };

    public void SetTool(InkTool tool)
    {
        _tool = tool;
        InvalidateVisual();
    }

    public void SetStyle(InkStyle style)
    {
        _style = style;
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
        var width = InkWidth.Compute(EffectiveBaseWidth, 0, pressure);
        _smoothedWidth = width;
        _lastTimestamp = timestampMs;
        _live = InkStroke.Start(EffectiveColor, EffectiveBaseWidth, point, width, _style);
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

        var speed = distance / dt;
        var target = InkWidth.Compute(EffectiveBaseWidth, speed, pressure);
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
        Commit(_live);
        _live = null;
        InvalidateVisual();
    }

    // ── 图形 ──────────────────────────────────────────────────────────────

    public void BeginShape(Point start)
    {
        _shapeStart = start;
        _preview = new InkShape(ShapeKindFor(_tool), start, start, EffectiveColor, Math.Max(1.5, EffectiveBaseWidth * 0.55));
        InvalidateVisual();
    }

    public void UpdateShape(Point end, bool constrain)
    {
        if (_preview is null)
        {
            return;
        }

        var constrained = constrain ? Constrain(_shapeStart, end, _preview.Kind) : end;
        _preview = new InkShape(_preview.Kind, _preview.Start, constrained, _preview.Color, _preview.Width);
        InvalidateVisual();
    }

    public void CommitShape()
    {
        if (_preview is null)
        {
            return;
        }

        var preview = _preview;
        _preview = null;

        var rect = preview.NormalizedRect();
        var tooSmall = preview.Kind == InkShapeKind.Line
            ? InkGeometry.DistanceToPoint(preview.Start, preview.End) < 6
            : rect.Width < 6 && rect.Height < 6;

        if (tooSmall)
        {
            InvalidateVisual();
            return;
        }

        Commit(preview);
        InvalidateVisual();
    }

    private static InkShapeKind ShapeKindFor(InkTool tool) => tool switch
    {
        InkTool.Rectangle => InkShapeKind.Rectangle,
        InkTool.Ellipse => InkShapeKind.Ellipse,
        _ => InkShapeKind.Line,
    };

    /// <summary>Shift 约束：直线吸到 45°，矩形/椭圆变正方/正圆。</summary>
    private static Point Constrain(Point start, Point end, InkShapeKind kind)
    {
        var dx = end.X - start.X;
        var dy = end.Y - start.Y;

        if (kind == InkShapeKind.Line)
        {
            var length = Math.Sqrt(dx * dx + dy * dy);
            var angle = Math.Atan2(dy, dx);
            var snapped = Math.Round(angle / (Math.PI / 4)) * (Math.PI / 4);
            return new Point(start.X + length * Math.Cos(snapped), start.Y + length * Math.Sin(snapped));
        }

        var side = Math.Max(Math.Abs(dx), Math.Abs(dy));
        return new Point(
            start.X + (dx < 0 ? -side : side),
            start.Y + (dy < 0 ? -side : side));
    }

    private void Commit(IInkItem item)
    {
        _items.Add(item);
        PushAction(
            undo: () => _items.Remove(item),
            redo: () => _items.Add(item));
        StrokesChanged?.Invoke();
    }

    // ── 橡皮（局部擦除：只擦掉笔迹里被橡皮扫过的点，剩余部分拆成新笔迹）──

    public int EraseAt(Point point)
        => EraseByProbes(new[] { point });

    /// <summary>
    /// 滑动擦除：沿「上一点 → 当前点」按不大于半径的步长逐点采样，
    /// 对每条笔迹逐点判断「到最近采样点的距离 ≤ 半径 + 该点半宽」→ 擦掉只擦到的那段；
    /// 没被扫到的连续段各自重建为一条新笔迹（希沃式局部橡皮，不再整条消失）。
    /// </summary>
    public int EraseAlong(Point from, Point to)
    {
        var dx = to.X - from.X;
        var dy = to.Y - from.Y;
        var distance = Math.Sqrt(dx * dx + dy * dy);
        var steps = Math.Max(1, (int)Math.Ceiling(distance / Math.Max(1, EraserRadius * 0.4)));

        var probes = new List<Point>(steps + 1);
        for (var s = 0; s <= steps; s++)
        {
            var t = (double)s / steps;
            probes.Add(new Point(from.X + dx * t, from.Y + dy * t));
        }

        return EraseByProbes(probes);
    }

    private int EraseByProbes(IReadOnlyList<Point> probes)
    {
        if (probes.Count == 0 || _items.Count == 0)
        {
            return 0;
        }

        var before = new List<IInkItem>(_items);
        var after = new List<IInkItem>(_items.Count);
        var touched = 0;

        for (var i = 0; i < _items.Count; i++)
        {
            var item = _items[i];
            if (item is InkStroke stroke)
            {
                var samples = stroke.GetSamples();
                if (samples.Count == 0)
                {
                    continue;
                }

                // 逐点判断：被扫掉的点从序列里剔除，剩余连续段各自成一条新笔迹
                var pieces = new List<InkStroke>();
                var run = new List<(Point Point, double Width)>();
                var erasedAny = false;
                var erasedAll = true;

                for (var k = 0; k < samples.Count; k++)
                {
                    var (pt, w) = samples[k];
                    var hit = false;
                    var tolerance = EraserRadius + w * 0.5;

                    for (var p = 0; p < probes.Count; p++)
                    {
                        var q = probes[p];
                        var ddx = pt.X - q.X;
                        var ddy = pt.Y - q.Y;
                        if (ddx * ddx + ddy * ddy <= tolerance * tolerance)
                        {
                            hit = true;
                            break;
                        }
                    }

                    if (hit)
                    {
                        erasedAny = true;
                        if (run.Count > 0)
                        {
                            var piece = InkStroke.FromSamples(stroke.Color, stroke.BaseWidth, stroke.Style, run);
                            if (piece is not null)
                            {
                                pieces.Add(piece);
                            }

                            run = new List<(Point, double)>();
                        }
                    }
                    else
                    {
                        erasedAll = false;
                        run.Add((pt, w));
                    }
                }

                if (!erasedAny)
                {
                    after.Add(item);   // 完全没碰到这条：保持原对象
                    continue;
                }

                touched++;

                if (run.Count > 0)
                {
                    var tailPiece = InkStroke.FromSamples(stroke.Color, stroke.BaseWidth, stroke.Style, run);
                    if (tailPiece is not null)
                    {
                        pieces.Add(tailPiece);
                    }
                }

                // 局部擦除后剩下的段放回原位置（保持叠放顺序不变）
                foreach (var piece in pieces)
                {
                    after.Add(piece);
                }

                if (!erasedAll && pieces.Count == 0)
                {
                    after.Add(item);
                }
            }
            else
            {
                // 几何图形（直线/矩形/椭圆）保持整条命中删除：拆边没有好的语义
                var hit = false;
                for (var p = 0; p < probes.Count && !hit; p++)
                {
                    hit = item.HitTest(probes[p], EraserRadius);
                }

                if (hit)
                {
                    touched++;
                }
                else
                {
                    after.Add(item);
                }
            }
        }

        if (touched == 0)
        {
            return 0;
        }

        _items.Clear();
        _items.AddRange(after);

        // 撤销/重做：快照整张列表（引用集合，开销很小），局部擦除也能一步还原
        var afterSnapshot = new List<IInkItem>(_items);
        PushAction(
            undo: () =>
            {
                _items.Clear();
                _items.AddRange(before);
            },
            redo: () =>
            {
                _items.Clear();
                _items.AddRange(afterSnapshot);
            });

        StrokesChanged?.Invoke();
        InvalidateVisual();
        return touched;
    }

    public void Clear()
    {
        if (_items.Count == 0 && _live is null)
        {
            return;
        }

        var snapshot = new List<IInkItem>(_items);
        _items.Clear();
        _live = null;

        PushAction(
            undo: () => _items.AddRange(snapshot),
            redo: () => _items.Clear());

        StrokesChanged?.Invoke();
        InvalidateVisual();
    }

    /// <summary>
    /// 彻底清空：所有笔迹、正在记录的轨迹、几何预览、撤销/重做历史全部重置。
    /// 退出画笔模式时调用，防止「幽灵画布」残影。颜色与线宽是用户偏好，保留不重置。
    /// </summary>
    public void Reset()
    {
        _items.Clear();
        _undo.Clear();
        _redo.Clear();
        _live = null;
        _preview = null;
        _cursorVisible = false;
        _tool = InkTool.Pen;
        _style = InkStyle.Normal;
        StrokesChanged?.Invoke();
        HistoryChanged?.Invoke();
        InvalidateVisual();
    }

    // ── 撤销 / 重做 ───────────────────────────────────────────────────────

    private void PushAction(Action undo, Action redo)
    {
        _undo.Push(new InkAction(undo, redo));
        _redo.Clear();
        HistoryChanged?.Invoke();
    }

    public bool Undo()
    {
        if (_undo.Count == 0)
        {
            return false;
        }

        var action = _undo.Pop();
        action.Undo();
        _redo.Push(action);
        StrokesChanged?.Invoke();
        HistoryChanged?.Invoke();
        InvalidateVisual();
        return true;
    }

    public bool Redo()
    {
        if (_redo.Count == 0)
        {
            return false;
        }

        var action = _redo.Pop();
        action.Redo();
        _undo.Push(action);
        StrokesChanged?.Invoke();
        HistoryChanged?.Invoke();
        InvalidateVisual();
        return true;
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
        // 铺一块透明背景，让整个画布参与命中测试（Avalonia 对无背景、无渲染内容的
        // 控件透明区域不命中，落笔/拖拽的指针事件会进不来）。官方推荐做法。
        context.FillRectangle(Brushes.Transparent, new Rect(0, 0, Bounds.Width, Bounds.Height));

        for (var i = 0; i < _items.Count; i++)
        {
            _items[i].Draw(context);
        }

        _live?.Draw(context);
        _preview?.Draw(context);

        if (_tool is InkTool.Eraser or InkTool.SlideEraser && _cursorVisible)
        {
            context.DrawEllipse(null, _eraserPen, _cursor, EraserRadius, EraserRadius);
        }
    }

    /// <summary>自检用：不经过指针事件，直接喂一条按速度生成的点序列。</summary>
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

    /// <summary>自检用：直接提交一个图形。</summary>
    public void FeedSyntheticShape(InkShapeKind kind, Point start, Point end, bool constrain = false)
    {
        SetTool(kind switch
        {
            InkShapeKind.Rectangle => InkTool.Rectangle,
            InkShapeKind.Ellipse => InkTool.Ellipse,
            _ => InkTool.Line,
        });

        BeginShape(start);
        UpdateShape(end, constrain);
        CommitShape();
        SetTool(InkTool.Pen);
    }

    private sealed record InkAction(Action Undo, Action Redo);
}
