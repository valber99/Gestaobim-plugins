using Gestaobim.Layout.Core;
using Xunit;

namespace GBLayout.Core.Tests;

public class PlanGeometryTests
{
    [Theory]
    [InlineData(-90, 270)]
    [InlineData(450, 90)]
    [InlineData(0, 0)]
    [InlineData(-360, 0)]
    public void NormalizesNegativeAndLargeAngles(int input, int expected) =>
        Assert.Equal(expected, PlanGeometry.NormalizeDegrees(input));

    [Theory]
    [InlineData(90)]
    [InlineData(270)]
    [InlineData(-90)]
    public void QuarterTurnsSwapWidthAndDepth(int rot)
    {
        var (w, d) = PlanGeometry.EffectiveSize(2000, 600, rot);
        Assert.Equal(600, w);
        Assert.Equal(2000, d);
    }

    [Fact]
    public void HalfTurnKeepsWidthAndDepth()
    {
        var (w, d) = PlanGeometry.EffectiveSize(2000, 600, 180);
        Assert.Equal(2000, w);
        Assert.Equal(600, d);
    }

    [Fact]
    public void InteriorPointOfRectangleIsItsCenter()
    {
        var room = Room([new(0, 0), new(4000, 0), new(4000, 3000), new(0, 3000)]);
        var p = PlanGeometry.InteriorPoint(room);
        Assert.Equal(2000, p.X, 3);
        Assert.Equal(1500, p.Y, 3);
    }

    [Fact]
    public void InteriorPointOfLShapedRoomFallsInsideTheRoom()
    {
        // L: o centro da caixa (3000,3000) fica no "vazio" do L.
        var poly = new List<Point2D> { new(0, 0), new(6000, 0), new(6000, 2000), new(2000, 2000), new(2000, 6000), new(0, 6000) };
        var p = PlanGeometry.InteriorPoint(Room(poly));
        Assert.False(PlanGeometry.Contains(poly, new Point2D(3000, 3000)));
        Assert.True(PlanGeometry.Contains(poly, p));
    }

    [Fact]
    public void InteriorPointWithoutPolygonUsesRectangle()
    {
        var room = new CompiledRoom("r", "R", "Room", 1000, 500, 2000, 1000, 2, []);
        var p = PlanGeometry.InteriorPoint(room);
        Assert.Equal(2000, p.X);
        Assert.Equal(1000, p.Y);
    }

    [Theory]
    [InlineData("w_rvt_123", "w_rvt_", 123L)]
    [InlineData("w_rvt_123_2", "w_rvt_", 123L)]
    [InlineData("W_RVT_9", "w_rvt_", 9L)]
    [InlineData("op_rvt_77", "op_rvt_", 77L)]
    public void ParsesTrackedRevitIds(string id, string prefix, long expected) =>
        Assert.Equal(expected, PlanGeometry.TryParseTrackedId(id, prefix));

    [Theory]
    [InlineData("w_base_3", "w_rvt_")]
    [InlineData("w_rvt_", "w_rvt_")]
    [InlineData("w_rvt_abc", "w_rvt_")]
    [InlineData("", "w_rvt_")]
    public void RejectsUntrackedIds(string id, string prefix) =>
        Assert.Null(PlanGeometry.TryParseTrackedId(id, prefix));

    [Fact]
    public void NewWallOnTopOfExistingWallIsCovered()
    {
        // Mesma linha, 40 mm de desvio (dentro da espessura), dentro do trecho existente.
        Assert.True(PlanGeometry.IsCoveredBy(new(0, 40), new(5000, 40), new(-100, 0), new(5100, 0)));
        // Sentido invertido da existente tambem vale.
        Assert.True(PlanGeometry.IsCoveredBy(new(0, 0), new(5000, 0), new(5000, 0), new(0, 0)));
    }

