using Autodesk.Revit.DB;

namespace Gestaobim.MaterialStudio.Revit;

/// <summary>O que a varredura entrega para a janela.</summary>
public sealed record ScanResult(
    IReadOnlyList<MaterialRow> Rows,
    IReadOnlyList<ElementId> OrphanAssets,
    IReadOnlyList<string> Warnings);

/// <summary>
/// Varre o documento em passos curtos: a janela chama Step pelo RevitDispatcher, atualiza a barra e pode cancelar
/// no meio. Nada aqui abre transacao, entao o projeto nao e alterado pela varredura.
/// </summary>
public sealed class OrganizerScan
{
    private enum Phase { Materials, Types, Instances, Categories, Unused, Assets, Done }

    private readonly Document _doc;
    private readonly List<Material> _materials;
    private readonly HashSet<long> _materialIds;
    private readonly List<ElementId> _types;
    private readonly List<ElementId> _instances;
    private readonly Dictionary<long, MaterialLook> _looks = [];
    private readonly Dictionary<long, MaterialUsage> _usage = [];
    private readonly Dictionary<long, List<long>> _painted = [];
    private readonly List<string> _warnings = [];
    private List<ElementId> _assets = [];
    private HashSet<long> _purgeable = [];
    private Phase _phase = Phase.Materials;
    private int _index;
    private int _done;
    private bool _finished;
    private ScanResult? _result;

    public OrganizerScan(Document doc)
    {
        _doc = doc;
        _materials = new FilteredElementCollector(doc)
            .OfClass(typeof(Material))
            .Cast<Material>()
            .OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        _materialIds = _materials.Select(m => m.Id.Value).ToHashSet();
        try
        {
            _types = new FilteredElementCollector(doc).WhereElementIsElementType().ToElementIds().ToList();
            _instances = new FilteredElementCollector(doc).WhereElementIsNotElementType().ToElementIds().ToList();
        }
        catch (Exception error)
        {
            _types = [];
            _instances = [];
            _warnings.Add($"Não foi possível listar os elementos: {error.Message}");
        }
        Total = _materials.Count + _types.Count + _instances.Count;
    }

    public string PhaseText { get; private set; } = "lendo materiais";
    public int Done => _done;
    public int Total { get; }
    public bool Finished => _finished;
    public bool Canceled { get; set; }
    public ScanResult? Result => _result;

    /// <summary>Roda ate <paramref name="budget"/> itens. Devolve true enquanto ainda falta trabalho.</summary>
    public bool Step(int budget = 400)
    {
        if (_finished) return false;
        var left = Math.Max(1, budget);
        while (left > 0 && !_finished && !Canceled)
        {
            switch (_phase)
            {
                case Phase.Materials:
                    if (_index < _materials.Count)
                    {
                        ReadMaterial(_materials[_index++]);
                        left--;
                    }
                    else
                    {
                        _phase = Phase.Types;
                        _index = 0;
                        PhaseText = "lendo tipos";
                    }
                    break;

                case Phase.Types:
                    if (_index < _types.Count)
                    {
                        var type = _doc.GetElement(_types[_index++]);
                        if (type is not null && type is not PropertySetElement && type is not AppearanceAssetElement) ReadElement(type);
                        else _done++;
                        left--;
                    }
                    else
                    {
                        _phase = Phase.Instances;
                        _index = 0;
                        PhaseText = "lendo elementos";
                    }
                    break;

                case Phase.Instances:
                    if (_index < _instances.Count)
                    {
                        // Elementos internos do Revit (sem categoria) nao levam material de usuario, e ler os parametros de
                        // alguns deles derruba o Revit (AccessViolation em Parameter.StorageType, que o .NET nao deixa capturar).
                        var instance = _doc.GetElement(_instances[_index++]);
                        if (instance is not null && MayUseMaterials(instance)) ReadElement(instance);
                        else _done++;
                        left--;
                    }
                    else
                    {
                        _phase = Phase.Categories;
                        _index = 0;
                        PhaseText = "lendo categorias";
                    }
                    break;

                case Phase.Categories:
                    ReadCategories();
                    _phase = Phase.Unused;
                    PhaseText = "perguntando ao Revit o que está em uso";
                    left = 0;
                    break;

                case Phase.Unused:
                    ReadUnused();
                    _phase = Phase.Assets;
                    PhaseText = "conferindo aparências";
                    left = 0;
                    break;

                case Phase.Assets:
                    ReadAssets();
                    _phase = Phase.Done;
                    left = 0;
                    break;

                default:
                    Build();
                    _finished = true;
                    left = 0;
                    break;
            }
        }
        return !_finished;
    }

    // ------------------------------------------------------------------ leitura

    private void ReadMaterial(Material material)
    {
        _done++;
        try
        {
            _looks[material.Id.Value] = Hygiene.Look(_doc, material);
        }
        catch (Exception error)
        {
            _warnings.Add($"{material.Name}: {error.Message}");
            _looks[material.Id.Value] = new MaterialLook("", "", "", "");
        }
    }

    private static string Label(Element element, string kind)
    {
        var category = element.Category?.Name ?? "sem categoria";
        return kind == "tipo"
            ? $"tipo: {category} / {element.Name}"
            : $"instância: {category} #{element.Id.Value}";
    }

