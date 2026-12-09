using System;
using System.Linq;

namespace Gestaobim.Render.Core;

/// <summary>
/// Os modelos de imagem redesenham o quadro inteiro mesmo quando a edicao e de um objeto so: o ceu, a rua e o resto do predio voltam
/// levemente diferentes. A composicao devolve o render anterior fora da mascara e so aceita a imagem nova dentro dela, com uma borda
/// suave para nao aparecer a costura.
/// </summary>
public static class EditComposite
{
    /// <summary>
    /// Mistura <paramref name="edited"/> sobre <paramref name="before"/> pela <paramref name="mask"/> (Gray8, branco = objeto).
    /// A imagem editada e a mascara sao redimensionadas para o tamanho de <paramref name="before"/>. A mascara cresce
    /// <paramref name="growPixels"/> e a borda e suavizada no mesmo raio (0 = automatico, ~0,3% do lado maior).
    /// </summary>
    public static RawImage Compose(RawImage before, RawImage edited, RawImage mask, int growPixels = 0)
    {
        if (before.Kind != PngKind.Rgb8 || edited.Kind != PngKind.Rgb8) throw new ArgumentException("As imagens precisam ser RGB de 8 bits.");
        if (mask.Kind != PngKind.Gray8) throw new ArgumentException("A máscara precisa ser em tons de cinza de 8 bits.");
        int w = before.Width, h = before.Height;
        var after = Resize(edited, w, h);
        var alpha = Alpha(mask, w, h, growPixels);

        var output = new byte[w * h * 3];
        for (var i = 0; i < w * h; i++)
        {
            var a = alpha[i];
            for (var c = 0; c < 3; c++)
            {
                var k = i * 3 + c;
                output[k] = a switch
                {
                    0 => before.Data[k],
                    255 => after.Data[k],
                    _ => (byte)((after.Data[k] * a + before.Data[k] * (255 - a) + 127) / 255),
                };
            }
        }
        return new RawImage(w, h, PngKind.Rgb8, output);
    }

    /// <summary>Peso da edicao por pixel (0 = render anterior, 255 = imagem editada), no tamanho pedido.</summary>
    public static byte[] Alpha(RawImage mask, int width, int height, int growPixels = 0)
    {
        var hard = EditCheck.ResizeNearest(mask, width, height);
        var radius = growPixels > 0 ? growPixels : Radius(width, height);
        return Feather(Grow(hard.Data, width, height, radius), width, height, radius);
    }

    /// <summary>
    /// A area que a composicao pode tocar (mascara mais a borda suave), como mascara Gray8. Serve para a conferencia: fora dela a imagem
    /// e o render anterior, pixel a pixel.
    /// </summary>
    public static RawImage Footprint(RawImage mask, int width, int height, int growPixels = 0)
    {
        var alpha = Alpha(mask, width, height, growPixels);
        return new RawImage(width, height, PngKind.Gray8, alpha.Select(a => a > 0 ? (byte)255 : (byte)0).ToArray());
    }

    private static int Radius(int width, int height) => Math.Max(2, (int)Math.Round(Math.Max(width, height) * 0.003));

    /// <summary>Dilata a mascara binaria (quadrado de lado 2r+1), em duas passadas separaveis.</summary>
    internal static byte[] Grow(byte[] mask, int w, int h, int r)
    {
        var rows = new byte[w * h];
        for (var y = 0; y < h; y++)
        {
            var count = 0;
            var line = y * w;
            for (var x = 0; x < Math.Min(r, w); x++) if (mask[line + x] > 127) count++;
            for (var x = 0; x < w; x++)
            {
                var add = x + r;
                if (add < w && mask[line + add] > 127) count++;
                var drop = x - r - 1;
                if (drop >= 0 && mask[line + drop] > 127) count--;
                rows[line + x] = count > 0 ? (byte)255 : (byte)0;
            }
        }
        var grown = new byte[w * h];
        for (var x = 0; x < w; x++)
        {
            var count = 0;
            for (var y = 0; y < Math.Min(r, h); y++) if (rows[y * w + x] != 0) count++;
            for (var y = 0; y < h; y++)
            {
                var add = y + r;
                if (add < h && rows[add * w + x] != 0) count++;
                var drop = y - r - 1;
                if (drop >= 0 && rows[drop * w + x] != 0) count--;
                grown[y * w + x] = count > 0 ? (byte)255 : (byte)0;
            }
        }
        return grown;
    }

    /// <summary>Desfoque de caixa separavel: a borda da mascara vira uma rampa de 0 a 255.</summary>
    internal static byte[] Feather(byte[] mask, int w, int h, int r)
    {
        var size = 2 * r + 1;
        var rows = new int[w * h];
        for (var y = 0; y < h; y++)
        {
            var line = y * w;
            var sum = 0;
            for (var x = -r; x <= r; x++) sum += mask[line + Math.Clamp(x, 0, w - 1)];
            for (var x = 0; x < w; x++)
            {
                rows[line + x] = sum;
                sum += mask[line + Math.Min(w - 1, x + r + 1)] - mask[line + Math.Max(0, x - r)];
            }
        }
        var result = new byte[w * h];
        for (var x = 0; x < w; x++)
        {
            var sum = 0;
            for (var y = -r; y <= r; y++) sum += rows[Math.Clamp(y, 0, h - 1) * w + x];
            for (var y = 0; y < h; y++)
            {
                result[y * w + x] = (byte)Math.Clamp((sum + size * size / 2) / (size * size), 0, 255);
                sum += rows[Math.Min(h - 1, y + r + 1) * w + x] - rows[Math.Max(0, y - r) * w + x];
            }
        }
        return result;
    }

    /// <summary>Redimensiona RGB com interpolacao bilinear (a imagem da IA pode voltar em outra resolucao que a do render anterior).</summary>
    internal static RawImage Resize(RawImage source, int width, int height)
    {
        if (source.Width == width && source.Height == height) return source;
        var data = new byte[width * height * 3];
        for (var y = 0; y < height; y++)
        {
            var fy = Math.Clamp((y + 0.5) * source.Height / height - 0.5, 0, source.Height - 1);
            int y0 = (int)fy, y1 = Math.Min(source.Height - 1, y0 + 1);
            var ty = fy - y0;
            for (var x = 0; x < width; x++)
            {
                var fx = Math.Clamp((x + 0.5) * source.Width / width - 0.5, 0, source.Width - 1);
                int x0 = (int)fx, x1 = Math.Min(source.Width - 1, x0 + 1);
                var tx = fx - x0;
                for (var c = 0; c < 3; c++)
                {
                    double p00 = source.Data[(y0 * source.Width + x0) * 3 + c], p10 = source.Data[(y0 * source.Width + x1) * 3 + c];
                    double p01 = source.Data[(y1 * source.Width + x0) * 3 + c], p11 = source.Data[(y1 * source.Width + x1) * 3 + c];
                    var top = p00 + (p10 - p00) * tx;
                    var bottom = p01 + (p11 - p01) * tx;
                    data[(y * width + x) * 3 + c] = (byte)Math.Round(top + (bottom - top) * ty);
                }
            }
        }
        return new RawImage(width, height, PngKind.Rgb8, data);
    }
}
