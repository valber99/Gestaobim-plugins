using System;
using System.Collections.Generic;
using System.Linq;

namespace Gestaobim.Cotas.Core;

/// <summary>Eixo de uma parede reta na vista (mm), e se ela delimita algum ambiente.</summary>
public sealed record WallSeg(long Id, double X1, double Y1, double X2, double Y2, bool BoundsRoom = false)
{
    public double Length => Math.Sqrt((X2 - X1) * (X2 - X1) + (Y2 - Y1) * (Y2 - Y1));
    public double MidX => (X1 + X2) / 2;
    public double MidY => (Y1 + Y2) / 2;
}

/// <summary>Paredes da edificacao, a caixa dela e as que ficaram de fora (muros, divisas, paredes soltas no terreno).</summary>
public sealed record BuildingWalls(IReadOnlySet<long> Keep, IReadOnlyList<long> Left, Box Box);

/// <summary>
/// Acha a edificacao numa vista que tambem mostra o terreno. Sem isso, os muros de divisa entram na "caixa do predio" e as cotas
/// externas medem o lote (e as cadeias de fachada perdem os vaos, que ficam longe da borda). A edificacao e o maior grupo de paredes
/// LIGADAS entre si (as pontas se tocam), com peso extra para as que delimitam ambientes; paredes soltas DENTRO da caixa dela tambem
/// contam (um trecho de parede no meio da sala). O resto fica de fora das cadeias de fachada.
/// </summary>
public static class BuildingFinder
{
    /// <summary>Distancia, em mm, entre a ponta de uma parede e o eixo de outra para contar como ligadas (meia parede grossa e folga).</summary>
    public const double JoinToleranceMm = 300;

    public static BuildingWalls Find(IReadOnlyList<WallSeg> walls, double toleranceMm = JoinToleranceMm)
    {
        if (walls.Count == 0) return new BuildingWalls(new HashSet<long>(), [], new Box(0, 0, 0, 0));
        var parent = Enumerable.Range(0, walls.Count).ToArray();
        int Root(int i) { while (parent[i] != i) i = parent[i] = parent[parent[i]]; return i; }
        void Join(int a, int b) { a = Root(a); b = Root(b); if (a != b) parent[b] = a; }

        for (var i = 0; i < walls.Count; i++)
            for (var j = i + 1; j < walls.Count; j++)
                if (Touch(walls[i], walls[j], toleranceMm)) Join(i, j);

        var groups = Enumerable.Range(0, walls.Count).GroupBy(Root).Select(g => g.Select(i => walls[i]).ToList()).ToList();
        // Paredes que delimitam ambiente valem 5x: um muro de divisa comprido nao ganha de uma casa com ambientes.
        var main = groups.MaxBy(g => g.Sum(w => w.Length * (w.BoundsRoom ? 5 : 1)))!;
        var box = BoxOf(main);
        var inside = box.Expand(500);
        var keep = new HashSet<long>(main.Select(w => w.Id));
        foreach (var group in groups.Where(g => !ReferenceEquals(g, main)))
            foreach (var wall in group)
                if (inside.Contains(wall.MidX, wall.MidY)) keep.Add(wall.Id);
        var kept = walls.Where(w => keep.Contains(w.Id)).ToList();
        return new BuildingWalls(keep, walls.Where(w => !keep.Contains(w.Id)).Select(w => w.Id).Distinct().ToList(), BoxOf(kept));
    }

    private static Box BoxOf(IReadOnlyCollection<WallSeg> walls) => new(
        walls.Min(w => Math.Min(w.X1, w.X2)), walls.Min(w => Math.Min(w.Y1, w.Y2)),
        walls.Max(w => Math.Max(w.X1, w.X2)), walls.Max(w => Math.Max(w.Y1, w.Y2)));

    private static bool Touch(WallSeg a, WallSeg b, double tol) =>
        Near(a.X1, a.Y1, b, tol) || Near(a.X2, a.Y2, b, tol) || Near(b.X1, b.Y1, a, tol) || Near(b.X2, b.Y2, a, tol);

    /// <summary>Distancia do ponto ao segmento (eixo da parede) dentro da tolerancia.</summary>
    private static bool Near(double px, double py, WallSeg s, double tol)
    {
        var dx = s.X2 - s.X1;
        var dy = s.Y2 - s.Y1;
        var len2 = dx * dx + dy * dy;
        var t = len2 <= 1e-9 ? 0 : Math.Clamp(((px - s.X1) * dx + (py - s.Y1) * dy) / len2, 0, 1);
        var cx = s.X1 + t * dx - px;
        var cy = s.Y1 + t * dy - py;
        return cx * cx + cy * cy <= tol * tol;
    }
}
