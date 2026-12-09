using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Gestaobim.Ai;

/// <summary>
/// Configuracoes de IA do usuario: modelo de cada tarefa e chaves de API. As chaves ficam em arquivo cifrado com a DPAPI
/// e nunca voltam para a interface: ela so ve "configurada / nao configurada".
/// </summary>
public sealed class AiSettings
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    /// <summary>Modelo que planeja (texto para JSON). Vazio = escolher o primeiro adequado da lista do gateway.</summary>
    public string PlanModel { get; set; } = "";

    /// <summary>Modelo que gera imagens. Vazio = escolher um modelo de imagem da lista.</summary>
    public string ImageModel { get; set; } = "";

    /// <summary>Quem gera as imagens: vazio = gateway (contas OAuth / APIs); "openai" = OpenAI API direta (chave); "higgsfield" = conta Higgsfield.</summary>
    public string ImageProvider { get; set; } = "";

    /// <summary>Modelo de imagem da Higgsfield. Vazio = o conector usa o modelo padrao.</summary>
    public string HiggsfieldModel { get; set; } = "";

    /// <summary>Modelo de imagem quando usando a chave da OpenAI diretamente (api.openai.com). Vazio = gpt-image-2.</summary>
    public string OpenAiImageModel { get; set; } = "";

    /// <summary>True quando as imagens saem pela conta Higgsfield conectada por OAuth.</summary>
    [JsonIgnore]
    public bool UsesHiggsfield => string.Equals(ImageProvider, "higgsfield", StringComparison.OrdinalIgnoreCase);

    /// <summary>True quando as imagens saem direto pela chave de API da OpenAI (api.openai.com).</summary>
    [JsonIgnore]
    public bool UsesOpenAiDirect => string.Equals(ImageProvider, "openai", StringComparison.OrdinalIgnoreCase);

    /// <summary>Modelos de imagem conhecidos da API direta da OpenAI (suportam camadas/edicao).</summary>
    public static readonly IReadOnlyList<string> KnownOpenAiImageModels =
        ["gpt-image-2", "gpt-image-1.5", "gpt-image-1", "gpt-image-1-mini", "dall-e-2"];

    public static string ProviderDisplayName(string id) => id.ToLowerInvariant() switch
    {
        "codex" => "OpenAI",
        "gemini" => "Google Gemini",
        "claude" => "Anthropic (Claude)",
        _ => id,
    };

    /// <summary>O usuario ja leu o aviso sobre usar a assinatura (OAuth) em vez de chave de API.</summary>
    public bool OAuthRiskAcknowledged { get; set; }

    /// <summary>O usuario ja leu o aviso de que as imagens do projeto vao para um provedor externo.</summary>
    public bool PrivacyAcknowledged { get; set; }

    /// <summary>Remove fabricante e modelo do manifesto enviado ao provedor.</summary>
    public bool StripManufacturers { get; set; }

    [JsonIgnore]
    public Dictionary<string, string> Keys { get; } = new(StringComparer.OrdinalIgnoreCase);

    private static string SettingsFile => Path.Combine(GbAiPaths.SettingsDir, "settings.json");
    private static string KeysFile => Path.Combine(GbAiPaths.SettingsDir, "keys.dat");

    public bool HasKey(string provider) => Keys.TryGetValue(provider, out var k) && !string.IsNullOrWhiteSpace(k);

    public IReadOnlyList<ProviderKey> ProviderKeys() =>
        Keys.Where(k => !string.IsNullOrWhiteSpace(k.Value)).Select(k => new ProviderKey(k.Key, k.Value)).ToList();

    public static AiSettings Load()
    {
        var settings = new AiSettings();
        try
        {
            if (File.Exists(SettingsFile))
                settings = JsonSerializer.Deserialize<AiSettings>(File.ReadAllText(SettingsFile, Encoding.UTF8), Json) ?? new AiSettings();
        }
        catch (JsonException)
        {
            QuarantineCorrupt(SettingsFile);
        }
        catch (IOException)
        {
        }
        try
        {
            if (File.Exists(KeysFile))
            {
                var plain = Encoding.UTF8.GetString(Dpapi.Unprotect(File.ReadAllBytes(KeysFile)));
                foreach (var pair in JsonSerializer.Deserialize<Dictionary<string, string>>(plain) ?? [])
                    settings.Keys[pair.Key] = pair.Value;
            }
        }
        catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException or JsonException)
        {
            QuarantineCorrupt(KeysFile);   // outro usuario do Windows ou arquivo danificado: guarda ao lado, nunca sobrescreve
        }
        catch (IOException)
        {
        }
        return settings;
    }

    public void Save()
    {
        Directory.CreateDirectory(GbAiPaths.SettingsDir);
        WriteAtomic(SettingsFile, Encoding.UTF8.GetBytes(JsonSerializer.Serialize(this, Json)));
        var keys = Keys.Where(k => !string.IsNullOrWhiteSpace(k.Value)).ToDictionary(k => k.Key, k => k.Value);
        WriteAtomic(KeysFile, Dpapi.Protect(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(keys))));
    }

    private static void WriteAtomic(string path, byte[] content)
    {
        var temp = $"{path}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        File.WriteAllBytes(temp, content);
        File.Move(temp, path, overwrite: true);
    }

    private static void QuarantineCorrupt(string path)
    {
        try
        {
            if (File.Exists(path)) File.Move(path, $"{path}.corrompido-{DateTime.Now:yyyyMMdd-HHmmss}");
        }
        catch (Exception)
        {
        }
    }

    /// <summary>True quando o nome do modelo indica geracao de imagem.</summary>
    public static bool IsImageModelName(string model) =>
        model.Contains("image", StringComparison.OrdinalIgnoreCase)
        || model.Contains("imagen", StringComparison.OrdinalIgnoreCase)
        || model.Contains("dall-e", StringComparison.OrdinalIgnoreCase)
        || model.Contains("dalle", StringComparison.OrdinalIgnoreCase)
        || model.Contains("banana", StringComparison.OrdinalIgnoreCase)
        // Familias de imagem que nao trazem "image" no nome (o caso mais comum de modelo que "some" da lista).
        || model.Contains("flux", StringComparison.OrdinalIgnoreCase)
        || model.Contains("stable-diffusion", StringComparison.OrdinalIgnoreCase)
        || model.Contains("sdxl", StringComparison.OrdinalIgnoreCase)
        || model.Contains("ideogram", StringComparison.OrdinalIgnoreCase)
        || model.Contains("recraft", StringComparison.OrdinalIgnoreCase)
        || model.Contains("midjourney", StringComparison.OrdinalIgnoreCase)
        || model.Contains("firefly", StringComparison.OrdinalIgnoreCase)
        || model.Contains("kolors", StringComparison.OrdinalIgnoreCase)
        || model.Contains("seedream", StringComparison.OrdinalIgnoreCase)
        || model.Contains("hidream", StringComparison.OrdinalIgnoreCase);

    /// <summary>True quando o modelo de imagem so gera a partir de texto (nao aceita as camadas de referencia do Revit).</summary>
    public static bool IsTextToImageOnly(string model) =>
        model.StartsWith("dall-e-3", StringComparison.OrdinalIgnoreCase)
        || model.StartsWith("imagen", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Como um modelo de imagem se sai no render a partir do Revit: Recommended mantem a geometria melhor, Fast e mais barato e solto,
    /// FreeStyle trata a imagem so como inspiracao (costuma mudar a cena), Unusable nao recebe imagem nenhuma.
    /// </summary>
    public enum ImageModelFit { Recommended, Good, Fast, FreeStyle, Unusable }

    public static ImageModelFit ClassifyImageModel(string model)
    {
        var m = (model ?? "").Trim().ToLowerInvariant();
        if (m.Length == 0) return ImageModelFit.Good;
        if (IsTextToImageOnly(m)) return ImageModelFit.Unusable;
        if (m.StartsWith("dall-e") || m.Contains("midjourney") || m.Contains("ideogram") || m.Contains("recraft")
            || m.StartsWith("soul") || m.Contains("kolors") || m.Contains("hidream"))
            return ImageModelFit.FreeStyle;
        if (IsNanoBanana3(m)) return ImageModelFit.Recommended;
        if (m.Contains("mini") || m.Contains("flash") || m.Contains("lite") || m.Contains("schnell") || m == "nano_banana")
            return ImageModelFit.Fast;
        if (m.StartsWith("gpt-image-2") || m.StartsWith("gpt-image-1.5") || (m.Contains("pro") && (m.Contains("gemini") || m.Contains("banana")))
            || m.Contains("kontext") || m.Contains("seedream-4") || m.Contains("seedream_4"))
            return ImageModelFit.Recommended;
        return ImageModelFit.Good;
    }

    /// <summary>Nano Banana 3 (gemini-nano-banana-3): o modelo de imagem mais novo do Google e o mais fiel ao editar com referencia.</summary>
    public static bool IsNanoBanana3(string model)
    {
        var m = (model ?? "").ToLowerInvariant().Replace('_', '-');
        return m.Contains("nano-banana-3") && !m.Contains("lite");
    }

    /// <summary>Texto curto que vai ao lado do nome do modelo no seletor.</summary>
    public static string ImageModelHint(ImageModelFit fit) => fit switch
    {
        ImageModelFit.Recommended => "recomendado · mais fiel",
        ImageModelFit.Fast => "rápido · menos fiel",
        ImageModelFit.FreeStyle => "estilo livre · muda a cena",
        ImageModelFit.Unusable => "não usa a geometria",
        _ => "",
    };

    /// <summary>Ordena modelos de imagem do mais indicado para o render ao menos indicado.</summary>
    public static IReadOnlyList<string> RankImageModels(IEnumerable<string> models) =>
        models.Where(m => !string.IsNullOrWhiteSpace(m))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(m => (int)ClassifyImageModel(m))
            .ThenByDescending(m => m.Contains("gemini", StringComparison.OrdinalIgnoreCase) || m.Contains("banana", StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(m => m, StringComparer.OrdinalIgnoreCase)   // versao mais nova primeiro (gemini-3 antes de gemini-2.5)
            .ToList();

    /// <summary>
    /// Valida o modelo escolhido para o render e devolve um aviso curto (ou null se estiver tudo certo).
    /// </summary>
    public static string? ImageModelWarning(string? model, IReadOnlyList<string>? availableModels = null, bool hasOpenAiKey = false)
    {
        var chosen = (model ?? "").Trim();
        if (chosen.Length == 0) return null;
        if (!IsImageModelName(chosen))
            return $"\"{chosen}\" é um modelo de texto e não gera imagem. Deixe em automático ou escolha um modelo de imagem.";
        if (IsTextToImageOnly(chosen))
            return $"\"{chosen}\" gera imagem só a partir de texto e não aceita as camadas do Revit. Prefira um modelo Gemini de imagem ou a conta Higgsfield.";
        if (chosen.StartsWith("gpt-image", StringComparison.OrdinalIgnoreCase) && !hasOpenAiKey)
            return $"\"{chosen}\" exige uma chave de API da OpenAI (contas ChatGPT/Codex por assinatura costumam retornar 503 auth_not_found para imagens). Configure uma chave OpenAI ou escolha um modelo Gemini / Higgsfield.";
        if (availableModels is { Count: > 0 } && !availableModels.Contains(chosen, StringComparer.OrdinalIgnoreCase))
            return $"\"{chosen}\" não apareceu nas contas/chaves conectadas agora. Escolha um modelo da lista ou deixe em automático.";
        return null;
    }

    /// <summary>Escolhe o primeiro modelo adequado quando o usuario nao fixou um.</summary>
    public static string PickModel(IReadOnlyList<string> models, bool image, bool hasOpenAiKey = true)
    {
        if (image)
            return models.FirstOrDefault(IsNanoBanana3)
                   ?? models.FirstOrDefault(m => m.Contains("gemini", StringComparison.OrdinalIgnoreCase)
                                              && m.Contains("image", StringComparison.OrdinalIgnoreCase)
                                              && m.Contains("pro", StringComparison.OrdinalIgnoreCase))
                   ?? models.FirstOrDefault(m => m.Contains("gemini", StringComparison.OrdinalIgnoreCase)
                                                 && m.Contains("image", StringComparison.OrdinalIgnoreCase))
                   ?? models.FirstOrDefault(m => IsImageModelName(m)
                                                 && !IsTextToImageOnly(m)
                                                 && (hasOpenAiKey || !m.StartsWith("gpt-image", StringComparison.OrdinalIgnoreCase))
                                                 && m.Contains("pro", StringComparison.OrdinalIgnoreCase))
                   ?? models.FirstOrDefault(m => IsImageModelName(m)
                                                 && !IsTextToImageOnly(m)
                                                 && (hasOpenAiKey || !m.StartsWith("gpt-image", StringComparison.OrdinalIgnoreCase)))
                   ?? models.FirstOrDefault(m => IsImageModelName(m)
                                                 && m.Contains("pro", StringComparison.OrdinalIgnoreCase))
                   ?? models.FirstOrDefault(IsImageModelName)
                   ?? "";
        foreach (var family in new[] { "claude", "gpt", "gemini" })
        {
            var hit = models.FirstOrDefault(m => m.Contains(family, StringComparison.OrdinalIgnoreCase)
                                                 && !IsImageModelName(m));
            if (hit is not null) return hit;
        }
        return models.FirstOrDefault(m => !IsImageModelName(m)) ?? "";
    }
}
