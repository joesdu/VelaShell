本次更新让远端文件可以直接拖到系统文件管理器里下载、上传目录可以按连接记住，终端的 `cd` 会列出目录候选，Windows 也多了 exe 安装包。

## ✨ 重点更新

- **把远端文件拖到桌面或文件管理器**：在远端列表按住文件或目录的任意行内位置，拖到系统文件管理器放下即可下载；放下之前不下载，误拖不会产生下载。拖动已选项会带上整个选区，只有空白处仍用于框选。
  - Windows 拖到桌面或资源管理器，进度和结果显示在传输浮窗；拖大文件时界面不再卡住。`7524b267`、`dc973140` · [PR #868](https://github.com/joesdu/VelaShell/pull/868)
  - Linux 拖到 Dolphin、Thunar 等支持 XdndDirectSave 的文件管理器，下载走普通传输队列（冲突策略、限速、重试、续传照常）；不支持该协议的目标只能接收不超过 64 个文件、合计 64 MiB、不含目录的小选择。macOS 为实验功能，默认关闭，需以环境变量 `VELASHELL_EXPERIMENTAL_MAC_DRAG_OUT=1` 启动，尚未在真机上验收。`e5fc9352` · [PR #868](https://github.com/joesdu/VelaShell/pull/868)
- **`cd` 时列出目录候选**：在终端键入 `cd ` 后，当前目录下有多个文件夹时自动弹出列表，继续键入逐字缩小范围，回删恢复；目录来自本地终端的当前目录，或同一 SSH 会话的 SFTP。偏离推荐后回删到原前缀，幽灵补全会重新出现。`Alt+Enter` 打开只含已提交命令的历史列表。`设置 → 终端 → 输入` 新增「Tab优先幽灵补全」，默认关闭；开启后 Tab / Shift+Tab 在候选间循环，Enter 只填入、不执行。`71013542`、`1dea38b1` · [PR #869](https://github.com/joesdu/VelaShell/pull/869)
- **Windows exe 安装包**：从本版开始，Release 附件增加 `VelaShell-1.9.6-win-x64-setup.exe`、`VelaShell-1.9.6-win-arm64-setup.exe` 两个离线安装包，以及两种架构通用的在线安装器 `VelaShell-1.9.6-online-setup.exe`（只有几 MB，按本机架构下载这一版并核对 SHA-256）。安装目录可自选，默认是剩余空间最大的本地磁盘下的 `\VelaShell`；覆盖安装不动数据，卸载保留 `%USERPROFILE%\.velashell`。装在默认目录时与便携版一样可以应用内更新。安装包未签名，可能出现 SmartScreen 提示。`17b5690a`、`553b1613` · [PR #872](https://github.com/joesdu/VelaShell/pull/872)

## 📁 文件传输

- **上传按连接记住目录**：上传窗口可以直接选择本地目录，列表和图标视图都能逐项勾选、三态全选，上传只传勾选的项。每个连接可保存多条「远端目录 ↔ 本地目录」映射，在左侧空白处右键添加或删除；每条映射各自记住本地目录和勾选，关闭窗口或重启后仍在，旧版的上传记录会自动迁移。`882cdadc` · [PR #868](https://github.com/joesdu/VelaShell/pull/868)
- **传输浮窗按钮更紧凑**：「取消剩余传输」与「清除已完成」改为透明紧凑样式。`4c897428` · [PR #866](https://github.com/joesdu/VelaShell/pull/866)

## 🖥️ 界面

- **标签页图标多了 35 个品牌 logo**：在连接对话框「常规 → 整理」挑选标签页图标时，除原有通用图标外，新增 17 个系统（Ubuntu、Debian、CentOS、Windows 等）、13 个数据库（MySQL、PostgreSQL、Redis、MongoDB 等）和 5 个云厂商（AWS、Azure、Google、阿里云、腾讯云）的彩色 logo，一眼看出这台机器跑的是什么。终端、SFTP、插件工作台标签、资源管理器会话行和同步输入频道窗口都会显示。`24caca15` · [PR #867](https://github.com/joesdu/VelaShell/pull/867)
- **窗口统一带阴影**：主窗口、工具窗口、对话框和隔离插件的窗口都加上了阴影。`882cdadc` · [PR #868](https://github.com/joesdu/VelaShell/pull/868)

## 🧩 插件更新

- **AI 助手的文件对比像 Visual Studio 一样对齐**：并排模式下，同一处改动的删除行与新增行左右并排，较短一侧用斜线阴影的占位行补齐；左右各自显示旧 / 新行号，占位行不画号码；整行底色此前不显示的问题已修复并加深。打开、刷新或切换并排 / 内联时自动定位到第一处改动，编辑时不会把视图拉走。`8f18ffe4`、`31981222` · [PR #863](https://github.com/joesdu/VelaShell/pull/863)；`75603be4` · [PR #865](https://github.com/joesdu/VelaShell/pull/865)
- **AI 设置的删除改为原地确认**：MCP 服务器、单条记忆、清空记忆和卸载扩展包，都改为再点一次同一个按钮确认，不再弹框。`39de1df6` · [PR #861](https://github.com/joesdu/VelaShell/pull/861)
- **删除模型与供应商要确认两次**：连续两个确认框都接受后才删除。`de23e296` · [PR #862](https://github.com/joesdu/VelaShell/pull/862)

## 🔐 安全与隐私

- **目录候选不会触发对外认证**：本地终端只在当前目录来自本机时才枚举；Windows 上只接受盘符路径，拒绝 UNC 与设备路径，伪造的 `//主机/共享` 不会让系统向对方发起 SMB 认证。列远端目录只读子目录名，不为此在对端执行 `getent`。`1dea38b1` · [PR #869](https://github.com/joesdu/VelaShell/pull/869)
- **不安全的目录名不进候选**：按 PowerShell、cmd、POSIX shell 与 Windows OpenSSH 对端各自的引号规则，写不安全的目录名（含弯引号、Unicode 格式字符、行分隔符等）不当候选。`ba7a0363` · [PR #869](https://github.com/joesdu/VelaShell/pull/869)

## 🐛 修复与稳定性

- **资源监控与录制更省资源**：资源悬停面板只刷新实际变化的数据，曲线不再重复重建；终端录制改为逐块写流导出。`cca7056e` · [PR #868](https://github.com/joesdu/VelaShell/pull/868)
- 修复断开连接后，迟到的资源指标结果把旧数据重新写回缓存的问题。`aad05207` · [PR #868](https://github.com/joesdu/VelaShell/pull/868)
- 修复幽灵补全在分段退格回显后永久消失、按 Esc 拒绝后无法恢复的问题。`71013542` · [PR #869](https://github.com/joesdu/VelaShell/pull/869)

## ⚠️ 升级说明 / 不兼容变更

- **AppImage 文件名改了**：从本版开始，AppImage 产物名为 `VelaShell-<版本>-x86_64.AppImage` / `VelaShell-<版本>-aarch64.AppImage`，不再带 `linux`；同时补了 AppStream 元数据，`.desktop` 的分类改为 `System;TerminalEmulator;`。**1.9.5 及更早的 AppImage 在「关于 → 检查更新」里打开的下载链接会 404**，请到 [Releases 页面](https://github.com/joesdu/VelaShell/releases) 手动下载这一版；升级到 1.9.6 之后的检查更新恢复正常。tar.gz、deb、rpm 的文件名不变。`0629ded7` · [PR #871](https://github.com/joesdu/VelaShell/pull/871)

## 📚 文档与生态

- 中英文用户手册已同步：远端拖出下载、上传目录映射、目录候选与 Tab 优先补全、标签页 logo、AI 文件对比，以及 Windows exe 安装包的安装与更新说明。`7524b267`、`e5fc9352`、`882cdadc` · [PR #868](https://github.com/joesdu/VelaShell/pull/868)；`71013542` · [PR #869](https://github.com/joesdu/VelaShell/pull/869)；`24caca15` · [PR #867](https://github.com/joesdu/VelaShell/pull/867)；`75603be4` · [PR #865](https://github.com/joesdu/VelaShell/pull/865)；`553b1613` · [PR #872](https://github.com/joesdu/VelaShell/pull/872)
- velashell-docs：幽灵补全的设计、快捷键与设置文档 [velashell-docs#289](https://github.com/VelaShell/velashell-docs/pull/289)、[#291](https://github.com/VelaShell/velashell-docs/pull/291)；AppImage 文件名 [velashell-docs#292](https://github.com/VelaShell/velashell-docs/pull/292)；exe 安装包与应用内更新 [velashell-docs#293](https://github.com/VelaShell/velashell-docs/pull/293)。
- 新仓库 [VelaShell/velashell-installer](https://github.com/VelaShell/velashell-installer)：Windows 安装包的 Inno Setup 脚本，发版时由流水线检出构建。

## ✅ 验证

- [PR #872 的 CI](https://github.com/joesdu/VelaShell/actions/runs/47178212035)（`2813068c`）在 Windows、Ubuntu、macOS 上的 Debug 构建与测试作业均通过，CodeQL 扫描通过；合并 #871 后的[主分支 CI](https://github.com/joesdu/VelaShell/actions/runs/47166746956)（`b65463ab`）通过。CI 不跑 `DockerIntegration` / `CrossPlatform` / `Interop` 三类测试。
- Windows exe 安装包：在本机按发版流水线的打包步骤，用 1.9.5 的两个 Release zip 打出三个 exe；在线安装器以按当前用户安装的测试变体实际安装、卸载过 1.9.5，版本不符的清单会被拒绝。GitHub Actions 里的打包随本版发布首次运行。
- 以上为 CI 作业与本机脚本结果，不代表人工验收过拖出下载、目录候选或安装包的管理员安装流程。

## 🔗 相关变更

- [宿主完整变更：1.9.5 → 1.9.6](https://github.com/joesdu/VelaShell/compare/1.9.5...1.9.6)
- [PR #864：整合 AGENTS.md，前置红线速查并补充 dev 分支提交规则](https://github.com/joesdu/VelaShell/pull/864)（仅贡献者文档）
- [PR #870：清理 TerminalTabView 无用命名空间](https://github.com/joesdu/VelaShell/pull/870)（代码清理，无行为变化）
- `2813068c`：只改 Markdown 与 `changelogs/` 的推送和 PR 不再跑 CI（[PR #872](https://github.com/joesdu/VelaShell/pull/872)，仅影响贡献流程）
