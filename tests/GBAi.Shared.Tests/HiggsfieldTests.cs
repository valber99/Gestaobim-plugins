using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Gestaobim.Ai;
using Gestaobim.Ai.Higgsfield;
using Xunit;

namespace GBAi.Shared.Tests;

public class HiggsfieldPkceTests
{
    // Vetor do RFC 7636 (Apêndice B): se o desafio sair diferente, o login da Higgsfield recusa a troca do código.
    [Fact]
    public void ChallengeMatchesRfc7636Vector()
    {
        const string verifier = "dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk";
        Assert.Equal("E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM", Pkce.Challenge(verifier));
    }

    [Fact]
    public void VerifierIsUrlSafeAndUnique()
    {
        var first = Pkce.CreateVerifier();
        var second = Pkce.CreateVerifier();
        Assert.NotEqual(first, second);
        Assert.True(first.Length >= 43);
        Assert.All(first, c => Assert.True(char.IsLetterOrDigit(c) || c is '-' or '_'));
    }

    [Fact]
    public void AuthorizeUrlCarriesPkceStateAndScope()
    {
        var url = HiggsfieldAuth.BuildAuthorizeUrl("cliente-1", "http://127.0.0.1:43210/callback", "estado", "desafio");
        Assert.StartsWith("https://higgsfield.ai/_clerk/oauth/authorize?", url);
        Assert.Contains("response_type=code", url);
        Assert.Contains("client_id=cliente-1", url);
        Assert.Contains("redirect_uri=http%3A%2F%2F127.0.0.1%3A43210%2Fcallback", url);
        Assert.Contains("code_challenge=desafio", url);
        Assert.Contains("code_challenge_method=S256", url);
        Assert.Contains("state=estado", url);
        Assert.Contains("offline_access", url);
    }

    [Fact]
    public void ParsesCodeAndStateFromCallback()
    {
        var values = HiggsfieldAuth.ParseCallback("/callback?code=abc%2Fdef&state=xyz-1");
        Assert.Equal("abc/def", values["code"]);
        Assert.Equal("xyz-1", values["state"]);
    }

    [Fact]
    public void ParsesErrorFromCallback()
    {
        var values = HiggsfieldAuth.ParseCallback("/callback?error=access_denied&error_description=O+usuario+recusou");
        Assert.Equal("access_denied", values["error"]);
        Assert.Equal("O usuario recusou", values["error_description"]);
    }

    [Fact]
    public void EmptyCallbackHasNoValues()
    {
        Assert.Empty(HiggsfieldAuth.ParseCallback("/callback"));
    }
}

public class HiggsfieldSseTests
{
    private static async Task<JsonNode?> Read(string payload, int id)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(payload));
        return await McpClient.ReadSseAsync(stream, id, CancellationToken.None);
    }

    [Fact]
    public async Task SkipsProgressNotificationsUntilTheAnswer()
    {
        const string payload =
            "event: message\n" +
            "data: {\"jsonrpc\":\"2.0\",\"method\":\"notifications/message\",\"params\":{\"level\":\"info\"}}\n\n" +
            "data: {\"jsonrpc\":\"2.0\",\"id\":7,\"result\":{\"content\":[{\"type\":\"text\",\"text\":\"saldo ok\"}]}}\n\n";
        var node = await Read(payload, 7);
        Assert.NotNull(node);
        Assert.Equal("saldo ok", node!["result"]!["content"]![0]!["text"]!.GetValue<string>());
    }

    [Fact]
    public async Task MatchesIdSentAsString()
    {
        var node = await Read("data: {\"jsonrpc\":\"2.0\",\"id\":\"9\",\"result\":{}}\n\n", 9);
        Assert.NotNull(node);
        Assert.True(McpClient.IsResponse(node!, 9));
    }

    [Fact]
    public async Task IgnoresAnswerForAnotherId()
    {
        var node = await Read("data: {\"jsonrpc\":\"2.0\",\"id\":4,\"result\":{}}\n\n", 5);
        Assert.Null(node);
    }

    [Fact]
    public async Task ToleratesBrokenPayload()
    {
        var node = await Read("data: nao e json\n\ndata: {\"jsonrpc\":\"2.0\",\"id\":1,\"result\":{\"ok\":true}}\n\n", 1);
        Assert.NotNull(node);
        Assert.True(node!["result"]!["ok"]!.GetValue<bool>());
    }

    [Fact]
    public void IsResponseNeedsResultOrError()
    {
        var notification = JsonNode.Parse("{\"jsonrpc\":\"2.0\",\"method\":\"x\",\"id\":1}")!;
        Assert.False(McpClient.IsResponse(notification, 1));
    }

    [Fact]
    public void TryParseRejectsGarbage()
    {
        Assert.Null(McpClient.TryParse("<html>"));
        Assert.NotNull(McpClient.TryParse("{\"a\":1}"));
    }
}

