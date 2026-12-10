using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Gestaobim.Ai;

public sealed class AiException(string message, int status = 0) : Exception(message)
{
    public int Status { get; } = status;
}

/// <summary>Um modelo anunciado pelo gateway, com o identificador do provedor/dono quando disponivel.</summary>
public sealed record ModelInfo(string Id, string OwnedBy);

/// <summary>Uma imagem a enviar ao modelo, com um rotulo que o prompt cita ("clay", "mask", "ref_1"...).</summary>
public sealed record ImagePart(string Label, string MimeType, byte[] Bytes, string? Reference = null)
{
    /// <summary>Papel da imagem na edicao por mascara do Nano Banana 3 (imageMetadata.referenceType).</summary>
    public const string BaseImage = "BASE_IMAGE";
    public const string Mask = "MASK";
}

/// <summary>
/// Recursos do Nano Banana 3 (imageConfig): fundo transparente e tarefas como a ampliacao. Modelos que nao os conhecem recebem o
/// pedido sem eles (o cliente repete sem esses campos quando o gateway recusa).
/// </summary>
public sealed record ImageOptions(bool TransparentBackground = false, string? Task = null)
{
    /// <summary>Ampliacao: so as imagens, sem texto nem proporcao (a do original e mantida). Saida 2K, 4K ou 8K.</summary>
    public const string Upscale = "UPSCALE";
    public static readonly ImageOptions None = new();
}

/// <summary>Uma mensagem de conversa (system, user, assistant) com imagens opcionais para visao/referencia.</summary>
public sealed record ChatMessage(string Role, string Content, IReadOnlyList<ImagePart>? Images = null);

/// <summary>O resultado de uma geracao de imagem.</summary>
public sealed record ImageResult(byte[] Bytes, string MimeType, string? Text);

/// <summary>O que os plugins precisam da IA. O resto (provedor, login, conta) e problema do gateway.</summary>
public interface IAiGateway
{
    Task<IReadOnlyList<string>> ListModelsAsync(CancellationToken cancel = default);

    /// <summary>Texto para texto (planejar). Devolve o conteudo da resposta.</summary>
    Task<string> ChatAsync(string model, string system, string user, CancellationToken cancel = default);

    /// <summary>Conversa multi-turno com suporte opcional a imagens (referencias, plantas, paginas de PDF).</summary>
    Task<string> ChatMessagesAsync(string model, IReadOnlyList<ChatMessage> messages, double temperature = 0.2, CancellationToken cancel = default)
    {
        var sys = string.Join("\n\n", messages.Where(m => m.Role == "system").Select(m => m.Content));
        var usr = string.Join("\n\n", messages.Where(m => m.Role != "system").Select(m => $"{m.Role}: {m.Content}"));
        return ChatAsync(model, sys, usr, cancel);
    }

    /// <summary>Imagens e texto para uma imagem (render, edicao).</summary>
    Task<ImageResult> GenerateImageAsync(string model, string prompt, IReadOnlyList<ImagePart> images, string? aspectRatio, string? imageSize, CancellationToken cancel = default);

    /// <summary>Com os recursos do Nano Banana 3. Quem nao os suporta ignora as opcoes (e o papel das imagens).</summary>
    Task<ImageResult> GenerateImageAsync(string model, string prompt, IReadOnlyList<ImagePart> images, string? aspectRatio, string? imageSize, ImageOptions options, CancellationToken cancel = default)
        => options.Task == ImageOptions.Upscale
            ? throw new AiException("Este provedor de IA não amplia imagens. Use o Nano Banana 3 pelo gateway (contas Antigravity).")
            : GenerateImageAsync(model, prompt, images, aspectRatio, imageSize, cancel);
}

/// <summary>Fala com o gateway local (CLIProxyAPI) pelas APIs compativeis com OpenAI e Gemini, sempre com o Bearer da sessao.</summary>
public sealed class AiClient : IAiGateway, IDisposable
{
    private readonly HttpClient _http;
    private readonly string _token;
    private readonly string _providerLabel;

    public AiClient(GatewayEndpoint endpoint, TimeSpan? timeout = null)
        : this(endpoint.BaseUrl, endpoint.ClientToken, timeout)
    {
    }

    public AiClient(string baseUrl, string clientToken, TimeSpan? timeout = null, bool sendGoogleKeyHeader = true, string? providerLabel = null)
    {
        _token = clientToken;
        _providerLabel = providerLabel ?? (sendGoogleKeyHeader ? "O gateway" : "A OpenAI");
        _http = new HttpClient { BaseAddress = new Uri(baseUrl), Timeout = timeout ?? TimeSpan.FromMinutes(10) };   // planta completa num modelo "high" passa de 5 min
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", clientToken);
        if (sendGoogleKeyHeader)
            _http.DefaultRequestHeaders.Add("x-goog-api-key", clientToken);
    }

    public async Task<IReadOnlyList<string>> ListModelsAsync(CancellationToken cancel = default)
    {
        var infos = await ListModelInfosAsync(cancel).ConfigureAwait(false);
        return infos.Select(m => m.Id).ToList();
    }

