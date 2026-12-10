using System.Text.Json;
using Gestaobim.Cotas.Core;
using Xunit;

namespace GBCotas.Core.Tests;

internal static class RoomSample
{
    /// <summary>Planta 10 x 8 m com um banheiro de 2 x 2 m (q01) entre as paredes internas.</summary>
    public static ViewSummary Plan(double scale = 50)
    {
        var refs = new List<RefPoint>
        {
            new("r01", Dir.X, RefKind.ExteriorFace, 0, 0, 8000, "Parede externa esq.", 1),
            new("r02", Dir.X, RefKind.ExteriorFace, 10000, 0, 8000, "Parede externa dir.", 2),
            new("r03", Dir.X, RefKind.InteriorFace, 2000, 2800, 5200, "Parede do banheiro esq.", 3),
            new("r04", Dir.X, RefKind.InteriorFace, 4000, 2800, 5200, "Parede do banheiro dir.", 4),
            new("r20", Dir.Y, RefKind.ExteriorFace, 0, 0, 10000, "Parede externa inf.", 5),
            new("r21", Dir.Y, RefKind.ExteriorFace, 8000, 0, 10000, "Parede externa sup.", 6),
            new("r22", Dir.Y, RefKind.InteriorFace, 3000, 1800, 4200, "Parede do banheiro inf.", 7),
            new("r23", Dir.Y, RefKind.InteriorFace, 5000, 1800, 4200, "Parede do banheiro sup.", 8),
            new("r30", Dir.X, RefKind.Opening, 2400, 2950, 3050, "Porta do banheiro esq.", 9, 7),
            new("r31", Dir.X, RefKind.Opening, 3200, 2950, 3050, "Porta do banheiro dir.", 9, 7),
        };
        var room = new RoomRef("q01", "Banheiro Social", new Box(2000, 3000, 4000, 5000), ["r03", "r04", "r22", "r23", "r30", "r31"]);
        return new ViewSummary(scale, "Planta Terreo", "Arquitetura", new Box(0, 0, 10000, 8000), refs, [], [room]);
    }
}

public class RoomTests
{
    private static readonly RuleProfile Rules = new();

    [Fact]
    public void PlanRoomsGivesOneChainPerDirectionInsideTheRoom()
    {
        var view = RoomSample.Plan();
        var chains = RulePlanner.PlanRooms(view, Rules, view.AllRooms);

        Assert.Equal(2, chains.Count);
        Assert.All(chains, c => Assert.Equal("q01", c.Room));
        Assert.All(chains, c => Assert.Equal(Level.Internal, c.Level));
        Assert.Equal(Dir.X, chains[0].Dir);
        Assert.Equal(Side.Bottom, chains[0].Side);
        Assert.Equal(Dir.Y, chains[1].Dir);
        Assert.Equal(Side.Left, chains[1].Side);
    }

    [Fact]
    public void RoomChainIsDrawnInsideTheRoom()
    {
        var view = RoomSample.Plan();
        var chain = RulePlanner.PlanRooms(view, Rules, view.AllRooms).First(c => c.Dir == Dir.X);
        var solved = DimSolver.Solve([chain], view, Rules);

        var placed = Assert.Single(solved.Placed);
        Assert.InRange(placed.LinePos, 3000, 5000);            // dentro do banheiro, nunca fora da fachada
        Assert.Equal(2000.0, placed.SegmentLengths.Sum(), 1); // 2 m de largura
    }

