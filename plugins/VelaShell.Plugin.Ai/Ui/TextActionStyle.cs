using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Markup.Xaml.MarkupExtensions;

namespace VelaShell.Plugin.Ai.Ui;

internal enum TextActionRole { Secondary, Primary, Danger }

internal static class TextActionStyle
{
    internal static void Apply(Button button, TextActionRole role)
    {
        button[!StyledElement.ThemeProperty] = new DynamicResourceExtension(
            role == TextActionRole.Primary ? "VelaAccentPillButtonTheme" : "VelaOutlineButtonTheme");
        if (role == TextActionRole.Danger) MarkDanger(button);
    }

    internal static void MarkDanger(Button button)
    {
        button[!TemplatedControl.ForegroundProperty] = new DynamicResourceExtension("VelaError");
        button[!TemplatedControl.BorderBrushProperty] = new DynamicResourceExtension("VelaError");
    }
}
