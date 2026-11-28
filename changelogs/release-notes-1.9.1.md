本次更新聚焦 AI 模型配置、MCP 客户端连接与插件商店下载。现在可以在同一窗口管理供应商和模型，插件下载也能查看进度并取消。**升级前请注意：AI 供应商不再支持账号登录，外部 HTTP MCP 服务器不再支持旧版 HTTP+SSE 传输。**

## ✨ 重点更新

- **在一个窗口完成模型配置**：从「AI 聊天 → 模型配置」选择供应商，在「连接与凭据」保存端点和 API Key，再到「模型清单」手动添加或点击「拉取模型」。保存供应商本身不会访问端点，也不要求预填模型 ID。变更：`91d00236` · [PR #830](https://github.com/joesdu/VelaShell/pull/830)；`e54107af` · [PR #833](https://github.com/joesdu/VelaShell/pull/833)。
- **插件下载可查看、可取消**：安装或更新插件时，管理窗口显示下载速度、大小和进度。浏览商店时，已安装插件会在分页前排除，不再占用当前页的名额。变更：`ea01c158`、`4c0fbeed` · [PR #834](https://github.com/joesdu/VelaShell/pull/834)。

## 🖥️ AI 工作区与 MCP

- **整理模型不影响调用顺序**：可按名称或模型 ID 搜索；清空搜索后可拖动手柄排序。顺序按供应商保存，不改变当前模型、默认模型或故障转移顺序。删除前会显示模型名称供确认。变更：`e54107af` · [PR #833](https://github.com/joesdu/VelaShell/pull/833)。
- **从聊天打开协作接入**：点击聊天面板右上角的线缆图标即可配置协作渠道；没有打开聊天时，仍可使用命令面板。桌面聊天和协作渠道共用 Agent 运行逻辑。变更：`27a66fc1`、`4e831cc2` · [PR #831](https://github.com/joesdu/VelaShell/pull/831)。
- **连接外部 MCP 客户端**：可复制不同客户端所需的配置。对外端点支持协商 `2025-11-25`，仍兼容 `2025-06-18`；工具文本结果过长时会截断并提示。变更：`52f4c854`、`c801c4b4` · [PR #828](https://github.com/joesdu/VelaShell/pull/828)。

## 🔐 安全与隐私

- **凭据不会随模型发往另一个端点**：模型覆盖地址与供应商不同源时，不继承供应商的 API Key。可在本机预览请求路径和已遮盖密钥的认证头，不会因此联系端点。变更：`e54107af` · [PR #833](https://github.com/joesdu/VelaShell/pull/833)。
- **限制对本机 MCP 端点的访问**：对外服务检查回环 Host/Origin、协议版本与媒体类型。变更：`c801c4b4` · [PR #828](https://github.com/joesdu/VelaShell/pull/828)。

## 🐛 修复与稳定性

- **MCP 服务重启后可以重新连接**：客户端使用过期会话会收到 HTTP 404，可以重新初始化；缺少必需会话头时则返回 HTTP 400。若客户端未自动恢复，重新连接其 VelaShell MCP 服务即可，不必重连 SSH。变更：`f85a0f1a` · [PR #827](https://github.com/joesdu/VelaShell/pull/827)。
- **插件管理操作更容易定位**：启用、更新等操作在各行对齐，内置插件置顶；横纵滚动条保留滑块和箭头，轨道不再遮挡背景。变更：`966fc3a1`、`ed8d7961`、`5e3117cc` · [PR #834](https://github.com/joesdu/VelaShell/pull/834)。

## ⚠️ 升级说明 / 不兼容变更

- **原先通过账号或订阅登录 AI 供应商的用户**：插件不再读取旧 OAuth 凭据。请在「模型配置」改用兼容端点和 API Key；需要账号登录时，可在本地网关完成登录后配置其端点，或从官方 Agent 工具通过 MCP 连接 VelaShell。变更：`dd7157c5` · [PR #832](https://github.com/joesdu/VelaShell/pull/832)。
- **使用旧版 HTTP+SSE MCP 服务器的用户**：请将服务器升级到支持 Streamable HTTP 的版本，并在 MCP 管理中填写对应端点。插件不再回退到旧传输；此变更不影响 stdio 连接。变更：`ee4889af` · [PR #829](https://github.com/joesdu/VelaShell/pull/829)。
- **模型覆盖了不同源地址且需要认证时**：请为该模型设置独立 API Key 并保存，不要依赖供应商密钥。变更：`e54107af` · [PR #833](https://github.com/joesdu/VelaShell/pull/833)。

## 📚 文档与生态

- [中文用户手册](https://github.com/joesdu/VelaShell/blob/1.9.1/manual.md)与[英文用户手册](https://github.com/joesdu/VelaShell/blob/1.9.1/manual.en.md)说明了模型配置流程和 MCP 重连步骤。变更：`e54107af` · [PR #833](https://github.com/joesdu/VelaShell/pull/833)；`f85a0f1a` · [PR #827](https://github.com/joesdu/VelaShell/pull/827)（配套文档：[velashell-docs #268](https://github.com/VelaShell/velashell-docs/pull/268)）。

## ✅ 验证

- 按已合并 PR 的验证记录：#827 的 MCP 端点测试 22 项通过（未运行真实 Codex 客户端端到端测试）；#828 的协议与配置测试 75 项通过；#829 的 MCP/UI 测试 72 项通过。
- #832 的供应商界面提示与链接测试 197 项、布局基线测试 3 项通过；#834 的滚动条与主题测试 13 项通过。
- 本次发布提交只新增更新日志，未重新运行完整解决方案测试；以上为对应 PR 的验证结果，并非对本次发布 CI 的结论。

## 🔗 相关变更

- [1.9.0 → 1.9.1 完整变更](https://github.com/joesdu/VelaShell/compare/1.9.0...1.9.1)
- MCP：[会话恢复 #827](https://github.com/joesdu/VelaShell/pull/827)、[协议协商 #828](https://github.com/joesdu/VelaShell/pull/828)、[移除旧传输 #829](https://github.com/joesdu/VelaShell/pull/829)。
- AI：[统一配置窗口 #830](https://github.com/joesdu/VelaShell/pull/830)、[AgentCore 与协作接入 #831](https://github.com/joesdu/VelaShell/pull/831)、[API Key 接入 #832](https://github.com/joesdu/VelaShell/pull/832)、[模型工作区 #833](https://github.com/joesdu/VelaShell/pull/833)。
- 插件商店：[下载进度与界面调整 #834](https://github.com/joesdu/VelaShell/pull/834)。
