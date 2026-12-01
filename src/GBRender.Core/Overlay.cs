using System;

namespace Gestaobim.Render.Core;

/// <summary>
/// Pinta na pre-visualizacao a area de um objeto do render, usando a mesma mascara que vai para a IA na edicao
/// localizada. Assim o usuario ve, antes de editar, exatamente a regiao que vai mudar.
/// </summary>
public static class Overlay
{
    /// <summary>Devolve uma copia da imagem com a area da mascara tingida da cor dada.</summary>
    public static RawImage Highlight(RawImage image, RawImage mask, byte r, byte g, byte b, double opacity = 0.45)
    {
        if (image.Kind != PngKind.Rgb8) throw new ArgumentException("A pre-visualizacao precisa ser RGB de 8 bits.", nameof(image));
        var area = mask.Width == image.Width && mask.Height == image.Height ? mask : EditCheck.ResizeNearest(mask, image.Width, image.Height);
        var factor = Math.Clamp(opacity, 0, 1);
        var data = (byte[])image.Data.Clone();
        for (var i = 0; i < image.Width * image.Height; i++)
        {
            if (area.Data[i * area.BytesPerPixel] <= 127) continue;
            data[i * 3] = (byte)Math.Round(data[i * 3] * (1 - factor) + r * factor);
            data[i * 3 + 1] = (byte)Math.Round(data[i * 3 + 1] * (1 - factor) + g * factor);
            data[i * 3 + 2] = (byte)Math.Round(data[i * 3 + 2] * (1 - factor) + b * factor);
        }
        return new RawImage(image.Width, image.Height, PngKind.Rgb8, data);
    }
}
