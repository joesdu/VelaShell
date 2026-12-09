本次更新聚焦管理员终端改为插件、本地文件与连接管理的小工具，以及新建连接与系统密钥库的界面打磨，让商店版顺利过审，也让日常整理文件、分享单台连接更顺手。

## ✨ 重点更新

- **管理员终端改由插件提供**：以管理员身份打开本地 PowerShell 7、Windows PowerShell 或 CMD 的功能，从主程序搬进第一方插件「管理员终端」（`velashell.elevated-terminal`，仅 Windows），在插件管理的「插件商店」里按需安装。
  - 装好后「新建连接」的协议列表多一项「管理员终端」：选 Shell 与可空的启动目录，保存成连接后双击打开；每个标签单独弹一次 UAC，只有这个标签是管理员权限，VelaShell 本身和其它标签仍是普通权限。
  - Shell 下拉只列装在只有管理员能写入的目录里的 Shell；商店版 PowerShell 按 Windows 包注册信息定位受保护包目录里的真实 `pwsh.exe`，不信任用户目录里的执行别名（这部分最初在 [PR #883](https://github.com/joesdu/VelaShell/pull/883) / [PR #885](https://github.com/joesdu/VelaShell/pull/885) 中加入宿主，随后整体搬进插件）。
  - 宿主按 SDK 2.2.3 的 `ProtocolFeatures.Elevated` 继续隔离这类标签：不进同步输入，其它插件与 AI 读写不到，命令块不执行插件动作，标签头显示警示色盾牌，自动重连跳过；布局还原时停在「需要管理员授权」，按 Enter 或「重新连接」才弹 UAC。
  - 原因：管理员终端需要包清单声明受限能力 `allowElevation`，Microsoft Store 认证因此卡住；商店版现已去掉这项能力，打包脚本在提权宿主误入商店包时直接报错。
  - 变更：`31d81f66`、`fb134d88`、`12fb6056` · [PR #892](https://github.com/joesdu/VelaShell/pull/892)

- **本地栏「打开所在位置」**：双栏文件标签的本地栏右键新增「打开所在位置」，在系统文件管理器中定位选中项。
  - Windows 由资源管理器选中文件或文件夹（含逗号的路径也能定位），macOS 由 Finder 选中；Linux 经 freedesktop 的 `org.freedesktop.FileManager1` 接口请文件管理器选中，系统没有 `dbus-send` 或文件管理器不支持时退回为打开所在目录。
  - 多选或 `..` 行时这一项置灰；条目已被删除或文件管理器打不开时，本地栏上方的错误条说明原因。
  - 变更：`15c358bf`、`dd7a80da`、`1e640f3a`、`b24643a9` · [PR #884](https://github.com/joesdu/VelaShell/pull/884)；`eeef6a37`、`ee102a66` · [PR #885](https://github.com/joesdu/VelaShell/pull/885)

- **资源管理器「导出此连接」**：只想把一台机器的连接发给别人时，在那条连接上右键「导出此连接」即可。
  - 菜单项在「复制 IP/域名」之后，走与「导出此分组」「导出全部连接」相同的导出对话框，三种格式（VelaShell JSON / CSV / OpenSSH config）与 JSON 加口令带密码都照旧。
  - 只导出这一条，同组其余连接不进文件；它经过的跳板机自动带上；建议的文件名用连接名（`velashell-<连接名>-<日期>.json`）。
  - 变更：`c6d112c7` · [PR #891](https://github.com/joesdu/VelaShell/pull/891)

## 🖥️ 界面与连接管理

### 新建连接

- **新建连接弹窗加宽到 920**：认证方式七段原来每段只剩约 52px，「Tailscale SSH」被截成「Tailscale S」；现在按内置的 Inter 字体排版，五种界面语言的七段文字都放得下。左侧协议栏宽度不变，多出的宽度给表单区；窄屏照旧按工作区收窄。
  - 变更：`bbc65efc`、`a56800c4` · [PR #890](https://github.com/joesdu/VelaShell/pull/890)

### 系统密钥库（仅 Windows）

- **下拉不再满屏 GUID**：名字只是一串 GUID、又没有任何证书引用的钥（载入 PFX 证书后 Windows 自动建、未清理留下的孤儿钥）不再列出；只剩这类钥时按「没有钥」显示建钥说明。
  - 配置里存的正好是这样一把时照样列着并选中，标题显示「未命名的钥 · 写入时间」，GUID 放在详情末尾。
  - 判断「有没有证书」时，证书查找从当前用户「个人」存储扩到当前用户与本机的「个人」和「证书申请」存储（只读打开，不需要管理员）。
  - 变更：`bbc65efc` · [PR #890](https://github.com/joesdu/VelaShell/pull/890)

### 其它界面细节

- 文件传输的重试按钮改为透明背景、强调色文字。`6000538b` · [PR #886](https://github.com/joesdu/VelaShell/pull/886)
- 「发布说明」对话框与 AI 插件的 Markdown 标题样式适配 LiveMarkdown.Avalonia 3。`e8a9b968` · [PR #886](https://github.com/joesdu/VelaShell/pull/886)

## 🧩 插件更新

- **velashell-plugins `2.2.5`**：新增「管理员终端」插件，第一方插件统一发布为 `2.2.5`。
  - **管理员终端（`velashell.elevated-terminal`，仅 Windows）**：承接本版从主程序移除的管理员终端功能，要求 VelaShell `1.9.8` 及以上、插件 SDK `2.2.3` 及以上；更老的宿主会在发现插件时直接判为不兼容。
    - 变更：[velashell-plugins PR #200](https://github.com/VelaShell/velashell-plugins/pull/200)
  - 发布：[`velashell-plugins 2.2.5`](https://github.com/VelaShell/velashell-plugins/releases/tag/2.2.5)
- 随包的 AI 插件：Anthropic SDK 升级到 13.18.0，LiveMarkdown.Avalonia 及 Mermaid / Math / Svg 扩展升级到 3.1.0，`minSdkVersion` 抬到 2.2.3；修复子任务最后的进度快照在任务结束前没来得及送达、面板停在旧进度的时序问题。`172da820`、`e8a9b968` · [PR #886](https://github.com/joesdu/VelaShell/pull/886)；`fb134d88`、`b726b487` · [PR #892](https://github.com/joesdu/VelaShell/pull/892)

## 🔐 安全与隐私

- **安装包附构建来源证明**：从本版起，Release 上的每个安装包另附 GitHub 签发的 SLSA 构建来源证明，证明文件出自本仓库的发布流水线、之后没被改过。装好 GitHub CLI 后运行 `gh attestation verify <下载的文件> --repo joesdu/VelaShell` 核对。
  - 它不是代码签名：Windows 照样显示「未知发布者」，SmartScreen 与 macOS 的拦截照旧；`latest.json` 与 `SHA256SUMS.txt` 两份元数据在编辑 Release 时会重写，不带证明。本版是这一步第一次在发布流水线中实际运行。
  - 变更：`e9cff44d` · [PR #892](https://github.com/joesdu/VelaShell/pull/892)
- `ProxyCommand` 在 Windows / Linux 上随 VelaShell 退出一起结束（.NET 11 的 `KillOnParentExit`），不再留下孤儿进程；插件宿主刻意不设此项，以免连插件拉起的外部程序一起结束。`eeef6a37` · [PR #885](https://github.com/joesdu/VelaShell/pull/885)

## 🐛 修复与稳定性

- 本机子进程改用 .NET 11 的进程接口：伪终端启动、本地压缩解压读取输出与等待退出、`xauth` 输出接空设备、按进程号查找进程改用不抛异常的 `TryGetProcessById`，诊断日志释放 `Process.Start` 的返回值。`eeef6a37` · [PR #885](https://github.com/joesdu/VelaShell/pull/885)
- 依赖升级：`VelaShell.PluginSdk` 2.2.3、LiveMarkdown.Avalonia 3.1.0、Microsoft.Extensions.DependencyInjection 11.0.1、System.Security.Cryptography.ProtectedData 11.0.1。`172da820` · [PR #886](https://github.com/joesdu/VelaShell/pull/886)；`fb134d88` · [PR #892](https://github.com/joesdu/VelaShell/pull/892)

## ⚠️ 升级说明 / 不兼容变更

- **管理员终端需要另装插件**：主程序里的「▾」菜单「以管理员身份打开」、本地栏右键的管理员项、命令面板 `local.<id>.admin` 与设置项 `ShowElevatedLocalShells` 均已移除（旧设置文件里的这个键读取时忽略）。要用请在插件商店安装「管理员终端」并建一条「管理员终端」连接。
- 旧布局模板里记着的管理员本地终端不会被降成普通权限打开，而是列在「缺少的标签」里；装好插件、建好连接后重新保存布局即可。
- `src/VelaShell.ElevatedPty`（提权宿主）不再随主程序分发，已搬进插件。`12fb6056` · [PR #892](https://github.com/joesdu/VelaShell/pull/892)

## 📚 文档与生态

- 中英文用户手册已同步：管理员终端插件用法与「从旧版升级」、打开所在位置、导出此连接、系统密钥库孤儿钥、核对下载（`SHA256SUMS.txt` 与构建来源证明）。`df6329e5` · [PR #883](https://github.com/joesdu/VelaShell/pull/883)；`1e640f3a` · [PR #884](https://github.com/joesdu/VelaShell/pull/884)；`eeef6a37` · [PR #885](https://github.com/joesdu/VelaShell/pull/885)；`bbc65efc` · [PR #890](https://github.com/joesdu/VelaShell/pull/890)；`c6d112c7` · [PR #891](https://github.com/joesdu/VelaShell/pull/891)；`12fb6056`、`e9cff44d` · [PR #892](https://github.com/joesdu/VelaShell/pull/892)
- velashell-docs：商店版 PowerShell 管理员入口 [#302](https://github.com/VelaShell/velashell-docs/pull/302)；打开所在目录 [#303](https://github.com/VelaShell/velashell-docs/pull/303)；打开所在位置、商店版 PowerShell 可信位置与 ProxyCommand 随父进程退出 [#304](https://github.com/VelaShell/velashell-docs/pull/304)；新建连接弹窗加宽与孤儿钥 [#305](https://github.com/VelaShell/velashell-docs/pull/305)；导出此连接 [#306](https://github.com/VelaShell/velashell-docs/pull/306)；管理员终端改成插件 [#307](https://github.com/VelaShell/velashell-docs/pull/307)。
- 贡献指南（中英）补充单一功能 PR、性能与 I/O 安全、跨平台兼容性与 AI 辅助代码审核等 PR 质量规则，并纳入解决方案。`f728d1c1`、`44dc24a1` · [PR #887](https://github.com/joesdu/VelaShell/pull/887)；`41b79368` · [PR #888](https://github.com/joesdu/VelaShell/pull/888)

## ✅ 验证

- 合并 #892 后的[主分支 CI](https://github.com/joesdu/VelaShell/actions/runs/48155492630)（`e81d9e70`）在 Windows、Ubuntu、macOS 上的 Debug 构建与测试作业均通过，[CodeQL](https://github.com/joesdu/VelaShell/actions/runs/48155493674) 扫描通过。
- 同一份代码在 dev 上的 [CI](https://github.com/joesdu/VelaShell/actions/runs/48153532288)（`ca8897a5`）只有 Ubuntu 作业通过：
  - Windows：AI 插件测试 `LocalCommand_ExitCodeFollowsNativeCommands_InWindowsPowerShell51` 的 `cmd.exe … 2>&1` 一例被 60 秒的单测上限掐掉。这一例在该类里第一个启动 Windows PowerShell 5.1，承担 runner 上的冷启动：主分支那一轮通过时也要 9.8 秒，其余三例只要 0.3–1.8 秒，本机四例都在 0.4 秒内。用例自己写的 2 分钟等待被 `tests/velashell.runsettings` 的 60 秒上限盖住了。本版开发期间 `72113d6d` 的 CI 里同一例等满 30 秒也失败过，`e8a9b968` 改为等完成通知，但仍受这个 60 秒上限约束。未在本版修复。
  - macOS：6 个用例失败，主分支那一轮都通过。FTP / SFTP 中转与混合大小上传三例是 60 秒超时（这台 runner 整体偏慢：Infrastructure 测试跑了 11 分 44 秒，主分支那一轮是 4 分 20 秒）；另有拿不到进程创建时刻（`TheBaselineCountsRuntimeStartupNotJustMain`）和 AI 设置页拖动排序（`InventoryGripDrag_PersistsDisplayOrder_RowClickStillEdits`）各一例，原因未查。图标视图键入定位 `TypingInIcons_ScrollsTheMatchIntoView_AndMovesFocusThere` 与 `b726b487` 修过的是同一个问题（两次按键间隔超过 1 秒，前缀就过期了），但 `LocalPathPickerIconViewUiTests` 没有一起换成可拨的测试时钟，`eeef6a37` 的 CI 里也这样失败过。这几例都未在本版修复。
- 本版开发过程中其余失败过的 CI，已由本版内的提交修复：
  - LiveMarkdown 3 升级后 Markdown / 公式 / 子任务渲染用例三平台失败（`172da820`、`72113d6d` 的 CI），由 `c4413e4b`、`e8a9b968` 修复；`e8a9b968` 同时修了 Ubuntu 上 `Bridge_DelegatesWaitsForTheReportAndShowsProgress` 暴露的子任务终态进度时序问题。
  - 打开所在位置的 Windows 命令行用例在 Linux / macOS 上用了本机路径分隔符（`eeef6a37` 的 CI），由 `ee102a66` 修复。
  - 认证方式分段宽度用例在 Linux / macOS 上量的是回退的系统字体（`bbc65efc` 的 CI），由 `a56800c4` 修复。
  - SDK 升到 2.2.3 后 AI 插件 `minSdkVersion` 没跟着抬（`UploadContract_HostTestsAndPluginUseTheSamePublishedSdk` 三平台失败），以及 Windows 上远端栏键入定位因按键间隔过期（`12fb6056` 的 CI），由 `b726b487` 修复。
  - macOS 终端双击用例受两次按下的真实间隔影响（`b726b487` 的 CI），由 `ca8897a5` 修复。
- 还有几次单独失败，之后的 CI 都通过了，本版没有改动：
  - macOS 上输出高亮的 `RuleBackground_IsThePaletteColor_AndSelectionStaysOnTop` / `MatchedColumns_CarryTheRuleStyle`（合并 #884、#885、#890 后的主分支 CI）：命中的格上没有画出规则样式。
  - Windows 上纵排标签条的 `SideStrip_ShowsOverflowControlsAtItsFoot_AndScrollsVertically`（合并 #891 后的主分支 CI）：点「往回」后 `Offset.Y` 仍是 96。
  - 这两组的原因都未查。
- 各 PR 作者在本机的构建与测试见各 PR 描述；[PR #892](https://github.com/joesdu/VelaShell/pull/892) 中 `VelaShell.Plugin.Ai.Tests` 本机没跑完、没有结果。CI 不跑 `DockerIntegration` / `CrossPlatform` / `Interop` 三类测试。
- 撰写更新日志时只在本机跑过 `LocalCommand_ExitCodeFollowsNativeCommands_InWindowsPowerShell51`（4 例通过）与 `DockTabStripPlacementUiTests`（12 项通过），没有另行做完整的构建与测试。
- **未验证**：商店版主进程不声明 `allowElevation` 时能否 `runas` 拉起包外的管理员终端插件提权宿主；真实 Linux 文件管理器的选中；装到其它盘的商店版 PowerShell。以上为 CI 作业结果，不代表人工验收。

## 🔗 相关变更

- [宿主完整变更：1.9.7 → 1.9.8](https://github.com/joesdu/VelaShell/compare/1.9.7...1.9.8)
- `c4413e4b`、`72113d6d`：适配 LiveMarkdown 3.0 的公式与表格渲染测试、简化类型引用（[PR #886](https://github.com/joesdu/VelaShell/pull/886)，不改行为）
- `a56800c4`：headless 测试宿主注册 Inter 字体，与生产一致（[PR #890](https://github.com/joesdu/VelaShell/pull/890)，测试）
- `b726b487`：键入定位 UI 用例改用可拨的测试时钟（[PR #892](https://github.com/joesdu/VelaShell/pull/892)，测试）
- `ca8897a5`：终端双击用例不再依赖两次按下的真实间隔，消除 macOS CI 偶发失败（[PR #892](https://github.com/joesdu/VelaShell/pull/892)，仅测试）
