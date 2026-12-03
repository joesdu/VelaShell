> PR #868 的验证与性能测量归档（配合同目录 `measure.cs`），不是 Release 正文；正式发版时按 `.github/release-changelog-template.md` 另写到 `changelogs/release-notes-<版本号>.md`。

本次更新聚焦资源监控与绘制、终端和差异计算、录制导出与传输，为日常多会话操作减少重复计算与临时分配，并改善提示气泡和目录映射的可读性。

## ✨ 重点更新

- **资源监控与曲线绘制**：悬停资源面板共享在途采样，缓存展示文本与磁盘行，只通知变化的属性；时序曲线复用当前几何，并在数据、尺寸、量程或镜像改变时重建，主题画刷即时更新。
  - 本机合成负载中，2 万次展示属性读取的分配由 10,560,000 B 降至 0 B，1000 次相同采样的全量属性通知由 1000 次降至 0 次。
  - 变更：`cca7056e` · [PR #868](https://github.com/joesdu/VelaShell/pull/868)

- **录制流式导出**：回放中心逐块生成 UTF-8 无 BOM 的 asciicast v2 文件，减少额外整份导出文本的内存占用。
  - 保留跨块 UTF-8 解码、录制终端尺寸、时间和 JSON 数字格式。6.25 MiB 输入回归验证流式输出与字符串入口一致、分配较少且单次输出小于 512 KiB。
  - 播放所需的原始录制仍会加载到内存。
  - 变更：`cca7056e` · [PR #868](https://github.com/joesdu/VelaShell/pull/868)

## 🖥️ 界面、计算与文件传输

### 终端高亮与 AI 差异

- **语义匹配**：按优先级在有序的不重叠区间中二分定位，检查相邻区间；无命中文本使用共享空结果。既有匹配类型、偏移与输出顺序保持。
- **行级差异**：上下文重叠时只标记新增范围，统一 diff 递增维护前置行号。零上下文的纯插入与删除块有独立输出回归。
- 变更：`cca7056e` · [PR #868](https://github.com/joesdu/VelaShell/pull/868)

### 上传映射、中转与 Windows 拖出

- **映射提示**：上传目录映射悬停提示按“远端标签 / 完整远端地址 / 本地标签 / 完整本地地址”四行显示；长路径换行，五种语言齐全。
  - 变更：`cca7056e` · [PR #868](https://github.com/joesdu/VelaShell/pull/868)
- **映射与勾选恢复**：分支同时包含目录映射、远端目标联动和上传勾选状态恢复。
  - 变更：`882cdadc` · [PR #868](https://github.com/joesdu/VelaShell/pull/868)
- **Windows 远端文件拖出下载**：分支同时包含从远端文件列表拖向 Windows Shell 的下载支持。真实 Shell 拖出集成需要显式启用环境，本轮没有执行。
  - 变更：`7524b267` · [PR #868](https://github.com/joesdu/VelaShell/pull/868)
- **中转读取**：同一取消令牌或只有一个可取消令牌时直接复用，减少逐次读取的链接对象；两个独立令牌仍各自能够中止阻塞读取。4 MiB Pipe 背压、长度与 EOF 检查保持。
  - 变更：`cca7056e` · [PR #868](https://github.com/joesdu/VelaShell/pull/868)

## 🐛 修复与稳定性

- **主题消息气泡**：原消息卡片引用不存在的背景资源，背景画刷为空，正文与底层终端文字重叠。改用不透明主题浮层背景和对应描边；12 套主题切换、渲染像素与操作按钮均有 Headless 回归。
  - 变更：`cca7056e` · [PR #868](https://github.com/joesdu/VelaShell/pull/868)
- **指标断连缓存**：实时或静态探测在断连、替换客户端后返回时，曾会重新填充已清理的缓存。提交前核对当前客户端并与清理共用短锁；网络等待仍在锁外。
  - 四个可控时序用例修复前全部失败，修复后连同已有生命周期用例共 7 项通过。
  - 变更：`aad05207` · [PR #868](https://github.com/joesdu/VelaShell/pull/868)

## ⚠️ 升级说明 / 不兼容变更

无需要用户额外操作的不兼容变更。

测量时分支曾把开发占位版本改为 `0.0.2-dev`；合并到 main 时撤回，仓库仍以 `0.0.1-dev` 作开发占位，正式版本由 Release 标签注入。插件 SDK 版本保持。下文数据来自合并前的分支源码树与本地未签名 Release 构建。

## 📚 文档与生态

- 中英文 README、用户手册、进展记录与本归档同步到宿主仓库。性能审查与交互规格的中英镜像同步于 [velashell-docs PR #288](https://github.com/VelaShell/velashell-docs/pull/288)，四个变更文件中的 56 条相对链接可达。
- 文档变更：`207d2e9`、`f2c27ff`（velashell-docs）· [PR #288](https://github.com/VelaShell/velashell-docs/pull/288)
- 宿主变更：`cca7056e`、`aad05207` · [PR #868](https://github.com/joesdu/VelaShell/pull/868)

## ✅ 验证

- 源码验证提交：`aad05207`；文档验证提交：velashell-docs `f2c27ff`，均使用独立工作树。原工作区的其他编辑器改动保持本地原状。
- .NET SDK 11.0.100：`dotnet build VelaShell.slnx -c Debug --no-restore -warnaserror -maxcpucount:2` 通过，0 警告、0 错误。
- 全部 12 个测试工程均以 Debug 执行；按工程串行、工程内 4 worker。SSH 默认超时保持 30 秒，其余保持 60 秒，方法级超时保持。显式设置 `VELASHELL_NO_KEYCHAIN=1`，文档测试指向配套的独立文档工作树。
- 框架统计通过 **11879** 项，其中 **30** 项输出了 `[SKIP]` 并提前返回；实际执行通过 **11849** 项，失败 **0**，显式跳过 **275** 项。以下表中的“实际通过”已扣除环境早退。

| 工程 | 实际通过 | 失败 | 显式跳过 | 环境早退 |
| --- | ---: | ---: | ---: | ---: |
| VelaShell.Controls.Tests | 31 | 0 | 0 | 0 |
| VelaShell.Core.Tests | 1619 | 0 | 56 | 0 |
| VelaShell.Infrastructure.Tests | 1419 | 0 | 34 | 3 |
| VelaShell.Plugin.Ai.Tests | 2375 | 0 | 0 | 0 |
| VelaShell.Presentation.Tests | 112 | 0 | 0 | 0 |
| VelaShell.ShellIntegration.Tests | 0 | 0 | 50 | 0 |
| VelaShell.Ssh.Tests | 1546 | 0 | 63 | 0 |
| VelaShell.Sudo.Kernel.Tests | 11 | 0 | 13 | 0 |
| VelaShell.Terminal.RenderTests | 9 | 0 | 0 | 0 |
| VelaShell.Terminal.Tests | 660 | 0 | 0 | 0 |
| VelaShell.Tests | 3539 | 0 | 50 | 0 |
| VelaShell.XServer.Tests | 528 | 0 | 9 | 27 |

- 跳过项包括缺少 Docker / 真实 SSH / X11 互操作环境、系统密钥链未启用、Windows 不支持的 Unix 路径、跨平台发布开关及真实 Shell 拖出开关未启用。不能把这些项当作实机验证通过。
- 最初高并发基线中一项高开销 PuTTY 私钥用例发生 30 秒超时；低负载复跑三组均通过，最终上述有序全量运行无失败。未通过放宽超时规避问题。
- Debug 验证完成后，执行最终 `dotnet build src/VelaShell/VelaShell.csproj -c Release -p:SignAssembly=false -warnaserror -maxcpucount:2`：通过，0 警告、0 错误。仓库没有发布签名密钥，因此为未签名构建。没有执行 Release 测试、安装包发布、真实桌面 GPU 帧率或 macOS/Linux 实机验收。
- 依赖从本机 NuGet 缓存还原，命令行使用 `NuGetAudit=false`；在线源存在 SSL EOF 问题，本轮没有执行在线依赖审计，仓库 NuGet 配置保持。

### 最终 Release 合成测量

`scripts/perf/measure.cs` 携带基线 `7524b267` 的语义匹配控制实现。以下语义匹配数据来自同一 Release 进程、相同输入，每项先预热 100 次；时间为本机单轮测量，不代表通用加速比。

| 负载 | 基线耗时 | 优化后耗时 | 基线分配 | 优化后分配 |
| --- | ---: | ---: | ---: | ---: |
| 100 次密集行匹配，每次 2500 个保留区间 | 504.0499 ms | 210.6136 ms | 19,710,400 B | 19,710,400 B |
| 20000 次无匹配文本 | 21.0167 ms | 20.3572 ms | 1,280,000 B | 0 B |

- 密集匹配两侧校验计数均为 `250000`；既有匹配测试及新增密集偏移/类型回归通过。
- 最终资源展示读取分配为 `0 B`，校验计数 `1040000`；1000 次相同采样的属性通知为 `0`。
- 10000 行、500 处修改的零上下文统一 diff 与基线的 SHA-256 均为 `71B71A864A9991A954B9509C00D878C5977C8DB93FA3F997A7A8BC7753A7A118`。
- 图表回归比较重复绘制与变化数据绘制的分配量，并验证数据、量程、镜像与画刷行为；本轮没有把路径缓存收益外推为 GPU 帧率、进程常驻内存或远端吞吐提升。

## 🔗 相关变更

- [宿主 PR #868](https://github.com/joesdu/VelaShell/pull/868)
- [velashell-docs PR #288](https://github.com/VelaShell/velashell-docs/pull/288)
- `882cdadc`：上传目录映射、勾选恢复、远端联动与窗口阴影。
- `7524b267`：Windows 远端文件拖出下载。
- `cca7056e`：跨模块性能优化、主题消息气泡、目录映射提示与版本递增。
- `aad05207`：断连与替换客户端后的指标缓存生命周期。
