using System.Globalization;
using System.Windows;
using System.Windows.Data;
using TeamsFast.App.Controls;

namespace TeamsFast.App;

/// <summary>
/// Converts bool / null / string / int to Visibility. ConverterParameter "invert" flips the result.
/// true, non-null, non-empty string, non-zero number → Visible.
/// </summary>
public sealed class VisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var visible = value switch
        {
            null => false,
            bool b => b,
            string s => s.Length > 0,
            int i => i != 0,
            _ => true,
        };
        if (parameter is string p && p.Equals("invert", StringComparison.OrdinalIgnoreCase))
        {
            visible = !visible;
        }

        return visible ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
}

public sealed class PresenceBrushConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        AvatarView.PresenceBrush(value as string);

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
}

public sealed class EnumEqualsConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value?.ToString() == parameter?.ToString();

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is true && parameter is string s ? Enum.Parse(targetType, s) : Binding.DoNothing;
}

public sealed class UnreadCountConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is int n && n > 0 ? (n > 99 ? "99+" : n.ToString(culture)) : string.Empty;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
}

/// <summary>Picks the sidebar row template: a chat row, a section header or a directory person row.</summary>
public sealed class SidebarTemplateSelector : System.Windows.Controls.DataTemplateSelector
{
    public DataTemplate? ChatTemplate { get; set; }

    public DataTemplate? PersonTemplate { get; set; }

    public DataTemplate? HeaderTemplate { get; set; }

    public override DataTemplate? SelectTemplate(object item, DependencyObject container) => item switch
    {
        ViewModels.PersonResultViewModel => PersonTemplate,
        ViewModels.FolderHeaderViewModel => HeaderTemplate,
        _ => ChatTemplate,
    };
}

/// <summary>Picks the sidebar container style: section headers get a non-focusable, non-selectable container.</summary>
public sealed class SidebarItemStyleSelector : System.Windows.Controls.StyleSelector
{
    public Style? ItemStyle { get; set; }

    public Style? HeaderStyle { get; set; }

    public override Style? SelectStyle(object item, DependencyObject container) =>
        item is ViewModels.FolderHeaderViewModel ? HeaderStyle : ItemStyle;
}
