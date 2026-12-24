using System.Globalization;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using VelaShell.Core.Models;
using VelaShell.Core.Resources;
using VelaShell.Core.Services;
using VelaShell.Localization;
using VelaShell.Services;
using VelaShell.Services.Syntax;
using WowUI.ArcDesign;
using WowUI.Core;
using WowUI.Desktop;
using WowUI.Platform.Abstractions;
using WowUI.Style;
using FireAndForget = VelaShell.Services.FireAndForget;

namespace VelaShell.Views;

/// <summary>
/// SFTP「打开」的内置快速文本编辑器: 文件已由 <c>FileBrowserViewModel</c> 下载到本地临时副本;
/// 保存时按选定编码与换行符写回临时文件并上传回服务器, 关闭时清理临时副本。
/// </summary>
public partial class RemoteFileEditorView
{
    private const long LargeFileThresholdBytes = 5L * 1024 * 1024;

    internal sealed record HighlightedSegment(string Key, string Text, ColorRgba Color);
    internal sealed record HighlightedLine(
        int LineNumber,
        string LineNumberText,
        bool IsActive,
        bool HasMatch,
        IReadOnlyList<HighlightedSegment> Tokens);

    private readonly string _fileName = string.Empty;
    private readonly string _remotePath = string.Empty;
    private readonly string _localPath = string.Empty;
    private readonly Func<Task>? _uploadAsync;
    private readonly Encoding? _sessionEncoding;
    private readonly IThemeService? _themeService;

    private readonly ArcScopedState<string> _text = new(string.Empty);
    private readonly ArcScopedState<string> _statusText = new(string.Empty);
    private readonly ArcScopedState<bool> _isReadOnly = new(true);
    private readonly ArcScopedState<bool> _isSaving = new(false);
    private readonly ArcScopedState<bool> _isLoaded = new(false);
    private readonly ArcScopedState<bool> _wordWrap = new(false);
    private readonly ArcScopedState<bool> _showSearch = new(false);
    private readonly ArcScopedState<bool> _showSyntaxPreview = new(false);
    private readonly ArcScopedState<string> _searchQuery = new(string.Empty);
    private readonly ArcScopedState<int> _activeLine = new(1);
    private readonly ArcScopedState<int> _activeColumn = new(1);
    private readonly ArcScopedState<int> _activeMatchIdx = new(-1);
    private readonly ArcScopedState<string> _encodingId = new("utf-8");
    private readonly ArcScopedState<string> _lineEnding = new("LF");
    private readonly ArcScopedState<int> _uiRevision = new(0);

    private NodeId _encodingSelectHost = NodeId.None;
    private NodeId _eolSelectHost = NodeId.None;
    private ArcSelect<string>? _encodingSelect;
    private ArcSelect<string>? _eolSelect;
    private SyntaxHighlightPlan? _syntaxPlan;
    private IDisposable? _directoryLease;
    private WowUIDesktopSession? _hookedSession;

    private Encoding _encoding = new UTF8Encoding(false);
    private long _revision;
    private long _savedRevision;
    private bool _forceClose;
    private bool _saving;
    private bool _resaveRequested;
    private bool _cleanedUp;
    private Task? _saveTask;

    /// <summary>内容是否有未落到远端的改动。</summary>
    private bool IsDirty
    {
        get
        {
            _ = _uiRevision.Value;
            return _revision != _savedRevision;
        }
    }

    /// <summary>脏状态(回归用例读它: "保存 A 期间敲出 B" 之后必须仍为脏)。</summary>
    internal bool IsDirtyForTest => _revision != _savedRevision;

    /// <summary>发起一次保存并把任务交出去, 便于回归用例按受控顺序推进。</summary>
    internal Task SaveForTestAsync()
    {
        BeginSave();
        return _saveTask ?? Task.CompletedTask;
    }

    /// <summary>无参构造远程文件编辑器窗口。</summary>
    public RemoteFileEditorView()
    {
        Closed += HandleClosedCleanup;
    }

