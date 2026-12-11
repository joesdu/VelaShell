本次更新让终端里的文本界面更易读，也让你在「插件管理 → 已安装」里一眼认出插件、看到它正在做什么。

## ✨ 重点更新

- **插件卡片可以报告进度并提供操作**：支持此功能的插件可显示「未登录」「索引 80%」等状态，旁边最多带一个操作按钮。插件停止后，上次报告的状态会变灰，不再显示按钮。变更：`2e34491b`、`759e6140` · [PR #905](https://github.com/joesdu/VelaShell/pull/905)
- **按图标识别已安装插件**：插件包根目录有可读取的 `icon.png` 时，卡片显示该图标；没有或读取失败时仍显示名称首字，未运行的插件图标变淡。变更：`39278cf2` · [PR #908](https://github.com/joesdu/VelaShell/pull/908)

## 🖥️ 终端与外观

- **终端文本界面**：线框和块状字符按像素对齐绘制；程序用 `SGR 2` 标记的次要文字会向单元格底色淡化，不必单独指定灰色。本版还更新了 Windows 本地终端的 ConPTY 支持，并改进了 OSC 颜色查询与失焦时的光标显示。变更：`a1e904bd` · [PR #907](https://github.com/joesdu/VelaShell/pull/907)
- **应用图标**：桌面应用改用 VelaShell 看板娘插画图标，Windows 商店版的徽标也换成同一设计。变更：`f5785314` · [PR #904](https://github.com/joesdu/VelaShell/pull/904)

## ⚠️ 升级说明 / 不兼容变更

- 随包的 VelaShell Copilot 已升级至 `2.0.2`，最低宿主版本为 `2.0.2`、最低 SDK 版本为 `3.1.1`。请随宿主一起升级，不要把这版 Copilot 单独复制到旧宿主。变更：`e3db2deb`、`a8166d62` · [PR #907](https://github.com/joesdu/VelaShell/pull/907)

## 📚 文档与生态

- 中英文用户手册已补充终端弱化文字的显示方式，以及已安装插件的图标、状态和按钮说明。变更：`a1e904bd` · [PR #907](https://github.com/joesdu/VelaShell/pull/907)；`39278cf2` · [PR #908](https://github.com/joesdu/VelaShell/pull/908)

## ✅ 验证

- 发布前已核对提交 `7546f2f5` 的 [CI 结果](https://github.com/joesdu/VelaShell/actions/runs/48780867141)：Windows、macOS、Linux 三个构建与测试作业均成功。该结果不代表每项环境依赖测试均已执行；未另行手动安装测试正式发布包。

## 🔗 相关变更

- [2.0.1 至 2.0.2 的完整差异](https://github.com/joesdu/VelaShell/compare/2.0.1...2.0.2)
