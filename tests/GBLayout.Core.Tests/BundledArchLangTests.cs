using Gestaobim.Ai;
using Gestaobim.Layout.Core;
using Xunit;

namespace GBLayout.Core.Tests;

/// <summary>IA de mentira: devolve as respostas em ordem (a ultima se repete) e conta as chamadas.</summary>
internal sealed class ScriptedChatAi(params string[] replies) : IAiGateway
{
    public int Calls { get; private set; }
    public Task<IReadOnlyList<string>> ListModelsAsync(CancellationToken cancel = default) => Task.FromResult<IReadOnlyList<string>>(["m"]);
    public Task<string> ChatAsync(string model, string system, string user, CancellationToken cancel = default) => throw new NotSupportedException();
    public Task<ImageResult> GenerateImageAsync(string model, string prompt, IReadOnlyList<ImagePart> images, string? aspectRatio, string? imageSize, CancellationToken cancel = default)
        => throw new NotSupportedException();

    public Task<string> ChatMessagesAsync(string model, IReadOnlyList<ChatMessage> messages, double temperature = 0.2, CancellationToken cancel = default)
    {
        if (replies[Math.Min(Calls, replies.Length - 1)] is var r && r.StartsWith("THROW:", StringComparison.Ordinal))
        {
            Calls++;
            throw new InvalidOperationException(r[6..]);
        }
        var reply = replies[Math.Min(Calls, replies.Length - 1)];
        Calls++;
        return Task.FromResult(reply);
    }
}