    /// <summary>创建远程文件编辑器窗口并加载本地临时副本内容。</summary>
    public RemoteFileEditorView(
        string fileName,
        string remotePath,
        string localPath,
        Func<Task> uploadAsync,
        Encoding? sessionEncoding = null)
        : this()
    {
        _fileName = fileName ?? string.Empty;
        _remotePath = remotePath ?? string.Empty;
        _localPath = localPath ?? string.Empty;
        _uploadAsync = uploadAsync;
        _sessionEncoding = sessionEncoding;

        _themeService = VelaUiHost.Services?.GetService<IThemeService>();
        if (_themeService is not null)
        {
            _themeService.EffectiveThemeChanged += OnEffectiveThemeChanged;
        }

        _ = LoadFileAsync();
    }

    /// <summary>窗口是否仍处于打开状态。</summary>
    public bool IsOpen => WindowSession is { IsClosed: false };

    /// <summary>以独立工具窗口打开远程文件编辑器。</summary>
    public WowUIDesktopSession? Open(WowUIDesktopSession? owner = null)
    {
        if (WindowSession is { IsClosed: false } existing)
        {
            Activate();
            return existing;
        }
        _directoryLease ??= BuiltInEditTempFiles.TakeOwnership(_localPath);
        string title = string.IsNullOrWhiteSpace(_fileName) ? _remotePath : _fileName;
        WowUIDesktopSession? session = VelaWindowHost.OpenToolWindow(
            this,
            title,
            width: 1160,
            height: 820,
            minWidth: 528f,
            minHeight: 368f,
            owner: owner);
        AttachSessionHooks(session);
        return session;
    }

    /// <summary><see cref="Open" /> 的兼容别名。</summary>
    public WowUIDesktopSession? Show(WowUIDesktopSession? owner = null) => Open(owner);

    /// <summary>激活并还原窗口。</summary>
    public void Activate()
    {
        if (WindowSession is not { IsClosed: false } session)
        {
            return;
        }
        if (session.Window.WindowState == WindowVisualState.Minimized)
        {
            session.Window.Restore();
        }
        session.Window.PostWakeUp();
        session.Pipeline.RequestFrame();
    }

    /// <summary>请求关闭编辑器窗口(保留未保存确认与保存等待守卫)。</summary>
    public void Close() => RequestClose();

    private static ColorRgba AccentColor => VelaUiHost.ThemeState.Tokens.Value.Accent;
    private static ColorRgba MutedColor => VelaUiHost.ThemeState.Tokens.Value.TextMuted;

    private string HeaderTitleText => string.IsNullOrWhiteSpace(_fileName) ? _remotePath : _fileName;
    private string TitleBarDisplayText => IsDirty ? $"• {HeaderTitleText}" : HeaderTitleText;
    private string RemotePathText => _remotePath;
    private static string WordWrapLabel => LocalizedStrings.Instance["Editor_WordWrap"];
    private static string ReloadLabel => LocalizedStrings.Instance["Refresh"];
    private static string SaveTooltip => $"{LocalizedStrings.Instance["Save"]} (Ctrl+S)";
    private static string SearchTipText => $"{LocalizedStrings.Instance["PluginMarket_Search"]} (Ctrl+F)";
    private static string SearchPlaceholder => LocalizedStrings.Instance["Sftp_FilterPlaceholder"];

    private string EditorText => _text.Value;
    private string StatusText => _statusText.Value;
    private bool IsReadOnly => _isReadOnly.Value;
    private bool IsSaving => _isSaving.Value;
    private bool IsLoaded => _isLoaded.Value;
    private bool WordWrap => _wordWrap.Value;
    private bool ShowSearch => _showSearch.Value;
    private bool ShowSyntaxPreview => _showSyntaxPreview.Value;
    private string SearchQuery => _searchQuery.Value;
    private string EncodingLabel => _encodingId.Value.ToUpperInvariant();
    private string LineEndingLabel => _lineEnding.Value;

