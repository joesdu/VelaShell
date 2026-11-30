本次更新聚焦 AI 请求缓存稳定性、远程 Agent 协作、SSH 连接能力与便携数据目录。现在可以在绑定 SSH 远程会话的同时执行经批准的本机命令，SSH 支持更多无人交互与复合签名场景，应用也更容易诊断启动问题。

## ✨ 重点更新

- **稳定 AI 提示词缓存前缀**：完善 OpenAI 与 Anthropic 的提示词缓存支持，稳定 IM、图片、工具和 MCP 目录形成的请求前缀，新增缓存诊断与图片引用查询，并改进自定义网关配置。`0bfeb2d7` · [PR #836](https://github.com/joesdu/VelaShell/pull/836)
- **远程会话可同时使用本机 Shell**：桌面 Agent 主动发起的轮次默认提供 `run_local_command`；绑定 SSH 会话时仍可执行经批准的本机命令，同时保留工作区权限、审批、任务跟踪和进程清理机制。`31191426` · [PR #837](https://github.com/joesdu/VelaShell/pull/837)
- **增强 SSH 认证与无人交互连接**：支持 `BatchMode`、ML-DSA-44 / Ed25519 复合主机钥、用户钥、agent 和证书；新增 SFTP 登录横幅显示，并继续严格执行主机密钥校验。`8c67222f` · [PR #838](https://github.com/joesdu/VelaShell/pull/838)
- **支持便携数据目录并改进启动诊断**：可通过可执行文件旁的 `data/.portable` 启用便携数据根；显式数据根优先。启动失败写入 `startup.log`，首次隐藏使用临时托盘提示。`bc2f7f3f` · [PR #839](https://github.com/joesdu/VelaShell/pull/839)

## 🖥️ AI 与 Agent

- AI 请求在添加图片、工具和 MCP 目录后仍尽量保持稳定的缓存前缀，Anthropic 缓存标记不会污染共享历史内容。
- 新增上下文缓存诊断，可帮助定位请求前缀变化和缓存命中问题。
- 外部注入轮次、子 Agent、只读或未选择本地工作区不会获得本机 Shell；本机命令仍受审批和工作区权限约束。

## 🔐 SSH、安全与隐私

- `BatchMode` 会在目标机和跳板机上跳过需要提示的凭据，不会放宽主机密钥校验。
- ML-DSA-44 / Ed25519 复合签名要求两个签名分量均通过验证，并保留经典算法优先级及 FIPS-only 策略。
- SFTP 标签页显示一次脱敏的服务器横幅，不写入日志或命令输出。

## ⚠️ 升级说明

- **使用便携数据目录**：仅当应用可执行文件旁存在 `data/.portable` 时启用便携数据根；显式指定的数据根优先。每个数据根仍使用独立的单实例锁。
- **非交互 SSH 连接**：启用 `BatchMode` 后，必须预先提供所需凭据；交互式提示不会被强行绕过，主机密钥验证仍然生效。
- **本机命令权限**：远程会话中的本机命令只对桌面 Agent 主动发起、选中可读写本地工作区且通过审批的轮次开放。

## 📚 文档与生态

- 中英文用户手册同步补充了本机命令权限、SSH `BatchMode`、复合签名、SFTP 登录横幅和便携数据目录说明。
- SSH 规格与上手指南见 [velashell-docs PR #274](https://github.com/VelaShell/velashell-docs/pull/274)；AI 缓存相关说明见 [velashell-docs PR #273](https://github.com/VelaShell/velashell-docs/pull/273)。

## ✅ 验证

- 当前主分支推送 CI [#46329738285](https://github.com/joesdu/VelaShell/actions/runs/46329738285) 已通过。
- PR #836 包含 AI 提示词缓存、协议线和网关相关定向测试。
- PR #837 已验证宿主与 Agent 测试编译；本机命令测试在原验证环境中受 WindowsApps `pwsh.exe` 别名返回 `Access Denied` 影响，未将其记为通过。
- PR #838 的三组定向 Debug 测试分别通过 145、175、54 项；未运行完整套件或真实 SSH 服务端端到端测试。
- PR #839 的宿主构建无警告和错误，基础设施测试 1,462 项通过、33 项跳过。
- 发布事件将由 GitHub Actions 执行 Windows、macOS 和 Linux 的自包含构建、打包、校验和及更新清单生成。

## 🔗 相关变更

- [1.9.1 → 1.9.2 完整差异](https://github.com/joesdu/VelaShell/compare/1.9.1...1.9.2)
- [PR #836：稳定 AI 提示词缓存前缀并完善网关支持](https://github.com/joesdu/VelaShell/pull/836)
- [PR #837：允许远端会话同时使用本机 Shell](https://github.com/joesdu/VelaShell/pull/837)
- [PR #838：支持 SSH BatchMode、ML-DSA 复合身份签名与 SFTP 登录横幅](https://github.com/joesdu/VelaShell/pull/838)
- [PR #839：支持便携数据目录并改进单实例启动诊断和托盘提示](https://github.com/joesdu/VelaShell/pull/839)
