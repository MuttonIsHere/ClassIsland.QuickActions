# QuickActions v2.0.0-beta.5 —— 修：多行歌词不再两行同时逐字

## Bug 现象

歌词换成两行后，**第一行和第二行会同时被逐字点亮**（两行都在同一个位置出现「亮→暗」的切分）。

## 根因

KTV 逐字高亮是用一条 `LinearGradientBrush` 实现的，它的渐变轴是**横跨整个 TextBlock** 的。
歌词一旦折行，文字仍然在同一个 TextBlock 里，于是两行共享同一条横向渐变 → 两行在同一比例处一起变暗。

## 修法

- 新增 `CountVisualLines(text, fontSize, maxWidth)`：按实测字宽做贪心断行（中文按字、西文按词），算出这段歌词会折成几行；
- **单行** → 照旧做横向渐变逐字；
- **多行** → 整句统一亮色，不再逐字（避免"两行同时亮一半"的怪异观感）；
- 设置页的开关文案同步说明：「KTV 逐字高亮（单行歌词按进度点亮；换行成多行时整句统一色）」。

## 自检（KTV 打开状态下的两组对照）

| 场景 | 截图 | 结果 |
|---|---|---|
| 长句英文（折成两行） | `artifacts/sidebar-media-render.png` | 两行颜色完全一致 ✅ 不再同时逐字 |
| 单行中文（进度 45%） | `artifacts/lyrics-ktv-single.png` | 仍是「左亮右暗」的逐字切分 ✅ 功能没被误伤 |

## 下载

```
https://github.com/MuttonIsHere/ClassIsland.QuickActions/releases/download/v2.0.0-beta.5/ClassIsland.QuickActions.cipx
```
