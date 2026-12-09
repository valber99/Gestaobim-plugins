using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Gestaobim.Ai;
using Xunit;

namespace GBAi.Shared.Tests;

/// <summary>Um "gateway" falso em 127.0.0.1 que grava o que recebeu e responde com o que o teste mandar.</summary>
internal sealed class FakeGateway : IDisposable
{
    private readonly HttpListener _listener = new();
    private readonly Task _loop;
    public List<(string Method, string Path, string? Auth, string? GoogKey, string Body)> Requests { get; } = [];
    public Func<string, string, (int Status, string Body)> Responder { get; set; } = (_, _) => (200, "{}");
    public string BaseUrl { get; }

    public FakeGateway()
    {
        var port = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        port.Start();
        var number = ((IPEndPoint)port.LocalEndpoint).Port;
        port.Stop();
        BaseUrl = $"http://127.0.0.1:{number}";
        _listener.Prefixes.Add(BaseUrl + "/");
        _listener.Start();
        _loop = Task.Run(async () =>
        {
            while (_listener.IsListening)
            {
                HttpListenerContext ctx;
                try { ctx = await _listener.GetContextAsync(); }
                catch (Exception) { return; }
                var body = await new StreamReader(ctx.Request.InputStream, Encoding.UTF8).ReadToEndAsync();
                lock (Requests)
                    Requests.Add((ctx.Request.HttpMethod, ctx.Request.Url!.AbsolutePath, ctx.Request.Headers["Authorization"], ctx.Request.Headers["x-goog-api-key"], body));
                var (status, text) = Responder(ctx.Request.Url!.AbsolutePath, body);
                ctx.Response.StatusCode = status;
                ctx.Response.ContentType = "application/json";
                var bytes = Encoding.UTF8.GetBytes(text);
                await ctx.Response.OutputStream.WriteAsync(bytes);
                ctx.Response.Close();
            }
        });
    }

    public void Dispose()
    {
        _listener.Stop();
        _listener.Close();
        try { _loop.Wait(1000); } catch (Exception) { }
    }
}

public class AiClientTests
{
    private const string Token = "tok-0123456789abcdef";

    [Fact]
    public async Task ListsModelsWithBearer()
    {
        using var fake = new FakeGateway { Responder = (_, _) => (200, """{"object":"list","data":[{"id":"a"},{"id":"gemini-x-image"}]}""") };
        using var client = new AiClient(fake.BaseUrl, Token);
        var models = await client.ListModelsAsync();
        Assert.Equal(["a", "gemini-x-image"], models);
        Assert.Equal($"Bearer {Token}", fake.Requests[0].Auth);
        Assert.Equal("/v1/models", fake.Requests[0].Path);
    }

    [Fact]
    public async Task ChatSendsSystemAndUserAndReturnsContent()
    {
        using var fake = new FakeGateway { Responder = (_, _) => (200, """{"choices":[{"message":{"content":"{\"chains\":[]}"}}]}""") };
        using var client = new AiClient(fake.BaseUrl, Token);
        var text = await client.ChatAsync("modelo-1", "regras", "cote isso");
        Assert.Equal("{\"chains\":[]}", text);
        var sent = JsonNode.Parse(fake.Requests[0].Body)!;
        Assert.Equal("modelo-1", sent["model"]!.GetValue<string>());
        Assert.Equal("system", sent["messages"]![0]!["role"]!.GetValue<string>());
        Assert.Equal("cote isso", sent["messages"]![1]!["content"]!.GetValue<string>());
        Assert.Equal("/v1/chat/completions", fake.Requests[0].Path);
    }

    [Fact]
    public async Task ChatMessagesSendsMultimodalImageUrlAndHistory()
    {
        using var fake = new FakeGateway { Responder = (_, _) => (200, """{"choices":[{"message":{"content":"plan \"A\" {}"}}]}""") };
        using var client = new AiClient(fake.BaseUrl, Token);
        var img = new ImagePart("ref_1", "image/png", [1, 2, 3, 4]);
        var text = await client.ChatMessagesAsync("modelo-v",
        [
            new ChatMessage("system", "voce escreve archlang"),
            new ChatMessage("user", "baseie-se nesta imagem", [img]),
            new ChatMessage("assistant", "ok"),
            new ChatMessage("user", "gere 4 opcoes"),
        ], temperature: 0.4);
        Assert.Equal("plan \"A\" {}", text);
        var sent = JsonNode.Parse(fake.Requests[0].Body)!;
        Assert.Equal(0.4, sent["temperature"]!.GetValue<double>(), 3);
        var userParts = sent["messages"]![1]!["content"]!.AsArray();
        Assert.Equal("text", userParts[0]!["type"]!.GetValue<string>());
        Assert.Equal("[ref_1]", userParts[1]!["text"]!.GetValue<string>());
        Assert.Equal("image_url", userParts[2]!["type"]!.GetValue<string>());
        Assert.StartsWith("data:image/png;base64,", userParts[2]!["image_url"]!["url"]!.GetValue<string>());
        Assert.Equal("assistant", sent["messages"]![2]!["role"]!.GetValue<string>());
    }

