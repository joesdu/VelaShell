using System.Globalization;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using VelaShell.Plugin.Ai.Configuration;
using VelaShell.PluginSdk;

namespace VelaShell.Plugin.Ai.Ui;

/// <summary>配置自定义 API 端点与密钥；模型由设置页的模型清单管理。</summary>
public sealed partial class ProviderSetupView : UserControl
{
    private readonly IPluginContext _context;
    private readonly AiSettingsStore _store;
    private readonly AiSettings _settings;
    private readonly Loc _loc;
    internal event Action? BackRequested;
    internal event Action? Created;

    private readonly List<Row> _cards = [];
    private sealed record Row(ProviderCatalogEntry Entry, Border Card, Grid Header, Ellipse Dot, TextBlock Pill);
    private string? _openId;
    // 展开后绑定实际显示的实例;设置页可指定旧账号,目录初次展开默认最近一份。
    private string? _focusedProviderId;
    private bool _creatingProvider;
    // 窗口从「新增供应商」入口打开:落库只让当前那一行转入编辑,换行或收起重开仍是新建。
    private bool _newProviderEntry;

    private bool _addingAnother;
    private bool _addingKey;
    private string? _addingKeyProviderId;
    private CancellationTokenSource? _keyDraftCancellation;

    /// <summary>供应商增删改完了(参数是它的 id);设置页据此重建左栏并选中。</summary>
    public event Action<string>? ProviderChanged;

    /// <param name="context">插件上下文(日志 + 剪贴板)。</param>
    /// <param name="store">设置存储(建客户端、存机密都靠它)。</param>
    /// <param name="settings">面板共享的设置实例;直接改它。</param>
    /// <param name="loc">多语言文案。</param>
    /// <param name="focusCatalogId">打开时直接展开的目录条目。</param>
    /// <param name="focusProviderId">从设置页跳转时指定的实例 id;null 选最近一份。</param>
    public ProviderSetupView(IPluginContext context, AiSettingsStore store, AiSettings settings, Loc loc,
        string? focusCatalogId = null, string? focusProviderId = null)
    {
        _context = context;
        _store = store;
        _settings = settings;
        _loc = loc;
        _newProviderEntry = _creatingProvider = true;
        DetachedFromVisualTree += (_, _) => CancelPendingLogin();

        InitializeComponent();
        SetupLayers.Children.Add(_confirm);
        SetupBreadcrumb.Text = $"AI · {_loc["Settings"]}  ›";
        SetupBack.Content = _loc["ModelSettings"];
        ToolTip.SetTip(SetupBack, _loc["SetupBackSettings"]);
        SetupBreadcrumbLeaf.Text = $"›  {_loc["SecProvider"]}";
        SetupType.Text = _loc["SecProvider"];
        SetupSection.Text = _loc["WorkspaceConnection"];
        SetupBack.Click += (_, _) => _ = BackAsync();
        EndpointsTitle.Text = _loc["SetupEndpoints"];
        EndpointCount.Text = ProviderCatalog.All.Count.ToString("00", CultureInfo.InvariantCulture);
        foreach (ProviderCatalogEntry entry in ProviderCatalog.All)
            EndpointRows.Children.Add(BuildCard(entry));
        SizeChanged += (_, e) => SetCompactLayout(e.NewSize.Width < 620);
        _ = InitialiseAsync(focusCatalogId, focusProviderId);
    }

    private async Task InitialiseAsync(string? focusCatalogId, string? focusProviderId)
    {
        await RefreshStatusAsync().ConfigureAwait(true);
        if (_openId is not null) return; // A caller may have navigated during secure-store I/O.
        FocusEntry(focusCatalogId, focusProviderId);
        if (_openId is null) ResetToNewProvider();
    }

    /// <summary>关闭表单时取消尚未提交的密钥草稿。</summary>
    public void CancelPendingLogin()
    {
        _keyDraftCancellation?.Cancel();
        _keyDraftCancellation?.Dispose();
        _keyDraftCancellation = null;
    }

    /// <summary>复用目录窗口时回到新建入口,不继续编辑上一次选中的实例。</summary>
    public void StartNewProvider()
    {
        if (_addingAnother || _addingKey || _newProviderDraft is not null)
        {
            _newProviderEntry = true;
            return;
        }
        ResetToNewProvider();
    }

    private void ResetToNewProvider()
    {
        _focusedProviderId = null;
        _newProviderEntry = _creatingProvider = true;
        Expand(_cards[0], startAnother: true);
    }

    /// <summary>
    /// 展开目录里的某一条并滚到眼前;传 null / 认不出的 id 就什么都不做。
    /// </summary>
    /// <param name="catalogId">目录 id。</param>
    /// <param name="providerId">要操作的那份实例;null 取最近一份。</param>
    public void FocusEntry(string? catalogId, string? providerId = null)
    {
        if (catalogId is null)
        {
            return;
        }
        foreach (Row row in _cards)
        {
            if (row.Entry.Id != catalogId)
            {
                continue;
            }
            string? focused = _settings.Providers.Any(p => p.Id == providerId && p.Auth == AuthMethod.ApiKey && p.CatalogId == catalogId)
                ? providerId : null;
            if (providerId is not null && focused is null) return;
            if (_addingKey || ((_addingAnother || _newProviderDraft is not null) && HasUnsavedInput()))
            {
                _newProviderEntry = false;
                return;
            }
            // 要管的这一份已经摆着:不重建,改到一半的字段留着
            if (_newProviderDraft is null && _openId == catalogId && focused is not null && focused == _focusedProviderId)
            {
                row.Card.BringIntoView();
                return;
            }
            _newProviderEntry = _creatingProvider = false;
            _focusedProviderId = focused;
            Expand(row);
            row.Card.BringIntoView();
            return;
        }
    }

    // ---- 行 ----

    private void SetCompactLayout(bool compact)
    {
        if (WorkspacePresets.IsVisible || (EndpointRows.Columns != 1) == compact) return;
        EndpointRows.Columns = compact ? _cards.Count : 1;
        SetupLayout.ColumnDefinitions[0].Width = compact ? GridLength.Star : new GridLength(218);
        SetupLayout.ColumnDefinitions[1].Width = compact ? new GridLength(0) : GridLength.Star;
        SetupLayout.RowDefinitions[0].Height = compact ? GridLength.Auto : GridLength.Star;
        SetupLayout.RowDefinitions[1].Height = compact ? GridLength.Star : GridLength.Auto;
        Grid.SetColumn(EditorPane, compact ? 0 : 1);
        Grid.SetRow(EditorPane, compact ? 1 : 0);
        EndpointSidebar.Padding = compact ? new Thickness(10, 6) : new Thickness(12, 16);
        EndpointSidebar.BorderThickness = compact ? new Thickness(0, 0, 0, 1) : new Thickness(0, 0, 1, 0);
    }

