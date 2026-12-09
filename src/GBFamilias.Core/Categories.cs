namespace Gestaobim.Familias.Core;

/// <summary>
/// A IA escreve "Veiculo" e "Veiculos", "Iluminacao" e "Iluminação". Aqui as variantes viram uma chave so
/// (sem acento, minuscula, cada palavra no singular) e o rotulo exibido e a forma mais frequente.
/// A chave nao precisa ser uma palavra de verdade, so igual para singular e plural ("torre"/"torres" -> "torr").
/// </summary>
public static class CategoryNormalizer
{
    public static string Key(string? value)
    {
        var k = TextNorm.Fold(value);
        if (k.Length == 0) return k;
        return string.Join(' ', k.Split(' ').Select(SingularKey));
    }

    /// <summary>Palavras que terminam em "s" no singular (ja sem acento): gas, onibus, lapis...</summary>
    private static readonly HashSet<string> Invariant =
    [
        "gas", "mes", "pais", "cais", "tres", "mais", "menos", "simples", "atlas", "pires", "lapis", "tenis",
        "ingles", "portugues", "frances", "japones", "chines", "holandes", "atras", "atraves", "conves",
        "oculos", "pesames", "parabens",
    ];

    /// <summary>
    /// Singular "de chave" de uma palavra ja dobrada. Conservador: na duvida deixa como esta
    /// (duas chaves para a mesma coisa e so um item a mais na arvore; juntar coisas diferentes confunde).
    /// </summary>
    internal static string SingularKey(string w)
    {
        if (w.Length < 3 || Invariant.Contains(w)) return w;
        // plural de palavra invariavel: gases, meses, paises
        if (w.EndsWith("es") && Invariant.Contains(w[..^2])) return w[..^2];
        if (w.EndsWith("ss") || w.EndsWith("us")) return w;                      // onibus, virus, campus
        if (w.EndsWith("oes") || w.EndsWith("aes")) return w[..^3] + "ao";       // portoes, paes -> portao, pao
        if (w.EndsWith("aos")) return w[..^1];                                   // maos -> mao
        if (w.EndsWith("ns")) return w[..^2] + "m";                              // itens, jardins -> item, jardim
        if (w.EndsWith("ais") && w.Length > 4) return w[..^3] + "al";            // metais -> metal
        if (w.EndsWith("eis") && w.Length > 4) return w[..^3] + "el";            // moveis, paineis -> movel, painel
        if (w.EndsWith("ois") && w.Length > 4) return w[..^3] + "ol";            // farois -> farol
        if (w.EndsWith("uis") && w.Length > 4) return w[..^3] + "ul";            // azuis -> azul
        if (w.EndsWith("is")) return w;                                          // lapis, tenis, barris: ambiguo
        if (w.EndsWith('s') && w.Length > 3 && "aeo".Contains(w[^2])) w = w[..^1]; // pias, mesas, armarios, sofas
        // "flor"/"flores", "luz"/"luzes", "torre"/"torres", "base"/"bases": tira o "e" depois de r/z/s nos dois
        if (w.Length > 3 && w.EndsWith('e') && "rzs".Contains(w[^2])) w = w[..^1];
        return w;
    }

    /// <summary>Preenche CategoryKey/Category e SubcategoryKey/Subcategory de todos os registros.</summary>
    public static void Apply(IReadOnlyList<FamilyRecord> records)
    {
        var catLabels = Labels(records.Select(r => r.Category), Key);
        var subLabels = Labels(records.Select(r => r.Subcategory), Key);
        foreach (var r in records)
        {
            var ck = Key(r.Category);
            r.CategoryKey = ck;
            r.Category = ck.Length == 0 ? null : catLabels[ck];
            var sk = Key(r.Subcategory);
            r.SubcategoryKey = sk.Length == 0 ? "" : ck + "|" + sk;
            r.Subcategory = sk.Length == 0 ? null : subLabels[sk];
        }
    }

    /// <summary>chave -> forma mais frequente (empate: a mais curta, que costuma ser a no singular).</summary>
    public static Dictionary<string, string> Labels(IEnumerable<string?> values, Func<string?, string> key)
    {
        return values
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .Select(v => v!.Trim())
            .GroupBy(key)
            .Where(g => g.Key.Length > 0)
            .ToDictionary(
                g => g.Key,
                g => TextNorm.Capitalize(g.GroupBy(x => x).OrderByDescending(x => x.Count()).ThenBy(x => x.Key.Length).First().Key));
    }
}
