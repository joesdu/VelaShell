namespace VelaShell.Core.Archives;

/// <summary>解压时遇到目标位置已有同名文件,用户怎么选(WinRAR 式的是 / 否 / 全部是 / 全部否,外加取消)。</summary>
public enum ArchiveConflictChoice
{
    /// <summary>用压缩包里的替换这一个。</summary>
    Replace,

    /// <summary>保留现有的这一个,包里的丢掉。</summary>
    Skip,

    /// <summary>这一个以及之后的同名文件都替换,不再问。</summary>
    ReplaceAll,

    /// <summary>这一个以及之后的同名文件都保留,不再问。</summary>
    SkipAll,

    /// <summary>整次解压作罢:目标文件夹一个文件都不动(先解在临时文件夹里,问完才合并)。</summary>
    Cancel,
}

/// <summary>一个文件的大小与修改时间(弹窗里给用户比较两边用)。</summary>
/// <param name="Size">字节数。</param>
/// <param name="Modified">修改时间。</param>
public sealed record ArchiveFileFacts(long Size, DateTimeOffset Modified);

/// <summary>一处同名冲突。</summary>
/// <param name="RelativePath">相对目标文件夹的路径,用 <c>/</c> 分隔(弹窗里显示的就是它)。</param>
/// <param name="ExistingPath">目标位置现有文件的完整路径。</param>
/// <param name="IncomingPath">压缩包里那一份(已解在临时文件夹里)的完整路径。</param>
public sealed record ArchiveConflict(string RelativePath, string ExistingPath, string IncomingPath)
{
    /// <summary>现有文件的大小与时间;查不到为 null。</summary>
    public ArchiveFileFacts? Existing { get; init; }

    /// <summary>包里那一份的大小与时间;查不到为 null。</summary>
    public ArchiveFileFacts? Incoming { get; init; }
}

/// <summary>问用户一处冲突怎么办(界面层实现:弹窗)。</summary>
public delegate Task<ArchiveConflictChoice> ArchiveConflictResolver(ArchiveConflict conflict, CancellationToken cancellationToken);

/// <summary>
/// 一次解压里的冲突决定:记住「全部替换 / 全部保留」,之后的冲突不再问。
/// </summary>
/// <param name="resolver">问用户的那个回调。</param>
public sealed class ArchiveConflictSession(ArchiveConflictResolver resolver)
{
    private readonly ArchiveConflictResolver _resolver = resolver ?? throw new ArgumentNullException(nameof(resolver));
    private bool? _all;

    /// <summary>这一处替不替换:true 替换,false 保留现有的,null 用户取消了整次解压。</summary>
    public async Task<bool?> ShouldReplaceAsync(ArchiveConflict conflict, CancellationToken cancellationToken)
    {
        if (_all is { } all)
        {
            return all;
        }
        // 不加 ConfigureAwait(false):回调是界面弹窗,要回到调用方(界面线程)的上下文里再问下一个。
        ArchiveConflictChoice choice = await _resolver(conflict, cancellationToken);
        switch (choice)
        {
            case ArchiveConflictChoice.Replace:
                return true;
            case ArchiveConflictChoice.Skip:
                return false;
            case ArchiveConflictChoice.ReplaceAll:
                _all = true;
                return true;
            case ArchiveConflictChoice.SkipAll:
                _all = false;
                return false;
            default:
                return null;
        }
    }
}

/// <summary>合并临时文件夹之后的统计。</summary>
/// <param name="Replaced">替换了几个现有文件。</param>
/// <param name="Kept">保留了几个现有文件(用户选了跳过)。</param>
/// <param name="Mismatched">一边是文件夹、一边是文件(或链接)的同名项:不替换,原样留着(相对路径)。</param>
public sealed record ArchiveMergeSummary(int Replaced, int Kept, IReadOnlyList<string> Mismatched);
