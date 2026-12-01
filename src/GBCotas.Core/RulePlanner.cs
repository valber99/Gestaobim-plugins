using System;
using System.Collections.Generic;
using System.Linq;

namespace Gestaobim.Cotas.Core;

/// <summary>
/// Planejador sem IA: monta as tres cadeias classicas de cada fachada a partir das regras do escritorio e, quando pedido, as duas
/// cadeias internas de cada ambiente. Serve de modo offline, de reserva quando a IA falha e de referencia para medir se a IA acrescenta algo.
/// </summary>
public static class RulePlanner
{
    public static IReadOnlyList<Chain> Plan(ViewSummary view, RuleProfile rules)
    {
        var chains = new List<Chain>();
        foreach (var side in rules.FullSides.Concat(rules.ExternalOnlySides).Distinct())
        {
            var full = rules.FullSides.Contains(side);
            var dir = side is Side.Top or Side.Bottom ? Dir.X : Dir.Y;
            var all = view.RefsOf(dir).ToList();
            var facade = all.Where(r => TouchesFacade(r, side, view.Building, rules.FacadeBandMm)).ToList();

            var ends = Extremes(all, rules);
            if (ends is null) continue;
            var (first, last) = ends.Value;

            AddChain(chains, side, Level.External, new List<RefPoint> { first, last }, null);
            if (!full) continue;

            var openings = facade.Where(r => r.Kind == RefKind.Opening).ToList();
            if (openings.Count > 0)
                AddChain(chains, side, Level.Internal, Distinct(new[] { first, last }.Concat(openings)), null);

            var middle = facade.Where(r => r.Kind == RefKind.Axis
                                           || r.Kind == RefKind.InteriorFace
                                           || r.Kind == RefKind.Column
                                           || (rules.UseWallCore && r.Kind == RefKind.WallCore)).ToList();
            if (middle.Count > 0)
                AddChain(chains, side, Level.Intermediate, Distinct(OnePerWall(new[] { first, last }.Concat(middle), side, view.Building)), null);
        }
        return chains;
    }

    /// <summary>
    /// Completa o plano da IA com as regras: so entram as cadeias de fachada cujo slot (lado + direcao + nivel) a IA nao cobriu. As
    /// cadeias de ambiente sao sempre da IA (ou do pedido), porque so ela sabe quais ambientes fazem sentido.
    /// </summary>
    public static IReadOnlyList<Chain> Merge(IReadOnlyList<Chain> ai, ViewSummary view, RuleProfile rules)
    {
        var slots = new HashSet<(Dir, Side, Level)>(ai.Where(c => !c.IsRoom).Select(c => (c.Dir, c.Side, c.Level)));
        var result = ai.ToList();
        foreach (var chain in Plan(view, rules))
            if (slots.Add((chain.Dir, chain.Side, chain.Level))) result.Add(chain);
        return result;
    }

    /// <summary>As duas cadeias internas de cada ambiente: uma em X (junto da parede de baixo) e uma em Y (junto da parede da esquerda).</summary>
    public static IReadOnlyList<Chain> PlanRooms(ViewSummary view, RuleProfile rules, IEnumerable<RoomRef> rooms)
    {
        var chains = new List<Chain>();
        foreach (var room in rooms)
        {
            var refs = room.RefIds.Select(view.Find).Where(r => r is not null).Select(r => r!).ToList();
            foreach (var (dir, side) in new[] { (Dir.X, Side.Bottom), (Dir.Y, Side.Left) })
            {
                var group = refs.Where(r => r.Dir == dir).ToList();
                if (group.Count < 2) continue;
                var first = group.MinBy(r => r.Pos)!;
                var last = group.MaxBy(r => r.Pos)!;
                if (last.Pos - first.Pos < PlanValidator.MinSpacingMm) continue;
                AddChain(chains, side, Level.Internal, new List<RefPoint> { first, last }, room.Id);
            }
        }
        return chains;
    }

    /// <summary>Ambientes citados no pedido do arquiteto ("cote os banheiros por dentro"): casa pelo nome, sem acento e sem maiuscula.</summary>
    public static IReadOnlyList<RoomRef> MatchRooms(ViewSummary view, string? request)
    {
        var text = Text.Normalize(request);
        if (text.Length == 0) return [];
        return view.AllRooms.Where(room =>
        {
            // Qualquer palavra do nome serve (o pedido pode dizer "banheiros" e o ambiente se chamar "Banheiro Social").
            var words = Text.Normalize(room.Name).Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Where(w => w.Length >= 4).ToList();
            return words.Any(w => text.Contains(w, StringComparison.Ordinal));
        }).ToList();
    }

