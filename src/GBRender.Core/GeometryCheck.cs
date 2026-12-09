using System;

namespace Gestaobim.Render.Core;

/// <summary>Quanto o render devolvido respeitou os contornos do modelo (0 = nada, 1 = todos no lugar).</summary>
public sealed record GeometryCheckResult(double Score, double EdgeHits, double Chance)
{
    public GeometryVerdict Verdict => Score >= GeometryCheck.GoodScore ? GeometryVerdict.Good : Score >= GeometryCheck.PartialScore ? GeometryVerdict.Partial : GeometryVerdict.Poor;
}

public enum GeometryVerdict { Good, Partial, Poor }

/// <summary>
/// Confere se a IA manteve a geometria: as bordas fortes do render tem de cair sobre os contornos do guia. A comparacao desconta o
/// acaso (um render cheio de textura acerta contornos por sorte), entao uma imagem deslocada ou reinventada fica perto de zero.
/// </summary>
public static class GeometryCheck
{
    public const double GoodScore = 0.55;
    public const double PartialScore = 0.35;

    /// <param name="edges">Contornos do guia (<see cref="Layers.EdgeMask"/>), do tamanho <paramref name="width"/> x <paramref name="height"/>.</param>
    /// <param name="render">O render, ja redimensionado para o mesmo tamanho (<see cref="EditCheck.ResizeNearest"/>).</param>
    public static GeometryCheckResult? Evaluate(bool[] edges, int width, int height, RawImage render, int tolerance = 2)
    {
        if (render.Kind != PngKind.Rgb8 || render.Width != width || render.Height != height || edges.Length != width * height) return null;
        if (width < 16 || height < 16) return null;

        // Luminancia e gradiente (Sobel) do render.
        var lum = new int[width * height];
        for (var i = 0; i < lum.Length; i++)
            lum[i] = (render.Data[i * 3] * 77 + render.Data[i * 3 + 1] * 150 + render.Data[i * 3 + 2] * 29) >> 8;
        var magnitude = new int[width * height];
        var histogram = new long[2048];
        long counted = 0;
        for (var y = 1; y < height - 1; y++)
            for (var x = 1; x < width - 1; x++)
            {
                int L(int dx, int dy) => lum[(y + dy) * width + x + dx];
                var gx = -L(-1, -1) - 2 * L(-1, 0) - L(-1, 1) + L(1, -1) + 2 * L(1, 0) + L(1, 1);
                var gy = -L(-1, -1) - 2 * L(0, -1) - L(1, -1) + L(-1, 1) + 2 * L(0, 1) + L(1, 1);
                var m = Math.Min(2047, (int)Math.Sqrt(gx * gx + gy * gy));
                magnitude[y * width + x] = m;
                histogram[m]++;
                counted++;
            }

        // Os contornos do guia que interessam (longe da moldura, onde o Sobel nao enxerga).
        long guideEdges = 0;
        for (var y = tolerance + 1; y < height - tolerance - 1; y++)
            for (var x = tolerance + 1; x < width - tolerance - 1; x++)
                if (edges[y * width + x]) guideEdges++;
        if (guideEdges < 50 || counted == 0) return null;

        // As bordas do render: a mesma fracao de pixels que o guia tem de contorno (com folga), pelas maiores magnitudes.
        var density = Math.Clamp(guideEdges / (double)counted * 1.5, 0.04, 0.25);
        var wanted = (long)(counted * density);
        var threshold = 2047;
        long above = 0;
        while (threshold > 1 && above + histogram[threshold] < wanted) above += histogram[threshold--];
        threshold = Math.Max(threshold, 24);   // gradiente fraco demais e ruido de compressao, nao borda

        // Borda do render engordada pela tolerancia (deslocamento de 1 a 2 px ainda conta como "no lugar").
        var rowDilated = new bool[width * height];
        for (var y = 0; y < height; y++)
        {
            // Varredura nos dois sentidos: marca todo pixel a ate "tolerance" de uma borda na mesma linha.
            var last = int.MinValue / 2;
            for (var x = 0; x < width; x++)
            {
                if (magnitude[y * width + x] >= threshold) last = x;
                if (x - last <= tolerance) rowDilated[y * width + x] = true;
            }
            last = int.MaxValue / 2;
            for (var x = width - 1; x >= 0; x--)
            {
                if (magnitude[y * width + x] >= threshold) last = x;
                if (last - x <= tolerance) rowDilated[y * width + x] = true;
            }
        }
        var dilated = new bool[width * height];
        for (var x = 0; x < width; x++)
        {
            var last = int.MinValue / 2;
            for (var y = 0; y < height; y++)
            {
                if (rowDilated[y * width + x]) last = y;
                if (y - last <= tolerance) dilated[y * width + x] = true;
            }
            last = int.MaxValue / 2;
            for (var y = height - 1; y >= 0; y--)
            {
                if (rowDilated[y * width + x]) last = y;
                if (last - y <= tolerance) dilated[y * width + x] = true;
            }
        }

        long hits = 0, area = 0, inner = 0;
        for (var y = tolerance + 1; y < height - tolerance - 1; y++)
            for (var x = tolerance + 1; x < width - tolerance - 1; x++)
            {
                var i = y * width + x;
                inner++;
                if (dilated[i]) area++;
                if (edges[i] && dilated[i]) hits++;
            }
        var hitRate = hits / (double)guideEdges;
        var chance = area / (double)Math.Max(1, inner);
        var score = chance >= 0.999 ? 0 : Math.Clamp((hitRate - chance) / (1 - chance), 0, 1);
        return new GeometryCheckResult(Math.Round(score, 3), Math.Round(hitRate, 3), Math.Round(chance, 3));
    }
}