    private string SyntaxLabel
    {
        get
        {
            _ = _uiRevision.Value;
            return _syntaxPlan?.Name ?? string.Empty;
        }
    }

    private string CaretStatusText =>
        LocalizedStrings.Instance.Format("Editor_CaretStatus", _activeLine.Value, _activeColumn.Value);

    private IReadOnlyList<int> MatchLines
    {
        get
        {
            string query = _searchQuery.Value;
            if (string.IsNullOrEmpty(query))
            {
                return [];
            }
            string[] lines = SplitNormalizedLines(_text.Value);
            var matches = new List<int>();
            for (int i = 0; i < lines.Length; i++)
            {
                if (lines[i].Contains(query, StringComparison.OrdinalIgnoreCase))
                {
                    matches.Add(i + 1);
                }
            }
            return matches;
        }
    }

    private string MatchCountText
    {
        get
        {
            IReadOnlyList<int> matches = MatchLines;
            if (matches.Count == 0)
            {
                return "0";
            }
            int idx = _activeMatchIdx.Value;
            return idx >= 0 && idx < matches.Count
                ? $"{idx + 1} / {matches.Count}"
                : matches.Count.ToString(CultureInfo.InvariantCulture);
        }
    }

    private IReadOnlyList<HighlightedLine> PreviewLines
    {
        get
        {
            _ = _uiRevision.Value;
            string[] lines = SplitNormalizedLines(_text.Value);
            string query = _searchQuery.Value;
            int active = _activeLine.Value;
            ColorRgba defaultColor = VelaUiHost.ThemeState.Tokens.Value.TextPrimary;
            SyntaxHighlightPlan? plan = _syntaxPlan;
            var result = new HighlightedLine[lines.Length];

            for (int i = 0; i < lines.Length; i++)
            {
                int lineNo = i + 1;
                string line = lines[i];
                bool hasMatch = !string.IsNullOrEmpty(query) && line.Contains(query, StringComparison.OrdinalIgnoreCase);
                IReadOnlyList<HighlightedSegment> segments = BuildSegments(lineNo, line, plan, defaultColor);
                result[i] = new HighlightedLine(
                    lineNo,
                    lineNo.ToString(CultureInfo.InvariantCulture),
                    lineNo == active,
                    hasMatch,
                    segments);
            }
            return result;
        }
    }

    private static List<HighlightedSegment> BuildSegments(
        int lineNo,
        string line,
        SyntaxHighlightPlan? plan,
        ColorRgba defaultColor)
    {
        if (line.Length == 0)
        {
            return [new HighlightedSegment($"{lineNo}:empty", " ", defaultColor)];
        }
        if (plan is null)
        {
            return [new HighlightedSegment($"{lineNo}:0", line, defaultColor)];
        }
        IReadOnlyList<SyntaxToken> tokens = plan.TokenizeLine(line);
        if (tokens.Count == 0)
        {
            return [new HighlightedSegment($"{lineNo}:0", line, defaultColor)];
        }
        var segments = new List<HighlightedSegment>(tokens.Count * 2 + 1);
        int cursor = 0;
        for (int t = 0; t < tokens.Count; t++)
        {
            SyntaxToken tok = tokens[t];
            if (tok.Start > cursor)
            {
                segments.Add(new HighlightedSegment($"{lineNo}:p:{cursor}", line[cursor..tok.Start], defaultColor));
            }
            int end = Math.Min(line.Length, tok.Start + tok.Length);
            if (end > tok.Start)
            {
                segments.Add(new HighlightedSegment($"{lineNo}:t:{t}", line[tok.Start..end], tok.Color));
            }
            cursor = Math.Max(cursor, end);
        }
        if (cursor < line.Length)
        {
            segments.Add(new HighlightedSegment($"{lineNo}:tail:{cursor}", line[cursor..], defaultColor));
        }
        return segments;
    }