    private const string VerifyBody = """{"error":{"code":403,"message":"Verify your account to continue.","status":"PERMISSION_DENIED"}}""";

    [Fact]
    public async Task AccountVerificationIsRetriedOnTheNextAccount()
    {
        var calls = 0;
        using var fake = new FakeGateway
        {
            Responder = (_, _) => ++calls == 1
                ? (403, VerifyBody)
                : (200, """{"candidates":[{"content":{"parts":[{"inlineData":{"mimeType":"image/png","data":"AQID"}}]}}]}"""),
        };
        using var client = new AiClient(fake.BaseUrl, Token);
        var result = await client.GenerateImageAsync("gemini-nano-banana-3", "render", [], "16:9", "2K");
        Assert.Equal([1, 2, 3], result.Bytes);
        Assert.Equal(2, fake.Requests.Count);
    }

    [Fact]
    public async Task AccountVerificationEverywhereGivesAClearMessage()
    {
        using var fake = new FakeGateway { Responder = (_, _) => (403, VerifyBody) };
        using var client = new AiClient(fake.BaseUrl, Token);
        var error = await Assert.ThrowsAsync<AiException>(() => client.GenerateImageAsync("gemini-nano-banana-3", "render", [], "16:9", "2K"));
        Assert.Equal(AiClient.AccountValidationMessage, error.Message);
        Assert.Equal(AiClient.AccountValidationAttempts, fake.Requests.Count);
    }

    private const string OkImage = """{"candidates":[{"content":{"parts":[{"inlineData":{"mimeType":"image/png","data":"AQID"}}]}}]}""";

    [Fact]
    public void UpscaleBodyHasOnlyTheImageAndTheTask()
    {
        var body = AiClient.BuildImageBody("ignorado", [new ImagePart("0 render", "image/png", [1, 2, 3], ImagePart.BaseImage)], "16:9", "4K",
            new ImageOptions(Task: ImageOptions.Upscale));
        var parts = body["contents"]![0]!["parts"]!.AsArray();
        var part = Assert.Single(parts);
        Assert.NotNull(part!["inlineData"]);
        Assert.Null(part["imageMetadata"]);
        var config = body["generationConfig"]!["imageConfig"]!;
        Assert.Equal("UPSCALE", config["task"]!.ToString());
        Assert.Equal("4K", config["imageSize"]!.ToString());
        Assert.Null(config["aspectRatio"]);
    }

    [Fact]
    public void MaskEditAndTransparencyGoInTheBody()
    {
        IReadOnlyList<ImagePart> images = [new("0 base", "image/png", [1], ImagePart.BaseImage), new("1 mask", "image/png", [2], ImagePart.Mask)];
        var body = AiClient.BuildImageBody("edite", images, "16:9", "2K", new ImageOptions(TransparentBackground: true));
        var json = body.ToJsonString();
        Assert.Contains("\"referenceType\":\"BASE_IMAGE\"", json);
        Assert.Contains("\"referenceType\":\"MASK\"", json);
        Assert.Equal("TRANSPARENT", body["generationConfig"]!["imageConfig"]!["background"]!.ToString());

        var plain = AiClient.BuildImageBody("edite", images, "16:9", "2K", new ImageOptions(TransparentBackground: true), extras: false).ToJsonString();
        Assert.DoesNotContain("referenceType", plain);
        Assert.DoesNotContain("TRANSPARENT", plain);
        Assert.Contains("16:9", plain);
    }

