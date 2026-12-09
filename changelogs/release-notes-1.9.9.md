本次更新把管理员终端从插件收回主程序：Windows 上又可以直接从「▾」菜单、本地栏和命令面板以管理员身份打开本地 Shell，商店版则和关闭应用内更新一样按商店包身份整体关闭这项功能。插件 SDK 同步升到 3.0.0。

## ✨ 重点更新

- **管理员终端回到主程序**：1.9.8 把管理员终端做成了插件，这个方案走不通，现在恢复为主程序内置（仅 Windows），不再需要另装插件。
  - 入口回到 1.9.8 之前的位置：标签栏「▾」菜单末尾的「以管理员身份打开」、本地栏右键子菜单、命令面板 `local.<id>.admin`，列出装在 System32 / Program Files 或商店版 PowerShell 受保护包目录里的 PowerShell 7 / Windows PowerShell / CMD。每个标签单独弹一次 UAC，只有这个标签是管理员权限，VelaShell 本身和其它标签仍是普通权限。
  - 管理员标签照旧隔离：标签头显示警示色盾牌，不进同步输入，插件与 AI 助手读写不到，命令块不列插件动作；布局还原时停在「需要管理员授权」，按 Enter 或点「重新连接」才弹 UAC。
  - 「设置 → 终端 → 本地终端 → 提供「以管理员身份运行」入口」开关回来了，默认开；组策略 `DisableElevatedLocalShell` 照旧可以整体禁用。
  - 变更：`c8cce30e` · [PR #894](https://github.com/joesdu/VelaShell/pull/894)

- **商店版按包身份关闭管理员终端**：Microsoft Store 不批准管理员终端需要的受限能力 `allowElevation`，商店版照旧不带提权宿主。
  - 主程序以商店包身份运行时，整项功能直接判为不可用：菜单入口、命令面板、设置开关和布局里的管理员标签都不出现。判断依据与商店版关闭应用内更新相同。
  - 便携版与 exe 安装版不受影响。打包脚本仍会删掉误入商店包的提权宿主，并在任何一层目录里还残留提权宿主（包括 1.9.8 的插件版宿主）时报错。
  - 变更：`c8cce30e` · [PR #894](https://github.com/joesdu/VelaShell/pull/894)

## 🧩 插件更新

- **velashell-plugins `2.2.6`**：管理员终端插件（`velashell.elevated-terminal`）下架，其余第一方插件统一发布为 `2.2.6`。
  - **删掉管理员终端插件**：插件、它带的提权宿主与测试，以及只为它设的「不推插件市场」机制一并移除。2.2.5 Release 上它的安装包也已撤下。
    - 变更：[velashell-plugins PR #203](https://github.com/VelaShell/velashell-plugins/pull/203)
  - **依赖更新**：插件改用插件 SDK 3.0.0 编译；S3 插件带上 `System.IO.Hashing` 11.0.1，修正 AWSSDK 校验和路径的运行时依赖。
    - 变更：[velashell-plugins PR #204](https://github.com/VelaShell/velashell-plugins/pull/204)
  - 发布：[`velashell-plugins 2.2.6`](https://github.com/VelaShell/velashell-plugins/releases/tag/2.2.6)
- **随包的 AI 插件 `1.9.9`**：改用插件 SDK 3.0.0（`apiLevel` 3，`minHostVersion` 1.9.9），Microsoft.Extensions.AI 与 Microsoft.Extensions.AI.OpenAI 升级到 11.1.0。`23f24e3d` · [PR #895](https://github.com/joesdu/VelaShell/pull/895)

## 🔐 安全与隐私

- **拒绝插件注册「提权终端会话」**：插件 SDK 3.0.0 删掉了 1.9.8 为管理员终端插件加的 `ProtocolFeatures.Elevated`。主程序不再为插件协议做提权隔离，并按数值拒绝注册仍声明这一位的协议：装过 1.9.8 管理员终端插件的机器上，它会显示激活失败，而不是把管理员 Shell 当成普通标签打开（那样同步输入、其它插件和 AI 都能写进去）。
  - 变更：`c8cce30e` · [PR #894](https://github.com/joesdu/VelaShell/pull/894)

## 🐛 修复与稳定性

- 依赖升级：`VelaShell.PluginSdk` / `VelaShell.PluginSdk.Testing` 3.0.0，主程序支持的插件 `apiLevel` 随之升到 3；声明 `apiLevel` 1、2 的插件照常加载。`23f24e3d` · [PR #895](https://github.com/joesdu/VelaShell/pull/895)

## ⚠️ 升级说明 / 不兼容变更

- **装过「管理员终端」插件的，请在插件管理里卸载它**：新版本不再接受它注册协议，插件会显示激活失败，用它建的「管理员终端」连接也打不开。改用「▾」菜单或本地栏右键的「以管理员身份打开」即可。
- 1.9.8 里按「缺少的标签」报缺的旧布局模板，现在又能还原成「需要管理员授权」的管理员标签。
- 1.9.8 读入时忽略的设置项 `ShowElevatedLocalShells` 重新生效；1.9.8 新写出的设置文件里没有这一项，按默认值（开）处理，不需要迁移。
- **插件开发者**：插件 SDK 3.0.0 是破坏性版本（`apiLevel` 3），删掉了 `ProtocolFeatures.Elevated`。声明 `apiLevel: 3` 的插件需要 VelaShell 1.9.9 及以上；用到 `Elevated` 的插件需要去掉这一位才能编译。

## 📚 文档与生态

- 中英文用户手册 §7.1 恢复内置管理员终端的说明，补充商店版判断依据与「从 1.9.8 升级」。`c8cce30e` · [PR #894](https://github.com/joesdu/VelaShell/pull/894)
- 插件 SDK：[`velashell-plugin-sdk 3.0.0`](https://github.com/VelaShell/velashell-plugin-sdk/releases/tag/3.0.0) 删掉 `ProtocolFeatures.Elevated`，`apiLevel` 提升为 3（[velashell-plugin-sdk PR #66](https://github.com/VelaShell/velashell-plugin-sdk/pull/66)）。
- velashell-docs：管理员终端回到内置，交互规格、设置项审计、SDK 参考与打包发布中英同步 [#310](https://github.com/VelaShell/velashell-docs/pull/310)；SDK 3.0.0 发布后 SDK 参考与设置项审计同步 [#311](https://github.com/VelaShell/velashell-docs/pull/311)。

## ✅ 验证

- 合并 #895 后的[主分支 CI](https://github.com/joesdu/VelaShell/actions/runs/48228789690)（`24abdb3d`）：
  - 第一次运行 Windows、Ubuntu 通过；macOS 只有输出高亮用例 `MatchedColumns_CarryTheRuleStyle` 失败（1.9.8 验证一节记过的偶发失败，此前在主分支上失败过 3 次），其余 macOS 测试全部通过。
  - 重跑失败的 macOS 作业后通过，三个平台的 Debug 构建与测试均通过。该用例的原因仍未查，本版没有改动它。
  - CodeQL 扫描通过。
- 合并 #894 后的[主分支 CI](https://github.com/joesdu/VelaShell/actions/runs/48214636763)（`c2742e03`）三个平台均通过，CodeQL 通过。
- #894 在本机（Windows）：`dotnet build VelaShell.slnx` 0 警告 0 错误；`dotnet test VelaShell.slnx` 除 `VelaShell.Plugin.Ai.Tests` 的 7 个 `LocalCommand_*` 外全部通过。这 7 个是本机从测试进程启动 `WindowsApps` 下的 pwsh 执行别名报「拒绝访问」，在未改动的 HEAD 上同样失败，CI 上通过。#895 没有在本机另跑完整测试。
- 新增测试：`ElevatedLocalShellTests.Availability_PackagedApp_TurnsTheFeatureOffBeforeAnyOtherCheck`（商店版关闭）、`PluginProtocolTests.ProtocolsCapability_RejectsTheRetiredElevatedFeature`（拒绝注册停用的那一位）。
- CI 不跑 `DockerIntegration` / `CrossPlatform` / `Interop` 三类测试。
- **未验证**：没有安装真实的商店包确认管理员入口不出现；UAC 提权没有实机点过；velashell-plugins 2.2.6 用 SDK 3.0.0 编译、清单仍写 `apiLevel` 2，在 1.9.8 及更早的主程序上能否加载没有测试。以上为 CI 作业结果，不代表人工验收。

## 🔗 相关变更

- [宿主完整变更：1.9.8 → 1.9.9](https://github.com/joesdu/VelaShell/compare/1.9.8...1.9.9)
- [PR #894：管理员终端回到宿主内置，商店版按包身份关闭](https://github.com/joesdu/VelaShell/pull/894)
- [PR #895：升级依赖包（插件 SDK 3.0.0、Microsoft.Extensions.AI 11.1.0）](https://github.com/joesdu/VelaShell/pull/895)
