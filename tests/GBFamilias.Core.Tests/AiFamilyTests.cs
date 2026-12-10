using Gestaobim.Ai;
using Gestaobim.Familias.Core.Ai;

namespace GBFamilias.Core.Tests;

/// <summary>Criar com IA: contas com parametros, validacao do que a IA devolve, previa e o pedido de correcao.</summary>
public class AiFamilyTests
{
    private const string Mesa = """
        {"name":"Mesa de Jantar","category":"furniture",
         "parameters":[{"name":"Largura","type":"length","value":1600},{"name":"Profundidade","type":"length","value":900},{"name":"Altura","type":"length","value":750},
          {"name":"Espessura do Tampo","type":"length","value":40},{"name":"Recuo do Pe","type":"length","value":80},
          {"name":"Material do Tampo","type":"material","value":"Madeira Carvalho","color":"#B58A5A"}],
         "types":[{"name":"160 x 90","values":{"Largura":1600,"Profundidade":900}},{"name":"200 x 100","values":{"Largura":2000,"Profundidade":1000}}],
         "solids":[
          {"id":"tampo","shape":"box","x":["-Largura/2","Largura/2"],"y":["-Profundidade/2","Profundidade/2"],"z":["Altura - Espessura do Tampo","Altura"],"material":"Material do Tampo"},
          {"id":"pe1","shape":"cylinder","axis":"z","center":["Largura/2 - Recuo do Pe","Profundidade/2 - Recuo do Pe"],"radius":25,"from":0,"to":"Altura - Espessura do Tampo"},
          {"id":"pe2","shape":"cylinder","axis":"z","center":["-Largura/2 + Recuo do Pe","-Profundidade/2 + Recuo do Pe"],"radius":25,"from":0,"to":"Altura - Espessura do Tampo"}]}
        """;

    private static FamilySpec Parse(string json, string kind = "furniture", FamilyMode mode = FamilyMode.Parametric)
    {
        var result = FamilySpecParser.Parse(json, mode, kind);
        Assert.True(result.Spec is not null, string.Join(" | ", result.Errors.Select(e => e.Message)));
        return result.Spec!;
    }

    // ---- contas ----

    [Fact]
    public void ExpressionsUseParameterNamesWithSpaces()
    {
        string[] names = ["Largura", "Espessura do Tampo", "Altura"];
        var expr = Expr.Parse("Altura - Espessura do Tampo * 2 + (Largura / 4)", names);
        var values = new Dictionary<string, double> { ["Largura"] = 1600, ["Espessura do Tampo"] = 40, ["Altura"] = 750 };
        Assert.Equal(750 - 80 + 400, expr.Eval(n => values[n]), 6);
        Assert.Equal(new[] { "Altura", "Espessura do Tampo", "Largura" }, expr.Names().OrderBy(n => n).ToArray());
    }

    [Fact]
    public void TheLongestParameterNameWins()
    {
        // "Altura" e prefixo de "Altura do Assento": a conta tem que ler o nome inteiro.
        var expr = Expr.Parse("Altura do Assento + 10", ["Altura", "Altura do Assento"]);
        Assert.Equal(460, expr.Eval(n => n == "Altura do Assento" ? 450 : 9999), 6);
    }

    [Theory]
    [InlineData("Largura +")]
    [InlineData("Comprimento / 2")]
    [InlineData("(Largura")]
    [InlineData("Largura ^ 2")]
    public void BadExpressionsAreRefused(string text) =>
        Assert.Throws<ExprException>(() => Expr.Parse(text, ["Largura"]));

    [Fact]
    public void RevitFormulaGetsUnitsOnlyWhereALengthIsExpected()
    {
        var expr = Expr.Parse("Largura / 2 - 60", ["Largura"]);
        Assert.Equal("Largura / 2 - 60 mm", expr.ToRevit(_ => 1));
        // Numero quebrado vira fracao de inteiros: o separador decimal do Revit muda com o idioma.
        var broken = Expr.Parse("Largura - 12.5", ["Largura"]);
        Assert.DoesNotContain(".", broken.ToRevit(_ => 1));
        Assert.DoesNotContain(",", broken.ToRevit(_ => 1));
    }