    public async Task<IReadOnlyList<ModelInfo>> ListModelInfosAsync(CancellationToken cancel = default)
    {
        var node = await SendAsync(HttpMethod.Get, "/v1/models", null, cancel).ConfigureAwait(false);
        var result = new List<ModelInfo>();
        foreach (var item in node?["data"] as JsonArray ?? [])
        {
            var id = item?["id"]?.GetValue<string>();
            if (string.IsNullOrEmpty(id)) continue;
            var owner = item?["owned_by"]?.GetValue<string>() ?? "";
            result.Add(new ModelInfo(id, owner));
        }
        return result;
    }

    public async Task<string> ChatAsync(string model, string system, string user, CancellationToken cancel = default) =>
        await ChatMessagesAsync(
            model,
            [new ChatMessage("system", system), new ChatMessage("user", user)],
            temperature: 0.1,
            cancel: cancel).ConfigureAwait(false);

    public async Task<string> ChatMessagesAsync(string model, IReadOnlyList<ChatMessage> messages, double temperature = 0.2, CancellationToken cancel = default)
    {
        var arr = new JsonArray();
        foreach (var msg in messages)
        {
            if (msg.Images is { Count: > 0 })
            {
                var parts = new JsonArray();
                if (!string.IsNullOrEmpty(msg.Content))
                    parts.Add(new JsonObject { ["type"] = "text", ["text"] = msg.Content });
                foreach (var img in msg.Images)
                {
                    if (!string.IsNullOrWhiteSpace(img.Label))
                        parts.Add(new JsonObject { ["type"] = "text", ["text"] = $"[{img.Label}]" });
                    var dataUrl = $"data:{img.MimeType};base64,{Convert.ToBase64String(img.Bytes)}";
                    parts.Add(new JsonObject
                    {
                        ["type"] = "image_url",
                        ["image_url"] = new JsonObject { ["url"] = dataUrl },
                    });
                }
                arr.Add(new JsonObject { ["role"] = msg.Role, ["content"] = parts });
            }
            else
            {
                arr.Add(new JsonObject { ["role"] = msg.Role, ["content"] = msg.Content });
            }
        }
        var body = new JsonObject
        {
            ["model"] = model,
            ["temperature"] = temperature,
            ["messages"] = arr,
        };
        var node = await SendAsync(HttpMethod.Post, "/v1/chat/completions", body, cancel).ConfigureAwait(false);
        var content = node?["choices"]?[0]?["message"]?["content"];
        var text = content is JsonValue v && v.TryGetValue<string>(out var s) ? s : content?.ToString();
        if (string.IsNullOrWhiteSpace(text)) throw new AiException("O modelo devolveu uma resposta vazia.");
        return text;
    }

    public Task<ImageResult> GenerateImageAsync(string model, string prompt, IReadOnlyList<ImagePart> images, string? aspectRatio, string? imageSize, CancellationToken cancel = default)
        => GenerateImageAsync(model, prompt, images, aspectRatio, imageSize, ImageOptions.None, cancel);

    /// <summary>
    /// Corpo do generateContent. Na ampliacao vao so as imagens (texto ou proporcao dao 400). Com <paramref name="extras"/> falso
    /// saem o fundo transparente e o papel das imagens (para gateways/modelos que os recusam).
    /// </summary>
    public static JsonObject BuildImageBody(string prompt, IReadOnlyList<ImagePart> images, string? aspectRatio, string? imageSize, ImageOptions options,
        bool includeImageConfig = true, bool extras = true)
    {
        var upscale = options.Task == ImageOptions.Upscale;
        var parts = new JsonArray();
        foreach (var image in images)
        {
            if (!upscale) parts.Add(new JsonObject { ["text"] = $"[{image.Label}]" });
            var part = new JsonObject
            {
                ["inlineData"] = new JsonObject { ["mimeType"] = image.MimeType, ["data"] = Convert.ToBase64String(image.Bytes) },
            };
            if (extras && !upscale && image.Reference is { Length: > 0 } reference)
                part["imageMetadata"] = new JsonObject { ["referenceType"] = reference };
            parts.Add(part);
        }
        if (!upscale) parts.Add(new JsonObject { ["text"] = prompt });

        var generation = new JsonObject { ["responseModalities"] = new JsonArray(upscale ? ["IMAGE"] : new JsonNode[] { "TEXT", "IMAGE" }) };
        var imageConfig = new JsonObject();
        if (upscale) imageConfig["task"] = ImageOptions.Upscale;
        if (includeImageConfig || upscale)
        {
            if (!upscale && !string.IsNullOrEmpty(aspectRatio)) imageConfig["aspectRatio"] = aspectRatio;
            if (!string.IsNullOrEmpty(imageSize)) imageConfig["imageSize"] = imageSize;
        }
        if (extras && options.TransparentBackground && !upscale) imageConfig["background"] = "TRANSPARENT";
        if (imageConfig.Count > 0) generation["imageConfig"] = imageConfig;
        return new JsonObject
        {
            ["contents"] = new JsonArray(new JsonObject { ["role"] = "user", ["parts"] = parts }),
            ["generationConfig"] = generation,
        };
    }