    /// <summary>A referencia encosta na faixa da fachada deste lado?</summary>
    public static bool TouchesFacade(RefPoint point, Side side, Box building, double band) => side switch
    {
        Side.Top => point.PerpMax >= building.MaxY - band,
        Side.Bottom => point.PerpMin <= building.MinY + band,
        Side.Left => point.PerpMin <= building.MinX + band,
        Side.Right => point.PerpMax >= building.MaxX - band,
        _ => false,
    };

    /// <summary>
    /// Uma referencia por parede. As duas faces da mesma parede medem o mesmo vao e so acrescentariam uma cota de 15 cm do lado da
    /// outra; fica a face que esta do lado de fora do predio (a mais proxima da borda da construcao naquela direcao).
    /// </summary>
    private static List<RefPoint> OnePerWall(IEnumerable<RefPoint> refs, Side side, Box building)
    {
        var result = new List<RefPoint>();
        foreach (var group in refs.GroupBy(r => r.IsWallFace && r.ElementId.HasValue ? "w" + r.ElementId.Value : "r" + r.Id))
        {
            var list = group.ToList();
            if (list.Count == 1 || !list[0].IsWallFace) { result.AddRange(list); continue; }
            if (list.Count == 2 && Math.Abs(list[0].Pos - list[1].Pos) < PlanValidator.MinSpacingMm)
            {
                result.Add(list.OrderBy(r => r.Kind == RefKind.WallCore ? 0 : 1).First());
                continue;
            }
            var min = list.MinBy(r => r.Pos)!;
            var max = list.MaxBy(r => r.Pos)!;
            var edge = side is Side.Top or Side.Bottom ? building.MaxX : building.MaxY;
            var near = side is Side.Top or Side.Bottom ? building.MinX : building.MinY;
            result.Add(edge - max.Pos <= min.Pos - near ? max : min);
        }
        return result;
    }

    private static (RefPoint First, RefPoint Last)? Extremes(IReadOnlyList<RefPoint> all, RuleProfile rules)
    {
        var exterior = all.Where(r => r.Kind == RefKind.ExteriorFace || (rules.UseWallCore && r.Kind == RefKind.WallCore)).ToList();
        var pool = exterior.Count >= 2 ? exterior : all.Where(r => r.Kind != RefKind.Opening).ToList();
        if (pool.Count < 2) return null;
        var first = pool.MinBy(r => r.Pos)!;
        var last = pool.MaxBy(r => r.Pos)!;
        return last.Pos - first.Pos < PlanValidator.MinSpacingMm ? null : (first, last);
    }

    /// <summary>Tira referencias na mesma posicao (uma porta encostada no canto repete a face da parede), mantendo a de maior prioridade.</summary>
    private static List<RefPoint> Distinct(IEnumerable<RefPoint> refs)
    {
        var result = new List<RefPoint>();
        foreach (var r in refs.OrderBy(r => Priority(r.Kind)).ThenBy(r => r.Id, StringComparer.Ordinal))
            if (result.All(o => Math.Abs(o.Pos - r.Pos) >= PlanValidator.MinSpacingMm)) result.Add(r);
        return result.OrderBy(r => r.Pos).ToList();
    }

    private static int Priority(RefKind kind) => kind switch
    {
        RefKind.ExteriorFace => 0,
        RefKind.WallCore => 1,
        RefKind.Axis => 2,
        RefKind.Column => 3,
        RefKind.InteriorFace => 4,
        _ => 5,
    };

    private static void AddChain(List<Chain> chains, Side side, Level level, IReadOnlyList<RefPoint> refs, string? room)
    {
        if (refs.Count < 2) return;
        var dir = side is Side.Top or Side.Bottom ? Dir.X : Dir.Y;
        var roomSuffix = room is null ? "" : "-" + room;
        chains.Add(new Chain($"{side.ToString().ToLowerInvariant()}-{level.ToString().ToLowerInvariant()}{roomSuffix}", dir, side, level, refs.Select(r => r.Id).ToList(), room));
    }
}