    [Fact]
    public void ParallelButDistantOrPartialWallsAreNotCovered()
    {
        Assert.False(PlanGeometry.IsCoveredBy(new(0, 500), new(5000, 500), new(0, 0), new(5000, 0)));      // paralela a 50 cm
        Assert.False(PlanGeometry.IsCoveredBy(new(0, 0), new(5000, 0), new(0, 0), new(2000, 0)));          // so 40% coberta
        Assert.False(PlanGeometry.IsCoveredBy(new(0, 0), new(0, 5000), new(0, 0), new(5000, 0)));          // perpendicular
    }

    private static CompiledRoom Room(List<Point2D> poly)
    {
        var minX = poly.Min(p => p.X);
        var minY = poly.Min(p => p.Y);
        return new CompiledRoom("r", "R", "Room", minX, minY, poly.Max(p => p.X) - minX, poly.Max(p => p.Y) - minY, 0, poly);
    }
}

public class ParserRobustnessTests
{
    [Fact]
    public void NumericIdsAndOddValuesDoNotThrow()
    {
        const string planJson = """
        {
          "plan": 42,
          "rooms": [ { "id": 7, "label": "Sala", "x": 0, "y": 0, "width": 3000, "height": 3000 } ],
          "walls": [ { "id": 5, "points": [ {"x":0,"y":0}, {"x":3000,"y":0}, {"x":3000,"y":3000} ], "closed": "sim" } ],
          "furniture": [ { "id": 99, "category": "sofa", "x": 100, "y": 100, "width": "2000", "height": 900, "rotate": -90 } ]
        }
        """;

        var plan = ArchPlanParser.Parse(planJson);

        Assert.Equal("42", plan.PlanName);
        Assert.Equal("7", plan.Rooms[0].Id);
        Assert.Equal(2, plan.Walls.Count); // "closed" que nao e booleano = aberta
        Assert.Equal(270, plan.Furniture[0].RotationDeg);
        Assert.Equal(600, plan.Furniture[0].WidthMm); // largura em texto cai no padrao, sem excecao
        Assert.Equal(9.0, plan.Rooms[0].AreaM2);
    }

    [Fact]
    public void ZeroStoreyHeightFallsBackToThreeMeters()
    {
        const string planJson = """{ "plan": "A", "walls": [ { "id": "w", "points": [ {"x":0,"y":0}, {"x":3000,"y":0} ] } ] }""";
        const string describe = """{ "heights": { "storey_height": 0 } }""";
        var plan = ArchPlanParser.Parse(planJson, describe);
        Assert.Equal(3000, plan.Walls[0].HeightMm);
    }
}

public class ArchLangOutputParsingTests
{
    [Fact]
    public void MalformedDiagnosticDoesNotDropTheOthers()
    {
        const string json = """
        { "diagnostics": [
            { "code": "E_SYNTAX", "severity": "error", "message": "chave sem fechar", "line": "3", "col": 4 },
            { "code": "W_UNREACHABLE", "severity": "warning", "message": "quarto sem acesso", "line": 10, "column": 2 },
            { "code": "W_X", "severity": "warning", "message": { "texto": "objeto" } }
        ] }
        """;
        var list = new List<ArchDiagnostic>();
        ArchLangRunner.ParseDiagnostics(json, list);

        Assert.Equal(2, list.Count);
        Assert.Equal(3, list[0].Line);
        Assert.Equal(4, list[0].Col);
        Assert.Equal(10, list[1].Line);
        Assert.Equal(2, list[1].Col);
    }

    [Theory]
    [InlineData("""{ "score": 0.82 }""", 82.0)]
    [InlineData("""{ "score": 74 }""", 74.0)]
    public void ReadsScoreAsPercentage(string json, double expected)
    {
        ArchLangRunner.ParseScore(json, out var score, []);
        Assert.Equal((double?)expected, score);
    }

    [Fact]
    public void NonNumericScoreIsIgnoredAndAdviceStillRead()
    {
        var advice = new List<string>();
        ArchLangRunner.ParseScore("""{ "score": "n/a", "criteria": [ { "advice": "A_LIGHT", "message": "pouca luz" } ] }""", out var score, advice);
        Assert.Null(score);
        Assert.Single(advice);
    }

