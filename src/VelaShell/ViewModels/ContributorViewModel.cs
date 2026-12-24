using ReactiveUI;
using VelaShell.Services;
using WowUI.Rendering.Abstractions;

namespace VelaShell.ViewModels;

/// <summary>
/// 关于页贡献者条目(仅保留头像与名称):
/// 头像从 GitHub 异步拉取并解码为 <see cref="DecodedImage" />,离线/失败时回退为首字母圆形占位;点击跳转 GitHub 主页。
/// </summary>
public sealed class ContributorViewModel(string handle) : ReactiveObject
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(10) };
    private static readonly TimeSpan RetryBackoff = TimeSpan.FromMinutes(5);
    private static DateTime _lastFailureUtc = DateTime.MinValue;

    /// <summary>GitHub 用户名(不含 @)。</summary>
    public string Handle { get; } = handle;

    /// <summary>显示名(带 @ 前缀)。</summary>
    public string Display => "@" + Handle;

    /// <summary>贡献者 GitHub 主页地址(点击头像时跳转)。</summary>
    public string Url => $"https://github.com/{Handle}";

    /// <summary>头像加载失败时的首字母占位。</summary>
    public string Initial => Handle.Length > 0 ? Handle[..1].ToUpperInvariant() : "?";

    /// <summary>头像在宿主图片注册表中的稳定键。</summary>
    public ImageKey AvatarKey { get; } = ImageKey.FromUri($"velashell://contributor/{handle}");

    /// <summary>异步拉取到的 GitHub 头像;加载完成前为 <c>null</c>(此时显示首字母占位)。</summary>
    public DecodedImage? Avatar
    {
        get;
        private set
        {
            this.RaiseAndSetIfChanged(ref field, value);
            this.RaisePropertyChanged(nameof(HasAvatar));
        }
    }

    /// <summary>是否已成功加载头像(供视图在头像与占位之间切换)。</summary>
    public bool HasAvatar => Avatar is not null;

    /// <summary>拉取 GitHub 头像(72px,幂等;任何失败都静默保留占位,并进入进程级退避)。</summary>
    public async Task LoadAvatarAsync()
    {
        if (Avatar is not null || DateTime.UtcNow - _lastFailureUtc < RetryBackoff)
        {
            return;
        }
        try
        {
            byte[] bytes = await Http.GetByteArrayAsync($"https://avatars.githubusercontent.com/{Handle}?s=72");
            if (SimdCodecsImageDecoder.Default.TryDecode(bytes, out DecodedImage? decoded, premultiplyAlpha: true)
                && decoded is not null)
            {
                VelaUiDispatcher.Post(() =>
                {
                    VelaUiHost.MainPipeline?.Images.Register(AvatarKey, decoded);
                    Avatar = decoded;
                });
            }
        }
        catch
        {
            _lastFailureUtc = DateTime.UtcNow;
        }
    }
}