    [Fact]
    public async Task AGatewayThatRejectsTheNewFieldsGetsThePlainRequest()
    {
        using var fake = new FakeGateway
        {
            Responder = (_, body) => body.Contains("referenceType")
                ? (400, """{"error":{"message":"Invalid JSON payload received. Unknown name \"imageMetadata\""}}""")
                : (200, OkImage),
        };
        using var client = new AiClient(fake.BaseUrl, Token);
        var result = await client.GenerateImageAsync("gemini-nano-banana-3", "edite", [new ImagePart("0", "image/png", [1], ImagePart.BaseImage)], "16:9", "2K",
            ImageOptions.None);
        Assert.Equal([1, 2, 3], result.Bytes);
        Assert.Equal(2, fake.Requests.Count);
        Assert.DoesNotContain("referenceType", fake.Requests[1].Body);
    }

    [Fact]
    public async Task ARejectedUpscaleIsNotRetriedAsARender()
    {
        using var fake = new FakeGateway { Responder = (_, _) => (400, """{"error":{"message":"aspectRatio is not supported for task UPSCALE"}}""") };
        using var client = new AiClient(fake.BaseUrl, Token);
        await Assert.ThrowsAsync<AiException>(() => client.GenerateImageAsync("gemini-nano-banana-3", "", [new ImagePart("0", "image/png", [1])], null, "4K",
            new ImageOptions(Task: ImageOptions.Upscale)));
        Assert.Single(fake.Requests);
    }

    [Fact]
    public async Task OtherForbiddenErrorsAreNotRetried()
    {
        using var fake = new FakeGateway { Responder = (_, _) => (403, """{"error":{"message":"permission denied"}}""") };
        using var client = new AiClient(fake.BaseUrl, Token);
        await Assert.ThrowsAsync<AiException>(() => client.GenerateImageAsync("gemini-nano-banana-3", "render", [], "16:9", "2K"));
        Assert.Single(fake.Requests);
    }

    [Fact]
    public async Task GenerateImageSendsLabeledPartsAndParsesInlineData()
    {
        var png = new byte[] { 0x89, 0x50, 0x4E, 0x47, 1, 2, 3 };
        using var fake = new FakeGateway
        {
            Responder = (_, _) => (200, """{"candidates":[{"content":{"parts":[{"text":"pronto"},{"inlineData":{"mimeType":"image/png","data":"PNGDATA"}}]}}]}""".Replace("PNGDATA", Convert.ToBase64String(png))),
        };
        using var client = new AiClient(fake.BaseUrl, Token);
        var result = await client.GenerateImageAsync("gemini-img", "faca o render", [new ImagePart("clay", "image/png", [1, 2, 3, 4])], "16:9", "2K");
        Assert.Equal(png, result.Bytes);
        Assert.Equal("pronto", result.Text);
        Assert.Equal("/v1beta/models/gemini-img:generateContent", fake.Requests[0].Path);
        Assert.Equal(Token, fake.Requests[0].GoogKey);
        var sent = JsonNode.Parse(fake.Requests[0].Body)!;
        var parts = sent["contents"]![0]!["parts"]!.AsArray();
        Assert.Equal("[clay]", parts[0]!["text"]!.GetValue<string>());
        Assert.Equal(Convert.ToBase64String([1, 2, 3, 4]), parts[1]!["inlineData"]!["data"]!.GetValue<string>());
        Assert.Equal("faca o render", parts[^1]!["text"]!.GetValue<string>());
        Assert.Equal("16:9", sent["generationConfig"]!["imageConfig"]!["aspectRatio"]!.GetValue<string>());
    }

    [Fact]
    public void ParseImageReportsBlockReasonAndMissingImage()
    {
        var blocked = Assert.Throws<AiException>(() => AiClient.ParseImage(JsonNode.Parse("""{"promptFeedback":{"blockReason":"SAFETY"}}""")));
        Assert.Contains("SAFETY", blocked.Message);
        var none = Assert.Throws<AiException>(() => AiClient.ParseImage(JsonNode.Parse("""{"candidates":[{"content":{"parts":[{"text":"so texto"}]}}]}""")));
        Assert.Contains("so texto", none.Message);
        var snake = AiClient.ParseImage(JsonNode.Parse("""{"candidates":[{"content":{"parts":[{"inline_data":{"mime_type":"image/jpeg","data":"AQID"}}]}}]}"""));
        Assert.Equal("image/jpeg", snake.MimeType);
        Assert.Equal([1, 2, 3], snake.Bytes);
    }

