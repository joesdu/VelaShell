2.0.5

本次更新聚焦项目维护状态标识、关于页文档同步与 SSH 大窗口兼容性核验，为用户提供更准确的项目状态信息，并确认连接到大通道窗口服务器时的流控行为符合 RFC 4254。

## ✨ 重点更新

- **关于页维护状态标识**：设置 → 关于页版本号旁的状态标记从「开发中」改为「维护中」，英文及其他语言同步改为维护阶段文案。
  - 打开设置 → 关于即可看到新的状态标记；更新检查、安装、日志和诊断入口的行为不变。
  - 该标记说明 VelaShell 已进入维护阶段，不代表停止修复或安全更新。
  - 变更：`00c0c66a` · [PR #930](https://github.com/joesdu/VelaShell/pull/930)

## 🖥️ 设置与界面

### 关于页

- **状态文案与手册同步**：关于页的五语资源以及中英文用户手册均已更新，避免界面状态与说明文档不一致。
  - 适用于 Windows、Linux 与 macOS 的所有语言设置；不改变版本号来源或更新流程。
  - 变更：`00c0c66a` · [PR #930](https://github.com/joesdu/VelaShell/pull/930)

## 🐛 修复与稳定性

- **SSH 大窗口兼容性核验**：针对 `tmds/Tmds.Ssh#545` 与已合并的 [PR #546](https://github.com/tmds/Tmds.Ssh/pull/546) 复核 VelaShell.Ssh 的实现。
  - VelaShell.Ssh 已使用 `uint32` 表示通道发送窗口，接受最高 `2^32 - 1` 的初始窗口，并在 WINDOW_ADJUST 造成溢出时按协议错误断开；远端最大报文长度也会按本端限制校验。因此本版本无需重复移植该修复。
  - 该核验覆盖 2 GiB 及以上初始窗口的兼容性边界；不会改变现有 SSH 连接配置或服务器要求。
  - 变更：`00c0c66a` · [PR #930](https://github.com/joesdu/VelaShell/pull/930)

## ⚠️ 升级说明 / 不兼容变更

- 无需要用户额外操作的不兼容变更。

## 📚 文档与生态

- **关于页界面规格同步**：velashell-docs 的中英文界面规格补充了版本号旁「维护中」/“Maintained”状态标记。
  - 变更：[velashell-docs PR #331](https://github.com/VelaShell/velashell-docs/pull/331)

## ✅ 验证

- `dotnet test tests\VelaShell.Tests\VelaShell.Tests.csproj -c Debug --filter "FullyQualifiedName~AboutPageDiagnosticsUiTests" --no-restore --nologo -p:UseSharedCompilation=false`：通过，2 个测试。
- `dotnet test tests\VelaShell.Ssh.Tests\VelaShell.Ssh.Tests.csproj -c Debug --filter "FullyQualifiedName~ChannelTests|FullyQualifiedName~SessionFailureTests" --no-restore --nologo -p:UseSharedCompilation=false`：通过，112 个测试。
- 未运行完整解决方案测试、Docker 集成测试及跨平台互操作测试；本次变更仅涉及资源文案、手册与界面规格，定向测试已覆盖相关 UI，并复核 SSH 通道回归集。

## 🔗 相关变更

- [PR #930：维护关于页状态并准备 2.0.5](https://github.com/joesdu/VelaShell/pull/930)
- [velashell-docs PR #331：同步关于页维护状态文案](https://github.com/VelaShell/velashell-docs/pull/331)
- `00c0c66a`：更新关于页维护状态文案、五语资源与中英文手册。
