using System.Text;
using VelaShell.Core.OutputRules;
using VelaShell.Core.Ssh;
using VelaShell.Terminal.Emulation;
using WowUI.Core;

namespace VelaShell.Terminal;

/// <summary>
/// 终端仿真器接口，可在多种实现之间切换。
/// </summary>
public interface ITerminalEmulator : IDisposable
{
    /// <summary>当前光标行位置。</summary>
    int CursorRow { get; }

    /// <summary>当前光标列位置。</summary>
    int CursorCol { get; }

    /// <summary>要保留的回滚行数（主屏；备用屏恒无回滚）。</summary>
    int ScrollbackLines { get; set; }

    /// <summary>要嵌入 UI 的 WowUI 组件。</summary>
    WowComponent Control { get; }

    /// <summary>当前列数。</summary>
    int Columns { get; }

    /// <summary>当前行数。</summary>
    int Rows { get; }

    /// <summary>缓冲区中的总行数（回滚历史行 + 当前可视行）。</summary>
    int TotalLines { get; }

    /// <summary>当前视口顶部在总行序列中的行索引（用于滚动定位）。</summary>
    int ViewportRow { get; }

    /// <summary>把来自 SSH 流的原始字节喂入终端。</summary>
    void Feed(byte[] data);

    /// <summary>复位终端。提供分隔行时归档主屏输出，否则清空回滚并从空屏开始。</summary>
    void BeginNewSession(string? separator);

    /// <summary>改变终端尺寸。</summary>
    void Resize(int cols, int rows);

    /// <summary>用户键入输入时触发（用于发送到 SSH）。</summary>
    event Action<byte[]>? UserInput;

    /// <summary>
    /// 仅“用户产生”的输入（键盘/IME/鼠标上报/粘贴/程序化写入），不含终端的协议自动应答
    /// （光标位置报告、设备属性等也经 <see cref="UserInput" /> 发往 PTY，但并非用户键入）。
    /// </summary>
    event Action<byte[]>? TypedInput;

    /// <summary>
    /// 终端的字符单元格网格尺寸变化时触发（例如控件以新尺寸完成布局），
    /// 以便宿主 PTY 调整大小与之匹配。网格没变、只是像素变了（改字号、换到缩放不同的显示器）也会触发。
    /// </summary>
    event Action<PtySize>? PtySizeChanged;

    /// <summary>
    /// 当前网格对应的 PTY 尺寸（行列 + 物理像素），供新挂上的传输补推一次 ——
    /// 挂流之前触发的 <see cref="PtySizeChanged" /> 没有人接。
    /// </summary>
    PtySize CurrentPtySize { get; }

    /// <summary>
    /// shell 上报当前工作目录时触发（绝对路径）。用于「文件浏览器跟随终端目录」。来自 feed 线程。
    /// </summary>
    event Action<string>? WorkingDirectoryChanged;

    /// <summary>
    /// 最近一次目录上报带的主机：OSC 7 的 <c>file://主机/路径</c> 里那一段（可能为空串）。
    /// </summary>
    string? WorkingDirectoryHost => null;

    /// <summary>
    /// 对端 shell 报「命令开始执行」（OSC 133 / 633 的 <c>C</c>）。来自 feed 线程。
    /// </summary>
    event Action? CommandStarted;

    /// <summary>
    /// 一条命令结束（OSC 133 / 633 的 <c>D</c>，参数为退出码，没报时为 null）。来自 feed 线程。
    /// </summary>
    event Action<int?>? CommandFinished;

    /// <summary>
    /// 一条自动应答规则（设置 → 输出规则）命中了远端一条等着输入的提示（UI 线程）。
    /// </summary>
    event Action<OutputTriggerHit>? OutputTriggerFired;

    /// <summary>当前会话字符集：解码对端输出与编码用户输入共用同一套。</summary>
    Encoding SessionEncoding { get; }

    /// <summary>以编程方式发送输入字节，如同用户键入一样。</summary>
    void WriteInput(byte[] data);

    /// <summary>按终端自身编码和状态发送已提交文本。</summary>
    void WriteTextInput(string text);

    /// <summary>按终端自身模式编码并发送一个非文本按键。</summary>
    bool WriteKeyInput(TerminalKey key, KeyModifiers modifiers, string? text = null);

    /// <summary>按终端的 bracketed-paste 状态发送粘贴文本。</summary>
    void WritePasteInput(string text);

    /// <summary>
    /// 发送一段<b>不是用户此刻动手</b>的输入（输出规则的自动应答）：正文字节之后按需再按一次 Enter。
    /// </summary>
    void WriteBackgroundInput(byte[] data, bool submit);

    /// <summary>远端是否开着括号粘贴（DECSET 2004）。</summary>
    bool IsBracketedPasteEnabled { get; }

    /// <summary>获取终端缓冲区中指定行的文本内容。</summary>
    string GetBufferLine(int row);
}
