本次更新聚焦文件栏的压缩与解压、SSH 认证与连接方式，以及对 1.9.6 新功能的复审收尾，为在受限网络、域环境和服务器之间搬文件的用户带来更完整的日常工具。

## ✨ 重点更新

- **文件栏直接压缩与解压**：在远端栏和本地栏右键就能打包、解包，不用再开终端敲 `tar` / `zip`。
  - 远端栏（SSH 会话的文件栏）右键「压缩为」可选 ZIP、TAR、TAR.GZ、TAR.ZST，作用于整个选区，文件与文件夹可混选；先写临时文件再改名，失败或取消不留半截文件、不动已有同名包，同名的是文件夹则拒绝。右键压缩包有「解压到当前文件夹」「解压到同名文件夹」「解压到…」，按后缀识别 zip、tar、tar.gz、tar.bz2、tar.xz、tar.zst，多个包逐个解。命令在服务器上执行，文件不经过本机。`9f359df2` · [PR #873](https://github.com/joesdu/VelaShell/pull/873)；`3712e983` · [PR #876](https://github.com/joesdu/VelaShell/pull/876)
  - 服务器缺 `zip`、`unzip`、`7z`、`zstd` 等工具时，按探测到的包管理器（apt-get、dnf、yum、zypper、apk、pacman、brew、pkg、opkg）和登录账号（root / sudo / su）给出安装命令，可一键复制。`9f359df2` · [PR #873](https://github.com/joesdu/VelaShell/pull/873)
  - 本地栏（双栏文件标签）同样有「压缩为」和三种解压：ZIP / TAR / TAR.GZ / TAR.ZST 在三个平台都由 VelaShell 进程内的 .NET 压缩库处理，不依赖本机的 `zip` / `unzip` / `zstd`；Windows 装了 WinRAR 时多一项 RAR，`.rar`、`.7z`、`.tar.bz2`、`.tar.xz` 交给 WinRAR，没装则交给系统 `tar`；Linux / macOS 的 `.tar.bz2` / `.tar.xz` 交给本机 `tar`。压缩完成后新包自动选中，可以接着右键上传。`3712e983` · [PR #876](https://github.com/joesdu/VelaShell/pull/876)
  - 解压时不写名字在本机不合法、会写到目标文件夹之外（`../`、绝对路径、经由包内链接）的条目，跳过的条目在错误条上列出；Unix 上保留权限与符号链接，Windows 上不建符号链接。`3712e983` · [PR #876](https://github.com/joesdu/VelaShell/pull/876)

- **压缩包密码**：压缩为 ZIP 或 RAR 时可勾「设置密码」，解压加密包时弹窗询问。
  - ZIP 默认 AES-256（WinZip AE-2，7-Zip、WinRAR、Windows 11、bsdtar 能打开，Linux 自带的 `unzip` 打不开）；勾「兼容旧工具」改用传统 ZipCrypto，到处能打开但很容易被破解。zip 只加密内容，文件名仍可见；RAR 由 WinRAR 以 AES-256 加密，连文件名一起加密。TAR 系列没有加密，不提供此项。
  - 解压时密码错了会再问，取消则跳过该包；同一批的下一个包先试上一个用对的密码。
  - 远端栏的 AES 加密用服务器上的 7-Zip，传统加密用 `zip -P`；密码限可打印 ASCII，执行期间会出现在服务器的进程列表里，弹窗会提示这一点。
  - 变更：`3712e983` · [PR #876](https://github.com/joesdu/VelaShell/pull/876)

- **解压遇到同名文件逐个询问**：解到已有内容的文件夹时（本地栏与远端栏），先解进目标里的临时文件夹，再对每个同名文件询问「覆盖 / 全部覆盖 / 跳过 / 全部跳过 / 取消」。
  - 弹窗写明相对路径，列出现有文件与包里那一份的大小和修改时间；回车 = 跳过，Esc / 关窗 = 取消。取消时目标里一个文件都不变；文件夹对文件夹合并不问；现有的是链接时替换链接本身，不顺着它写。目标不存在时直接解、不问。
  - 远端合并前会重新统计冲突，询问期间目标被改过则一个文件都不搬。
  - 变更：`5fe54228` · [PR #876](https://github.com/joesdu/VelaShell/pull/876)

- **SSH 支持 Kerberos 认证（gssapi-with-mic）**：域环境里用系统已有的 Kerberos 票据免密登录。
  - 连接配置的认证方式新增「Kerberos」：Windows 用域账号登录即可，Linux / macOS 先 `kinit`（Linux 需要系统的 GSSAPI 库，如 `libgssapi-krb5-2`）。用别名或 IP 连接时，在「服务主体主机名」里填 KDC 登记的名字。
  - 仅支持 Kerberos V5；配置里不存密码、不弹框，也不能挂共享凭据。要求服务器证明身份并用 MIC 绑定会话，做不到就放弃；没有票据时跳过这一项、不向服务器发请求，诊断里写明原因。
  - 「把凭据委派给服务器」默认关闭：打开后可以在那台服务器上继续免密 ssh 或访问共享，但那台机器上的 root 能拿到你的票据冒充你。
  - CSV 导入导出认 `kerberos` / `gssapi`；OpenSSH config 读写 `GSSAPIAuthentication` / `GSSAPIDelegateCredentials`。
  - 变更：`d058d796` · [PR #880](https://github.com/joesdu/VelaShell/pull/880)

- **经 TLS 连接与 HTTPS 代理**：在只放行 HTTPS、有深度包检测的网络里也能连 SSH。
  - 连接配置「SSH 选项 → TLS → 经 TLS 连接」：先与这一跳握 TLS 再跑 SSH，服务器那头需要在 sshd 前用 sslh、stunnel 之类剥掉 TLS，普通 sshd 不认。走全局代理或跳板时 TLS 套在这一跳上。「TLS 服务器名」留空时用连接的主机名作为 SNI。
  - 证书默认按系统规则严格校验；自签证书把 SHA-256 指纹填进「TLS 证书指纹」后只认这一张。没有「一律放行」选项：握手失败会说明是证书不可信、指纹不符还是对方不说 TLS，并给出服务器证书的指纹。SSH 主机密钥校验照常在 TLS 里面再做一遍。导出 OpenSSH config 时只写一行注释。
  - 网络代理新增「HTTPS」类型：SSH、SFTP 与 HTTP 出站先校验代理的 TLS 证书，再发送目标地址和代理凭据，代理口令不再明文经过网络；FTP / FTPS 不支持这种代理。
  - 变更：`62d45033` · [PR #881](https://github.com/joesdu/VelaShell/pull/881)

## 🔑 认证与凭据

- **共享凭据改完后批量试连**：改了共享凭据的用户名、认证方式或认证材料并保存后，会问要不要「现在试连」；也可以点表格行上的「试连使用它的连接」。
  - 试连会打开会话健康巡检，用改后的凭据对每台主机登录一次随即断开（同时打开「验证登录」），不弹登录框、不记审计与连接历史；拒绝新凭据的主机标为「需要凭据」。只在你点了之后才发起这批外连。
  - 变更：`1c6feba8` · [PR #880](https://github.com/joesdu/VelaShell/pull/880)

## 🔐 安全与隐私

- **加入 Agent 的密钥可限定只用于那台主机**：密钥管理「登录后自动加入 SSH Agent」下新增子开关「只许用于登录加它的那台主机」，默认关闭。
  - 打开后加钥时附上目的地约束（同 `ssh-add -h`），按本次连接核实过的主机密钥，只许这把钥以这个用户登录这台主机；经 agent 转发到远端后用不了它。
  - 需要 OpenSSH 8.9 起的 ssh-agent（Linux、macOS、WSL）。Windows 自带的 OpenSSH agent 与 Pageant 不收带约束的钥，此时不加钥（只记日志、连接照常），不会悄悄改加一把不受限的钥；agent 里已有这把钥时不重复加。
  - 变更：`62d45033` · [PR #881](https://github.com/joesdu/VelaShell/pull/881)
- **机密解不开时记诊断日志**：新增 `Secrets` 类别的日志，记录哪个连接 / 共享凭据的哪个字段解不开、解包未打开的记录和解不开的密文编号，每件事只记一次，不写密文与明文。`131cad8e` · [PR #876](https://github.com/joesdu/VelaShell/pull/876)
- 主密钥库的诊断日志改为写固定说明而非枚举名，修复 CodeQL 报告的 code scanning #6（`cs/cleartext-storage-of-sensitive-information`，误判为明文记录密码）。`5fe54228` · [PR #876](https://github.com/joesdu/VelaShell/pull/876)

## 🐛 修复与稳定性

- **未知态下接受补全把命令拼坏**：按过 ↑ / Tab 等之后接受候选，会把整条命令拼到原行后面（如 `ls -lagit status`）；现在只给续写当前输入的候选，不续写的文本不再写入。`faed5f03` · [PR #879](https://github.com/joesdu/VelaShell/pull/879)
- **上传映射**：修复离开映射目录再回来会清空映射的勾选、打开窗口就新建映射且只增不减、读写失败被静默吞掉、临时连接套用别的连接勾选的问题。映射改为首次提交上传时才记，每个连接最多 30 条，删除连接时一并清理；坏掉的映射文件会重置并记日志。`faed5f03` · [PR #879](https://github.com/joesdu/VelaShell/pull/879)
- **资源悬停面板卡在旧数值**：远端有卡死的网络挂载时，`df` 不返回会让面板一直停在旧值；现在一次采样超过 10 秒按「数据不可用」处理并在下一轮重试，远端有 `timeout` 命令时列磁盘限时 3 秒，超时只显示根分区。`faed5f03` · [PR #879](https://github.com/joesdu/VelaShell/pull/879)
- 本地栏「在此处打开本地终端」在文件栏被移除时不再刷 `Value is null` 绑定错误；消息对话框的输入框在深色主题下不再变成黑块；压缩弹窗的复选框左边线不再被裁掉；SFTP 判断文件是否存在时不再抛出并捕获异常。`131cad8e` · [PR #876](https://github.com/joesdu/VelaShell/pull/876)
- 不经按钮关闭选择对话框（Alt+F4）时按「取消」处理；此前拿到的是第一个按钮，在传输冲突弹窗里就是「覆盖」。`5fe54228` · [PR #876](https://github.com/joesdu/VelaShell/pull/876)
- 启动时清理 1.9.6 拖出下载留在临时目录（`velashell-remote-drag` / `velashell-drag-stage`）里超过一天的批次，不跟进链接。`c61b555c` · [PR #878](https://github.com/joesdu/VelaShell/pull/878)
- AI 插件依赖升级：Anthropic 13.17.0、ModelContextProtocol.Core 2.4.1；宿主日志组件升级到 Serilog 4.4.2、Serilog.Extensions.Logging 11.0.1，Serilog.Sinks.File 从预览版换成稳定版 8.0.0。`f97d4b5b` · [PR #877](https://github.com/joesdu/VelaShell/pull/877)

## ⚠️ 升级说明 / 不兼容变更

1.9.6 加入的几项功能复审后发现有要改设计才修得掉的问题，本版整体移除（原因详见 `plan.md` §396 / §397）：

- **移除「把远端文件拖到桌面或文件管理器」**（Windows / Linux / macOS 实验版）：下载请把远端条目拖到本地栏，或用右键 / 按钮下载。远端列表恢复为在条目上也能框选。`c61b555c` · [PR #878](https://github.com/joesdu/VelaShell/pull/878)
- **移除 `cd` 目录候选列表**：`cd ` 恢复按历史给幽灵补全，目录名请用 shell 自己的 Tab 补全。`c61b555c` · [PR #878](https://github.com/joesdu/VelaShell/pull/878)
- **移除「Tab优先幽灵补全」设置**：Tab 始终交给 shell 原生补全，已开启的设置不再生效。`faed5f03` · [PR #879](https://github.com/joesdu/VelaShell/pull/879)
- **`Alt+Enter` 恢复为「打开建议」**：按前缀列出历史、常见子命令与快捷命令，不再是只含已提交命令的历史列表。`faed5f03` · [PR #879](https://github.com/joesdu/VelaShell/pull/879)
- **Esc 不再被幽灵补全吞掉**：有幽灵时按 Esc 直接交给 shell，vi 模式能正常进入 normal 模式，`Esc .` 恢复可用。`faed5f03` · [PR #879](https://github.com/joesdu/VelaShell/pull/879)

## 📚 文档与生态

- 中英文用户手册已同步：文件栏的压缩、解压、密码与同名询问，Kerberos 认证，共享凭据试连，经 TLS 连接、HTTPS 代理与 agent 目的地约束，以及上述移除项、上传映射和资源采样超时。`9f359df2` · [PR #873](https://github.com/joesdu/VelaShell/pull/873)；`3712e983`、`5fe54228` · [PR #876](https://github.com/joesdu/VelaShell/pull/876)；`c61b555c` · [PR #878](https://github.com/joesdu/VelaShell/pull/878)；`faed5f03` · [PR #879](https://github.com/joesdu/VelaShell/pull/879)；`1c6feba8`、`d058d796` · [PR #880](https://github.com/joesdu/VelaShell/pull/880)；`62d45033` · [PR #881](https://github.com/joesdu/VelaShell/pull/881)
- velashell-docs：远端压缩与解压 [velashell-docs#294](https://github.com/VelaShell/velashell-docs/pull/294)；本地栏压缩、密码与 tar.zst [#297](https://github.com/VelaShell/velashell-docs/pull/297)；移除拖出下载与目录候选 [#298](https://github.com/VelaShell/velashell-docs/pull/298)；移除 Tab 优先与 Alt+Enter 命令历史 [#299](https://github.com/VelaShell/velashell-docs/pull/299)；Kerberos 与共享凭据试连 [#300](https://github.com/VelaShell/velashell-docs/pull/300)；经 TLS 连接、HTTPS 代理与 agent 目的地约束 [#301](https://github.com/VelaShell/velashell-docs/pull/301)。
- 本版没有新的插件发布。

## ✅ 验证

- 合并 #881 后的[主分支 CI](https://github.com/joesdu/VelaShell/actions/runs/47492168390)（`177140fd`）在 Windows、Ubuntu、macOS 上的 Debug 构建与测试作业均通过，[CodeQL](https://github.com/joesdu/VelaShell/actions/runs/47492168773) 扫描通过；#876–#881 各自的 PR CI 均通过。[PR #873 的 CI](https://github.com/joesdu/VelaShell/actions/runs/47252749814) 中 Windows、macOS 作业通过，Ubuntu 作业失败：AI 插件 UI 测试 `ChatPanelViewUiTests.Thinking_FromTheOpenRouterStyleReasoningField_StillShowsUp` 未通过（与压缩解压无关），之后各 PR 与主分支 CI 中该作业均通过。CI 不跑 `DockerIntegration` / `CrossPlatform` / `Interop` 三类测试，Kerberos 的 Docker MIT KDC 互操作用例不在 CI 中运行。
- 本次撰写更新日志时没有在本机另行构建或测试。
- 以上为 CI 作业结果，不代表人工验收过压缩解压、Kerberos 登录、经 TLS 连接或 agent 目的地约束。

## 🔗 相关变更

- [宿主完整变更：1.9.6 → 1.9.7](https://github.com/joesdu/VelaShell/compare/1.9.6...1.9.7)
- `c22cf4a6`：AI 插件中等待退出码的本机命令测试改为等 30 秒，消除 Windows CI 偶发失败（[PR #876](https://github.com/joesdu/VelaShell/pull/876)，仅测试）
- `bd54ae14`：测试不再往真实的 `%TEMP%/VelaShell` 里留外部编辑草稿（[PR #876](https://github.com/joesdu/VelaShell/pull/876)，仅测试）
- `05a9e6b1`、`17c4adc1`：拖出下载的 COM 异常修复与代码格式整理（[PR #876](https://github.com/joesdu/VelaShell/pull/876)；该功能随后在 [PR #878](https://github.com/joesdu/VelaShell/pull/878) 中整体移除）
- `1c6feba8`、`62d45033`：`feature-plan.md` 路线图与欠账全文重核（[PR #880](https://github.com/joesdu/VelaShell/pull/880)、[PR #881](https://github.com/joesdu/VelaShell/pull/881)，仅规划文档）
