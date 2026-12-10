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
        if (!spec.Kind.Flat && spec.Mode == Spec.FamilyMode.Parametric)
        {
            var far = Ft(ctx.Reach);
            if (ctx.BaseX is null && ctx.Plan is not null)
                ctx.BaseX = Pinned(doc.FamilyCreate.NewReferencePlane(new XYZ(0, far, 0), new XYZ(0, -far, 0), XYZ.BasisZ, ctx.Plan));
            if (ctx.BaseY is null && ctx.Plan is not null)
                ctx.BaseY = Pinned(doc.FamilyCreate.NewReferencePlane(new XYZ(-far, 0, 0), new XYZ(far, 0, 0), XYZ.BasisZ, ctx.Plan));
            if (ctx.BaseZ is null && ctx.Front is not null)
                ctx.BaseZ = Pinned(doc.FamilyCreate.NewReferencePlane(new XYZ(-far, 0, Ft(ctx.ZBase)), new XYZ(far, 0, Ft(ctx.ZBase)), XYZ.BasisY, ctx.Front));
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
                var plane = SketchPlane.Create(doc, Plane.CreateByNormalAndOrigin(normal, origin));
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
                var plane = SketchPlane.Create(doc, Plane.CreateByNormalAndOrigin(XYZ.BasisY, bottom));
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
                var plane = SketchPlane.Create(doc, Plane.CreateByNormalAndOrigin(normal, points[0]));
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
        foreach (var stroke in ctx.Spec.Strokes)
        {
            using var sub = new SubTransaction(doc);
            sub.Start();
            try
            {
                switch (stroke.Kind)
                {
                    case "line":
                        doc.FamilyCreate.NewDetailCurve(view, Line.CreateBound(P(stroke.Points[0]), P(stroke.Points[1])));
                        break;
                    case "circle":
                    {
                        var c = P(stroke.Points[0]);
                        if (stroke.Filled && TryFill(doc, view, [Arc.Create(c, Ft(stroke.Radius), 0, Math.PI, XYZ.BasisX, XYZ.BasisY), Arc.Create(c, Ft(stroke.Radius), Math.PI, 2 * Math.PI, XYZ.BasisX, XYZ.BasisY)])) break;
                        doc.FamilyCreate.NewDetailCurve(view, Arc.Create(c, Ft(stroke.Radius), 0, Math.PI, XYZ.BasisX, XYZ.BasisY));
                        doc.FamilyCreate.NewDetailCurve(view, Arc.Create(c, Ft(stroke.Radius), Math.PI, 2 * Math.PI, XYZ.BasisX, XYZ.BasisY));
                        break;
                    }
                    case "arc":
                    {
                        var (a0, a1) = (Math.Min(stroke.StartDeg, stroke.EndDeg) * Math.PI / 180, Math.Max(stroke.StartDeg, stroke.EndDeg) * Math.PI / 180);
                        if (a1 - a0 >= 2 * Math.PI - 1e-6) a1 = a0 + 2 * Math.PI - 1e-3;
                        doc.FamilyCreate.NewDetailCurve(view, Arc.Create(P(stroke.Points[0]), Ft(stroke.Radius), a0, a1, XYZ.BasisX, XYZ.BasisY));
                        break;
                    }
                    case "poly":
                    {
                        var points = stroke.Points.Select(P).ToList();
                        var curves = new List<Curve>();
                        for (var i = 0; i + 1 < points.Count; i++)
                            if (points[i].DistanceTo(points[i + 1]) > Ft(0.01)) curves.Add(Line.CreateBound(points[i], points[i + 1]));
                        if (stroke.Closed && points[^1].DistanceTo(points[0]) > Ft(0.01)) curves.Add(Line.CreateBound(points[^1], points[0]));
                        if (stroke.Filled && stroke.Closed && TryFill(doc, view, curves)) break;
                        foreach (var curve in curves) doc.FamilyCreate.NewDetailCurve(view, curve);
                        break;
                    }
                    case "text":
                    {
                        var typeId = doc.GetDefaultElementTypeId(ElementTypeGroup.TextNoteType);
                        if (typeId == ElementId.InvalidElementId) throw new InvalidOperationException("o template não tem tipo de texto");
                        TextNote.Create(doc, view.Id, P(stroke.Points[0]), stroke.Text, typeId);
                        break;
                    }
                }
                sub.Commit();
                ctx.Report.StrokesBuilt++;
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                if (sub.HasStarted() && !sub.HasEnded()) sub.RollBack();
                ctx.Report.Warnings.Add($"Um traço ({stroke.Kind}) não pôde ser criado ({error.Message.Split('\n')[0]}).");
            }
        }
    }

    private static bool TryFill(Document doc, View view, IReadOnlyList<Curve> curves)
    {
        try
        {
            var type = new FilteredElementCollector(doc).OfClass(typeof(FilledRegionType)).FirstElementId();
            if (type == ElementId.InvalidElementId) return false;
            FilledRegion.Create(doc, type, view.Id, [CurveLoop.Create(curves.ToList())]);
            return true;
        }
        catch (Exception)
        {
            return false; // sem regiao preenchida neste template: fica o contorno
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

        var offset = Ft(-(reach + 150 + 60 * (ctx.DimCount++ % 12)));
        var line = axis switch
        {
            'x' => Line.CreateBound(new XYZ(0, offset, 0), new XYZ(Ft(value), offset, 0)),
            'y' => Line.CreateBound(new XYZ(offset, 0, 0), new XYZ(offset, Ft(value), 0)),
            _ => Line.CreateBound(new XYZ(offset, 0, Ft(ctx.ZBase)), new XYZ(offset, 0, Ft(value + ctx.ZBase))),
        };
        var refs = new ReferenceArray();
        refs.Append(baseRef);
        refs.Append(planeRef);
        var dimension = doc.FamilyCreate.NewDimension(view, line, refs);

        if (expr.IsConstant)
        {
            dimension.IsLocked = true;
        }
        else if (expr.AsName is { } direct && value > 0)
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
        ctx.Planes[key] = planeRef;
        return planeRef;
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
            default:
                return; // revolucao, tubo, transicao e esfera ficam com a forma fixa
        }

        doc.Regenerate();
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
                if (expected is not null && expected.Problem() is null && Matches(ctx, expected, ctx.Forms[solid.Id])) ctx.Report.Following++;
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
