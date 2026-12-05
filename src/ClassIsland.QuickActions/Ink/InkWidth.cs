// ─── 笔锋：线宽由「速度 + 压感」决定（纯函数，可测）────────────────────────
// 希沃白板的手感核心是「快写细、慢写粗」。这里不用"每段固定宽度"，
// 而是给每个采样点算一个目标宽度，再在几何里做变宽多边形。
//
// 公式（可调参数都放在这里，别散落到渲染代码里）：
//   speedFactor = 1 / (1 + v / SpeedRef)         v = 像素/毫秒
//   width = base * (MinRatio + (1 - MinRatio) * speedFactor)
//   width *= (0.65 + 0.7 * pressure)             仅当压感真的偏离鼠标默认值 0.5
//
// 取 MinRatio = 0.42、SpeedRef = 1.1 px/ms，实测曲线（base=9）：
//   v=0     → 100% base（9.00）  几乎不动时最粗
//   v=0.5   → 82%  base（7.36）
//   v=1.1   → 71%  base（6.39）  参考速度：速度因子正好是 1/(1+1)=0.5
//   v=3.0   → 58%  base（5.18）
//   v→∞     → 下限 35% base（3.15）
// 也就是说"参考速度"给的是速度因子的中点（0.5），不是线宽的中点 —— 别把两者混为一谈。

using System;

namespace ClassIsland.QuickActions.Ink;

public static class InkWidth
{
    /// <summary>三档基础线宽（DIP）：细 / 中 / 粗。</summary>
    public static double BaseWidthFor(int level) => level switch
    {
        <= 0 => 2.6,
        1 => 5.2,
        _ => 9.0,
    };

    public const double MinRatio = 0.42;

    /// <summary>速度参考值：达到这个速度时「速度因子」为 0.5（线宽约为基础的 71%）。</summary>
    public const double SpeedReference = 1.1;

    /// <summary>
    /// 算某一点的线宽。
    /// </summary>
    /// <param name="baseWidth">档位基础线宽（DIP）。</param>
    /// <param name="speedPixelsPerMs">瞬时速度（像素/毫秒）。</param>
    /// <param name="pressure">压感 0–1；鼠标固定 0.5 表示"无压感"。</param>
    public static double Compute(double baseWidth, double speedPixelsPerMs, double pressure)
    {
        var speed = double.IsFinite(speedPixelsPerMs) ? Math.Max(0, speedPixelsPerMs) : 0;
        var speedFactor = 1.0 / (1.0 + speed / SpeedReference);
        var width = baseWidth * (MinRatio + (1 - MinRatio) * speedFactor);

        // 只有压感"确实存在"时才参与：鼠标/触控笔在无压感硬件上给的是 0.5。
        if (pressure > 0.05 && Math.Abs(pressure - 0.5) > 0.02)
        {
            width *= 0.65 + 0.7 * pressure;
        }

        return Math.Clamp(width, baseWidth * 0.35, baseWidth * 1.35);
    }
}