    /// <summary>O gateway ou o modelo recusou um campo novo (imageMetadata, background, task).</summary>
    private static bool RejectsExtras(AiException error) =>
        error.Status == 400
        && new[] { "imageMetadata", "image_metadata", "referenceType", "reference_type", "background" }
            .Any(word => error.Message.Contains(word, StringComparison.OrdinalIgnoreCase));

    public async Task<ImageResult> GenerateImageAsync(string model, string prompt, IReadOnlyList<ImagePart> images, string? aspectRatio, string? imageSize, ImageOptions options, CancellationToken cancel = default)
    {
        options ??= ImageOptions.None;
        if (IsOpenAiImageModel(model))
        {
            if (options.Task == ImageOptions.Upscale) throw new AiException("Os modelos gpt-image não ampliam imagens. Use o Nano Banana 3.");
            return await GenerateOpenAiImageAsync(model, prompt, images, aspectRatio, imageSize, cancel).ConfigureAwait(false);
        }

        var hasExtras = options.TransparentBackground || images.Any(i => i.Reference is not null);
        JsonObject BuildBody(bool includeImageConfig, bool extras = true) => BuildImageBody(prompt, images, aspectRatio, imageSize, options, includeImageConfig, extras);

        var path = $"/v1beta/models/{Uri.EscapeDataString(model)}:generateContent";
        JsonNode? node;
        try
        {
            try
            {
                node = await SendAsync(HttpMethod.Post, path, BuildBody(includeImageConfig: true), cancel).ConfigureAwait(false);
            }
            catch (AiException ex) when (hasExtras && options.Task is null && RejectsExtras(ex))
            {
                // Modelo/gateway sem os recursos do Nano Banana 3: o pedido de sempre (a composicao local continua garantindo a mascara).
                node = await SendAsync(HttpMethod.Post, path, BuildBody(includeImageConfig: true, extras: false), cancel).ConfigureAwait(false);
            }
        }
        catch (AiException ex) when (ex.Status == 400 && options.Task is null
            && (!string.IsNullOrEmpty(aspectRatio) || !string.IsNullOrEmpty(imageSize))
            && (ex.Message.Contains("aspect", StringComparison.OrdinalIgnoreCase)
                || ex.Message.Contains("image_config", StringComparison.OrdinalIgnoreCase)
                || ex.Message.Contains("imageConfig", StringComparison.OrdinalIgnoreCase)
                || ex.Message.Contains("image_size", StringComparison.OrdinalIgnoreCase)
                || ex.Message.Contains("imageSize", StringComparison.OrdinalIgnoreCase)))
        {
            // Alguns modelos/gateways nao suportam imageConfig (aspectRatio/imageSize): repete sem esse bloco.
            node = await SendAsync(HttpMethod.Post, path, BuildBody(includeImageConfig: false, extras: false), cancel).ConfigureAwait(false);
        }
        return ParseImage(node);
    }

    public static bool IsOpenAiImageModel(string model) =>
        model.StartsWith("gpt-image", StringComparison.OrdinalIgnoreCase)
        || model.StartsWith("dall-e", StringComparison.OrdinalIgnoreCase);

