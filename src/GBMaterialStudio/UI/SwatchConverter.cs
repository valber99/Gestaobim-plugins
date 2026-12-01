using System.Globalization;
using System.Windows.Data;
using Gestaobim.MaterialStudio.Revit;

namespace Gestaobim.MaterialStudio.UI;

/// <summary>A miniatura do material: a textura quando existe, senao a cor, senao o xadrez de "sem cor".</summary>
public sealed class SwatchConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not MaterialRow row) return Visuals.Checker("#FFFFFF", "#E3E8EA");
        var texture = Visuals.TextureBrush(TexturePaths.Resolve(row.Texture));
        if (texture is not null) return texture;
        return string.IsNullOrEmpty(row.ColorHex)
            ? Visuals.Checker("#FFFFFF", "#E3E8EA")
            : Visuals.ToBrush(row.ColorHex);
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}