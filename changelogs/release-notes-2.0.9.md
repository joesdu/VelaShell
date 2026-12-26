本次更新聚焦上传选择效率、终端长会话稳定性与发行包架构收敛，为文件传输用户、长时间运行终端以及需要安装包的用户带来更清晰、更稳定的 2.0.9 版本。

## ✨ 重点更新

- **上传选择窗口列排序**：目录文件较多时，可以直接按文件名、大小或修改时间查找要上传的内容。
  - 在列表视图点击「文件名」「大小」「修改时间」列头排序；目录始终排在文件前，重复点击当前列切换升序 / 降序，当前列显示 ▲ / ▼。
  - 图标视图沿用当前排序结果；文件与文件夹勾选、映射恢复和上传目标行为不变。
  - 变更：`7087cb16` · [PR #948](https://github.com/joesdu/VelaShell/pull/948)

- **终端文本缓存降低长会话 GC 尖峰**：长时间输出高基数日志时，语义高亮与侧栏文本缓存不再达到上限后整表清空。
  - 缓存使用有界 LRU 淘汰，仍保留主题、字体和规则变更时的整体失效行为，不改变终端显示结果。
  - 变更：`4ec90f2f` · [PR #950](https://github.com/joesdu/VelaShell/pull/950)

## 🖥️ 发布与安装

### 支持的 CPU 架构

- **Windows**：x64、arm64。
- **Linux**：x64、arm64。
- **macOS**：arm64。
- 不发布 32 位 x86 包；macOS x64 发行包从本版本起移除。
- 变更：`234559c8` · [PR #948](https://github.com/joesdu/VelaShell/pull/948)

### 自更新与安装包

- **发布清单与本地打包脚本保持一致**：`latest.json` 只登记 Windows x64/arm64、Linux x64/arm64 与 macOS arm64 五个 RID；Windows x86 OpenConsole 资产不再随宿主发布内容布放。
  - Windows 便携包和安装包、Linux tar.gz / AppImage / deb / rpm、macOS tar.gz / dmg 的既有格式保持不变；macOS dmg 仍只用于手动安装，tar.gz 仍是应用内更新资产。
  - 变更：`234559c8` · [PR #948](https://github.com/joesdu/VelaShell/pull/948)

## 🧩 插件更新

- **内置 AI 插件依赖更新**：`VelaShell.Plugin.Ai` 使用的 Anthropic .NET 客户端从 13.23.0 更新到 13.25.0。
  - 该插件随 VelaShell 安装包分发；本次没有单独发布插件仓库版本，AI 功能入口、供应商配置和审批边界不变。
  - 变更：`7e620b52` · [PR #951](https://github.com/joesdu/VelaShell/pull/951)

## 🔐 安全与隐私

- 本版本没有新增外呼、凭据存储或权限边界变化。

## 🐛 修复与稳定性

- **ZMODEM Linux CI 回归时序**：修复一个测试竞态；会话结束事件可能先于后续提示符分发，Linux runner 因此偶发误报失败。测试现在等待实际收到提示符，不改变产品传输路径。
  - 变更：`234559c8` · [PR #948](https://github.com/joesdu/VelaShell/pull/948)

## ⚠️ 升级说明 / 不兼容变更

- macOS x64（Intel）不再提供 2.0.9 安装包；Intel macOS 用户请继续使用 2.0.8，或迁移到 arm64 设备。Windows/Linux x64 与 arm64 不受影响。
- 无需要用户额外操作的数据格式、配置格式或插件 SDK 迁移。

## 📚 文档与生态

- README、中文 / 英文手册及上传选择窗口交互规格同步了列排序和发行架构说明。
- 变更：`7087cb16` · [PR #948](https://github.com/joesdu/VelaShell/pull/948)；[velashell-docs PR #336](https://github.com/VelaShell/velashell-docs/pull/336)

## ✅ 验证

- `dotnet build src/VelaShell.Infrastructure/VelaShell.Infrastructure.csproj --no-restore --nologo`：0 警告 / 0 错误。
- `dotnet test tests/VelaShell.Terminal.Tests/VelaShell.Terminal.Tests.csproj --no-restore --nologo`：738/738 通过。
- `dotnet test tests/VelaShell.Tests/VelaShell.Tests.csproj --filter "FullyQualifiedName~LocalPathPicker" --no-restore --nologo`：23/23 通过。
- PR #948 与 PR #950 的 Windows、Linux、macOS、CodeQL 和 Analyze 检查均通过。
- 2.0.9 Release 发布流水线将在本 Release 发布后构建五个架构目标；发布前未重复运行 Release 专属打包任务。

## 🔗 相关变更

- [PR #948：Add upload picker column sorting](https://github.com/joesdu/VelaShell/pull/948)
- [PR #950：Reduce terminal cache churn with bounded LRU eviction](https://github.com/joesdu/VelaShell/pull/950)
- [PR #951：Dev](https://github.com/joesdu/VelaShell/pull/951)
- `7087cb16`：上传选择窗口列排序。
- `234559c8`：发行架构收敛与 CI 时序修复。
- `4ec90f2f`：终端文本缓存 LRU 淘汰。
- `7e620b52`：Anthropic 客户端依赖更新。