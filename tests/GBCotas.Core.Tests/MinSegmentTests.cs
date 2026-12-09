using Gestaobim.Cotas.Core;
using Xunit;

namespace GBCotas.Core.Tests;

/// <summary>Trechos menores que o legivel na escala (3 mm de reboco, 15 mm entre faces) saem da cadeia; as pontas ficam.</summary>
public class MinSegmentTests
{
    private static ViewSummary View(double scale, params RefPoint[] refs)
        => new(scale, "Planta", "Arquitetura", new Box(0, 0, 10000, 8000), refs, []);

    private static RefPoint R(string id, RefKind kind, double pos) => new(id, Dir.X, kind, pos, 7600, 8000, id);

    [Fact]
    public void TinySegmentsAreDroppedButTheEndsStay()
    {
        var view = View(100,
            R("a", RefKind.ExteriorFace, 0), R("b", RefKind.InteriorFace, 3), R("c", RefKind.InteriorFace, 15.8),
            R("d", RefKind.Column, 304.8), R("e", RefKind.InteriorFace, 380), R("f", RefKind.ExteriorFace, 10000), R("g", RefKind.InteriorFace, 9990));
        var chain = new Chain("top-intermediate", Dir.X, Side.Top, Level.Intermediate, ["a", "b", "c", "d", "e", "g", "f"]);

        var thin = RulePlanner.Thin(chain, view, new RuleProfile());

        Assert.Equal(["a", "d", "f"], thin.RefIds);   // 3 / 15,8 mm grudados na face; 75 mm depois do pilar; 10 mm antes da ponta
    }

    [Fact]
    public void TheLimitFollowsTheViewScale()
    {
        var view50 = View(50, R("a", RefKind.ExteriorFace, 0), R("b", RefKind.InteriorFace, 75), R("c", RefKind.ExteriorFace, 5000));
        var chain = new Chain("x", Dir.X, Side.Top, Level.Intermediate, ["a", "b", "c"]);
        Assert.Equal(["a", "b", "c"], RulePlanner.Thin(chain, view50, new RuleProfile()).RefIds);       // 75 mm >= 50 mm em 1:50
        var view100 = view50 with { Scale = 100 };
        Assert.Equal(["a", "c"], RulePlanner.Thin(chain, view100, new RuleProfile()).RefIds);           // 75 mm < 100 mm em 1:100
        Assert.Equal(["a", "b", "c"], RulePlanner.Thin(chain, view100, new RuleProfile { MinSegmentPaperMm = 0 }).RefIds);
    }

    [Fact]
    public void RulePlansNoLongerHaveSegmentsBelowTheLimit()
    {
        var view = View(100,
            R("e1", RefKind.ExteriorFace, 0), R("i1", RefKind.InteriorFace, 2000), R("i2", RefKind.InteriorFace, 2015),
            R("c1", RefKind.Column, 2060), R("i3", RefKind.InteriorFace, 6000), R("e2", RefKind.ExteriorFace, 10000));
        var rules = new RuleProfile();
        foreach (var chain in RulePlanner.Plan(view, rules))
        {
            var positions = chain.RefIds.Select(id => view.Find(id)!.Pos).OrderBy(p => p).ToList();
            Assert.All(positions.Zip(positions.Skip(1)), pair => Assert.True(pair.Second - pair.First >= 100, $"{chain.Id}: {pair.First} -> {pair.Second}"));
        }
    }

    [Fact]
    public void ChainsWithUnknownReferencesAreLeftForTheValidator()
    {
        var view = View(100, R("a", RefKind.ExteriorFace, 0), R("b", RefKind.ExteriorFace, 3000));
        var chain = new Chain("x", Dir.X, Side.Top, Level.External, ["a", "zz", "b"]);
        Assert.Same(chain, RulePlanner.Thin(chain, view, new RuleProfile()));
    }
}
