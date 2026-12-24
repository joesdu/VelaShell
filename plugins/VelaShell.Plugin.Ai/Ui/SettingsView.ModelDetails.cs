using System.Globalization;
using System.Text.Json;
using VelaShell.Plugin.Ai.Configuration;
using WowUI.ArcDesign;
using WowUI.Core;

namespace VelaShell.Plugin.Ai.Ui;

public partial class SettingsView
{
    private readonly ArcScopedState<int> _details = new(0);
    private readonly ArcScopedState<int> _reasoning = new(0);
    private readonly ArcScopedState<int> _protocolOverride = new(-1);
    private readonly ArcScopedState<string> _temperature = new("");
    private readonly ArcScopedState<string> _topP = new("");
    private readonly ArcScopedState<string> _stops = new("");
    private readonly ArcScopedState<string> _prompt = new("");
    private readonly ArcScopedState<string> _priceCached = new("");
    private bool _ownKeyEdited;

    internal string L(string key) => _loc[key];
    internal int DetailTab => _details.Value;
    internal void SelectDetails(int tab) => _details.Value = tab;
    internal void SelectReasoning(int level) => _reasoning.Value = level;
    internal void SelectOverrideProtocol(int value) => _protocolOverride.Value = value;
    internal void SetTemperature(string value) => _temperature.Value = value;
    internal void SetTopP(string value) => _topP.Value = value;
    internal void SetStops(string value) => _stops.Value = value;
    internal void SetPrompt(string value) => _prompt.Value = value;
    internal void SetCachedPrice(string value) => _priceCached.Value = value;
    private ChatProtocol? OverrideProtocol => ModelOverrideValue && _protocolOverride.Value >= 0
        ? (ChatProtocol)_protocolOverride.Value : null;
    internal bool Anthropic => (OverrideProtocol ?? SelectedProvider?.DefaultProtocol) == ChatProtocol.AnthropicMessages;
    internal bool ImageModel => SelectedProvider is { } p && SelectedModel is { } m
        && AiSettingsStore.IsImageModel(new ResolvedModel(p, m));
    internal string WindowWarning => SelectedModel is { } m && int.TryParse(MaxInputTokensValue, out int tokens)
        && tokens == m.MaxInputTokens && !m.ContextWindowIsManual ? _loc.ContextWindowWarning(tokens, m.DefaultContextWindow) : "";
    private IReadOnlyList<ArcSelectOption<int>> ReasoningOptions =>
        [.. Enum.GetValues<ReasoningLevel>().Select(level => new ArcSelectOption<int>((int)level, L("Reasoning" + level)))];
    private IReadOnlyList<ArcSelectOption<int>> ProtocolOptions =>
        [new(-1, _loc.F("InheritProtocol", LocalRequestPreview.Protocols[ProviderProtocolIndex].Label)), .. LocalRequestPreview.Protocols];

    private void AttachDetails(ref DisposableBag disposables)
    {
        _details.Attach(ref disposables);
        _reasoning.Attach(ref disposables);
        _protocolOverride.Attach(ref disposables);
        _temperature.Attach(ref disposables);
        _topP.Attach(ref disposables);
        _stops.Attach(ref disposables);
        _prompt.Attach(ref disposables);
        _priceCached.Attach(ref disposables);
    }

    private void LoadDetails(AiModelConfig model)
    {
        _reasoning.Value = (int)model.Reasoning;
        _protocolOverride.Value = model.Protocol is { } protocol ? (int)protocol : -1;
        _temperature.Value = model.Temperature?.ToString(CultureInfo.InvariantCulture) ?? "";
        _topP.Value = model.TopP?.ToString(CultureInfo.InvariantCulture) ?? "";
        _stops.Value = model.StopSequences;
        _prompt.Value = model.SystemPrompt ?? "";
        _priceIn.Value = Money(model.InputPricePerMillion);
        _priceOut.Value = Money(model.OutputPricePerMillion);
        _priceCached.Value = Money(model.CachedInputPricePerMillion);
        _modelOverride.Value = model.Protocol.HasValue || !string.IsNullOrEmpty(model.BaseUrlOverride) || model.HasOwnApiKey;
        _ownKeyEdited = false;
    }

    private static string Money(double price) => price > 0 ? price.ToString(CultureInfo.InvariantCulture) : "";
    private static double ParsePrice(string value) => double.TryParse(value, NumberStyles.Float,
        CultureInfo.InvariantCulture, out double price) && double.IsFinite(price) && price > 0 ? price : 0;
    private static float? Optional(string value) => float.TryParse(value, NumberStyles.Float,
        CultureInfo.InvariantCulture, out float number) && float.IsFinite(number) ? number : null;

    private AiModelConfig ReadModel(string expected)
    {
        var draft = JsonSerializer.Deserialize<AiModelConfig>(expected)!;
        draft.Name = ModelNameValue.Trim();
        draft.Model = ModelIdValue.Trim();
        if (int.TryParse(MaxInputTokensValue, out int input) && input >= 0) draft.MaxInputTokens = input;
        if (int.TryParse(MaxTokensValue, out int output) && output > 0) draft.MaxTokens = output;
        draft.Protocol = OverrideProtocol;
        draft.BaseUrlOverride = ModelOverrideValue && !string.IsNullOrWhiteSpace(ModelBaseUrlValue) ? ModelBaseUrlValue.Trim() : null;
        draft.HasOwnApiKey = ModelOverrideValue && ModelOwnKeyValue;
        draft.PromptCaching = PromptCacheValue;
        draft.Reasoning = (ReasoningLevel)_reasoning.Peek();
        draft.Temperature = Optional(_temperature.Peek());
        draft.TopP = Optional(_topP.Peek());
        draft.StopSequences = _stops.Peek();
        draft.SystemPrompt = string.IsNullOrWhiteSpace(_prompt.Peek()) ? null : _prompt.Peek();
        draft.InputPricePerMillion = ParsePrice(PriceInValue);
        draft.OutputPricePerMillion = ParsePrice(PriceOutValue);
        draft.CachedInputPricePerMillion = ParsePrice(_priceCached.Peek());
        return draft;
    }
}