    [Fact]
    public void RevitFormulaCanRenameParameters()
    {
        var expr = Expr.Parse("Largura / 2", ["Largura"]);
        Assert.Equal("Width / 2", expr.ToRevit(_ => 1, 1, n => n == "Largura" ? "Width" : n));
    }

    // ---- validacao ----

    [Fact]
    public void AValidFamilyKeepsEverything()
    {
        var result = FamilySpecParser.Parse(Mesa, FamilyMode.Parametric, "furniture");
        Assert.Empty(result.Errors);
        Assert.Empty(result.Fixes);
        var spec = result.Spec!;
        Assert.Equal("furniture", spec.Kind.Key);
        Assert.Equal(3, spec.Solids.Count);
        Assert.Equal(2, spec.Types.Count);
        var top = Assert.IsType<BoxShape>(spec.Shapes()[0]);
        Assert.Equal((-800, 800, 710, 750), (top.X1, top.X2, top.Z1, top.Z2));
    }

    [Fact]
    public void TypesMoveTheGeometry()
    {
        var spec = Parse(Mesa);
        var big = spec.Values(spec.Types[1]);
        var top = Assert.IsType<BoxShape>(spec.Shapes(big)[0]);
        Assert.Equal((-1000, 1000, -500, 500), (top.X1, top.X2, top.Y1, top.Y2));
        var leg = Assert.IsType<CylinderShape>(spec.Shapes(big)[1]);
        Assert.Equal((920, 420), (leg.C1, leg.C2));
    }

    [Fact]
    public void ABrokenPieceIsDroppedAndTheRestStays()
    {
        var json = Mesa.Replace("\"radius\":25,\"from\":0,\"to\":\"Altura - Espessura do Tampo\"}]", "\"radius\":25,\"from\":0,\"to\":\"Altura - Comprimento\"}]");
        var result = FamilySpecParser.Parse(json, FamilyMode.Parametric, "furniture");
        Assert.NotNull(result.Spec);
        Assert.Equal(2, result.Spec!.Solids.Count);
        Assert.Contains(result.Fixes, f => f.Where.Contains("pe2"));
    }

    [Fact]
    public void NoValidGeometryIsAnError()
    {
        var result = FamilySpecParser.Parse("""{"name":"Nada","parameters":[],"solids":[{"id":"a","shape":"box","x":[0,0],"y":[0,10],"z":[0,10]}]}""", FamilyMode.Parametric, "generic");
        Assert.Null(result.Spec);
        Assert.NotEmpty(result.Errors);
    }

    [Fact]
    public void ReversedRangesAreSwapped()
    {
        var spec = Parse("""{"name":"Caixa","solids":[{"id":"a","shape":"box","x":[100,-100],"y":[-50,50],"z":[200,0]}]}""", "generic");
        var box = Assert.IsType<BoxShape>(spec.Shapes()[0]);
        Assert.True(box.X1 < box.X2 && box.Z1 < box.Z2);
    }

    [Fact]
    public void MaterialNamedOnAPieceBecomesAParameter()
    {
        var spec = Parse("""{"name":"Bloco","solids":[{"id":"a","shape":"box","x":[0,100],"y":[0,100],"z":[0,100],"material":"Concreto"}]}""", "generic");
        Assert.Contains(spec.Params, p => p.Kind == ParamKind.Material);
        Assert.NotNull(spec.Solids[0].Material);
    }

    [Fact]
    public void DoorsAlwaysHaveWidthAndHeight()
    {
        var spec = Parse("""{"name":"Porta","solids":[{"id":"folha","shape":"box","x":[-400,400],"y":[-20,20],"z":[0,2100]}]}""", "door");
        Assert.True(spec.Kind.Hosted);
        Assert.Contains(spec.Params, p => p.Name == "Largura" && p.Kind == ParamKind.Length);
        Assert.Contains(spec.Params, p => p.Name == "Altura" && p.Kind == ParamKind.Length);
    }

