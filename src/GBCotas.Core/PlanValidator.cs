using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Gestaobim.Cotas.Core;

/// <summary>
/// <paramref name="Errors"/>: cadeias recusadas (motivo de pedir correcao a IA). <paramref name="Fixes"/>: cadeias aceitas sem alguma
/// referencia invalida (a cadeia continua boa; so se avisa o que saiu).
/// </summary>
public sealed record PlanParseResult(IReadOnlyList<Chain> Chains, IReadOnlyList<ChainError> Errors, IReadOnlyList<ChainError>? Fixes = null)
{
    public IReadOnlyList<ChainError> AllFixes => Fixes ?? [];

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

        var fixes = new List<ChainError>();
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        var seenSlots = new HashSet<(string?, Dir, Side, Level)>();
        var index = 0;
        foreach (var item in array)
        {
            index++;
            try
            {
                ParseChain(item, index, view, rules, chains, errors, fixes, seenIds, seenSlots);
            }
            catch (ArgumentException)
            {
                errors.Add(new ChainError($"c{index}", "Cadeia com campo repetido."));
            }
        }
        return new PlanParseResult(chains, errors, fixes);
    }

    private static void ParseChain(JsonNode? item, int index, ViewSummary view, RuleProfile rules, List<Chain> chains, List<ChainError> errors,
        List<ChainError> fixes, HashSet<string> seenIds, HashSet<(string?, Dir, Side, Level)> seenSlots)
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
        // Uma referencia ruim (id inventado, direcao trocada, repetida) nao derruba a cadeia inteira: sai so ela. A cadeia so e recusada
        // quando sobram menos de 2 referencias boas.
        var (kept, problems) = CleanRefs(ids, dir, view, room);
        if (kept.Count < 2)
        {
            errors.Add(new ChainError(label, problems.Count > 0 ? problems[0] : "Uma cadeia precisa de pelo menos 2 referencias."));
            return;
        }
        foreach (var problem in problems) fixes.Add(new ChainError(label, problem + " (a referencia saiu; o resto da cadeia ficou)"));
        chains.Add(new Chain(label, dir, side, level, kept, roomId));
    }

    /// <summary>As referencias validas da cadeia, na ordem recebida, e o motivo de cada uma que saiu.</summary>
    private static (List<string> Kept, List<string> Problems) CleanRefs(IReadOnlyList<string> ids, Dir dir, ViewSummary view, RoomRef? room)
    {
        var kept = new List<string>();
        var problems = new List<string>();
        var allowed = room is null ? null : new HashSet<string>(room.RefIds, StringComparer.Ordinal);
        var positions = new List<RefPoint>();
        foreach (var id in ids)
        {
            var point = view.Find(id);
            string? problem = point is null ? $"A referencia \"{id}\" nao existe nesta vista."
                : point.Dir != dir ? $"A referencia \"{id}\" mede em {point.Dir}, nao em {dir}."
                : kept.Contains(id, StringComparer.Ordinal) ? $"Referencia repetida na cadeia (\"{id}\")."
                : allowed is not null && !allowed.Contains(id) ? $"A referencia \"{id}\" nao delimita o ambiente \"{room!.Name}\"."
                : positions.FirstOrDefault(p => Math.Abs(p.Pos - point.Pos) < MinSpacingMm) is { } twin
                    ? $"As referencias \"{twin.Id}\" e \"{id}\" estao na mesma posicao (cota de comprimento zero)."
                    : null;
            if (problem is not null) { problems.Add(problem); continue; }
            kept.Add(id);
            positions.Add(point!);
        }
        return (kept, problems);
    }

    private static bool TryEnum<T>(JsonNode? node, out T value) where T : struct, Enum
    {
        value = default;
        var text = node?.ToString();
        return !string.IsNullOrWhiteSpace(text) && Enum.TryParse(text.Trim(), ignoreCase: true, out value) && Enum.IsDefined(value)
               && !int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out _);
    }
}