public class BundledArchLangTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "gblayout-bundle-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (Exception) { }
    }

    /// <summary>Um "pacote" falso: node.exe e o cli.js nos lugares do instalador.</summary>
    private string FakeBundle(string version)
    {
        var dir = Path.Combine(_root, "tools", "archlang");
        var pkg = Path.Combine(dir, "node_modules", "@chanmeng666", "archlang");
        Directory.CreateDirectory(Path.Combine(pkg, "dist"));
        File.WriteAllText(Path.Combine(pkg, "dist", "cli.js"), "");
        File.WriteAllText(Path.Combine(pkg, "package.json"), $$"""{"name":"@chanmeng666/archlang","version":"{{version}}"}""");
        File.WriteAllText(Path.Combine(dir, "node.exe"), "");
        return dir;
    }

    [Fact]
    public void TheBundledArchLangWinsOverAnOldManualInstall()
    {
        var bundle = FakeBundle("1.72.1");
        var runner = new ArchLangRunner(Path.Combine(_root, "home"), bundle);
        Assert.Equal(bundle, runner.ArchLangDir);
        Assert.Equal(Path.Combine(bundle, "node.exe"), runner.NodePath);
        Assert.StartsWith(bundle, runner.CliScriptPath);
    }

    [Fact]
    public void WithoutTheBundleTheWindowSaysToReinstall()
    {
        var runner = new ArchLangRunner(Path.Combine(_root, "home"), Path.Combine(_root, "nada"));
        var status = runner.GetStatus();
        Assert.False(status.InstalledLocally);
        Assert.False(status.Bundled);
        Assert.Contains("reinstale", ArchLangRunner.Describe(status));
    }

    [Fact]
    public async Task CompilingWithoutTheBundleGivesTheReinstallMessage()
    {
        var runner = new ArchLangRunner(Path.Combine(_root, "home"), Path.Combine(_root, "nada"));
        if (runner.NodePath is not null && File.Exists(runner.CliScriptPath)) return;   // maquina de desenvolvimento com instalacao antiga
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => runner.CompileAsync("plan \"x\" { units mm }"));
        Assert.Equal(ArchLangRunner.MissingMessage, error.Message);
    }

    [Fact]
    public void TheVersionLabelShowsTheBundledVersion()
    {
        var runner = new ArchLangRunner(Path.Combine(_root, "home"), FakeBundle("1.72.1"));
        var status = runner.GetStatus();
        Assert.True(status.Bundled);
        Assert.Equal("1.72.1", status.InstalledVersion);
        Assert.Equal("ArchLang 1.72.1", ArchLangRunner.Describe(status with { NodeAvailable = true }));
    }

    [Fact]
    public void ThePromptAsksForNoSheetAndHasNoMadeUpWarningCodes()
    {
        var prompt = LayoutStudyOrchestrator.BuildSystemPrompt("SPEC");
        Assert.Contains("NÃO escreva `paper`", prompt);
        Assert.DoesNotContain("W_UNREACHABLE", prompt);
        var example = LayoutStudyOrchestrator.ExtractArchBlock(prompt);
        Assert.StartsWith("plan \"Apartamento 2 Quartos\"", example);
        Assert.DoesNotContain("schedule rooms", example);
        Assert.DoesNotContain("paper ", example);
    }

    [Fact]
    public void EveryWarningCountsInThePenalty()
    {
        ArchCompileResult Result(bool ok, params string[] severities) => new(ok, "", null, null, null, null, null,
            severities.Select((s, i) => new ArchDiagnostic($"W_{i}", s, "m", 1, 1, null)).ToList(), [], null, [], null);
        Assert.Equal(0, LayoutStudyOrchestrator.Penalty(Result(true)));
        Assert.Equal(20, LayoutStudyOrchestrator.Penalty(Result(true, "warning", "warning")));
        Assert.True(LayoutStudyOrchestrator.Penalty(Result(false, "error")) > LayoutStudyOrchestrator.Penalty(Result(true, "warning", "warning", "warning")));
    }

    // ---- Com o ArchLang de verdade (pasta do instalador ou GB_ARCHLANG_DIR); sem ele, os testes abaixo nao rodam.

    private static ArchLangRunner? RealRunner()
    {
        var runner = new ArchLangRunner();
        return runner.GetStatus() is { InstalledLocally: true, NodeAvailable: true } ? runner : null;
    }

    [Fact]
    public async Task ThePromptExamplePassesStrictValidation()
    {
        if (RealRunner() is not { } runner)
        {
            Console.WriteLine("ArchLang real ausente: testes de integracao do GB Layout pulados.");
            return;
        }
        var example = LayoutStudyOrchestrator.ExtractArchBlock(LayoutStudyOrchestrator.BuildSystemPrompt(""));
        var result = await runner.CompileAsync(example, autoFix: false);
        Assert.True(result.Ok, string.Join("; ", result.Diagnostics.Select(d => d.Code)));
        Assert.DoesNotContain(result.Diagnostics, d => d.Severity == "warning");
        Assert.NotNull(result.PreviewPngBytes);
        Assert.Equal(5, result.Plan!.Rooms.Count);
    }

    [Fact]
    public async Task ACleanFirstAnswerIsAcceptedWithOneCall()
    {
        if (RealRunner() is not { } runner) return;
        var example = LayoutStudyOrchestrator.ExtractArchBlock(LayoutStudyOrchestrator.BuildSystemPrompt(""));
        var ai = new ScriptedChatAi($"```arch\n{example}\n```");
        var studies = await new LayoutStudyOrchestrator(ai, runner, "m").GenerateStudiesAsync(
            new StudyRequest(LayoutSourceKind.FromScratch, "2 quartos", null, null, [], "", 1, "presentation"));
        Assert.Equal(1, ai.Calls);
        Assert.True(studies[0].IsValid);
    }

    [Fact]
    public async Task AnAnswerThatDoesNotImproveStopsTheFixLoop()
    {
        if (RealRunner() is not { } runner) return;
        // Banheiro sem porta e cozinha sem pia: avisos que a IA "nao corrige" (devolve sempre o mesmo).
        const string bad = "```arch\nplan \"Ruim\" {\n  units mm\n  room id=a at (0,0) size 4000x4000 label \"Sala\" uses living\n  room id=b right-of a size 2000x2000 label \"Banho\" uses bath\n  walls from rooms exterior 200 partition 100\n  door on a.left at center width 900 swing into a\n}\n```";
        var ai = new ScriptedChatAi(bad);
        var studies = await new LayoutStudyOrchestrator(ai, runner, "m", maxFixAttempts: 3).GenerateStudiesAsync(
            new StudyRequest(LayoutSourceKind.FromScratch, "teste", null, null, [], "", 1, "presentation"));
        Assert.Equal(3, ai.Calls);   // a 1a resposta e duas correcoes sem melhora; nao gasta a 4a
        Assert.NotEmpty(studies[0].Diagnostics);
    }

    [Fact]
    public async Task AnEmptyFirstAnswerIsRetriedOnce()
    {
        if (RealRunner() is not { } runner) return;
        var example = LayoutStudyOrchestrator.ExtractArchBlock(LayoutStudyOrchestrator.BuildSystemPrompt(""));
        var ai = new ScriptedChatAi("THROW:O modelo devolveu uma resposta vazia.", $"```arch\n{example}\n```");
        var studies = await new LayoutStudyOrchestrator(ai, runner, "m").GenerateStudiesAsync(
            new StudyRequest(LayoutSourceKind.FromScratch, "2 quartos", null, null, [], "", 1, "presentation"));
        Assert.Equal(2, ai.Calls);
        Assert.True(studies[0].IsValid);
    }

    [Fact]
    public async Task AQuotaErrorIsNotRetried()
    {
        if (RealRunner() is not { } runner) return;
        var ai = new ScriptedChatAi("THROW:O gateway respondeu 429: quota reached");
        var studies = await new LayoutStudyOrchestrator(ai, runner, "m").GenerateStudiesAsync(
            new StudyRequest(LayoutSourceKind.FromScratch, "x", null, null, [], "", 1, "presentation"));
        Assert.Equal(1, ai.Calls);
        Assert.Contains("429", studies[0].ErrorMessage);
    }

    private const string SmallCleanPlan = @"plan ""Pequeno"" {
  units mm
  grid 50
  north up
  dims auto overall
  room id=q at (0,0) size 3600x3600 label ""Quarto"" uses bedroom
  walls from rooms exterior 300 partition 100
  door id=d_entrada on q.bottom at 1000 from start width 900 swing into q
  window on q.top width 1400
  furniture bed in q anchor top-right flush size 1400x2000 label ""Cama""
  furniture wardrobe in q anchor left flush size 600x1200 rotate 270
}";

    [Fact]
    public async Task AFixThatDeletesRoomsDoesNotWin()
    {
        if (RealRunner() is not { } runner) return;
        // A planta completa com 1 aviso (cozinha sem pia nem bancada) contra uma "correcao" sem avisos que so tem um quarto.
        var full = LayoutStudyOrchestrator.ExtractArchBlock(LayoutStudyOrchestrator.BuildSystemPrompt(""))
            .Split('\n').Where(l => !l.Contains("kitchen_sink") && !l.Contains("offset 6800")).Aggregate((a, b) => a + "\n" + b);
        var ai = new ScriptedChatAi($"```arch\n{full}\n```", $"```arch\n{SmallCleanPlan}\n```");
        var studies = await new LayoutStudyOrchestrator(ai, runner, "m").GenerateStudiesAsync(
            new StudyRequest(LayoutSourceKind.FromScratch, "2 quartos", null, null, [], "", 1, "presentation"));
        Assert.Equal(3, ai.Calls);
        Assert.Equal(5, studies[0].Plan!.Rooms.Count);
    }

    [Fact]
    public void LosingRoomsCostsMoreThanAFewWarnings()
    {
        Assert.Equal(0, LayoutStudyOrchestrator.ShrinkPenalty(new ArchCompileResult(true, "", null, null, null, null, null, [], [], null, [], null), 0, 0));
        Assert.True(LayoutStudyOrchestrator.ShrinkPenalty(new ArchCompileResult(true, "", null, null, null, null, null, [], [], null, [], null), 5, 20) > 5 * 10);
    }
}
