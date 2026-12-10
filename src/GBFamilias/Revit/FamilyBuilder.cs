using Autodesk.Revit.DB;
using Gestaobim.Familias.Core.Ai;
using Spec = Gestaobim.Familias.Core.Ai;

namespace Gestaobim.Familias.Revit;

/// <summary>O que saiu da construcao de uma familia: o arquivo, o que foi criado e o que nao acompanha os parametros.</summary>
public sealed class BuildReport
{
    public string FamilyName { get; set; } = "";
    public string? SavedPath { get; set; }
    public string TemplatePath { get; set; } = "";
    public int SolidsBuilt { get; set; }
    public int StrokesBuilt { get; set; }
    public int Types { get; set; }
    /// <summary>Pecas cujas medidas dependem de parametros (so no modo parametrico).</summary>
    public int Driven { get; set; }
    /// <summary>Dessas, as que acompanharam o teste de flexao (os parametros mudaram e a peca foi junto).</summary>
    public int Following { get; set; }
    public List<string> NotFollowing { get; } = [];
    public List<string> Warnings { get; } = [];
    public bool Loaded { get; set; }
    public ElementId? LoadedFamilyId { get; set; }
}

/// <summary>
/// Constroi a familia no Revit a partir da especificacao validada. No modo parametrico, cada medida vira um plano de referencia
/// cotado a partir da origem (a cota recebe o parametro como rotulo) e as faces sao travadas nesses planos: e o mesmo jeito que
/// se modela a mao, porque a API nao cria cotas dentro do croqui. Roda sempre no contexto da API.
/// </summary>
public static class FamilyBuilder
{
    private const double MmPerFoot = 304.8;
    private static double Ft(double mm) => mm / MmPerFoot;
    private static double ToMm(double feet) => feet * MmPerFoot;

    private sealed class LoadOptions : IFamilyLoadOptions
    {
        public bool OnFamilyFound(bool familyInUse, out bool overwriteParameterValues)
        {
            overwriteParameterValues = true;
            return true;
        }

        public bool OnSharedFamilyFound(Family sharedFamily, bool familyInUse, out FamilySource source, out bool overwriteParameterValues)
        {
            source = FamilySource.Family;
            overwriteParameterValues = true;
            return true;
        }
    }

    /// <summary>Avisos somem; um erro desfaz a transacao (quem chamou decide o que fazer sem ela).</summary>
    private sealed class Quiet : IFailuresPreprocessor
    {
        public bool HadErrors { get; private set; }
        public string? FirstError { get; private set; }

        public FailureProcessingResult PreprocessFailures(FailuresAccessor accessor)
        {
            foreach (var failure in accessor.GetFailureMessages())
            {
                if (failure.GetSeverity() == FailureSeverity.Warning) { accessor.DeleteWarning(failure); continue; }
                HadErrors = true;
                FirstError ??= failure.GetDescriptionText();
            }
            return HadErrors ? FailureProcessingResult.ProceedWithRollBack : FailureProcessingResult.Continue;
        }
    }

