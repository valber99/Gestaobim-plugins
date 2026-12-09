using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;

namespace Gestaobim.Ai;

/// <summary>
/// Lista de modelos que o gateway anuncia. O plugin roda o CLIProxyAPI com -local-model (sem buscar catalogo na internet), e a lista
/// embutida no 8.1.19 e anterior ao Nano Banana 3. Aqui vai uma copia dessa mesma lista (Catalog/models-8.1.19.json) com os modelos
/// novos acrescentados; o gateway so mostra o que a conta conectada realmente libera, entao acrescentar nao inventa modelo.
/// </summary>
public static class ModelCatalog
{
    /// <summary>Um modelo acrescentado: copia os campos de <paramref name="Template"/> (mesmo provedor e mesmo tipo de entrada e saida).</summary>
    public sealed record Extra(string Provider, string Id, string DisplayName, string Template);

    /// <summary>Versao do gateway de onde saiu a copia embutida. Com outra versao aprovada, a copia nao e usada (ficaria velha).</summary>
    public const string SnapshotVersion = "8.1.19";

    public const string ResourceName = "Gestaobim.Ai.models.json";
    public const string FileName = "models-catalog.json";

    public static readonly IReadOnlyList<Extra> Extras =
    [
        // Nano Banana 3 (08/12/2026): conferido pela conta Antigravity, gera e edita com imagens de referencia.
        new("antigravity", "gemini-nano-banana-3", "Nano Banana 3", "gemini-3.1-flash-image"),
    ];

    /// <summary>Acrescenta os <see cref="Extras"/> ao catalogo (JSON por provedor). Nao duplica nem acrescenta sem o modelo-base.</summary>
    public static string Merge(string catalogJson, IEnumerable<Extra>? extras = null)
    {
        var root = JsonNode.Parse(catalogJson)?.AsObject() ?? throw new FormatException("Catalogo de modelos vazio.");
        foreach (var extra in extras ?? Extras)
        {
            if (root[extra.Provider] is not JsonArray list) continue;
            if (list.Any(m => string.Equals(IdOf(m), extra.Id, StringComparison.OrdinalIgnoreCase))) continue;
            var template = list.FirstOrDefault(m => string.Equals(IdOf(m), extra.Template, StringComparison.OrdinalIgnoreCase));
            if (template?.DeepClone() is not JsonObject copy) continue;
            copy["id"] = extra.Id;
            copy["name"] = extra.Id;
            copy["display_name"] = extra.DisplayName;
            copy["description"] = extra.DisplayName;
            list.Add(copy);
        }
        return root.ToJsonString();
    }

    private static string? IdOf(JsonNode? model) => model?["id"]?.GetValue<string>();

    /// <summary>
    /// Grava o catalogo completo em <paramref name="dir"/> e devolve o caminho; null quando nao ha copia para esta versao do gateway
    /// (ai o gateway segue com a lista embutida dele, sem os extras).
    /// </summary>
    public static string? Write(string dir, string proxyVersion)
    {
        if (!string.Equals(proxyVersion, SnapshotVersion, StringComparison.Ordinal)) return null;
        var snapshot = ReadSnapshot();
        if (snapshot is null) return null;
        var content = Merge(snapshot);
        var path = Path.Combine(dir, FileName);
        try
        {
            if (File.Exists(path) && File.ReadAllText(path, Encoding.UTF8) == content) return path;
            // Dois Revits podem subir juntos: grava ao lado e troca de uma vez.
            var temp = Path.Combine(dir, $"{FileName}.{Environment.ProcessId}.tmp");
            File.WriteAllText(temp, content, new UTF8Encoding(false));
            File.Move(temp, path, overwrite: true);
            return path;
        }
        catch (IOException)
        {
            return File.Exists(path) ? path : null;
        }
        catch (UnauthorizedAccessException)
        {
            return File.Exists(path) ? path : null;
        }
    }

    private static string? ReadSnapshot()
    {
        using var stream = typeof(ModelCatalog).Assembly.GetManifestResourceStream(ResourceName);
        if (stream is null) return null;
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }
}
