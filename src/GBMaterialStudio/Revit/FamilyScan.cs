using Autodesk.Revit.DB;

namespace Gestaobim.MaterialStudio.Revit;

/// <summary>Um familia carregada no projeto, com o que a varredura achou dentro dela.</summary>
public sealed record FamilyReport(string Name, string Category, int Materials, int Unused, IReadOnlyList<string> UnusedNames)
{
    public string Summary => Unused == 0
        ? $"{Name}: {Materials} material(is), nenhum sem uso"
        : $"{Name}: {Unused} sem uso de {Materials} ({string.Join(", ", UnusedNames.Take(5))})";
}

/// <summary>
/// Abre cada familia carregada no projeto (sem salvar) para contar os materiais sem uso dentro dela. Uma familia
/// por passo: abrir familia e caro, entao a janela mantem a barra viva e cancela entre uma e outra. Nada e alterado:
/// o documento da familia e fechado sem commit.
/// </summary>
public sealed class FamilyScanJob
{
    private readonly Document _doc;
    private readonly List<ElementId> _families;
    private int _index;
    private bool _finished;

    public FamilyScanJob(Document doc, int limit = 150)
    {
        _doc = doc;
        var families = new FilteredElementCollector(doc)
            .OfClass(typeof(Family))
            .Cast<Family>()
            .Where(f => !f.IsInPlace)
            .OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (families.Count > limit)
        {
            Warnings.Add($"Analisando as {limit} primeiras de {families.Count} famílias, para não demorar demais.");
            families = families.Take(limit).ToList();
        }
        _families = families.Select(f => f.Id).ToList();
    }

    public string Phase => _families.Count == 0 ? "nenhuma família carregada" : "abrindo famílias";
    public int Done => _index;
    public int Total => _families.Count;
    public bool Finished => _finished;
    public bool Canceled { get; set; }
    public List<FamilyReport> Reports { get; } = [];
    public List<string> Warnings { get; } = [];

    /// <summary>Analisa a proxima familia. Devolve true enquanto ainda falta alguma.</summary>
    public bool Step()
    {
        if (_finished) return false;
        if (Canceled || _index >= _families.Count)
        {
            _finished = true;
            return false;
        }

        var family = _doc.GetElement(_families[_index++]) as Family;
        if (family is null) return !_finished;

        Document? document = null;
        try
        {
            document = _doc.EditFamily(family);
            if (document is null)
            {
                Warnings.Add($"{family.Name}: o Revit não abriu o documento da família");
                return _index < _families.Count;
            }
            var materials = new FilteredElementCollector(document)
                .OfClass(typeof(Material))
                .Cast<Material>()
                .ToList();
            var byId = materials.ToDictionary(m => m.Id.Value);
            var unused = new List<string>();
            try
            {
                unused = document.GetUnusedElements(new HashSet<ElementId>())
                    .Select(id => byId.TryGetValue(id.Value, out var material) ? material.Name : null)
                    .Where(name => name is not null)
                    .Select(name => name!)
                    .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }
            catch (Exception error)
            {
                Warnings.Add($"{family.Name}: não foi possível conferir o que está sem uso ({error.Message})");
            }
            Reports.Add(new FamilyReport(family.Name, family.FamilyCategory?.Name ?? "", materials.Count, unused.Count, unused));
        }
        catch (Exception error)
        {
            Warnings.Add($"{family.Name}: {error.Message}");
        }
        finally
        {
            try { document?.Close(false); }
            catch (Exception) { }
        }

        return _index < _families.Count;
    }
}