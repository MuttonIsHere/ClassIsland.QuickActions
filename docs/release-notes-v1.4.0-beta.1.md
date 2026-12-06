# v1.4.0-beta.1 · 究极幻想版（歌词 / 液态玻璃 / 模块排序 / 生态联动）

## 一、歌词：自己搞定（扒自 MediaIsland）

- 复刻 MediaIsland 的 QQ 音乐链路：
  1. 搜索 `c.y.qq.com/soso/fcgi-bin/search_for_qq_cp?w=歌名 歌手` → `songmid`
  2. 取词 `c.y.qq.com/lyric/fcgi-bin/fcg_query_lyric_new.fcg?songmid=…&nobase64=1` → LRC 文本
  3. 正则解析 `[mm:ss.xx]` 时间轴（支持一行多标签 + HTML 实体反转义）
- 媒体卡下方新增三行歌词：**上句 / 当前句（高亮）/ 下句**，随 500ms 播放时钟刷新。

## 二、UI：液态玻璃（含性能降级开关）

- **关于首选开源库的结论**：`LiquidGlassAvaloniaUI` 依赖 **Avalonia 12.0.1 + SkiaSharp 3.119**，
  `CompositionMaterial.Avalonia` 依赖 **Avalonia 12.2.0**。宿主 ClassIsland 2.1 是 **Avalonia 11.3.17**，
  插件不能擅自升 Avalonia（会与宿主版本冲突、加载失败）。
  编译探针硬证据：`error CS0117: "CompositionOptions" 未包含 "MaxDirtyRects" 的定义`。
- 因此改用 **Avalonia 11.3 原生可控方案**：半透明深蓝渐变（玻璃质感）+ **1px 上亮下暗渐变内高光** + 药丸圆角按钮。
- **性能降级开关**：设置 → 插件 → 「启用液态玻璃质感」，关闭后退回不透明纯色（老机器/核显/远程桌面更轻）。

## 三、模块自定义排序

- 设置页新增「模块排序」列表 + **上移 / 下移**，顺序持久化到 `settings.json` 的 `ModuleOrder`。
- 侧边栏按该顺序重排四个分区（媒体 / 课件 / 批注 / 系统）。

## 四、全生态联动（读兄弟插件本地 JSON，读不到自动隐藏）

| 插件 | 数据源 | 表现 |
|---|---|---|
| BirthdayPlus | `<Plugins>/mutton.birthdayplus/birthday.json` | 底部「🎂 距 XXX 生日还有 X 天」 |
| QqClassSync | `<Plugins>/qq.classsync/TempPatches.json` | 课件区顶部红色「今日调课：第 N 节 A→B」 |
| XiaoChengLink | 小橙看班 `Data.idb`（32 位 PowerShell 桥，**非 JSON**） | **暂不接入，自动隐藏** |

- 全部 try/catch + `File.Exists` 判断：没装插件、文件缺失、JSON 损坏，一律隐藏，绝不报错。
- 农历生日暂不参与倒计时（需要离线农历表），只算公历 `MM-dd`。

## 自检

- 自渲染截图：玻璃质感、封面、歌名歌手、进度条、三键控制、**三行歌词**、倒计时 全部正常。
- Release 编译 **0 警告 0 错误**。

## 已知限制（如实说）

- 液态玻璃是「半透明 + 高光」的视觉近似，**不是真折射**（真折射库都要 Avalonia 12）。
- 歌词只匹配 QQ 音乐曲库第一条结果，冷门歌可能匹配错或暂无。
- 考试联动未接入（数据源是专有 idb + PowerShell 桥）。
- 农历生日不参与倒计时。
- WPS 演示 / 希沃白板仍只识别不续页。

## 安装注意

务必**整目录替换**（包里带 `Microsoft.Windows.SDK.NET.dll` / `WinRT.Runtime.dll`）。