    [Fact]
    public async Task HttpErrorsCarryStatusAndNeverEchoTheToken()
    {
        using var fake = new FakeGateway { Responder = (_, _) => (401, """{"error":{"message":"chave invalida TOKEN e Bearer abcdefghijklmnop99"}}""".Replace("TOKEN", Token)) };
        using var client = new AiClient(fake.BaseUrl, Token);
        var error = await Assert.ThrowsAsync<AiException>(() => client.ListModelsAsync());
        Assert.Equal(401, error.Status);
        Assert.DoesNotContain(Token, error.Message);
        Assert.DoesNotContain("abcdefghijklmnop99", error.Message);
    }

    [Fact]
    public async Task ConnectionRefusedBecomesAiException()
    {
        using var client = new AiClient("http://127.0.0.1:1", Token);
        await Assert.ThrowsAsync<AiException>(() => client.ListModelsAsync());
    }

    [Fact]
    public async Task EmptyChatAnswerIsAnError()
    {
        using var fake = new FakeGateway { Responder = (_, _) => (200, """{"choices":[{"message":{"content":""}}]}""") };
        using var client = new AiClient(fake.BaseUrl, Token);
        await Assert.ThrowsAsync<AiException>(() => client.ChatAsync("m", "s", "u"));
    }

    [Fact]
    public async Task OpenAiImageGenerationUsesJsonWhenNoInputImages()
    {
        var png = new byte[] { 0x89, 0x50, 0x4E, 0x47, 1, 2 };
        using var fake = new FakeGateway
        {
            Responder = (_, _) => (200, """{"data":[{"b64_json":"DATA"}]}""".Replace("DATA", Convert.ToBase64String(png))),
        };
        using var client = new AiClient(fake.BaseUrl, Token);
        var result = await client.GenerateImageAsync("gpt-image-1", "casa moderna", [], "16:9", "2K");
        Assert.Equal(png, result.Bytes);
        Assert.Equal("/v1/images/generations", fake.Requests[0].Path);
        var sent = JsonNode.Parse(fake.Requests[0].Body)!;
        Assert.Equal("gpt-image-1", sent["model"]!.GetValue<string>());
        Assert.Equal("1536x1024", sent["size"]!.GetValue<string>());
    }

    [Fact]
    public async Task OpenAiInvalidBase64ThrowsAiException()
    {
        using var fake = new FakeGateway { Responder = (_, _) => (200, """{"data":[{"b64_json":"!!!invalido!!!"}]}""") };
        using var client = new AiClient(fake.BaseUrl, Token);
        await Assert.ThrowsAsync<AiException>(() => client.GenerateImageAsync("gpt-image-1", "teste", [], "1:1", null));
    }

    [Fact]
    public void PickModelRecognizesDallEAndImagenAsImageModels()
    {
        var models = new[] { "imagen-3.0-generate", "dall-e-3", "gpt-4o" };
        Assert.Equal("gpt-4o", AiSettings.PickModel(models, image: false));
        Assert.Equal("imagen-3.0-generate", AiSettings.PickModel(models, image: true));
        Assert.Equal("dall-e-3", AiSettings.PickModel(["dall-e-3"], image: true));
        Assert.Equal("", AiSettings.PickModel(["dall-e-3", "imagen-3.0"], image: false));
    }

    [Fact]
    public async Task ListModelInfosParsesOwnedByMetadata()
    {
        using var fake = new FakeGateway
        {
            Responder = (_, _) => (200, """{"object":"list","data":[{"id":"gemini-2.5-flash-image","owned_by":"google"},{"id":"gpt-image-2","owned_by":"openai"}]}"""),
        };
        using var client = new AiClient(fake.BaseUrl, Token);
        var infos = await client.ListModelInfosAsync();
        Assert.Equal(2, infos.Count);
        Assert.Equal("gemini-2.5-flash-image", infos[0].Id);
        Assert.Equal("google", infos[0].OwnedBy);
        Assert.Equal("gpt-image-2", infos[1].Id);
        Assert.Equal("openai", infos[1].OwnedBy);
    }

    [Fact]
    public async Task OpenAiImageGenerationPassesQualityAndDetectsMime()
    {
        var jpeg = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 1, 2 };
        using var fake = new FakeGateway
        {
            Responder = (_, _) => (200, """{"data":[{"b64_json":"DATA"}]}""".Replace("DATA", Convert.ToBase64String(jpeg))),
        };
        using var client = new AiClient(fake.BaseUrl, Token);
        var result = await client.GenerateImageAsync("gpt-image-1", "casa moderna", [], "16:9", "4K");
        Assert.Equal("image/jpeg", result.MimeType);
        var sent = JsonNode.Parse(fake.Requests[0].Body)!;
        Assert.Equal("high", sent["quality"]!.GetValue<string>());

