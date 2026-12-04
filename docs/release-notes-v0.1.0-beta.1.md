# v0.1.0-beta.1 · 第一阶段测试版

> **这是测试版（pre-release）**，供内部试用。正式版等羊排通知后再发。

## 这一版有什么

桌面边缘侧边栏，替代悬浮球：

- **收起态**：屏幕边缘一条 10×112 的把手，垂直居中，不遮挡主界面。
- **展开态**：264×404 控制面板，标题 + 三个大按钮（一键静音 / 防呆锁屏 / 清理内存，本期为占位）+ 底部停靠切换。
- **停靠边**：左 / 右可切换，写进 `QuickActions.json`，重启保持。
- **滑动动画**：欠阻尼弹簧曲线，峰值落在动画 60% 处、超调约 2.8%，落点做端点归一化。
- **点外部收回**：`WH_MOUSE_LL` 只读钩子，事件原样放行。
- **不抢焦点**：`WS_EX_NOACTIVATE` + `WS_EX_TOOLWINDOW`，点面板里的按钮也不会把 PPT / 浏览器踢到后台。

## 包里是什么

`ClassIsland.QuickActions.cipx` —— 手动解压到 `ClassIsland/Plugins/ClassIsland.QuickActions/` 即可（本机 `data\Cache\PluginPackages` 有签名守卫会删包，建议手动装）。
只含插件 DLL + 清单 + 图标，不含 Avalonia / ClassIsland.Core（由宿主提供）。

## 已验证

- Release 构建 0 警告 0 错误。
- 150% 缩放（1920×1200）实测：展开 `client=290x444 pos=(0,231)`，收起 `client=10x444`；右停靠 `pos=(1485,231)`。
- 前台窗口三次采样均未被本窗口夺取。
- 几何 + 缓动断言 31 项全通过（`dotnet run --project tools/GeometryTests`）。

## 已知限制

- 三个按钮是占位，未接入系统 API（模块一完成）。
- 尚未在 ClassIsland 宿主内实机回归（加载 / 卸载 / 设置页注入 / 多屏）。
- 停靠边切换是瞬移，无跨屏动画。
- 多显示器未提供"指定屏幕"配置。