public class HiggsfieldParseTests
{
    [Fact]
    public void FindUrlPrefersTheResultField()
    {
        var node = JsonNode.Parse("""
            {"job":{"id":"abc","result_url":"https://cdn.higgsfield.ai/x/result.png","thumbnail":"https://cdn.higgsfield.ai/x/thumb.webp"}}
            """);
        Assert.Equal("https://cdn.higgsfield.ai/x/result.png", HiggsfieldClient.FindUrl(node));
    }

    [Fact]
    public void FindUrlFallsBackToAnyImageUrl()
    {
        var node = JsonNode.Parse("""
            {"assets":[{"preview":"https://cdn.higgsfield.ai/x/a.png"}]}
            """);
        Assert.Equal("https://cdn.higgsfield.ai/x/a.png", HiggsfieldClient.FindUrl(node));
    }

    [Fact]
    public void FindUrlIgnoresLinksThatAreNotImages()
    {
        var node = JsonNode.Parse("""
            {"result_url":"https://higgsfield.ai/conta"}
            """);
        Assert.Null(HiggsfieldClient.FindUrl(node));
    }

    [Fact]
    public void FindUrlInTextReadsMarkdown()
    {
        const string text = "Pronto! [imagem](https://cdn.higgsfield.ai/gen/1.png), use como quiser.";
        Assert.Equal("https://cdn.higgsfield.ai/gen/1.png", HiggsfieldClient.FindUrlInText(text));
    }

    [Fact]
    public void FindJobIdReadsNestedId()
    {
        var node = JsonNode.Parse("""
            {"job":{"id":"job-42","status":"completed"}}
            """);
        Assert.Equal("job-42", HiggsfieldClient.FindJobId(node));
    }

    [Fact]
    public void FindStringFindsUploadUrlAndMediaId()
    {
        var node = JsonNode.Parse("""
            {"upload":{"upload_url":"https://upload.higgsfield.ai/abc","media_id":"media-9"}}
            """);
        Assert.Equal("https://upload.higgsfield.ai/abc", HiggsfieldClient.FindString(node, "upload_url"));
        Assert.Equal("media-9", HiggsfieldClient.FindString(node, "media_id"));
    }

    [Fact]
    public void ParseModelsKeepsImageIdsOnly()
    {
        var node = JsonNode.Parse("""
            {"models":[{"id":"nano_banana_pro","type":"image"},{"id":"veo_3","type":"video"}]}
            """);
        var models = HiggsfieldClient.ParseModels(null, node);
        Assert.Contains("nano_banana_pro", models);
        Assert.DoesNotContain("veo_3", models);
    }

    [Fact]
    public void ParseModelsReadsJsonInsideText()
    {
        const string text = "Modelos:\n```json\n{\"models\":[{\"id\":\"soul_2\",\"type\":\"image\"}]}\n```";
        Assert.Contains("soul_2", HiggsfieldClient.ParseModels(text, null));
    }

    [Fact]
    public void InlinedImageIsDecoded()
    {
        var bytes = new byte[200];
        var json = new JsonObject
        {
            ["content"] = new JsonArray(new JsonObject
            {
                ["type"] = "image",
                ["mimeType"] = "image/png",
                ["data"] = Convert.ToBase64String(bytes),
            }),
        };
        var image = HiggsfieldClient.FindInlinedImage(json);
        Assert.NotNull(image);
        Assert.Equal(200, image!.Bytes.Length);
        Assert.Equal("image/png", image.MimeType);
    }

    [Fact]
    public void BrokenInlineBase64IsIgnored()
    {
        var json = JsonNode.Parse("""
            {"content":[{"type":"image","data":"@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@"}]}
            """);
        Assert.Null(HiggsfieldClient.FindInlinedImage(json));
    }

