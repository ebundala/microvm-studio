using Avalonia;
using Avalonia.Media;

namespace MicroVMStudio.App;

/// <summary>
/// The theme colours from App.axaml, for brushes chosen in code (converters,
/// view models). Looked up for the theme in effect, so text set from code stays
/// readable in light and dark alike.
/// </summary>
public static class ThemeBrushes
{
    public static IBrush Get(string key)
    {
        var app = Application.Current;
        if (app is not null
            && app.TryGetResource(key, app.ActualThemeVariant, out var value)
            && value is IBrush brush)
        {
            return brush;
        }
        return Brushes.Gray;
    }

    public static IBrush Success => Get("Mvm.Success");
    public static IBrush Warning => Get("Mvm.Warning");
    public static IBrush Danger => Get("Mvm.Danger");
    public static IBrush Neutral => Get("Mvm.Neutral");
    public static IBrush TextSecondary => Get("Mvm.TextSecondary");
    public static IBrush TextTertiary => Get("Mvm.TextTertiary");
}
