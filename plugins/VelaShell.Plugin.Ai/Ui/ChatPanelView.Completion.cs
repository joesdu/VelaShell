using System.Diagnostics.CodeAnalysis;
using System.Text;
using VelaShell.Plugin.Ai.Agent;
using VelaShell.Plugin.Ai.Chat;
using VelaShell.Plugin.Ai.Chat.Extensions;
using VelaShell.Plugin.Ai.Chat.Skills;
using VelaShell.Plugin.Ai.Configuration;
using VelaShell.PluginSdk.RemoteFs;
using WowUI.ArcDesign;
using WowUI.Controls;
using WowUI.Core;
using WowUI.Reactive;

namespace VelaShell.Plugin.Ai.Ui;

public partial class ChatPanelView
{
    private const int MaxPickerCandidates = 50;
    private const int PickerDebounceMs = 180;
    private const long DirectoryCacheTtlMs = 5000;
    private const int MaxCachedDirectories = 32;
    private const string GenerateImageMention = "@imagegen";
    private const string EditImageMention = "@imageedit";
    private static readonly string[] LocalCommands = ["/clear", "/resume", "/help"];

    internal sealed record PickerRowItem(
        string Key,
        int Index,
        ArcIconName Icon,
        bool AccentIcon,
        string Label,
        string Detail,
        string Meta);

    private readonly ArcScopedState<bool> _pickerOpen = new(false);
    private readonly ArcScopedState<int> _pickerSelectedIndex = new(0);
    private readonly ArcScopedState<int> _pickerRevision = new(0);
    private readonly List<string> _commandCandidates = [];
    private readonly Dictionary<string, string> _skillCommandDescriptions = [with(StringComparer.OrdinalIgnoreCase)];
    private readonly List<string> _imageMentionCandidates = [];
    private readonly List<RemoteFileEntry> _fileCandidates = [];
    private readonly Dictionary<(string Session, string Directory), (IReadOnlyList<RemoteFileEntry> Entries, long At)> _directoryCache = [];
    private readonly List<PickerRowItem> _pickerRows = [];

    private NodeId _pickerNode = NodeId.None;
    private NodeId _inputWrapNode = NodeId.None;
    private string _pickerHeader = "";
    private int _pickerTokenStart = -1;
    private bool _pickerSuspended;
    private int _pickerGeneration;
    private CancellationTokenSource? _filePickerCts;
    private string? _cwdSessionId;
    private string _cwd = "";
    private ExtensionPackStore? _extensionStore;

    internal ExtensionPackStore Extensions => _extensionStore ??= new ExtensionPackStore(_context.DataDirectory);
    internal IReadOnlyList<ActivePack> ActivePacks() => ExtensionRuntime.Active(_settings, Extensions);

    internal bool IsCompletionPickerOpen => _pickerOpen.Value;
    internal int CompletionSelectedIndex => _pickerSelectedIndex.Value;
    internal string CompletionHeader
    {
        get
        {
            _ = _pickerRevision.Value;
            return _pickerHeader;
        }
    }

    internal IReadOnlyList<PickerRowItem> CompletionRows
    {
        get
        {
            _ = _pickerRevision.Value;
            return _pickerRows;
        }
    }

    private int PickerCandidateCount => _commandCandidates.Count + _imageMentionCandidates.Count + _fileCandidates.Count;

    private IReadOnlyList<LocalWorkspace> GetActiveLocalWorkspaces()
        => LocalPathScope.ActiveWorkspaces(_settings.LocalWorkspaces, _settings.LocalDefaultWorkspaceId);

    private IReadOnlyList<SkillInfo> InvocableSkills()
        => (SplitLines(_settings.DisabledBuiltinTools) ?? []).Contains(SkillToolSource.LoadToolName, StringComparer.OrdinalIgnoreCase)
            ? []
            : SkillCatalog.Enabled(_settings.DisabledSkills, GetActiveLocalWorkspaces(), ExtensionRuntime.SkillDirectories(ActivePacks()));

