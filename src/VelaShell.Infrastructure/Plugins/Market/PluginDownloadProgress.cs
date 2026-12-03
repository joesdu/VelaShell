namespace VelaShell.Infrastructure.Plugins.Market;

/// <summary>插件包下载流的进度快照,不表示摘要已通过校验。</summary>
/// <param name="BytesReceived">已复制的包字节数。</param>
/// <param name="TotalBytes">HTTP 声明的长度,其次取下载票据中的包大小;未知时为 null。</param>
/// <param name="BytesPerSecond">最近一次采样间隔内的平均字节速率;无法计时时为零。</param>
public readonly record struct PluginDownloadProgress(long BytesReceived, long? TotalBytes, double BytesPerSecond);
