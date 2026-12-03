using Avalonia;
using Avalonia.Controls;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using VelaShell.Plugin.Ai.Configuration;

namespace VelaShell.Plugin.Ai.Ui;

public sealed partial class ProviderSetupView
{
    private StackPanel BuildRequestPreview()
    {
        // Each expansion owns a different set of inputs, including its asynchronous key prefill.
        (TextBox? address, TextBox? key, ComboBox? protocols) = (_baseUrlBox, _keyBox, _protocolCombo);
        TextBlock status = PreviewText("", "VelaTextSecondary", "VelaFontSize11", mono: false);
        status.Name = "SetupPreviewStatus";
        Grid heading = SectionHeading("AiIcon.square-terminal", _loc["ProviderDefaultPreview"], status);
        ToolTip.SetTip(heading, _loc["ProviderPreviewHint"]);

        TextBlock method = PreviewText("POST", "VelaInfo", "VelaFontSize12");
        TextBlock route = PreviewText("", "VelaTextPrimary", "VelaFontSize12");
        route.Name = "SetupPreviewRoute";
        TextBlock header = PreviewText("", "VelaAccentText", "VelaFontSize12");
        header.Name = "SetupPreviewHeader";
        var lines = new Grid
        {
            RowDefinitions = [with("Auto,Auto")],
            ColumnDefinitions = [with("Auto,Auto,*")],
            ColumnSpacing = 8,
            RowSpacing = 4
        };
        TextBlock second = PreviewText("02", "VelaTextSecondary", "VelaFontSize11");
        Grid.SetRow(second, 1);
        Grid.SetColumn(method, 1);
        Grid.SetColumn(route, 2);
        Grid.SetRow(header, 1);
        Grid.SetColumn(header, 1);
        Grid.SetColumnSpan(header, 2);
        lines.Children.Add(PreviewText("01", "VelaTextSecondary", "VelaFontSize11"));
        lines.Children.Add(method);
        lines.Children.Add(route);
        lines.Children.Add(second);
        lines.Children.Add(header);
        var console = new Border
        {
            Padding = new Thickness(12, 9),
            CornerRadius = new CornerRadius(5),
            BorderThickness = new Thickness(1),
            Child = lines
        };
        console[!Border.BackgroundProperty] = new DynamicResourceExtension("VelaBgPage");
        console[!Border.BorderBrushProperty] = new DynamicResourceExtension("VelaBorderSecondary");

        void Refresh()
        {
            var protocol = (ChatProtocol)protocols.SelectedIndex;
            bool example = string.IsNullOrWhiteSpace(address.Text);
            string? root = example ? (protocol == ChatProtocol.AnthropicMessages ? "https://api.example.com" : "https://api.example.com/v1") : address.Text?.Trim();
            (string? txtRoute, string txtHeader) = LocalRequestPreview.Format(root, protocol, !string.IsNullOrWhiteSpace(key.Text));
            status.Text = _loc[example ? "SetupPreviewExample" : "SetupPreviewLocal"];
            route.Text = txtRoute ?? _loc["SetupPreviewUnavailable"];
            header.Text = txtHeader;
        }

        void InputChanged(object? sender, AvaloniaPropertyChangedEventArgs change)
        {
            if (change.Property == TextBox.TextProperty) Refresh();
        }
        address.PropertyChanged += InputChanged;
        key.PropertyChanged += InputChanged;
        protocols.SelectionChanged += (_, _) => Refresh();
        Refresh();
        return new StackPanel
        {
            Name = "SetupRequestPreview",
            Spacing = 6,
            Children = { heading, console }
        };
    }

    private static TextBlock PreviewText(string text, string color, string size, bool mono = true)
    {
        var block = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap };
        block[!TextBlock.FontFamilyProperty] = new DynamicResourceExtension(mono ? "VelaUiMonoFont" : "VelaUiFont");
        block[!TextBlock.FontSizeProperty] = new DynamicResourceExtension(size);
        block[!TextBlock.ForegroundProperty] = new DynamicResourceExtension(color);
        return block;
    }
}
