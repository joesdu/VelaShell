using VelaShell.Core.Models;
using VelaShell.Core.Resources;
using VelaShell.Docking.Controls;
using VelaShell.Docking.Model;
using VelaShell.Infrastructure.Ssh;
using VelaShell.Services;
using VelaShell.Views;
using WowUI.Core;
using WowUI.Style;

namespace VelaShell.Docking;

/// <summary>
/// 文档型连接（独立 SFTP、FTP、S3/WebDAV 等插件协议、Redis 等插件工作台）在
/// 握手完成之前占位的标签页，连上后由 <see cref="DockWorkspace.ReplaceDocument" /> 原位替换为真文档。
/// </summary>
public sealed class ConnectingDocument : DockDocument, IDockViewProvider
{
    /// <summary>建一个「连接中」占位标签。</summary>
    public ConnectingDocument(SessionProfile profile, string typeLabel, string? displayName = null)
    {
        Profile = profile ?? throw new ArgumentNullException(nameof(profile));
        TypeLabel = typeLabel;
        HasCustomTitle = displayName is not null;
        Id = $"connecting-{Guid.NewGuid():N}";
        Title = displayName ?? (string.IsNullOrWhiteSpace(profile.Name) ? profile.Host : profile.Name);
        IsSessionDocument = true;
    }

    /// <summary>正在连接的配置。</summary>
    public SessionProfile Profile { get; }

    /// <summary>连接归组种类（如 <c>files</c> / <c>workspace</c>），用于同连接多开自动序号归组。</summary>
    internal string ConnectionGroupKind { get; init; } = "files";

    /// <summary>「远程 + 远程」双栏一次连两台时的右栏配置；其余连接为 null。</summary>
    public SessionProfile? SecondaryProfile { get; init; }

    /// <summary>连接类型的展示名（SFTP / FTP / S3 / Redis…）。</summary>
    public string TypeLabel
    {
        get;
        set
        {
            SetField(ref field, value);
            OnPropertyChanged(nameof(ConnectionTooltip));
        }
    }

    /// <summary>标签与覆盖层里指代这条连接的名称。</summary>
    public string DisplayName => Title;

    internal void RefreshTitle(string title)
    {
        Title = title;
        OnPropertyChanged(nameof(DisplayName));
        OnPropertyChanged(nameof(OverlayTitle));
        OnPropertyChanged(nameof(ConnectionTooltip));
    }

    /// <summary>标签上的状态圆点状态。</summary>
    public SessionStatus Status
    {
        get;
        private set
        {
            SetField(ref field, value);
            OnPropertyChanged(nameof(IsConnecting));
            OnPropertyChanged(nameof(HasError));
        }
    } = SessionStatus.Connecting;

    /// <summary>是否仍在连接（决定覆盖层显示转圈还是失败卡片）。</summary>
    public bool IsConnecting => Status == SessionStatus.Connecting;

    /// <summary>是否已失败。</summary>
    public bool HasError => Status == SessionStatus.Error;

    /// <summary>失败原因；<see cref="HasError" /> 为真时才有意义。</summary>
    public string? ErrorMessage
    {
        get;
        private set => SetField(ref field, value);
    }

    /// <summary>覆盖层标题：连接中为「正在连接 X」，失败后为「连接失败」。</summary>
    public string OverlayTitle =>
        HasError
            ? Strings.Get("Msg_ConnectionFailedTitle")
            : Strings.Format("Msg_ConnectingToTitle", DisplayName);

    /// <summary>覆盖层详情：连接中给一句“正在建立会话”，失败后给具体原因。</summary>
    public string OverlayDetail =>
        HasError ? ErrorMessage ?? string.Empty : Strings.Get("Msg_ConnectingDetail");

    /// <summary>从连接配置派生的强调色，与真文档标签上的那条色带同源。</summary>
    public ColorRgba ConnectionAccentBrush => ConnectionAccent.ColorForProfile(Profile);

    /// <summary><see cref="ConnectionAccentBrush" /> 的强类型别名。</summary>
    public ColorRgba ConnectionAccentColor => ConnectionAccentBrush;

    /// <summary>标签悬停提示。</summary>
    public string ConnectionTooltip => $"{DisplayName} · {TypeLabel} · {Strings.Connecting}";

    /// <summary>用户点了「取消」时的回调。</summary>
    public Action? CancelRequested { get; set; }

    /// <summary>用户点了「重试」时的回调。</summary>
    public Action? RetryRequested { get; set; }

    /// <summary>取消这次连接。</summary>
    public void Cancel() => CancelRequested?.Invoke();

    /// <summary>重试这次连接。</summary>
    public void Retry() => RetryRequested?.Invoke();

    /// <summary>上一次败在算法协商上且可一键放开时的补救描述。</summary>
    public SshAlgorithmRemedy? AlgorithmRemedy
    {
        get;
        private set
        {
            SetField(ref field, value);
            OnPropertyChanged(nameof(HasAlgorithmRemedy));
            OnPropertyChanged(nameof(AlgorithmRemedyTip));
        }
    }

    /// <summary>失败卡片上是否显示「放开这几个算法并重连」。</summary>
    public bool HasAlgorithmRemedy => AlgorithmRemedy is not null;

    /// <summary>算法放开按钮的悬停说明。</summary>
    public string AlgorithmRemedyTip => AlgorithmRemedy is { } remedy
        ? SshAlgorithmRemedyFlow.ButtonTip(remedy, SshAlgorithmRemedyFollowUp.Reconnect)
        : string.Empty;

    /// <summary>用户点了「放开这几个算法并重连」时的回调。</summary>
    public Action? AllowAlgorithmsRequested { get; set; }

    /// <summary>放开这几个算法并重连。</summary>
    public void AllowAlgorithms() => AllowAlgorithmsRequested?.Invoke();

    /// <summary>转入失败态：标签圆点变红，覆盖层换成失败卡片。</summary>
    public void MarkFailed(string message, SshAlgorithmRemedy? remedy = null)
    {
        ErrorMessage = message;
        AlgorithmRemedy = remedy;
        Status = SessionStatus.Error;
        RaiseOverlayChanged();
    }

    /// <summary>转回连接中（重试时）。</summary>
    public void MarkConnecting()
    {
        ErrorMessage = null;
        AlgorithmRemedy = null;
        Status = SessionStatus.Connecting;
        RaiseOverlayChanged();
    }

    /// <inheritdoc />
    public WowComponent CreateView() => new ConnectingDocumentView { DataContext = this };

    private void RaiseOverlayChanged()
    {
        OnPropertyChanged(nameof(OverlayTitle));
        OnPropertyChanged(nameof(OverlayDetail));
    }
}
