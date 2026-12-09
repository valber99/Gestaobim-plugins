using Gestaobim.Cotas.Core;
using Xunit;

namespace GBCotas.Core.Tests;

/// <summary>Casos de borda achados na revisao: entrada estranha vira erro com motivo, nunca excecao.</summary>
public class RobustnessTests
{
    private static readonly RuleProfile Rules = new();

    [Theory]
    [InlineData("""{"chains":[],"chains":[]}""")]
    [InlineData("""[{"chains":[]}]""")]
    [InlineData("\"so texto\"")]
    [InlineData("null")]
    public void ValidatorTurnsOddDocumentsIntoAnErrorInsteadOfThrowing(string json)
    {
        var result = PlanValidator.Parse(json, Sample.Plan(), Rules);
        Assert.Empty(result.Chains);
        Assert.Equal("(plano)", Assert.Single(result.Errors).ChainId);
    }

    [Fact]
    public void ChainWithARepeatedFieldIsRejectedAndTheOthersAreKept()
    {
        var result = PlanValidator.Parse("""
            {"chains":[
              {"id":"ok","dir":"x","side":"top","level":"external","refs":["r01","r02"]},
              {"id":"a","dir":"x","dir":"y","side":"left","level":"external","refs":["r20","r21"]}]}
            """, Sample.Plan(), Rules);
        Assert.Equal("ok", Assert.Single(result.Chains).Id);
        Assert.Contains(result.Errors, e => e.Message.Contains("repetido"));
    }

    [Fact]
    public async Task AnswerWithRepeatedKeysFallsBackToRulesInsteadOfThrowing()
    {
        var ai = new FakeAi(_ => """{"chains":[{"id":"c1","dir":"x","side":"top","level":"external","refs":["r01","r02"]}],"chains":[]}""");
        var outcome = await AiPlanner.PlanAsync(ai, "m", Sample.Plan(), new RuleProfile(), "");
        Assert.Equal(PlanSource.AiThenRules, outcome.Source);
        Assert.NotEmpty(outcome.Chains);
    }

    [Fact]
    public async Task AWorseCorrectionDoesNotThrowAwayTheValidChainsOfTheFirstAnswer()
    {
        var mixed = """{"chains":[{"id":"ok","dir":"x","side":"top","level":"external","refs":["r01","r02"]},{"id":"ruim","dir":"x","side":"bottom","level":"external","refs":["r01","zzz"]}]}""";
        var ai = new FakeAi(_ => mixed, _ => "desculpe, nao consegui");
        var outcome = await AiPlanner.PlanAsync(ai, "m", Sample.Plan(), new RuleProfile(), "");
        Assert.True(outcome.Retried);
        Assert.Equal(PlanSource.AiWithRules, outcome.Source);
        Assert.Equal("ok", outcome.Chains[0].Id);
        Assert.Equal("ruim", Assert.Single(outcome.Rejected).ChainId);
    }

    [Fact]
    public void ProfileWithNullListsMeansNoSidesAndDoesNotBreakThePlanner()
    {
        var profile = RuleProfile.FromJson("""{"FullSides":null,"ExternalOnlySides":null,"Name":null,"DimensionTypeName":null}""");
        Assert.Empty(profile.FullSides);
        Assert.Empty(profile.ExternalOnlySides);
        Assert.Equal("", profile.DimensionTypeName);
        Assert.Empty(RulePlanner.Plan(Sample.Plan(), profile));
    }

    [Theory]
    [InlineData("""{"FullSides":[7]}""")]
    [InlineData("""{"ExternalOnlySides":["Top",-1]}""")]
    public void ProfileRejectsSidesThatDoNotExist(string json) => Assert.Throws<ArgumentException>(() => RuleProfile.FromJson(json));

    [Fact]
    public void RoomChainForAMissingRoomIsUnplacedWithAReason()
    {
        var chain = new Chain("x", Dir.X, Side.Bottom, Level.Internal, ["r01", "r03"], "q99");
        var solved = DimSolver.Solve([chain], Sample.Plan(), Rules);
        Assert.Empty(solved.Placed);
        Assert.Contains("q99", Assert.Single(solved.Unplaced).Reason);
    }

    private static ViewSummary WithRooms(params string[] names)
    {
        var rooms = names.Select((name, i) => new RoomRef($"q{i + 1:00}", name, new Box(0, 0, 3000, 3000), ["r01", "r03"])).ToList();
        return Sample.Plan() with { Rooms = rooms };
    }

    [Fact]
    public void TheOfficeStandardPhraseDoesNotPickARoomCalledEscritorio()
    {
        var view = WithRooms("Escritório", "Sala de Estar");
        // E o texto que a janela traz preenchido.
        Assert.Empty(RulePlanner.MatchRooms(view, "Cotar as fachadas em três linhas (vãos, eixos e total) no padrão do escritório."));
        Assert.Equal("Escritório", Assert.Single(RulePlanner.MatchRooms(view, "cote o escritório por dentro")).Name);
    }

    [Fact]
    public void RoomWordMustStartAWordOfTheRequest()
    {
        var view = WithRooms("Sala de Estar");
        Assert.Empty(RulePlanner.MatchRooms(view, "cote a antesala e a salada"));
        Assert.Single(RulePlanner.MatchRooms(view, "cote as salas"));
    }
}
