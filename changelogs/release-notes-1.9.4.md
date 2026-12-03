本次更新修复 Windows 本地终端启动后立即退出的问题，让 AI 工作区清单可整理，并补齐 SSH 与隧道的诊断日志。第一方插件同步发布 2.2.4，按需安装，不随宿主预装。

## ✨ 重点更新

- **Windows 本地终端不再因宿主输入输出重定向而闪退**：本地 Shell 通过伪控制台接收键盘输入、返回输出，不再误用宿主的标准句柄。断开后的操作卡片也会为不同语言的按钮留足空间。`86181f8c` · [PR #849](https://github.com/joesdu/VelaShell/pull/849)
- **AI 工作区可以从清单移除**：在下拉列表点击目录右侧的 × 即可，不会删除磁盘文件。移除当前目录会退回「不使用本地工作区」；协作接入窗口现在也能按 Esc 关闭。`94daf308` · [PR #846](https://github.com/joesdu/VelaShell/pull/846)

## 🖥️ 界面与诊断

- **按钮样式统一**：对话框和工具栏改用小圆角矩形，统一同一操作栏的按钮高度和间距。`1af96f5c` · [PR #848](https://github.com/joesdu/VelaShell/pull/848)
- **排查连接问题时有日志可查**：SSH 和隧道服务的诊断信息进入宿主日志。可用 `VELASHELL_LOG_LEVEL` 调整详细程度；远程编辑日志仍单独存放，不会默认进入诊断包。`15d88948` · [PR #850](https://github.com/joesdu/VelaShell/pull/850)
- **运行依赖更新**：宿主 Avalonia 升至 12.2.1，与插件 2.2.4 的目标版本对齐；AI 插件使用的 Anthropic SDK 升至 13.16.0。`6f58e260` · [PR #851](https://github.com/joesdu/VelaShell/pull/851)；`fa923230` · [PR #852](https://github.com/joesdu/VelaShell/pull/852)

## 🧩 插件更新

[第一方插件 2.2.4](https://github.com/VelaShell/velashell-plugins/releases/tag/2.2.4) 已发布到插件商店，也可下载签名 `.vpx` 后手动安装。

- **Docker 面板与 MongoDB 工作台**：从面板保存容器文件会保留权限与所有者；MongoDB 连接串的口令改存密钥库，经 SSH 跳板连接时不再绕过跳板直连。`26e9cae` · [插件 PR #196](https://github.com/VelaShell/velashell-plugins/pull/196)
- **Telnet、串口与 VNC**：修复本地回显的换行与退格；串口限速发送不再阻塞界面。VNC 播放会跳过积压的过期音频，减少声音落后画面的时间。`d23e8d3`、`2d672b8` · [插件 PR #195](https://github.com/VelaShell/velashell-plugins/pull/195)

## ⚠️ 升级说明 / 不兼容变更

- 宿主无需手动迁移。单独升级 MongoDB 插件时注意：`mongodb+srv://` 与 SSH 跳板不能组合使用，现在会明确报错。`26e9cae` · [插件 PR #196](https://github.com/VelaShell/velashell-plugins/pull/196)

## 📚 文档与生态

- 手册补充了终端压缩的跨通道风险及应保持关闭的场景；README 补齐了 1.9.0 至 1.9.3 的功能索引。`c54da717` · [PR #844](https://github.com/joesdu/VelaShell/pull/844)；`d0b17cb0` · [PR #845](https://github.com/joesdu/VelaShell/pull/845)

## ✅ 验证

- Windows 本地运行 `ConPtyShellStreamTests`：5 项通过，0 项跳过，覆盖交互输入、子进程输出和退出。未在本地重跑宿主全量测试。
- 插件 2.2.4 的[发布流水线](https://github.com/VelaShell/velashell-plugins/actions/runs/46703670430)通过，已核对 8 个 `.vpx` 及 `SHA256SUMS.txt`。

## 🔗 相关变更

- [宿主完整变更：1.9.3 → 1.9.4](https://github.com/joesdu/VelaShell/compare/1.9.3...1.9.4)
- [插件完整变更：2.2.3 → 2.2.4](https://github.com/VelaShell/velashell-plugins/compare/2.2.3...2.2.4)
