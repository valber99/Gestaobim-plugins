using System;
using System.Collections.Generic;
using System.Linq;

namespace Gestaobim.Layout.Core;

/// <summary>
/// Regras geometricas puras compartilhadas pela previa (WPF) e pela execucao no Revit,
/// para que as duas leiam rotacao, tamanho efetivo e ponto interno dos ambientes do mesmo jeito.
/// </summary>
public static class PlanGeometry
{
    /// <summary>Normaliza um angulo em graus para 0..359 (aceita negativos, ex.: -90 vira 270).</summary>
    public static int NormalizeDegrees(int deg) => ((deg % 360) + 360) % 360;

    /// <summary>True quando a rotacao troca largura e profundidade (90 ou 270 graus, inclusive -90).</summary>
    public static bool IsQuarterTurn(int deg) => NormalizeDegrees(deg) % 180 == 90;

    /// <summary>Largura x profundidade ocupadas em planta (eixos X/Y) depois da rotacao.</summary>
    public static (double Width, double Depth) EffectiveSize(double widthMm, double depthMm, int rotationDeg) =>
        IsQuarterTurn(rotationDeg) ? (depthMm, widthMm) : (widthMm, depthMm);

    /// <summary>
    /// Ponto garantidamente dentro do ambiente (para criar o Room no Revit e posicionar o rotulo na previa).
    /// Em ambientes em L o centro da caixa envolvente pode cair fora; aqui ele e trocado pelo meio do maior
    /// trecho interno da linha horizontal que passa pelo centro.
    /// </summary>
    public static Point2D InteriorPoint(CompiledRoom room)
    {
        var poly = room.Polygon;
        if (poly is null || poly.Count < 3)
            return new Point2D(room.X + room.Width * 0.5, room.Y + room.Height * 0.5);

        var minX = poly.Min(p => p.X);
        var maxX = poly.Max(p => p.X);
        var minY = poly.Min(p => p.Y);
        var maxY = poly.Max(p => p.Y);
        var center = new Point2D((minX + maxX) * 0.5, (minY + maxY) * 0.5);
        if (Contains(poly, center)) return center;

        // Varre algumas linhas horizontais e pega o meio do maior trecho interno.
        Point2D? best = null;
        var bestLen = 0.0;
        for (var k = 1; k <= 9; k++)
        {
            var y = minY + (maxY - minY) * (k / 10.0);
            var xs = new List<double>();
            for (var i = 0; i < poly.Count; i++)
            {
                var a = poly[i];
                var b = poly[(i + 1) % poly.Count];
                if ((a.Y <= y && b.Y > y) || (b.Y <= y && a.Y > y))
                    xs.Add(a.X + (y - a.Y) * (b.X - a.X) / (b.Y - a.Y));
            }
            xs.Sort();
            for (var i = 0; i + 1 < xs.Count; i += 2)
            {
                var len = xs[i + 1] - xs[i];
                if (len > bestLen)
                {
                    bestLen = len;
                    best = new Point2D((xs[i] + xs[i + 1]) * 0.5, y);
                }
            }
        }
        return best ?? center;
    }

    /// <summary>Teste par/impar de ponto dentro de poligono.</summary>
    public static bool Contains(IReadOnlyList<Point2D> poly, Point2D p)
    {
        var inside = false;
        for (int i = 0, j = poly.Count - 1; i < poly.Count; j = i++)
        {
            var a = poly[i];
            var b = poly[j];
            if ((a.Y > p.Y) != (b.Y > p.Y)
                && p.X < (b.X - a.X) * (p.Y - a.Y) / (b.Y - a.Y) + a.X)
                inside = !inside;
        }
        return inside;
    }

    /// <summary>
    /// True quando a parede nova (A-B) esta praticamente em cima de uma parede existente (C-D): paralelas,
    /// a menos de <paramref name="toleranceMm"/> uma da outra e com pelo menos <paramref name="minOverlapRatio"/>
    /// do comprimento da nova coberto pela existente. Evita duplicar paredes ao aplicar um estudo sobre o projeto capturado.
    /// </summary>
    public static bool IsCoveredBy(Point2D a, Point2D b, Point2D c, Point2D d, double toleranceMm = 60, double minOverlapRatio = 0.9)
    {
        var dx = b.X - a.X;
        var dy = b.Y - a.Y;
        var len = Math.Sqrt(dx * dx + dy * dy);
        var ex = d.X - c.X;
        var ey = d.Y - c.Y;
        var lenE = Math.Sqrt(ex * ex + ey * ey);
        if (len < 1 || lenE < 1) return false;

        // Paralelas (ate ~2 graus)
        var sin = Math.Abs(dx * ey - dy * ex) / (len * lenE);
        if (sin > 0.035) return false;

        // Distancia dos extremos da nova a reta da existente
        double DistToLine(Point2D p) => Math.Abs((p.X - c.X) * ey - (p.Y - c.Y) * ex) / lenE;
        if (DistToLine(a) > toleranceMm || DistToLine(b) > toleranceMm) return false;

        // Sobreposicao medida ao longo da nova parede
        var ux = dx / len;
        var uy = dy / len;
        var tc = (c.X - a.X) * ux + (c.Y - a.Y) * uy;
        var td = (d.X - a.X) * ux + (d.Y - a.Y) * uy;
        var lo = Math.Max(0, Math.Min(tc, td));
        var hi = Math.Min(len, Math.Max(tc, td));
        return hi - lo >= len * minOverlapRatio;
    }

    /// <summary>
    /// Le o ElementId do Revit de um id rastreavel do .arch (ex.: <c>w_rvt_123</c>, <c>w_rvt_123_1</c>, <c>op_rvt_77</c>).
    /// Devolve null se o id nao tiver o prefixo ou o numero.
    /// </summary>
    public static long? TryParseTrackedId(string? id, string prefix)
    {
        if (string.IsNullOrWhiteSpace(id) || !id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return null;
        var rest = id[prefix.Length..];
        var end = 0;
        while (end < rest.Length && char.IsAsciiDigit(rest[end])) end++;
        return end > 0 && long.TryParse(rest[..end], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : null;
    }
}
