using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Visual;
using Gestaobim.MaterialStudio.Core;

namespace Gestaobim.MaterialStudio.Revit;

/// <summary>Uma referencia que mantem o material em uso, para a janela poder dizer onde ele esta.</summary>
public sealed record UsageRef(string Kind, string Label, long ElementId);

/// <summary>O que a varredura achou para um material: o total de usos e uma amostra deles.</summary>
public sealed record MaterialUsage(int Count, IReadOnlyList<UsageRef> Refs);

/// <summary>As assinaturas de um material e o que a janela precisa para desenhar a miniatura.</summary>
public sealed record MaterialLook(string Appearance, string Full, string ColorHex, string Texture);

/// <summary>Um material na lista do organizador.</summary>
public sealed class MaterialRow : INotifyPropertyChanged
{
    private string _newName = "";
    private string _state = "";

    public MaterialRow(Material material, MaterialUsage usage, bool protectedByRevit, MaterialLook look, IReadOnlyList<long>? paintedIn = null)
    {
        Id = material.Id;
        Key = material.Id.Value;
        Name = material.Name;
        MaterialClass = material.MaterialClass ?? "";
        Usage = usage.Count;
        Protected = protectedByRevit;
        Appearance = look.Appearance;
        Full = look.Full;
        ColorHex = look.ColorHex;
        Texture = look.Texture;
        Uses = usage.Refs;
        PaintedIn = paintedIn ?? [];
    }

    public ElementId Id { get; }
    public long Key { get; }
    public string Name { get; }
    public string MaterialClass { get; }
    public int Usage { get; }
    public bool Protected { get; }
    public string Appearance { get; }
    public string Full { get; }
    public string ColorHex { get; }
    public string Texture { get; }
    public IReadOnlyList<UsageRef> Uses { get; }

    /// <summary>Elementos que tem faces pintadas com este material: a consolidacao repinta essas faces.</summary>
    public IReadOnlyList<long> PaintedIn { get; }
    public string DuplicateOf { get; set; } = "";
    public bool IsPrimary { get; set; }

    /// <summary>"nao usado" so quando a varredura nao achou nada E o Revit tambem nao protege o material.</summary>
    public string UsageText => Protected ? "em uso (Revit)" : Usage > 0 ? Usage.ToString(CultureInfo.InvariantCulture) : "não usado";

    public bool Unused => Usage == 0 && !Protected;

    /// <summary>Como a linha aparece no grupo de duplicados: principal, duplicado ou fora de grupo.</summary>
    public string Group => IsPrimary ? "principal" : DuplicateOf.Length > 0 ? "duplicado" : "";

    public string UsesText => Uses.Count == 0 ? "" : string.Join("\n", Uses.Select(u => u.Label));

    public string NewName
    {
        get => _newName;
        set { _newName = value; Raise(); }
    }

