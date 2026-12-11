本次更新聚焦插件 worker：插件可以把没有界面的后台逻辑放进独立的 PluginHost 子进程，界面仍留在主进程；AI 的对外 MCP 服务端率先迁入 worker。另修复主密码设置状态被晚到的旧刷新覆盖，以及对外 MCP 拒绝请求时 Linux / macOS 客户端收不到 401 / 403 两个问题。插件 SDK 同步升到 3.1.0。

## ✨ 重点更新

- **插件 worker：界面留在主进程，后台逻辑进独立进程**：插件作者可以把监听、长任务、外部服务这类没有界面的逻辑放进单独的 PluginHost 子进程，插件面板与交互仍在主进程，后台逻辑出问题时不至于拖住界面。
  - 进程内插件通过 SDK 3.1.0 的 `context.Workers.StartAsync(entryType)` 启动同一入口程序集里公开、非抽象的 `IPluginWorker`。worker 进程不初始化 Avalonia，打开面板会报不支持，消息中心通知照常可用。
  - 每个插件最多同时运行 4 个 worker；显式停用插件、卸载插件或退出应用会回收它的全部 worker。worker 正在运行时，插件不会被当作空闲自动回收。
  - 宿主侧单次调用最多等 30 秒。调用方取消或宿主侧超时会终止整个 worker，该 worker 上的并发调用可能一起受影响；worker 业务代码自己抛出的超时 / 取消异常原样返回，不会杀进程。失败的调用不自动重放。
  - worker 有自己的一份能力实例（生命周期、事件订阅、传输资源），存储、机密与日志和插件本体共用；不提供协议、工作台、终端视图。进程隔离不等于操作系统沙箱。
  - 变更：`e035a43b` · [PR #902](https://github.com/joesdu/VelaShell/pull/902)

- **AI 对外 MCP 服务端迁入 worker**：开启「对外 MCP 服务端」时，端口监听与工具执行在单独的 PluginHost 子进程里跑，MCP 配置页、聊天、Agent UI 与 IM 桥接仍在主进程。
  - 关闭 MCP 会退出 worker；改配置后复用还活着的 worker，worker 已经退出则下次重载重新拉起。
  - 宿主不支持 worker 时（例如没有宿主的测试上下文）退回进程内运行；设置项、监听地址、鉴权方式与工具行为都不变。
  - 开启后任务管理器里会多一个 `VelaShell.PluginHost` 子进程，关闭 MCP、停用插件或退出应用后回收。已有工具调用的远程副作用不会因为 worker 退出而回滚。
  - 变更：`e035a43b` · [PR #902](https://github.com/joesdu/VelaShell/pull/902)

## 🧩 插件更新

- **随包的 AI 插件 `2.0.1`**：改用插件 SDK 3.1.0（`apiLevel` 3、`minSdkVersion` 3.1.0），`minHostVersion` 抬到 2.0.1；对外 MCP 服务端按上面的方式运行在 worker 里。
  - Anthropic SDK 从 13.18.0 升到 13.20.0（先到 13.19.0，再到 13.20.0）。
  - 变更：`47c1eb9d`（插件版本与 `minHostVersion`）、`4e9eda55`、`eea1ddc0`（Anthropic SDK）

## 🐛 修复与稳定性

- **主密码设置状态不再被晚到的旧刷新盖掉**：在「设置 → 常规 → 隐私与安全 → 主密码」里点「立即锁定」后，如果同时有一次更早发起的刷新还在路上（macOS 上查 Touch ID 可用性可能很慢），旧状态晚到会把「已锁定」盖回「已解锁」。现在只有最后一次刷新能更新状态行，旧的刷新直接丢弃，也不会把它读到的旧状态写回设置的镜像标志。
  - 变更：`b65462ca` · [PR #902](https://github.com/joesdu/VelaShell/pull/902)

- **对外 MCP 服务端拒绝请求时先读掉正文**：Linux / macOS 上，来源 / Host 不允许或未授权的请求在返回 403 / 401 前没有消费请求正文，HttpListener 直接关连接，客户端收到的是 Broken pipe 而不是拒绝原因。现在先按请求上限读掉正文再回拒绝，外部 MCP 客户端能正常拿到 401 / 403。
  - 变更：`d38b8839` · [PR #902](https://github.com/joesdu/VelaShell/pull/902)

- **依赖升级**：宿主 Serilog 从 4.4.2 升到预发布版 4.4.3-dev-02521。
  - 变更：`4e9eda55` · [PR #901](https://github.com/joesdu/VelaShell/pull/901)

## ⚠️ 升级说明 / 不兼容变更

- 无需要用户手动迁移的配置或数据格式变更。
- **AI 插件与宿主一起升级**：随包的 AI 插件 `2.0.1` 要求宿主 2.0.1（清单里的 `minHostVersion`）。把该插件单独装回 2.0.0 及更早的宿主会被判为不兼容，不会加载。
- **插件开发者**：worker 是可选能力，按 SDK 3.1.0 编译并把 `minSdkVersion` 写成 3.1.0 才会用到；SDK 3.1.0 是增量契约，`apiLevel` 仍为 3，按 3.0.0 或更早 SDK 编译的插件照常加载。
- 需要 worker 的插件在 worker 进程里运行，仍以当前用户权限执行；需要强隔离的代码不要只依赖进程边界。

## 📚 文档与生态

- velashell-docs：插件 worker 混合模式（进程边界、能力限制、30 秒超时与取消语义、AI 对外 MCP 的迁移范围与进程内退路、源码联调入口）中英同步（[#315](https://github.com/VelaShell/velashell-docs/pull/315)），SDK 参考与插件开发指南同步 worker 契约。
- 插件 SDK：[`velashell-plugin-sdk 3.1.0`](https://github.com/VelaShell/velashell-plugin-sdk/releases/tag/3.1.0) 新增 `IPluginWorkers`、`IPluginWorker`、`IPluginWorkerClient` 与 `PluginRpc.WorkerInvoke` / `PluginWorkerInvocation` 契约（[PR #69](https://github.com/VelaShell/velashell-plugin-sdk/pull/69)）。
- 宿主仓库新增 `scripts/Test-PluginWorkers.ps1`，在隔离源码副本里联调尚未发布的 SDK 改动（只改副本，不打包、不安装本地 SDK、不改 NuGet 配置）；对应的例外说明已写进 `AGENTS.md`。`e035a43b`

## ✅ 验证

- 合并 #902 后的[主分支 CI](https://github.com/joesdu/VelaShell/actions/runs/48717912835)（`80f25723`）：Windows / Ubuntu / macOS 构建与测试通过；[CodeQL](https://github.com/joesdu/VelaShell/actions/runs/48717912778) 通过。
- #901 的 [PR CI](https://github.com/joesdu/VelaShell/actions/runs/48615175351) 三个平台通过；#902 的 PR CI 在 `b65462ca` 上三个平台通过（[runs 48713752448](https://github.com/joesdu/VelaShell/actions/runs/48713752448)）。中间提交上 macOS 的主密码状态用例、Ubuntu 的 MCP worker 用例各失败过一次，分别由 `b65462ca` 与 `d38b8839` 修掉，最终运行全绿。
- 本机（Windows，正式 3.1.0 包）按 PR 记录：`dotnet build VelaShell.slnx` 0 警告 0 错误；`TestCategory=Plugins` 278 通过、2 跳过；AI 插件 2283 通过，7 项 `LocalCommand_*` 因本机测试进程启动 `WindowsApps` 下的 `pwsh.exe` 被拒绝访问而失败，与本次改动无关，CI 上通过。
- **未验证 / 说明**：本机记录只覆盖构建、`TestCategory=Plugins` 与 AI 插件测试，没有完整的 `dotnet test VelaShell.slnx` 结果，也没有人工点验 macOS / Linux 上的 worker 与 AI 界面；这两个平台的结果来自 CI。`47c1eb9d` 只改 AI 插件的 `plugin.json` 版本号，提交后还没有单独的 CI 运行，发版流水线会重新构建三个平台。CI 默认不跑 `DockerIntegration`、`CrossPlatform`、`Interop` 分类。

## 🔗 相关变更

- [PR #901：更新 Anthropic SDK 和 Serilog 依赖](https://github.com/joesdu/VelaShell/pull/901)
- [PR #902：插件 worker 宿主实现，AI 对外 MCP 服务端迁入 worker](https://github.com/joesdu/VelaShell/pull/902)
- [velashell-docs PR #315：插件 worker 与 AI MCP 迁移文档中英同步](https://github.com/VelaShell/velashell-docs/pull/315)
- [velashell-plugin-sdk PR #69：插件 worker 契约（3.1.0）](https://github.com/VelaShell/velashell-plugin-sdk/pull/69)
- [宿主变更对比：2.0.0 → 2.0.1](https://github.com/joesdu/VelaShell/compare/2.0.0...2.0.1)
