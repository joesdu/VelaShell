# VelaShell.Controls

> 基于 WowUI + ArcDesign 的可复用控件库、矢量图标目录与强类型设计令牌系统。

`VelaShell.Controls` 提供跨视图复用的 WowUI `WowComponent` 控件、静态矢量图标与品牌 logo 目录、内置 Cascadia Mono 字体注册辅助，以及从 `VelaShell.Core` 的 `UiThemePalette` 派生的强类型主题令牌与 ArcDesign 桥接层。

## 🗂️ 目录结构

| 路径 | 职责 |
|------|------|
| `Controls/LucideIcon.cs` | 矢量图标组件：基于 `ElementTag.Path` + `VectorPathTable`，支持 `VelaIcons` 键名、`WowUI.Lucide.Icons`、`VectorPath` 描边/填充及多色 `ColorGlyph`。 |
| `Controls/ColorGlyph.cs` | 多色品牌 / 系统 logo 矢量图层模型（`VectorPath` + `ColorRgba`），自动保持非正方形视框居中适配。 |
| `Controls/CircularProgressRing.cs` | 环形进度指示器：使用 `VectorPath.CreateCircleArc` 与合成层旋转动画实现确定态/不确定态进度环。 |
| `Controls/ColorSpectrumPad.cs` `Controls/HueStrip.cs` | 取色器交互零件：支持 `LinearGradientBrush`（与矢量渐变回退）、指针捕获拖拽、松手触发 `Committed` 以及方向键微调。 |
| `Controls/ColorHex.cs` | `ColorRgba` 与十六进制色值（`#RGB` / `#RRGGBB` / `#AARRGGBB`）及 HSV 空间的纯数学互转。 |
| `Controls/MeterBar.cs` | 容量 / 占用条：按 >70% / >90% 阈值自动切换警告色与危险色。 |
| `Controls/TimeSeriesChart.cs` | 时序图（`TimeSeriesChart` + `ChartSeries`）：滚动窗口面积/折线图，支持多曲线叠加、镜像模式与网格线。 |
| `Controls/UsageHeatGrid.cs` | 逻辑处理器网格：热力图（5 级色阶合批）与迷你折线双模式、自适应列数、点选切换与文本节点池化复用。 |
| `Themes/VelaThemeTokens.cs` | 不可变强类型 `VelaThemeTokens` 语义颜色与投影令牌快照，支持按键查找与十六进制字典导出。 |
| `Themes/VelaThemeBridge.cs` | `UiTheme` / `UiThemePalette` 到 `VelaThemeTokens` 与 `ArcThemeConfig` + `ArcGlobalTokenPatch` 的唯一派生桥接与 WCAG 对比度工具。 |
| `Themes/VelaThemeState.cs` | 响应式 `VelaThemeState`（`Signal<VelaThemeTokens>`、字体字号阶梯信号与配对 `ArcConfigProvider` 同步）。 |
| `Themes/VelaIcons.cs` `Themes/VelaTabLogos.cs` | 零反射静态矢量图标目录（115 枚 `Icon.*`）与 35 枚多色品牌 logo 目录（`Icon.logo-*`）。 |
| `Themes/VelaEmbeddedFonts.cs` `Assets/Fonts/` | 内置 Cascadia Mono 四静态字重嵌入式字体资源及 `FontRegistration` / `FontRegistryOptions` 构造辅助。 |
| `DependencyInjection/ControlsServiceCollectionExtensions.cs` | 控件与 `VelaThemeState` 的 DI 注册入口。 |

## 🔗 依赖关系

- **引用**：`WowUI.ArcDesign`、`WowUI.Controls`、`WowUI.Hosting`、`WowUI.Lucide.Icons`、`WowUI.Rendering.Abstractions`、`WowUI.Compiler`、`VelaShell.Core`。
- **被引用**：`VelaShell`（宿主应用）、`VelaShell.Controls.Tests`。
