using System;
using System.Globalization;
using Avalonia.Data.Converters;
using Avalonia.Media;
using MicroVMStudio.Core.Models;

namespace MicroVMStudio.App;

public static class Converters
{
    /// <summary>
    /// Colours the status pill. Deliberately three-way rather than binary:
    /// "moving" states need to read differently from "broken" ones, because the
    /// user's next action differs — wait, versus go look at the logs.
    /// </summary>
    ///
    /// The pill carries white text in both themes, so these are fixed colours,
    /// each at least 4.5:1 against white (WCAG AA for its 11 px label).
    public static readonly IValueConverter StatusBrush =
        new FuncValueConverter<VmStatus, IBrush>(status => status switch
        {
            VmStatus.Running => new SolidColorBrush(Color.FromRgb(0x1A, 0x7F, 0x37)),
            VmStatus.Provisioning or VmStatus.Booting or VmStatus.Stopping
                => new SolidColorBrush(Color.FromRgb(0x9A, 0x67, 0x00)),
            VmStatus.Crashed or VmStatus.CrashLoopBackoff or VmStatus.BootFailed
                => new SolidColorBrush(Color.FromRgb(0xCF, 0x22, 0x2E)),
            _ => new SolidColorBrush(Color.FromRgb(0x57, 0x60, 0x6A)),
        });

    /// Text on the page background, so it follows the theme.
    public static readonly IValueConverter PreflightBrush =
        new FuncValueConverter<bool, IBrush>(ok => ok ? ThemeBrushes.Success : ThemeBrushes.Danger);

    public static readonly IValueConverter PreflightGlyph =
        new FuncValueConverter<bool, string>(ok => ok ? "✓" : "✗");

    public static readonly IValueConverter IsNotNull =
        new FuncValueConverter<object?, bool>(value => value is not null);

    public static readonly IValueConverter IsNullOrEmpty =
        new FuncValueConverter<string?, bool>(string.IsNullOrEmpty);

    public static readonly IValueConverter IsNotNullOrEmpty =
        new FuncValueConverter<string?, bool>(s => !string.IsNullOrEmpty(s));

    public static readonly IValueConverter LogToggleLabel =
        new FuncValueConverter<bool, string>(shown => shown ? "Hide log" : "Show log");
}

/// <summary>Enum values XAML can reference directly; ComboBox needs concrete items.</summary>
public static class EgressEffects
{
    public static EgressEffect Allow => EgressEffect.Allow;
    public static EgressEffect Deny => EgressEffect.Deny;
}

/// <summary>Highlights the left-nav entry matching the current section.</summary>
public sealed class SectionActiveConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is string current && parameter is string section && current == section;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
