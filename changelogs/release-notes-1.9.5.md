本次更新让 Windows 用户可以只为一个本地终端标签提权，也让跨会话查找命令、分析失败输出和离开电脑时锁住工作区更方便。

## ✨ 重点更新

- **只给需要的终端管理员权限**：在 Windows 标签栏「▾」选择带盾牌的 PowerShell 或 CMD，经 UAC 确认后，只有新开的标签会提权。管理员标签不能加入同步输入，插件和 AI 助手也不能读写它。`14c57f36` · [PR #856](https://github.com/joesdu/VelaShell/pull/856)
- **跨会话查找命令**：按 `Ctrl+Shift+H` 打开命令历史，按命令、主机或目录搜索，也可只看失败记录。双击会把命令插入当前终端，不会替你执行；退出码需要 shell 集成。`5b081c23` · [PR #858](https://github.com/joesdu/VelaShell/pull/858)

## 🖥️ 本地终端

- **选择默认 Shell 和启动目录**：Windows 的标签栏、空工作区和双栏文件视图都能打开本地终端。在「设置 → 终端 → 本地终端」可将标签栏「+」改为打开默认 Shell；不改设置时，它仍会新建远程连接。WSL 可单独设置启动目录。`d2369aaa` · [PR #855](https://github.com/joesdu/VelaShell/pull/855)

## 🧩 插件更新

- **把一个命令块交给 AI 分析**：启用 AI 助手后，右键命令块可将命令、输出片段和退出码附到 AI 面板。它不会自动发送；可以先预览或移除附件，再决定是否提交。宿主的命令块动作接入插件 SDK 2.2.2。`f3911733` · [PR #858](https://github.com/joesdu/VelaShell/pull/858)

## 🔐 安全与隐私

- **主密码锁住整个工作区**：开启主密码后，锁定时会遮住会话、终端和文件栏，已连接的会话在后台继续运行。可设置空闲后自动锁定，Windows 还可跟随系统锁屏；两项默认关闭。`0d76345f` · [PR #859](https://github.com/joesdu/VelaShell/pull/859)
- **快速解锁是可选项**：启用主密码后，可在支持的设备上另行开启 Windows Hello 或 Touch ID，无需每次键入口令。取消系统验证会留在锁屏上，仍可使用主密码或恢复码；Windows Hello 每次解锁都要验证。`555d1ce3` · [PR #857](https://github.com/joesdu/VelaShell/pull/857)；`0d76345f` · [PR #859](https://github.com/joesdu/VelaShell/pull/859)
- **Shell 启动参数不再写入日志**，避免参数中的敏感信息随日志留存。`e4df69fa` · [PR #856](https://github.com/joesdu/VelaShell/pull/856)

## 🐛 修复与稳定性

- 修复解锁完成后锁屏仍遮住主窗口的问题。`162adada` · [PR #859](https://github.com/joesdu/VelaShell/pull/859)
- 修复 Debug 构建因绑定依赖而在启动时崩溃的问题。`f87da9ca` · [PR #855](https://github.com/joesdu/VelaShell/pull/855)

## ⚠️ 升级说明 / 不兼容变更

无需要用户额外操作的不兼容变更。

## 📚 文档与生态

- 中英文用户手册已补充管理员终端的权限边界、命令历史的用法，以及主密码锁屏和快速解锁的操作说明。`14c57f36` · [PR #856](https://github.com/joesdu/VelaShell/pull/856)；`5b081c23` · [PR #858](https://github.com/joesdu/VelaShell/pull/858)；`0d76345f` · [PR #859](https://github.com/joesdu/VelaShell/pull/859)

## ✅ 验证

- [PR #859 的 CI](https://github.com/joesdu/VelaShell/actions/runs/46883099042) 在 Windows、Ubuntu、macOS 上的构建与测试作业均通过。随后[主分支首次 CI](https://github.com/joesdu/VelaShell/actions/runs/46893929015) 中 Ubuntu 的 `Bridge_DelegatesWaitsForTheReportAndShowsProgress` 失败，macOS 作业被取消，Windows 通过。以上为 CI 作业结果，不代表人工验证过 UAC、Windows Hello 或 Touch ID。

## 🔗 相关变更

- [宿主完整变更：1.9.4 → 1.9.5](https://github.com/joesdu/VelaShell/compare/1.9.4...1.9.5)