    public string State
    {
        get => _state;
        set { _state = value; Raise(); }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void Raise([CallerMemberName] string? property = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
}

public static class Hygiene
{
    private const int MaxRefsPerMaterial = 25;

    // ---------------------------------------------------------------- assinaturas

    private static string PatternName(Document doc, ElementId id)
    {
        if (!ElementIds.IsValid(id)) return "";
        try
        {
            return (doc.GetElement(id) as FillPatternElement)?.GetFillPattern()?.Name ?? "";
        }
        catch (Exception)
        {
            return "";
        }
    }

    private static string ColorText(Color? color) =>
        color is null || !color.IsValid ? "-" : $"{color.Red},{color.Green},{color.Blue}";

    private static string Hex(Autodesk.Revit.DB.Color? color) =>
        color is null || !color.IsValid ? "" : $"#{color.Red:X2}{color.Green:X2}{color.Blue:X2}";

    /// <summary>
    /// Propriedades do asset que nao descrevem aparencia: versao, identificadores, nome interno e as
    /// implementacoes por motor de render. Ficam de fora para dois materiais iguais de bibliotecas diferentes
    /// continuarem iguais.
    /// </summary>
    private static readonly HashSet<string> NotAppearance = new(StringComparer.OrdinalIgnoreCase)
    {
        "version", "revision", "assettype", "localtype", "localname", "UIDefinition", "AdvancedUIDefinition",
        "ImplementationPreview", "ImplementationOGS", "ImplementationGeneric", "ImplementationMentalRay",
        "thumbnail", "swatch", "description", "VersionGUID", "ExchangeGUID", "common_Shared_Asset",
    };

    /// <summary>Caminho de textura em forma comparavel: sem diferenca de caixa, de barra e com o caminho resolvido quando o arquivo existe.</summary>
    private static string NormalizePath(string text)
    {
        var value = text.Trim().Replace('/', '\\');
        try
        {
            if (File.Exists(value)) value = Path.GetFullPath(value);
        }
        catch (Exception)
        {
            // Caminho invalido ou rede fora do ar: compara o texto.
        }
        return value.ToLowerInvariant();
    }

    private static void Dump(Asset? asset, string prefix, List<string> parts, int depth)
    {
        if (asset is null || depth > 6) return;
        List<AssetProperty> all;
        try { all = AssetProps.All(asset).ToList(); }
        catch (Exception) { return; }
        foreach (var property in all.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase))
        {
            if (NotAppearance.Contains(property.Name)) continue;
            var value = AssetProps.Format(property);
            if (value is not null)
                parts.Add(prefix + property.Name + "=" +
                          (property.Name.Contains("bitmap", StringComparison.OrdinalIgnoreCase) ? NormalizePath(value) : value));
            var connected = AssetProps.Connected(property);
            if (connected is not null) Dump(connected, prefix + property.Name + ".", parts, depth + 1);
        }
    }

    private static string Hash(IEnumerable<string> parts) =>
        Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(string.Join("\n", parts))));

    /// <summary>Assinatura da aparencia: o que desenha e renderiza, sem classe, categoria nem id.</summary>
    private static List<string> AppearanceParts(Document doc, Material material)
    {
        var parts = new List<string>
        {
            "color=" + ColorText(material.Color),
            "transparency=" + material.Transparency.ToString(CultureInfo.InvariantCulture),
            "shininess=" + material.Shininess.ToString(CultureInfo.InvariantCulture),
            "smoothness=" + material.Smoothness.ToString(CultureInfo.InvariantCulture),
            "surface_fg=" + PatternName(doc, material.SurfaceForegroundPatternId) + "/" + ColorText(material.SurfaceForegroundPatternColor),
            "surface_bg=" + PatternName(doc, material.SurfaceBackgroundPatternId) + "/" + ColorText(material.SurfaceBackgroundPatternColor),
            "cut_fg=" + PatternName(doc, material.CutForegroundPatternId) + "/" + ColorText(material.CutForegroundPatternColor),
            "cut_bg=" + PatternName(doc, material.CutBackgroundPatternId) + "/" + ColorText(material.CutBackgroundPatternColor),
        };

        var asset = ElementIds.IsValid(material.AppearanceAssetId)
            ? (doc.GetElement(material.AppearanceAssetId) as AppearanceAssetElement)?.GetRenderingAsset()
            : null;
        if (asset is not null)
        {
            parts.Add("schema=" + (AssetProps.BaseSchema(asset) ?? ""));
            Dump(asset, "", parts, 0);
        }
        return parts;
    }

    /// <summary>Assinatura completa: aparencia mais a classificacao do material.</summary>
    private static string FullOf(List<string> appearance, Material material)
    {
        var parts = new List<string>(appearance)
        {
            "class=" + (material.MaterialClass ?? ""),
            "category=" + (material.MaterialCategory ?? ""),
        };
        return Hash(parts);
    }

    /// <summary>Le o que a janela precisa de um material: as duas assinaturas, a cor e a textura da miniatura.</summary>
    public static MaterialLook Look(Document doc, Material material)
    {
        var appearance = AppearanceParts(doc, material);
        var color = material.Color is { IsValid: true } own ? own : AssetColor(doc, material);
        return new MaterialLook(Hash(appearance), FullOf(appearance, material), Hex(color), MainTexture(doc, material));
    }

    private static Asset? RenderingAsset(Document doc, Material material) =>
        ElementIds.IsValid(material.AppearanceAssetId)
            ? (doc.GetElement(material.AppearanceAssetId) as AppearanceAssetElement)?.GetRenderingAsset()
            : null;

    private static Autodesk.Revit.DB.Color? AssetColor(Document doc, Material material)
    {
        try
        {
            var asset = RenderingAsset(doc, material);
            foreach (var property in AssetProps.All(asset!))
                if (AssetProps.TryGetColor(property, out var color) && color is { IsValid: true })
                    return color;
        }
        catch (Exception)
        {
            // Asset sem cor legivel.
        }
        return null;
    }

    private static string MainTexture(Document doc, Material material)
    {
        try
        {
            var asset = RenderingAsset(doc, material);
            if (asset is null) return "";
            var textures = MaterialServices.CollectAssetTextures(asset);
            return textures.TryGetValue(TextureRole.Main, out var path) ? path : "";
        }
        catch (Exception)
        {
            return "";
        }
    }

    // ---------------------------------------------------------------- assinatura dos favoritos

    /// <summary>
    /// Assinatura que os favoritos ja gravados usam, mantida identica para um favorito antigo continuar sendo
    /// reconhecido como o material que ja esta no projeto. O organizador usa as assinaturas novas.
    /// </summary>
    public static string SignatureHash(Document doc, Material material) =>
        Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(LegacySignature(doc, material)))).ToLowerInvariant();

    private static string LegacySignature(Document doc, Material material)
    {
        var parts = new List<string>
        {
            ColorText(material.Color), material.Transparency.ToString(CultureInfo.InvariantCulture),
            material.Shininess.ToString(CultureInfo.InvariantCulture),
            material.Smoothness.ToString(CultureInfo.InvariantCulture),
            material.MaterialClass ?? "", material.MaterialCategory ?? "",
            PatternName(doc, material.SurfaceForegroundPatternId), ColorText(material.SurfaceForegroundPatternColor),
            PatternName(doc, material.SurfaceBackgroundPatternId), ColorText(material.SurfaceBackgroundPatternColor),
            PatternName(doc, material.CutForegroundPatternId), ColorText(material.CutForegroundPatternColor),
            PatternName(doc, material.CutBackgroundPatternId), ColorText(material.CutBackgroundPatternColor),
        };

        var asset = RenderingAsset(doc, material);
        if (asset is not null)
        {
            parts.Add(AssetProps.BaseSchema(asset) ?? "");
            foreach (var name in new[]
                     {
                         "generic_diffuse", "ceramic_color", "metal_color", "glass_color",
                         "generic_roughness", "generic_reflectivity", "generic_transparency",
                     })
            {
                var property = asset.FindByName(name);
                if (property is null) continue;
                if (AssetProps.TryGetColor(property, out var color)) parts.Add(ColorText(color));
                else if (AssetProps.TryGetDouble(property, out var value)) parts.Add(value.ToString("0.000", CultureInfo.InvariantCulture));
                else parts.Add("?");
            }
            var textures = MaterialServices.CollectAssetTextures(asset);
            foreach (var role in new[] { TextureRole.Bump, TextureRole.Cutout, TextureRole.Main, TextureRole.Transparency })
                parts.Add((textures.GetValueOrDefault(role) ?? "").ToLowerInvariant());
        }
        return string.Join("|", parts);
    }

    // ---------------------------------------------------------------- uso

    /// <summary>Soma um material a um uso, guardando o rotulo ate um limite para a janela poder mostrar onde.</summary>
    internal static void AddUse(Dictionary<long, MaterialUsage> usage, long key, string kind, string label, long elementId)
    {
        if (usage.TryGetValue(key, out var current))
        {
            var refs = current.Refs;
            if (refs.Count < MaxRefsPerMaterial)
            {
                var grown = refs.ToList();
                grown.Add(new UsageRef(kind, label, elementId));
                refs = grown;
            }
            usage[key] = new MaterialUsage(current.Count + 1, refs);
        }
        else
        {
            usage[key] = new MaterialUsage(1, [new UsageRef(kind, label, elementId)]);
        }
    }

    internal static MaterialUsage UsageOf(Dictionary<long, MaterialUsage> usage, long key) =>
        usage.TryGetValue(key, out var found) ? found : new MaterialUsage(0, []);

    // ---------------------------------------------------------------- duplicados

    /// <summary>
    /// Marca cada linha com o grupo de duplicados do criterio escolhido: o principal fica sem "duplicado de" e
    /// os demais apontam para ele. Sem grupos, todas ficam limpas.
    /// </summary>
    public static List<DuplicateGroup> AssignDuplicates(IReadOnlyList<MaterialRow> rows, DuplicateBasis basis, IReadOnlySet<long>? preferred = null)
    {
        foreach (var row in rows)
        {
            row.DuplicateOf = "";
            row.IsPrimary = false;
        }
        var candidates = rows.Select(r => new Candidate(r.Key, r.Name, r.MaterialClass, r.Usage, r.Appearance, r.Full)).ToList();
        var groups = DuplicateFinder.Group(candidates, basis, preferred);
        var byKey = rows.ToDictionary(r => r.Key);
        foreach (var group in groups)
        {
            if (!byKey.TryGetValue(group.Primary.Key, out var primary)) continue;
            primary.IsPrimary = true;
            foreach (var duplicate in group.Duplicates)
                if (byKey.TryGetValue(duplicate.Key, out var row))
                    row.DuplicateOf = primary.Name;
        }
        return groups;
    }

    // ---------------------------------------------------------------- renomear

    /// <summary>Renomeia em duas fases (nome temporario, depois o final) para trocas e cadeias nao colidirem.</summary>
    public static int Rename(Document doc, IReadOnlyList<RenameStep> steps, IReadOnlyList<MaterialRow> rows)
    {
        var todo = steps.Where(s => s.Status == RenameStatus.Ok).ToList();
        if (todo.Count == 0) return 0;
        var ids = rows.ToDictionary(r => r.Key, r => r.Id);

        using var transaction = new Transaction(doc, "Renomear materiais");
        transaction.Start();
        try
        {
            var elements = todo.Select(step => (Element: doc.GetElement(ids[step.Key]), Step: step)).ToList();
            foreach (var (element, step) in elements)
                if (element is null)
                    throw new InvalidOperationException($"O material {step.Old} não existe mais. Atualize a lista.");
            // Temporary names carry a fresh id so they never collide with a material that already exists.
            var stamp = Guid.NewGuid().ToString("N")[..8];
            for (var i = 0; i < elements.Count; i++)
                elements[i].Element.Name = $"__gb_tmp_{stamp}_{i}";
            foreach (var (element, step) in elements)
                element.Name = step.New;
            transaction.Commit();
            return todo.Count;
        }
        catch (Exception)
        {
            transaction.RollBack();
            throw;
        }
    }
}