    private sealed class Ctx(Document doc, Spec.FamilySpec spec, BuildReport report)
    {
        public Document Doc { get; } = doc;
        public Spec.FamilySpec Spec { get; } = spec;
        public BuildReport Report { get; } = report;
        public FamilyManager Fm => Doc.FamilyManager;
        public View? Plan;
        public View? Front;
        public View? Side;
        public Reference? BaseX;
        public Reference? BaseY;
        public Reference? BaseZ;
        public double ZBase;      // mm: altura da base do vao na janela (peitoril); 0 nas demais
        public double Reach = 1500; // mm: ate onde vao os planos de referencia e as linhas de cota
        public double Gap = 150;    // mm: distancia da primeira linha de cota
        public double Step = 60;    // mm: entre uma linha de cota e a seguinte
        public Dictionary<int, List<Element>> StrokeForms { get; } = [];
        public Dictionary<string, FamilyParameter> Params { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, Reference> Planes { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, FamilyParameter> Helpers { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, Element> Forms { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, double> Values = new(StringComparer.OrdinalIgnoreCase);
        public int DimCount;

        public string Real(string name) => Params.TryGetValue(name, out var p) ? p.Definition.Name : name;
        public int Degree(string name) => Spec.Param(name)?.Degree ?? 1;
        public string Formula(Expr e, int expected = 1) => e.ToRevit(Degree, expected, Real);
        public double V(Expr e) => e.Eval(n => Values[n]);
    }

    /// <summary>
    /// Cria a familia. <paramref name="savePath"/> e obrigatorio (o nome da familia vem do arquivo); <paramref name="loadInto"/>
    /// carrega no projeto quando informado.
    /// </summary>
    public static BuildReport Build(Autodesk.Revit.ApplicationServices.Application app, Spec.FamilySpec spec, string templatePath, string savePath, Document? loadInto)
    {
        var report = new BuildReport { FamilyName = Path.GetFileNameWithoutExtension(savePath), TemplatePath = templatePath };
        var doc = BuildDocument(app, spec, templatePath, report);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(savePath)!);
            doc.SaveAs(savePath, new SaveAsOptions { OverwriteExistingFile = true });
            report.SavedPath = savePath;

            if (loadInto is not null)
            {
                var family = doc.LoadFamily(loadInto, new LoadOptions());
                report.Loaded = family is not null;
                report.LoadedFamilyId = family?.Id;
            }
            return report;
        }
        finally
        {
            try { doc.Close(false); } catch (Exception) { /* documento ja fechado ou em uso: nada a fazer */ }
        }
    }

    /// <summary>Monta a familia num documento novo e o devolve aberto, sem salvar (quem chama salva, carrega e fecha).</summary>
    public static Document BuildDocument(Autodesk.Revit.ApplicationServices.Application app, Spec.FamilySpec spec, string templatePath, BuildReport report)
    {
        var doc = app.NewFamilyDocument(templatePath) ?? throw new InvalidOperationException("O Revit não conseguiu abrir o template de família.");
        try
        {
            var ctx = new Ctx(doc, spec, report);
            ctx.Values = spec.Values();
            FindViewsAndBases(ctx);

            if (!Run(doc, "GB Famílias IA: parâmetros", () => SetupParameters(ctx), out var error))
                throw new InvalidOperationException("Não foi possível criar os parâmetros da família: " + error);

            if (!Run(doc, "GB Famílias IA: geometria", () => BuildGeometry(ctx), out error))
                throw new InvalidOperationException("Não foi possível criar a geometria da família: " + error);
            if (report.SolidsBuilt == 0 && report.StrokesBuilt == 0)
                throw new InvalidOperationException("Nenhuma peça da família pôde ser criada no Revit.\n" + string.Join("\n", report.Warnings.Take(6)));

            if (spec.Mode == Spec.FamilyMode.Parametric && !spec.Kind.Flat)
            {
                foreach (var solid in spec.Solids)
                {
                    if (!ctx.Forms.ContainsKey(solid.Id) || solid.Exprs().All(e => e.IsConstant)) continue;
                    var local = solid;
                    if (!Run(doc, "GB Famílias IA: restrições de " + solid.Id, () => Constrain(ctx, local), out error))
                        report.Warnings.Add($"A peça \"{solid.Id}\" ficou sem restrições ({error ?? "o Revit recusou"}).");
                }
                FlexCheck(ctx);
            }
            else if (spec.Mode == Spec.FamilyMode.Parametric && spec.Kind.Flat && spec.Params.Count > 0)
            {
                foreach (var index in ctx.StrokeForms.Keys.OrderBy(k => k).ToList())
                {
                    if (spec.Lines[index].Kind == "text" || spec.Lines[index].Exprs().All(e => e.IsConstant)) continue;
                    if (!Run(doc, "GB Famílias IA: restrições do traço " + (index + 1), () => ConstrainStroke(ctx, index), out error))
                        report.Warnings.Add($"O traço {index + 1} ficou sem restrições ({error ?? "o Revit recusou"}).");
                }
                FlexCheckFlat(ctx);
            }

            BuildTypes(ctx);
            return doc;
        }
        catch
        {
            try { doc.Close(false); } catch (Exception) { /* nada a fazer */ }
            throw;
        }
    }

    private static bool Run(Document doc, string name, Action work, out string? error)
    {
        error = null;
        using var transaction = new Transaction(doc, name);
        var quiet = new Quiet();
        var options = transaction.GetFailureHandlingOptions();
        options.SetFailuresPreprocessor(quiet);
        options.SetClearAfterRollback(true);
        options.SetForcedModalHandling(false);
        transaction.SetFailureHandlingOptions(options);
        transaction.Start();
        try
        {
            work();
            var status = transaction.Commit();
            if (status == TransactionStatus.Committed) return true;
            error = quiet.FirstError ?? "a transação foi desfeita";
            return false;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            if (transaction.HasStarted() && !transaction.HasEnded()) transaction.RollBack();
            error = Environment.GetEnvironmentVariable("GBFAM_DEBUG") == "1" ? exception.ToString() : exception.Message;
            return false;
        }
    }

    // ---- vistas e origem ----

    private static void FindViewsAndBases(Ctx ctx)
    {
        var doc = ctx.Doc;
        var views = new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>().Where(v => !v.IsTemplate).ToList();
        ctx.Plan = views.FirstOrDefault(v => v.ViewType == ViewType.FloorPlan)
                   ?? views.FirstOrDefault(v => v.ViewType == ViewType.DrawingSheet)
                   ?? views.FirstOrDefault(v => v.ViewType is ViewType.DraftingView or ViewType.Detail);
        ctx.Front = views.FirstOrDefault(v => v.ViewType == ViewType.Elevation && v.ViewDirection.Y < -0.9)
                    ?? views.FirstOrDefault(v => v.ViewType == ViewType.Elevation && Math.Abs(v.ViewDirection.Y) > 0.9);
        ctx.Side = views.FirstOrDefault(v => v.ViewType == ViewType.Elevation && v.ViewDirection.X > 0.9)
                   ?? views.FirstOrDefault(v => v.ViewType == ViewType.Elevation && Math.Abs(v.ViewDirection.X) > 0.9);

        var planes = new FilteredElementCollector(doc).OfClass(typeof(ReferencePlane)).Cast<ReferencePlane>().ToList();
        ReferencePlane? Through(XYZ axis, double atMm) => planes
            .Where(p => Math.Abs(Math.Abs(p.Normal.DotProduct(axis)) - 1) < 1e-6 && Math.Abs(ToMm(p.BubbleEnd.DotProduct(axis)) - atMm) < 0.01)
            .OrderByDescending(p => p.get_Parameter(BuiltInParameter.DATUM_PLANE_DEFINES_ORIGIN)?.AsInteger() ?? 0)
            .FirstOrDefault();

        // Janela: a base do vao e o peitoril, nao o piso. O vao do template diz onde ele esta.
        if (ctx.Spec.Kind.Key == "window")
        {
            var opening = new FilteredElementCollector(doc).OfClass(typeof(Opening)).FirstOrDefault()?.get_BoundingBox(null);
            if (opening is not null) ctx.ZBase = Math.Round(ToMm(opening.Min.Z), 3);
        }

        ctx.BaseX = Through(XYZ.BasisX, 0)?.GetReference();
        ctx.BaseY = Through(XYZ.BasisY, 0)?.GetReference();
        ctx.BaseZ = Through(XYZ.BasisZ, ctx.ZBase)?.GetReference();
        if (ctx.BaseZ is null && Math.Abs(ctx.ZBase) < 0.01)
        {
            var level = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().FirstOrDefault(l => Math.Abs(l.Elevation) < 1e-9);
            ctx.BaseZ = level?.GetPlaneReference();
        }

        if (!ctx.Spec.Kind.Flat)
        {
            var bounds = ctx.Spec.Shapes(ctx.Values).Select(s => s.Bounds()).ToList();
            var far = bounds.SelectMany(b => new[] { Math.Abs(b.Min.X), Math.Abs(b.Max.X), Math.Abs(b.Min.Y), Math.Abs(b.Max.Y), Math.Abs(b.Min.Z), Math.Abs(b.Max.Z) }).DefaultIfEmpty(1000).Max();
            ctx.Reach = Math.Max(600, far + 400);
        }
        else
        {
            // 2D: o desenho pode ter poucos milimetros (anotacao) ou metros (detalhe); planos e cotas acompanham o tamanho.
            var far = ctx.Spec.Strokes.SelectMany(s => s.Points.SelectMany(p => new[] { Math.Abs(p.U) + s.Radius, Math.Abs(p.V) + s.Radius })).DefaultIfEmpty(10).Max();
            ctx.Reach = Math.Max(2, far * 1.3);
            ctx.Gap = ctx.Reach * 0.15;
            ctx.Step = ctx.Reach * 0.08;
        }
    }

    // ---- parametros ----

    private static readonly Dictionary<string, BuiltInCategory> Categories = new()
    {
        ["furniture"] = BuiltInCategory.OST_Furniture,
        ["casework"] = BuiltInCategory.OST_Casework,
        ["generic"] = BuiltInCategory.OST_GenericModel,
        ["plumbing"] = BuiltInCategory.OST_PlumbingFixtures,
        ["equipment"] = BuiltInCategory.OST_SpecialityEquipment,
        ["lighting"] = BuiltInCategory.OST_LightingFixtures,
        ["door"] = BuiltInCategory.OST_Doors,
        ["window"] = BuiltInCategory.OST_Windows,
        ["detail"] = BuiltInCategory.OST_DetailComponents,
        ["annotation"] = BuiltInCategory.OST_GenericAnnotation,
    };

    private static void SetupParameters(Ctx ctx)
    {
        var doc = ctx.Doc;
        var fm = ctx.Fm;
        var spec = ctx.Spec;

        // O template generico serve de reserva para as categorias 3D sem hospedeiro: a categoria e trocada aqui.
        if (Categories.TryGetValue(spec.Kind.Key, out var wanted) && doc.OwnerFamily.FamilyCategory?.BuiltInCategory != wanted)
        {
            try { doc.OwnerFamily.FamilyCategory = Category.GetCategory(doc, wanted); }
            catch (Exception) { ctx.Report.Warnings.Add($"A família ficou na categoria do template ({doc.OwnerFamily.FamilyCategory?.Name}), não em {spec.Kind.Label}."); }
        }

        // Template sem plano na origem em algum eixo: cria um fixo, para as cotas terem de onde partir.
        if (spec.Mode == Spec.FamilyMode.Parametric && (!spec.Kind.Flat || spec.Params.Count > 0))
        {
            var far = Ft(ctx.Reach);
            if (ctx.BaseX is null && ctx.Plan is not null)
                ctx.BaseX = Pinned(doc.FamilyCreate.NewReferencePlane(new XYZ(0, far, 0), new XYZ(0, -far, 0), XYZ.BasisZ, ctx.Plan));
            if (ctx.BaseY is null && ctx.Plan is not null)
                ctx.BaseY = Pinned(doc.FamilyCreate.NewReferencePlane(new XYZ(-far, 0, 0), new XYZ(far, 0, 0), XYZ.BasisZ, ctx.Plan));
            if (ctx.BaseZ is null && ctx.Front is not null && !spec.Kind.Flat)
                ctx.BaseZ = Pinned(doc.FamilyCreate.NewReferencePlane(new XYZ(-far, 0, Ft(ctx.ZBase)), new XYZ(far, 0, Ft(ctx.ZBase)), XYZ.BasisY, ctx.Front));
        }

        // O template de anotacao vem com uma nota de instrucao ("Nota: altere a categoria..."): ela iria junto para o projeto.
        if (spec.Kind.Flat)
        {
            var leftovers = new FilteredElementCollector(doc).OfClass(typeof(TextNote)).ToElementIds();
            if (leftovers.Count > 0) doc.Delete(leftovers);
        }

        if (fm.CurrentType is null) fm.NewType(spec.Name);
        else if (string.IsNullOrWhiteSpace(fm.CurrentType.Name)) fm.RenameCurrentType(spec.Name);

        foreach (var param in spec.Params)
        {
            FamilyParameter? existing = null;
            if (spec.Kind.Hosted && param.Kind == ParamKind.Length)
            {
                // Largura e Altura do vao ja existem no template (com o nome no idioma do Revit) e movem a abertura.
                BuiltInParameter[] candidates = param.Name.Equals("Largura", StringComparison.OrdinalIgnoreCase)
                    ? [BuiltInParameter.DOOR_WIDTH, BuiltInParameter.WINDOW_WIDTH, BuiltInParameter.FAMILY_WIDTH_PARAM, BuiltInParameter.GENERIC_WIDTH]
                    : param.Name.Equals("Altura", StringComparison.OrdinalIgnoreCase)
                        ? [BuiltInParameter.DOOR_HEIGHT, BuiltInParameter.WINDOW_HEIGHT, BuiltInParameter.FAMILY_HEIGHT_PARAM, BuiltInParameter.GENERIC_HEIGHT]
                        : [];
                foreach (var candidate in candidates)
                {
                    existing = fm.get_Parameter(candidate);
                    if (existing is not null) break;
                }
            }
            var name = param.Name;
            if (existing is null)
            {
                var same = fm.get_Parameter(name);
                if (same is not null)
                {
                    if (same.Definition.GetDataType() == SpecOf(param.Kind) && !same.IsReadOnly) existing = same;
                    else name += " GB";
                }
            }
            existing ??= fm.get_Parameter(name) ?? fm.AddParameter(name, GroupOf(param.Kind), SpecOf(param.Kind), param.Instance);
            ctx.Params[param.Name] = existing;
        }

        // valores padrao (os com formula ficam por conta da formula)
        foreach (var param in spec.Params.Where(p => p.Formula is null))
            SetValue(ctx, param, param.Number, param.Text);

        foreach (var param in spec.Params.Where(p => p.Formula is not null))
        {
            try { fm.SetFormula(ctx.Params[param.Name], ctx.Formula(param.Formula!, param.Degree)); }
            catch (Exception error)
            {
                ctx.Report.Warnings.Add($"A fórmula de \"{param.Name}\" não foi aceita pelo Revit ({error.Message.Split('\n')[0]}); o parâmetro ficou com o valor fixo.");
                SetValue(ctx, param, ctx.Values[param.Name], param.Text);
            }
        }
    }

    private static Reference Pinned(ReferencePlane plane)
    {
        plane.Pinned = true;
        return plane.GetReference();
    }

    private static ForgeTypeId SpecOf(ParamKind kind) => kind switch
    {
        ParamKind.Length => SpecTypeId.Length,
        ParamKind.Number => SpecTypeId.Number,
        ParamKind.Integer => SpecTypeId.Int.Integer,
        ParamKind.Angle => SpecTypeId.Angle,
        ParamKind.Material => SpecTypeId.Reference.Material,
        ParamKind.YesNo => SpecTypeId.Boolean.YesNo,
        _ => SpecTypeId.String.Text,
    };

    private static ForgeTypeId GroupOf(ParamKind kind) => kind switch
    {
        ParamKind.Length or ParamKind.Angle => GroupTypeId.Geometry,
        ParamKind.Material => GroupTypeId.Materials,
        ParamKind.YesNo => GroupTypeId.Visibility,
        _ => GroupTypeId.Data,
    };

    private static void SetValue(Ctx ctx, Spec.FamilyParam param, double number, string text)
    {
        var target = ctx.Params[param.Name];
        if (target.IsReadOnly || !string.IsNullOrEmpty(target.Formula)) return;
        try
        {
            switch (param.Kind)
            {
                case ParamKind.Length: ctx.Fm.Set(target, Ft(number)); break;
                case ParamKind.Angle: ctx.Fm.Set(target, number * Math.PI / 180); break;
                case ParamKind.Number: ctx.Fm.Set(target, number); break;
                case ParamKind.Integer: ctx.Fm.Set(target, (int)Math.Round(number)); break;
                case ParamKind.YesNo: ctx.Fm.Set(target, number != 0 ? 1 : 0); break;
                case ParamKind.Text: ctx.Fm.Set(target, text); break;
                case ParamKind.Material:
                    if (!string.IsNullOrWhiteSpace(text)) ctx.Fm.Set(target, MaterialFor(ctx.Doc, text, param.Color));
                    break;
            }
        }
        catch (Exception error)
        {
            ctx.Report.Warnings.Add($"Não foi possível definir \"{param.Name}\" ({error.Message.Split('\n')[0]}).");
        }
    }

    private static ElementId MaterialFor(Document doc, string name, string? color)
    {
        var material = new FilteredElementCollector(doc).OfClass(typeof(Material)).Cast<Material>()
            .FirstOrDefault(m => string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase));
        if (material is not null) return material.Id;
        var id = Material.Create(doc, name);
        if (color is { Length: 7 } && doc.GetElement(id) is Material created)
        {
            created.Color = new Color(Convert.ToByte(color.Substring(1, 2), 16), Convert.ToByte(color.Substring(3, 2), 16), Convert.ToByte(color.Substring(5, 2), 16));
        }
        return id;
    }

