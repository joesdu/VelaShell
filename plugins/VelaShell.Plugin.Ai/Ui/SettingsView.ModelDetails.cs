using Avalonia.Controls;
using VelaShell.Plugin.Ai.Configuration;

namespace VelaShell.Plugin.Ai.Ui;

public partial class SettingsView
{
    private bool UseModelOverrides => ModelOverrideCheck.IsChecked == true;

    private ChatProtocol? DraftModelProtocol => UseModelOverrides && ProtocolCombo.SelectedIndex > 0
        ? (ChatProtocol)(ProtocolCombo.SelectedIndex - 1) : null;

    // Test and Save must agree on all three overrides, including when the draft controls are hidden.
    private void ApplyModelConnectionDraft(AiModelConfig model)
    {
        model.Protocol = DraftModelProtocol;
        model.BaseUrlOverride = UseModelOverrides && !string.IsNullOrWhiteSpace(BaseUrlBox.Text)
            ? BaseUrlBox.Text.Trim() : null;
        model.HasOwnApiKey = UseModelOverrides && OwnKeyCheck.IsChecked == true;
    }

    private void ConfigureModelDetails()
    {
        ModelOverrideCheck.IsCheckedChanged += (_, _) =>
        {
            if (!UseModelOverrides) RevealKeyToggle.IsChecked = false;
            UpdateProtocolOnlyFields();
            UpdateCrossOriginKeyHint();
        };
        ModelDetailTabs.SelectionChanged += (_, _) =>
        {
            if (ModelDetailTabs.SelectedItem != ModelConnectionTab) RevealKeyToggle.IsChecked = false;
        };
        ModelEditor.SizeChanged += (_, e) =>
        {
            bool narrow = e.NewSize.Width < 600;
            ArrangeModelCards(ModelCallCards, narrow);
            ArrangeModelCards(ModelSamplingCards, narrow);
            bool stackFields = e.NewSize.Width < 420;
            ArrangeModelCards(CapacityFields, stackFields);
            ArrangeModelCards(SamplingFields, stackFields);
        };
    }

    private static void ArrangeModelCards(Grid grid, bool narrow)
    {
        // The same card/control instances retain the draft and keyboard focus when the divider moves.
        Grid.SetColumnSpan(grid.Children[0], narrow ? 2 : 1);
        Grid.SetColumnSpan(grid.Children[1], narrow ? 2 : 1);
        Grid.SetColumn(grid.Children[1], narrow ? 0 : 1);
        Grid.SetRow(grid.Children[1], narrow ? 1 : 0);
        grid.RowSpacing = narrow ? 12 : 0;
    }

    private void ApplyModelDetailsLoc()
    {
        ModelCallTab.Header = _loc["WorkspaceCallSettings"];
        ModelSamplingTab.Header = _loc["WorkspaceSamplingPricing"];
        ModelConnectionTab.Header = _loc["WorkspaceConnectionOverrides"];
        ModelIdentityTitle.Text = _loc["WorkspaceModelIdentity"];
        ModelIdentityHint.Text = _loc["WorkspaceModelIdentityHint"];
        SectionSamplingTitle.Text = _loc["WorkspaceSamplingParameters"];
        ModelPricingTitle.Text = _loc["WorkspaceUsagePricing"];
        ModelOverrideCheck.Content = _loc["WorkspaceOverrideConnection"];
        ModelInheritanceHint.Text = _loc["WorkspaceInheritedConnectionHint"];
        ShowModelInheritance(SelectedProvider);
    }

    private void ShowModelInheritance(AiProvider? provider)
    {
        ModelInheritedFrom.Text = provider is null ? "" : _loc.F("WorkspaceInheritedFrom",
            string.IsNullOrWhiteSpace(provider.Name) ? _loc["Unnamed"] : provider.Name);
        if (provider is null)
        {
            ModelInheritedEndpoint.Text = "";
            return;
        }
        string address = Uri.TryCreate(provider.BaseUrl, UriKind.Absolute, out Uri? uri) && uri.Scheme is "https" or "http"
            ? uri.GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped)
            : _loc["SetupPreviewUnavailable"];
        ModelInheritedEndpoint.Text = $"{address}  ·  {ProtocolLabels[(int)provider.DefaultProtocol]}";
    }
}
