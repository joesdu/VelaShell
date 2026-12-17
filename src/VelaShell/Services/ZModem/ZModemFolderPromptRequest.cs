namespace VelaShell.Services.ZModem;

/// <summary>向视图层请求选择 ZMODEM 下载保存目录的参数。</summary>
/// <param name="SuggestedDirectory">建议起始目录(已展开的本地默认下载目录)。</param>
/// <param name="FirstFileName">本次接收会话首个文件的名称(用于对话框标题)。</param>
/// <param name="FileSize">首个文件的字节数;未知时为 <see langword="null" />。</param>
public sealed record ZModemFolderPromptRequest(
    string SuggestedDirectory,
    string FirstFileName,
    long? FileSize);