    private async Task LoadFileAsync()
    {
        _isReadOnly.Value = true;
        byte[] bytes;
        try
        {
            var info = new FileInfo(_localPath);
            if (info.Exists && info.Length > LargeFileThresholdBytes)
            {
                _statusText.Value = Strings.Format(
                    "Editor_TooLarge",
                    (info.Length / (1024.0 * 1024)).ToString("F1"),
                    (LargeFileThresholdBytes / (1024.0 * 1024)).ToString("F0"));
                return;
            }
            bytes = await Task.Run(() => File.ReadAllBytes(_localPath));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _statusText.Value = ex.Message;
            return;
        }

        EditorEncodingDetector.Result detected = EditorEncodingDetector.Detect(bytes, _sessionEncoding);
        _encoding = detected.Encoding;
        string decoded = EditorEncodingDetector.Decode(bytes, detected);
        string detectedEol = decoded.Contains("\r\n", StringComparison.Ordinal) ? "CRLF" : "LF";
        string normalized = decoded.Replace("\r\n", "\n", StringComparison.Ordinal);

        await VelaUiDispatcher.InvokeAsync(() =>
        {
            _encodingId.Value = EncodingToId(_encoding);
            _lineEnding.Value = detectedEol;
            _text.Value = normalized;
            _savedRevision = _revision;
            _isReadOnly.Value = false;
            _isLoaded.Value = true;
            SyncSelectors();
            RefreshSyntaxPlan();
            UpdateCaretFromText(normalized);
            _statusText.Value = detected.FellBackToSessionEncoding
                ? Strings.Format("Editor_LoadedStatusFallback", bytes.Length.ToString("N0"), _encoding.WebName)
                : Strings.Format("Editor_LoadedStatus", bytes.Length.ToString("N0"));
            BumpUi();
        });
    }

    private void RefreshSyntaxPlan()
    {
        try
        {
            string? path = string.IsNullOrEmpty(_remotePath) ? _fileName : _remotePath;
            UiTheme? theme = _themeService is not null
                ? UiThemeCatalog.Resolve(_themeService.CurrentTheme, VelaUiHost.ThemeState.Tokens.Peek().IsDark)
                : null;
            _syntaxPlan = SyntaxHighlightingService.Resolve(path, FirstLineOf(_text.Peek()), theme);
        }
        catch
        {
            _syntaxPlan = null;
        }
        BumpUi();
    }

    private void OnEffectiveThemeChanged() =>
        VelaUiDispatcher.Post(() =>
        {
            if (_isLoaded.Peek())
            {
                RefreshSyntaxPlan();
            }
        });

    private void HandleTextChanged(string value)
    {
        if (_isReadOnly.Peek())
        {
            return;
        }
        string next = value ?? string.Empty;
        if (string.Equals(_text.Peek(), next, StringComparison.Ordinal))
        {
            return;
        }
        _text.Value = next;
        _revision++;
        _statusText.Value = Strings.Get("Editor_Unsaved");
        UpdateCaretFromText(next);
        BumpUi();
    }

