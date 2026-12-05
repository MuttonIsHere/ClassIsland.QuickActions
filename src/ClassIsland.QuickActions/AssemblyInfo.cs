// 整个插件只在 Windows 上运行（ClassIsland 的 Windows 构建，宿主 net8.0 + Avalonia）。
// 声明在程序集级之后，CA1416 就不会对「程序集内部互相调用 Windows 专属 API」逐处报警，
// 只会在真正跨平台复用的地方拦人。
using System.Runtime.Versioning;

[assembly: SupportedOSPlatform("windows10.0.19041")]