    [Fact]
    public void InvalidJsonIsIgnored()
    {
        var list = new List<ArchDiagnostic>();
        ArchLangRunner.ParseDiagnostics("Error: node crashed", list);
        Assert.Empty(list);
    }
}

public class ArchBlockExtractionTests
{
    [Fact]
    public void PrefersArchBlockOverEarlierTextBlock()
    {
        const string reply = "Resumo:\n```text\nsala maior\n```\nCódigo:\n```arch\nplan \"B\" {\n  units mm\n}\n```";
        Assert.StartsWith("plan \"B\"", LayoutStudyOrchestrator.ExtractArchBlock(reply));
    }

    [Fact]
    public void UsesUnlabelledBlockThatContainsPlan()
    {
        const string reply = "```\nnotas\n```\n```\nplan \"C\" {\n}\n```";
        Assert.StartsWith("plan \"C\"", LayoutStudyOrchestrator.ExtractArchBlock(reply));
    }

    [Fact]
    public void AcceptsArchlangLabelAndCrLf()
    {
        const string reply = "```archlang\r\nplan \"D\" {\r\n}\r\n```";
        Assert.StartsWith("plan \"D\"", LayoutStudyOrchestrator.ExtractArchBlock(reply));
    }

    [Fact]
    public void FallsBackToPlanKeywordWithoutFences()
    {
        Assert.StartsWith("plan \"E\"", LayoutStudyOrchestrator.ExtractArchBlock("Segue: plan \"E\" { units mm }"));
        Assert.Equal("", LayoutStudyOrchestrator.ExtractArchBlock("   "));
    }
}

public class SerializerMappingTests
{
    [Theory]
    [InlineData("Chuveiro Padrão 90", "Aparelhos Sanitários", "shower")]
    [InlineData("Banheira Hidro", "Aparelhos Sanitários", "bathtub")]
    [InlineData("Bacia com caixa acoplada", "Aparelhos Sanitários", "wc")]
    [InlineData("Peça XYZ", "Aparelhos Sanitários", "wc")]
    [InlineData("Cama Casal Queen", "Mobiliário", "double_bed")]
    [InlineData("Família genérica", "Mobiliário", "sideboard")]
    [InlineData("Pia Cozinha Inox", "Gabinetes", "kitchen_sink")]
    public void FamilyNameDecidesBeforeRevitCategory(string familyAndType, string category, string expected) =>
        Assert.Equal(expected, RevitToArchSerializer.MapToArchFurnitureCategory(familyAndType, category));

    [Theory]
    [InlineData("Mesa de cabeceira 45x40", "nightstand")]
    [InlineData("Criado-mudo 2 gavetas", "nightstand")]
    [InlineData("Bedside Table", "nightstand")]
    [InlineData("Mesa de centro retangular", "coffee_table")]
    [InlineData("Mesa lateral redonda", "side_table")]
    [InlineData("Mesa de apoio", "side_table")]
    [InlineData("Aparador Sala", "sideboard")]
    [InlineData("Cômoda 4 gavetas", "dresser")]
    [InlineData("Mesa de escritório 120x60", "workstation")]
    [InlineData("Mesa de reunião 8 lugares", "meeting_table")]
    [InlineData("Mesa de jantar 6 lugares", "dining_table")]
    [InlineData("Mesa 4 lugares", "dining_table")]
    public void SmallTablesAreNotDiningTables(string familyAndType, string expected) =>
        Assert.Equal(expected, RevitToArchSerializer.MapToArchFurnitureCategory(familyAndType, "Mobiliário"));

    [Theory]
    [InlineData("Banheiro Suíte", "bath")]
    [InlineData("Lavabo", "wc")]
    [InlineData("Sala de Jantar", "dining")]
    [InlineData("Sala de Estar/Jantar", "living")]
    [InlineData("Suíte Master", "bedroom")]
    [InlineData("Cozinha", "kitchen")]
    public void InfersRoomUseWithWetAreasFirst(string name, string expected) =>
        Assert.Equal(expected, RevitToArchSerializer.InferRoomUse(name));