    // ---- geometria ----

    private static XYZ Pt(Ctx ctx, double x, double y, double z) => new(Ft(x), Ft(y), Ft(z + ctx.ZBase));

    private static CurveArray Loop(IReadOnlyList<XYZ> points)
    {
        var loop = new CurveArray();
        var clean = new List<XYZ>();
        foreach (var p in points)
            if (clean.Count == 0 || clean[^1].DistanceTo(p) > Ft(0.05)) clean.Add(p);
        if (clean.Count > 1 && clean[0].DistanceTo(clean[^1]) <= Ft(0.05)) clean.RemoveAt(clean.Count - 1);
        if (clean.Count < 3) throw new InvalidOperationException("perfil com menos de 3 pontos distintos");
        for (var i = 0; i < clean.Count; i++) loop.Append(Line.CreateBound(clean[i], clean[(i + 1) % clean.Count]));
        return loop;
    }

    private static CurveArrArray Loops(CurveArray loop)
    {
        var loops = new CurveArrArray();
        loops.Append(loop);
        return loops;
    }

    private static void BuildGeometry(Ctx ctx)
    {
        var doc = ctx.Doc;
        if (ctx.Spec.Kind.Flat) { BuildStrokes(ctx); return; }

        var shapes = ctx.Spec.Shapes(ctx.Values);
        foreach (var shape in shapes)
        {
            using var sub = new SubTransaction(doc);
            sub.Start();
            try
            {
                var form = CreateForm(ctx, shape);
                doc.Regenerate();
                sub.Commit();
                ctx.Forms[shape.Source.Id] = form;
                ctx.Report.SolidsBuilt++;
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                if (sub.HasStarted() && !sub.HasEnded()) sub.RollBack();
                ctx.Report.Warnings.Add($"A peça \"{shape.Source.Id}\" não pôde ser criada ({error.Message.Split('\n')[0]}).");
            }
        }

        // material e visibilidade ligados aos parametros
        foreach (var solid in ctx.Spec.Solids)
        {
            if (!ctx.Forms.TryGetValue(solid.Id, out var form)) continue;
            try
            {
                if (solid.Material is not null && !solid.Void && form.get_Parameter(BuiltInParameter.MATERIAL_ID_PARAM) is { } materialParam)
                    ctx.Fm.AssociateElementParameterToFamilyParameter(materialParam, ctx.Params[solid.Material]);
                if (solid.Visible is not null && !solid.Void && form.get_Parameter(BuiltInParameter.IS_VISIBLE_PARAM) is { } visibleParam)
                    ctx.Fm.AssociateElementParameterToFamilyParameter(visibleParam, ctx.Params[solid.Visible]);
            }
            catch (Exception error)
            {
                ctx.Report.Warnings.Add($"Material/visibilidade de \"{solid.Id}\" não foi ligado ao parâmetro ({error.Message.Split('\n')[0]}).");
            }
        }

        // vazios recortam as pecas que atravessam
        foreach (var hole in shapes.Where(s => s.Source.Void && ctx.Forms.ContainsKey(s.Source.Id)))
        {
            var (hmin, hmax) = hole.Bounds();
            foreach (var target in shapes.Where(s => !s.Source.Void && ctx.Forms.ContainsKey(s.Source.Id)))
            {
                var (tmin, tmax) = target.Bounds();
                if (hmin.X > tmax.X || hmax.X < tmin.X || hmin.Y > tmax.Y || hmax.Y < tmin.Y || hmin.Z > tmax.Z || hmax.Z < tmin.Z) continue;
                try
                {
                    var solidElement = ctx.Forms[target.Source.Id];
                    var voidElement = ctx.Forms[hole.Source.Id];
                    if (SolidSolidCutUtils.CanElementCutElement(voidElement, solidElement, out _))
                        SolidSolidCutUtils.AddCutBetweenSolids(doc, solidElement, voidElement);
                }
                catch (Exception)
                {
                    // O vazio nao toca essa peca de verdade (as caixas envolventes se cruzam, os solidos nao): segue.
                }
            }
        }
    }

    private static Element CreateForm(Ctx ctx, Spec.SolidShape shape)
    {
        var doc = ctx.Doc;
        var create = doc.FamilyCreate;
        var solid = !shape.Source.Void;
        switch (shape)
        {
            case Spec.BoxShape b:
            {
                var plane = SketchPlane.Create(doc, Plane.CreateByNormalAndOrigin(XYZ.BasisZ, Pt(ctx, 0, 0, b.Z1)));
                var loop = Loop([Pt(ctx, b.X1, b.Y1, b.Z1), Pt(ctx, b.X2, b.Y1, b.Z1), Pt(ctx, b.X2, b.Y2, b.Z1), Pt(ctx, b.X1, b.Y2, b.Z1)]);
                return create.NewExtrusion(solid, Loops(loop), plane, Ft(b.Z2 - b.Z1));
            }
            case Spec.ExtrusionShape e:
            {
                var normal = e.Plane switch { "xz" => XYZ.BasisY, "yz" => XYZ.BasisX, _ => XYZ.BasisZ };
                var points = e.Profile.Select(p => e.At(p, e.From)).Select(p => Pt(ctx, p.X, p.Y, p.Z)).ToList();
                var plane = SketchPlane.Create(doc, Plane.CreateByNormalAndOrigin(normal, points[0]));
                return create.NewExtrusion(solid, Loops(Loop(points)), plane, Ft(e.To - e.From));
            }
            case Spec.CylinderShape c:
            {
                var (normal, ax, ay, center) = CylinderFrame(ctx, c);
                var plane = SketchPlane.Create(doc, Plane.CreateByNormalAndOrigin(normal, center));
                var loop = new CurveArray();
                loop.Append(Arc.Create(center, Ft(c.Radius), 0, Math.PI, ax, ay));
                loop.Append(Arc.Create(center, Ft(c.Radius), Math.PI, 2 * Math.PI, ax, ay));
                var extrusion = create.NewExtrusion(solid, Loops(loop), plane, Ft(c.To - c.From));
                // O Revit extruda no sentido da normal do plano de croqui; se ela saiu invertida, o cilindro iria para o outro lado.
                doc.Regenerate();
                var box = extrusion.get_BoundingBox(null);
                var axis = c.Axis switch { 'x' => XYZ.BasisX, 'y' => XYZ.BasisY, _ => XYZ.BasisZ };
                if (box is not null && box.Min.DotProduct(axis) < center.DotProduct(axis) - Ft(0.5))
                {
                    extrusion.StartOffset = 0;
                    extrusion.EndOffset = -Ft(c.To - c.From);
                }
                return extrusion;
            }
            case Spec.RevolveShape r:
            {
                XYZ At(Spec.P2 p) => r.Axis switch
                {
                    'x' => Pt(ctx, p.V, r.C1 + p.U, r.C2),
                    'y' => Pt(ctx, r.C1 + p.U, p.V, r.C2),
                    _ => Pt(ctx, r.C1 + p.U, r.C2, p.V),
                };
                var (origin, direction, normal) = r.Axis switch
                {
                    'x' => (Pt(ctx, 0, r.C1, r.C2), XYZ.BasisX, XYZ.BasisZ),
                    'y' => (Pt(ctx, r.C1, 0, r.C2), XYZ.BasisY, XYZ.BasisZ),
                    _ => (Pt(ctx, r.C1, r.C2, 0), XYZ.BasisZ, XYZ.BasisY),
                };
                // O plano do croqui passa pelo eixo; se essa coordenada e uma conta, ele nasce num plano de referencia e anda com ele.
                var plane = HostPlane(ctx, r.Axis == 'z' ? 'y' : 'z', ((Spec.RevolveSolid)r.Source).C2, normal, origin);
                var axisLine = Line.CreateBound(origin, origin + direction);
                return create.NewRevolution(solid, Loops(Loop(r.Profile.Select(At).ToList())), plane, axisLine, 0, 2 * Math.PI);
            }
            case Spec.SphereShape s:
            {
                var bottom = Pt(ctx, s.X, s.Y, s.Z - s.Radius);
                var top = Pt(ctx, s.X, s.Y, s.Z + s.Radius);
                var side = Pt(ctx, s.X + s.Radius, s.Y, s.Z);
                var loop = new CurveArray();
                loop.Append(Arc.Create(bottom, top, side));
                loop.Append(Line.CreateBound(top, bottom));
                var plane = HostPlane(ctx, 'y', ((Spec.SphereSolid)s.Source).Y, XYZ.BasisY, bottom);
                return create.NewRevolution(solid, Loops(loop), plane, Line.CreateBound(bottom, top), 0, 2 * Math.PI);
            }
            case Spec.BlendShape b:
            {
                var plane = SketchPlane.Create(doc, Plane.CreateByNormalAndOrigin(XYZ.BasisZ, Pt(ctx, 0, 0, b.From)));
                var bottom = Loop(b.Bottom.Select(p => Pt(ctx, p.U, p.V, b.From)).ToList());
                var top = Loop(b.Top.Select(p => Pt(ctx, p.U, p.V, b.To)).ToList());
                var blend = create.NewBlend(solid, top, bottom, plane);
                doc.Regenerate();
                var box = blend.get_BoundingBox(null);
                if (box is not null && Math.Abs(ToMm(box.Max.Z - box.Min.Z) - (b.To - b.From)) > 0.5)
                {
                    blend.BottomOffset = 0;
                    blend.TopOffset = Ft(b.To - b.From);
                }
                return blend;
            }
            case Spec.SweepShape s:
            {
                var points = s.Path.Select(p => Pt(ctx, p.X, p.Y, p.Z)).ToList();
                var normal = PathNormal(points);
                var flat = Math.Abs(Math.Abs(normal.X) - 1) < 1e-6 ? 'x' : Math.Abs(Math.Abs(normal.Y) - 1) < 1e-6 ? 'y' : Math.Abs(Math.Abs(normal.Z) - 1) < 1e-6 ? 'z' : ' ';
                var first = ((Spec.SweepSolid)s.Source).Path[0];
                var plane = flat == ' '
                    ? SketchPlane.Create(doc, Plane.CreateByNormalAndOrigin(normal, points[0]))
                    : HostPlane(ctx, flat, flat switch { 'x' => first.X, 'y' => first.Y, _ => first.Z }, normal, points[0]);
                var path = new CurveArray();
                for (var i = 1; i < points.Count; i++) path.Append(Line.CreateBound(points[i - 1], points[i]));
                var section = new CurveArray();
                if (s.Round)
                {
                    section.Append(Arc.Create(XYZ.Zero, Ft(s.Radius), 0, Math.PI, XYZ.BasisX, XYZ.BasisY));
                    section.Append(Arc.Create(XYZ.Zero, Ft(s.Radius), Math.PI, 2 * Math.PI, XYZ.BasisX, XYZ.BasisY));
                }
                else
                {
                    var (hw, hh) = (Ft(s.Width / 2), Ft(s.Height / 2));
                    section = Loop([new XYZ(-hw, -hh, 0), new XYZ(hw, -hh, 0), new XYZ(hw, hh, 0), new XYZ(-hw, hh, 0)]);
                }
                var profile = doc.Application.Create.NewCurveLoopsProfile(Loops(section));
                return create.NewSweep(solid, path, plane, profile, 0, ProfilePlaneLocation.Start);
            }
            default:
                throw new InvalidOperationException("forma desconhecida");
        }
    }