    private void ReadElement(Element? element)
    {
        if (element is null) return;
        _done++;
        var isType = element is ElementType;
        var kind = isType ? "tipo" : "instância";
        var label = Label(element, kind);
        var found = new Dictionary<long, string>();

        void Take(IEnumerable<ElementId> ids, string how)
        {
            foreach (var id in ids)
                if (_materialIds.Contains(id.Value))
                    found[id.Value] = how;
        }

        try { Take(element.GetMaterialIds(false), kind); }
        catch (Exception) { }

        if (!isType)
        {
            try { Take(element.GetMaterialIds(true), "pintura"); }
            catch (Exception) { }
        }

        foreach (var value in ReferencedByParameters(element))
            if (!found.ContainsKey(value))
                found[value] = "parâmetro";

        foreach (var (key, how) in found)
        {
            var text = how switch
            {
                "pintura" => $"pintura: {element.Category?.Name ?? "elemento"} #{element.Id.Value}",
                "parâmetro" => $"parâmetro: {element.Name}",
                _ => label,
            };
            Hygiene.AddUse(_usage, key, how, text, element.Id.Value);
            if (how != "pintura") continue;
            if (!_painted.TryGetValue(key, out var list)) _painted[key] = list = [];
            if (!list.Contains(element.Id.Value)) list.Add(element.Id.Value);
        }
    }

    /// <summary>
    /// Elementos que podem usar material. Ficam de fora os internos (sem categoria ou de categoria interna) e as partes do
    /// proprio material: recursos fisicos/termicos (PropertySetElement) e aparencias. Ler os parametros de um PropertySetElement
    /// derruba o Revit 2025 (AccessViolation em Parameter.StorageType, conferido no projeto Ancila), e o .NET nao deixa capturar.
    /// </summary>
    internal static bool MayUseMaterials(Element element)
    {
        if (element is Material or PropertySetElement or AppearanceAssetElement) return false;
        var category = element.Category;
        if (category is null) return false;
        try { return category.CategoryType != CategoryType.Internal; }
        catch (Exception) { return false; }
    }

    /// <summary>
    /// Ids de material guardados em parametros: GetMaterialIds nao os reporta (parametros de familia, por exemplo). So os parametros
    /// que aparecem nas propriedades (GetOrderedParameters): element.Parameters traz tambem os internos, e ler o tipo de alguns deles
    /// derrubou o Revit 2025 no projeto Ancila.
    /// </summary>
    private List<long> ReferencedByParameters(Element element)
    {
        var found = new List<long>();
        IList<Parameter> parameters;
        try { parameters = element.GetOrderedParameters(); }
        catch (Exception) { return found; }
        foreach (var parameter in parameters)
        {
            try
            {
                if (parameter.StorageType != StorageType.ElementId) continue;
                var value = parameter.AsElementId().Value;
                if (_materialIds.Contains(value)) found.Add(value);
            }
            catch (Exception)
            {
                // Parametro sem valor legivel.
            }
        }
        return found;
    }

    private void ReadCategories()
    {
        foreach (Category category in _doc.Settings.Categories)
        {
            foreach (var current in new[] { category }.Concat(category.SubCategories.Cast<Category>()))
            {
                try
                {
                    var material = current.Material;
                    if (material is null) continue;
                    Hygiene.AddUse(_usage, material.Id.Value, "categoria", $"categoria: {current.Name}", current.Id.Value);
                }
                catch (Exception)
                {
                    // Categoria sem material.
                }
            }
        }
    }

    private void ReadUnused()
    {
        try
        {
            // Os materiais vao como candidatos: o Revit devolve, entre eles, os que o Purge Unused levaria. Passar
            // o conjunto vazio nao e confiavel em todas as versoes (pode devolver nada ou varrer o modelo inteiro).
            var candidates = _materialIds.Select(value => new ElementId(value)).ToHashSet();
            _purgeable = candidates.Count == 0
                ? []
                : _doc.GetUnusedElements(candidates).Select(i => i.Value).ToHashSet();
        }
        catch (Exception error)
        {
            _purgeable = [];
            _warnings.Add($"O Revit não respondeu o que está em uso: {error.Message}");
        }
    }

    private void ReadAssets()
    {
        try
        {
            _assets = new FilteredElementCollector(_doc).OfClass(typeof(AppearanceAssetElement)).ToElementIds().ToList();
        }
        catch (Exception)
        {
            _assets = [];
        }
    }

    private void Build()
    {
        var rows = new List<MaterialRow>(_materials.Count);
        foreach (var material in _materials)
        {
            var key = material.Id.Value;
            var usage = Hygiene.UsageOf(_usage, key);
            var protectedByRevit = usage.Count == 0 && !_purgeable.Contains(key);
            var look = _looks.GetValueOrDefault(key) ?? new MaterialLook("", "", "", "");
            var painted = _painted.TryGetValue(key, out var list) ? list : [];
            rows.Add(new MaterialRow(material, usage, protectedByRevit, look, painted));
        }

        var referencedAssets = new HashSet<long>();
        foreach (var material in _materials)
        {
            var assetId = material.AppearanceAssetId;
            if (ElementIds.IsValid(assetId)) referencedAssets.Add(assetId.Value);
        }
        var orphans = _assets.Where(id => !referencedAssets.Contains(id.Value)).ToList();
        _result = new ScanResult(rows, orphans, _warnings);
    }
}