    [Fact]
    public void FormulaCyclesAreRefused()
    {
        var result = FamilySpecParser.Parse("""
            {"name":"Ciclo","parameters":[{"name":"A","type":"length","value":10,"formula":"B + 1"},{"name":"B","type":"length","value":10,"formula":"A + 1"}],
             "solids":[{"id":"a","shape":"box","x":[0,"A"],"y":[0,100],"z":[0,100]}]}
            """, FamilyMode.Parametric, "generic");
        Assert.True(result.Spec is null || result.Fixes.Count > 0);
    }

    [Fact]
    public void ATypeThatBreaksAPieceIsLeftOut()
    {
        var json = Mesa.Replace("{\"name\":\"200 x 100\",\"values\":{\"Largura\":2000,\"Profundidade\":1000}}", "{\"name\":\"Minima\",\"values\":{\"Altura\":30}}");
        var result = FamilySpecParser.Parse(json, FamilyMode.Parametric, "furniture");
        Assert.Single(result.Spec!.Types);
        Assert.Contains(result.Fixes, f => f.Where.Contains("Minima"));
    }

    [Fact]
    public void FlatFamiliesUseLinesAndHaveNoParameters()
    {
        var spec = Parse("""
            {"name":"Seta","parameters":[{"name":"Largura","type":"length","value":10}],
             "lines":[{"type":"line","from":[0,0],"to":[0,10]},{"type":"polyline","points":[[-2,7],[0,10],[2,7]],"closed":true,"filled":true},{"type":"text","at":[0,-3],"text":"N","size":2.5},
                      {"type":"circle","center":[0,0],"radius":0}]}
            """, "annotation", FamilyMode.Faithful);
        Assert.True(spec.Kind.Flat);
        Assert.Equal(3, spec.Strokes.Count);
        Assert.Empty(spec.Params);
        Assert.Empty(spec.Solids);
    }

    [Fact]
    public void EveryShapeIsUnderstood()
    {
        var spec = Parse("""
            {"name":"Formas","parameters":[{"name":"Largura","type":"length","value":1000}],
             "solids":[
              {"id":"l","shape":"extrusion","plane":"xz","profile":[[0,0],["Largura",0],["Largura",100],[0,100]],"from":-200,"to":200},
              {"id":"furo","shape":"cylinder","axis":"z","center":["Largura/2",0],"radius":60,"from":-10,"to":110,"void":true},
              {"id":"cuba","shape":"revolve","axis":"z","center":[300,0],"profile":[[0,100],[80,100],[100,200],[0,200]]},
              {"id":"braco","shape":"sweep","path":[[50,0,100],[50,0,400],[400,0,400]],"radius":15},
              {"id":"pe","shape":"blend","bottom":[[700,-30],[760,-30],[760,30],[700,30]],"top":[[715,-15],[745,-15],[745,15],[715,15]],"from":100,"to":400},
              {"id":"bola","shape":"sphere","center":[400,0,400],"radius":40}]}
            """, "generic");
        Assert.Equal(6, spec.Solids.Count);
        Assert.True(spec.Solids[1].Void);
        Assert.All(spec.Shapes(), s => Assert.Null(s.Problem()));
    }

    [Fact]
    public void EditedValuesAreValidatedAgain()
    {
        var spec = Parse(Mesa);
        var wider = spec.WithValues(new Dictionary<string, double> { ["Largura"] = 2400 });
        Assert.Equal(2400, wider.Spec!.Param("Largura")!.Number);
        var top = Assert.IsType<BoxShape>(wider.Spec.Shapes()[0]);
        Assert.Equal(1200, top.X2);
        // Altura menor que a espessura do tampo: os pes deixam de existir e a familia avisa em vez de criar pecas invertidas.
        var broken = spec.WithValues(new Dictionary<string, double> { ["Altura"] = 30 });
        Assert.Null(broken.Spec);
        Assert.Contains(broken.Errors, e => e.Where.StartsWith("pe"));
    }

