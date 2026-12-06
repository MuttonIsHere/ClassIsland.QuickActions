# QuickActions v2.0.0-beta.4 —— 歌词换行动画重做（这才是老板说的「动画衔接」）

> 老板原话：「有没有一种可能我说的是歌词的动画衔接」。这版专治歌词换行时的衔接，外加 beta.3 的排版修正一并保留。

## 一、歌词换行：从「硬切 + 闪一下」改成「整组淡入 + 上移」

- **原来**：只有当前行做 45ms 的 `Opacity 0.15 → 1` 闪烁，上下行与译文是硬替换，看起来是「啪」一下跳过去。
- **现在**：上句 / 当前句 / 下句 / 译文组成一组 `LyricsStack`，换行时整组一起
  - 先淡到 **45%** 并**下沉 10px**；
  - 下一帧回到目标值，由 XAML 里的 `Opacity` + `Margin` 过渡完成 **240ms CubicEaseOut** 的淡入上移。
- 实现要点：Avalonia 的过渡要求「先改起始值、下一帧再改目标值」，同一帧连改两次不会动画，所以用 `Dispatcher.UIThread.Post` 推到下一帧。

## 二、beta.3 的排版修正一并保留

- 歌词超宽自动换行把胶囊撑开；横向滚动条改 `Disabled` 修掉媒体卡溢出；
- 上一首 / 播放 / 下一首三键居中；
- 歌词区可折叠（右上角箭头）+ 字重可调。

## 三、自检方式（动画是动态的，静态图看不完整）

Harness 里加了一段「胶片连拍」：换行后分别在 80ms / 160ms / 300ms 各截一帧，
`artifacts/lyrics-anim-1/2/3.png` 三帧能明显看出「下沉且偏暗 → 归位且变亮」的过程。

## 下载

```
https://github.com/MuttonIsHere/ClassIsland.QuickActions/releases/download/v2.0.0-beta.4/ClassIsland.QuickActions.cipx
```
