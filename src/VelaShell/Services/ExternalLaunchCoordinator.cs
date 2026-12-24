using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using VelaShell.Controls.Themes;
using VelaShell.Core.Data;
using VelaShell.Core.Logging;
using VelaShell.Core.Models;
using VelaShell.Core.Resources;
using VelaShell.Infrastructure.Startup;
using VelaShell.ViewModels;
using VelaShell.Views;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Desktop;
using WowUI.Layout;
using WowUI.Style;

namespace VelaShell.Services;

/// <summary>
/// 处理从进程外来的登录请求(Xshell 兼容登录):把 <see cref="ExternalLaunchRequest" /> 落成一次真正的连接。
/// </summary>
public sealed partial class ExternalLaunchCoordinator(
    MainWindowViewModel viewModel,
    ISettingsService? settingsService,
    ISessionRepository? sessionRepository,
    IAuditLogService? auditLog = null,
    Func<WowUIDesktopSession?>? ownerProvider = null)
{
    private static readonly ILogger Log = AppLog.For("VelaShell");
    private const int SwShow = 5;

    private readonly MainWindowViewModel _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));

    /// <summary>处理一条请求。全程不抛:外部拉起失败最多是一句提示,绝不能掀翻应用。</summary>
    public async Task HandleAsync(ExternalLaunchRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        try
        {
            BringToFront();
            if (request.Kind != ExternalLaunchKind.Connect)
            {
                return;
            }
            await _viewModel.WaitForLockScreenAsync().ConfigureAwait(true);

            AppSettings settings = settingsService is not null
                ? await settingsService.GetSettingsAsync().ConfigureAwait(true)
                : new AppSettings();
            if (!settings.Security.AllowExternalLaunch)
            {
                _viewModel.Toasts.Warning(Strings.Get("ExtLaunch_Blocked"));
                return;
            }
            if (!request.IsSupported)
            {
                await MessageDialog.ShowMessageAsync(
                    Strings.Get("ExtLaunch_Title"),
                    Strings.Format("ExtLaunch_UnsupportedScheme", request.Scheme),
                    MessageDialogKind.Warning,
                    ResolveOwner()).ConfigureAwait(true);
                return;
            }
            bool confirmed = await ConfirmAsync(request, settings).ConfigureAwait(true);
            if (!confirmed)
            {
                return;
            }

            SessionProfile profile = await ResolveProfileAsync(request, sessionRepository).ConfigureAwait(true);
            await AuditAsync(request).ConfigureAwait(true);
            _viewModel.Toasts.Info(Strings.Format("ExtLaunch_Connecting", request.DisplayTarget));
            await _viewModel.TryConnectProfileAsync(profile, ExternalLaunchRequest.NormalizeTabName(request.TabName))
                .ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            Log.LogWarning(ex, "External launch failed");
        }
    }

    private WowUIDesktopSession? ResolveOwner() => ownerProvider?.Invoke() ?? VelaUiHost.MainSession;

    private async Task AuditAsync(ExternalLaunchRequest request)
    {
        if (auditLog is null)
        {
            return;
        }
        try
        {
            await auditLog.WriteAsync(new AuditEntry
            {
                Category = "security",
                Action = "external-launch",
                Detail = request.ToString()
            }).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            // 审计写失败不拦连接。
        }
    }

    /// <summary>把主窗口唤到前台:外部拉起的第一反应必须是「看得见」,哪怕后面还要确认。</summary>
    private void BringToFront()
    {
        if (ResolveOwner() is not { IsClosed: false } session)
        {
            return;
        }
        if (session.Window.IsMinimized)
        {
            session.Window.Restore();
        }
        if (OperatingSystem.IsWindows() && session.Window.NativeWindowHandle != 0)
        {
            _ = ShowWindow(session.Window.NativeWindowHandle, SwShow);
            _ = SetForegroundWindow(session.Window.NativeWindowHandle);
        }
    }

    private async Task<bool> ConfirmAsync(ExternalLaunchRequest request, AppSettings settings)
    {
        if (!settings.Security.ConfirmExternalLaunch
            || settings.Security.TrustedExternalLaunchTargets.Contains(request.TrustKey, StringComparer.OrdinalIgnoreCase))
        {
            return true;
        }

        var content = new ExternalLaunchSummaryComponent(request);
        bool confirmed = await MessageDialog.ShowCustomAsync(
            Strings.Get("ExtLaunch_Title"),
            content,
            Strings.Get("ExtLaunch_Connect"),
            Strings.Cancel,
            showCancel: true,
            MessageDialogKind.Question,
            owner: ResolveOwner()).ConfigureAwait(true);
        if (!confirmed)
        {
            return false;
        }
        if (content.TrustChecked && settingsService is not null)
        {
            settings.Security.TrustedExternalLaunchTargets.Add(request.TrustKey);
            try
            {
                await settingsService.SaveSettingsAsync(settings).ConfigureAwait(true);
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException)
            {
                // 信任没记住不影响本次连接。
            }
        }
        return true;
    }

    private static string OriginText(ExternalLaunchOrigin origin) =>
        origin switch
        {
            ExternalLaunchOrigin.UrlProtocol => Strings.Get("ExtLaunch_OriginUrlProtocol"),
            ExternalLaunchOrigin.SessionFile => Strings.Get("ExtLaunch_OriginSessionFile"),
            _ => Strings.Get("ExtLaunch_OriginCommandLine")
        };

    /// <summary>请求 → 会话配置。</summary>
    internal static async Task<SessionProfile> ResolveProfileAsync(ExternalLaunchRequest request, ISessionRepository? repository)
    {
        if (!request.HasCredentials && repository is not null)
        {
            try
            {
                List<SessionProfile> saved = await repository.GetAllSessionsAsync().ConfigureAwait(true);
                SessionProfile? match = saved.FirstOrDefault(p =>
                    p.ConnectionType == request.ConnectionType
                    && string.Equals(p.Host, request.Host, StringComparison.OrdinalIgnoreCase)
                    && p.Port == request.Port
                    && (request.Username.Length == 0
                        || string.Equals(p.Username, request.Username, StringComparison.Ordinal)));
                if (match is not null)
                {
                    return match;
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException)
            {
                // 仓储读不到就现搭一份临时配置。
            }
        }

        return new SessionProfile
        {
            Name = request.DisplayTarget,
            ConnectionType = request.ConnectionType,
            Host = request.Host,
            Port = request.Port,
            Username = request.Username,
            AuthMethod = request.CertificatePath is not null ? AuthMethod.Certificate
                : request.PrivateKeyPath is not null ? AuthMethod.PrivateKey
                : AuthMethod.Password,
            Password = request.Password,
            PrivateKeyPath = request.PrivateKeyPath,
            CertificatePath = request.CertificatePath,
            RememberPassword = false,
            Ftp = request.ConnectionType == ConnectionType.FTP
                ? new FtpSettings
                {
                    EncryptionMode = request.Scheme == "ftps"
                        ? FtpEncryptionMode.Explicit
                        : FtpEncryptionMode.None
                }
                : null
        };
    }

    [LibraryImport("user32.dll", EntryPoint = "ShowWindow")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ShowWindow(nint hWnd, int nCmdShow);

    [LibraryImport("user32.dll", EntryPoint = "SetForegroundWindow")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(nint hWnd);

    private sealed class ExternalLaunchSummaryComponent(ExternalLaunchRequest request) : ArcComponentBase
    {
        private ArcCheckbox? _trustCheckbox;

        public bool TrustChecked => _trustCheckbox?.Checked == true;

        protected override NodeId Build(ref ComponentMountContext ctx, ref DisposableBag disposables)
        {
            AttachArena(ctx.Arena);
            NodeArena arena = ctx.Arena;
            VelaThemeTokens tokens = VelaUiHost.ThemeState.Tokens.Peek();

            NodeId root = ctx.CreateElement(ElementTag.Div, "ExternalLaunchSummary");
            StyleResolver.SetInlineStyle(arena, root, new StyleDeclaration
            {
                IsFlexRow = false,
                Gap = 12f
            });

            NodeId table = ctx.CreateElement(ElementTag.Div, "ExternalLaunchFields");
            ctx.AttachChild(root, table);
            StyleResolver.SetInlineStyle(arena, table, new StyleDeclaration
            {
                IsFlexRow = false,
                Gap = 6f
            });

            AddRow(ref ctx, arena, table, tokens, Strings.Get("ExtLaunch_Origin"), OriginText(request.Origin), mono: false);
            AddRow(ref ctx, arena, table, tokens, Strings.Get("ExtLaunch_Target"), request.DisplayTarget, mono: true);
            AddRow(ref ctx, arena, table, tokens, Strings.Get("ExtLaunch_Protocol"), request.Scheme.ToUpperInvariant(), mono: false);
            AddRow(
                ref ctx,
                arena,
                table,
                tokens,
                Strings.Get("ExtLaunch_Credential"),
                Strings.Get(!request.HasCredentials ? "ExtLaunch_CredentialNone" : "ExtLaunch_CredentialSupplied"),
                mono: false);

            if (ExternalLaunchRequest.NormalizeTabName(request.TabName) is { } tabName)
            {
                AddRow(ref ctx, arena, table, tokens, Strings.Get("ExtLaunch_TabName"), tabName, mono: false);
            }

            _trustCheckbox = new ArcCheckbox
            {
                Label = Strings.Get("ExtLaunch_TrustTarget"),
                Config = VelaUiHost.ArcConfig
            };
            ctx.MountChild(_trustCheckbox, root, ref disposables);
            BindConfigThemeIfPresent(arena, root, ref disposables);
            return root;
        }

        protected override void RegisterOwnStyleSheet(
            NodeArena arena,
            in ResolvedTheme theme,
            StyleSheetCache cache,
            ArcConfigProvider? config)
        {
            // All child styles are resolved from VelaThemeTokens inline.
        }

        private static void AddRow(
            ref ComponentMountContext ctx,
            NodeArena arena,
            NodeId parent,
            VelaThemeTokens tokens,
            string label,
            string value,
            bool mono)
        {
            NodeId row = ctx.CreateElement(ElementTag.Div, "ExternalLaunchRow");
            ctx.AttachChild(parent, row);
            StyleResolver.SetInlineStyle(arena, row, new StyleDeclaration
            {
                IsFlexRow = true,
                AlignItems = (byte)AlignItems.Center,
                Gap = 12f
            });

            NodeId caption = ctx.CreateText(row, label, "ExternalLaunchCaption");
            StyleResolver.SetInlineStyle(arena, caption, new StyleDeclaration
            {
                Color = tokens.TextSecondary,
                FontSize = 12f
            });
            arena.GetLayoutSpec(caption).MinWidth = 88f;

            NodeId content = ctx.CreateText(row, value, "ExternalLaunchValue");
            StyleResolver.SetInlineStyle(arena, content, new StyleDeclaration
            {
                Color = mono ? tokens.AccentText : tokens.TextPrimary,
                FontFamily = mono ? VelaEmbeddedFonts.DefaultUiMonoFontStack : VelaEmbeddedFonts.DefaultUiFontStack,
                FontSize = 12f,
                FlexGrow = 1f
            });
            arena.GetLayoutSpec(content).FlexShrink = 1f;
        }
    }
}