    [Fact]
    public void LooksLikeImageUrlNeedsHttps()
    {
        Assert.False(HiggsfieldClient.LooksLikeImageUrl("http://cdn.higgsfield.ai/a.png"));
        Assert.False(HiggsfieldClient.LooksLikeImageUrl("arquivo.png"));
        Assert.True(HiggsfieldClient.LooksLikeImageUrl("https://cdn.higgsfield.ai/a.png"));
    }

    // O generate_image devolve as imagens de referencia junto com o id do trabalho; sem filtrar, o render
    // terminava salvando o proprio clay que enviamos (foi o que aconteceu no primeiro teste com a conta).
    [Fact]
    public void FindUrlSkipsTheReferenceUrlByAddress()
    {
        var node = JsonNode.Parse("""
            {"id":"job-1","medias":[{"url":"https://cdn.higgsfield.ai/ref/clay.png"}],"url":"https://cdn.higgsfield.ai/gen/1.png"}
            """);
        Assert.Equal("https://cdn.higgsfield.ai/gen/1.png", HiggsfieldClient.FindUrl(node, ["https://cdn.higgsfield.ai/ref/clay.png"]));
    }

    [Fact]
    public void FindUrlSkipsTheReferenceMediaIds()
    {
        var node = JsonNode.Parse("""
            {"id":"job-1","medias":[{"value":"media-1","role":"image","url":"https://cdn.higgsfield.ai/ref/clay.png"}],"result_url":"https://cdn.higgsfield.ai/gen/1.png"}
            """);
        Assert.Equal("https://cdn.higgsfield.ai/gen/1.png", HiggsfieldClient.FindUrl(node, null, ["media-1"]));
    }

    [Fact]
    public void FindNodeWithIdKeepsTheJobItemOnly()
    {
        var node = JsonNode.Parse("""
            {"items":[
              {"id":"job-9","type":"image","status":"completed","url":"https://cdn.higgsfield.ai/gen/9.png",
               "params":{"prompt":"casa","medias":[{"value":"media-1","role":"image","url":"https://cdn.higgsfield.ai/ref/clay.png"}]}},
              {"id":"job-8","type":"image","status":"completed","url":"https://cdn.higgsfield.ai/gen/8.png"}]}
            """);
        var item = HiggsfieldClient.FindNodeWithId(node, "job-9");
        Assert.NotNull(item);
        Assert.Equal("https://cdn.higgsfield.ai/gen/9.png", HiggsfieldClient.FindUrl(item, ["https://cdn.higgsfield.ai/ref/clay.png"], ["media-1"]));
    }

    // O item do trabalho traz, em "url", a imagem de referencia; a saida de verdade e a que tem o id no nome.
    [Fact]
    public void FindUrlWithIdSeparatesTheResultFromTheReference()
    {
        var node = JsonNode.Parse("""
            {"id":"job-9","url":"https://d2.media/ref/clay.png","params":{"medias":[{"url":"https://d2.media/ref/clay.png"}]}}
            """);
        Assert.Equal("https://d2.media/ref/clay.png", HiggsfieldClient.FindUrl(node));
        Assert.Null(HiggsfieldClient.FindUrlWithId(node, "job-9"));

        const string text = "Generated 1 result\n- job-9 ✓ https://cdn.higgsfield.ai/out/hf_1_job-9.png  \"prompt\"";
        Assert.Equal("https://cdn.higgsfield.ai/out/hf_1_job-9.png", HiggsfieldClient.FindUrlInTextWithId(text, "job-9"));
    }

    [Fact]
    public void FindTopLevelIdOnlyReadsTheRoot()
    {
        Assert.Equal("job-7", HiggsfieldClient.FindTopLevelId(JsonNode.Parse("""{"id":"job-7","medias":[{"value":"media-1"}]}""")));
        Assert.Null(HiggsfieldClient.FindTopLevelId(JsonNode.Parse("""{"job":{"id":"job-7"}}""")));
    }
}

public class HiggsfieldStoreTests : IDisposable
{
    private readonly string _home = Path.Combine(Path.GetTempPath(), "gbai-higgs-" + Guid.NewGuid().ToString("N"));
    private readonly string? _previous = Environment.GetEnvironmentVariable("GBAI_HOME");

