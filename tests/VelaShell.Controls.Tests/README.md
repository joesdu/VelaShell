# VelaShell.Controls.Tests

> [`VelaShell.Controls`](../../src/VelaShell.Controls) WowUI + ArcDesign 控件库与主题令牌的单元测试。

验证控件、图标/logo 静态目录、嵌入式字体及主题令牌桥接在无头 `NodeArena` 环境下的行为与对比度约束。

## 覆盖范围

| 文件 | 被测对象 |
|------|----------|
| `ColorPickerPartsTests` | `ColorHex`、`ColorSpectrumPad`、`HueStrip` 的色值解析/HSV 互转、坐标换算与无头指针/键盘交互。 |
| `LucideIconTests` | `VelaIcons`、`VelaTabLogos`、`SessionTabIcons` 一致性及 `LucideIcon` 矢量路径渲染与响应式更新。 |
| `ThemeTokenContrastTests` | 全部 12 套内置主题的 `VelaThemeTokens`、`VelaThemeBridge` WCAG AA 对比度、通道顺序、ArcDesign 映射与 `VelaThemeState`。 |
| `MigratedControlsTests` | `VelaEmbeddedFonts`、`CircularProgressRing`、`MeterBar`、`TimeSeriesChart`、`UsageHeatGrid` 的无头挂载与交互回归。 |

## 运行

```bash
dotnet test tests/VelaShell.Controls.Tests/
```
