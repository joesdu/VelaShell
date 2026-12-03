# Release Changelog 模板与编写规则

> 从根 AGENTS.md「提交约束」拆出;发版前先读。

- **Release 正文统一使用以下 Changelog 模板**：每次发版都按固定章节组织内容，使用 Emoji 区分功能领域；每项功能必须说明用户可感知的变化、适用范围或限制，并附上真实的 Git 提交短 ID 与对应 PR 链接。只引用本次版本范围内实际存在的提交 / PR，不要猜测、编造或只写笼统的「修复若干问题」。

```markdown
本次更新聚焦 <版本主题 1>、<版本主题 2> 与 <版本主题 3>，为 <目标用户 / 使用场景> 带来 <一句话总结>。

## ✨ 重点更新

- **<功能名称>**：<一句话说明对用户的直接价值>。
  - <详细行为：用户在哪里可以使用、如何使用、默认行为是什么>
  - <适用范围 / 限制 / 兼容性 / 安全边界>
  - 变更：`<commit-sha>` · [PR #<number>](https://github.com/joesdu/VelaShell/pull/<number>)

- **<功能名称>**：<一句话说明对用户的直接价值>。
  - <详细行为>
  - <适用范围或限制>
  - 变更：`<commit-sha>` · [PR #<number>](https://github.com/joesdu/VelaShell/pull/<number>)

## 🖥️ <功能领域一>

### <子功能名称>

- **<变化名称>**：<用户可感知的变化，以及与旧版本相比的差异>。
  - <操作路径、配置项、默认值或触发条件>
  - <边界行为、兼容性说明或不会改变的行为>
  - 变更：`<commit-sha>` · [PR #<number>](https://github.com/joesdu/VelaShell/pull/<number>)

### <子功能名称>

- **<变化名称>**：<详细说明>。
  - 变更：`<commit-sha>` · [PR #<number>](https://github.com/joesdu/VelaShell/pull/<number>)

## 🧩 插件更新

- **<插件仓库> `<插件版本>`**：<本次插件发布为用户带来的直接价值>。
  - <插件名称、版本号、发布页、安装 / 更新方式、适用范围或兼容性>
  - **<插件功能或修复>**：<用户可感知的变化、默认行为和限制>。
    - 变更：`<commit-sha>` · [<插件仓库> PR #<number>](https://github.com/<owner>/<repo>/pull/<number>)
  - 发布：[`<插件仓库> <插件版本>`](https://github.com/<owner>/<repo>/releases/tag/<version>)

## 🔐 安全与隐私

- **<安全改进>**：<说明保护了什么、何时生效，以及用户是否需要采取行动>。
  - <迁移、回退、兼容性或已知限制>
  - 变更：`<commit-sha>` · [PR #<number>](https://github.com/joesdu/VelaShell/pull/<number>)

## 🐛 修复与稳定性

- **<问题名称>**：<说明旧版本中的现象、触发条件和现在的修复结果>。
  - 变更：`<commit-sha>` · [PR #<number>](https://github.com/joesdu/VelaShell/pull/<number>)

## ⚠️ 升级说明 / 不兼容变更

- <配置迁移、默认值变化、数据格式变化、插件 / SDK 要求或需要用户重新操作的事项>。
- 没有需要用户注意的升级事项时，写：`无需要用户额外操作的不兼容变更。`

## 📚 文档与生态

- <用户手册、隐私说明、插件 SDK 或相关生态仓库的同步内容>。
- 变更：`<commit-sha>` · [PR #<number>](https://github.com/joesdu/VelaShell/pull/<number>)

## ✅ 验证

- <构建命令与结果，例如 `dotnet build VelaShell.slnx -c Debug -warnaserror`：通过。>
- <测试范围与结果：宿主 / 插件 / 协议互操作 / 本地化 / Headless UI / 跨平台 CI。>
- <未运行或被环境跳过的验证必须明确写出原因，不要把跳过写成通过。>

## 🔗 相关变更

- [PR #<number>：<标题>](https://github.com/joesdu/VelaShell/pull/<number>)
- `<commit-sha>`：<变更摘要>

```

Release Changelog 编写规则：

1. 标题只写版本号，正文首段先给出本版本的一句话主题总结。
2. 章节顺序固定为「重点更新 → 功能领域 → 插件更新 → 安全与隐私 → 修复与稳定性 → 升级说明 → 文档与生态 → 验证 → 相关变更」；没有内容的章节可以省略，但不能改变剩余章节的顺序。
3. 功能说明优先写用户收益，再写操作方式、默认值、适用范围、限制和兼容性；不要把内部实现细节当作唯一说明。
4. 每个重要功能或修复至少附一个真实提交短 ID；涉及多个 PR 时，逐项列出对应 PR，不要只在文末堆一串无法对应的链接。
5. PR 链接统一使用 `https://github.com/joesdu/VelaShell/pull/<number>`；跨仓库变更使用对应仓库的真实链接，并在文字中注明仓库名。
6. 「验证」只填写实际执行过的构建、测试和 CI 结果；区分通过、失败和跳过，并保留失败或跳过原因。
7. Release 创建时一次性填入版本号标题和完整正文，发布后不要为了格式问题反复编辑 Release，以免触发额外的 `edited` 发布流水线运行。
8. **Release 更新日志必须归档到本仓库的 `changelogs/release-notes-<版本号>.md`**（例如 `changelogs/release-notes-1.7.5.md`），并提交到版本控制。每次发版先完成并核对该文件，再直接使用文件内容作为 GitHub Release 的完整正文，确保归档与线上内容一致；在会话或临时目录中起草的文件必须移动到此目录，不能只留在临时目录或 GitHub Release 页面。