    private async Task<ImageResult> GenerateOpenAiImageAsync(string model, string prompt, IReadOnlyList<ImagePart> images, string? aspectRatio, string? imageSize, CancellationToken cancel)
    {
        if (images.Count > 0 && model.StartsWith("dall-e-3", StringComparison.OrdinalIgnoreCase))
            throw new AiException("O modelo dall-e-3 não aceita imagens de referência (camadas do Revit). Escolha um modelo Gemini de imagem, gpt-image-1 ou a conta Higgsfield.");

        var isDalle2 = model.StartsWith("dall-e-2", StringComparison.OrdinalIgnoreCase);
        var isDalle3 = model.StartsWith("dall-e-3", StringComparison.OrdinalIgnoreCase);
        var isGptImage = model.StartsWith("gpt-image", StringComparison.OrdinalIgnoreCase);

        // Deteccao dos fluxos do GB Render:
        // 1) Render completo (envia 0 clay, 1 color_id, 2 depth, 3 background, ...): OpenAI /v1/images/edits mistura
        //    as cores de todas as imagens de image[]; enviar o color_id arco-iris pinta o predio com cores aleatorias!
        //    Por isso mandamos SO o clay (+ swatches) com input_fidelity=high e materiais em texto limpo.
        // 2) Edicao localizada (0 previous_render + 1 edit_mask): OpenAI exige mascara RGBA no campo "mask" (alfa 0 = editar).
        var isBimFullRender = images.Any(i => i.Label.Contains("clay", StringComparison.OrdinalIgnoreCase))
                              && images.Any(i => i.Label.Contains("color_id", StringComparison.OrdinalIgnoreCase));
        var editMaskPart = images.FirstOrDefault(i => i.Label.Contains("edit_mask", StringComparison.OrdinalIgnoreCase));
        var isMaskedEdit = editMaskPart is not null && images.Any(i => i.Label.Contains("previous_render", StringComparison.OrdinalIgnoreCase));

        IReadOnlyList<ImagePart> effectiveImages = images;
        byte[]? alphaMaskPng = null;
        if (isBimFullRender)
        {
            effectiveImages = images.Where(i =>
                i.Label.Contains("clay", StringComparison.OrdinalIgnoreCase)
                || i.Label.Contains("swatch", StringComparison.OrdinalIgnoreCase)).ToList();
            prompt = AdaptPromptForOpenAiRender(prompt);
        }
        else if (isMaskedEdit && editMaskPart is not null)
        {
            effectiveImages = images.Where(i => !ReferenceEquals(i, editMaskPart)).ToList();
            alphaMaskPng = ConvertBinaryMaskToAlphaPng(editMaskPart.Bytes);
            prompt = AdaptPromptForOpenAiEdit(prompt);
        }

        var maxPrompt = isDalle2 ? 950 : isDalle3 ? 3800 : 30000;
        prompt = CompactPromptForLimit(prompt, maxPrompt);
        var size = isDalle2
            ? "1024x1024"
            : aspectRatio switch
            {
                "9:16" or "2:3" or "3:4" or "4:5" => "1024x1536",
                "16:9" or "3:2" or "4:3" or "5:4" or "21:9" => "1536x1024",
                _ => "1024x1024",
            };
        var quality = isGptImage
            ? imageSize switch
            {
                "1K" => "low",
                "4K" => "high",
                "2K" => "medium",
                _ => null,
            }
            : null;
        var path = effectiveImages.Count > 0 ? "/v1/images/edits" : "/v1/images/generations";

        HttpContent BuildRequestContent(bool includeInputFidelity, bool includeQuality)
        {
            if (effectiveImages.Count == 0)
            {
                var body = new JsonObject
                {
                    ["model"] = model,
                    ["prompt"] = prompt,
                    ["size"] = size,
                };
                if (includeQuality && quality is not null) body["quality"] = quality;
                if (model.StartsWith("dall-e", StringComparison.OrdinalIgnoreCase))
                    body["response_format"] = "b64_json";
                return new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
            }

            var form = new MultipartFormDataContent();
            form.Add(new StringContent(model), "model");
            form.Add(new StringContent(prompt), "prompt");
            form.Add(new StringContent(size), "size");
            if (includeQuality && quality is not null) form.Add(new StringContent(quality), "quality");
            if (includeInputFidelity && isGptImage) form.Add(new StringContent("high"), "input_fidelity");
            if (isDalle2)
            {
                form.Add(new StringContent("b64_json"), "response_format");
                var first = effectiveImages[0];
                var content = new ByteArrayContent(first.Bytes);
                content.Headers.ContentType = new MediaTypeHeaderValue(first.MimeType);
                form.Add(content, "image", first.Label + ".png");
            }
            else
            {
                foreach (var img in effectiveImages)
                {
                    var ext = img.MimeType.Contains("jpeg", StringComparison.OrdinalIgnoreCase) ? ".jpg" : ".png";
                    var content = new ByteArrayContent(img.Bytes);
                    content.Headers.ContentType = new MediaTypeHeaderValue(img.MimeType);
                    form.Add(content, "image[]", img.Label + ext);
                }
            }
            if (alphaMaskPng is not null)
            {
                var maskContent = new ByteArrayContent(alphaMaskPng);
                maskContent.Headers.ContentType = new MediaTypeHeaderValue("image/png");
                form.Add(maskContent, "mask", "mask.png");
            }
            return form;
        }

        async Task<ImageResult> SendOnce(bool includeInputFidelity, bool includeQuality)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = BuildRequestContent(includeInputFidelity, includeQuality) };
            HttpResponseMessage response;
            try
            {
                response = await _http.SendAsync(request, cancel).ConfigureAwait(false);
            }
            catch (HttpRequestException error)
            {
                throw new AiException("Nao foi possivel falar com o gateway de IA: " + Redactor.Scrub(error.Message, _token));
            }
            catch (TaskCanceledException) when (!cancel.IsCancellationRequested)
            {
                throw new AiException("O gateway de IA demorou demais para responder.");
            }