        var webp = new byte[] { (byte)'R', (byte)'I', (byte)'F', (byte)'F', 0, 0, 0, 0, (byte)'W', (byte)'E', (byte)'B', (byte)'P' };
        Assert.Equal("image/webp", AiClient.DetectImageMime(webp));
        Assert.Equal("image/png", AiClient.DetectImageMime([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]));
    }

    [Fact]
    public async Task OpenAiDalle3WithReferenceImagesFailsBeforeCallingGateway()
    {
        using var fake = new FakeGateway { Responder = (_, _) => (200, "{}") };
        using var client = new AiClient(fake.BaseUrl, Token);
        var ex = await Assert.ThrowsAsync<AiException>(() =>
            client.GenerateImageAsync("dall-e-3", "render", [new ImagePart("0 clay", "image/png", [1, 2, 3])], "16:9", "2K"));
        Assert.Contains("dall-e-3", ex.Message);
        Assert.Empty(fake.Requests);
    }

    [Fact]
    public async Task OpenAiDalle2WithReferenceImagesUsesSingleImageField()
    {
        var png = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
        using var fake = new FakeGateway
        {
            Responder = (_, _) => (200, """{"data":[{"b64_json":"DATA"}]}""".Replace("DATA", Convert.ToBase64String(png))),
        };
        using var client = new AiClient(fake.BaseUrl, Token);
        var result = await client.GenerateImageAsync("dall-e-2", "render", [new ImagePart("0 clay", "image/png", png)], "16:9", "2K");
        Assert.Equal("image/png", result.MimeType);
        Assert.Equal("/v1/images/edits", fake.Requests[0].Path);
        Assert.Contains("name=image;", fake.Requests[0].Body.Replace("\"", ""));
        Assert.DoesNotContain("image[]", fake.Requests[0].Body);
    }

    [Fact]
    public void DescribeErrorExplainsCommonGatewayFailures()
    {
        var authNotFound = AiClient.DescribeError(new AiException("O gateway respondeu 503: auth_not_found: no auth available (providers=codex, model=gpt-image-2)", 503));
        Assert.Contains("chave de API da OpenAI", authNotFound);
        Assert.Contains("Gemini", authNotFound);

        var quota = AiClient.DescribeError(new AiException("O gateway respondeu 429: RESOURCE_EXHAUSTED", 429));
        Assert.Contains("cota esgotada", quota);

        var unauth = AiClient.DescribeError(new AiException("O gateway respondeu 401: Unauthorized", 401));
        Assert.Contains("autenticação", unauth);

        var notFound = AiClient.DescribeError(new AiException("O gateway respondeu 404: model_not_found", 404));
        Assert.Contains("não está disponível", notFound);
    }

    [Fact]
    public void ImageModelWarningCatchesInvalidOrIncompatibleModels()
    {
        Assert.Null(AiSettings.ImageModelWarning("", ["gemini-2.5-flash-image"], hasOpenAiKey: false));
        Assert.Null(AiSettings.ImageModelWarning("gemini-2.5-flash-image", ["gemini-2.5-flash-image"], hasOpenAiKey: false));
        Assert.Contains("texto", AiSettings.ImageModelWarning("gpt-5", ["gpt-5"], hasOpenAiKey: true)!);
        Assert.Contains("texto", AiSettings.ImageModelWarning("dall-e-3", ["dall-e-3"], hasOpenAiKey: true)!);
        Assert.Contains("OpenAI", AiSettings.ImageModelWarning("gpt-image-2", ["gpt-image-2"], hasOpenAiKey: false)!);
        Assert.Null(AiSettings.ImageModelWarning("gpt-image-2", ["gpt-image-2"], hasOpenAiKey: true));
        Assert.Contains("não apareceu", AiSettings.ImageModelWarning("flux-pro", ["gemini-2.5-flash-image"], hasOpenAiKey: false)!);
    }

    [Fact]
    public void PickModelSkipsGptImageWithoutOpenAiKeyWhenOtherImageModelExists()
    {
        var models = new[] { "gpt-image-2", "flux-pro", "gpt-5" };
        Assert.Equal("flux-pro", AiSettings.PickModel(models, image: true, hasOpenAiKey: false));
        Assert.Equal("gpt-image-2", AiSettings.PickModel(["gpt-image-2", "gpt-5"], image: true, hasOpenAiKey: false));
        Assert.Equal("gemini-2.5-flash-image", AiSettings.PickModel(["gpt-image-2", "gemini-2.5-flash-image"], image: true, hasOpenAiKey: true));
    }

    [Fact]
    public async Task RoutedAiGatewayHonorsExplicitChoiceBetweenGatewayAndOpenAiDirect()
    {
        var png = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
        using var gatewayFake = new FakeGateway { Responder = (_, _) => (200, """{"data":[{"b64_json":"DATA"}]}""".Replace("DATA", Convert.ToBase64String(png))) };
        using var openAiFake = new FakeGateway { Responder = (_, _) => (200, """{"data":[{"b64_json":"DATA"}]}""".Replace("DATA", Convert.ToBase64String(png))) };
        // 1) ImageProvider = "openai": vai direto na API da OpenAI (sem x-goog-api-key)
        var directSettings = new AiSettings { ImageProvider = "openai", OpenAiImageModel = "gpt-image-2" };
        directSettings.Keys["codex"] = "sk-openai-direct-key";
        using (var routed = new RoutedAiGateway(new AiClient(gatewayFake.BaseUrl, Token), directSettings,
            openAiDirect: key => new AiClient(openAiFake.BaseUrl, key, sendGoogleKeyHeader: false)))
        {
            var result = await routed.GenerateImageAsync("gpt-image-2", "render casa", [new ImagePart("0 clay", "image/png", png)], "16:9", "2K");
            Assert.Equal(png, result.Bytes);
            Assert.Empty(gatewayFake.Requests);
            var req = Assert.Single(openAiFake.Requests);
            Assert.Equal("/v1/images/edits", req.Path);
            Assert.Equal("Bearer sk-openai-direct-key", req.Auth);
            Assert.Null(req.GoogKey);
        }

        // 2) ImageProvider = "" (Gateway local): respeita a escolha e chama o gateway mesmo havendo chave OpenAI
        var gatewaySettings = new AiSettings { ImageProvider = "" };
        gatewaySettings.Keys["codex"] = "sk-openai-direct-key";
        using (var routed = new RoutedAiGateway(new AiClient(gatewayFake.BaseUrl, Token), gatewaySettings,
            openAiDirect: _ => throw new InvalidOperationException("nao deve chamar direto")))
        {
            var result = await routed.GenerateImageAsync("gpt-image-2", "render casa", [new ImagePart("0 clay", "image/png", png)], "16:9", "2K");
            Assert.Equal(png, result.Bytes);
            Assert.Single(gatewayFake.Requests);
        }

        // 3) ImageProvider = "openai" sem chave configurada: erro claro
        var missingKeySettings = new AiSettings { ImageProvider = "openai" };
        using (var routed = new RoutedAiGateway(new AiClient(gatewayFake.BaseUrl, Token), missingKeySettings))
        {
            var ex = await Assert.ThrowsAsync<AiException>(() =>
                routed.GenerateImageAsync("gpt-image-2", "render casa", [], "16:9", "2K"));
            Assert.Contains("chave de API da OpenAI", ex.Message);
        }
    }

    [Fact]
    public void CompactPromptForLimitShrinksHugeManifestKeepingTopObjectsAndUserRequest()
    {
        var objects = new JsonArray();
        for (var i = 0; i < 450; i++)
        {
            objects.Add(new JsonObject
            {
                ["id"] = $"elem_{i}",
                ["family_type"] = $"Parede Básica — Alvenaria {i} com acabamento completo",
                ["material"] = $"Reboco pintado branco gelo fosco camada {i}",
                ["coverage"] = i == 0 ? 0.35 : 0.001 + (i % 10) * 0.0001,
                ["element_ids"] = new JsonArray(100000 + i, 200000 + i),
            });
        }
        var manifest = new JsonObject { ["scene_objects"] = objects };
        var prompt = "Contract rules here.\n\nManifest (JSON):\n" + manifest.ToJsonString() + "\n\nUser request: Render fotorrealista editorial.";
        Assert.True(prompt.Length > 60000);

        var compacted = AiClient.CompactPromptForLimit(prompt, 30000);
        Assert.True(compacted.Length <= 30000);
        Assert.StartsWith("Contract rules here.", compacted);
        Assert.EndsWith("User request: Render fotorrealista editorial.", compacted);
        Assert.Contains("\"id\":\"elem_0\"", compacted); // objeto de maior cobertura preservado
        Assert.Contains("omitted_small_objects", compacted);

        var tiny = AiClient.CompactPromptForLimit(prompt, 950);
        Assert.True(tiny.Length <= 950);
        Assert.Contains("Render fotorrealista editorial.", tiny);
    }

    [Fact]
    public async Task OpenAiFullRenderOmitsColorIdAndSendsInputFidelityHigh()
    {
        var png = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
        using var fake = new FakeGateway
        {
            Responder = (_, _) => (200, """{"data":[{"b64_json":"DATA"}]}""".Replace("DATA", Convert.ToBase64String(png))),
        };
        using var client = new AiClient(fake.BaseUrl, Token, sendGoogleKeyHeader: false);
        var manifest = """{"scene_objects":[{"id":"elem_1","mask_color":"#FF00FF","family_type":"Parede","material":"Concreto"}]}""";
        var prompt = "Contract.\n\nManifest (JSON):\n" + manifest + "\n\nUser request: Luz natural.";
        var parts = new List<ImagePart>
        {
            new("0 clay", "image/png", png),
            new("1 color_id", "image/png", png),
            new("2 depth", "image/png", png),
            new("3 background", "image/png", png),
            new("4 swatch", "image/png", png),
        };
        await client.GenerateImageAsync("gpt-image-2", prompt, parts, "3:2", "2K");
        var body = fake.Requests[0].Body;
        Assert.Contains("0 clay.png", body);
        Assert.Contains("4 swatch.png", body);
        Assert.DoesNotContain("1 color_id.png", body);
        Assert.DoesNotContain("2 depth.png", body);
        Assert.DoesNotContain("3 background.png", body);
        Assert.Contains("input_fidelity", body);
        Assert.DoesNotContain("#FF00FF", body);
    }

    [Fact]
    public async Task OpenAiMaskedEditConvertsBinaryMaskToAlphaPngMaskField()
    {
        // Cria um PNG 2x1 Gray8 valido: pixel 0 = branco (255 = editar -> alpha 0), pixel 1 = preto (0 = manter -> alpha 255)
        byte[] raw = [0, 255, 0];
        using var comp = new MemoryStream();
        using (var z = new System.IO.Compression.ZLibStream(comp, System.IO.Compression.CompressionLevel.Fastest, true)) z.Write(raw, 0, raw.Length);
        static void WriteChunk(Stream s, string t, byte[] d)
        {
            byte[] be(uint v) => [(byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v];
            s.Write(be((uint)d.Length));
            var tb = Encoding.ASCII.GetBytes(t); s.Write(tb); s.Write(d);
            uint crc = 0xFFFFFFFFu;
            foreach (var b in tb.Concat(d)) { crc ^= b; for (var k = 0; k < 8; k++) crc = (crc & 1) != 0 ? 0xEDB88320u ^ (crc >> 1) : crc >> 1; }
            s.Write(be(crc ^ 0xFFFFFFFFu));
        }
        using var ms = new MemoryStream();
        ms.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        WriteChunk(ms, "IHDR", [0, 0, 0, 2, 0, 0, 0, 1, 8, 0, 0, 0, 0]);
        WriteChunk(ms, "IDAT", comp.ToArray());
        WriteChunk(ms, "IEND", []);
        var binaryMaskPng = ms.ToArray();

        var alphaPng = AiClient.ConvertBinaryMaskToAlphaPng(binaryMaskPng);
        Assert.NotNull(alphaPng);
        Assert.Equal(6, alphaPng![25]); // IHDR colorType == 6 (RGBA)

        using var fake = new FakeGateway
        {
            Responder = (_, _) => (200, """{"data":[{"b64_json":"DATA"}]}""".Replace("DATA", Convert.ToBase64String(binaryMaskPng))),
        };
        using var client = new AiClient(fake.BaseUrl, Token, sendGoogleKeyHeader: false);
        await client.GenerateImageAsync("gpt-image-2",
            "Edit the previous render. Image [1] is a binary mask: white = the region to change (telhado). Change only the white region.",
            [new ImagePart("0 previous_render", "image/png", binaryMaskPng), new ImagePart("1 edit_mask", "image/png", binaryMaskPng)],
            "3:2", "2K");
        var body = fake.Requests[0].Body;
        Assert.Contains("0 previous_render.png", body);
        Assert.Contains("mask.png", body);
        Assert.DoesNotContain("1 edit_mask.png", body);
        Assert.Contains("transparent region", body);
    }
}