    [Fact]
    public void EditedValuesReachTheTypesThatRepeatedThem()
    {
        // Os dois tipos repetem a Altura padrao; so um muda a Largura. Editar a Altura vale para os dois; a Largura do outro tipo fica.
        var json = Mesa.Replace("{\"Largura\":1600,\"Profundidade\":900}", "{\"Largura\":1600,\"Altura\":750}").Replace("{\"Largura\":2000,\"Profundidade\":1000}", "{\"Largura\":2000,\"Altura\":750}");
        var edited = Parse(json).WithValues(new Dictionary<string, double> { ["Altura"] = 900, ["Largura"] = 1700 }).Spec!;
        Assert.All(edited.Types, t => Assert.Equal(900, t.Numbers["Altura"]));
        Assert.Equal(1700, edited.Types[0].Numbers["Largura"]);
        Assert.Equal(2000, edited.Types[1].Numbers["Largura"]);
    }

    [Fact]
    public void FileNameIsCleanAndCarriesTheCategory()
    {
        var spec = Parse(Mesa.Replace("Mesa de Jantar", "Mesa: 160/90?"));
        var file = FamilyTemplates.FileName(spec);
        Assert.StartsWith("GB_Mobiliario_", file);
        Assert.EndsWith(".rfa", file);
        Assert.Equal(-1, file.IndexOfAny(Path.GetInvalidFileNameChars()));
    }

    // ---- previa ----

    [Fact]
    public void PreviewHasFourViewsAndValidSvg()
    {
        var scene = FamilyPreview.Build(Parse(Mesa));
        Assert.Equal(4, scene.Panels.Count);
        Assert.All(scene.Panels, p => Assert.NotEmpty(p.Polys));
        Assert.Contains("1600", scene.Caption);
        var svg = scene.ToSvg();
        Assert.StartsWith("<svg", svg);
        Assert.DoesNotContain("NaN", svg);
        System.Xml.Linq.XDocument.Parse(svg);
    }

    private const string Perfil = """
        {"name":"Perfil","parameters":[{"name":"Largura","type":"length","value":200},{"name":"Altura","type":"length","value":100},{"name":"Raio","type":"length","value":20},
           {"name":"Sem Uso","type":"length","value":5},{"name":"Meio","type":"length","formula":"Largura / 2"}],
         "types":[{"name":"P","values":{"Largura":200}},{"name":"G","values":{"Largura":300,"Altura":150}},{"name":"Ruim","values":{"Largura":0}}],
         "lines":[{"type":"rect","x":[0,"Largura"],"y":[0,"Altura"]},{"type":"circle","center":["Meio","Altura/2"],"radius":"Raio"},
                  {"type":"line","from":[0,0],"to":["Largura","Altura"]},{"type":"text","at":[0,-10],"text":"P"}]}
        """;

    [Fact]
    public void ParametricFlatFamiliesKeepTheParametersTheLinesUse()
    {
        var result = FamilySpecParser.Parse(Perfil, FamilyMode.Parametric, "detail");
        var spec = result.Spec!;
        // "Sem Uso" sai; "Meio" (formula) fica, e com ele a Largura de que depende.
        Assert.Equal(["Altura", "Largura", "Meio", "Raio"], spec.Params.Select(p => p.Name).OrderBy(n => n));
        Assert.Equal(["P", "G"], spec.Types.Select(t => t.Name));
        Assert.Contains(result.Fixes, f => f.Where.Contains("Ruim"));

        var big = spec.StrokesAt(spec.Values(spec.Types[1]));
        Assert.Equal(new P2(300, 150), big[0]!.Points[2]);
        Assert.Equal(new P2(150, 75), big[1]!.Points[0]);
        Assert.Equal(20, big[1]!.Radius);
    }

    [Fact]
    public void FaithfulFlatFamiliesFreezeTheDrawing()
    {
        var spec = FamilySpecParser.Parse(Perfil, FamilyMode.Faithful, "detail").Spec!;
        Assert.Empty(spec.Params);
        Assert.Empty(spec.Types);
        Assert.All(spec.Lines, l => Assert.All(l.Exprs(), e => Assert.True(e.IsConstant)));
        Assert.Equal(new P2(200, 100), spec.StrokesAt()[0]!.Points[2]);
    }

