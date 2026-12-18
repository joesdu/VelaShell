2.0.4

本次更新聚焦 SSH 文件传输、终端内搜索与插件依赖同步，为需要处理远程文件、检索终端输出并使用 AI 助手的用户带来更完整的 2.0.4 兼容性支持。

## ✨ 重点更新

- **恢复 SSH 终端内 ZMODEM 文件传输**：在支持 ZMODEM 的 SSH 会话中恢复上传与下载能力。
  - 传输由终端会话中的 ZMODEM 协议流触发，文件选择与保存位置仍由宿主界面处理。
  - 不支持 ZMODEM 的远端或非 SSH 会话不会改变原有输入行为。
  - 变更：`7f040d46` · [PR #920](https://github.com/joesdu/VelaShell/pull/920)

- **终端内搜索从当前视口开始**：打开搜索时优先从当前可见位置检索，并补齐匹配模式与结果定位行为。
  - 适用于终端滚动缓冲区中的文本搜索，不会改变远端命令执行。
  - 变更：`02082f92` · [PR #921](https://github.com/joesdu/VelaShell/pull/921)

## 🖥️ 终端与远程连接

### ZMODEM 文件传输

- **恢复传输路由与设置**：SSH 终端重新识别 ZMODEM 会话并提供文件传输进度与结果反馈。
  - 传输设置、文件夹选择和会话取消均沿用宿主现有界面；其他终端输入仍按原流程发送。
  - 变更：`7f040d46` · [PR #920](https://github.com/joesdu/VelaShell/pull/920)

### 终端搜索

- **改善搜索定位**：从当前视口起搜时保持匹配高亮、方向切换和滚动定位的一致性，避免搜索结果在缓冲区中漂移。
  - 变更：`02082f92` · [PR #921](https://github.com/joesdu/VelaShell/pull/921)

## 🧩 插件更新

- **VelaShell Copilot `2.0.4`**：随宿主同步更新 AI 插件的宿主兼容性与 Markdown / Anthropic 依赖。
  - 最低宿主版本提升至 `2.0.4`，最低 SDK 版本保持 `3.1.1`；Avalonia、LiveMarkdown.Avalonia 与 Anthropic 依赖同步到本版本要求。
  - 变更：`ceffd104` · [PR #924](https://github.com/joesdu/VelaShell/pull/924)

## 🐛 修复与稳定性

- **共享凭据试连处理稳定性**：重构设置窗口中的试连处理器，关闭设置窗口时仍会取消订阅，并继续在 UI 线程启动带登录验证的健康检查。
  - 变更：`d5d3f8f6` · [PR #923](https://github.com/joesdu/VelaShell/pull/923)

## ⚠️ 升级说明 / 不兼容变更

- AI 插件的最低宿主版本从 `2.0.2` 提升至 `2.0.4`；使用旧宿主加载本版本 AI 插件会被判定为不兼容。
- 其他插件与用户配置无需额外迁移。

## 📚 文档与生态

- 宿主手册与中英文项目说明随 ZMODEM、终端搜索和依赖兼容性更新同步。
  - 变更：`3a1695c5` · [PR #923](https://github.com/joesdu/VelaShell/pull/923)

## ✅ 验证

- `dotnet test VelaShell/tests/VelaShell.Tests/VelaShell.Tests.csproj -c Debug --filter "FullyQualifiedName~BackspaceWithSplitRemoteEcho_RestoresSuggestionWithoutSubmitting" --no-restore --nologo`：通过（本地定向回归）。
- GitHub Actions CI：先前运行 `50199685855` 仅有一个间歇性 Headless UI 测试失败，随后已请求重新运行；发布流水线的跨平台构建与测试结果以 2.0.4 Release 对应工作流为准。

## 🔗 相关变更

- [PR #920：恢复 SSH 终端内 ZMODEM 文件传输支持](https://github.com/joesdu/VelaShell/pull/920)
- [PR #921：终端内搜索支持从当前视口起搜与体验优化](https://github.com/joesdu/VelaShell/pull/921)
- [PR #924：升级宿主与 AI 插件依赖，提升插件版本至 2.0.4](https://github.com/joesdu/VelaShell/pull/924)
- `ceffd104`：升级宿主与 AI 插件依赖，提升插件版本至 2.0.4