[Collection("gbai-env")]
public class AiSettingsTests : IDisposable
{
    private readonly string _home = Path.Combine(Path.GetTempPath(), "gbai-test-" + Guid.NewGuid().ToString("N"));
    private readonly string? _previous = Environment.GetEnvironmentVariable("GBAI_HOME");

    public AiSettingsTests() => Environment.SetEnvironmentVariable("GBAI_HOME", _home);

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("GBAI_HOME", _previous);
        try { Directory.Delete(_home, true); } catch (Exception) { }
    }

    [Fact]
    public void KeysAreEncryptedOnDiskAndRoundTrip()
    {
        var settings = new AiSettings { PlanModel = "claude-x", ImageModel = "img", StripManufacturers = true };
        settings.Keys["gemini"] = "AIzaSy-SEGREDO-0123456789";
        settings.Save();

        var json = File.ReadAllText(Path.Combine(GbAiPaths.SettingsDir, "settings.json"));
        Assert.DoesNotContain("SEGREDO", json);
        var raw = File.ReadAllBytes(Path.Combine(GbAiPaths.SettingsDir, "keys.dat"));
        Assert.DoesNotContain("SEGREDO", Encoding.UTF8.GetString(raw));

        var loaded = AiSettings.Load();
        Assert.Equal("claude-x", loaded.PlanModel);
        Assert.True(loaded.StripManufacturers);
        Assert.True(loaded.HasKey("GEMINI"));
        Assert.Equal("AIzaSy-SEGREDO-0123456789", loaded.Keys["gemini"]);
        Assert.False(loaded.HasKey("claude"));
    }

    [Fact]
    public void CorruptFilesAreKeptBesideAndDefaultsReturn()
    {
        Directory.CreateDirectory(GbAiPaths.SettingsDir);
        File.WriteAllText(Path.Combine(GbAiPaths.SettingsDir, "settings.json"), "{ nao e json");
        File.WriteAllBytes(Path.Combine(GbAiPaths.SettingsDir, "keys.dat"), [1, 2, 3, 4]);
        var loaded = AiSettings.Load();
        Assert.Equal("", loaded.PlanModel);
        Assert.Empty(loaded.Keys);
        Assert.Equal(2, Directory.GetFiles(GbAiPaths.SettingsDir, "*.corrompido-*").Length);
    }

    [Fact]
    public void LoadWithNoFilesGivesDefaults()
    {
        var loaded = AiSettings.Load();
        Assert.False(loaded.OAuthRiskAcknowledged);
        Assert.Empty(loaded.ProviderKeys());
    }

    [Fact]
    public void DisconnectNeverLeavesTheAuthFolder()
    {
        GbAiPaths.EnsurePrivate(GbAiPaths.AuthDir);
        var inside = Path.Combine(GbAiPaths.AuthDir, "conta.json");
        var outside = Path.Combine(_home, "fora.json");
        File.WriteAllText(inside, "{}");
        File.WriteAllText(outside, "{}");
        OAuthLogin.Disconnect(@"..\..\fora.json");
        Assert.True(File.Exists(outside));
        OAuthLogin.Disconnect("conta");
        Assert.False(File.Exists(inside));
        Assert.Empty(OAuthLogin.ConnectedAccounts());
    }
}

public class ImageModelRankingTests
{
    [Fact]
    public void FaithfulModelsComeFirstAndTextOnlyModelsAreFlagged()
    {
        var ranked = AiSettings.RankImageModels(["imagen-4", "gemini-2.5-flash-image", "soul_2", "gemini-3-pro-image-preview", "nano_banana_pro", "gpt-image-1-mini"]);
        Assert.Equal(["gemini-3-pro-image-preview", "nano_banana_pro"], ranked.Take(2).Order());
        Assert.Equal("imagen-4", ranked[^1]);
        Assert.Equal(AiSettings.ImageModelFit.Unusable, AiSettings.ClassifyImageModel("imagen-4"));
        Assert.Equal(AiSettings.ImageModelFit.FreeStyle, AiSettings.ClassifyImageModel("soul_2"));
        Assert.Equal(AiSettings.ImageModelFit.Fast, AiSettings.ClassifyImageModel("gemini-2.5-flash-image"));
        Assert.Equal(AiSettings.ImageModelFit.Recommended, AiSettings.ClassifyImageModel("gpt-image-2"));
        Assert.Contains("recomendado", AiSettings.ImageModelHint(AiSettings.ImageModelFit.Recommended));
    }
}