    [Fact]
    public void EditedValuesMoveTheFlatDrawingAndRefuseOnesThatCollapseIt()
    {
        var spec = FamilySpecParser.Parse(Perfil, FamilyMode.Parametric, "detail").Spec!;
        var edited = spec.WithValues(new Dictionary<string, double> { ["Largura"] = 260 }).Spec!;
        Assert.Equal(260, edited.Strokes[0].Points[1].U);
        Assert.Equal(130, edited.Strokes[1].Points[0].U);

        var collapsed = spec.WithValues(new Dictionary<string, double> { ["Raio"] = 0 });
        Assert.Null(collapsed.Spec);
        Assert.Contains(collapsed.Errors, e => e.Where == "lines");
    }

    [Fact]
    public void FlatPreviewFollowsTheValues()
    {
        var spec = FamilySpecParser.Parse(Perfil, FamilyMode.Parametric, "detail").Spec!;
        var small = FamilyPreview.Build(spec).Caption;
        var large = FamilyPreview.Build(spec, spec.Values(spec.Types[1])).Caption;
        Assert.NotEqual(small, large);
    }

    [Fact]
    public void SweepBoundsOnlyGrowAcrossThePath()
    {
        var spec = Parse("""
            {"name":"Tubo","parameters":[{"name":"Altura","type":"length","value":700}],
             "solids":[{"id":"t","shape":"sweep","path":[[0,0,0],[0,0,"Altura"],[300,0,"Altura"]],"radius":15}]}
            """);
        var (min, max) = spec.Shapes()[0].Bounds();
        Assert.Equal((-15, -15, 0), (min.X, min.Y, min.Z));
        Assert.Equal((300, 15, 715), (max.X, max.Y, max.Z));
    }

    [Fact]
    public void FlatPreviewHasOneView()
    {
        var spec = Parse("""{"name":"Traco","lines":[{"type":"rect","x":[0,100],"y":[0,50]},{"type":"arc","center":[50,25],"radius":20,"start":0,"end":180}]}""", "detail");
        var scene = FamilyPreview.Build(spec);
        Assert.Single(scene.Panels);
        Assert.DoesNotContain("NaN", scene.ToSvg());
    }

    // ---- templates ----

    [Fact]
    public void TemplateIsFoundInAnyLanguageFolder()
    {
        var root = Path.Combine(Path.GetTempPath(), "gbfam_tpl_" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "English", "Annotations"));
            File.WriteAllText(Path.Combine(root, "English", "Metric Furniture.rft"), "");
            File.WriteAllText(Path.Combine(root, "English", "Metric Generic Model.rft"), "");
            File.WriteAllText(Path.Combine(root, "English", "Annotations", "Metric Generic Annotation.rft"), "");
            Assert.EndsWith("Metric Furniture.rft", FamilyTemplates.Find("furniture", [root]));
            Assert.EndsWith("Metric Generic Annotation.rft", FamilyTemplates.Find("annotation", [root]));
            // Sem template proprio, as categorias 3D sem hospedeiro caem no generico; porta nao tem substituto.
            Assert.EndsWith("Metric Generic Model.rft", FamilyTemplates.Find("plumbing", [root]));
            Assert.Null(FamilyTemplates.Find("door", [root]));
            Assert.Null(FamilyTemplates.Find("furniture", [null, Path.Combine(root, "nao-existe")]));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    // ---- planejador ----

    private sealed class ScriptedAi(params string[] answers) : IAiGateway
    {
        public List<string> Prompts { get; } = [];
        public int ImageCalls { get; private set; }

        public Task<IReadOnlyList<string>> ListModelsAsync(CancellationToken cancel = default) => Task.FromResult<IReadOnlyList<string>>(["m"]);