    /// <summary>
    /// O plano de croqui de uma peca. No modo parametrico, quando a posicao dele e uma conta, ele e criado sobre o plano de
    /// referencia daquela medida: o croqui inteiro anda junto quando o parametro muda.
    /// </summary>
    private static SketchPlane HostPlane(Ctx ctx, char axis, Expr position, XYZ normal, XYZ origin)
    {
        if (ctx.Spec.Mode == Spec.FamilyMode.Parametric && !position.IsConstant)
        {
            try
            {
                if (PlaneFor(ctx, axis, position) is { } reference && ctx.Doc.GetElement(reference) is ReferencePlane host)
                    return SketchPlane.Create(ctx.Doc, host.Id);
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException error) { Debug(ctx, "plano de croqui: " + error.Message); }
        }
        return SketchPlane.Create(ctx.Doc, Plane.CreateByNormalAndOrigin(normal, origin));
    }

    private static (XYZ Normal, XYZ Ax, XYZ Ay, XYZ Center) CylinderFrame(Ctx ctx, Spec.CylinderShape c) => c.Axis switch
    {
        'x' => (XYZ.BasisX, XYZ.BasisY, XYZ.BasisZ, Pt(ctx, c.From, c.C1, c.C2)),
        'y' => (XYZ.BasisY, XYZ.BasisX, XYZ.BasisZ, Pt(ctx, c.C1, c.From, c.C2)),
        _ => (XYZ.BasisZ, XYZ.BasisX, XYZ.BasisY, Pt(ctx, c.C1, c.C2, c.From)),
    };

    private static XYZ PathNormal(IReadOnlyList<XYZ> points)
    {
        for (var i = 1; i + 1 < points.Count; i++)
        {
            var n = (points[i] - points[0]).CrossProduct(points[i + 1] - points[0]);
            if (n.GetLength() > 1e-9) return n.Normalize();
        }
        var dir = (points[^1] - points[0]).Normalize();
        var helper = Math.Abs(dir.Z) < 0.9 ? XYZ.BasisZ : XYZ.BasisX;
        return dir.CrossProduct(helper).Normalize();
    }

    private static void BuildStrokes(Ctx ctx)
    {
        var doc = ctx.Doc;
        var view = ctx.Plan ?? throw new InvalidOperationException("O template não tem uma vista para desenhar.");
        XYZ P(Spec.P2 p) => new(Ft(p.U), Ft(p.V), 0);
        var strokes = ctx.Spec.StrokesAt(ctx.Values);
        // Anotacao parametrica: arcos de ate 90 graus. Um meio-circulo preso so pelas pontas e pelo raio fica no limite (a corda
        // e o diametro) e o Revit nao segura o raio; em quartos, pontas e raio fecham o arco sem ambiguidade.
        var quarters = ctx.Spec.Kind.Key == "annotation" && ctx.Spec.Params.Count > 0;
        for (var index = 0; index < strokes.Count; index++)
        {
            if (strokes[index] is not { } stroke) continue;
            var made = new List<Element>();
            void Draw(Curve curve) => made.Add(doc.FamilyCreate.NewDetailCurve(view, curve));
            using var sub = new SubTransaction(doc);
            sub.Start();
            try
            {
                switch (stroke.Kind)
                {
                    case "line":
                        Draw(Line.CreateBound(P(stroke.Points[0]), P(stroke.Points[1])));
                        break;
                    case "circle":
                    {
                        var c = P(stroke.Points[0]);
                        var halves = Arcs(c, Ft(stroke.Radius), 0, 2 * Math.PI, quarters ? 4 : 2);
                        if (stroke.Filled && TryFill(doc, view, halves) is { } disc) { made.Add(disc); break; }
                        foreach (var half in halves) Draw(half);
                        break;
                    }
                    case "arc":
                    {
                        var (a0, a1) = (Math.Min(stroke.StartDeg, stroke.EndDeg) * Math.PI / 180, Math.Max(stroke.StartDeg, stroke.EndDeg) * Math.PI / 180);
                        if (a1 - a0 >= 2 * Math.PI - 1e-6) a1 = a0 + 2 * Math.PI - 1e-3;
                        foreach (var piece in Arcs(P(stroke.Points[0]), Ft(stroke.Radius), a0, a1, quarters ? (int)Math.Ceiling((a1 - a0) / (Math.PI / 2) - 1e-9) : 1)) Draw(piece);
                        break;
                    }
                    case "poly":
                    {
                        var points = stroke.Points.Select(P).ToList();
                        var curves = new List<Curve>();
                        for (var i = 0; i + 1 < points.Count; i++)
                            if (points[i].DistanceTo(points[i + 1]) > Ft(0.01)) curves.Add(Line.CreateBound(points[i], points[i + 1]));
                        if (stroke.Closed && points[^1].DistanceTo(points[0]) > Ft(0.01)) curves.Add(Line.CreateBound(points[^1], points[0]));
                        if (stroke.Filled && stroke.Closed && TryFill(doc, view, curves) is { } region) { made.Add(region); break; }
                        foreach (var curve in curves) Draw(curve);
                        break;
                    }
                    case "text":
                    {
                        var typeId = doc.GetDefaultElementTypeId(ElementTypeGroup.TextNoteType);
                        if (typeId == ElementId.InvalidElementId) throw new InvalidOperationException("o template não tem tipo de texto");
                        made.Add(TextNote.Create(doc, view.Id, P(stroke.Points[0]), stroke.Text, typeId));
                        break;
                    }
                }
                sub.Commit();
                ctx.StrokeForms[index] = made;
                ctx.Report.StrokesBuilt++;
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                if (sub.HasStarted() && !sub.HasEnded()) sub.RollBack();
                ctx.Report.Warnings.Add($"Um traço ({stroke.Kind}) não pôde ser criado ({error.Message.Split('\n')[0]}).");
            }
        }
    }

    private static List<Curve> Arcs(XYZ center, double radius, double from, double to, int pieces)
    {
        pieces = Math.Max(1, pieces);
        var step = (to - from) / pieces;
        return Enumerable.Range(0, pieces).Select(i => (Curve)Arc.Create(center, radius, from + i * step, from + (i + 1) * step, XYZ.BasisX, XYZ.BasisY)).ToList();
    }

    private static Element? TryFill(Document doc, View view, IReadOnlyList<Curve> curves)
    {
        try
        {
            var type = new FilteredElementCollector(doc).OfClass(typeof(FilledRegionType)).FirstElementId();
            if (type == ElementId.InvalidElementId) return null;
            return FilledRegion.Create(doc, type, view.Id, [CurveLoop.Create(curves.ToList())]);
        }
        catch (Exception)
        {
            return null; // sem regiao preenchida neste template: fica o contorno
        }
    }

    // ---- restricoes (modo parametrico) ----

    private static XYZ AxisVector(char axis) => axis switch { 'x' => XYZ.BasisX, 'y' => XYZ.BasisY, _ => XYZ.BasisZ };

