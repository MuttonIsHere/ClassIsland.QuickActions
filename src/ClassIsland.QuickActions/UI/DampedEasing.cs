// ─── 阻尼缓动曲线 ──────────────────────────────────────────────────────────
// 目标：滑出/滑入不是"生硬闪现"，也不是纯 ease-out 的"刹车感"，
// 而是有一点冲过头再回来的手感（欠阻尼二阶系统的阶跃响应）。
//
// 公式（标准欠阻尼阶跃响应）：
//     x(t) = 1 - e^(-α·t) · [ cos(ωd·t) + (α/ωd)·sin(ωd·t) ]，  α = ζωn，ωd = ωn√(1-ζ²)
//
// 两个参数不是随便取的，按"动画进度"标定过：
//   · 峰值出现在 ωd·t = π → t_peak = 0.6，也就是整段动画的 60% 处（肉眼最容易察觉的位置）；
//   · 超调量 = e^(-α·t_peak) ≈ 2.8%（284px 行程上约 8px，能看见"弹一下"，但不至于像抖动）；
//   · t=1 时残差 e^(-α) ≈ 0.26%，再加端点归一化（下面 Normalize），落点精确等于 1，
//     不会在最后一帧"啪"地补一像素。
//
// 【踩过的坑】最初直接拿 ζ=0.75/ωn=16 作用在 0..1 的进度上，结果弹簧在进度 33% 处
// 就收敛了 —— 460ms 的动画前 160ms 走完，剩下 300ms 干等，看起来像"闪一下"。
// 现在把 α 压到 5.94、ωd 压到 5.24，让整段行程铺满配置的时长。
//
// 说明：这里刻意不用 Avalonia 的 Animation + 关键帧，而是自己按帧驱动 TranslateTransform，
// 原因：①要能中途反向（展开到一半点收起）而不跳变；②超调量/收敛速度要能一处调参；
// ③收起动画结束后才把窗口缩回把手宽度，需要精确的完成回调。

using System;

namespace ClassIsland.QuickActions.UI;

public static class DampedEasing
{
    /// <summary>阻尼比。越小越"弹"，低于 0.6 会明显来回晃，不建议。</summary>
    public const double Zeta = 0.75;

    /// <summary>无阻尼自然频率（已按进度标定：峰值落在 60% 处）。</summary>
    public const double OmegaN = 7.92;

    private static readonly double Alpha = Zeta * OmegaN;
    private static readonly double OmegaD = OmegaN * Math.Sqrt(1 - Zeta * Zeta);
    private static readonly double Terminal = Raw(1);

    /// <summary>把线性进度 t∈[0,1] 映射为带阻尼的位移进度（在 60% 附近有约 2.8% 的超调）。</summary>
    public static double Ease(double t)
    {
        if (t <= 0)
        {
            return 0;
        }

        if (t >= 1)
        {
            return 1;
        }

        return Raw(t) / Terminal;
    }

    private static double Raw(double t)
        => 1 - Math.Exp(-Alpha * t) * (Math.Cos(OmegaD * t) + (Alpha / OmegaD) * Math.Sin(OmegaD * t));

    /// <summary>按毫秒生成线性进度，便于逐帧调用。</summary>
    public static double Progress(double elapsedMs, double durationMs)
        => durationMs <= 0 ? 1 : Math.Clamp(elapsedMs / durationMs, 0, 1);
}