    private bool CanMentionImages => _settings.Mode != ChatMode.Plan
        && _settings.ImageToolsEnabled
        && ActiveProviderForRequest is { } chat && !AiSettingsStore.IsImageModel(chat)
        && ((_settings.FindModel(_settings.ImageModelId) is { } image && AiSettingsStore.IsImageModel(image))
            || _settings.ResolveModels().Any(model => model.Provider.Id == chat.Provider.Id && AiSettingsStore.IsImageModel(model)));

    private int ResolveComposerCaret(string text)
    {
        if (_composer is { } editor && string.Equals(editor.EditModel.Text, text, StringComparison.Ordinal))
        {
            return Math.Clamp(editor.EditModel.CaretIndex, 0, text.Length);
        }
        return text.Length;
    }

    private void TriggerCompletionRefresh(bool immediate = false)
    {
        if (_pickerSuspended || _detached) return;
        _ = UpdateCompletionPickerAsync(immediate);
    }

    internal async Task UpdateCompletionPickerAsync(bool immediate = false)
    {
        if (_detached || _pickerSuspended) return;

        string text = _inputText.Peek();
        int caret = ResolveComposerCaret(text);

        if (TryShowCommandPicker(text, caret)) return;

        bool toolToken = TryFindToolToken(text, caret, out int toolStart, out string toolQuery);
        int start;
        string reference;
        if (toolToken)
        {
            start = toolStart;
            reference = toolQuery;
        }
        else if (!FileReference.TryFindToken(text, caret, out start, out _, out reference))
        {
            CloseCompletionPicker();
            return;
        }

        _pickerTokenStart = start;
        int generation = ++_pickerGeneration;
        _commandCandidates.Clear();
        UpdateImageMentionCandidates(toolToken ? reference : "/");

        if (toolToken)
        {
            _fileCandidates.Clear();
            if (_imageMentionCandidates.Count > 0)
            {
                PublishPickerState(_loc["ImageMentionHeader"]);
            }
            else
            {
                CloseCompletionPicker();
            }
            return;
        }

        string sessionKey = ActiveConversation.SessionKey;
        bool localReference = FileReference.IsLocal(reference);
        if (localReference || string.IsNullOrEmpty(sessionKey))
        {
            if (new LocalPathScope(GetActiveLocalWorkspaces()).HasUsableWorkspace)
            {
                try
                {
                    IReadOnlyList<RemoteFileEntry> entries = await ListLocalEntriesAsync(reference, CancellationToken.None);
                    UiThreadDispatcher.RunOnUi(() =>
                    {
                        if (_detached || generation != _pickerGeneration) return;
                        ShowFileCandidates(entries, GetLocalFilter(reference), localReference ? reference : "local");
                    });
                }
                catch (Exception ex)
                {
                    UiThreadDispatcher.RunOnUi(() =>
                    {
                        if (_detached || generation != _pickerGeneration) return;
                        _fileCandidates.Clear();
                        _imageMentionCandidates.Clear();
                        PublishPickerState($"{_loc["Error"]}: {ex.Message}", forceOpen: true);
                    });
                }
            }
            else
            {
                CloseCompletionPicker();
            }
            return;
        }

        _filePickerCts ??= new CancellationTokenSource();
        CancellationToken ct = _filePickerCts.Token;
        try
        {
            string cwd = await ResolveWorkingDirectoryAsync(sessionKey, ct);
            if (_detached || generation != _pickerGeneration) return;
            (string directory, string filter) = FileReference.Split(reference, cwd);

            if (TryGetCachedEntries(sessionKey, directory, out IReadOnlyList<RemoteFileEntry>? cached))
            {
                UiThreadDispatcher.RunOnUi(() =>
                {
                    if (_detached || generation != _pickerGeneration) return;
                    ShowFileCandidates(cached, filter, directory);
                });
                return;
            }

            if (!immediate)
            {
                await Task.Delay(PickerDebounceMs, ct);
                if (_detached || generation != _pickerGeneration) return;
            }

            IReadOnlyList<RemoteFileEntry> entries = await _context.RemoteFs.ListDirectoryAsync(sessionKey, directory, ct);
            if (new LocalPathScope(GetActiveLocalWorkspaces()).HasUsableWorkspace)
            {
                IReadOnlyList<RemoteFileEntry> localRoots = await ListLocalEntriesAsync(reference, ct);
                entries = [.. entries, .. localRoots];
            }
            CacheEntries(sessionKey, directory, entries);
            UiThreadDispatcher.RunOnUi(() =>
            {
                if (_detached || generation != _pickerGeneration) return;
                ShowFileCandidates(entries, filter, directory);
            });
        }
        catch (OperationCanceledException)
        {
            // Panel closed via Detach.
        }
        catch (Exception ex)
        {
            UiThreadDispatcher.RunOnUi(() =>
            {
                if (_detached || generation != _pickerGeneration) return;
                _fileCandidates.Clear();
                _imageMentionCandidates.Clear();
                PublishPickerState($"{_loc["Error"]}: {ex.Message}", forceOpen: true);
            });
        }
    }

