using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Gestaobim.Cotas.Core;

public sealed record PlanParseResult(IReadOnlyList<Chain> Chains, IReadOnlyList<ChainError> Errors)
{
    public bool HasErrors => Errors.Count > 0;
}

/// <summary>
/// O plano que a IA devolve e so INTENCAO: quais referencias, em que ordem, de que lado. Este validador e a fronteira: tudo que passa
/// daqui refere-se a ids que existem, na direcao certa, e e geometricamente possivel. O que a IA escrever fora do esquema (ou um texto
/// de familia que tente instrui-la) nao muda nada alem de quais cadeias entram no preview.
/// </summary>
public static class PlanValidator
{
    public const double MinSpacingMm = 1.0;

    public static PlanParseResult Parse(string json, ViewSummary view, RuleProfile rules)
    {
        var chains = new List<Chain>();
        var errors = new List<ChainError>();
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(json, documentOptions: new JsonDocumentOptions { AllowTrailingCommas = true });
        }
        catch (JsonException error)
        {
            return new PlanParseResult([], [new ChainError("(plano)", "JSON invalido: " + error.Message)]);
        }
        // O JsonNode so monta o dicionario de um objeto no primeiro acesso: campo repetido ("chains" duas vezes) estoura ai, e nao no
        // Parse. Raiz que nao e objeto (lista, texto) tambem estoura no indexador. Os dois viram erro do plano, nunca excecao.
        JsonArray? array;
        try
        {
            array = (root as JsonObject)?["chains"] as JsonArray;
        }
        catch (ArgumentException)
        {
            return new PlanParseResult([], [new ChainError("(plano)", "O plano tem um campo repetido.")]);
        }
        if (array is null)
            return new PlanParseResult([], [new ChainError("(plano)", "O plano precisa de uma lista \"chains\".")]);

        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        var seenSlots = new HashSet<(string?, Dir, Side, Level)>();
        var index = 0;
        foreach (var item in array)
        {
            index++;
            try
            {
                ParseChain(item, index, view, rules, chains, errors, seenIds, seenSlots);
            }
            catch (ArgumentException)
            {
                errors.Add(new ChainError($"c{index}", "Cadeia com campo repetido."));
            }
        }
        return new PlanParseResult(chains, errors);
    }

    private static void ParseChain(JsonNode? item, int index, ViewSummary view, RuleProfile rules, List<Chain> chains, List<ChainError> errors,
        HashSet<string> seenIds, HashSet<(string?, Dir, Side, Level)> seenSlots)
    {
        var id = (item as JsonObject)?["id"]?.ToString();
        if (string.IsNullOrWhiteSpace(id)) id = $"c{index}";
        var label = id!;
        if (chains.Count >= rules.MaxChains)
        {
            errors.Add(new ChainError(label, $"Acima do limite de {rules.MaxChains} cadeias."));
            return;
        }
        if (item is not JsonObject obj)
        {
            errors.Add(new ChainError(label, "Cadeia mal formada."));
            return;
        }
        if (!seenIds.Add(label))
        {
            errors.Add(new ChainError(label, "Id de cadeia repetido."));
            return;
        }
        if (!TryEnum<Dir>(obj["dir"], out var dir)) { errors.Add(new ChainError(label, "\"dir\" deve ser x ou y.")); return; }
        if (!TryEnum<Side>(obj["side"], out var side)) { errors.Add(new ChainError(label, "\"side\" deve ser top, bottom, left ou right.")); return; }
        if (!TryEnum<Level>(obj["level"], out var level)) { errors.Add(new ChainError(label, "\"level\" deve ser internal, intermediate ou external.")); return; }
        var sideDir = side is Side.Top or Side.Bottom ? Dir.X : Dir.Y;
        if (sideDir != dir) { errors.Add(new ChainError(label, $"Uma cadeia em {dir} nao pode ficar no lado {side}.")); return; }

        var roomId = obj["room"]?.ToString()?.Trim();
        if (string.IsNullOrWhiteSpace(roomId)) roomId = null;
        RoomRef? room = null;
        if (roomId is not null)
        {
            room = view.FindRoom(roomId);
            if (room is null) { errors.Add(new ChainError(label, $"O ambiente \"{roomId}\" nao existe nesta vista.")); return; }
            if (level != Level.Internal) { errors.Add(new ChainError(label, "Cadeia de ambiente e sempre do nivel internal (dentro do ambiente).")); return; }
        }
        if (!seenSlots.Add((roomId, dir, side, level)))
        {
            errors.Add(new ChainError(label, roomId is null ? $"Ja existe uma cadeia {level} em {side}." : $"Ja existe uma cadeia {level} no ambiente {roomId}."));
            return;
        }

        if (obj["refs"] is not JsonArray refArray) { errors.Add(new ChainError(label, "Faltou a lista \"refs\".")); return; }
        var ids = refArray.Select(r => r?.ToString() ?? "").ToList();
        var problem = CheckRefs(ids, dir, view) ?? CheckRoomRefs(ids, room);
        if (problem is not null) { errors.Add(new ChainError(label, problem)); return; }
        chains.Add(new Chain(label, dir, side, level, ids, roomId));
    }

    /// <summary>Cadeia de ambiente so pode usar referencias que delimitam aquele ambiente (senao a linha sairia do ambiente).</summary>
    private static string? CheckRoomRefs(IReadOnlyList<string> ids, RoomRef? room)
    {
        if (room is null) return null;
        var allowed = new HashSet<string>(room.RefIds, StringComparer.Ordinal);
        var outside = ids.FirstOrDefault(id => !allowed.Contains(id));
        return outside is null ? null : $"A referencia \"{outside}\" nao delimita o ambiente \"{room.Name}\".";
    }

    private static string? CheckRefs(IReadOnlyList<string> ids, Dir dir, ViewSummary view)
    {
        if (ids.Count < 2) return "Uma cadeia precisa de pelo menos 2 referencias.";
        if (ids.Distinct(StringComparer.Ordinal).Count() != ids.Count) return "Referencia repetida na cadeia.";
        var refs = new List<RefPoint>();
        foreach (var id in ids)
        {
            var point = view.Find(id);
            if (point is null) return $"A referencia \"{id}\" nao existe nesta vista.";
            if (point.Dir != dir) return $"A referencia \"{id}\" mede em {point.Dir}, nao em {dir}.";
            refs.Add(point);
        }
        var sorted = refs.OrderBy(r => r.Pos).ToList();
        for (var i = 1; i < sorted.Count; i++)
            if (sorted[i].Pos - sorted[i - 1].Pos < MinSpacingMm)
                return $"As referencias \"{sorted[i - 1].Id}\" e \"{sorted[i].Id}\" estao na mesma posicao (cota de comprimento zero).";
        return null;
    }

    private static bool TryEnum<T>(JsonNode? node, out T value) where T : struct, Enum
    {
        value = default;
        var text = node?.ToString();
        return !string.IsNullOrWhiteSpace(text) && Enum.TryParse(text.Trim(), ignoreCase: true, out value) && Enum.IsDefined(value)
               && !int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out _);
    }
}
