using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using VelaShell.Plugin.Ai.Configuration;
using IconPath = Avalonia.Controls.Shapes.Path;

namespace VelaShell.Plugin.Ai.Ui;

public sealed partial class ProviderSetupView
{
    private void RefreshEditorHeading(ProviderCatalogEntry entry)
    {
        EditorTitle.Text = _addingKey ? _loc["SetupAddApiKey"] : _newProviderDraft is not null
            ? _loc["AddProvider"] : Existing(entry)?.Name ?? _loc["SetupProviders"];
        EditorIntro.Text = _loc.F("SetupEndpointIntro", EndpointName(entry));
    }

    private Grid BuildFooterLine(ProviderCatalogEntry entry, WrapPanel buttons)
    {
        var caption = new TextBlock { Classes = { "dim" }, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
        TextBlock feedback = _progress;
        var line = new Grid { ColumnDefinitions = [with("*,Auto")], ColumnSpacing = 8 };
        line.Children.Add(caption);
        line.Children.Add(feedback);
        Grid.SetColumn(buttons, 1);
        line.Children.Add(buttons);
        void RefreshCaption()
        {
            if (!ReferenceEquals(feedback, _progress)) return;
            feedback.IsVisible = !string.IsNullOrEmpty(feedback.Text);
            caption.IsVisible = !feedback.IsVisible;
            caption.Text = HasUnsavedInput() ? $"○  {_loc["DiffUnsaved"]}" : $"○  {EndpointName(entry)}";
        }
        feedback.PropertyChanged += (_, change) => { if (change.Property == TextBlock.TextProperty) RefreshCaption(); };
        _keyBox.TextChanged += (_, _) => RefreshCaption();
        if (!_addingKey)
        {
            _nameBox.TextChanged += (_, _) => RefreshCaption();
            _baseUrlBox.TextChanged += (_, _) => RefreshCaption();
            _protocolCombo.SelectionChanged += (_, _) => RefreshCaption();
        }
        RefreshCaption();
        // Long translated actions and feedback must still be readable in a compact editor.
        line.SizeChanged += (_, e) =>
        {
            bool stacked = e.NewSize.Width < 460;
            if (stacked == (Grid.GetRow(buttons) == 1)) return;
            line.RowDefinitions = [with(stacked ? "Auto,Auto" : "Auto")];
            line.ColumnDefinitions = [with(stacked ? "*" : "*,Auto")];
            line.RowSpacing = stacked ? 4 : 0;
            Grid.SetRow(buttons, stacked ? 1 : 0);
            Grid.SetColumn(buttons, stacked ? 0 : 1);
        };
        return line;
    }

    private static Grid ArrangeCards(Border endpoint, Border credentials)
    {
        var cards = new Grid
        {
            Name = "SetupConnectionCards",
            ColumnDefinitions = [with("*")],
            RowDefinitions = [with("Auto,Auto")],
            ColumnSpacing = 12,
            RowSpacing = 12
        };
        Grid.SetRow(credentials, 1);
        cards.Children.Add(endpoint);
        cards.Children.Add(credentials);
        cards.SizeChanged += (_, e) =>
        {
            bool stacked = e.NewSize.Width < 600;
            if (stacked == (Grid.GetRow(credentials) == 1)) return;
            cards.ColumnDefinitions = [with(stacked ? "*" : "1.12*,*")];
            cards.RowDefinitions = [with(stacked ? "Auto,Auto" : "Auto")];
            Grid.SetColumn(credentials, stacked ? 0 : 1);
            Grid.SetRow(credentials, stacked ? 1 : 0);
        };
        return cards;
    }

    private static Border FormCard(string name, string icon, string title, string tag, params Control[] inputs)
    {
        TextBlock tagText = PreviewText(tag, "VelaTextSecondary", "VelaFontSize11");
        var badge = new Border { Classes = { "setup-tag" }, VerticalAlignment = VerticalAlignment.Center, Child = tagText };
        var fields = new StackPanel { Children = { SectionHeading(icon, title, badge) } };
        foreach (Control input in inputs) fields.Children.Add(input);
        return new Border { Name = name, Classes = { "section" }, Child = fields };
    }

    private static Grid SectionHeading(string icon, string title, Control suffix)
    {
        var path = new IconPath { Width = 24, Height = 24, StrokeThickness = 2, StrokeLineCap = PenLineCap.Round, StrokeJoin = PenLineJoin.Round };
        path[!IconPath.DataProperty] = new DynamicResourceExtension(icon);
        path[!Shape.StrokeProperty] = new DynamicResourceExtension("VelaAccent");
        var label = new TextBlock { Text = title, Classes = { "sectionLabel" }, TextWrapping = TextWrapping.Wrap };
        var heading = new Grid { ColumnDefinitions = [with("Auto,*,Auto")], ColumnSpacing = 8 };
        heading.Children.Add(new Viewbox { Width = 16, Height = 16, Child = path });
        Grid.SetColumn(label, 1);
        Grid.SetColumn(suffix, 2);
        heading.Children.Add(label);
        heading.Children.Add(suffix);
        return heading;
    }
}