    // When the settings workspace supplies its own supplier rail, keep the actual preset controls
    // (including their keyboard and unsaved-draft handling) in the scrollable editor instead.
    internal void UseWorkspaceLayout()
    {
        if (WorkspacePresets.IsVisible) return;
        SetupLayout.Children.Remove(EndpointSidebar);
        WorkspacePresets.Content = EndpointSidebar;
        Avalonia.Automation.AutomationProperties.SetName(WorkspacePresets, _loc["SetupEndpoints"]);
        WorkspacePresets.IsVisible = true;
        EndpointSidebar.Padding = new Thickness(4);
        EndpointSidebar.BorderThickness = new Thickness(0);
        PresetHeader.IsVisible = false;
        EndpointRows.Columns = _cards.Count;
        SetupLayout.ColumnDefinitions = [with("*")];
        SetupLayout.RowDefinitions = [with("*")];
        Grid.SetColumn(EditorPane, 0);
        Grid.SetRow(EditorPane, 0);
    }

    internal void FocusNavigation()
    {
        if (WorkspacePresets.IsVisible) SetupBack.Focus();
        else (_cards.Find(r => r.Entry.Id == _openId) ?? _cards[0]).Header.Focus();
    }
    /// <inheritdoc />
    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (!e.Handled && e.Key == Key.Escape && !_confirm.IsOpen)
        {
            e.Handled = true;
            _ = BackAsync();
            return;
        }
        base.OnKeyDown(e);
    }

    private bool HasUnsavedInput() => _addingKey ? !string.IsNullOrEmpty(_keyBox.Text)
        : _keyEdited || CaptureFormInputs() != _formInputBaseline;

    internal async Task<bool> CanLeaveAsync()
    {
        if (_confirm.IsOpen) return false;
        if (_openId is null) return true;
        if (!_primary.IsEnabled && !_addingKey) return false;
        return !HasUnsavedInput() || await _confirm.AskAsync(_loc["SetupLeaveTitle"], _loc["SetupLeaveBody"],
            _loc["SetupLeaveAction"], _loc["Cancel"]);
    }

    private async Task BackAsync()
    {
        if (!await CanLeaveAsync()) return;
        CancelPendingLogin();
        if (BackRequested is not null) BackRequested.Invoke();
        else ResetToNewProvider();
    }

    private string EndpointName(ProviderCatalogEntry entry) => entry.Id switch
    {
        "custom-openai" => _loc["SetupOpenAiCompatible"],
        "custom-anthropic" => _loc["SetupAnthropicCompatible"],
        _ => entry.Name
    };
    private Border BuildCard(ProviderCatalogEntry entry)
    {
        var monogram = new Border
        {
            Width = 30,
            Height = 30,
            CornerRadius = new CornerRadius(6),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = entry.Monogram,
                FontWeight = FontWeight.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        monogram[!BackgroundProperty] = new DynamicResourceExtension("VelaBgActive");
        ((TextBlock)monogram.Child)[!ForegroundProperty] = new DynamicResourceExtension("VelaTextSecondary");
        ((TextBlock)monogram.Child)[!TextBlock.FontSizeProperty] = new DynamicResourceExtension("VelaFontSize11");

        var name = new TextBlock { Classes = { "endpoint-name", "sectionLabel" }, Text = EndpointName(entry), TextTrimming = TextTrimming.CharacterEllipsis };
        var dot = new Ellipse { Name = $"SetupDot.{entry.Id}", Width = 6, Height = 6, VerticalAlignment = VerticalAlignment.Center };
        var pillText = new TextBlock { Name = $"SetupPill.{entry.Id}", Classes = { "dim" }, Text = _loc["StatusNotAdded"] };
        var state = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, Children = { dot, pillText } };
        var titles = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center, Children = { name, state } };
        var header = new Grid { ColumnDefinitions = [with("Auto,8,*")], Background = Brushes.Transparent, Cursor = new Cursor(StandardCursorType.Hand) };
        Grid.SetColumn(titles, 2);
        header.Children.Add(monogram);
        header.Children.Add(titles);
        var card = new Border
        {
            Name = $"SetupRow.{entry.Id}",
            Classes = { "endpoint" },
            Margin = new Thickness(1, 2),
            Child = header
        };
        var row = new Row(entry, card, header, dot, pillText);
        header.Focusable = true;
        Avalonia.Automation.AutomationProperties.SetName(header, name.Text);
        header.PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(header).Properties.IsLeftButtonPressed) _ = ActivateAsync(row);
        };
        header.KeyDown += (_, e) =>
        {
            if (e.Key is not (Key.Enter or Key.Space)) return;
            e.Handled = true;
            _ = ActivateAsync(row);
        };
        _cards.Add(row);
        return card;
    }

    private async Task ActivateAsync(Row row)
    {
        if (_openId == row.Entry.Id || !await CanLeaveAsync()) return;
        _focusedProviderId = null;
        // 落库只把那一行转入编辑;换到别的行(或收起重开)按窗口入口重新决定是否新建
        _creatingProvider = _newProviderEntry;
        Expand(row, startAnother: _creatingProvider);
    }

    /// <summary>已配好 Key 的供应商 id。</summary>
    private readonly HashSet<string> _keyed = [with(StringComparer.Ordinal)];

    private void Collapse()
    {
        CancelPendingLogin();
        _addingAnother = false;
        _addingKey = false;
        _addingKeyProviderId = null;
        _newProviderDraft = null;
        EditorBody.Content = EditorActions.Content = null;
        _openId = null;
    }

    private void ShowEditor(Row row)
    {
        foreach (Row item in _cards) item.Card.Classes.Set("active", item == row);
        EditorScroll.ScrollToHome();
        EditorBody.Content = BuildDetail(row);
        RefreshEditorHeading(row.Entry);
    }
    private void Expand(Row row, bool startAnother = false)
    {
        // Collapse 先跑:收旧的行,顺带把上一次的起草态清干净 —— 所以这一轮要不要起草,
        // 由调用方在这之后重新定,别在 Collapse 之前设(设了也会被它擦掉)
        Collapse();
        // 只有真有实例可克隆才算「另一个」;该类型的第一份按首次添加走,不套克隆的签发地址核对
        _addingAnother = startAnother && Existing(row.Entry) is not null;
        _openId = row.Entry.Id;
        ShowEditor(row);
    }

    // ---- 展开区(每次展开重建,控件引用放在视图字段上)----

    private TextBox _nameBox = new();
    private TextBox _baseUrlBox = new();
    private TextBox _keyBox = new();
    private bool _keyEdited;
    private bool _keyPrefilling;
    private string? _providerFormBaseline;
    // 原始输入与序列化的存储基线分开，保留保存期间的后续编辑。
    private FormInputs? _formInputBaseline;
    private sealed record FormInputs(string? Name, string? BaseUrl, int Protocol);
    private AiProvider? _newProviderDraft;
    private string? _primaryKeyId;
    private Task<string?> _primaryKeyBaseline = Task.FromResult<string?>(null);

    /// <summary>换源清 Key 的确认框;换了表单就按取消收起(<see cref="BuildDetail" />)。</summary>
    private readonly ConfirmOverlay _confirm = new() { Name = "SetupConfirm", ScrimCornerRadius = new CornerRadius(0, 0, 7, 7) };
    private ComboBox _protocolCombo = new();
    private TextBlock _progress = new();
    private TextBlock _conflictValues = new();
    private Button _primary = new();
    private Button? _removingPrimary;
    private Button _another = new();
    private Button _secondary = new();

    /// <summary>协议下拉的标签,顺序 = <see cref="ChatProtocol" /> 枚举。</summary>
    private static readonly string[] ProtocolLabels =
        ["OpenAI Chat Completions", "OpenAI Responses", "Anthropic Messages", "OpenAI Images"];

    private StackPanel BuildDetail(Row row)
    {
        ProviderCatalogEntry entry = row.Entry;
        AiProvider? existing = Existing(entry);
        // 目录初次展开选最新一份,之后所有动作只认实际显示的实例,不随共享设置漂移。
        if (existing is not null) _focusedProviderId = existing.Id;
        if (_addingKey && existing is not null)
        {
            _keyBox = Mono(new TextBox { Name = "SetupKeyBox", PasswordChar = '●' });
            var keyPanel = new StackPanel();
            keyPanel.Children.Add(Label(_loc["ApiKey"]));
            keyPanel.Children.Add(KeyRow(_keyBox));
            EditorActions.Content = BuildActions(row, existing, adding: true);
            return keyPanel;
        }
        bool adding = existing is not null && _addingAnother;
        AiProvider draft = existing is not null && adding
            ? CloneForAnother(existing)
            : existing ?? entry.CreateProvider();
        // Catalogue templates are shared with other clients. This form creates only a connection.
        if (existing is null) draft.Models.Clear();
        _providerFormBaseline = JsonSerializer.Serialize(draft);
        _newProviderDraft = existing is null || adding ? draft : null;
        _primaryKeyId = existing is not null && !adding ? existing.Id : null;
        _primaryKeyBaseline = Task.FromResult<string?>(null);
        _confirm.Dismiss();
        var panel = new StackPanel { Spacing = 14 };
        _nameBox = new TextBox { Name = "SetupNameBox", Text = draft.Name };
        _baseUrlBox = Mono(new TextBox { Name = "SetupBaseUrlBox", Text = Placeholder(draft.BaseUrl) });
        _keyBox = Mono(new TextBox { Name = "SetupKeyBox", PasswordChar = '●' });
        _keyEdited = false;
        TextBox keyInput = _keyBox;
        keyInput.PropertyChanged += (_, change) =>
        {
            if (change.Property == TextBox.TextProperty && ReferenceEquals(keyInput, _keyBox)
                && !_keyPrefilling)
            {
                _keyEdited = true;
            }
        };
        _protocolCombo = new ComboBox
        {
            Name = "SetupProtocolCombo",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = ProtocolLabels,
            SelectedIndex = (int)draft.DefaultProtocol
        };
        _formInputBaseline = CaptureFormInputs();
        _baseUrlBox.PlaceholderText = entry.Id == "custom-anthropic" ? "https://api.example.com" : "https://api.example.com/v1";
        Border endpoint = FormCard("SetupEndpointCard", "AiIcon.link", _loc["SetupConnection"], "ENDPOINT",
            Label(_loc["Name"]), _nameBox, Label(_loc["BaseUrl"]), _baseUrlBox, Label(_loc["DefaultProtocol"]), _protocolCombo);
        Border credentials = FormCard("SetupCredentialsCard", "AiIcon.lock", _loc["ProviderCredentialsTitle"], "API KEY",
            Label(_loc.F("SetupApiKeyOrdinal", "01")), KeyRow(_keyBox), Hint(_loc["ApiKeyHint"]),
            new Border { Classes = { "sep" }, Margin = new Thickness(0, 12, 0, 4) }, Hint(_loc["ProviderCredentialInheritance"]));
        panel.Children.Add(ArrangeCards(endpoint, credentials));
        panel.Children.Add(BuildRequestPreview());
        EditorActions.Content = BuildActions(row, existing, adding);
        if (existing is not null && !adding)
        {
            _primaryKeyBaseline = LoadKeyAsync(existing, _keyBox);
        }
        return panel;
    }

    private StackPanel BuildActions(Row row, AiProvider? existing, bool adding)
    {
        _progress = new TextBlock
        {
            Name = "SetupProgressText",
            Classes = { "dim" },
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 12, 0)
        };
        _primary = new Button { Name = "SetupPrimaryButton", Height = 26, Padding = new Thickness(14, 0) };
        _primary[!ThemeProperty] = new DynamicResourceExtension("VelaAccentPillButtonTheme");
        _primary.Content = PrimaryLabel(existing, adding);
        _primary.Click += (_, _) => _ = PrimaryAsync(row);

        _another = new Button { Name = "SetupAddAnotherButton", Height = 26, Padding = new Thickness(12, 0) };
        _another[!ThemeProperty] = new DynamicResourceExtension("VelaOutlineButtonTheme");
        _another.Content = _loc["SetupAddApiKey"];
        _another.IsVisible = existing is not null && !adding;
        _another.Click += (_, _) => StartAnother(row);

        _secondary = new Button { Name = "SetupSecondaryButton", Height = 26, Padding = new Thickness(12, 0) };
        _secondary[!ThemeProperty] = new DynamicResourceExtension("VelaOutlineButtonTheme");
        _secondary.Content = _loc[adding || existing is null ? "Cancel" : "SetupRemove"];
        _secondary.IsVisible = existing is not null || _newProviderDraft is not null;
        _secondary.Click += (_, _) => _ = SecondaryAsync(row);

        var buttons = new WrapPanel
        {
            ItemSpacing = 6,
            LineSpacing = 4,
            HorizontalAlignment = HorizontalAlignment.Right,
            Children = { _secondary, _another, _primary }
        };
        Grid line = BuildFooterLine(row.Entry, buttons);
        _conflictValues = Hint("");
        _conflictValues.Name = "SetupConflictValues";
        _conflictValues.IsVisible = false;
        return new StackPanel { Children = { _conflictValues, line } };
    }

    private string PrimaryLabel(AiProvider? existing, bool adding)
        => _loc[adding || existing is null ? "SetupAdd" : "Save"];

    /// <summary>地址还是空的、或者还带着 <c>&lt;resource&gt;</c> 这种占位符。</summary>
    private static bool IsPlaceholder(string? url)
        => string.IsNullOrWhiteSpace(url) || url.Contains('<', StringComparison.Ordinal);

    /// <summary>占位符不该出现在输入框里当默认值 —— 用户十有八九会直接把它连尖括号一起提交。</summary>
    private static string Placeholder(string url) => url.Contains('<', StringComparison.Ordinal) ? "" : url;

    // ---- 动作 ----

    private async Task PrimaryAsync(Row row)
    {
        Button primary = _primary;
        TextBlock progress = _progress;
        if (!primary.IsEnabled || ReferenceEquals(primary, _removingPrimary))
        {
            return;
        }
        ProviderCatalogEntry entry = row.Entry;
        if (_newProviderDraft is null && _focusedProviderId is not null && Existing(entry) is null)
        {
            progress.Text = _loc["SetupSourceRemoved"];
            return;
        }
        try
        {
            primary.IsEnabled = false;
            if (_addingKey)
            {
                await AddKeyDraftAsync(row).ConfigureAwait(true);
                return;
            }
            await AddOrSaveKeyAsync(entry).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            if (ReferenceEquals(_primary, primary))
            {
                progress.Text = _loc["Cancelled"];
            }
        }
        catch (AiSettingsStore.ApiKeySlotChangedException)
        {
            if (ReferenceEquals(_primary, primary))
                await ReloadConflictedFormAsync(entry, primary).ConfigureAwait(true);
        }
        catch (ArgumentException)
        {
            if (ReferenceEquals(_primary, primary)) progress.Text = _loc["SetupUniqueApiKey"];
        }
        catch (Exception ex)
        {
            _context.Log.Warn($"Provider setup for '{entry.Name}' failed: {ex.Message}");
            if (ReferenceEquals(_primary, primary))
            {
                progress.Text = _loc.F("SetupFailed", Chat.ApiErrorText.Describe(ex, _loc["ErrorUnreachable"]));
            }
        }
        finally
        {
            if (ReferenceEquals(_primary, primary) && !ReferenceEquals(primary, _removingPrimary))
            {
                _primary.IsEnabled = true;
                _secondary.IsEnabled = true;
                AiProvider? existing = Existing(entry);
                bool adding = _addingAnother || _addingKey || _newProviderDraft is not null;
                RefreshEditorHeading(entry);
                _primary.Content = PrimaryLabel(existing, adding);
                _secondary.Content = _loc[adding ? "Cancel" : "SetupRemove"];
                _secondary.IsVisible = existing is not null || adding;
                _another.IsVisible = existing is not null && !adding;
            }
        }
    }
    private async Task ReloadConflictedFormAsync(ProviderCatalogEntry entry, Button primary)
    {
        try
        {
            FormInputs? opened = _formInputBaseline;
            await _store.ReloadIntoAsync(_settings, _context.Shutdown).ConfigureAwait(true);
            if (!ReferenceEquals(_primary, primary)) return;
            AiProvider? current = Existing(entry);
            if (_newProviderDraft is null && !_addingKey && current is not null)
            {
                FormInputs latestInputs = ProviderFormInputs(current);
                if (opened is not null) FollowUntouchedFields(opened, latestInputs);
                _providerFormBaseline = JsonSerializer.Serialize(current);
                _formInputBaseline = latestInputs;
                _primaryKeyId = current.Id;
                _primaryKeyBaseline = _store.GetApiKeyAsync(current.Id, _context.Shutdown);
                string? latestKey = await _primaryKeyBaseline.ConfigureAwait(true);
                if (!ReferenceEquals(_primary, primary)) return;
                if (!_keyEdited)
                {
                    _keyPrefilling = true;
                    try { _keyBox.Text = latestKey ?? ""; }
                    finally { _keyPrefilling = false; }
                }
            }
            IEnumerable<AiProvider> latest = _focusedProviderId is null ? Matching(entry)
                : current is null ? [] : [current];
            _conflictValues.Text = string.Join("\n", latest.Select(provider =>
                $"{_loc["Name"]}: {provider.Name}\n{_loc["BaseUrl"]}: {provider.BaseUrl}\n"
                + $"{_loc["Protocol"]}: {provider.DefaultProtocol}"));
            _conflictValues.IsVisible = !string.IsNullOrEmpty(_conflictValues.Text);
            _progress.Text = _focusedProviderId is not null && current is null
                ? _loc["SetupSourceRemoved"] : _loc["SetupConfigChanged"];
            await RefreshStatusAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _context.Log.Warn($"Reloading provider setup failed: {ex.Message}");
            if (ReferenceEquals(_primary, primary))
                _progress.Text = _loc.F("SetupFailed", Chat.ApiErrorText.Describe(ex, _loc["ErrorUnreachable"]));
        }
    }
    private FormInputs CaptureFormInputs() => new(_nameBox.Text, _baseUrlBox.Text, _protocolCombo.SelectedIndex);

    private static FormInputs ProviderFormInputs(AiProvider provider)
        => new(provider.Name, Placeholder(provider.BaseUrl), (int)provider.DefaultProtocol);

    private void FollowUntouchedFields(FormInputs opened, FormInputs latest)
    {
        if (_nameBox.Text == opened.Name) _nameBox.Text = latest.Name;
        if (_baseUrlBox.Text == opened.BaseUrl) _baseUrlBox.Text = latest.BaseUrl;
        if (_protocolCombo.SelectedIndex == opened.Protocol) _protocolCombo.SelectedIndex = latest.Protocol;
    }

    private void StartAnother(Row row)
    {
        if (_addingKey || _addingAnother || _newProviderDraft is not null || !_another.IsEnabled || ReferenceEquals(_primary, _removingPrimary))
        {
            return;
        }
        // 来源已被其它窗口移除时保留旧表单;收起再展开才可选择幸存实例或首次添加。
        if (Existing(row.Entry) is not { } source)
        {
            _progress.Text = _loc["SetupSourceRemoved"];
            return;
        }
        if (CaptureFormInputs() != _formInputBaseline || _keyEdited)
        {
            _progress.Text = _loc["SetupSaveProviderFirst"];
            return;
        }
        Collapse();
        _addingKey = true;
        _addingKeyProviderId = source.Id;
        _keyDraftCancellation = CancellationTokenSource.CreateLinkedTokenSource(_context.Shutdown);
        _openId = row.Entry.Id;
        ShowEditor(row);
    }

    private async Task AddKeyDraftAsync(Row row)
    {
        TextBox input = _keyBox;
        Button primary = _primary;
        CancellationTokenSource? cancellation = _keyDraftCancellation;
        AiProvider? provider = Existing(row.Entry);
        bool OwnsDraft() => _addingKey && _openId == row.Entry.Id
            && ReferenceEquals(input, _keyBox) && provider is not null
            && provider.Id == _addingKeyProviderId && _settings.Providers.Contains(provider)
            && ReferenceEquals(Existing(row.Entry), provider) && cancellation?.IsCancellationRequested == false;
        if (!OwnsDraft()) return;
        string submittedKey = input.Text ?? "";
        try
        {
            await _store.AddProviderApiKeyAsync(_settings, provider!, submittedKey, cancellation!.Token)
                .ConfigureAwait(true);
            if (!OwnsDraft()) return;
            ProviderChanged?.Invoke(provider!.Id);
            if (!OwnsDraft()) return;
            // 等待期间的新输入仍是同一固定实例的下一把 Key 草稿,不能重建丢掉。
            if (input.Text == submittedKey) Expand(row);
            _progress.Text = _loc["SetupAdded"];
            await RefreshStatusAsync().ConfigureAwait(true);
        }
        catch (ArgumentException)
        {
            if (OwnsDraft()) _progress.Text = _loc["SetupUniqueApiKey"];
        }
        finally
        {
            if (!ReferenceEquals(primary, _removingPrimary)) primary.IsEnabled = true;
            if (ReferenceEquals(_keyDraftCancellation, cancellation) && !_addingKey)
                _keyDraftCancellation = null;
            if (!_addingKey || !ReferenceEquals(_keyDraftCancellation, cancellation)) cancellation?.Dispose();
        }
    }

    private async Task SecondaryAsync(Row row)
    {
        Button secondary = _secondary;
        if (!secondary.IsEnabled) return;
        if (_addingAnother || _addingKey || _newProviderDraft is not null)
        {
            if (!_addingKey && BackRequested is not null)
            {
                await BackAsync();
                return;
            }
            if (_creatingProvider)
            {
                ResetToNewProvider();
                return;
            }
            // 放弃这次「再添加一个」,表单回到编辑最近一份
            _addingAnother = false;
            if (Existing(row.Entry) is null) _focusedProviderId = null;
            Expand(row);
            return;
        }
        if (Existing(row.Entry) is not { } provider)
        {
            if (_focusedProviderId is not null) _progress.Text = _loc["SetupSourceRemoved"];
            return;
        }
        secondary.IsEnabled = false;
        TextBlock progress = _progress;
        Button primary = _primary;
        Button another = _another;
        _removingPrimary = primary;
        primary.IsEnabled = another.IsEnabled = false;
        try
        {
            // 「移除」连着它下面的模型和机密一起走,与设置页删供应商同一套语义
            await _store.DeleteProviderAsync(_settings, provider, _context.Shutdown).ConfigureAwait(true);
            // 删除后重建幸存者的表单;不能让旧表单指向另一份实例。
            if (ReferenceEquals(_secondary, secondary))
            {
                _focusedProviderId = null;
                if (Existing(row.Entry) is not null) Expand(row);
                else Expand(row, startAnother: true);
                _progress.Text = _loc["SetupRemoved"];
            }
            await RefreshStatusAsync().ConfigureAwait(true);
            ProviderChanged?.Invoke(provider.Id);
        }
        catch (AiSettingsStore.ApiKeySlotChangedException)
        {
            if (ReferenceEquals(_secondary, secondary))
                await ReloadConflictedFormAsync(row.Entry, primary).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _context.Log.Warn($"Removing provider '{provider.Name}' failed: {ex.Message}");
            if (ReferenceEquals(_secondary, secondary))
                progress.Text = _loc.F("SetupFailed", Chat.ApiErrorText.Describe(ex, _loc["ErrorUnreachable"]));
        }
        finally
        {
            secondary.IsEnabled = true;
            if (ReferenceEquals(_removingPrimary, primary)) _removingPrimary = null;
            if (ReferenceEquals(_secondary, secondary))
            {
                primary.IsEnabled = another.IsEnabled = true;
            }
        }
    }

    /// <summary>新实例只沿用连接配置，不复制模型、候选或机密。</summary>
    private AiProvider CloneForAnother(AiProvider source)
    {
        return new AiProvider
        {
            Name = NextName(source.Name),
            BaseUrl = source.BaseUrl,
            DefaultProtocol = source.DefaultProtocol,
            Auth = source.Auth,
            CatalogId = source.CatalogId,
            StoreResponses = source.StoreResponses,
            CustomResponsesStore = source.CustomResponsesStore,
            AllowSystemMessages = source.AllowSystemMessages,
            UnsupportedParameters = source.UnsupportedParameters
        };
    }

    /// <summary>两份同名地摆在设置页左栏里分不出谁是谁 —— 撞名就顺手加个序号(「OpenAI 2」)。</summary>
    private string NextName(string baseName)
    {
        if (string.IsNullOrWhiteSpace(baseName) || _settings.Providers.All(p => p.Name != baseName))
        {
            return baseName;
        }
        for (int n = 2; ; n++)
        {
            string candidate = $"{baseName} {n}";
            if (_settings.Providers.All(p => p.Name != candidate))
            {
                return candidate;
            }
        }
    }

    /// <summary>首次创建供应商或保存当前供应商的主 Key。</summary>
    private async Task AddOrSaveKeyAsync(ProviderCatalogEntry entry)
    {
        AiProvider? existing = _newProviderDraft is null ? Existing(entry) : null;
        if (_newProviderDraft is null && _focusedProviderId is not null && existing is null)
        {
            _progress.Text = _loc["SetupSourceRemoved"];
            return;
        }
        TextBox keyBox = _keyBox;
        bool OwnsForm() => _openId == entry.Id && ReferenceEquals(keyBox, _keyBox)
            && !_addingKey && !ReferenceEquals(_primary, _removingPrimary);
        if (!OwnsForm()) return;
        bool created = existing is null;
        string expectedProviderJson = _providerFormBaseline!;
        AiProvider draft = JsonSerializer.Deserialize<AiProvider>(expectedProviderJson)!;
        AiProvider provider = existing ?? draft;
        FormInputs submittedInputs = CaptureFormInputs();
        ApplyForm(draft, entry);
        string? keyId = _primaryKeyId;
        Task<string?> keyBaseline = _primaryKeyBaseline;
        if (IsPlaceholder(draft.BaseUrl))
        {
            _progress.Text = _loc["SetupNeedsBaseUrl"];
            return;
        }
        // 框里是空的且库里已经有一把,那是"没改 Key,只改了别的",别把它清掉
        string? key = keyBox.Text;
        bool keyWasEdited = _keyEdited;
        string? committedKey;
        IReadOnlyList<string> cleared = [];
        if (!OwnsForm() || existing is not null && !_settings.Providers.Contains(existing)) return;
        if (created)
        {
            await _store.CreateProviderAsync(_settings, draft, apiKey: key,
                cancellationToken: _context.Shutdown).ConfigureAwait(true);
            committedKey = string.IsNullOrWhiteSpace(key) ? null : key;
            if (OwnsForm())
            {
                _creatingProvider = false;
                _addingAnother = false;
                _newProviderDraft = null;
                _focusedProviderId = provider.Id;
                _secondary.Content = _loc["SetupRemove"];
                _secondary.IsEnabled = false;
            }
        }
        else
        {
            string? replacement = !string.IsNullOrWhiteSpace(key) && keyWasEdited ? key : null;
            string? expectedKey = await keyBaseline.ConfigureAwait(true);
            if (!OwnsForm()) return;
            // 换源时旧主槽一律清掉,只有空白的那种不算一把 Key、不在清掉的名单里,也照清 —— 基线要看换没换源,不能只看名单
            bool movedOrigin = AiSettingsStore.MovesOrigin(provider.BaseUrl, draft.BaseUrl);
            // 地址换到别的源会清掉已存 Key:先弹确认框列出要清的那几把,点了确认才清。框开着期间要清的有了变动,
            // 存储层核对确认凭据再拒一次,换一句话再问 —— 框里没列的那把不会被一起清掉
            IReadOnlyCollection<string>? confirmed = null;
            while (true)
            {
                try
                {
                    cleared = await _store.SaveProviderApiKeyFormAsync(_settings, provider, draft, expectedProviderJson,
                        replacement, keyId: keyId!, expectedKey: expectedKey,
                        confirmedKeyReset: confirmed, cancellationToken: _context.Shutdown);
                    break;
                }
                catch (AiSettingsStore.ApiKeyResetRequiredException ex)
                {
                    if (!OwnsForm()) return;
                    TextBlock resetProgress = _progress;
                    bool accepted = await KeyResetPrompt.AskAsync(_confirm, provider, ex, confirmed is not null, _loc)
                        .ConfigureAwait(true);
                    if (!OwnsForm()) return;
                    if (!accepted)
                    {
                        resetProgress.Text = _loc["SetupResetCancelled"];
                        return;
                    }
                    confirmed = ex.Confirmation;
                }
            }
            committedKey = replacement ?? (movedOrigin ? null : expectedKey);
            // 框里预填的是旧地址的 Key,已经清掉了,别让它还摆在那儿
            if (committedKey is null && ReferenceEquals(keyBox, _keyBox) && keyBox.Text == key)
            {
                _keyPrefilling = true;
                try { keyBox.Text = ""; }
                finally { _keyPrefilling = false; }
                key = "";
            }
        }
        if (ReferenceEquals(keyBox, _keyBox))
        {
            _providerFormBaseline = JsonSerializer.Serialize(provider);
            _formInputBaseline = submittedInputs;
            _primaryKeyId = provider.Id;
            _primaryKeyBaseline = Task.FromResult(committedKey);
        }
        if (ReferenceEquals(keyBox, _keyBox)) _keyEdited = keyBox.Text != key;
        List<string> clearedModels = KeyResetPrompt.ClearedModels(provider, cleared, _loc);
        if (ReferenceEquals(keyBox, _keyBox)) _conflictValues.IsVisible = false;
        bool keysGone = cleared.Count > clearedModels.Count && committedKey is null;
        if (ReferenceEquals(keyBox, _keyBox))
        {
            _progress.Text = created ? _loc["SetupAdded"]
                : _loc.WithClearedModelKeys(keysGone ? _loc["SetupSavedKeysCleared"]
                    : cleared.Count > clearedModels.Count ? _loc["SetupSavedOtherKeysCleared"]
                    : _loc["Saved"], clearedModels);
        }

        await RefreshStatusAsync().ConfigureAwait(true);
        ProviderChanged?.Invoke(provider.Id);
        if (created && OwnsForm() && !_confirm.IsOpen && CaptureFormInputs() == submittedInputs && !_keyEdited) Created?.Invoke();
    }

    internal static void MergeCatalogue(AiProvider target, AiProvider before, AiProvider catalogue,
        AiProvider? baseline, List<string>? changedModels)
    {
        if (!target.AvailableModels.SequenceEqual(catalogue.AvailableModels)
            && target.AvailableModels.SequenceEqual(before.AvailableModels))
        {
            target.AvailableModels = [.. catalogue.AvailableModels];
            if (baseline is not null && baseline.AvailableModels.SequenceEqual(before.AvailableModels))
                baseline.AvailableModels = [.. catalogue.AvailableModels];
        }
        if (target.ModelsExpanded != catalogue.ModelsExpanded && target.ModelsExpanded == before.ModelsExpanded)
        {
            target.ModelsExpanded = catalogue.ModelsExpanded;
            if (baseline is not null && baseline.ModelsExpanded == before.ModelsExpanded)
                baseline.ModelsExpanded = catalogue.ModelsExpanded;
        }
        // 端点已移除的自动模型只在整条配置仍等于请求前快照时删除,保留网络期间的编辑。
        foreach (AiModelConfig original in before.Models)
        {
            if (catalogue.Models.Any(model => model.Id == original.Id)) continue;
            AiModelConfig? current = target.Models.Find(model => model.Id == original.Id);
            string originalJson = JsonSerializer.Serialize(original);
            if (current is null || JsonSerializer.Serialize(current) != originalJson) continue;
            target.Models.Remove(current);
            changedModels?.Add(current.Id);
            AiModelConfig? opened = baseline?.Models.Find(model => model.Id == original.Id);
            if (opened is not null && JsonSerializer.Serialize(opened) == originalJson) baseline!.Models.Remove(opened);
        }
        foreach (AiModelConfig pulled in catalogue.Models)
        {
            AiModelConfig? original = before.Models.Find(model => model.Id == pulled.Id);
            AiModelConfig? current = target.Models.Find(model => model.Id == pulled.Id);
            AiModelConfig? opened = baseline?.Models.Find(model => model.Id == pulled.Id);
            if (original is null)
            {
                if (current is null && !target.Models.Any(model => string.Equals(model.Model, pulled.Model, StringComparison.OrdinalIgnoreCase)))
                {
                    string json = JsonSerializer.Serialize(pulled);
                    target.Models.Add(JsonSerializer.Deserialize<AiModelConfig>(json)!);
                    if (baseline is not null && opened is null
                        && !baseline.Models.Any(model => string.Equals(model.Model, pulled.Model, StringComparison.OrdinalIgnoreCase)))
                    {
                        baseline.Models.Add(JsonSerializer.Deserialize<AiModelConfig>(json)!);
                    }
                }
                continue;
            }
            if (current is null || current.Model != original.Model) continue;
            string model = current.Model;
            int? openedInput = opened?.MaxInputTokens;
            int input = current.MaxInputTokens, output = current.MaxTokens;
            bool? reasoning = current.SupportsReasoning;
            double priceIn = current.InputPricePerMillion, priceOut = current.OutputPricePerMillion,
                priceCached = current.CachedInputPricePerMillion;
            if (pulled.Model != original.Model)
            {
                current.Model = pulled.Model;
                if (opened is not null && opened.Model == original.Model) opened.Model = pulled.Model;
            }
            if (!current.ContextWindowIsManual && pulled.MaxInputTokens != original.MaxInputTokens
                && current.MaxInputTokens == original.MaxInputTokens)
            {
                current.MaxInputTokens = pulled.MaxInputTokens;
                if (opened is not null && opened.MaxInputTokens == original.MaxInputTokens) opened.MaxInputTokens = pulled.MaxInputTokens;
            }
            if (pulled.MaxTokens != original.MaxTokens && current.MaxTokens == original.MaxTokens)
            {
                current.MaxTokens = pulled.MaxTokens;
                if (opened is not null && opened.MaxTokens == original.MaxTokens) opened.MaxTokens = pulled.MaxTokens;
            }
            if (pulled.InputPricePerMillion != original.InputPricePerMillion && current.InputPricePerMillion == original.InputPricePerMillion)
            {
                current.InputPricePerMillion = pulled.InputPricePerMillion;
                if (opened is not null && opened.InputPricePerMillion == original.InputPricePerMillion) opened.InputPricePerMillion = pulled.InputPricePerMillion;
            }
            if (pulled.OutputPricePerMillion != original.OutputPricePerMillion && current.OutputPricePerMillion == original.OutputPricePerMillion)
            {
                current.OutputPricePerMillion = pulled.OutputPricePerMillion;
                if (opened is not null && opened.OutputPricePerMillion == original.OutputPricePerMillion) opened.OutputPricePerMillion = pulled.OutputPricePerMillion;
            }
            if (pulled.CachedInputPricePerMillion != original.CachedInputPricePerMillion && current.CachedInputPricePerMillion == original.CachedInputPricePerMillion)
            {
                current.CachedInputPricePerMillion = pulled.CachedInputPricePerMillion;
                if (opened is not null && opened.CachedInputPricePerMillion == original.CachedInputPricePerMillion)
                    opened.CachedInputPricePerMillion = pulled.CachedInputPricePerMillion;
            }
            if (pulled.SupportsReasoning != original.SupportsReasoning && current.SupportsReasoning == original.SupportsReasoning)
            {
                current.SupportsReasoning = pulled.SupportsReasoning;
                if (opened is not null && opened.SupportsReasoning == original.SupportsReasoning)
                    opened.SupportsReasoning = pulled.SupportsReasoning;
            }
            if (!current.ContextWindowIsManual && input == original.MaxInputTokens
                && current.DefaultContextWindow == original.DefaultContextWindow)
            {
                current.DefaultContextWindow = pulled.DefaultContextWindow;
                if (opened is not null && openedInput == original.MaxInputTokens
                    && opened.DefaultContextWindow == original.DefaultContextWindow)
                {
                    opened.DefaultContextWindow = pulled.DefaultContextWindow;
                }
            }
            if (original.LastFetchedSpec is { } previous && pulled.LastFetchedSpec is { } fetched
                && current.LastFetchedSpec == previous)
            {
                current.LastFetchedSpec = fetched with
                {
                    ContextTokens = input == original.MaxInputTokens ? fetched.ContextTokens : previous.ContextTokens,
                    OutputTokens = output == original.MaxTokens ? fetched.OutputTokens : previous.OutputTokens,
                    InputPrice = priceIn == original.InputPricePerMillion ? fetched.InputPrice : previous.InputPrice,
                    OutputPrice = priceOut == original.OutputPricePerMillion ? fetched.OutputPrice : previous.OutputPrice,
                    CachedInputPrice = priceCached == original.CachedInputPricePerMillion ? fetched.CachedInputPrice : previous.CachedInputPrice,
                    Reasoning = reasoning == original.SupportsReasoning ? fetched.Reasoning : previous.Reasoning
                };
                if (opened?.LastFetchedSpec == previous) opened.LastFetchedSpec = current.LastFetchedSpec;
            }
            if (current.Model != model || current.MaxInputTokens != input || current.MaxTokens != output
                || current.SupportsReasoning != reasoning)
            {
                changedModels?.Add(current.Id);
            }
        }
    }

    /// <summary>把表单里的值搬进供应商对象。没摆出来的控件带的就是目录出厂值,照读即可。</summary>
    private void ApplyForm(AiProvider provider, ProviderCatalogEntry entry)
    {
        provider.Name = string.IsNullOrWhiteSpace(_nameBox.Text) ? entry.Name : _nameBox.Text.Trim();
        provider.BaseUrl = _baseUrlBox.Text?.Trim() ?? "";
        if (_protocolCombo.SelectedIndex >= 0) provider.DefaultProtocol = (ChatProtocol)_protocolCombo.SelectedIndex;
    }

    private async Task<string?> LoadKeyAsync(AiProvider source, TextBox target)
    {
        try
        {
            string? key = await _store.GetApiKeyAsync(source.Id).ConfigureAwait(true);
            // 旧异步读回来的值不能写进另一张表单,也不能覆盖用户刚刚手填的 Key。
            if (!ReferenceEquals(target, _keyBox) || _keyEdited || !string.IsNullOrEmpty(target.Text))
            {
                return key;
            }
            _keyPrefilling = true;
            try { target.Text = key ?? ""; }
            finally { _keyPrefilling = false; }
            return key;
        }
        catch (Exception ex)
        {
            _context.Log.Warn($"Reading the stored key failed: {ex.Message}");
            throw;
        }
    }

    // ---- 状态灯 ----

    /// <summary>
    /// 刷新每一行右侧那枚状态与行尾按钮。要读机密所以是异步的,一次把整页读完 ——
    /// 每行各发一次会在打开窗口时把机密存储敲十几下。
    /// </summary>
    public async Task RefreshStatusAsync()
    {
        _keyed.Clear();
        foreach (AiProvider provider in _settings.Providers)
        {
            if (provider.Auth != AuthMethod.ApiKey || !_cards.Any(row => row.Entry.Id == provider.CatalogId)) continue;
            foreach (string keyId in _store.ProviderApiKeyIds(provider))
            {
                if (string.IsNullOrWhiteSpace(await _store.GetApiKeyAsync(keyId).ConfigureAwait(true))) continue;
                _keyed.Add(provider.Id);
                break;
            }
        }
        foreach (Row row in _cards)
        {
            (string label, string brush) = StatusOf(row.Entry);
            row.Pill.Text = label;
            row.Dot[!Shape.FillProperty] = new DynamicResourceExtension(brush);
        }
    }

    private (string Label, string Brush) StatusOf(ProviderCatalogEntry entry)
    {
        // 同一家可能有多份,行上那枚状态灯按<b>整家</b>算:任何一份可用就是可用 ——
        // 只盯最近一份的话,新加的那份没配好会把早就配好的那份也说成不可用
        List<AiProvider> mine = Matching(entry);
        if (mine.Count == 0)
        {
            return (_loc["StatusNotAdded"], "VelaTextMuted");
        }
        return mine.Any(p => _keyed.Contains(p.Id))
            ? (_loc["StatusReady"], "VelaShellGreen")
            : (_loc["StatusNeedsKey"], "VelaWarning");
    }

    /// <summary>设置里同一家的<b>全部</b>实例(目录 id 相同即同一家,允许加多份)。</summary>
    private List<AiProvider> Matching(ProviderCatalogEntry entry)
        => [.. _settings.Providers.Where(p => p.Auth == AuthMethod.ApiKey && p.CatalogId == entry.Id)];

    /// <summary>查找表单绑定的实例;仅尚未绑定的首次目录展开默认最新,失效绑定不回退。</summary>
    private AiProvider? Existing(ProviderCatalogEntry entry)
        => _focusedProviderId is { } id
            ? _settings.Providers.Find(p => p.Id == id && p.Auth == AuthMethod.ApiKey && p.CatalogId == entry.Id)
            : _settings.Providers.FindLast(p => p.Auth == AuthMethod.ApiKey && p.CatalogId == entry.Id);

    // ---- 小零件 ----

    private static TextBlock Label(string text) => new() { Classes = { "label" }, Text = text };

    private static TextBlock Hint(string text) => new() { Classes = { "hint" }, Text = text };

    private static TextBox Mono(TextBox box)
    {
        box[!FontFamilyProperty] = new DynamicResourceExtension("VelaUiMonoFont");
        return box;
    }

    /// <summary>Key 输入框 + 右边一枚"看一眼"的眼睛,与设置页同一形状。</summary>
    private Grid KeyRow(TextBox box)
    {
        var reveal = new ToggleButton { Width = 30, Height = 30, Padding = new Thickness(0) };
        reveal[!ThemeProperty] = new DynamicResourceExtension("AiChipToggleTheme");
        var eye = new Avalonia.Controls.Shapes.Path
        {
            Width = 24,
            Height = 24,
            StrokeThickness = 2,
            StrokeLineCap = PenLineCap.Round,
            StrokeJoin = PenLineJoin.Round
        };
        eye[!Avalonia.Controls.Shapes.Path.DataProperty] = new DynamicResourceExtension("Icon.eye");
        eye[!Shape.StrokeProperty] = new DynamicResourceExtension("VelaTextSecondary");
        reveal.Content = new Viewbox { Width = 13, Height = 13, Child = eye };
        void SetMask()
        {
            bool visible = reveal.IsChecked == true;
            box.PasswordChar = visible ? '\0' : '●';
            string action = _loc[visible ? "SetupKeyHide" : "SetupKeyReveal"];
            Avalonia.Automation.AutomationProperties.SetName(reveal, action);
            ToolTip.SetTip(reveal, action);
        }
        SetMask();
        reveal.IsCheckedChanged += (_, _) => SetMask();
        var grid = new Grid { ColumnDefinitions = [with("*,6,Auto")] };
        Grid.SetColumn(reveal, 2);
        grid.Children.Add(box);
        grid.Children.Add(reveal);
        return grid;
    }
}