    /// <summary>
    /// O plano de referencia de uma medida num eixo, criado e cotado na primeira vez. Constante: cota travada. Parametro ou conta:
    /// a cota recebe o parametro como rotulo (para contas, um parametro auxiliar com a formula).
    /// </summary>
    private static Reference? PlaneFor(Ctx ctx, char axis, Expr expr)
    {
        var value = ctx.V(expr);
        var baseRef = axis switch { 'x' => ctx.BaseX, 'y' => ctx.BaseY, _ => ctx.BaseZ };
        if (baseRef is null) return null;
        if (Math.Abs(value) < 0.01) return expr.IsConstant ? baseRef : null; // conta que da zero agora: nao ha como cotar

        var key = axis + "|" + (expr.IsConstant ? "c" + Math.Round(value, 2).ToString(System.Globalization.CultureInfo.InvariantCulture) : ctx.Formula(expr));
        if (ctx.Planes.TryGetValue(key, out var known)) return known;

        var doc = ctx.Doc;
        var reach = ctx.Reach;
        var view = axis == 'z' ? ctx.Front : ctx.Plan;
        if (view is null) return null;
        var plane = axis switch
        {
            'x' => doc.FamilyCreate.NewReferencePlane(new XYZ(Ft(value), Ft(reach), 0), new XYZ(Ft(value), Ft(-reach), 0), XYZ.BasisZ, view),
            'y' => doc.FamilyCreate.NewReferencePlane(new XYZ(Ft(-reach), Ft(value), 0), new XYZ(Ft(reach), Ft(value), 0), XYZ.BasisZ, view),
            _ => doc.FamilyCreate.NewReferencePlane(new XYZ(Ft(-reach), 0, Ft(value + ctx.ZBase)), new XYZ(Ft(reach), 0, Ft(value + ctx.ZBase)), XYZ.BasisY, view),
        };
        doc.Regenerate();
        var planeRef = plane.GetReference();

        var offset = Ft(-(reach + ctx.Gap + ctx.Step * (ctx.DimCount++ % 12)));
        var line = axis switch
        {
            'x' => Line.CreateBound(new XYZ(0, offset, 0), new XYZ(Ft(value), offset, 0)),
            'y' => Line.CreateBound(new XYZ(offset, 0, 0), new XYZ(offset, Ft(value), 0)),
            _ => Line.CreateBound(new XYZ(offset, 0, Ft(ctx.ZBase)), new XYZ(offset, 0, Ft(value + ctx.ZBase))),
        };
        var refs = new ReferenceArray();
        refs.Append(baseRef);
        refs.Append(planeRef);
        Label(ctx, doc.FamilyCreate.NewDimension(view, line, refs), axis, expr, value);
        ctx.Planes[key] = planeRef;
        return planeRef;
    }

    /// <summary>Constante: cota travada. Parametro: rotulo. Conta: um parametro auxiliar com a formula como rotulo.</summary>
    private static void Label(Ctx ctx, Dimension dimension, char axis, Expr expr, double value)
    {
        if (expr.IsConstant)
        {
            // Cota de raio nao aceita trava: nesse caso a medida fixa vira um parametro auxiliar, como as contas.
            try { dimension.IsLocked = true; return; }
            catch (Autodesk.Revit.Exceptions.ApplicationException) { }
        }
        if (!expr.IsConstant && expr.AsName is { } direct && value > 0)
        {
            dimension.FamilyLabel = ctx.Params[direct];
        }
        else
        {
            var signed = value > 0 ? expr : Negate(expr);
            var formula = ctx.Formula(signed);
            if (!ctx.Helpers.TryGetValue(formula, out var helper))
            {
                helper = ctx.Fm.AddParameter($"c{char.ToUpperInvariant(axis)}{ctx.Helpers.Count + 1}", GroupTypeId.Constraints, SpecTypeId.Length, false);
                ctx.Fm.SetFormula(helper, formula);
                ctx.Helpers[formula] = helper;
            }
            dimension.FamilyLabel = helper;
        }
    }

    /// <summary>
    /// Familia de anotacao: o Revit nao deixa criar planos de referencia, entao cada linha ou ponta e cotada direto a partir do
    /// plano da origem (ou alinhada a ele, quando esta em cima dele).
    /// </summary>
    private static void PinDirect(Ctx ctx, Pin pin)
    {
        var doc = ctx.Doc;
        var baseRef = pin.Axis == 'x' ? ctx.BaseX : ctx.BaseY;
        if (baseRef is null) return;
        var value = ctx.V(pin.Expr);
        if (Math.Abs(value) < 0.001)
        {
            if (pin.Expr.IsConstant) doc.FamilyCreate.NewAlignment(pin.View, baseRef, pin.Target);
            return;
        }
        var offset = Ft(-(ctx.Reach + ctx.Gap + ctx.Step * (ctx.DimCount++ % 12)));
        var line = pin.Axis == 'x'
            ? Line.CreateBound(new XYZ(0, offset, 0), new XYZ(Ft(value), offset, 0))
            : Line.CreateBound(new XYZ(offset, 0, 0), new XYZ(offset, Ft(value), 0));
        var refs = new ReferenceArray();
        refs.Append(baseRef);
        refs.Append(pin.Target);
        Label(ctx, doc.FamilyCreate.NewDimension(pin.View, line, refs), pin.Axis, pin.Expr, value);
    }

    private static Expr Negate(Expr expr) => expr switch
    {
        Expr.Neg n => n.Inner,
        Expr.Bin { Op: '*' or '/', Left: Expr.Neg left } b => new Expr.Bin(b.Op, left.Inner, b.Right),
        _ => new Expr.Neg(expr),
    };

    private static View? ViewAcross(Ctx ctx, char faceAxis) => faceAxis == 'z' ? ctx.Front : ctx.Plan;

    private static void Constrain(Ctx ctx, Spec.Solid solid)
    {
        var doc = ctx.Doc;
        var form = ctx.Forms[solid.Id];
        // (eixo, valor arredondado em centesimos de mm) -> a expressao daquela face
        var faces = new Dictionary<(char Axis, long Key), Expr>();
        void Face(char axis, Expr expr) => faces.TryAdd((axis, (long)Math.Round(ctx.V(expr) * 100)), expr);

        switch (solid)
        {
            case Spec.BoxSolid b:
                Face('x', b.X1); Face('x', b.X2); Face('y', b.Y1); Face('y', b.Y2); Face('z', b.Z1); Face('z', b.Z2);
                break;
            case Spec.ExtrusionSolid e:
            {
                var (u, v, n) = e.Plane switch { "xz" => ('x', 'z', 'y'), "yz" => ('y', 'z', 'x'), _ => ('x', 'y', 'z') };
                Face(n, e.From); Face(n, e.To);
                for (var i = 0; i < e.Profile.Count; i++)
                {
                    var a = e.Profile[i];
                    var b2 = e.Profile[(i + 1) % e.Profile.Count];
                    if (Math.Abs(ctx.V(a.U) - ctx.V(b2.U)) < 0.01) Face(u, a.U.IsConstant ? b2.U : a.U);
                    if (Math.Abs(ctx.V(a.V) - ctx.V(b2.V)) < 0.01) Face(v, a.V.IsConstant ? b2.V : a.V);
                }
                break;
            }
            case Spec.CylinderSolid c:
                Face(c.Axis, c.From); Face(c.Axis, c.To);
                ConstrainCircle(ctx, c, (Extrusion)form);
                break;
            case Spec.BlendSolid b:
                Face('z', b.From); Face('z', b.To);
                break;
        }

        doc.Regenerate();
        // Os pontos do croqui (perfil, caminho) vao para os planos das suas coordenadas: e o que faz revolucao, tubo, transicao,
        // esfera e os lados inclinados de uma extrusao acompanharem os parametros.
        var pins = new List<Pin>();
        try { SketchPins(ctx, solid, form, pins); }
        catch (Exception error) when (error is not OutOfMemoryException) { pins.Clear(); }
        // As faces sao lidas todas antes de criar qualquer plano: mexer no documento invalida a geometria que esta sendo percorrida.
        var targets = new List<(char Axis, Expr Expr, Reference Face)>();
        foreach (var item in form.get_Geometry(new Options { ComputeReferences = true }))
        {
            if (item is not Autodesk.Revit.DB.Solid body) continue;
            foreach (Autodesk.Revit.DB.Face face in body.Faces)
            {
                if (face is not PlanarFace planar || planar.Reference is null) continue;
                var normal = planar.FaceNormal;
                char axis;
                if (Math.Abs(Math.Abs(normal.X) - 1) < 1e-6) axis = 'x';
                else if (Math.Abs(Math.Abs(normal.Y) - 1) < 1e-6) axis = 'y';
                else if (Math.Abs(Math.Abs(normal.Z) - 1) < 1e-6) axis = 'z';
                else continue;
                var value = ToMm(planar.Origin.DotProduct(AxisVector(axis))) - (axis == 'z' ? ctx.ZBase : 0);
                if (faces.TryGetValue((axis, (long)Math.Round(value * 100)), out var expr)) targets.Add((axis, expr, planar.Reference));
            }
        }
        foreach (var (axis, expr, faceRef) in targets)
        {
            var plane = PlaneFor(ctx, axis, expr);
            var view = ViewAcross(ctx, axis);
            if (plane is null || view is null) continue;
            try { doc.FamilyCreate.NewAlignment(view, plane, faceRef); }
            catch (Autodesk.Revit.Exceptions.ApplicationException) { /* essa face fica solta; o teste de flexao mostra se a peca acompanha */ }
        }
        ApplyPins(ctx, pins);
    }

    // ---- pontos de croqui presos a planos ----

    /// <summary>Uma referencia (linha, ponta ou centro) que deve ficar no plano de uma coordenada.</summary>
    private sealed record Pin(View View, Reference Target, char Axis, Expr Expr);

    /// <summary>Um vertice conhecido: a conta de cada coordenada, nos eixos do plano do croqui.</summary>
    private sealed record Vertex((char Axis, Expr Expr)[] Coords);

    private static View? ViewFor(Ctx ctx, char normalAxis) => normalAxis switch { 'z' => ctx.Plan, 'y' => ctx.Front, _ => ctx.Side };
    private static double Along(XYZ point, char axis) => ToMm(point.DotProduct(AxisVector(axis)));
    private static double Global(Ctx ctx, char axis, Expr expr) => ctx.V(expr) + (axis == 'z' ? ctx.ZBase : 0);

    private static Expr Sum(Expr a, Expr b, bool minus = false)
    {
        if (a is Expr.Num x && b is Expr.Num y) return Expr.Constant(minus ? x.Value - y.Value : x.Value + y.Value);
        if (b is Expr.Num { Value: 0 }) return a;
        if (a is Expr.Num { Value: 0 }) return minus ? Negate(b) : b;
        return new Expr.Bin(minus ? '-' : '+', a, b);
    }