    private bool TryShowCommandPicker(string text, int caret)
    {
        if (!text.StartsWith('/') || caret < 1 || text[..caret].Any(char.IsWhiteSpace))
        {
            return false;
        }

        string prefix = text[..caret];
        _commandCandidates.Clear();
        _skillCommandDescriptions.Clear();
        _commandCandidates.AddRange(LocalCommands.Where(cmd => cmd.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)));

        foreach (SkillInfo skill in InvocableSkills())
        {
            string command = "/" + skill.Name;
            if (LocalCommands.Contains(command, StringComparer.OrdinalIgnoreCase)
                || !command.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            _commandCandidates.Add(command);
            _skillCommandDescriptions[command] = skill.Description;
        }

        foreach ((string name, string description, string pack) in ExtensionRuntime.Commands(ActivePacks()))
        {
            string command = "/" + name;
            if (_commandCandidates.Contains(command, StringComparer.OrdinalIgnoreCase)
                || LocalCommands.Contains(command, StringComparer.OrdinalIgnoreCase)
                || !command.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            _commandCandidates.Add(command);
            _skillCommandDescriptions[command] = _loc.F("CommandFromPack", description.Length > 0 ? description : name, pack);
        }

        _imageMentionCandidates.Clear();
        _fileCandidates.Clear();
        _pickerGeneration++;
        _pickerTokenStart = 0;

        if (_commandCandidates.Count == 0)
        {
            CloseCompletionPicker();
            return true;
        }

        PublishPickerState(_loc["CommandPickerHeader"]);
        return true;
    }

    private static bool TryFindToolToken(string text, int caret, out int start, out string query)
    {
        start = -1;
        query = "";
        caret = Math.Clamp(caret, 0, text.Length);
        for (int i = caret - 1; i >= 0; i--)
        {
            if (char.IsWhiteSpace(text[i])) return false;
            if (text[i] != '@') continue;
            if (i > 0 && !char.IsWhiteSpace(text[i - 1])) return false;
            start = i;
            query = text[(i + 1)..caret];
            return true;
        }
        return false;
    }

    private void UpdateImageMentionCandidates(string query)
    {
        _imageMentionCandidates.Clear();
        if (_settings.Mode == ChatMode.Plan
            || (ActiveProviderForRequest is { } chat && AiSettingsStore.IsImageModel(chat))
            || query.Contains('/') || query.Contains('~'))
        {
            return;
        }

        foreach (string name in new[] { GenerateImageMention, EditImageMention })
        {
            string label = _loc[name == GenerateImageMention ? "ImageMentionGenerate" : "ImageMentionEdit"];
            if (query.Length == 0
                || name[1..].Contains(query, StringComparison.OrdinalIgnoreCase)
                || label.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                _imageMentionCandidates.Add(name);
            }
        }
    }

    private void ShowFileCandidates(IReadOnlyList<RemoteFileEntry> entries, string filter, string directory)
    {
        _fileCandidates.Clear();
        _fileCandidates.AddRange(entries
            .Where(e => filter.Length == 0 || e.Name.Contains(filter, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(e => e.IsDirectory)
            .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .Take(MaxPickerCandidates));

        string header = _imageMentionCandidates.Count > 0
            ? _loc["ImageMentionHeader"]
            : _fileCandidates.Count == 0
                ? _loc.F("FilePickerEmpty", directory)
                : _loc.F("FilePickerHeader", directory);
        PublishPickerState(header, forceOpen: true);
    }

    private void PublishPickerState(string header, bool forceOpen = false)
    {
        _pickerRows.Clear();
        int idx = 0;

        for (int i = 0; i < _commandCandidates.Count; i++)
        {
            string cmd = _commandCandidates[i];
            string desc = _skillCommandDescriptions.TryGetValue(cmd, out string? skillDesc)
                ? _loc.F("CommandSkill", skillDesc)
                : _loc[CommandDescription(cmd)];
            _pickerRows.Add(new PickerRowItem($"cmd:{cmd}", idx++, ArcIconName.Terminal, AccentIcon: true, cmd, desc, ""));
        }

        for (int i = 0; i < _imageMentionCandidates.Count; i++)
        {
            string mention = _imageMentionCandidates[i];
            bool isGen = mention == GenerateImageMention;
            string title = $"{mention} · {_loc[isGen ? "ImageMentionGenerate" : "ImageMentionEdit"]}";
            string hint = _loc[isGen ? "ImageMentionGenerateHint" : "ImageMentionEditHint"];
            _pickerRows.Add(new PickerRowItem($"img:{mention}", idx++, ArcIconName.Image, AccentIcon: true, title, hint, ""));
        }

        for (int i = 0; i < _fileCandidates.Count; i++)
        {
            RemoteFileEntry entry = _fileCandidates[i];
            string label = entry.IsDirectory ? entry.Name + "/" : entry.Name;
            string meta = entry.IsDirectory ? "" : FormatPickerFileSize(entry.Size);
            _pickerRows.Add(new PickerRowItem(
                $"file:{entry.FullPath}",
                idx++,
                entry.IsDirectory ? ArcIconName.Folder : ArcIconName.FileText,
                AccentIcon: entry.IsDirectory,
                label,
                "",
                meta));
        }

        _pickerHeader = header;
        _pickerSelectedIndex.Value = 0;
        _pickerOpen.Value = forceOpen || _pickerRows.Count > 0;
        _pickerRevision.Value = _pickerRevision.Peek() + 1;
    }

    private async Task<string> ResolveWorkingDirectoryAsync(string sessionId, CancellationToken ct)
    {
        if (string.Equals(_cwdSessionId, sessionId, StringComparison.Ordinal) && _cwd.Length > 0)
        {
            return _cwd;
        }
        string cwd = await _context.RemoteFs.GetWorkingDirectoryAsync(sessionId, ct);
        _cwdSessionId = sessionId;
        _cwd = string.IsNullOrWhiteSpace(cwd) ? "/" : cwd;
        return _cwd;
    }

    private bool TryGetCachedEntries(
        string sessionId,
        string directory,
        [NotNullWhen(true)] out IReadOnlyList<RemoteFileEntry>? entries)
    {
        entries = null;
        if (!_directoryCache.TryGetValue((sessionId, directory), out (IReadOnlyList<RemoteFileEntry> Entries, long At) hit))
        {
            return false;
        }
        if (Environment.TickCount64 - hit.At > DirectoryCacheTtlMs)
        {
            _directoryCache.Remove((sessionId, directory));
            return false;
        }
        entries = hit.Entries;
        return true;
    }

    private void CacheEntries(string sessionId, string directory, IReadOnlyList<RemoteFileEntry> entries)
    {
        if (_directoryCache.Count >= MaxCachedDirectories)
        {
            _directoryCache.Clear();
        }
        _directoryCache[(sessionId, directory)] = (entries, Environment.TickCount64);
    }

    private Task<IReadOnlyList<RemoteFileEntry>> ListLocalEntriesAsync(string reference, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        LocalPathScope scope = new(GetActiveLocalWorkspaces());
        if (!FileReference.IsLocal(reference))
        {
            IReadOnlyList<RemoteFileEntry> workspaces = [.. scope.Workspaces
                .Where(LocalPathScope.IsConfigured)
                .Select(workspace => new RemoteFileEntry(
                    string.IsNullOrWhiteSpace(workspace.Name) ? workspace.Id : workspace.Name,
                    $"local://{workspace.Id}/",
                    true, 0, DateTimeOffset.MinValue, "local", "", ""))];
            return Task.FromResult(workspaces);
        }

        string payload = reference["local://".Length..];
        if (payload.Length == 0)
        {
            IReadOnlyList<RemoteFileEntry> roots = [.. scope.Workspaces
                .Where(LocalPathScope.IsConfigured)
                .Select(workspace => new RemoteFileEntry(
                    string.IsNullOrWhiteSpace(workspace.Name) ? workspace.Id : workspace.Name,
                    $"local://{workspace.Id}/",
                    true, 0, DateTimeOffset.MinValue, "local", "", ""))];
            return Task.FromResult(roots);
        }

        int slash = payload.IndexOf('/');
        string workspaceId = slash < 0 ? payload : payload[..slash];
        string relative = slash < 0 ? "" : payload[(slash + 1)..];
        int lastSlash = relative.LastIndexOf('/');
        string directoryRelative = lastSlash < 0 ? "" : relative[..lastSlash];
        if (!scope.TryResolve(workspaceId, directoryRelative, write: false, out LocalPath localPath, out string error))
        {
            throw new InvalidOperationException(error);
        }
        if (!Directory.Exists(localPath.FullPath))
        {
            return Task.FromResult<IReadOnlyList<RemoteFileEntry>>([]);
        }

        IReadOnlyList<RemoteFileEntry> entries = [.. new DirectoryInfo(localPath.FullPath)
            .EnumerateFileSystemInfos()
            .Take(Math.Max(1, _settings.LocalMaxDirectoryEntries))
            .Select(entry =>
            {
                string childRelative = Path.GetRelativePath(localPath.Workspace.RootPath, entry.FullName)
                    .Replace(Path.DirectorySeparatorChar, '/');
                bool directory = entry is DirectoryInfo;
                long size = directory ? 0 : (entry as FileInfo)?.Length ?? 0;
                return new RemoteFileEntry(
                    entry.Name,
                    $"local://{workspaceId}/{childRelative}",
                    directory,
                    size,
                    entry.LastWriteTimeUtc,
                    "local", "", "");
            })];
        return Task.FromResult(entries);
    }

    private static string GetLocalFilter(string reference)
    {
        if (!FileReference.IsLocal(reference)) return reference;
        string payload = reference["local://".Length..];
        int slash = payload.LastIndexOf('/');
        return slash < 0 ? "" : payload[(slash + 1)..];
    }

    private static string FormatPickerFileSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB",
        < 1024 * 1024 * 1024 => $"{bytes / (1024.0 * 1024):0.#} MB",
        _ => $"{bytes / (1024.0 * 1024 * 1024):0.#} GB"
    };

    private static string CommandDescription(string command) => command switch
    {
        "/clear" => "CommandClear",
        "/resume" => "CommandResume",
        _ => "CommandHelp"
    };

    private bool HandleCompletionPickerKey(RoutedEvent evt)
    {
        if (!_pickerOpen.Peek()) return false;
        VirtualKey key = (VirtualKey)evt.KeyCode;
        int count = PickerCandidateCount;
        switch (key)
        {
            case VirtualKey.Down when count > 0:
                _pickerSelectedIndex.Value = (_pickerSelectedIndex.Peek() + 1) % count;
                evt.PreventDefault();
                evt.StopPropagation();
                return true;
            case VirtualKey.Up when count > 0:
                _pickerSelectedIndex.Value = (_pickerSelectedIndex.Peek() - 1 + count) % count;
                evt.PreventDefault();
                evt.StopPropagation();
                return true;
            case VirtualKey.Enter or VirtualKey.Tab when count > 0:
                AcceptPickerCandidate(_pickerSelectedIndex.Peek());
                evt.PreventDefault();
                evt.StopPropagation();
                return true;
            case VirtualKey.Escape:
                CloseCompletionPicker();
                evt.PreventDefault();
                evt.StopPropagation();
                return true;
            default:
                return false;
        }
    }

    internal void AcceptPickerCandidate(int index)
    {
        if (_commandCandidates.Count > 0)
        {
            if (index < 0 || index >= _commandCandidates.Count) return;
            string current = _inputText.Peek();
            int caret = ResolveComposerCaret(current);
            string replacement = _commandCandidates[index] + " ";
            string next = string.Concat(replacement, current.AsSpan(caret));
            ReplaceComposerText(next, replacement.Length);
            CloseCompletionPicker();
            return;
        }

        if (index >= 0 && index < _imageMentionCandidates.Count)
        {
            string current = _inputText.Peek();
            int caret = ResolveComposerCaret(current);
            if (_pickerTokenStart < 0 || _pickerTokenStart >= caret) return;
            string replacement = _imageMentionCandidates[index] + " ";
            string next = string.Concat(current.AsSpan(0, _pickerTokenStart), replacement, current.AsSpan(caret));
            ReplaceComposerText(next, _pickerTokenStart + replacement.Length);
            CloseCompletionPicker();
            if (!CanMentionImages) SetStatusSafe(_loc["ImageMentionUnavailable"]);
            return;
        }

        int fileIdx = index - _imageMentionCandidates.Count;
        if (fileIdx < 0 || fileIdx >= _fileCandidates.Count || _pickerTokenStart < 0) return;

        RemoteFileEntry entry = _fileCandidates[fileIdx];
        string text = _inputText.Peek();
        int curCaret = ResolveComposerCaret(text);
        if (_pickerTokenStart >= curCaret) return;

        string path = entry.IsDirectory ? entry.FullPath.TrimEnd('/') + "/" : entry.FullPath;
        bool quote = FileReference.NeedsQuoting(path);
        string fileReplacement = quote
            ? (entry.IsDirectory ? $"#\"{path}" : $"#\"{path}\" ")
            : (entry.IsDirectory ? $"#{path}" : $"#{path} ");

        string updated = string.Concat(text.AsSpan(0, _pickerTokenStart), fileReplacement, text.AsSpan(curCaret));
        ReplaceComposerText(updated, _pickerTokenStart + fileReplacement.Length);

        if (entry.IsDirectory)
        {
            _ = UpdateCompletionPickerAsync(immediate: true);
        }
        else
        {
            CloseCompletionPicker();
        }
    }

    private void ReplaceComposerText(string nextText, int nextCaret)
    {
        int clampedCaret = Math.Clamp(nextCaret, 0, nextText.Length);
        _pickerSuspended = true;
        try
        {
            if (_composer is { } editor)
            {
                editor.EditModel.SetText(nextText, recordUndo: true);
                editor.EditModel.SetCaret(clampedCaret);
            }
            _inputText.Value = nextText;
            if (_composer is { } ed2)
            {
                ed2.EditModel.SetCaret(clampedCaret);
                if (MountedArena is { } arena && arena.IsAlive(ed2.InputNode))
                {
                    arena.SetText(ed2.InputNode, nextText);
                    arena.MarkDirty(ed2.InputNode, DirtyFlags.Layout | DirtyFlags.Paint);
                    PortalOverlayManager.TryGetForArena(arena)?.FocusManager?.Focus(ed2.InputNode);
                }
            }
        }
        finally
        {
            _pickerSuspended = false;
        }
    }

    internal void CloseCompletionPicker()
    {
        _pickerGeneration++;
        _commandCandidates.Clear();
        _skillCommandDescriptions.Clear();
        _imageMentionCandidates.Clear();
        _fileCandidates.Clear();
        _pickerRows.Clear();
        _pickerTokenStart = -1;
        _pickerHeader = "";
        if (_pickerOpen.Peek())
        {
            _pickerOpen.Value = false;
        }
        _pickerSelectedIndex.Value = 0;
        _pickerRevision.Value = _pickerRevision.Peek() + 1;
    }

    private void DisposeCompletionPicker()
    {
        CloseCompletionPicker();
        _filePickerCts?.Cancel();
        _filePickerCts?.Dispose();
        _filePickerCts = null;
    }

    private bool HandleReferenceBlockDelete(RoutedEvent evt)
    {
        VirtualKey key = (VirtualKey)evt.KeyCode;
        if (key is not (VirtualKey.Backspace or VirtualKey.Delete) || evt.Modifiers != KeyModifiers.None)
        {
            return false;
        }
        if (_composer is not { } editor || editor.EditModel.SelectionLength > 0)
        {
            return false;
        }

        string text = editor.EditModel.Text;
        if (text.Length == 0) return false;
        int caret = Math.Clamp(editor.EditModel.CaretIndex, 0, text.Length);

        int mentionEnd = caret > 0 && text[caret - 1] == ' ' ? caret - 1 : caret;
        int mentionStart = mentionEnd > 0 ? text.LastIndexOf('@', mentionEnd - 1) : -1;
        if (key == VirtualKey.Backspace
            && TryImageMentionAt(text, mentionStart, out int mentionLength, out _)
            && mentionStart + mentionLength == mentionEnd)
        {
            string next = string.Concat(text.AsSpan(0, mentionStart), text.AsSpan(caret));
            ReplaceComposerText(next, mentionStart);
            CloseCompletionPicker();
            evt.PreventDefault();
            evt.StopPropagation();
            return true;
        }
        if (key == VirtualKey.Delete && TryImageMentionAt(text, caret, out int nextLength, out _))
        {
            int count = nextLength + (caret + nextLength < text.Length && text[caret + nextLength] == ' ' ? 1 : 0);
            string next = string.Concat(text.AsSpan(0, caret), text.AsSpan(caret + count));
            ReplaceComposerText(next, caret);
            CloseCompletionPicker();
            evt.PreventDefault();
            evt.StopPropagation();
            return true;
        }

        if (key == VirtualKey.Backspace && FileReference.TryFindCompletedReferenceBefore(text, caret, out int refStart))
        {
            string next = string.Concat(text.AsSpan(0, refStart), text.AsSpan(caret));
            ReplaceComposerText(next, refStart);
            CloseCompletionPicker();
            evt.PreventDefault();
            evt.StopPropagation();
            return true;
        }

        if (key == VirtualKey.Delete && FileReference.TryFindCompletedReferenceAt(text, caret, out int refLen, out _))
        {
            int count = refLen + (caret + refLen < text.Length && text[caret + refLen] == ' ' ? 1 : 0);
            string next = string.Concat(text.AsSpan(0, caret), text.AsSpan(caret + count));
            ReplaceComposerText(next, caret);
            CloseCompletionPicker();
            evt.PreventDefault();
            evt.StopPropagation();
            return true;
        }

        return false;
    }

    private static bool TryImageMentionAt(string text, int index, out int length, out bool edit)
    {
        length = 0;
        edit = false;
        if (index < 0 || index >= text.Length || (index > 0 && !char.IsWhiteSpace(text[index - 1])))
        {
            return false;
        }
        foreach (string mention in new[] { GenerateImageMention, EditImageMention })
        {
            int end = index + mention.Length;
            if (end <= text.Length
                && text.AsSpan(index, mention.Length).Equals(mention, StringComparison.OrdinalIgnoreCase)
                && (end == text.Length || char.IsWhiteSpace(text[end])))
            {
                length = mention.Length;
                edit = mention == EditImageMention;
                return true;
            }
        }
        return false;
    }

    internal static string ExpandImageMentions(string text, out bool mentioned)
    {
        mentioned = false;
        var expanded = new StringBuilder();
        for (int i = 0; i < text.Length;)
        {
            if (TryImageMentionAt(text, i, out int length, out bool edit))
            {
                mentioned = true;
                expanded.Append(edit
                    ? "[Use edit_image for this request with the relevant image IDs from this conversation. Ask for an attached image if no source is available.]"
                    : "[Use generate_image for this request, incorporating the relevant visual requirements from this conversation.]");
                i += length;
            }
            else
            {
                expanded.Append(text[i++]);
            }
        }
        return mentioned ? expanded.ToString() : text;
    }

    private async Task<bool> TryRunLocalCommandAsync(string text)
    {
        if (!text.StartsWith('/')) return false;
        string command = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
        if (!LocalCommands.Contains(command, StringComparer.OrdinalIgnoreCase))
        {
            if (SkillInvocation.Match(text, InvocableSkills()) is not null
                || ExtensionRuntime.TryExpandCommand(text, ActivePacks()) is not null)
            {
                return false;
            }
            SetStatusSafe(_loc["CommandUnknown"]);
            return true;
        }
        if (IsBusy)
        {
            SetStatusSafe(_loc["CommandBusy"]);
            return true;
        }
        if (command.Equals("/clear", StringComparison.OrdinalIgnoreCase))
        {
            if (!text.Equals(command, StringComparison.OrdinalIgnoreCase))
            {
                SetStatusSafe(_loc["CommandClear"]);
                return true;
            }
            ActiveConversation.Attachments.Clear();
            CloseCompletionPicker();
            StartNewChat();
            return true;
        }
        if (command.Equals("/resume", StringComparison.OrdinalIgnoreCase))
        {
            string query = text[command.Length..].Trim();
            _inputText.Value = "";
            CloseCompletionPicker();
            if (query.Length > 0)
            {
                IReadOnlyList<ChatSessionSummary> sessions = await _historyStore.ListSessionsAsync();
                ChatSessionSummary? selected = sessions.FirstOrDefault(s => s.Id.Equals(query, StringComparison.Ordinal));
                if (selected is not null)
                {
                    ActiveConversation.Attachments.Clear();
                    await LoadHistoryAsync(selected.Id);
                    return true;
                }
            }
            ActiveConversation.Attachments.Clear();
            _historySearch.Value = query;
            _historyOpen.Value = true;
            await RefreshHistoryListAsync();
            return true;
        }

        _inputText.Value = "";
        CloseCompletionPicker();
        string help = string.Join(" · ", LocalCommands.Select(item => item + ": " + _loc[CommandDescription(item)]));
        List<string> skillCommands = [.. InvocableSkills().Select(s => "/" + s.Name)
            .Where(c => !LocalCommands.Contains(c, StringComparer.OrdinalIgnoreCase))];
        if (skillCommands.Count > 0) help += " · " + _loc.F("CommandSkillsHelp", string.Join(" ", skillCommands));
        List<string> packCommands = [.. ExtensionRuntime.Commands(ActivePacks()).Select(c => "/" + c.Name)
            .Where(c => !LocalCommands.Contains(c, StringComparer.OrdinalIgnoreCase)
                && !skillCommands.Contains(c, StringComparer.OrdinalIgnoreCase))];
        if (packCommands.Count > 0) help += " · " + _loc.F("CommandPacksHelp", string.Join(" ", packCommands));
        SetStatusSafe(help);
        return true;
    }

    private string ExpandPromptDirectives(string text)
    {
        if (SkillInvocation.TryExpand(text, InvocableSkills()) is { } skillExpanded)
        {
            text = skillExpanded;
        }
        else if (ExtensionRuntime.TryExpandCommand(text, ActivePacks()) is { } packExpanded)
        {
            text = packExpanded;
        }
        return ExpandImageMentions(text, out _);
    }

    private static bool IsDescendantOf(NodeArena arena, NodeId target, NodeId ancestor)
    {
        if (ancestor.IsNone || !arena.IsAlive(ancestor)) return false;
        for (NodeId cur = target; !cur.IsNone && arena.IsAlive(cur); cur = arena.GetTopology(cur).Parent)
        {
            if (cur == ancestor) return true;
        }
        return false;
    }

    internal static IReadOnlyList<ArcTextHighlightSpan>? DecorateComposerReferences(string text, in ArcGlobalToken token)
    {
        if (string.IsNullOrEmpty(text)) return null;
        List<ArcTextHighlightSpan>? spans = null;
        for (int i = 0; i < text.Length;)
        {
            if (text[i] == '#' && FileReference.TryFindCompletedReferenceAt(text, i, out int fileLen, out _))
            {
                spans ??= [];
                spans.Add(new ArcTextHighlightSpan(i, fileLen, token.Accent, token.AccentSubtle, FontWeight: 600));
                i += fileLen;
                continue;
            }
            if (text[i] == '@' && TryImageMentionAt(text, i, out int mentionLen, out _))
            {
                spans ??= [];
                spans.Add(new ArcTextHighlightSpan(i, mentionLen, token.Accent, token.AccentSubtle, FontWeight: 600));
                i += mentionLen;
                continue;
            }
            i++;
        }
        return spans;
    }
}