    [Fact]
    public void ValidatorAcceptsARoomChainAndRejectsRefsFromOutsideIt()
    {
        var view = RoomSample.Plan();
        var ok = PlanValidator.Parse("""{"chains":[{"id":"c1","dir":"x","side":"bottom","level":"internal","room":"q01","refs":["r03","r04"]}]}""", view, Rules);
        Assert.Empty(ok.Errors);
        Assert.Equal("q01", Assert.Single(ok.Chains).Room);

        var wrong = PlanValidator.Parse("""{"chains":[{"id":"c1","dir":"x","side":"bottom","level":"internal","room":"q01","refs":["r01","r02"]}]}""", view, Rules);
        Assert.Empty(wrong.Chains);
        Assert.Contains(wrong.Errors, e => e.Message.Contains("nao delimita", StringComparison.OrdinalIgnoreCase));

        var missing = PlanValidator.Parse("""{"chains":[{"id":"c1","dir":"x","side":"bottom","level":"internal","room":"q99","refs":["r03","r04"]}]}""", view, Rules);
        Assert.Contains(missing.Errors, e => e.Message.Contains("nao existe", StringComparison.OrdinalIgnoreCase));

        var external = PlanValidator.Parse("""{"chains":[{"id":"c1","dir":"x","side":"top","level":"external","room":"q01","refs":["r03","r04"]}]}""", view, Rules);
        Assert.Contains(external.Errors, e => e.Message.Contains("sempre do nivel internal", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void MergeFillsOnlyTheSlotsTheAiLeftEmpty()
    {
        var view = RoomSample.Plan();
        var ai = new List<Chain> { new("a", Dir.X, Side.Top, Level.External, ["r01", "r02"]) };

        var merged = RulePlanner.Merge(ai, view, Rules);

        Assert.Equal(ai[0], merged[0]);
        Assert.Equal(1, merged.Count(c => c.Dir == Dir.X && c.Side == Side.Top && c.Level == Level.External));
        Assert.True(merged.Count > ai.Count);
        Assert.Contains(merged, c => c.Dir == Dir.Y && c.Side == Side.Left && c.Level == Level.External);
    }

    [Fact]
    public void PromptCarriesRoomsButDropsRefsThatMissEveryFacade()
    {
        var view = RoomSample.Plan();
        var far = new RefPoint("r99", Dir.X, RefKind.InteriorFace, 6000, 2000, 2600, "Parede longe de tudo", 99);
        view = view with { Refs = view.Refs.Append(far).ToList() };

        var refs = AiPlanner.PromptRefs(view, Rules);
        Assert.DoesNotContain(refs, r => r.Id == "r99");
        Assert.Contains(refs, r => r.Id == "r03");        // parede do banheiro, entra pelo ambiente

        var prompt = AiPlanner.BuildUserPrompt(view, Rules, "cote o banheiro por dentro");
        Assert.Contains("\"rooms\"", prompt, StringComparison.Ordinal);
        Assert.Contains("Banheiro Social", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("r99", prompt, StringComparison.Ordinal);
    }

    [Fact]
    public void RoomNameInTheRequestSelectsTheRoomEvenInPlural()
    {
        var view = RoomSample.Plan();
        Assert.Single(RulePlanner.MatchRooms(view, "Cote os banheiros por dentro, no padrão do escritório."));
        Assert.Empty(RulePlanner.MatchRooms(view, "Cotar as fachadas em três linhas."));
        Assert.Single(RulePlanner.MatchRooms(view, "cote o BANHEIRO social"));
    }

    [Fact]
    public void TwoFacesOfTheSameWallDoNotBecomeTwoDims()
    {
        var refs = RoomSample.Plan().Refs.ToList();
        refs.Add(new RefPoint("r40", Dir.X, RefKind.InteriorFace, 9850, 0, 8000, "Face de dentro da mesma parede", 2));
        var view = RoomSample.Plan() with { Refs = refs };

        // A face de dentro da parede da ponta nao vira uma cota de 150 mm (e, sem outra parede no meio, nem ha cadeia intermediaria).
        var plan = RulePlanner.Plan(view, Rules);
        Assert.DoesNotContain(plan, c => c.RefIds.Contains("r40"));
        Assert.Contains(plan, c => c.Dir == Dir.X && c.Side == Side.Top && c.Level == Level.External && c.RefIds.Contains("r02"));
    }

    [Fact]
    public void ProfileCarriesTheDimensionTypeAndTheRoomOffset()
    {
        var profile = new RuleProfile { DimensionTypeName = "GB - ABNT 2,5", RoomOffsetPaperMm = 5 };
        var copy = RuleProfile.FromJson(profile.ToJson());
        Assert.Equal("GB - ABNT 2,5", copy.DimensionTypeName);
        Assert.Equal(5, copy.RoomOffsetPaperMm);

        var broken = JsonSerializer.Deserialize<RuleProfile>("{\"RoomOffsetPaperMm\":0}")!;
        Assert.Throws<ArgumentException>(() => broken.Validate());
    }
}