    /// <summary>centro + k × raio, com k fixo (a ponta de um arco fica sempre no mesmo angulo).</summary>
    private static Expr Offset(Expr center, Expr radius, double k)
    {
        if (Math.Abs(k) < 1e-4) return center;
        if (Math.Abs(Math.Abs(k) - 1) < 1e-4) return Sum(center, radius, k < 0);
        return Sum(center, new Expr.Bin('*', radius, Expr.Constant(Math.Round(Math.Abs(k), 4))), k < 0);
    }

    private static void ApplyPins(Ctx ctx, List<Pin> pins)
    {
        foreach (var pin in pins)
        {
            if (ctx.Spec.Kind.Key == "annotation")
            {
                try { PinDirect(ctx, pin); }
                catch (Autodesk.Revit.Exceptions.ApplicationException error) { Debug(ctx, $"pin {pin.Axis} {ctx.Formula(pin.Expr)}: {error.Message}"); }
                continue;
            }
            var plane = PlaneFor(ctx, pin.Axis, pin.Expr);
            if (plane is null) continue;
            try { ctx.Doc.FamilyCreate.NewAlignment(pin.View, plane, pin.Target); }
            catch (Autodesk.Revit.Exceptions.ApplicationException) { /* fica solto; o teste de flexao mostra */ }
        }
    }

    /// <summary>Uma restricao recusada fica solta e o teste de flexao conta; com GBFAM_DEBUG=1 o motivo vai para os avisos.</summary>
    private static void Debug(Ctx ctx, string message)
    {
        if (Environment.GetEnvironmentVariable("GBFAM_DEBUG") == "1") ctx.Report.Warnings.Add("[debug] " + message.Split('\n')[0]);
    }

    private static List<CurveElement> CurvesOf(Document doc, Sketch? sketch) =>
        sketch is null ? [] : sketch.GetAllElements().Select(doc.GetElement).OfType<CurveElement>().ToList();

    /// <summary>
    /// Linhas retas de um croqui: a que e perpendicular a um eixo vai inteira para o plano daquela coordenada; as pontas das
    /// inclinadas vao, cada uma, para os dois planos do seu vertice. <paramref name="skipAxisLines"/>: as linhas alinhadas aos
    /// eixos ja estao presas pelas faces (extrusao).
    /// </summary>
    private static void LinePins(Ctx ctx, View? view, IEnumerable<CurveElement> curves, IReadOnlyList<Vertex> vertices, bool skipAxisLines, List<Pin> pins)
    {
        if (view is null) return;
        int Find(XYZ point)
        {
            for (var i = 0; i < vertices.Count; i++)
                if (vertices[i].Coords.All(c => Math.Abs(Along(point, c.Axis) - Global(ctx, c.Axis, c.Expr)) < 0.05)) return i;
            return -1;
        }
        var lines = curves.Where(c => c.GeometryCurve is Line)
            .Select(c => (Line)c.GeometryCurve).Select(l => (Line: l, A: Find(l.GetEndPoint(0)), B: Find(l.GetEndPoint(1))))
            .Where(c => c.A >= 0 && c.B >= 0).ToList();
        var done = new HashSet<(int Vertex, char Axis)>();
        foreach (var (line, a, b) in lines)
            foreach (var (axis, ea) in vertices[a].Coords)
            {
                var eb = vertices[b].Coords.First(c => c.Axis == axis).Expr;
                if (Math.Abs(ctx.V(ea) - ctx.V(eb)) >= 0.01) continue;
                done.Add((a, axis));
                done.Add((b, axis));
                if (!skipAxisLines && line.Reference is { } reference) pins.Add(new Pin(view, reference, axis, ea.IsConstant ? eb : ea));
            }
        foreach (var (line, a, b) in lines)
            foreach (var (end, vertex) in new[] { (0, a), (1, b) })
                foreach (var (axis, expr) in vertices[vertex].Coords)
                {
                    if (!done.Add((vertex, axis))) continue;
                    Reference? reference;
                    try { reference = line.GetEndPointReference(end); } catch (Exception) { continue; }
                    if (reference is not null) pins.Add(new Pin(view, reference, axis, expr));
                }
    }

    /// <summary>Liga a marca de centro dos arcos (sem ela o centro nao tem referencia). Chamar antes de <see cref="ArcPins"/>.</summary>
    private static void ShowCenters(Document doc, IEnumerable<CurveElement> curves)
    {
        var any = false;
        foreach (var curve in curves.Where(c => c.GeometryCurve is Arc))
            any |= curve.get_Parameter(BuiltInParameter.ARC_CURVE_CNTR_MRK_VISIBLE)?.Set(1) ?? false;
        if (any) doc.Regenerate();
    }

    /// <summary>Arcos: o centro vai para os planos das duas coordenadas; com raio parametrico, as pontas vao para centro + k × raio.</summary>
    private static void ArcPins(Ctx ctx, View? view, IEnumerable<CurveElement> curves, (char Axis, Expr Expr) c1, (char Axis, Expr Expr) c2, Expr radius, List<Pin> pins, bool radiusByDimension = false)
    {
        if (view is null) return;
        foreach (var element in curves)
        {
            if (element.GeometryCurve is not Arc arc) continue;
            // Com planos de referencia, o centro vai para os planos. Na anotacao (radiusByDimension) o centro nao aceita cota:
            // as duas pontas ficam cotadas nos dois eixos e o raio ganha uma cota propria.
            if (!radiusByDimension)
            {
                try
                {
                    // A referencia do centro do arco nao tem metodo proprio na API: e a ":1:LINEAR" do elemento.
                    var center = Reference.ParseFromStableRepresentation(ctx.Doc, element.UniqueId + ":1:LINEAR");
                    pins.Add(new Pin(view, center, c1.Axis, c1.Expr));
                    pins.Add(new Pin(view, center, c2.Axis, c2.Expr));
                }
                catch (Exception error) { Debug(ctx, "centro: " + error.Message); }
                if (radius.IsConstant) continue;
            }
            for (var end = 0; end < 2; end++)
            {
                Reference? reference;
                try { reference = arc.GetEndPointReference(end); } catch (Exception) { continue; }
                if (reference is null) continue;
                var point = arc.GetEndPoint(end);
                foreach (var (axis, expr) in new[] { c1, c2 })
                {
                    var k = (Along(point, axis) - Along(arc.Center, axis)) / ToMm(arc.Radius);
                    pins.Add(new Pin(view, reference, axis, Offset(expr, radius, k)));
                }
            }
        }
    }

    private static void SketchPins(Ctx ctx, Spec.Solid solid, Element form, List<Pin> pins)
    {
        var doc = ctx.Doc;
        switch (solid)
        {
            case Spec.ExtrusionSolid e when form is Extrusion extrusion:
            {
                var (u, v, n) = e.Plane switch { "xz" => ('x', 'z', 'y'), "yz" => ('y', 'z', 'x'), _ => ('x', 'y', 'z') };
                LinePins(ctx, ViewFor(ctx, n), CurvesOf(doc, extrusion.Sketch), e.Profile.Select(p => new Vertex([(u, p.U), (v, p.V)])).ToList(), true, pins);
                break;
            }
            case Spec.RevolveSolid r when form is Revolution revolution:
            {
                // raio no primeiro eixo, altura no segundo; o croqui fica de frente (eixo z) ou em planta (eixos x e y)
                var (radial, height, normal) = r.Axis switch { 'x' => ('y', 'x', 'z'), 'y' => ('x', 'y', 'z'), _ => ('x', 'z', 'y') };
                var view = ViewFor(ctx, normal);
                LinePins(ctx, view, CurvesOf(doc, revolution.Sketch), r.Profile.Select(p => new Vertex([(radial, Sum(r.C1, p.R)), (height, p.H)])).ToList(), false, pins);
                // O eixo e preso sempre, mesmo com centro fixo: solto, o Revit o amarra sozinho ao plano mais proximo, e quando
                // esse plano anda o perfil cruza o eixo.
                if (view is not null && revolution.Axis?.GeometryCurve.Reference is { } axis) pins.Add(new Pin(view, axis, radial, r.C1));
                break;
            }
            case Spec.SphereSolid s when form is Revolution ball:
            {
                var view = ViewFor(ctx, 'y');
                ShowCenters(doc, CurvesOf(doc, ball.Sketch));
                var curves = CurvesOf(doc, ball.Sketch);
                LinePins(ctx, view, curves, [new Vertex([('x', s.X), ('z', Sum(s.Z, s.Radius, true))]), new Vertex([('x', s.X), ('z', Sum(s.Z, s.Radius))])], false, pins);
                ArcPins(ctx, view, curves, ('x', s.X), ('z', s.Z), s.Radius, pins);
                break;
            }
            case Spec.BlendSolid b when form is Blend blend:
            {
                var view = ViewFor(ctx, 'z');
                LinePins(ctx, view, CurvesOf(doc, blend.BottomSketch), b.Bottom.Select(p => new Vertex([('x', p.U), ('y', p.V)])).ToList(), false, pins);
                LinePins(ctx, view, CurvesOf(doc, blend.TopSketch), b.Top.Select(p => new Vertex([('x', p.U), ('y', p.V)])).ToList(), false, pins);
                break;
            }
            case Spec.SweepSolid s when form is Sweep sweep:
            {
                // O caminho precisa estar num plano de frente, de lado ou em planta para ter planos de referencia onde prender.
                var points = s.Path.Select(p => new XYZ(ctx.V(p.X), ctx.V(p.Y), ctx.V(p.Z))).ToList();
                var normal = PathNormal(points);
                var flat = Math.Abs(Math.Abs(normal.X) - 1) < 1e-6 ? 'x' : Math.Abs(Math.Abs(normal.Y) - 1) < 1e-6 ? 'y' : Math.Abs(Math.Abs(normal.Z) - 1) < 1e-6 ? 'z' : ' ';
                if (flat == ' ') break;
                Expr Coord((Expr X, Expr Y, Expr Z) p, char axis) => axis switch { 'x' => p.X, 'y' => p.Y, _ => p.Z };
                var inPlane = "xyz".Where(a => a != flat).ToArray();
                LinePins(ctx, ViewFor(ctx, flat), CurvesOf(doc, sweep.PathSketch), s.Path.Select(p => new Vertex([(inPlane[0], Coord(p, inPlane[0])), (inPlane[1], Coord(p, inPlane[1]))])).ToList(), false, pins);

                // A secao: so quando o tamanho dela e parametrico e o primeiro trecho segue um eixo (a secao fica num plano conhecido).
                var sized = new[] { s.Radius, s.Width, s.Height }.OfType<Expr>().Any(x => !x.IsConstant);
                var first = (points[1] - points[0]).Normalize();
                var along = Math.Abs(Math.Abs(first.X) - 1) < 1e-6 ? 'x' : Math.Abs(Math.Abs(first.Y) - 1) < 1e-6 ? 'y' : Math.Abs(Math.Abs(first.Z) - 1) < 1e-6 ? 'z' : ' ';
                if (!sized || along == ' ') break;
                var across = "xyz".Where(a => a != along).ToArray();
                var sectionView = ViewFor(ctx, along);
                var start = s.Path[0];
                if (s.Radius is not null)
                {
                    ShowCenters(doc, CurvesOf(doc, sweep.ProfileSketch));
                    ArcPins(ctx, sectionView, CurvesOf(doc, sweep.ProfileSketch), (across[0], Coord(start, across[0])), (across[1], Coord(start, across[1])), s.Radius, pins);
                }
                else if (sectionView is not null && s.Width is not null && s.Height is not null)
                {
                    foreach (var element in CurvesOf(doc, sweep.ProfileSketch))
                    {
                        if (element.GeometryCurve is not Line line || line.Reference is null) continue;
                        foreach (var axis in across)
                        {
                            var (p0, p1) = (Along(line.GetEndPoint(0), axis), Along(line.GetEndPoint(1), axis));
                            if (Math.Abs(p0 - p1) > 0.01) continue;
                            var off = p0 - Global(ctx, axis, Coord(start, axis));
                            var (hw, hh) = (ctx.V(s.Width) / 2, ctx.V(s.Height) / 2);
                            Expr? size = Math.Abs(hw - hh) < 0.01 ? (axis == across[0] ? s.Width : s.Height)
                                : Math.Abs(Math.Abs(off) - hw) < 0.05 ? s.Width : Math.Abs(Math.Abs(off) - hh) < 0.05 ? s.Height : null;
                            if (size is not null) pins.Add(new Pin(sectionView, line.Reference, axis, Sum(Coord(start, axis), new Expr.Bin('/', size, Expr.Constant(2)), off < 0)));
                        }
                    }
                }
                break;
            }
        }
    }

