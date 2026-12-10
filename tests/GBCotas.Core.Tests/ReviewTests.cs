using Gestaobim.Cotas.Core;
using Xunit;

namespace GBCotas.Core.Tests;

/// <summary>Achados da revisao com o modelo Ancila (dez/2026): terreno na caixa do predio, fachada em degraus, cadeia da IA com uma ref ruim.</summary>
public class ReviewTests
{
    private static readonly RuleProfile Rules = new();

    [Fact]
    public void SiteWallsDoNotBecomeTheBuilding()
    {
        // Casa 10 x 8 m (fechada, com uma parede interna) e, solto no terreno, o muro em L da divisa, mais comprido que a casa.
        var walls = new List<WallSeg>
        {
            new(1, 5000, 5000, 15000, 5000, BoundsRoom: true),
            new(2, 15000, 5000, 15000, 13000, BoundsRoom: true),
            new(3, 15000, 13000, 5000, 13000, BoundsRoom: true),
            new(4, 5000, 13000, 5000, 5000, BoundsRoom: true),
            new(5, 9000, 5000, 9000, 13000, BoundsRoom: true),
            new(6, 0, 0, 30000, 0),
            new(7, 0, 0, 0, 20000),
            new(8, 12000, 9000, 13500, 9000),   // trecho solto DENTRO da casa: conta
        };
        var found = BuildingFinder.Find(walls);
        Assert.Equal(new long[] { 6, 7 }, found.Left.OrderBy(i => i).ToArray());
        Assert.Contains(8L, found.Keep);
        Assert.Equal(new Box(5000, 5000, 15000, 13000), found.Box);
    }

    [Fact]
    public void WithoutRoomsTheLongestConnectedGroupWins()
    {
        var walls = new List<WallSeg>
        {
            new(1, 0, 0, 8000, 0), new(2, 8000, 0, 8000, 6000), new(3, 8000, 6000, 0, 6000), new(4, 0, 6000, 0, 0),
            new(5, 4000, 0, 4000, 6000),
            new(9, 20000, 0, 26000, 0),   // muro solto, mais curto que a casa inteira
        };
        var found = BuildingFinder.Find(walls);
        Assert.Equal(new long[] { 9 }, found.Left.ToArray());
    }

    [Fact]
    public void WallsThatOnlyTouchByTheirThicknessStillJoin()
    {
        // Eixos de paredes que se encontram em "T" nao se tocam exatamente: a ponta para na face da outra (meia espessura antes).
        var walls = new List<WallSeg> { new(1, 0, 0, 10000, 0), new(2, 5000, 75, 5000, 4000) };
        Assert.Empty(BuildingFinder.Find(walls).Left);
    }

    /// <summary>Predio 10 x 8 m com a fachada de cima em degrau: 4 m em y=8000 e 6 m recuados para y=6000, com uma janela no recuo.</summary>
    private static ViewSummary SteppedPlan() => new(
        100, "Degrau", "Architectural", new Box(0, 0, 10000, 8000),
        [
            new RefPoint("r01", Dir.X, RefKind.ExteriorFace, 0, 0, 8000, "Parede esquerda", 1),
            new RefPoint("r02", Dir.X, RefKind.InteriorFace, 4000, 6000, 8000, "Parede do degrau", 2),
            new RefPoint("r03", Dir.X, RefKind.Opening, 6500, 5925, 6075, "Janela no recuo (esq.)", 10, 5),
            new RefPoint("r04", Dir.X, RefKind.Opening, 7700, 5925, 6075, "Janela no recuo (dir.)", 10, 5),
            new RefPoint("r05", Dir.X, RefKind.ExteriorFace, 10000, 0, 6000, "Parede direita", 3),
            new RefPoint("r06", Dir.X, RefKind.InteriorFace, 5500, 0, 3000, "Parede interna baixa", 7),
            new RefPoint("r20", Dir.Y, RefKind.ExteriorFace, 0, 0, 10000, "Parede de baixo", 4),
            new RefPoint("r21", Dir.Y, RefKind.InteriorFace, 6000, 4000, 10000, "Parede recuada", 5),
            new RefPoint("r22", Dir.Y, RefKind.ExteriorFace, 8000, 0, 4000, "Parede de cima", 6),
        ],
        []);

