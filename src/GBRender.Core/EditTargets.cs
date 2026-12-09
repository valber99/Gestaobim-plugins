using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;

namespace Gestaobim.Render.Core;

/// <summary>Uma opcao da lista "Editar um objeto do render": todos os elementos visiveis do mesmo tipo, juntos.</summary>
public sealed record EditTarget(string Key, string Category, string Name, string? Material, IReadOnlyList<long> ElementIds, double Coverage)
{
    public int Count => ElementIds.Count;

    /// <summary>Texto da lista: "Paredes — Genérico - 150mm · 25 objetos  (8,2% da imagem)".</summary>
    public string Label(CultureInfo? culture = null)
    {
        culture ??= CultureInfo.CurrentCulture;
        var share = Coverage < 0.001 ? "<0,1%" : Coverage.ToString("P1", culture);
        var count = Count > 1 ? $" · {Count} objetos" : "";
        return $"{Name}{count}  ({share} da imagem)";
    }
}

public static class EditTargets
{
    /// <summary>Menos que isso da imagem (0,05%) e um objeto escondido ou de poucos pixels: a mascara nao serve para editar.</summary>
    public const double MinCoverage = 0.0005;

    /// <summary>
    /// Junta os objetos do manifesto por categoria, tipo e material (antes saia uma linha "Paredes — Genérico - 150mm" por parede,
    /// todas iguais) e tira os que quase nao aparecem. Mudar o material de um tipo e o pedido comum; a mascara cobre todos os elementos.
    /// </summary>
    public static IReadOnlyList<EditTarget> Build(JsonObject manifest, double minCoverage = MinCoverage)
    {
        var groups = new Dictionary<string, (string Category, string Name, string? Material, List<long> Ids, double Coverage)>(StringComparer.Ordinal);
        foreach (var o in (manifest["scene_objects"] as JsonArray)?.OfType<JsonObject>() ?? Enumerable.Empty<JsonObject>())
        {
            var category = o["category"]?.ToString() ?? "";
            var name = o["family_type"]?.ToString();
            if (string.IsNullOrWhiteSpace(name)) name = category.Length > 0 ? category : "Objeto";
            var material = o["material"]?.ToString();
            var ids = Ids(o);
            if (ids.Count == 0) continue;
            var key = $"{category}\u001f{name}\u001f{material}";
            var coverage = Number(o["coverage"]);
            if (groups.TryGetValue(key, out var g))
            {
                g.Ids.AddRange(ids);
                groups[key] = g with { Coverage = g.Coverage + coverage };
            }
            else groups[key] = (category, name!, string.IsNullOrWhiteSpace(material) ? null : material, ids, coverage);
        }

        var list = groups
            .Where(kv => kv.Value.Coverage >= minCoverage)
            .OrderByDescending(kv => kv.Value.Coverage)
            .Select(kv => new EditTarget("type:" + kv.Key, kv.Value.Category, kv.Value.Name, kv.Value.Material,
                kv.Value.Ids.Distinct().OrderBy(id => id).ToList(), Math.Round(kv.Value.Coverage, 4)))
            .ToList();

        // Dois grupos com o mesmo nome (mesmo tipo, materiais diferentes): o material diferencia na lista.
        var repeated = list.GroupBy(t => t.Name).Where(g => g.Count() > 1).SelectMany(g => g).ToHashSet();
        return list.Select(t => repeated.Contains(t) && t.Material is { } m ? t with { Name = $"{t.Name} ({m})" } : t).ToList();
    }

    /// <summary>A cobertura pode chegar como double, int ou texto de um manifesto editado a mao: o que nao for numero vale 0.</summary>
    private static double Number(JsonNode? node)
    {
        if (node is not JsonValue v) return 0;
        if (v.TryGetValue<double>(out var d)) return double.IsFinite(d) ? d : 0;
        if (v.TryGetValue<int>(out var i)) return i;
        if (v.TryGetValue<long>(out var l)) return l;
        if (v.TryGetValue<decimal>(out var m)) return (double)m;
        return 0;
    }

    private static List<long> Ids(JsonObject o)
    {
        if (o["element_ids"] is JsonArray many)
            return many.Select(n => n is JsonValue v && v.TryGetValue<long>(out var id) ? id : 0).Where(id => id != 0).ToList();
        var id = o["id"]?.ToString();
        return id is not null && id.StartsWith("elem_", StringComparison.Ordinal) && long.TryParse(id.AsSpan(5), out var value)
            ? [value]
            : [];
    }
}
