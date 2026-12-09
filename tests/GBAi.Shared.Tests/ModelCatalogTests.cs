using System;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using Gestaobim.Ai;
using Xunit;

namespace GBAi.Shared.Tests;

public class ModelCatalogTests
{
    private const string Token = "0123456789abcdef0123456789abcdef";
    private const string Mgmt = "fedcba9876543210fedcba9876543210";
    private const string Auth = @"C:\Users\x\AppData\Local\GestaoBIM\gbai\auth";
    private const string Catalog = @"C:\Users\x\AppData\Local\GestaoBIM\gbai\run\models-catalog.json";

    private const string Small = """
        {"antigravity":[{"id":"gemini-3.1-flash-image","name":"gemini-3.1-flash-image","display_name":"Gemini 3.1 Flash Image","supportedOutputModalities":["text","image"]},{"id":"gemini-3-flash"}],
         "claude":[{"id":"claude-x"}]}
        """;

    private static JsonArray Models(string json, string provider) => JsonNode.Parse(json)![provider]!.AsArray();

    [Fact]
    public void Merge_adds_Nano_Banana_3_to_Antigravity_copying_the_image_model()
    {
        var merged = Models(ModelCatalog.Merge(Small), "antigravity");
        var nb3 = merged.Single(m => (string?)m!["id"] == "gemini-nano-banana-3")!;
        Assert.Equal("Nano Banana 3", (string?)nb3["display_name"]);
        Assert.Equal("gemini-nano-banana-3", (string?)nb3["name"]);
        Assert.Contains("image", nb3["supportedOutputModalities"]!.AsArray().Select(x => (string?)x));
        Assert.Equal(3, merged.Count);
    }

    [Fact]
    public void Merge_does_not_duplicate_and_leaves_other_providers_alone()
    {
        var twice = ModelCatalog.Merge(ModelCatalog.Merge(Small));
        Assert.Single(Models(twice, "antigravity"), m => (string?)m!["id"] == "gemini-nano-banana-3");
        Assert.Single(Models(twice, "claude"));
    }

    [Fact]
    public void Merge_skips_when_the_template_or_provider_is_missing()
    {
        const string noTemplate = """{"antigravity":[{"id":"gemini-3-flash"}]}""";
        Assert.Single(Models(ModelCatalog.Merge(noTemplate), "antigravity"));
        Assert.Null(JsonNode.Parse(ModelCatalog.Merge("""{"claude":[]}"""))!["antigravity"]);
    }

    [Fact]
    public void Write_uses_the_embedded_8_1_1_list_and_adds_the_extras()
    {
        var dir = Directory.CreateTempSubdirectory("gbai-catalog-").FullName;
        try
        {
            var path = ModelCatalog.Write(dir, ProxyPin.Version);
            Assert.NotNull(path);
            var json = File.ReadAllText(path!);
            var root = JsonNode.Parse(json)!.AsObject();
            Assert.True(root.Count >= 10, "a copia tem que trazer todos os provedores, senao o gateway perde modelos");
            Assert.Contains(Models(json, "antigravity"), m => (string?)m!["id"] == "gemini-nano-banana-3");
            Assert.Contains(Models(json, "antigravity"), m => (string?)m!["id"] == "gemini-3.1-flash-image");
            Assert.Equal(path, ModelCatalog.Write(dir, ProxyPin.Version));   // segunda vez: mesmo arquivo, sem erro
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Write_is_skipped_for_another_gateway_version()
    {
        var dir = Directory.CreateTempSubdirectory("gbai-catalog-").FullName;
        try
        {
            Assert.Null(ModelCatalog.Write(dir, "9.0.0"));
            Assert.Empty(Directory.GetFiles(dir));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Config_points_to_the_local_catalog_and_verify_accepts_it()
    {
        var yaml = GatewayConfig.Build(18317, Token, Mgmt, Auth, null, Catalog);
        Assert.Contains("models:", yaml);
        Assert.Contains("catalog: \"C:/Users/x/AppData/Local/GestaoBIM/gbai/run/models-catalog.json\"", yaml);
        Assert.Empty(GatewayConfig.Verify(yaml, 18317, Token, Auth, Catalog));
    }

    [Fact]
    public void Verify_refuses_a_catalog_that_is_not_the_expected_file()
    {
        var swapped = GatewayConfig.Build(18317, Token, Mgmt, Auth, null, "https://example.com/models.json");
        Assert.Contains(GatewayConfig.Verify(swapped, 18317, Token, Auth, Catalog), p => p.StartsWith("models.catalog"));
        Assert.Contains(GatewayConfig.Verify(swapped, 18317, Token, Auth), p => p.StartsWith("models"));
        Assert.Empty(GatewayConfig.Verify(GatewayConfig.Build(18317, Token, Mgmt, Auth), 18317, Token, Auth));
    }

    [Fact]
    public void Nano_Banana_3_is_the_recommended_and_automatic_image_model()
    {
        Assert.Equal(AiSettings.ImageModelFit.Recommended, AiSettings.ClassifyImageModel("gemini-nano-banana-3"));
        Assert.True(AiSettings.IsImageModelName("gemini-nano-banana-3"));
        var models = new[] { "gemini-4-neon-xhigh", "gemini-3.1-flash-image", "gemini-nano-banana-3", "gpt-image-2" };
        Assert.Equal("gemini-nano-banana-3", AiSettings.PickModel(models, image: true, hasOpenAiKey: false));
        Assert.Equal("gemini-nano-banana-3", AiSettings.RankImageModels(models)[0]);
        Assert.Equal("gemini-3.1-flash-image", AiSettings.PickModel(["gemini-3.1-flash-image", "gemini-3-flash"], image: true));
        Assert.Null(AiSettings.ImageModelWarning("gemini-nano-banana-3", models));
    }
}

public class GatewayReadinessTests
{
    [Fact]
    public void ExpectedOwnersComeFromTheAccountFiles()
    {
        var owners = GatewayHost.ExpectedOwners(["C:/a/antigravity-x@y.com.json", "codex-123.json", "antigravity-z.json", "notas.txt", "semprovedor.json"]);
        Assert.Equal(["antigravity", "openai"], owners);
    }

    [Fact]
    public void ReadyOnlyWhenEveryAccountHasModels()
    {
        Assert.False(GatewayHost.AccountsReady(["antigravity", "openai"], ["openai", "openai", null]));
        Assert.True(GatewayHost.AccountsReady(["antigravity", "openai"], ["openai", "antigravity"]));
        Assert.True(GatewayHost.AccountsReady([], []));
    }
}