    [Fact]
    public void ARecessedFacadeStillGetsItsOpeningsAndWalls()
    {
        var view = SteppedPlan();
        Assert.True(RulePlanner.OnFacade(view, view.Find("r03")!, Side.Top, Rules.FacadeBandMm));   // janela 2 m recuada
        Assert.True(RulePlanner.OnFacade(view, view.Find("r02")!, Side.Top, Rules.FacadeBandMm));   // parede do degrau
        Assert.False(RulePlanner.OnFacade(view, view.Find("r06")!, Side.Top, Rules.FacadeBandMm));  // parede interna, longe da fachada

        var plan = RulePlanner.Plan(view, Rules);
        var vaos = plan.Single(c => c.Side == Side.Top && c.Level == Level.Internal);
        Assert.Contains("r03", vaos.RefIds);
        Assert.Contains("r04", vaos.RefIds);
        var paredes = plan.Single(c => c.Side == Side.Top && c.Level == Level.Intermediate);
        Assert.Contains("r02", paredes.RefIds);
        Assert.DoesNotContain("r06", paredes.RefIds);
    }

    [Fact]
    public void TheSkylineIsTheOutermostWallAtEachPoint()
    {
        var view = SteppedPlan();
        Assert.Equal(8000, RulePlanner.Skyline(view, Side.Top, 2000));
        Assert.Equal(6000, RulePlanner.Skyline(view, Side.Top, 7000));
        Assert.Equal(0, RulePlanner.Skyline(view, Side.Bottom, 7000));
        Assert.Null(RulePlanner.Skyline(view, Side.Top, 12000));
    }

    [Fact]
    public void OneBadRefDoesNotThrowAwayTheWholeAiChain()
    {
        var view = SteppedPlan();
        var result = PlanValidator.Parse("""{"chains":[{"id":"c1","dir":"x","side":"top","level":"internal","refs":["r01","r03","r99","r20","r04","r05"]}]}""", view, Rules);
        Assert.Empty(result.Errors);                                   // nao pede correcao a IA por isso
        Assert.Equal(new[] { "r01", "r03", "r04", "r05" }, Assert.Single(result.Chains).RefIds);
        Assert.Equal(2, result.AllFixes.Count);                        // r99 (nao existe) e r20 (mede em y)
        Assert.All(result.AllFixes, f => Assert.Contains("saiu", f.Message));
    }

    [Fact]
    public void ThePromptSaysWhichFacadesEachRefIsOn()
    {
        var prompt = AiPlanner.BuildUserPrompt(SteppedPlan(), Rules, "");
        var json = System.Text.Json.Nodes.JsonNode.Parse(prompt.Split('\n')[1])!;
        var janela = json["refs"]!.AsArray().First(r => r!["id"]!.ToString() == "r03")!;
        Assert.Equal("top", janela["facades"]!.AsArray().Single()!.ToString());
        Assert.Contains("external_only_sides", AiPlanner.SystemPrompt);
    }

    [Fact]
    public void TheAiWallChainKeepsOneFacePerWallUnlessAskedForThickness()
    {
        var refs = SteppedPlan().Refs.ToList();
        refs.Add(new RefPoint("r07", Dir.X, RefKind.InteriorFace, 4150, 6000, 8000, "Outra face da parede do degrau", 2));
        var view = SteppedPlan() with { Refs = refs };
        var chain = new Chain("c1", Dir.X, Side.Top, Level.Intermediate, ["r01", "r02", "r07", "r05"]);

        var (thin, notes) = AiPlanner.OneFacePerWall([chain], view, "");
        Assert.Equal(3, thin.Single().RefIds.Count);
        Assert.Single(notes);

        var (both, none) = AiPlanner.OneFacePerWall([chain], view, "cote a espessura das paredes");
        Assert.Equal(4, both.Single().RefIds.Count);
        Assert.Empty(none);
    }

    [Fact]
    public async Task AQuotaErrorFallsBackToTheRulesAndSaysWhichModel()
    {
        var outcome = await AiPlanner.PlanAsync(new QuotaAi(), "modelo-x", SteppedPlan(), Rules, "");
        Assert.Equal(PlanSource.AiThenRules, outcome.Source);
        Assert.NotEmpty(outcome.Chains);
        Assert.Contains("modelo-x", outcome.Note);
        Assert.Contains("outro modelo", outcome.Note);
    }

    private sealed class QuotaAi : Gestaobim.Ai.IAiGateway
    {
        public Task<IReadOnlyList<string>> ListModelsAsync(CancellationToken cancel = default) => Task.FromResult<IReadOnlyList<string>>(["modelo-x"]);
        public Task<string> ChatAsync(string model, string system, string user, CancellationToken cancel = default) =>
            throw new Gestaobim.Ai.AiException("O gateway respondeu 429: quota reached", 429);
        public Task<Gestaobim.Ai.ImageResult> GenerateImageAsync(string model, string prompt, IReadOnlyList<Gestaobim.Ai.ImagePart> images, string? aspectRatio, string? imageSize, CancellationToken cancel = default) =>
            throw new NotSupportedException();
    }
}