    // ---- familias 2D ----

    private static List<CurveElement> StrokeCurves(Ctx ctx, int index)
    {
        var doc = ctx.Doc;
        var curves = new List<CurveElement>();
        foreach (var element in ctx.StrokeForms[index])
        {
            if (element is CurveElement curve) curves.Add(curve);
            else if (element is FilledRegion region)
                curves.AddRange(CurvesOf(doc, new FilteredElementCollector(doc).OfClass(typeof(Sketch)).Cast<Sketch>().FirstOrDefault(k => k.OwnerId == region.Id)));
        }
        return curves;
    }

    private static void ConstrainStroke(Ctx ctx, int index)
    {
        var def = ctx.Spec.Lines[index];
        var view = ctx.Plan;
        var pins = new List<Pin>();
        if (def.Kind is "circle" or "arc" && def.Radius is not null)
        {
            ShowCenters(ctx.Doc, StrokeCurves(ctx, index));
            ArcPins(ctx, view, StrokeCurves(ctx, index), ('x', def.Points[0].U), ('y', def.Points[0].V), def.Radius, pins, ctx.Spec.Kind.Key == "annotation");
        }
        else
        {
            ctx.Doc.Regenerate();
            LinePins(ctx, view, StrokeCurves(ctx, index), def.Points.Select(p => new Vertex([('x', p.U), ('y', p.V)])).ToList(), false, pins);
        }
        ApplyPins(ctx, pins);

        // Anotacao: as pontas estao cotadas; a cota de raio fecha o arco.
        if (ctx.Spec.Kind.Key != "annotation" || view is null || def.Kind is not ("circle" or "arc") || def.Radius is null) return;
        foreach (var element in StrokeCurves(ctx, index))
        {
            if (element.GeometryCurve is not Arc arc || arc.Reference is null) continue;
            try { Label(ctx, ctx.Doc.FamilyCreate.NewRadialDimension(view, arc.Reference, arc.Evaluate(0.5, true)), 'r', def.Radius, ctx.V(def.Radius)); }
            catch (Autodesk.Revit.Exceptions.ApplicationException error) { Debug(ctx, "raio: " + error.Message); }
        }
    }

    private static (double MinX, double MinY, double MaxX, double MaxY)? Extent(IEnumerable<XYZ> points)
    {
        var list = points.ToList();
        return list.Count == 0 ? null : (ToMm(list.Min(p => p.X)), ToMm(list.Min(p => p.Y)), ToMm(list.Max(p => p.X)), ToMm(list.Max(p => p.Y)));
    }

    private static (double MinX, double MinY, double MaxX, double MaxY)? Extent(Spec.Stroke stroke)
    {
        IEnumerable<XYZ> points = stroke.Kind switch
        {
            "circle" => Enumerable.Range(0, 72).Select(i => i * Math.PI / 36).Select(a => new XYZ(Ft(stroke.Points[0].U + stroke.Radius * Math.Cos(a)), Ft(stroke.Points[0].V + stroke.Radius * Math.Sin(a)), 0)),
            "arc" => Enumerable.Range(0, 73).Select(i => (Math.Min(stroke.StartDeg, stroke.EndDeg) + Math.Abs(stroke.EndDeg - stroke.StartDeg) * i / 72) * Math.PI / 180)
                .Select(a => new XYZ(Ft(stroke.Points[0].U + stroke.Radius * Math.Cos(a)), Ft(stroke.Points[0].V + stroke.Radius * Math.Sin(a)), 0)),
            _ => stroke.Points.Select(p => new XYZ(Ft(p.U), Ft(p.V), 0)),
        };
        return Extent(points);
    }

