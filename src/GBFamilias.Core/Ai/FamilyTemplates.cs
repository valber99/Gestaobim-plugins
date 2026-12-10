namespace Gestaobim.Familias.Core.Ai;

/// <summary>
/// Os templates de familia (.rft) que servem a cada categoria. O nome do arquivo muda com o idioma do conteudo do Revit, entao
/// cada categoria tem uma lista de nomes (portugues, ingles, espanhol); vale o primeiro que existir nas pastas procuradas.
/// </summary>
public static class FamilyTemplates
{
    private static readonly string[] Generic =
        ["Modelo genérico métrico.rft", "Metric Generic Model.rft", "Generic Model.rft"];

    public static IReadOnlyList<string> Candidates(string kind) => kind switch
    {
        "furniture" => ["Mobiliário métrico.rft", "Metric Furniture.rft", "Mobiliario métrico.rft", "Furniture.rft", .. Generic],
        // O template de gabinete traz planos e cotas proprios, com a origem fora do centro: o generico (com a categoria trocada) e mais previsivel.
        "casework" => [.. Generic, "Componentes de gabinete métricos.rft", "Metric Casework.rft", "Casework.rft"],
        "plumbing" => ["Conexão hidráulica métrica.rft", "Metric Plumbing Fixture.rft", "Aparato sanitario métrico.rft", "Plumbing Fixture.rft", .. Generic],
        "equipment" => ["Equipamento especializado métrico.rft", "Metric Specialty Equipment.rft", "Equipo especializado métrico.rft", "Specialty Equipment.rft", .. Generic],
        "lighting" => ["Luminárias métricas.rft", "Metric Lighting Fixture.rft", "Luminaria métrica.rft", "Lighting Fixture.rft", .. Generic],
        "door" => ["Porta métrica.rft", "Metric Door.rft", "Puerta métrica.rft", "Door.rft"],
        "window" => ["Janela métrica.rft", "Metric Window.rft", "Ventana métrica.rft", "Window.rft"],
        "detail" => ["Item de detalhe métrico.rft", "Metric Detail Item.rft", "Elemento de detalle métrico.rft", "Detail Item.rft"],
        "annotation" => ["Anotação genérica métrica.rft", "Metric Generic Annotation.rft", "Anotación genérica métrica.rft", "Generic Annotation.rft"],
        _ => Generic,
    };

    /// <summary>Procura o template nas pastas (e subpastas) informadas. Devolve o caminho ou null.</summary>
    public static string? Find(string kind, IEnumerable<string?> roots)
    {
        var folders = roots.Where(r => !string.IsNullOrWhiteSpace(r) && Directory.Exists(r)).Select(r => r!).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (folders.Count == 0) return null;
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var folder in folders)
        {
            IEnumerable<string> found;
            try { found = Directory.EnumerateFiles(folder, "*.rft", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, MaxRecursionDepth = 4 }).ToList(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { continue; }
            foreach (var file in found) files.TryAdd(Key(Path.GetFileName(file)), file);
        }
        foreach (var candidate in Candidates(kind))
            if (files.TryGetValue(Key(candidate), out var path)) return path;
        return null;
    }

    /// <summary>Compara nomes sem acentos nem maiusculas (o mesmo arquivo aparece com acento composto ou decomposto).</summary>
    private static string Key(string name)
    {
        var decomposed = name.Normalize(System.Text.NormalizationForm.FormD);
        return new string(decomposed.Where(c => System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.NonSpacingMark).ToArray()).ToLowerInvariant();
    }

    /// <summary>Nome padronizado do arquivo: GB_Mobiliario_Mesa de Jantar.rfa.</summary>
    public static string FileName(FamilySpec spec)
    {
        var category = Key(spec.Kind.Label.Split('(')[0].Trim());
        category = string.Concat(category.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(w => char.ToUpperInvariant(w[0]) + w[1..]));
        return $"GB_{category}_{FamilySpecParser.CleanFileName(spec.Name)}.rfa";
    }
}
