本次更新聚焦跨平台本地终端、文件传输浮窗的取消结算与耗时显示，并修复管理员 PowerShell 选择与输出高亮超时缓存两个问题，为在 Linux / macOS 桌面使用本地 Shell、以及经常传输文件的用户带来更一致、更可预期的体验。

## ✨ 重点更新

- **本地终端扩展到 Linux / macOS**：此前本地终端只接 Windows ConPTY，Linux / macOS 上整组入口（「+ ▾」、空工作区按钮、本地栏右键、命令面板）与「设置 → 终端 → 本地终端」都不出现；现在三个平台都能从这些入口打开本机 Shell。
  - shell 列表第一项是登录 shell（`chsh` 设的那个），其后按 zsh、bash、fish、pwsh、nu 列出装了的，每种只列一次；先查 `/etc/shells`，再找 Homebrew、`/usr/local/bin`、`/usr/bin`、`/bin`、`/snap/bin`，什么都没有时退回 `/bin/sh`。
  - 认得的 shell 以登录 shell（`-l`）启动，并补 `TERM=xterm-256color`、`COLORTERM=truecolor`、`TERM_PROGRAM=VelaShell`；系统里一个区域设置变量都没有时补 `LANG`（macOS `en_US.UTF-8`，Linux `C.UTF-8`）。
  - 启动目录支持绝对路径、`~`、`~/…` 和相对主目录的路径；从 Windows 同步过来的路径在 Linux / macOS 上直接忽略，从主目录启动也不提示。
  - 关标签时向 shell 所在进程组与前台进程组发 SIGHUP 与 SIGCONT，2 秒未退出再 SIGKILL；用 `setsid`、`disown`、`nohup` 脱离出去的进程不受影响。
  - 不做「以 root / 管理员身份打开」：Unix 上需要 root 时在终端里用 `sudo`。
  - 变更：`4eecc3a8` · [PR #898](https://github.com/joesdu/VelaShell/pull/898)

- **文件传输浮窗：取消当场结算，每项显示剩余时间 / 实际耗时**：取消并清除传输之后，再打开浮窗不会再残留「N 个文件」的暂停批次，相关行也不会挂成「已暂停」且清不掉。
  - 取消时底层抛出的若是「通道已关闭」「连接被重置」这类临时失败，只要批次令牌已取消，就按取消落定、清理半截文件并从队列删除；并发传输中恰好在取消瞬间传完的项，也不会再把整批当成「传完了」而弹出完成通知。
  - 上传取消时不再等待关流：SFTP 的 CLOSE 转到后台照发，取消立即返回；后台排空期间目标路径上可能落下几块同偏移、同内容的写入。
  - 浮窗加宽到 400，列表字号整体加大一档；在传的明细行显示「剩余 X」，传完显示「用时 X」（不含排队等名额的时间，不足 1 秒写 `<1s`）。
  - 变更：`e3dac8f7` · [PR #899](https://github.com/joesdu/VelaShell/pull/899)

## 🖥️ 终端与本地 Shell

### macOS 伪终端

- **修初始窗口尺寸为 0×0，shell 退出后先排空输出再关闭**：XNU 在终端第一次被打开时会把窗口尺寸清零，现在先以 `O_NOCTTY` 打开从端、设好尺寸再 `posix_spawn`；shell 退出后先读到读不到为止（上限 1 MiB）再关闭会话，内核里还压着的输出不再丢。
  - 变更：`39c9c959` · [PR #898](https://github.com/joesdu/VelaShell/pull/898)
- **读取合并已到的块，排空上限改按字节**：macOS 上一块常常只有一行，`ReadAsync` 改为一次把已到的块合并着填满缓冲区；慢消费方也不会再因为按时间计算上限而把内核里的输出扔掉。XNU 开着 ONLCR 时行尾可能是 `\r\r\n`，终端显示一样，不是丢数据。
  - 变更：`df80797c` · [PR #898](https://github.com/joesdu/VelaShell/pull/898)

## 📁 文件传输

- **浮窗布局与样式**：宽 280 → 400，传输行区最高 280 → 400，已暂停区最高 160 → 200；文件名 / 批次标题 10 → 12，右侧读数与「重试」「继续」「放弃」10 → 11，明细行 9 → 10，放不下时以省略号收尾、悬停显示全文；「放弃」按钮改成与表头「取消」相同的样式。
  - 变更：`e3dac8f7` · [PR #899](https://github.com/joesdu/VelaShell/pull/899)

## 🐛 修复与稳定性

- **管理员 PowerShell 优先使用已注册的商店包**：商店会把新版本暂存进 WindowsApps，等所有 pwsh 退出后才注册；此前只按版本挑选，选中了当前账号还启动不了的暂存版，`CreateProcess` 报拒绝访问（5），管理员 pwsh 打不开。现在挑选顺序是已注册 > 架构 > 版本，只暂存的包仅在没有已注册候选时兜底（换另一个管理员账号过 UAC 的场景）。
  - 变更：`f7b27c3b` · [PR #897](https://github.com/joesdu/VelaShell/pull/897)
- **输出高亮超时不再永久丢失**：正则匹配按墙钟计超时，一次 GC 暂停或线程被抢走就可能超时；此前超时被当成「没命中」缓存，规则集不变就再也不会重算，这一行的高亮永久消失。现在超时结果不缓存，下一帧重试。
  - 变更：`f7899eb2` · [PR #899](https://github.com/joesdu/VelaShell/pull/899)

## ⚠️ 升级说明 / 不兼容变更

- 无需要用户额外操作的不兼容变更。
- Linux / macOS 上新增的本地终端入口默认出现，不需要另装组件；「设置 → 终端 → 本地终端」的启动目录说明在 Unix 上换成对应文案，Windows 的原有设置不受影响。
- 文件传输浮窗变宽、字号变大，是小屏幕上的布局变化，不涉及配置迁移。

## 📚 文档与生态

- 用户手册中英同步：Linux / macOS 本地终端（§7.1、速查表、设置表、排障表、§23.1，`4eecc3a8`）与传输浮窗（§9.3，`e3dac8f7`）。
- velashell-docs：本地终端交互与界面规格、设置项审计中英同步（[velashell-docs PR #312](https://github.com/VelaShell/velashell-docs/pull/312)）。

## ✅ 验证

- `dotnet build VelaShell.slnx`（本机 Windows）：通过，0 警告 0 错误。
- 定向测试（本机 Windows）：147 通过、10 跳过、0 失败。跳过的是 `UnixPtyShellStreamTests` 的 10 项，它们只在 Linux / macOS 上运行，Windows 上按环境早退（MSTest 记为跳过，不代表通过）。
- PR 的 CI（三平台构建与测试）均通过：
  - #897：[runs 48260415187](https://github.com/joesdu/VelaShell/actions/runs/48260415187)（Windows / Ubuntu / macOS）。
  - #898：[runs 48281468762](https://github.com/joesdu/VelaShell/actions/runs/48281468762)（Windows / Ubuntu / macOS）。
  - #899：[runs 48521793593](https://github.com/joesdu/VelaShell/actions/runs/48521793593)（Windows / Ubuntu / macOS）。
- 未验证：完整测试套件本机没有跑；Linux 桌面与 macOS 上的完整界面没有人工点验；管理员 pwsh 只在管理员令牌下用反射实际启动过一次，没有在完整界面里重新点一遍。

## 🔗 相关变更

- [PR #897：管理员 pwsh 优先用已注册的商店包,不选只暂存的更新](https://github.com/joesdu/VelaShell/pull/897)
- [PR #898：本地终端扩展到 Linux / macOS](https://github.com/joesdu/VelaShell/pull/898)
- [PR #899：修复文件传输取消状态并显示耗时](https://github.com/joesdu/VelaShell/pull/899)
- [宿主变更对比：1.9.9 → 2.0.0](https://github.com/joesdu/VelaShell/compare/1.9.9...2.0.0)