            using (response)
            {
                string text;
                try
                {
                    text = await response.Content.ReadAsStringAsync(cancel).ConfigureAwait(false);
                }
                catch (TaskCanceledException) when (!cancel.IsCancellationRequested)
                {
                    throw new AiException("O gateway de IA demorou demais para concluir a resposta.");
                }
                if (!response.IsSuccessStatusCode)
                    throw new AiException($"{_providerLabel} respondeu {(int)response.StatusCode}: {Redactor.Shorten(Redactor.Scrub(ErrorMessage(text), _token), 400)}", (int)response.StatusCode);
                JsonNode? node;
                try { node = JsonNode.Parse(text); }
                catch (JsonException) { throw new AiException("O gateway de IA devolveu uma resposta JSON invalida."); }
                var b64 = node?["data"]?[0]?["b64_json"]?.GetValue<string>();
                if (string.IsNullOrWhiteSpace(b64))
                    throw new AiException("O modelo de imagem nao devolveu dados base64 na resposta.");
                try
                {
                    var bytes = Convert.FromBase64String(b64);
                    return new ImageResult(bytes, DetectImageMime(bytes), null);
                }
                catch (FormatException)
                {
                    throw new AiException("O modelo devolveu uma imagem em base64 invalida.");
                }
            }
        }

        var useFidelity = isGptImage;
        var useQuality = quality is not null;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                return await SendOnce(useFidelity, useQuality).ConfigureAwait(false);
            }
            catch (AiException ex) when (ex.Status == 400 && useFidelity && ex.Message.Contains("input_fidelity", StringComparison.OrdinalIgnoreCase))
            {
                useFidelity = false;
            }
            catch (AiException ex) when (ex.Status == 400 && useQuality && ex.Message.Contains("quality", StringComparison.OrdinalIgnoreCase))
            {
                useQuality = false;
            }
        }
        return await SendOnce(useFidelity, useQuality).ConfigureAwait(false);
    }

    /// <summary>
    /// Adapta o prompt BIM para a OpenAI (que recebe apenas o clay + swatches, sem o mapa arco-iris color_id):
    /// remove referencias ao color_id e instrui fidelidade estrita a geometria do clay + materiais reais do manifesto.
    /// </summary>
    public static string AdaptPromptForOpenAiRender(string prompt)
    {
        const string manifestMarker = "\n\nManifest (JSON):\n";
        const string userMarker = "\n\nUser request: ";
        var mIdx = prompt.IndexOf(manifestMarker, StringComparison.Ordinal);
        var uIdx = mIdx >= 0 ? prompt.IndexOf(userMarker, mIdx + manifestMarker.Length, StringComparison.Ordinal) : -1;
        if (mIdx < 0 || uIdx <= mIdx) return prompt;

        var manifestText = prompt[(mIdx + manifestMarker.Length)..uIdx];
        var tail = prompt[uIdx..];
        var cleanManifest = manifestText;
        try
        {
            if (JsonNode.Parse(manifestText) is JsonObject root && root["scene_objects"] is JsonArray arr)
            {
                foreach (var obj in arr.OfType<JsonObject>())
                {
                    // Remove cores sinteticas do color_id para o modelo nunca pintar paredes com cores de mascara.
                    obj.Remove("mask_color");
                    obj.Remove("color_hex");
                    obj.Remove("color_rgb");
                    obj.Remove("element_ids");
                }
                cleanManifest = root.ToJsonString();
            }
        }
        catch (Exception) { }

        const string openAiContract = """
            You are rendering an architectural BIM view from the provided clay 3D geometry image.
            Strict rules:
            - Preserve the EXACT geometry, camera angle, framing, perspective, walls, openings, roofs, and proportions of the clay image pixel-for-pixel. Do NOT move, add, remove, rotate, or reshape any building element.
            - Transform the grey clay surfaces into realistic architectural materials (concrete, plaster, ceramic roof tiles, glass, wood, metal) according to the BIM manifest below. Use natural, realistic architectural colors — NEVER apply bright synthetic or rainbow colors.
            - Add photorealistic natural lighting, soft shadows, reflections, sky, and subtle ground context matching "target_environment" and the user request.
            Return one photorealistic architectural render with the exact same framing as the clay image.
            """;
        return openAiContract + manifestMarker + cleanManifest + tail;
    }

    /// <summary>Adapta o prompt de edicao localizada para a OpenAI (que usa o campo RGBA "mask" em vez de imagem binaria).</summary>
    public static string AdaptPromptForOpenAiEdit(string prompt) =>
        prompt.Replace(
            "Image [1] is a binary mask: white = the region to change",
            "Use the provided alpha mask: the transparent region is the ONLY area to change",
            StringComparison.OrdinalIgnoreCase)
        .Replace(
            "Change only the white region",
            "Change ONLY the masked transparent region",
            StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Converte uma mascara PNG binaria (branco > 127 = editar, preto = manter) em PNG RGBA para a OpenAI
    /// (alfa 0 transparente = editar, alfa 255 opaco = manter intacto).
    /// </summary>
    public static byte[]? ConvertBinaryMaskToAlphaPng(byte[] maskPng)
    {
        try
        {
            if (maskPng.Length < 33) return null;
            int pos = 8, width = 0, height = 0, bitDepth = 0, colorType = -1;
            using var idat = new MemoryStream();
            while (pos + 12 <= maskPng.Length)
            {
                var len = (int)((uint)(maskPng[pos] << 24) | (uint)(maskPng[pos + 1] << 16) | (uint)(maskPng[pos + 2] << 8) | maskPng[pos + 3]);
                var type = Encoding.ASCII.GetString(maskPng, pos + 4, 4);
                if (len < 0 || pos + 12 + len > maskPng.Length) return null;
                if (type == "IHDR" && len >= 13)
                {
                    width = (maskPng[pos + 8] << 24) | (maskPng[pos + 9] << 16) | (maskPng[pos + 10] << 8) | maskPng[pos + 11];
                    height = (maskPng[pos + 12] << 24) | (maskPng[pos + 13] << 16) | (maskPng[pos + 14] << 8) | maskPng[pos + 15];
                    bitDepth = maskPng[pos + 16];
                    colorType = maskPng[pos + 17];
                }
                else if (type == "IDAT") idat.Write(maskPng, pos + 8, len);
                else if (type == "IEND") break;
                pos += 12 + len;
            }
            if (width <= 0 || height <= 0 || bitDepth != 8 || colorType is not (0 or 2 or 6)) return null;
            var srcBpp = colorType switch { 0 => 1, 2 => 3, _ => 4 };
            var srcStride = width * srcBpp;
            var rawSrc = new byte[height * (1 + srcStride)];
            idat.Position = 0;
            using (var z = new ZLibStream(idat, CompressionMode.Decompress))
            {
                var total = 0;
                while (total < rawSrc.Length)
                {
                    var n = z.Read(rawSrc, total, rawSrc.Length - total);
                    if (n <= 0) break;
                    total += n;
                }
                if (total < rawSrc.Length) return null;
            }

            var rgbaStride = width * 4;
            var rawRgba = new byte[height * (1 + rgbaStride)];
            var prev = new byte[srcStride];
            var cur = new byte[srcStride];
            for (var y = 0; y < height; y++)
            {
                var filter = rawSrc[y * (1 + srcStride)];
                Buffer.BlockCopy(rawSrc, y * (1 + srcStride) + 1, cur, 0, srcStride);
                if (filter == 1)
                    for (var i = srcBpp; i < srcStride; i++) cur[i] = (byte)(cur[i] + cur[i - srcBpp]);
                else if (filter == 2)
                    for (var i = 0; i < srcStride; i++) cur[i] = (byte)(cur[i] + prev[i]);
                else if (filter == 3)
                    for (var i = 0; i < srcStride; i++) cur[i] = (byte)(cur[i] + (((i >= srcBpp ? cur[i - srcBpp] : 0) + prev[i]) >> 1));
                else if (filter == 4)
                    for (var i = 0; i < srcStride; i++)
                    {
                        int a = i >= srcBpp ? cur[i - srcBpp] : 0, b = prev[i], c = i >= srcBpp ? prev[i - srcBpp] : 0;
                        int p = a + b - c, pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
                        cur[i] = (byte)(cur[i] + (pa <= pb && pa <= pc ? a : pb <= pc ? b : c));
                    }

                var rowOff = y * (1 + rgbaStride);
                rawRgba[rowOff] = 0;
                for (var x = 0; x < width; x++)
                {
                    var lum = cur[x * srcBpp];
                    var dst = rowOff + 1 + x * 4;
                    rawRgba[dst] = 0;
                    rawRgba[dst + 1] = 0;
                    rawRgba[dst + 2] = 0;
                    // Branco (>127) = regiao a editar -> alfa 0 (transparente). Preto = manter -> alfa 255 (opaco).
                    rawRgba[dst + 3] = lum > 127 ? (byte)0 : (byte)255;
                }
                Buffer.BlockCopy(cur, 0, prev, 0, srcStride);
            }

            using var comp = new MemoryStream();
            using (var z = new ZLibStream(comp, CompressionLevel.Optimal, leaveOpen: true)) z.Write(rawRgba, 0, rawRgba.Length);
            using var outMs = new MemoryStream();
            outMs.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
            var ihdr = new byte[13];
            WriteBe(ihdr, 0, (uint)width);
            WriteBe(ihdr, 4, (uint)height);
            ihdr[8] = 8; ihdr[9] = 6; // 8-bit RGBA
            WritePngChunk(outMs, "IHDR", ihdr);
            WritePngChunk(outMs, "IDAT", comp.ToArray());
            WritePngChunk(outMs, "IEND", []);
            return outMs.ToArray();
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static void WriteBe(byte[] buf, int off, uint v)
    {
        buf[off] = (byte)(v >> 24); buf[off + 1] = (byte)(v >> 16); buf[off + 2] = (byte)(v >> 8); buf[off + 3] = (byte)v;
    }

    private static void WritePngChunk(Stream s, string type, byte[] data)
    {
        var len = new byte[4]; WriteBe(len, 0, (uint)data.Length); s.Write(len);
        var tb = Encoding.ASCII.GetBytes(type); s.Write(tb); s.Write(data);
        var crc = 0xFFFFFFFFu;
        foreach (var b in tb) { crc ^= b; for (var k = 0; k < 8; k++) crc = (crc & 1) != 0 ? 0xEDB88320u ^ (crc >> 1) : crc >> 1; }
        foreach (var b in data) { crc ^= b; for (var k = 0; k < 8; k++) crc = (crc & 1) != 0 ? 0xEDB88320u ^ (crc >> 1) : crc >> 1; }
        var cb = new byte[4]; WriteBe(cb, 0, crc ^ 0xFFFFFFFFu); s.Write(cb);
    }

    /// <summary>
    /// Reduz o prompt para caber no limite da API (ex.: 32.000 chars na OpenAI Images), preservando 100% do contrato e do
    /// pedido do usuario e mantendo os objetos do manifesto com maior cobertura na imagem.
    /// </summary>
    public static string CompactPromptForLimit(string prompt, int maxChars)
    {
        if (string.IsNullOrEmpty(prompt) || prompt.Length <= maxChars) return prompt;
        const string manifestMarker = "\n\nManifest (JSON):\n";
        const string userMarker = "\n\nUser request: ";
        var mIdx = prompt.IndexOf(manifestMarker, StringComparison.Ordinal);
        var uIdx = mIdx >= 0 ? prompt.IndexOf(userMarker, mIdx + manifestMarker.Length, StringComparison.Ordinal) : -1;
        if (mIdx >= 0 && uIdx > mIdx)
        {
            var head = prompt[..(mIdx + manifestMarker.Length)];
            var manifestText = prompt[(mIdx + manifestMarker.Length)..uIdx];
            var tail = prompt[uIdx..];
            var budget = maxChars - head.Length - tail.Length;
            if (budget > 200)
            {
                try
                {
                    if (JsonNode.Parse(manifestText) is JsonObject root && root["scene_objects"] is JsonArray arr)
                    {
                        var sorted = arr.OfType<JsonObject>()
                            .OrderByDescending(o => o["coverage"]?.GetValue<double>() ?? 0)
                            .Select(o => (JsonObject)o.DeepClone())
                            .ToList();
                        var total = sorted.Count;
                        var kept = new JsonArray();
                        root["scene_objects"] = kept;
                        var baseLen = root.ToJsonString().Length + 40;
                        foreach (var obj in sorted)
                        {
                            // Remove campos de diagnostico menos essenciais quando precisa compactar
                            obj.Remove("element_ids");
                            var itemLen = obj.ToJsonString().Length + 1;
                            if (baseLen + itemLen > budget) break;
                            kept.Add(obj);
                            baseLen += itemLen;
                        }
                        if (kept.Count < total)
                            root["omitted_small_objects"] = total - kept.Count;
                        var compacted = head + root.ToJsonString() + tail;
                        if (compacted.Length <= maxChars) return compacted;
                    }
                }
                catch (Exception)
                {
                }
            }
            // Se mesmo sem manifesto o head+tail exceder (ex.: dall-e-2 com 950 chars), prioriza o pedido do usuario.
            var shortUser = tail.TrimStart();
            var fallback = "Photorealistic architectural BIM render matching the clay geometry and materials. " + shortUser;
            return fallback.Length <= maxChars ? fallback : fallback[..Math.Max(0, maxChars - 3)] + "...";
        }
        return prompt[..Math.Max(0, maxChars - 3)] + "...";
    }

    public static string DetectImageMime(byte[] bytes)
    {
        if (bytes.Length >= 8 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47)
            return "image/png";
        if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
            return "image/jpeg";
        if (bytes.Length >= 12 && bytes[0] == (byte)'R' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F' && bytes[3] == (byte)'F'
            && bytes[8] == (byte)'W' && bytes[9] == (byte)'E' && bytes[10] == (byte)'B' && bytes[11] == (byte)'P')
            return "image/webp";
        return "image/png";
    }

    /// <summary>Extrai a primeira imagem (e o texto) de uma resposta do generateContent.</summary>
    public static ImageResult ParseImage(JsonNode? response)
    {
        var text = new StringBuilder();
        byte[]? bytes = null;
        var mime = "image/png";
        foreach (var candidate in response?["candidates"] as JsonArray ?? [])
        {
            foreach (var part in candidate?["content"]?["parts"] as JsonArray ?? [])
            {
                if (part?["text"] is JsonNode t) text.Append(t.ToString());
                var inline = part?["inlineData"] ?? part?["inline_data"];
                if (bytes is null && inline?["data"] is JsonNode data)
                {
                    try
                    {
                        bytes = Convert.FromBase64String(data.GetValue<string>());
                    }
                    catch (Exception ex) when (ex is FormatException or InvalidOperationException)
                    {
                        throw new AiException("O modelo devolveu uma imagem em base64 invalida.");
                    }
                    mime = (inline["mimeType"] ?? inline["mime_type"])?.GetValue<string>() ?? mime;
                }
            }
        }
        if (bytes is null)
        {
            var reason = response?["promptFeedback"]?["blockReason"]?.ToString();
            throw new AiException(reason is null
                ? "O modelo nao devolveu imagem." + (text.Length > 0 ? " Resposta: " + Redactor.Shorten(text.ToString(), 300) : "")
                : $"O modelo recusou o pedido ({reason}).");
        }
        return new ImageResult(bytes, mime, text.Length > 0 ? text.ToString() : null);
    }

    /// <summary>Tentativas quando o Google pede para verificar uma das contas (o gateway passa para a proxima conta).</summary>
    public const int AccountValidationAttempts = 3;

    /// <summary>"Verify your account to continue" (VALIDATION_REQUIRED): a conta usada precisa ser confirmada no Google.</summary>
    public static bool IsAccountValidation(AiException error) =>
        error.Status == 403
        && (error.Message.Contains("Verify your account", StringComparison.OrdinalIgnoreCase)
            || error.Message.Contains("VALIDATION_REQUIRED", StringComparison.OrdinalIgnoreCase));

    public const string AccountValidationMessage =
        "O Google pediu para verificar uma das contas conectadas (\"Verify your account to continue\") e nenhuma outra conta conseguiu atender. "
        + "Entre nessa conta do Google no navegador (gemini.google.com ou Antigravity) e conclua a verificação, ou desconecte-a em Configurar IA.";

    private async Task<JsonNode?> SendAsync(HttpMethod method, string path, JsonNode? body, CancellationToken cancel)
    {
        // O gateway 8.1.19 nao troca de conta quando o Google pede verificacao, mas marca a conta e usa outra no pedido seguinte.
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await SendOnceAsync(method, path, body, cancel).ConfigureAwait(false);
            }
            catch (AiException error) when (IsAccountValidation(error))
            {
                if (attempt >= AccountValidationAttempts) throw new AiException(AccountValidationMessage, error.Status);
            }
        }
    }

    private async Task<JsonNode?> SendOnceAsync(HttpMethod method, string path, JsonNode? body, CancellationToken cancel)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null) request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, cancel).ConfigureAwait(false);
        }
        catch (HttpRequestException error)
        {
            throw new AiException("Nao foi possivel falar com o gateway de IA: " + Redactor.Scrub(error.Message, _token));
        }
        catch (TaskCanceledException) when (!cancel.IsCancellationRequested)
        {
            throw new AiException("O gateway de IA demorou demais para responder.");
        }
        using (response)
        {
            string text;
            try
            {
                text = await response.Content.ReadAsStringAsync(cancel).ConfigureAwait(false);
            }
            catch (TaskCanceledException) when (!cancel.IsCancellationRequested)
            {
                throw new AiException("O gateway de IA demorou demais para concluir a resposta.");
            }
            if (!response.IsSuccessStatusCode)
                throw new AiException($"{_providerLabel} respondeu {(int)response.StatusCode}: {Redactor.Shorten(Redactor.Scrub(ErrorMessage(text), _token), 400)}", (int)response.StatusCode);
            if (string.IsNullOrWhiteSpace(text)) return null;
            try
            {
                return JsonNode.Parse(text);
            }
            catch (JsonException)
            {
                throw new AiException("O gateway de IA devolveu uma resposta JSON invalida.");
            }
        }
    }

    private static string ErrorMessage(string text)
    {
        try
        {
            var node = JsonNode.Parse(text);
            return node?["error"]?["message"]?.ToString() ?? node?["error"]?.ToString() ?? node?["message"]?.ToString() ?? text;
        }
        catch (JsonException)
        {
            return text;
        }
    }

    /// <summary>Traduz erros crus do gateway (503 auth_not_found, 429 cota, 401/403, 404) em orientacao util ao usuario.</summary>
    public static string DescribeError(Exception error)
    {
        var text = (error.Message ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
        var digest = text.Length <= 280 ? text : text[..280] + "...";
        if (text.Contains("auth_not_found", StringComparison.OrdinalIgnoreCase)
            || text.Contains("no auth available", StringComparison.OrdinalIgnoreCase))
        {
            var codexHint = text.Contains("codex", StringComparison.OrdinalIgnoreCase) || text.Contains("gpt-image", StringComparison.OrdinalIgnoreCase)
                ? " Modelos gpt-image exigem chave de API da OpenAI (assinatura ChatGPT/Codex não libera geração de imagens neste endpoint)."
                : "";
            return "Nenhuma conta ou chave compatível foi encontrada para este modelo." + codexHint
                 + " Escolha outro modelo de imagem (Gemini/Antigravity ou Higgsfield) ou configure a chave correspondente em \"Configurar IA…\"."
                 + Environment.NewLine + Environment.NewLine + "Detalhe do gateway: " + digest;
        }
        if (text.Contains("429") || text.Contains("quota", StringComparison.OrdinalIgnoreCase)
            || text.Contains("cooling down", StringComparison.OrdinalIgnoreCase)
            || text.Contains("RESOURCE_EXHAUSTED", StringComparison.OrdinalIgnoreCase))
            return "O provedor recusou por limite de uso (cota esgotada para este modelo). Escolha outro modelo ou tente de novo quando a cota voltar."
                 + Environment.NewLine + Environment.NewLine + "Detalhe do provedor: " + digest;
        if (text.Contains("401") || text.Contains("403") || text.Contains("Unauthorized", StringComparison.OrdinalIgnoreCase))
            return "O provedor recusou a autenticação. Abra \"Configurar IA…\" e reconecte a conta ou verifique a chave de API."
                 + Environment.NewLine + Environment.NewLine + "Detalhe: " + digest;
        if (text.Contains("404") || text.Contains("model_not_found", StringComparison.OrdinalIgnoreCase))
            return "O modelo selecionado não está disponível no provedor atual. Atualize a lista de modelos e escolha outro."
                 + Environment.NewLine + Environment.NewLine + "Detalhe: " + digest;
        return digest;
    }

    public void Dispose() => _http.Dispose();
}
