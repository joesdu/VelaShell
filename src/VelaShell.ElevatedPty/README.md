# VelaShell.ElevatedPty（管理员终端宿主进程）

> 一个只在 Windows 上存在的小可执行体：经 UAC 以管理员身份启动，在自己体内建伪控制台、拉起 PowerShell / CMD，再经命名管道把字节转给主程序（#854）。

主程序以普通权限运行，而 Windows 只有 `ShellExecuteEx(runas)` 这一条路能提权 —— 它不能传 `STARTUPINFOEX`、伪控制台或任何句柄。所以伪控制台和 shell 都必须建在**已经提权的那个进程里**，主程序只负责显示与输入。这个进程就是那个「已经提权的进程」，每开一个管理员标签起一个，标签关了它就退出。

## 🗂️ 文件结构

| 文件 | 职责 |
|------|------|
| `Program.cs` | 进程入口：严格解析参数 → 以 `Identification` 模拟级别连主程序建好的管道 → 核对管道另一端确实是父进程、且与本宿主同目录 → 发 Hello（协议版本 + 一次性随机数） → 等 Accept。 |
| `ElevatedPtySession.cs` | Accept 之后的一切：按白名单解析可信路径、建伪控制台起 shell、回 Started(pid)，输出泵 / 输入泵，shell 退出后排空输出、回 Exited(code)。`finally` 里结束整个进程树。 |
| `app.manifest` | `asInvoker`：提权由主程序的 `runas` 发起，清单本身不要求管理员，便于测试直接启动。 |
| `..\VelaShell.Infrastructure\Pty\Shared\*.cs` | 与主程序**共用源码**（`Compile Include` 链接，不做工程引用）：伪控制台封装 `PseudoConsoleProcess`、帧协议 `ElevatedPtyProtocol`、参数解析 `ElevatedPtyHostArguments`、管道对端核验 `PipePeer`。只用 BCL。 |

主程序一侧的对应实现是 `src/VelaShell.Infrastructure/Pty/ElevatedShellStream.cs`（`IShellStreamWrapper`）与 `ElevatedShellSupport.cs`（可用性、策略开关）。

## 🔑 核心思路

- **管道由主程序建、宿主来连**：完整性级别「不许往上写」—— 普通权限的主程序打不开管理员进程建的对象，反过来可以。管道 ACL：当前用户全权；`BUILTIN\Administrators` 读写（标准用户输入另一个管理员的凭据提权时，宿主以那个管理员身份运行）；拒绝网络登录。最多一个实例，且必须是第一个实例（`FirstPipeInstance`）。
- **双向核验对端，不靠名字保密**：
  - 主程序：`GetNamedPipeClientProcessId` 必须等于自己 `runas` 拉起的那个 PID。
  - 宿主：`GetNamedPipeServerProcessId` 必须等于 `--parent`，且那个进程的映像与本宿主在同一目录。
  - Hello 里的随机数用 `FixedTimeEquals` 比对，只是兜底：它在命令行里，同一用户的普通进程读得到，真正的绑定是上面两条 PID 核验。
- **shell 只认白名单与可信路径**：`--shell` 只能是 `pwsh` / `powershell` / `cmd`，不接受任意命令行（UAC 详情里能看到完整参数，用户看到的就是会执行的）。可执行文件只从 `System32`、`Program Files` 或 Microsoft.PowerShell 的受保护 `WindowsApps` 包目录找(装到其它盘的 `X:\WindowsApps\包全名` 另须包来源是部署服务、目录与 `pwsh.exe` 归 SYSTEM / TrustedInstaller / Administrators 所有;宿主自己还会列举系统盘的 `WindowsApps`,换另一个管理员账号过 UAC 也找得到;注册给当前账号的包优先于只暂存的包 —— 商店下载好、等 PowerShell 全部退出才注册的新版本当前账号启动不了) —— 不看 PATH、`ComSpec`，因为 `HKCU\Environment` 普通权限就能改；WindowsApps 里的执行别名也不会被当成真实程序。
- **握手之后才起 shell**：Accept 之前什么都不执行，核验失败直接以退出码 4 退出，一个字节也不发。
- **进程树跟着宿主走**：shell 放进带 `KILL_ON_JOB_CLOSE` 的作业对象。主程序结束不了管理员进程，所以由宿主收尾：收到 Terminate、管道断开、或者 shell 自己退出，都会结束整个树。
- **自包含发布与主程序共享运行时**：与 `VelaShell.PluginHost` 同一模式 —— 主程序工程引用本工程，产物落在同一目录，`Release` 自包含。不走 NativeAOT。

## 🔌 启动契约（命令行）

| 参数 | 含义 |
|------|------|
| `--pipe` | 管道名（`vse-` + 24 位十六进制；只许 ASCII 字母、数字、`-`，≤64）。 |
| `--parent` | 主程序 PID，用来核验管道服务端。 |
| `--shell` | `pwsh` / `powershell` / `cmd`。 |
| `--cwd` | 起始目录；不是存在的绝对路径时回落到用户主目录（可选）。 |
| `--cols` / `--rows` | 初始尺寸（可选，默认 80×25）。 |
| `--nonce` | Hello 里回送的一次性随机数。 |

未知、重复、缺值的参数一律拒绝（退出码 2）。

## 📡 帧协议

`[类型 u8][长度 i32 LE][负载]`，负载上限 1 MiB，协议版本 1。

| 方向 | 类型 | 负载 |
|------|------|------|
| 宿主 → 主程序 | `Hello` 0x01 | 版本 + 随机数 |
| 主程序 → 宿主 | `Accept` 0x02 | 空 |
| 宿主 → 主程序 | `Started` 0x03 / `Output` 0x04 / `Exited` 0x05 / `Failed` 0x06 | shell PID / 输出字节 / 退出码 / UTF-8 原因 |
| 主程序 → 宿主 | `Input` 0x10 / `Resize` 0x11 / `Terminate` 0x12 | 输入字节 / 列×行 / 空 |

## 🚪 退出码

| 码 | 含义 |
|----|------|
| 0 | shell 正常结束（退出码经 `Exited` 帧送回，不经进程退出码） |
| 1 | shell 起不来（已发 `Failed`） |
| 2 | 参数不合法 |
| 3 | 连不上管道 |
| 4 | 对端核验失败 |
| 5 | 握手失败 |

## ⚠️ 已知边界

- 与 `sudo` 的 inline 模式同一级别：用户在 UAC 上同意之后，这个标签里的输入来自普通权限的主程序。同一用户下能控制主程序的代码，也就能往这个标签里打字 —— 这是 UAC「同意即提权」模型本身的边界，不是这里能消掉的。宿主侧只保证别的进程**冒充不了**主程序。
- 管理员 PowerShell 照常加载用户的 `$PROFILE`（普通权限可写），与在开始菜单里「以管理员身份运行」PowerShell 相同。
- MSIX 包要在清单里声明受限能力 `allowElevation` 才能 `runas`（`build/msix/AppxManifest.template.xml`），提交商店时需说明用途。

测试：`tests/VelaShell.Infrastructure.Tests/ElevatedPtyProtocolTests.cs`（协议与参数）、`ElevatedShellStreamTests.cs`（不经 UAC 直接拉起本宿主的端到端用例，含核验失败、UAC 被拒、缺宿主）。