    private void UpdateCaretFromText(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            _activeLine.Value = 1;
            _activeColumn.Value = 1;
            return;
        }
        int line = 1;
        int lastNl = -1;
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n')
            {
                line++;
                lastNl = i;
            }
        }
        _activeLine.Value = line;
        _activeColumn.Value = text.Length - lastNl;
    }

    private void HandleReload() => FireAndForget.Run(async () =>
    {
        if (_revision != _savedRevision)
        {
            bool discard = await MessageDialog.ConfirmAsync(
                Strings.Get("Editor_UnsavedTitle"),
                Strings.Get("Editor_UnsavedBody"),
                Strings.Get("Editor_DiscardAndClose"),
                kind: MessageDialogKind.Warning,
                danger: true,
                owner: WindowSession);
            if (!discard)
            {
                return;
            }
        }
        await LoadFileAsync();
    });

    private void HandleSave() => BeginSave();

    private void ToggleWordWrap() => _wordWrap.Value = !_wordWrap.Peek();

    private void ToggleSearch()
    {
        bool next = !_showSearch.Peek();
        _showSearch.Value = next;
        if (!next)
        {
            _searchQuery.Value = string.Empty;
            _activeMatchIdx.Value = -1;
        }
    }

    private void CloseSearch()
    {
        _showSearch.Value = false;
        _searchQuery.Value = string.Empty;
        _activeMatchIdx.Value = -1;
    }

    private void SetSyntaxPreview(bool preview) => _showSyntaxPreview.Value = preview;

    private void HandleSearchQueryChanged(string value)
    {
        _searchQuery.Value = value ?? string.Empty;
        IReadOnlyList<int> matches = MatchLines;
        if (matches.Count > 0)
        {
            _activeMatchIdx.Value = 0;
            _activeLine.Value = matches[0];
        }
        else
        {
            _activeMatchIdx.Value = -1;
        }
    }

    private void HandleSearchNextSubmit(string _) => HandleSearchNext();

    private void HandleSearchNext()
    {
        IReadOnlyList<int> matches = MatchLines;
        if (matches.Count == 0)
        {
            return;
        }
        int next = (_activeMatchIdx.Peek() + 1) % matches.Count;
        _activeMatchIdx.Value = next;
        _activeLine.Value = matches[next];
        _showSyntaxPreview.Value = true;
    }

    private void HandleSearchPrev()
    {
        IReadOnlyList<int> matches = MatchLines;
        if (matches.Count == 0)
        {
            return;
        }
        int cur = _activeMatchIdx.Peek();
        int prev = cur <= 0 ? matches.Count - 1 : cur - 1;
        _activeMatchIdx.Value = prev;
        _activeLine.Value = matches[prev];
        _showSyntaxPreview.Value = true;
    }

    private void SelectPreviewLine(int lineNumber)
    {
        _activeLine.Value = lineNumber;
        _activeColumn.Value = 1;
    }

    private void BeginSave() => _saveTask = SaveAsync();

    private async Task SaveAsync()
    {
        if (_uploadAsync is null || _isReadOnly.Peek())
        {
            return;
        }
        if (_saving)
        {
            _resaveRequested = true;
            return;
        }
        _saving = true;
        _isSaving.Value = true;
        try
        {
            do
            {
                _resaveRequested = false;
                long snapshot = _revision;
                string normalized = _text.Peek().Replace("\r\n", "\n", StringComparison.Ordinal);
                string output = string.Equals(_lineEnding.Peek(), "CRLF", StringComparison.Ordinal)
                    ? normalized.Replace("\n", "\r\n", StringComparison.Ordinal)
                    : normalized;
                _statusText.Value = Strings.Get("Editor_Saving");
                try
                {
                    await File.WriteAllTextAsync(_localPath, output, _encoding);
                    await _uploadAsync();
                }
                catch (Exception ex)
                {
                    _statusText.Value = Strings.Format("Editor_SaveFailed", ex.Message);
                    return;
                }
                _savedRevision = snapshot;
                BumpUi();
                _statusText.Value = _revision != _savedRevision
                    ? Strings.Get("Editor_Unsaved")
                    : Strings.Format("Editor_SavedStatus", DateTime.Now.ToString("HH:mm:ss"));
            } while (_resaveRequested);
        }
        finally
        {
            _saving = false;
            _isSaving.Value = false;
        }
    }

    private void HandleKeyDown(RoutedEvent evt)
    {
        if (evt.KeyCode == (ushort)VirtualKey.S && (evt.Modifiers & KeyModifiers.Control) != 0)
        {
            evt.StopPropagation();
            BeginSave();
            return;
        }
        if (evt.KeyCode == (ushort)VirtualKey.F && (evt.Modifiers & KeyModifiers.Control) != 0)
        {
            evt.StopPropagation();
            _showSearch.Value = true;
            return;
        }
        if (evt.KeyCode == (ushort)VirtualKey.Escape && evt.Modifiers == KeyModifiers.None)
        {
            evt.StopPropagation();
            if (_showSearch.Peek())
            {
                CloseSearch();
            }
            else
            {
                RequestClose();
            }
        }
    }

    private void AttachSessionHooks(WowUIDesktopSession? session)
    {
        if (ReferenceEquals(_hookedSession, session))
        {
            return;
        }
        if (_hookedSession is not null)
        {
            _hookedSession.Closing -= OnSessionClosing;
            _hookedSession.Window.Destroying -= HandleClosedCleanup;
        }
        _hookedSession = session;
        if (_hookedSession is not null)
        {
            _hookedSession.Closing += OnSessionClosing;
            _hookedSession.Window.Destroying += HandleClosedCleanup;
        }
    }

    private void OnSessionClosing(WindowClosingEventArgs args)
    {
        if (_forceClose)
        {
            return;
        }
        if (_saving)
        {
            args.Cancel = true;
            _statusText.Value = Strings.Get("Editor_Saving");
            FireAndForget.Run(WaitForSaveThenCloseAsync);
            return;
        }
        if (_revision != _savedRevision)
        {
            args.Cancel = true;
            FireAndForget.Run(ConfirmDiscardAndCloseAsync);
        }
    }

    private async Task WaitForSaveThenCloseAsync()
    {
        if (_saveTask is { } task)
        {
            try
            {
                await task;
            }
            catch
            {
                // SaveAsync already wrote failure into status bar.
            }
        }
        VelaUiDispatcher.Post(RequestClose);
    }

    private async Task ConfirmDiscardAndCloseAsync()
    {
        bool discard = await MessageDialog.ConfirmAsync(
            Strings.Get("Editor_UnsavedTitle"),
            Strings.Get("Editor_UnsavedBody"),
            Strings.Get("Editor_DiscardAndClose"),
            kind: MessageDialogKind.Warning,
            danger: true,
            owner: WindowSession);
        if (discard)
        {
            _forceClose = true;
            RequestClose();
        }
    }

    private void HandleClosedCleanup()
    {
        if (_cleanedUp)
        {
            return;
        }
        if (!_forceClose && (_saving || _revision != _savedRevision) && WindowSession is { IsClosed: false })
        {
            return;
        }
        _cleanedUp = true;
        AttachSessionHooks(null);
        if (_themeService is not null)
        {
            _themeService.EffectiveThemeChanged -= OnEffectiveThemeChanged;
        }
        try
        {
            string? dir = Path.GetDirectoryName(_localPath);
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
            {
                RemoteEditSessionManager.TryDeleteDirectory(dir, _directoryLease);
            }
        }
        catch
        {
            // Best-effort cleanup; residuals will be purged on next startup.
        }
        finally
        {
            _directoryLease?.Dispose();
            _directoryLease = null;
        }
    }

    private void SyncSelectors()
    {
        if (_encodingSelect is not null)
        {
            _encodingSelect.Value = _encodingId.Peek();
        }
        if (_eolSelect is not null)
        {
            _eolSelect.Value = _lineEnding.Peek();
        }
    }

    private static string EncodingToId(Encoding enc)
    {
        if (enc is UTF8Encoding)
        {
            return enc.GetPreamble().Length > 0 ? "utf-8-bom" : "utf-8";
        }
        if (enc.CodePage == 1200) return "utf-16-le";
        if (enc.CodePage == 1201) return "utf-16-be";
        return enc.WebName.ToLowerInvariant();
    }

    private static Encoding IdToEncoding(string id) => id switch
    {
        "utf-8-bom" => new UTF8Encoding(encoderShouldEmitUTF8Identifier: true),
        "utf-16-le" => new UnicodeEncoding(bigEndian: false, byteOrderMark: true),
        "utf-16-be" => new UnicodeEncoding(bigEndian: true, byteOrderMark: true),
        "latin1" or "iso-8859-1" => Encoding.Latin1,
        _ => new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)
    };

    private static IReadOnlyList<ArcSelectOption<string>> BuildEncodingOptions() =>
    [
        new("utf-8", "UTF-8"),
        new("utf-8-bom", "UTF-8 BOM"),
        new("utf-16-le", "UTF-16 LE"),
        new("utf-16-be", "UTF-16 BE"),
        new("iso-8859-1", "ISO-8859-1"),
    ];

    private static IReadOnlyList<ArcSelectOption<string>> BuildLineEndingOptions() =>
    [
        new("LF", "LF"),
        new("CRLF", "CRLF"),
    ];

    private static string[] SplitNormalizedLines(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return [""];
        }
        return text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
    }

    private static string? FirstLineOf(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }
        int end = text.IndexOfAny(['\r', '\n']);
        return end < 0 ? text : text[..end];
    }

    private void BumpUi() => _uiRevision.Value = _uiRevision.Peek() + 1;

    partial void OnBuilding(ref ComponentMountContext ctx, ref DisposableBag disposables)
    {
        AttachArena(ctx.Arena);
        _text.Attach(ref disposables);
        _statusText.Attach(ref disposables);
        _isReadOnly.Attach(ref disposables);
        _isSaving.Attach(ref disposables);
        _isLoaded.Attach(ref disposables);
        _wordWrap.Attach(ref disposables);
        _showSearch.Attach(ref disposables);
        _showSyntaxPreview.Attach(ref disposables);
        _searchQuery.Attach(ref disposables);
        _activeLine.Attach(ref disposables);
        _activeColumn.Attach(ref disposables);
        _activeMatchIdx.Attach(ref disposables);
        _encodingId.Attach(ref disposables);
        _lineEnding.Attach(ref disposables);
        _uiRevision.Attach(ref disposables);
    }

    partial void OnBuilt(ref ComponentMountContext ctx, NodeId rootNode, ref DisposableBag disposables)
    {
        if (!_encodingSelectHost.IsNone)
        {
            _encodingSelect = new ArcSelect<string>
            {
                Size = ArcControlSize.Small,
                Placeholder = LocalizedStrings.Instance["Status_ChangeEncoding"],
                Options = BuildEncodingOptions(),
                Value = _encodingId.Peek(),
                OnChange = id =>
                {
                    if (string.IsNullOrEmpty(id) || string.Equals(id, _encodingId.Peek(), StringComparison.Ordinal))
                    {
                        return;
                    }
                    _encodingId.Value = id;
                    _encoding = IdToEncoding(id);
                    if (_isLoaded.Peek())
                    {
                        _revision++;
                        _statusText.Value = Strings.Get("Editor_Unsaved");
                        BumpUi();
                    }
                }
            };
            MountChild(_encodingSelect, ctx.Arena, _encodingSelectHost);
        }

        if (!_eolSelectHost.IsNone)
        {
            _eolSelect = new ArcSelect<string>
            {
                Size = ArcControlSize.Small,
                Options = BuildLineEndingOptions(),
                Value = _lineEnding.Peek(),
                OnChange = eol =>
                {
                    if (string.IsNullOrEmpty(eol) || string.Equals(eol, _lineEnding.Peek(), StringComparison.Ordinal))
                    {
                        return;
                    }
                    _lineEnding.Value = eol;
                    if (_isLoaded.Peek())
                    {
                        _revision++;
                        _statusText.Value = Strings.Get("Editor_Unsaved");
                        BumpUi();
                    }
                }
            };
            MountChild(_eolSelect, ctx.Arena, _eolSelectHost);
        }

        BindConfigThemeIfPresent(ctx.Arena, rootNode, ref disposables);
    }

    /// <inheritdoc />
    protected override void RegisterOwnStyleSheet(
        NodeArena arena,
        in ResolvedTheme theme,
        StyleSheetCache cache,
        ArcConfigProvider? config)
    {
        ArcGlobalToken token = ResolveArcToken(in theme, config, out uint patchHash);
        ActiveStyleSheet = RegisterGeneratedStyleSheet(arena, in theme, in token, cache, patchHash);
    }
}