    public HiggsfieldStoreTests() => Environment.SetEnvironmentVariable("GBAI_HOME", _home);

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("GBAI_HOME", _previous);
        try { Directory.Delete(_home, true); } catch (Exception) { }
    }

    [Fact]
    public void SessionRoundTripsEncrypted()
    {
        var session = new HiggsfieldSession
        {
            ClientId = "cliente-1",
            RedirectUri = "http://127.0.0.1:43210/callback",
            AccessToken = "acesso",
            RefreshToken = "renova",
            ExpiresAt = DateTimeOffset.UtcNow.AddHours(1),
            Email = "alguem@exemplo.com",
            Plan = "Creator",
        };
        HiggsfieldStore.Save(session);

        var raw = File.ReadAllText(HiggsfieldStore.FilePath);
        Assert.DoesNotContain("renova", raw);   // o disco guarda cifrado com a DPAPI

        var loaded = HiggsfieldStore.Load();
        Assert.NotNull(loaded);
        Assert.Equal("alguem@exemplo.com", loaded!.Email);
        Assert.Equal("renova", loaded.RefreshToken);
        Assert.True(loaded.HasTokens);
    }

    [Fact]
    public void ClearRemovesTheSession()
    {
        HiggsfieldStore.Save(new HiggsfieldSession { AccessToken = "a", RefreshToken = "b" });
        HiggsfieldStore.Clear();
        Assert.Null(HiggsfieldStore.Load());
        Assert.False(HiggsfieldAuth.IsConnected);
    }

    [Fact]
    public void CorruptFileMeansDisconnected()
    {
        Directory.CreateDirectory(GbAiPaths.SettingsDir);
        File.WriteAllBytes(HiggsfieldStore.FilePath, [1, 2, 3, 4]);
        Assert.Null(HiggsfieldStore.Load());
    }
}

public class RoutedAiGatewayTests : IDisposable
{
    private readonly string _home = Path.Combine(Path.GetTempPath(), "gbai-route-" + Guid.NewGuid().ToString("N"));
    private readonly string? _previous = Environment.GetEnvironmentVariable("GBAI_HOME");

    public RoutedAiGatewayTests() => Environment.SetEnvironmentVariable("GBAI_HOME", _home);

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("GBAI_HOME", _previous);
        try { Directory.Delete(_home, true); } catch (Exception) { }
    }

    [Fact]
    public async Task ImageWithHiggsfieldButNoAccountAsksToConnect()
    {
        var settings = new AiSettings { ImageProvider = "higgsfield" };
        using var gateway = new RoutedAiGateway(null, settings);
        var error = await Assert.ThrowsAsync<AiException>(() =>
            gateway.GenerateImageAsync("nano_banana_pro", "uma casa", [], "16:9", null));
        Assert.Equal(HiggsfieldAuth.NotConnectedMessage, error.Message);
    }

    [Fact]
    public async Task ChatWithoutGatewayExplainsWhatToConfigure()
    {
        using var gateway = new RoutedAiGateway(null, new AiSettings());
        var error = await Assert.ThrowsAsync<AiException>(() => gateway.ChatAsync("gpt", "sistema", "usuario"));
        Assert.Contains("Configurar IA", error.Message);
        Assert.Contains("Higgsfield", error.Message);
    }

    [Fact]
    public void ImagesViaHiggsfieldFollowsTheSetting()
    {
        using var off = new RoutedAiGateway(null, new AiSettings());
        using var on = new RoutedAiGateway(null, new AiSettings { ImageProvider = "higgsfield" });
        Assert.False(off.ImagesViaHiggsfield);
        Assert.True(on.ImagesViaHiggsfield);
    }

    [Fact]
    public async Task MissingGatewayForImagesTellsHowToFix()
    {
        using var gateway = new RoutedAiGateway(null, new AiSettings(), new AiException("gateway fora do ar"));
        var error = await Assert.ThrowsAsync<AiException>(() =>
            gateway.GenerateImageAsync("gpt-image-1", "uma casa", [], null, null));
        Assert.Contains("gateway fora do ar", error.Message);
        Assert.Contains("Higgsfield", error.Message);
    }
}
