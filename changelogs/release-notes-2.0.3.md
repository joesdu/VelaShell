本次更新改进了终端目录补全和 Alt 快捷键，减少多分屏操作时误关会话的风险，并支持在关于页手动检查 Microsoft Store 更新。

## ✨ 重点更新

- **逐级补全目录**：输入 `cd ` 后，有多个匹配目录时自动展开列表。用 ↓ 选择，按 Tab 填入目录并查看下一层，不会执行命令。只有一个匹配时只显示行内提示，Tab 仍交给 shell。
  - 需要 shell 上报当前目录。SSH 会话通过 SFTP 读取远端目录；含空格等需要转义的名称请用 shell 原生补全。可在「设置 → 终端 → 输入」关闭「cd 目录候选」。
  - 变更：`4ada1326` · [PR #911](https://github.com/joesdu/VelaShell/pull/911)

- **商店版手动更新**：在「设置 → 关于」点击「检查更新」只查询 Microsoft Store。查到新版后，需另点安装并确认。安装可能重启应用，请先保存工作并等待文件传输完成。
  - 两次查询至少间隔 30 分钟，连续 24 小时内最多 10 次。取消或安装失败后，退出应用前可直接重试安装，无需重新查询。
  - 变更：`03738150` · [PR #915](https://github.com/joesdu/VelaShell/pull/915)

## 🖥️ 窗口与分屏

- **退出前检查所有窗格**：开启「退出应用前确认」后，只要还有标签，关闭主窗口就会要求确认，包括已断开的会话和工具标签。「关闭时最小化托盘」仍优先。
  - 变更：`444d72ea` · [PR #916](https://github.com/joesdu/VelaShell/pull/916)
- **连接改名无需重连**：保存新名称后，各分屏中对应连接的默认标签标题立即更新。自定义标题和其他同名连接不受影响。
  - 变更：`444d72ea` · [PR #916](https://github.com/joesdu/VelaShell/pull/916)

## 🐛 修复与稳定性

- **修复 Alt+B / Alt+F 无法按词移动的问题**：终端现在按 Meta 键发送 Alt+字符组合，支持 bash 等行编辑器的按词移动和删除。AltGr 输入不变。
  - macOS 默认左 Option 用作 Meta，右 Option 用于输入字符。可在「设置 → 终端 → 输入」调整。已绑定为应用快捷键的组合不会传给远端。
  - 变更：`dd80a967` · [PR #918](https://github.com/joesdu/VelaShell/pull/918) · [问题 #917](https://github.com/joesdu/VelaShell/issues/917)

## ⚠️ 升级说明 / 不兼容变更

无需要用户额外操作的不兼容变更。

## 📚 文档与生态

- 中英文用户手册同步补充了目录候选、商店更新、退出确认、标签改名和 Meta 键说明。仓库中的吉祥物设定图也已换为更清晰的版本。
  - 变更：`74294322` · [PR #914](https://github.com/joesdu/VelaShell/pull/914)（设定图）；手册随上述功能一同更新。

## ✅ 验证

- 发布前 `main` 提交 `2fe0ab94` 的 [GitHub Actions CI](https://github.com/joesdu/VelaShell/actions/runs/49770646660) 中，Windows、macOS、Ubuntu 三个平台的构建与测试任务均通过。

## 🔗 相关变更

- `abbe1c1c`、`e7de55e3`：改进输出高亮和组字像素测试的采帧时机 · [PR #911](https://github.com/joesdu/VelaShell/pull/911)
- `0588bbb0`：将 Serilog 日志依赖升级至开发预发行版 · [PR #912](https://github.com/joesdu/VelaShell/pull/912)
- [查看 2.0.2 至 2.0.3 的完整变更](https://github.com/joesdu/VelaShell/compare/2.0.2...2.0.3)