    /// <summary>O mesmo teste de flexao, para os tracos: muda as medidas, le onde cada traco foi parar e compara com a conta.</summary>
    private static void FlexCheckFlat(Ctx ctx)
    {
        var doc = ctx.Doc;
        var spec = ctx.Spec;
        var free = spec.Params.Where(p => p.Kind == ParamKind.Length && p.Formula is null && p.Number > 0).ToList();
        var driven = ctx.StrokeForms.Keys.Where(i => spec.Lines[i].Kind != "text" && spec.Lines[i].Exprs().Any(e => !e.IsConstant)).OrderBy(i => i).ToList();
        ctx.Report.Driven = driven.Count;
        if (free.Count == 0 || driven.Count == 0) return;

        var overrides = free.ToDictionary(p => p.Name, p => Math.Round(p.Number * 1.12, 2), StringComparer.OrdinalIgnoreCase);
        IReadOnlyList<Spec.Stroke?> before, after;
        try
        {
            before = spec.StrokesAt(ctx.Values);
            after = spec.StrokesAt(spec.Values(null, overrides));
        }
        catch (ExprException) { return; }

        using var transaction = new Transaction(doc, "GB Famílias IA: teste de flexão");
        var quiet = new Quiet();
        var options = transaction.GetFailureHandlingOptions();
        options.SetFailuresPreprocessor(quiet);
        options.SetClearAfterRollback(true);
        transaction.SetFailureHandlingOptions(options);
        transaction.Start();
        try
        {
            foreach (var param in free)
                ctx.Fm.Set(ctx.Params[param.Name], Ft(overrides[param.Name]));
            doc.Regenerate();
            foreach (var index in driven)
            {
                var name = $"traço {index + 1}";
                // Arcos medidos em pontos ao longo da curva: a malha do Revit (Tessellate) corta o topo dos arcos pequenos.
                var actual = Extent(StrokeCurves(ctx, index).Select(c => c.GeometryCurve).SelectMany(g => g is Line
                    ? new[] { g.GetEndPoint(0), g.GetEndPoint(1) }
                    : Enumerable.Range(0, 65).Select(i => g.Evaluate(i / 64.0, true))));
                if (after[index] is not { } target || before[index] is not { } origin || actual is not { } got || Extent(target) is not { } want || Extent(origin) is not { } was)
                {
                    ctx.Report.NotFollowing.Add(name);
                    continue;
                }
                // A tolerancia acompanha o tamanho da mudanca: num simbolo de 10 mm, 12% e pouco mais de 1 mm.
                var moved = new[] { want.MinX - was.MinX, want.MinY - was.MinY, want.MaxX - was.MaxX, want.MaxY - was.MaxY }.Max(Math.Abs);
                var tolerance = Math.Clamp(moved * 0.05, 0.01, 2);
                var off = new[] { got.MinX - want.MinX, got.MinY - want.MinY, got.MaxX - want.MaxX, got.MaxY - want.MaxY }.Max(Math.Abs);
                if (off < tolerance) ctx.Report.Following++;
                else ctx.Report.NotFollowing.Add(name);
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            ctx.Report.NotFollowing.Clear();
            ctx.Report.Following = 0;
            ctx.Report.NotFollowing.AddRange(driven.Select(i => $"traço {i + 1}"));
            ctx.Report.Warnings.Add($"O teste de flexão falhou ({error.Message.Split('\n')[0]}): a família pode não aceitar outras medidas.");
        }
        finally
        {
            if (transaction.HasStarted() && !transaction.HasEnded()) transaction.RollBack();
        }
    }

    /// <summary>O centro do circulo do croqui e travado nos planos das duas coordenadas; raio com parametro trava as pontas do arco.</summary>
    private static void ConstrainCircle(Ctx ctx, Spec.CylinderSolid c, Extrusion extrusion)
    {
        var doc = ctx.Doc;
        var (a1, a2) = c.Axis switch { 'x' => ('y', 'z'), 'y' => ('x', 'z'), _ => ('x', 'y') };
        var view = c.Axis switch { 'x' => ctx.Side, 'y' => ctx.Front, _ => ctx.Plan };
        if (view is null) return;
        var arcs = extrusion.Sketch.GetAllElements().Select(doc.GetElement).OfType<CurveElement>().Where(e => e.GeometryCurve is Arc).ToList();
        if (arcs.Count == 0) return;

        var first = arcs[0];
        first.get_Parameter(BuiltInParameter.ARC_CURVE_CNTR_MRK_VISIBLE)?.Set(1);
        doc.Regenerate();
        // A referencia do centro do arco nao tem metodo proprio na API: e a ":1:LINEAR" do elemento (a ":0:LINEAR" e a curva).
        Reference center;
        try { center = Reference.ParseFromStableRepresentation(doc, first.UniqueId + ":1:LINEAR"); }
        catch (Exception) { return; }

        foreach (var (axis, expr) in new[] { (a1, c.C1), (a2, c.C2) })
        {
            if (expr.IsConstant && Math.Abs(ctx.V(expr)) >= 0.01 && !c.Exprs().Any(e => !e.IsConstant)) continue;
            var plane = PlaneFor(ctx, axis, expr);
            if (plane is null) continue;
            try { doc.FamilyCreate.NewAlignment(view, plane, center); }
            catch (Autodesk.Revit.Exceptions.ApplicationException) { }
        }

        if (c.Radius.IsConstant) return;
        // As pontas do primeiro meio-arco ficam em centro + raio e centro - raio no primeiro eixo do croqui.
        var axisVector = AxisVector(a1);
        var centerValue = ctx.V(c.C1);
        foreach (var end in new[] { 0, 1 })
        {
            Reference endRef;
            XYZ point;
            try
            {
                endRef = first.GeometryCurve.GetEndPointReference(end);
                point = first.GeometryCurve.GetEndPoint(end);
            }
            catch (Exception) { continue; }
            if (endRef is null) continue;
            var at = ToMm(point.DotProduct(axisVector)) - (a1 == 'z' ? ctx.ZBase : 0);
            Expr edge = at > centerValue ? new Expr.Bin('+', c.C1, c.Radius) : new Expr.Bin('-', c.C1, c.Radius);
            var plane = PlaneFor(ctx, a1, edge);
            if (plane is null) continue;
            try { doc.FamilyCreate.NewAlignment(view, plane, endRef); }
            catch (Autodesk.Revit.Exceptions.ApplicationException) { }
        }
    }

    // ---- teste de flexao e tipos ----

    private static bool Matches(Ctx ctx, Spec.SolidShape expected, Element form)
    {
        var box = form.get_BoundingBox(null);
        if (box is null) return false;
        var (min, max) = expected.Bounds();
        const double tolerance = 2.0;
        return Math.Abs(ToMm(box.Min.X) - min.X) < tolerance && Math.Abs(ToMm(box.Max.X) - max.X) < tolerance
            && Math.Abs(ToMm(box.Min.Y) - min.Y) < tolerance && Math.Abs(ToMm(box.Max.Y) - max.Y) < tolerance
            && Math.Abs(ToMm(box.Min.Z) - ctx.ZBase - min.Z) < tolerance && Math.Abs(ToMm(box.Max.Z) - ctx.ZBase - max.Z) < tolerance;
    }

    /// <summary>
    /// Tubo: confere quanto cada lado da caixa andou. Na secao retangular a API nao diz qual lado e a largura, entao cada
    /// lado pode ter andado pela largura ou pela altura.
    /// </summary>
    private static bool Moved(Spec.SweepShape was, Spec.SweepShape now, BoundingBoxXYZ? before, BoundingBoxXYZ? after)
    {
        if (before is null || after is null) return false;
        (double Was, double Now)[] halves = was.Round ? [(was.Radius, now.Radius)] : [(was.Width / 2, now.Width / 2), (was.Height / 2, now.Height / 2)];
        double[] got =
        [
            ToMm(after.Min.X - before.Min.X), ToMm(after.Min.Y - before.Min.Y), ToMm(after.Min.Z - before.Min.Z),
            ToMm(after.Max.X - before.Max.X), ToMm(after.Max.Y - before.Max.Y), ToMm(after.Max.Z - before.Max.Z),
        ];
        var wants = halves.Select(h =>
        {
            var (min0, max0) = was.BoundsWith(h.Was);
            var (min1, max1) = now.BoundsWith(h.Now);
            return new[] { min1.X - min0.X, min1.Y - min0.Y, min1.Z - min0.Z, max1.X - max0.X, max1.Y - max0.Y, max1.Z - max0.Z };
        }).ToList();
        return Enumerable.Range(0, 6).All(i => wants.Any(w => Math.Abs(got[i] - w[i]) < 1.0));
    }

    /// <summary>
    /// Muda os comprimentos em 12% numa transacao que e desfeita e confere, peca por peca, se a geometria foi junto. E o que
    /// permite dizer ao usuario, com base no Revit e nao na intencao, quantas pecas acompanham os parametros.
    /// </summary>
    private static void FlexCheck(Ctx ctx)
    {
        var doc = ctx.Doc;
        var spec = ctx.Spec;
        var free = spec.Params.Where(p => p.Kind == ParamKind.Length && p.Formula is null && p.Number > 0).ToList();
        var driven = spec.Solids.Where(s => ctx.Forms.ContainsKey(s.Id) && !s.Void && s.Exprs().Any(e => !e.IsConstant)).ToList();
        ctx.Report.Driven = driven.Count;
        if (free.Count == 0 || driven.Count == 0) return;

        var overrides = free.ToDictionary(p => p.Name, p => Math.Round(p.Number * 1.12), StringComparer.OrdinalIgnoreCase);
        Dictionary<string, double> flexed;
        try { flexed = spec.Values(null, overrides); }
        catch (ExprException) { return; }
        var shapes = spec.Solids.Select(s => { try { return s.Eval(n => flexed[n]); } catch (ExprException) { return null; } }).ToList();
        // Tubo: a caixa calculada e folgada nas pontas, entao compara-se quanto cada lado andou, e nao onde ele esta.
        var boxesBefore = driven.Where(s => s is Spec.SweepSolid).ToDictionary(s => s.Id, s => ctx.Forms[s.Id].get_BoundingBox(null));

        using var transaction = new Transaction(doc, "GB Famílias IA: teste de flexão");
        var quiet = new Quiet();
        var options = transaction.GetFailureHandlingOptions();
        options.SetFailuresPreprocessor(quiet);
        options.SetClearAfterRollback(true);
        transaction.SetFailureHandlingOptions(options);
        transaction.Start();
        try
        {
            foreach (var param in free)
                ctx.Fm.Set(ctx.Params[param.Name], Ft(overrides[param.Name]));
            doc.Regenerate();
            foreach (var solid in driven)
            {
                var expected = shapes[spec.Solids.ToList().IndexOf(solid)];
                var follows = expected is not null && expected.Problem() is null
                    && (solid is Spec.SweepSolid
                        ? Moved((Spec.SweepShape)solid.Eval(n => ctx.Values[n]), (Spec.SweepShape)expected!, boxesBefore[solid.Id], ctx.Forms[solid.Id].get_BoundingBox(null))
                        : Matches(ctx, expected, ctx.Forms[solid.Id]));
                if (follows) ctx.Report.Following++;
                else ctx.Report.NotFollowing.Add(solid.Id);
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            ctx.Report.NotFollowing.Clear();
            ctx.Report.Following = 0;
            ctx.Report.NotFollowing.AddRange(driven.Select(s => s.Id));
            ctx.Report.Warnings.Add($"O teste de flexão falhou ({error.Message.Split('\n')[0]}): a família pode não aceitar outras medidas.");
        }
        finally
        {
            if (transaction.HasStarted() && !transaction.HasEnded()) transaction.RollBack();
        }
    }

    private static void BuildTypes(Ctx ctx)
    {
        var spec = ctx.Spec;
        var fm = ctx.Fm;
        var types = spec.Types.ToList();
        if (types.Count == 0) { ctx.Report.Types = 1; return; }

        // No modo forma fiel a geometria nao acompanha as medidas: so vale um tipo, com as medidas padrao.
        if (spec.Mode == Spec.FamilyMode.Faithful && !spec.Kind.Flat)
        {
            var geometric = spec.Solids.SelectMany(s => s.Exprs()).SelectMany(e => e.Names()).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var before = types.Count;
            types = types.Where(t => t.Numbers.All(n => !geometric.Contains(n.Key) || Math.Abs(n.Value - ctx.Values[n.Key]) < 0.01)).ToList();
            if (types.Count < before)
                ctx.Report.Warnings.Add($"{before - types.Count} tipo(s) com outras medidas ficaram de fora: no modo \"forma fiel\" a geometria não muda com os parâmetros.");
            if (types.Count == 0) { ctx.Report.Types = 1; return; }
        }

        var created = 0;
        Autodesk.Revit.DB.FamilyType? firstType = null;
        for (var i = 0; i < types.Count; i++)
        {
            var type = types[i];
            var index = i;
            var ok = Run(ctx.Doc, "GB Famílias IA: tipo " + type.Name, () =>
            {
                if (index == 0 && created == 0) fm.RenameCurrentType(type.Name);
                else fm.NewType(type.Name);
                foreach (var param in spec.Params.Where(p => p.Formula is null && !p.Instance))
                {
                    if (type.Numbers.TryGetValue(param.Name, out var number)) SetValue(ctx, param, number, "");
                    else if (type.Texts.TryGetValue(param.Name, out var text)) SetValue(ctx, param, 0, text);
                    else SetValue(ctx, param, param.Number, param.Text);
                }
                ctx.Doc.Regenerate();
            }, out var error);
            if (ok)
            {
                created++;
                firstType ??= fm.CurrentType;
            }
            else ctx.Report.Warnings.Add($"O tipo \"{type.Name}\" não pôde ser criado ({error ?? "o Revit recusou as medidas"}).");
        }
        ctx.Report.Types = Math.Max(created, 1);
        if (firstType is not null && created > 1)
            Run(ctx.Doc, "GB Famílias IA: tipo inicial", () => fm.CurrentType = firstType, out _);
    }
}