    [Fact]
    public void EscapeRemovesQuotesAndLineBreaks() =>
        Assert.Equal("Sala 'grande' 2o andar", RevitToArchSerializer.Escape("Sala \"grande\"\r\n2o andar"));

    [Fact]
    public void SerializedLabelsStayOnOneLine()
    {
        var snap = new RevitProjectSnapshot("Apt\n101", "T", 0, 0, 0, 4000, 4000, [], [],
            [new ExistingRoom(1, "sala", "Sala\nEstar", 16, [new(0, 0), new(4000, 0), new(4000, 4000), new(0, 4000)])], []);
        var arch = RevitToArchSerializer.Serialize(snap);
        Assert.Contains("plan \"Apt 101\" {", arch);
        Assert.Contains("label \"Sala Estar\"", arch);
    }
}

public class DxfReaderTests
{
    [Fact]
    public void UsesInsUnitsHeaderInsteadOfGuessing()
    {
        // Desenho em mm (INSUNITS=4) com 1200 unidades: pelo tamanho seria "cm" (x10).
        var path = WriteDxf(insUnits: 4, x2: 1200, y2: 800);
        try
        {
            var snap = DxfGeometryReader.ReadDxf(path);
            Assert.Equal(1200, snap.BoundsWidthMm, 1);
            Assert.Equal(800, snap.BoundsHeightMm, 1);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void WithoutInsUnitsGuessesMetersForSmallDrawings()
    {
        var path = WriteDxf(insUnits: null, x2: 12, y2: 8);
        try
        {
            var snap = DxfGeometryReader.ReadDxf(path);
            Assert.Equal(12000, snap.BoundsWidthMm, 1);
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(4, 1.0)]
    [InlineData(5, 10.0)]
    [InlineData(6, 1000.0)]
    [InlineData(1, 25.4)]
    public void MapsInsUnits(int code, double mmPerUnit) =>
        Assert.Equal(mmPerUnit, DxfGeometryReader.InsUnitsToMm(code));

    [Fact]
    public void UnitlessInsUnitsFallsBackToGuess() => Assert.Null(DxfGeometryReader.InsUnitsToMm(0));

    [Fact]
    public void SeveralBlocksBecomeFurnitureWithUniqueArchIds()
    {
        var path = WriteDxf(insUnits: 4, x2: 6000, y2: 4000, blocks: 3);
        try
        {
            var snap = DxfGeometryReader.ReadDxf(path);
            Assert.Equal(3, snap.Furniture.Count);
            Assert.Equal(3, snap.Furniture.Select(f => f.ArchId).Distinct().Count());
        }
        finally { File.Delete(path); }
    }

    private static string WriteDxf(int? insUnits, double x2, double y2, int blocks = 0)
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        var lines = new List<string>();
        if (insUnits is int u)
            lines.AddRange(["0", "SECTION", "2", "HEADER", "9", "$INSUNITS", "70", u.ToString(inv), "0", "ENDSEC"]);
        lines.AddRange(["0", "SECTION", "2", "ENTITIES"]);
        void Line(double ax, double ay, double bx, double by) =>
            lines.AddRange(["0", "LINE", "8", "PAREDE", "10", ax.ToString(inv), "20", ay.ToString(inv), "11", bx.ToString(inv), "21", by.ToString(inv)]);
        Line(0, 0, x2, 0);
        Line(x2, 0, x2, y2);
        Line(x2, y2, 0, y2);
        Line(0, y2, 0, 0);
        for (var i = 0; i < blocks; i++)
            lines.AddRange(["0", "INSERT", "8", "MOVEIS", "2", "CADEIRA", "10", (500 + i * 700).ToString(inv), "20", "500", "50", "0"]);
        lines.AddRange(["0", "ENDSEC", "0", "EOF"]);
        var path = Path.Combine(Path.GetTempPath(), $"gblayout_test_{Guid.NewGuid():N}.dxf");
        File.WriteAllLines(path, lines);
        return path;
    }
}
