using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Gestaobim.Ai.Higgsfield;

/// <summary>
/// O conector da conta Higgsfield pelo MCP: saldo, modelos de imagem, envio das imagens de referencia, geracao e
/// download do resultado. Nada aqui fala com a API REST nem pede chave: tudo passa pela conta OAuth do usuario.
/// </summary>
public sealed class HiggsfieldClient : IDisposable
{
    public const string DefaultModel = "nano_banana_pro";

    /// <summary>Modelos de imagem que a documentacao da Higgsfield lista hoje; usados quando o catalogo do MCP nao vem.</summary>
    public static readonly IReadOnlyList<string> KnownImageModels =
        ["nano_banana_pro", "nano_banana_2", "nano_banana", "soul_2", "soul_cinematic"];

    private static readonly HashSet<string> UrlKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "result_url", "output_url", "media_url", "image_url", "download_url", "preview_url", "url", "images",
    };

    private static readonly HashSet<string> JobIdKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "id", "job_id", "request_id", "generation_id",
    };

    private readonly HttpClient _download;
    private readonly McpClient _mcp;

    public HiggsfieldClient(McpClient mcp, HttpClient? download = null)
    {
        _mcp = mcp;
        _download = download ?? new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
    }

    /// <summary>Cliente pronto com o login do usuario; lanca AiException quando a conta nao esta conectada.</summary>
    public static HiggsfieldClient Create(string clientVersion)
    {
        var mcp = new McpClient(HiggsfieldAuth.McpUrl, new HiggsfieldTokens(), "Gestão BIM (Revit)", clientVersion);
        return new HiggsfieldClient(mcp);
    }

    public IReadOnlyList<string> Tools => _mcp.Tools;

    /// <summary>Saldos e plano da conta, como o MCP devolve (texto curto para mostrar na janela).</summary>
    public async Task<string> BalanceAsync(CancellationToken cancel = default)
    {
        var result = await _mcp.CallAsync("balance", new JsonObject(), cancel).ConfigureAwait(false);
        if (result.IsError) throw new AiException("A Higgsfield recusou a consulta de saldo: " + Redactor.Shorten(result.Describe(), 300));
        return result.Describe().Trim();
    }

    /// <summary>Modelos de imagem que a conta pode usar (catalogo do MCP, com a lista conhecida como reserva).</summary>
    public async Task<IReadOnlyList<string>> ImageModelsAsync(CancellationToken cancel = default)
    {
        var found = new List<string>();
        var attempts = new[]
        {
            new JsonObject { ["action"] = "list", ["type"] = "image" },
            new JsonObject { ["action"] = "list" },
        };
        foreach (var arguments in attempts)
        {
            McpToolResult result;
            try
            {
                result = await _mcp.CallAsync("models_explore", arguments, cancel).ConfigureAwait(false);
            }
            catch (AiException)
            {
                continue;
            }
            if (result.IsError) continue;
            found.AddRange(ParseModels(result.Text, result.Structured));
            if (found.Count > 0) break;
        }
        if (found.Count == 0) return KnownImageModels;
        var all = new List<string>(found);
        foreach (var known in KnownImageModels)
        {
            if (!all.Contains(known, StringComparer.OrdinalIgnoreCase)) all.Add(known);
        }
        return all;
    }

    /// <summary>Gera (ou edita) uma imagem a partir do prompt e das imagens de referencia, e devolve os bytes.</summary>
    public async Task<ImageResult> GenerateImageAsync(string model, string prompt, IReadOnlyList<ImagePart> images, string? aspectRatio, CancellationToken cancel = default)
    {
        var medias = new JsonArray();
        var mediaIds = new List<string>();
        var mediaUrls = new List<string>();
        var referenceHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var image in images)
        {
            var upload = await UploadAsync(image, cancel).ConfigureAwait(false);
            mediaIds.Add(upload.Id);
            if (upload.Url is not null) mediaUrls.Add(upload.Url);
            referenceHashes.Add(Sha256(image.Bytes));
            medias.Add(new JsonObject { ["value"] = upload.Id, ["role"] = "image" });
        }

        var parameters = new JsonObject
        {
            ["model"] = string.IsNullOrWhiteSpace(model) ? DefaultModel : model,
            ["prompt"] = prompt,
            ["count"] = 1,
        };
        if (!string.IsNullOrWhiteSpace(aspectRatio)) parameters["aspect_ratio"] = aspectRatio;
        if (medias.Count > 0) parameters["medias"] = medias;

        var result = await _mcp.CallAsync("generate_image", new JsonObject { ["params"] = parameters }, cancel).ConfigureAwait(false);
        if (result.IsError) throw new AiException("A Higgsfield nao gerou a imagem: " + Redactor.Shorten(result.Describe(), 400));

        var inline = FindInlinedImage(result.Raw);
        if (inline is not null) return inline;

        var jobId = FindTopLevelId(result.Structured) ?? FindTopLevelId(result.Raw) ?? FindJobId(result.Structured) ?? FindJobId(result.Raw);
        string? url = null;
        string? waitError = null;
        if (jobId is not null)
        {
            try
            {
                url = await WaitForResultAsync(jobId, mediaUrls, mediaIds, cancel).ConfigureAwait(false);
            }
            catch (AiException error)
            {
                waitError = error.Message;
            }
        }
        url ??= (jobId is null ? null : FindUrlWithId(result.Structured, jobId) ?? FindUrlWithId(result.Raw, jobId) ?? FindUrlInTextWithId(result.Text, jobId))
            ?? FindUrl(result.Structured, mediaUrls, mediaIds) ?? FindUrl(result.Raw, mediaUrls, mediaIds) ?? FindUrlInText(result.Text);
        if (url is null)
            throw new AiException(waitError ?? "A Higgsfield aceitou a geracao, mas nao devolveu a imagem. Confira a conta em higgsfield.ai (Assets).");

        var download = await DownloadAsync(url, cancel).ConfigureAwait(false);
        if (referenceHashes.Contains(Sha256(download.Bytes)))
            throw new AiException("A Higgsfield devolveu a propria imagem de referencia em vez do render. Gere de novo ou escolha outro modelo.");
        var note = "gerado na conta Higgsfield";
        if (jobId is not null) note += " · trabalho " + jobId;
        return new ImageResult(download.Bytes, download.Mime, note);
    }

    public void Dispose()
    {
        _download.Dispose();
        _mcp.Dispose();
    }

    /// <summary>Tres passos do MCP: pede o endereco de envio, sobe os bytes e confirma para virar media_id.</summary>
    private async Task<(string Id, string? Url)> UploadAsync(ImagePart image, CancellationToken cancel)
    {
        var name = string.IsNullOrWhiteSpace(image.Label) ? "referencia" : image.Label;
        var extension = image.MimeType switch
        {
            "image/jpeg" => ".jpg",
            "image/webp" => ".webp",
            _ => ".png",
        };
        if (!name.EndsWith(extension, StringComparison.OrdinalIgnoreCase)) name += extension;

        var request = await _mcp.CallAsync("media_upload", new JsonObject
        {
            ["filename"] = name,
            ["content_type"] = image.MimeType,
        }, cancel).ConfigureAwait(false);
        if (request.IsError) throw new AiException("A Higgsfield recusou o envio da imagem: " + Redactor.Shorten(request.Describe(), 300));

        var upload = FindString(request.Structured, "upload_url") ?? FindString(request.Raw, "upload_url");
        var mediaId = FindString(request.Structured, "media_id") ?? FindString(request.Raw, "media_id");
        if (string.IsNullOrWhiteSpace(upload) || string.IsNullOrWhiteSpace(mediaId))
            throw new AiException("A Higgsfield nao devolveu o endereco de envio da imagem de referencia.");

        using (var content = new ByteArrayContent(image.Bytes))
        {
            content.Headers.ContentType = new MediaTypeHeaderValue(image.MimeType);
            using var put = new HttpRequestMessage(HttpMethod.Put, upload) { Content = content };
            using var response = await _download.SendAsync(put, cancel).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw new AiException($"O envio da imagem de referencia falhou ({(int)response.StatusCode}).");
        }

        var confirm = await _mcp.CallAsync("media_confirm", new JsonObject { ["media_id"] = mediaId, ["type"] = "image" }, cancel).ConfigureAwait(false);
        if (confirm.IsError) throw new AiException("A Higgsfield nao confirmou a imagem de referencia: " + Redactor.Shorten(confirm.Describe(), 300));
        var confirmedUrl = FindUrl(confirm.Structured) ?? FindUrl(confirm.Raw);
        return (mediaId!, confirmedUrl);
    }

    /// <summary>
    /// Espera o trabalho ficar pronto. O generate_image as vezes devolve, junto com o id, as URLs das imagens que
    /// enviamos; o resultado de verdade so vale vindo do job_display ou do item do show_generations.
    /// </summary>
    private async Task<string?> WaitForResultAsync(string jobId, IReadOnlyCollection<string> inputUrls, IReadOnlyCollection<string> inputIds, CancellationToken cancel)
    {
        var deadline = DateTime.UtcNow.AddMinutes(6);
        var delay = TimeSpan.FromSeconds(2);
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(delay, cancel).ConfigureAwait(false);
            delay = TimeSpan.FromSeconds(Math.Min(10, delay.TotalSeconds + 1));

            var url = await TryJobUrlAsync("job_display", new JsonObject { ["id"] = jobId }, jobId, inputUrls, inputIds, cancel).ConfigureAwait(false);
            if (url is not null) return url;

            url = await TryJobUrlAsync("show_generations", new JsonObject { ["limit"] = 10 }, jobId, inputUrls, inputIds, cancel).ConfigureAwait(false);
            if (url is not null) return url;
        }
        throw new AiException($"A Higgsfield aceitou o trabalho {jobId}, mas a imagem nao ficou pronta em 6 minutos. Confira a conta em higgsfield.ai (Assets) e tente de novo.");
    }

    /// <summary>Uma consulta de status: le a URL de saida do proprio trabalho, sem pegar as imagens que enviamos.</summary>
    private async Task<string?> TryJobUrlAsync(string tool, JsonObject arguments, string? jobId, IReadOnlyCollection<string> inputUrls, IReadOnlyCollection<string> inputIds, CancellationToken cancel)
    {
        McpToolResult result;
        try
        {
            result = await _mcp.CallAsync(tool, arguments, cancel).ConfigureAwait(false);
        }
        catch (AiException)
        {
            return null;
        }
        if (result.IsError) return null;

        if (jobId is not null)
        {
            // A saida da Higgsfield carrega o id do trabalho no proprio nome do arquivo; as imagens que enviamos, nao.
            // Isso separa o render das referencias mesmo quando o MCP devolve a URL do clay junto do resultado.
            var byName = FindUrlWithId(result.Structured, jobId) ?? FindUrlWithId(result.Raw, jobId) ?? FindUrlInTextWithId(result.Text, jobId);
            if (byName is not null) return byName;

            var item = FindNodeWithId(result.Structured, jobId) ?? FindNodeWithId(result.Raw, jobId);
            var scoped = item is null ? null : FindUrl(item, inputUrls, inputIds);
            if (scoped is not null && !inputUrls.Contains(scoped, StringComparer.OrdinalIgnoreCase)) return scoped;
            return null;
        }

        var found = FindUrl(result.Structured, inputUrls, inputIds) ?? FindUrl(result.Raw, inputUrls, inputIds);
        if (found is not null) return found;
        var text = FindUrlInText(result.Text);
        return text is not null && !inputUrls.Contains(text, StringComparer.OrdinalIgnoreCase) ? text : null;
    }

    private async Task<(byte[] Bytes, string Mime)> DownloadAsync(string url, CancellationToken cancel)
    {
        using var response = await _download.GetAsync(url, cancel).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) throw new AiException($"Nao foi possivel baixar a imagem da Higgsfield ({(int)response.StatusCode}).");
        var bytes = await response.Content.ReadAsByteArrayAsync(cancel).ConfigureAwait(false);
        var mime = response.Content.Headers.ContentType?.MediaType ?? "image/png";
        if (bytes.Length == 0) throw new AiException("A Higgsfield devolveu uma imagem vazia.");
        return (bytes, mime);
    }

    /// <summary>Alguns retornos ja trazem a imagem em base64 no proprio conteudo do MCP.</summary>
    public static ImageResult? FindInlinedImage(JsonNode? node)
    {
        if (node is JsonArray array)
        {
            foreach (var item in array)
            {
                var found = FindInlinedImage(item);
                if (found is not null) return found;
            }
            return null;
        }
        if (node is not JsonObject obj) return null;
        if (obj["type"]?.GetValue<string>() == "image" && obj["data"]?.GetValue<string>() is { Length: > 100 } data)
        {
            try
            {
                var bytes = Convert.FromBase64String(data);
                var mime = obj["mimeType"]?.GetValue<string>() ?? "image/png";
                return new ImageResult(bytes, mime, "gerado na conta Higgsfield");
            }
            catch (FormatException)
            {
                return null;
            }
        }
        foreach (var pair in obj)
        {
            if (pair.Value is null) continue;
            var found = FindInlinedImage(pair.Value);
            if (found is not null) return found;
        }
        return null;
    }

    /// <summary>
    /// A primeira URL de imagem (http/https) dentro da resposta, procurando pelos nomes que a Higgsfield usa.
    /// As URLs das imagens enviadas (<paramref name="excludeUrls"/>) e os objetos que carregam um media_id de
    /// referencia (<paramref name="excludeIds"/>) ficam de fora: o MCP devolve essas referencias junto do resultado.
    /// </summary>
    public static string? FindUrl(JsonNode? node, IReadOnlyCollection<string>? excludeUrls = null, IReadOnlyCollection<string>? excludeIds = null)
    {
        var found = new List<string>();
        CollectUrls(node, found, preferred: true, excludeUrls, excludeIds);
        if (found.Count == 0) CollectUrls(node, found, preferred: false, excludeUrls, excludeIds);
        return found.FirstOrDefault();
    }

    private static void CollectUrls(JsonNode? node, List<string> found, bool preferred, IReadOnlyCollection<string>? excludeUrls, IReadOnlyCollection<string>? excludeIds)
    {
        switch (node)
        {
            case JsonArray array:
                foreach (var item in array) CollectUrls(item, found, preferred, excludeUrls, excludeIds);
                break;
            case JsonObject obj:
                if (IsReferenceObject(obj, excludeIds)) return;
                foreach (var pair in obj)
                {
                    if (pair.Value is JsonValue value && value.TryGetValue<string>(out var text) && LooksLikeImageUrl(text))
                    {
                        if (excludeUrls is { Count: > 0 } && excludeUrls.Contains(text, StringComparer.OrdinalIgnoreCase)) continue;
                        var wanted = preferred ? UrlKeys.Contains(pair.Key) : !UrlKeys.Contains(pair.Key);
                        if (wanted && !found.Contains(text)) found.Add(text);
                    }
                    else
                    {
                        CollectUrls(pair.Value, found, preferred, excludeUrls, excludeIds);
                    }
                }
                break;
        }
    }

    /// <summary>Objeto que descreve uma das imagens que enviamos (media_id de referencia), e nao o resultado.</summary>
    private static bool IsReferenceObject(JsonObject obj, IReadOnlyCollection<string>? ids)
    {
        if (ids is not { Count: > 0 }) return false;
        foreach (var key in new[] { "value", "media_id", "id" })
        {
            if (obj[key] is JsonValue value && value.TryGetValue<string>(out var text) && ids.Contains(text, StringComparer.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    /// <summary>O objeto mais interno que tem o id pedido (o item do trabalho dentro da lista do MCP).</summary>
    public static JsonNode? FindNodeWithId(JsonNode? node, string id)
    {
        if (node is JsonArray array)
        {
            foreach (var item in array)
            {
                var found = FindNodeWithId(item, id);
                if (found is not null) return found;
            }
            return null;
        }
        if (node is not JsonObject obj) return null;
        if (obj["id"] is JsonValue value && value.TryGetValue<string>(out var text) && string.Equals(text, id, StringComparison.OrdinalIgnoreCase)) return obj;
        foreach (var pair in obj)
        {
            var found = FindNodeWithId(pair.Value, id);
            if (found is not null) return found;
        }
        return null;
    }

    /// <summary>URL de imagem que carrega o id do trabalho no proprio endereco (o padrao dos resultados da Higgsfield).</summary>
    public static string? FindUrlWithId(JsonNode? node, string id)
    {
        switch (node)
        {
            case JsonArray array:
                foreach (var item in array)
                {
                    var found = FindUrlWithId(item, id);
                    if (found is not null) return found;
                }
                return null;
            case JsonObject obj:
                foreach (var pair in obj)
                {
                    if (pair.Value is JsonValue value && value.TryGetValue<string>(out var text) && LooksLikeImageUrl(text) && text.Contains(id, StringComparison.OrdinalIgnoreCase))
                        return text;
                    var nested = FindUrlWithId(pair.Value, id);
                    if (nested is not null) return nested;
                }
                return null;
            default:
                return null;
        }
    }

    /// <summary>Mesma ideia, procurando no texto que o MCP devolve junto do conteudo estruturado.</summary>
    public static string? FindUrlInTextWithId(string? text, string id)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var separators = new[] { ' ', '\n', '\r', '\t', '(', ')', '\"', '\'', '<', '>', ']', '[' };
        foreach (var token in text.Split(separators, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = token.TrimEnd('.', ',', ';', ':');
            if (LooksLikeImageUrl(candidate) && candidate.Contains(id, StringComparison.OrdinalIgnoreCase)) return candidate;
        }
        return null;
    }

    /// <summary>Id do trabalho na raiz da resposta do generate_image (a busca recursiva pode achar um media_id antes).</summary>
    public static string? FindTopLevelId(JsonNode? node) =>
        node is JsonObject obj && obj["id"] is JsonValue value && value.TryGetValue<string>(out var id) && !string.IsNullOrWhiteSpace(id) ? id : null;

    private static string Sha256(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    public static bool LooksLikeImageUrl(string text) =>
        !string.IsNullOrWhiteSpace(text)
        && text.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
        && (text.Contains(".png", StringComparison.OrdinalIgnoreCase)
            || text.Contains(".jpg", StringComparison.OrdinalIgnoreCase)
            || text.Contains(".jpeg", StringComparison.OrdinalIgnoreCase)
            || text.Contains(".webp", StringComparison.OrdinalIgnoreCase)
            || text.Contains("image", StringComparison.OrdinalIgnoreCase));

    /// <summary>Acha uma URL de imagem no texto (quando o MCP responde so com um resumo em markdown).</summary>
    public static string? FindUrlInText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var separators = new[] { ' ', '\n', '\r', '\t', '(', ')', '\"', '\'', '<', '>', ']', '[' };
        foreach (var token in text.Split(separators, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = token.TrimEnd('.', ',', ';', ':');
            if (LooksLikeImageUrl(candidate)) return candidate;
        }
        return null;
    }

    public static string? FindJobId(JsonNode? node)
    {
        if (node is JsonArray array)
        {
            foreach (var item in array)
            {
                var found = FindJobId(item);
                if (found is not null) return found;
            }
            return null;
        }
        if (node is not JsonObject obj) return null;
        foreach (var pair in obj)
        {
            if (JobIdKeys.Contains(pair.Key) && pair.Value is JsonValue value && value.TryGetValue<string>(out var id) && !string.IsNullOrWhiteSpace(id))
            {
                return id;
            }
            var nested = FindJobId(pair.Value);
            if (nested is not null) return nested;
        }
        return null;
    }

    public static string? FindString(JsonNode? node, string key)
    {
        if (node is JsonArray array)
        {
            foreach (var item in array)
            {
                var found = FindString(item, key);
                if (found is not null) return found;
            }
            return null;
        }
        if (node is not JsonObject obj) return null;
        if (obj[key] is JsonValue value && value.TryGetValue<string>(out var text)) return text;
        foreach (var pair in obj)
        {
            var found = FindString(pair.Value, key);
            if (found is not null) return found;
        }
        return null;
    }

    /// <summary>Ids de modelo aceitos dentro do catalogo (objetos com id/model/slug que falam de imagem).</summary>
    public static IReadOnlyList<string> ParseModels(string? text, JsonNode? structured)
    {
        var names = new List<string>();
        CollectModels(structured, names);
        if (names.Count == 0 && !string.IsNullOrWhiteSpace(text))
        {
            var json = JsonExtract.FirstObject(text);
            if (json is not null) CollectModels(McpClient.TryParse(json), names);
        }
        return names.Distinct(StringComparer.OrdinalIgnoreCase).Take(40).ToList();
    }

    private static readonly HashSet<string> NonModelContainerKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "parameters", "params", "inputs", "properties", "schema", "input_schema", "arguments", "options", "fields",
    };

    private static readonly HashSet<string> KnownParamNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "output_format", "medias", "media", "aspect_ratio", "resolution", "quality", "count", "prompt", "style_id",
        "enable_image_search", "seed", "width", "height", "negative_prompt", "guidance_scale", "steps",
    };

    private static void CollectModels(JsonNode? node, List<string> names)
    {
        switch (node)
        {
            case JsonArray array:
                foreach (var item in array) CollectModels(item, names);
                break;
            case JsonObject obj:
                var isParamSchema = obj.ContainsKey("enum") || obj.ContainsKey("default") || obj.ContainsKey("required");
                var serialized = obj.ToJsonString();
                var isImage = !isParamSchema
                              && serialized.Contains("image", StringComparison.OrdinalIgnoreCase)
                              && !serialized.Contains("video", StringComparison.OrdinalIgnoreCase);
                if (isImage)
                {
                    foreach (var key in new[] { "id", "model", "slug", "name" })
                    {
                        if (obj[key] is JsonValue value
                            && value.TryGetValue<string>(out var id)
                            && LooksLikeModelId(id)
                            && !KnownParamNames.Contains(id))
                        {
                            names.Add(id);
                            break;
                        }
                    }
                }
                foreach (var pair in obj)
                {
                    if (NonModelContainerKeys.Contains(pair.Key)) continue;
                    CollectModels(pair.Value, names);
                }
                break;
        }
    }

    private static bool LooksLikeModelId(string id) =>
        id.Length is >= 4 and <= 48
        && id.All(c => char.IsLower(c) || char.IsDigit(c) || c is '_' or '-' or '.');
}
