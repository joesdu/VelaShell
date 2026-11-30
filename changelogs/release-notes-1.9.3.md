本次更新聚焦插件管理操作布局、发布构建兼容性与第一方插件能力，为插件维护和 RDP / S3 使用场景带来更清晰的操作体验、更稳定的调试环境与更可靠的插件运行表现。

## ✨ 重点更新

- **插件更新操作更清晰**：更新按钮现在与常用操作同排，并位于「查看日志」左侧，插件管理页在不同操作可用性下仍保持列宽和按钮对齐。
  - 更新按钮独占一列，不会因其他操作不可用而换行或改变其他插件行的对齐方式。
  - 新增布局回归测试，覆盖按钮位置、跨行对齐和窗口边界。
  - 变更：`bd30ffb5` · [PR #841](https://github.com/joesdu/VelaShell/pull/841)

- **停用未签名的 Satori GC 发布 SDK**：暂时移除 `PublishWithSatoriGC` 对 VelaShell 和隔离插件宿主发布项目的影响，避免 Visual Studio 调试插件时出现异常。
  - 原配置以注释形式保留，待该 SDK 获得微软签名后可以恢复。
  - 变更：`4164e2ad` · [PR #842](https://github.com/joesdu/VelaShell/pull/842)

## 🖥️ 插件管理

### 更新操作布局

- **常用操作排列更稳定**：插件列表中的更新按钮固定在查看日志按钮左侧，同一列在不同插件状态下保持共享宽度。
  - 没有可用操作的插件不会挤压或重新排列其他插件的按钮。
  - 变更：`bd30ffb5` · [PR #841](https://github.com/joesdu/VelaShell/pull/841)

## 🧩 插件更新

- **VelaShell/velashell-plugins `2.2.3`**：第一方插件 Release 已同步发布，插件管理和插件商店可以使用同一版本列车获取本版本插件。
  - 发布页：[velashell-plugins 2.2.3](https://github.com/VelaShell/velashell-plugins/releases/tag/2.2.3)，包含 9 个签名 `.vpx` 分发包及 `SHA256SUMS.txt`。
  - **RDP 音频播放更稳定**：默认启用本地音频播放（除非显式关闭），限制待播放音频积压，保持确认顺序；新音频到达时唤醒播放线程，并为较长 PCM 音频块保留缓冲空间，同时加入播放时序诊断与回归测试。
    - 变更：`9f53d787` · [velashell-plugins PR #192](https://github.com/VelaShell/velashell-plugins/pull/192)
  - **RDP 重定向状态封装更严格**：将待处理会话重定向状态统一收敛到私有字段 `_pendingRedirection`，保持一次性重定向与自动重连行为不变。
    - 变更：`9778493f` · [velashell-plugins PR #192](https://github.com/VelaShell/velashell-plugins/pull/192)
  - **S3 SDK 升级**：S3 插件及测试工程统一使用 `AWSSDK.S3` 4.1.3，减少开发验证和发布构建之间的依赖漂移。
    - 变更：`9f8c6473` · [velashell-plugins PR #193](https://github.com/VelaShell/velashell-plugins/pull/193)

## 🐛 修复与稳定性

- **调试发布兼容性**：停用尚未获得微软签名的 Satori GC SDK，避免其参与宿主或隔离插件宿主的发布过程时干扰 Visual Studio 调试。
  - 不影响应用的常规运行时功能；后续待 SDK 签名状态明确后再评估恢复。
  - 变更：`4164e2ad` · [PR #842](https://github.com/joesdu/VelaShell/pull/842)

## ⚠️ 升级说明 / 不兼容变更

- 插件管理页仅调整更新相关按钮的位置和列布局，不改变插件安装、更新、卸载或日志查看流程。
- 第一方插件请按需更新到 [velashell-plugins 2.2.3](https://github.com/VelaShell/velashell-plugins/releases/tag/2.2.3)；S3 插件随版本使用 `AWSSDK.S3` 4.1.3，常规用户无需额外迁移。
- 没有需要用户额外操作的不兼容变更。

## 📚 文档与生态

- 第一方插件仓库已发布 `2.2.3`，并将 RDP 音频、重定向状态和 S3 SDK 更新同步到插件 Release 说明。
  - 变更：[`velashell-plugins 2.2.3`](https://github.com/VelaShell/velashell-plugins/releases/tag/2.2.3) · [插件仓库完整差异](https://github.com/VelaShell/velashell-plugins/compare/2.2.2...2.2.3)
- 本次 Release 同步新增「插件更新」章节模板，后续宿主发版可在单独章节中记录跨仓库插件版本、发布页、提交和 PR。
- 变更：`16432d0e` · [PR #843](https://github.com/joesdu/VelaShell/pull/843)

## ✅ 验证

- 主分支合并 PR #842 后的推送 CI [#46449188835](https://github.com/joesdu/VelaShell/actions/runs/46449188835)：通过。
- `velashell-plugins` 2.2.3 发布流水线 [#46452732627](https://github.com/VelaShell/velashell-plugins/actions/runs/46452732627)：构建、测试、签名、9 个插件资产上传、版本同步和插件市场发布均通过。
- 本 Release 发布后将由 GitHub Actions 执行 Windows、macOS 和 Linux 的自包含构建、打包、校验和及更新清单生成；发布流水线结果以对应运行记录为准。

## 🔗 相关变更

- [PR #841：将插件更新按钮移至常用操作左侧](https://github.com/joesdu/VelaShell/pull/841) · `bd30ffb5`
- [PR #842：停用未签名的 Satori GC SDK](https://github.com/joesdu/VelaShell/pull/842) · `4164e2ad`
- [velashell-plugins 2.2.3 Release](https://github.com/VelaShell/velashell-plugins/releases/tag/2.2.3)
- [1.9.2 → 1.9.3 完整差异](https://github.com/joesdu/VelaShell/compare/1.9.2...1.9.3)
