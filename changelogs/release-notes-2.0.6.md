本次更新聚焦会话标签栏四边自由停靠、全局防空闲保活与热更新、SSH 断线自动重连准确性修复，以及右下角提示与 AI 聊天面板按钮样式统一，为长时间运维和多会话分屏使用带来更可靠、更克制的桌面体验。

## ✨ 重点更新

- **标签栏位置扩展至四边停靠（顶部 / 底部 / 左侧 / 右侧）**：除原有的顶部与底部外，现可将终端与文档标签栏放置在左侧或右侧，满足宽屏场景下的垂直标签排列需求。
  - 在「设置 → 外观 → 标签栏位置」可切换全局默认位置；在任意分屏组的标签栏空白处右键可为当前窗格单独切换顶部 / 底部 / 左侧 / 右侧。
  - 垂直标签栏自动采用竖排固定宽度列表并保持与现有布局模板、会话快照的向后兼容，旧配置无需迁移。
  - 变更：`cdd23518` · [PR #936](https://github.com/joesdu/VelaShell/pull/936) · [问题 #933](https://github.com/joesdu/VelaShell/issues/933)

- **全局防空闲间隔与已开远端会话热更新**：在「设置 → 常规」新增全局「防空闲间隔（秒）」，一次配置即可覆盖所有跟随全局的远端连接，不再需要逐条连接重复设置。
  - 默认值为 `0`（关闭）；保存设置后会立即向当前已打开且未单独覆写的远端会话热更新防空闲计时器，无需重连。
  - 单条连接配置同步升级为三态覆写：留空（`-1`）跟随全局、填 `0` 显式关闭、填正整数（秒）按该连接独立生效；旧配置中原有的 `0`（关闭）与正整数值按既有语义平滑迁移，本地终端不受影响。
  - 变更：`ed5b404e` · [PR #938](https://github.com/joesdu/VelaShell/pull/938) · [问题 #935](https://github.com/joesdu/VelaShell/issues/935)

- **修复 SSH 会话断开后误判为远端退出导致自动重连失效**：修复远端网络闪断、堡垒机 / `TMOUT` 空闲踢出或进程收到信号终止时被误归类为正常 `exit` 而跳过自动重连的问题。
  - 仅在通道明确收到 `exit-status` 且非空闲/信号异常终止时视为远端主动退出；未收到退出码、`exit-signal` 终止或 `CHANNEL_EOF` 先于退出状态到达的竞态场景不再误吞自动重连。
  - 仍保留用户在 shell 内手动输入 `exit` / `logout` 正常退出时不自动重连的行为。
  - 变更：`46de0a4c` · [PR #937](https://github.com/joesdu/VelaShell/pull/937) · [问题 #934](https://github.com/joesdu/VelaShell/issues/934)

## 🖥️ 终端与远程连接

### 远端防空闲保活

- **全局默认 + 单连接三态覆写**：连接编辑页「防空闲间隔」占位提示明确说明「留空跟随全局，0 关闭」，允许用户为特定堡垒机或敏感主机单独禁用或指定更短的保活间隔。
  - 与 SSH KeepAlive 互补：防空闲发送无害的定时保活输入以绕过远端 shell `TMOUT` 或网关空闲断连；仅在远端终端会话生效。
  - 变更：`ed5b404e` · [PR #938](https://github.com/joesdu/VelaShell/pull/938) · [问题 #935](https://github.com/joesdu/VelaShell/issues/935)

## 🎨 界面与交互

### 标签栏与分屏布局

- **垂直标签栏交互完善**：左侧 / 右侧停靠时保留标签拖拽重排、跨窗格拖动、新建与关闭动作，溢出滚动与布局模板导出/恢复同步适配四向方位。
  - 变更：`cdd23518` · [PR #936](https://github.com/joesdu/VelaShell/pull/936) · [问题 #933](https://github.com/joesdu/VelaShell/issues/933)

### 右下角提示与共享按钮主题

- **右下角即时提示（Toast）按钮优化**：操作按钮（如「立即重连」「重试」）由 28px 对话框按钮改为 24px 紧凑描边按钮并显式垂直居中；关闭 `×` 按钮改用新增的 22×22 无边框图标钮主题 `VelaGhostIconButtonTheme`，悬停高亮图标且不再出现 Fluent 默认灰框。
- **收轻全局按钮常态描边**：主操作按钮 `VelaAccentPillButtonTheme` 恢复常态无外框（仅键盘 `:focus-visible` 显示强调框），次操作描边按钮 `VelaOutlineButtonTheme` 常态边框从偏亮的 `VelaTextTertiary` 调回柔和的 `VelaBorderSecondary`，危险按钮 `VelaDangerButtonTheme` 常态保持柔和边框并在悬停/按下时浮出半透明 `VelaErrorSurface` 与红色描边；紧凑按钮水平内边距微调至 `8,0`。
  - 适用于全部 11 套内置明暗主题，同步更新仓库内 `DESIGN.md` §5.1 规范。
  - 变更：`75cb5f3d` · [PR #939](https://github.com/joesdu/VelaShell/pull/939)

## 🧩 插件更新

- **VelaShell Copilot（随包内置 AI 插件）**：统一发送/停止按钮与卡片内嵌操作按钮样式，消除忙态套框与尺寸突兀问题。
  - 新增独立 `AiSendButtonTheme` 专供输入区发送/停止按钮：发送态保持半透明强调底与向上箭头，忙态切换为半透明危险底 `VelaErrorSurface` 与实心红色停止方块，鼠标点击不残留焦点外框。
  - 后台命令卡片「停止」按钮（`ToolCommandStop`）改为 24px 紧凑危险按钮；传输取消、子任务取消、审批卡片、文件审阅、续跑卡片、团队抽屉、差异文档与 MCP 管理页中的紧凑按钮同步收口至 24px 紧凑主题。
  - 变更：`75cb5f3d` · [PR #939](https://github.com/joesdu/VelaShell/pull/939)

## 🐛 修复与稳定性

- **修复 SSH `CHANNEL_EOF` 与 `exit-status` 竞态导致断线不重连**：在 `ShellStreamWrapper`、`SshTerminalBridge` 与 `TerminalTabViewModel` 中补齐通道关闭原因判定与短暂等待窗口，解决服务器先发 EOF 或以信号终止时自动重连被跳过的问题。
  - 变更：`46de0a4c` · [PR #937](https://github.com/joesdu/VelaShell/pull/937) · [问题 #934](https://github.com/joesdu/VelaShell/issues/934)

## ⚠️ 升级说明 / 不兼容变更

- 无需要用户额外操作的不兼容变更。
- 既有连接配置中的单连接防空闲间隔（`0` 或正整数）按原语义自动兼容，新建连接默认跟随全局防空闲设置。

## 📚 文档与生态

- **中英文用户手册与规格文档同步**：
  - 外观设置四向标签栏位置与右键菜单文档同步：`cdd23518` · [PR #936](https://github.com/joesdu/VelaShell/pull/936) · [velashell-docs PR #332](https://github.com/VelaShell/velashell-docs/pull/332)
  - SSH 远端退出与空闲超时自动重连规格同步：`46de0a4c` · [PR #937](https://github.com/joesdu/VelaShell/pull/937) · [velashell-docs PR #333](https://github.com/VelaShell/velashell-docs/pull/333)
  - 全局防空闲间隔与单连接三态覆写文档同步：`ed5b404e` · [PR #938](https://github.com/joesdu/VelaShell/pull/938) · [velashell-docs PR #334](https://github.com/VelaShell/velashell-docs/pull/334)
  - 中英文 `README.md` / `README.en.md` 赞助鸣谢列表更新：`314a6ebf`、`dc679fbb` · [PR #932](https://github.com/joesdu/VelaShell/pull/932)

## ✅ 验证

- `dotnet build VelaShell.slnx -warnaserror`：通过（0 警告，0 错误）。
- `dotnet build VelaShell.slnx -p:Features=runtime-async=off -warnaserror`：通过（0 警告，0 错误，无 Span 跨 await 问题）。
- `tests/VelaShell.Tests`（`DialogButtonStyleTests`、`ToastHostViewUiTests`、`SettingsViewUiTests`、`SessionTransferDialogsUiTests`、`Design`、`Localization`）：69/69 通过，并通过无头 Skia 截图核对暗色、亮色及多套内置主题下的提示卡片与按钮渲染。
- `tests/VelaShell.Plugin.Ai.Tests`（`ThemeTokenUsageTests`、`CollaborationViewUiTests`、`SettingsViewUiTests`、`ProviderSetupViewUiTests`、`ChatPanelViewUiTests`）：752/752 通过。
- GitHub Actions CI：合并至 PR #938（`bb2f729c`，含 #933 / #934 / #935）的 [CI 运行 50840096205](https://github.com/joesdu/VelaShell/actions/runs/50840096205) 中 Windows / Ubuntu / macOS 全部通过；PR #939（`0ea1fe24`）的 [CI 运行 50847504400](https://github.com/joesdu/VelaShell/actions/runs/50847504400) 在归档提交时仍在队列/构建中，本地已完成上述双模式编译与 821 条定向测试。
- 未在本机运行 Docker SSH/XServer 互操作集成测试（需对应 Docker 环境），最终三平台自包含安装包与商店包构建以后续 2.0.6 Release 流水线结果为准。

## 🔗 相关变更

- [PR #932：更新 README.md](https://github.com/joesdu/VelaShell/pull/932)（`314a6ebf`、`dc679fbb`）
- [PR #936：外观设置「标签栏位置」扩展至顶部 / 底部 / 左侧 / 右侧 (#933)](https://github.com/joesdu/VelaShell/pull/936)（`cdd23518`）
- [PR #937：修复 SSH 会话断开后被误判为远端 exit 导致自动重连失效 (#934)](https://github.com/joesdu/VelaShell/pull/937)（`46de0a4c`）
- [PR #938：设置页新增全局防空闲间隔(热更新已开远端会话)与单连接三态覆写 (#935)](https://github.com/joesdu/VelaShell/pull/938)（`ed5b404e`）
- [PR #939：refactor(ui): 优化右下角提示与 AI 停止按钮及共享按钮主题样式](https://github.com/joesdu/VelaShell/pull/939)（`75cb5f3d`）
- [velashell-docs PR #332：更新外观设置标签栏位置四边支持与右键菜单中英文文档 (#933)](https://github.com/VelaShell/velashell-docs/pull/332)
- [velashell-docs PR #333：细化断开连接状态下 SSH 远端退出与空闲超时自动重连中英文规格 (#934)](https://github.com/VelaShell/velashell-docs/pull/333)
- [velashell-docs PR #334：更新全局防空闲设置与单连接三态覆写中英文文档 (#935)](https://github.com/VelaShell/velashell-docs/pull/334)
- [查看 2.0.5 至 2.0.6 的完整变更](https://github.com/joesdu/VelaShell/compare/2.0.5...2.0.6)