        public Task<string> ChatAsync(string model, string system, string user, CancellationToken cancel = default)
        {
            Prompts.Add(user);
            return Task.FromResult(answers[Math.Min(Prompts.Count - 1, answers.Length - 1)]);
        }

        public Task<string> ChatMessagesAsync(string model, IReadOnlyList<ChatMessage> messages, double temperature = 0.2, CancellationToken cancel = default)
        {
            ImageCalls++;
            return ChatAsync(model, "", messages[^1].Content, cancel);
        }

        public Task<ImageResult> GenerateImageAsync(string model, string prompt, IReadOnlyList<ImagePart> images, string? aspectRatio, string? imageSize, CancellationToken cancel = default)
            => throw new NotSupportedException();
    }

    private sealed class FailingAi(int status) : IAiGateway
    {
        public Task<IReadOnlyList<string>> ListModelsAsync(CancellationToken cancel = default) => throw new AiException("fora", status);
        public Task<string> ChatAsync(string model, string system, string user, CancellationToken cancel = default) => throw new AiException("erro " + status, status);
        public Task<ImageResult> GenerateImageAsync(string model, string prompt, IReadOnlyList<ImagePart> images, string? aspectRatio, string? imageSize, CancellationToken cancel = default)
            => throw new NotSupportedException();
    }

    private static FamilyRequest Request(string text, FamilySpec? current = null, IReadOnlyList<ImagePart>? images = null) =>
        new(text, FamilyKind.Find("furniture")!, FamilyMode.Parametric, images, null, current);

    [Fact]
    public async Task AGoodAnswerNeedsOneCall()
    {
        var ai = new ScriptedAi("Aqui está:\n```json\n" + Mesa + "\n```");
        var outcome = await FamilyPlanner.PlanAsync(ai, "m", Request("mesa de jantar"));
        Assert.NotNull(outcome.Spec);
        Assert.False(outcome.Retried);
        Assert.Single(ai.Prompts);
        Assert.Contains("mesa de jantar", ai.Prompts[0]);
    }

    [Fact]
    public async Task ABadAnswerGetsOneCorrectionRound()
    {
        var ai = new ScriptedAi("não sei", Mesa);
        var outcome = await FamilyPlanner.PlanAsync(ai, "m", Request("mesa"));
        Assert.NotNull(outcome.Spec);
        Assert.True(outcome.Retried);
        Assert.Equal(2, ai.Prompts.Count);
        Assert.Contains("problemas", ai.Prompts[1]);
    }

    [Fact]
    public async Task TwoBadAnswersFailWithAMessage()
    {
        var ai = new ScriptedAi("nada", "nada de novo");
        var outcome = await FamilyPlanner.PlanAsync(ai, "m", Request("mesa"));
        Assert.Null(outcome.Spec);
        Assert.False(string.IsNullOrWhiteSpace(outcome.Failure));
        Assert.Equal(2, ai.Prompts.Count);
    }

    [Fact]
    public async Task RefiningSendsTheCurrentFamily()
    {
        var current = Parse(Mesa);
        var ai = new ScriptedAi(Mesa);
        await FamilyPlanner.PlanAsync(ai, "m", Request("pés quadrados", current));
        Assert.Contains("Recuo do Pe", ai.Prompts[0]);
        Assert.Contains("pés quadrados", ai.Prompts[0]);
    }

    [Fact]
    public async Task ImagesGoThroughTheMultimodalCall()
    {
        var ai = new ScriptedAi(Mesa);
        var outcome = await FamilyPlanner.PlanAsync(ai, "m", Request("", null, [new ImagePart("foto.png", "image/png", [1, 2, 3])]));
        Assert.NotNull(outcome.Spec);
        Assert.Equal(1, ai.ImageCalls);
        Assert.Contains("foto.png", ai.Prompts[0]);
    }

    [Fact]
    public async Task QuotaErrorNamesTheModel()
    {
        var outcome = await FamilyPlanner.PlanAsync(new FailingAi(429), "modelo-x", Request("mesa"));
        Assert.Null(outcome.Spec);
        Assert.Contains("modelo-x", outcome.Failure);
    }
}
