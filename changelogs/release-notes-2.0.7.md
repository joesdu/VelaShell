本次更新修复了会话日志中的颜色转义和命令行编辑痕迹。现在用文本编辑器打开日志，就能直接阅读提示符、编辑后的命令回显和终端输出。

## ✨ 重点更新

- **会话日志改为 UTF-8 纯文本**：在「设置 → 常规 → 数据与存储」开启会话日志后，新连接的 `session-*.log` 不再写入颜色指令、窗口标题等终端控制序列。
  - 例如，先输入 `echo ''`，再把光标移到引号之间输入 `zhongwen`，日志里显示的是 `echo 'zhongwen'`，而不是逐次重绘的引号和退格符。
  - 变更：`e8a5fe60` · [PR #942](https://github.com/joesdu/VelaShell/pull/942) · [问题 #941](https://github.com/joesdu/VelaShell/issues/941)

## 🔐 安全与隐私

- **仍只记录对端输出**：不单独采集键盘输入，不回显的口令不会因本次改动写入日志。启用「遮盖口令与令牌」时，日志先还原文本行，再按规则遮盖敏感内容。分享前仍请检查文件。
  - 变更：`e8a5fe60` · [PR #942](https://github.com/joesdu/VelaShell/pull/942)

## 🐛 修复与稳定性

- **正确处理分段到达的字符和行内编辑**：即使中文字符或控制序列分多次到达，日志也会接续解析。回车、退格、光标左右移动和擦除会更新当前行，换行时写入结果；会话结束时补写最后未换行的文本。
  - 变更：`e8a5fe60` · [PR #942](https://github.com/joesdu/VelaShell/pull/942)

## ⚠️ 升级说明 / 不兼容变更

- 会话日志仍默认关闭，已有日志不会重写。若脚本依赖原始 ANSI 序列或按远端字符集读取日志，请改按 UTF-8 纯文本处理新文件。
- 纯文本日志不还原全屏程序的动态画面。需要查看颜色、光标移动和操作过程时，请使用「设置 → 安全审计」中的会话录制；回放和 `.cast` 导出仍保留 VT 控制序列。

## 📚 文档与生态

- 中英文用户手册第 14 节和宿主架构说明已同步区分纯文本日志与可回放的会话录制。
  - 变更：`e8a5fe60` · [PR #942](https://github.com/joesdu/VelaShell/pull/942)；`5236f9a` · [velashell-docs PR #335](https://github.com/VelaShell/velashell-docs/pull/335)

## ✅ 验证

- Windows 本地 Debug 定向测试：会话日志、敏感内容遮盖、主窗口采集、会话录制及 AI 面板焦点测试共 187 项通过，0 失败、0 跳过。
- [PR #942 的 CI](https://github.com/joesdu/VelaShell/actions/runs/51161971071)：Windows、Ubuntu、macOS 三个平台的构建与测试任务均通过。常规 CI 不包含需要专用环境的 DockerIntegration、CrossPlatform 和 Interop 测试。
- [合并后的 CI](https://github.com/joesdu/VelaShell/actions/runs/51233462122)：Windows、Ubuntu 通过；macOS 首次运行的 AI 面板焦点测试 `RegionPointer_WithRegionFocusStaysExpandedUntilFocusLeaves` 失败，发布说明归档时重跑任务仍在等待可用的 GitHub 执行器。

## 🔗 相关变更

- [PR #942：修复会话日志中的 ANSI 与行编辑控制字符](https://github.com/joesdu/VelaShell/pull/942)（`e8a5fe60`）
- [查看 2.0.6 至 2.0.7 的完整变更](https://github.com/joesdu/VelaShell/compare/2.0.6...2.0.7)
