using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Markup.Xaml.MarkupExtensions;

namespace VelaShell.Plugin.Ai.Ui;

internal enum TextActionRole { Secondary, Primary, Danger }

internal static class TextActionStyle
{
    internal static void Apply(Button button, TextActionRole role, bool compact = false)
    {
        string key = (role, compact) switch
        {
            (TextActionRole.Primary, true) => "VelaAccentPillCompactButtonTheme",
            (TextActionRole.Primary, false) => "VelaAccentPillButtonTheme",
            (TextActionRole.Danger, true) => "VelaDangerCompactButtonTheme",
            (TextActionRole.Danger, false) => "VelaDangerButtonTheme",
            (_, true) => "VelaOutlineCompactButtonTheme",
            _ => "VelaOutlineButtonTheme"
        };
        button[!StyledElement.ThemeProperty] = new DynamicResourceExtension(key);
    }

    internal static void MarkDanger(Button button)
    {
        button[!TemplatedControl.ForegroundProperty] = new DynamicResourceExtension("VelaError");
        button[!TemplatedControl.BorderBrushProperty] = new DynamicResourceExtension("VelaError");
    }
}
