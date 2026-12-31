本次更新聚焦 SonnetDB 数据恢复、启动稳定性与插件运行时可靠性，为长时间运行、网络文件系统部署和插件扩展场景带来更稳妥的 2.1.0 版本。

## ✨ 重点更新

- **SonnetDB 多跳段替换链自愈**：数据库遇到历史多跳段替换链时，可在开库阶段自动修复并继续提供已有数据。
  - 覆盖检查点段经历多次替换、连续删除测量表等场景；运行期删除测量表后也会及时折叠替换链，降低后续开库失败风险。
  - 修复只处理校验通过且已提交的替换记录，不凭空创建未经引擎提交的关系；恢复失败时仍保持阻断，不静默丢弃数据。
  - 变更：`3d3981e5` · [PR #953](https://github.com/joesdu/VelaShell/pull/953)

- **启动期数据库锁冲突处理**：数据库被其他进程占用时，启动会给出可读提示并干净退出，而不是显示原始崩溃框。
  - 识别 `sonnetdb.lock`、`keyspace.lock`、时序 WAL 与 KV WAL 锁文件；普通致命启动错误只写入一次崩溃诊断，避免重复落盘。
  - 变更：`dc657259` · [PR #955](https://github.com/joesdu/VelaShell/pull/955)

## 🖥️ 数据存储与启动

### SonnetDB 5.4.0

- **升级 SonnetDB.Core 至 5.4.0**：使用上游提供的根目录生命周期锁修复，减少 Linux NFSv3 等文件系统上同一进程自锁冲突导致的启动失败。
  - VelaShell 仍对无法提供可靠跨进程锁语义的文件系统保持失败关闭；本版本不宣称替代真实 NFSv3 现场验收。
  - 变更：`fac89766` · [PR #956](https://github.com/joesdu/VelaShell/pull/956)

## 🧩 插件更新

- **插件延迟加载上下文保持有效**：插件宿主进程在退出前持有可收集 AssemblyLoadContext，垃圾回收后仍可按需加载插件依赖程序集。
  - 适用于插件激活后延迟加载依赖的场景；插件进程退出时仍按原流程释放连接和返回退出码。
  - 变更：`e1928360` · [PR #957](https://github.com/joesdu/VelaShell/pull/957)

- **MCP 请求失败返回明确的 HTTP 500**：AI 插件处理 MCP 请求发生内部异常时，客户端会收到 JSON-RPC 内部错误和 HTTP 500，而不是无响应结束。
  - 客户端已断开或响应头已发送时不再尝试二次写入；原有日志记录保持不变。
  - 变更：`e1928360` · [PR #957](https://github.com/joesdu/VelaShell/pull/957)

- **ReactiveUI.Binding.Avalonia 升级至 13.0.0**：随插件宿主与 Avalonia 绑定依赖更新，插件 UI 入口保持不变。
  - 变更：`e1928360` · [PR #957](https://github.com/joesdu/VelaShell/pull/957)

## 🔐 安全与隐私

- 本版本没有新增外呼、凭据存储或权限边界变化；数据库锁无法可靠保证时仍按失败关闭处理。

## 🐛 修复与稳定性

- **多次测量表删除后的开库失败**：修复替换清单被过早剪枝后，检查点校验把可恢复数据库误判为损坏的问题。
  - 变更：`3d3981e5` · [PR #953](https://github.com/joesdu/VelaShell/pull/953)

- **启动锁冲突误判与重复崩溃日志**：补齐根目录锁、KV 锁和 WAL 锁的识别，并避免同一启动异常生成两份崩溃日志。
  - 变更：`dc657259` · [PR #955](https://github.com/joesdu/VelaShell/pull/955)

## ⚠️ 升级说明 / 不兼容变更

- SonnetDB.Core 随应用升级至 5.4.0；已有数据库由应用按现有迁移与自愈路径打开。
- 无需要用户额外操作的数据格式、配置格式、插件 SDK 或命令行迁移。

## 📚 文档与生态

- 本次 Release 正文已归档到 VelaShell 仓库 `changelogs/release-notes-2.1.0.md`。
- 变更：`0b905736` · 2.1.0 发布前兼容 SonnetDB 5.4.0 的段替换回归测试。

## ✅ 验证

- `dotnet build src/VelaShell.Infrastructure/VelaShell.Infrastructure.csproj --no-restore --nologo -warnaserror`：通过，0 警告 / 0 错误。
- `dotnet test tests/VelaShell.Infrastructure.Tests/VelaShell.Infrastructure.Tests.csproj --no-restore --nologo --filter "FullyQualifiedName~SonnetDbSegmentReplacementRepairTests"`：通过，5/5。
- `dotnet test tests/VelaShell.Tests/VelaShell.Tests.csproj --no-restore --nologo --filter "FullyQualifiedName~ProgramStartupErrorHandlingTests"`：通过，8/8。
- `dotnet test tests/VelaShell.Infrastructure.Tests/VelaShell.Infrastructure.Tests.csproj --no-restore --nologo`：通过，1576/1576 已执行测试通过，43 项按环境跳过。
- GitHub Actions 的跨平台 CI 与 Release 专属打包任务在 Release 发布后由 `.github/workflows/release.yml` 执行；本地未重复运行 Release 专属打包任务。

## 🔗 相关变更

- [PR #953：修复 SonnetDB 多跳段替换链开库失败并补充自愈与回归测试](https://github.com/joesdu/VelaShell/pull/953)
- [PR #955：修复启动期 SonnetDB 锁冲突漏判与崩溃日志重复落盘](https://github.com/joesdu/VelaShell/pull/955)
- [PR #956：fix(release): use SonnetDB 5.4.0 for startup lock fix](https://github.com/joesdu/VelaShell/pull/956)
- [PR #957：修复插件加载上下文卸载并升级依赖](https://github.com/joesdu/VelaShell/pull/957)
- `3d3981e5`：SonnetDB 多跳段替换链自愈与回归测试。
- `dc657259`：启动期数据库锁冲突分类与单次崩溃诊断。
- `fac89766`：SonnetDB.Core 升级至 5.4.0。
- `e1928360`：插件加载上下文、MCP 错误响应与 ReactiveUI 依赖更新。
