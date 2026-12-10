using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using Gestaobim.Cotas.Core;

namespace Gestaobim.Cotas.Revit;

/// <summary>O que o extrator tirou da vista: o resumo para o planejador e as <see cref="Reference"/> nativas por id.</summary>
public sealed class Extraction
{
    public required ViewSummary Summary { get; init; }
    public required IReadOnlyDictionary<string, Reference> References { get; init; }
    public required IReadOnlyList<string> Warnings { get; init; }
    public required XYZ Origin { get; init; }
    public required XYZ Right { get; init; }
    public required XYZ Up { get; init; }

    /// <summary>Contornos das paredes e dos ambientes para a previa desenhada da janela.</summary>
    public IReadOnlyList<PlanLine> Segments { get; init; } = [];

    public XYZ Point(double xMm, double yMm) => Origin + Right * (xMm / ViewExtractor.FtToMm) + Up * (yMm / ViewExtractor.FtToMm);
}

/// <summary>
/// Extracao deterministica: percorre a vista e entrega as referencias GEOMETRICAS validas (faces de parede, eixos, planos de portas e
/// janelas) com um id curto cada. Nenhuma coordenada vem da IA. Tudo em milimetros nos eixos da vista (x para a direita, y para cima),
/// entao plantas, cortes e elevacoes seguem o mesmo caminho.
/// </summary>
public static class ViewExtractor
{
    public const double FtToMm = 304.8;
    // O Revit so cria cota entre planos exatamente paralelos: uma parede 0,1 grau torta da cota invalida (valor -1). Por isso a tolerancia e
    // minima (2 microrradianos): o que nao for paralelo de verdade fica de fora e e avisado.
    private const double AngleTolerance = 2e-6;
    private const double MinOpeningHalfMm = 10;

    public static bool IsSupported(View view) =>
        !view.IsTemplate
        && view is ViewPlan
        && view.ViewType is ViewType.FloorPlan or ViewType.CeilingPlan or ViewType.EngineeringPlan or ViewType.AreaPlan;

    public static Extraction Extract(Document doc, View view, ICollection<ElementId>? onlyThese = null)
    {
        if (!IsSupported(view)) throw new InvalidOperationException("Abra uma planta para cotar. Cortes e elevações ainda não são cotados por esta versão (a cota vertical precisa de níveis e lajes); vistas 3D, folhas, legendas e tabelas também não.");
        var origin = view.Origin;
        var warnings = new List<string>();
        var raw = new List<Raw>();
        // Selecionar ambientes no Revit e um pedido ("cote estes ambientes"), nao um filtro de paredes: os ambientes saem da
        // selecao e o resto da vista continua disponivel para as cadeias de fachada.
        var picked = onlyThese is { Count: > 0 } ? onlyThese.ToList() : new List<ElementId>();
        var pickedRooms = picked.Where(id => doc.GetElement(id) is Room).Select(id => id.Value).ToHashSet();
        picked.RemoveAll(id => doc.GetElement(id) is Room);
        var restrict = picked.Count > 0 ? new HashSet<ElementId>(picked) : null;
        bool Allowed(Element e) => restrict is null || restrict.Contains(e.Id);
        var (right, up, angle, share) = DominantBasis(doc, view, Allowed);
        if (Math.Abs(angle) > 1e-4) warnings.Add($"A obra está girada {angle:0.##}° em relação à vista: as cotas seguem a direção das paredes.");
        if (share is > 0 and < 0.5) warnings.Add($"Só {share:P0} do comprimento das paredes segue uma direção comum; as demais não podem ser cotadas em cadeia.");

        double Along(XYZ p, XYZ axis) => (p - origin).DotProduct(axis) * FtToMm;

        // ---- paredes: as duas faces de cada parede alinhada com a vista
        var skewed = 0;
        var curtain = 0;
        var segments = new List<PlanLine>();
        var wallSegs = new List<WallSeg>();
        var viewLevel = (view as ViewPlan)?.GenLevel?.Id;
        var roomWalls = RoomBoundingWalls(doc, view);
        foreach (var wall in new FilteredElementCollector(doc, view.Id).OfClass(typeof(Wall)).Cast<Wall>().Where(Allowed))
        {
            if (wall.Location is not LocationCurve { Curve: Line line }) continue;
            if (wall.CurtainGrid is not null) { curtain++; continue; }
            var along = line.Direction;
            Dir measure;
            XYZ measureAxis, otherAxis;
            if (IsAlong(along, right)) { measure = Dir.Y; measureAxis = up; otherAxis = right; }
            else if (IsAlong(along, up)) { measure = Dir.X; measureAxis = right; otherAxis = up; }
            else { skewed++; continue; }

            var a = Along(line.GetEndPoint(0), otherAxis);
            var b = Along(line.GetEndPoint(1), otherAxis);
            var lo = Math.Min(a, b);
            var hi = Math.Max(a, b);
            // Along ja devolve milimetros: a previa usa a mesma unidade dos ambientes e das cadeias.
            var center = Along(line.GetEndPoint(0), measureAxis);
            segments.Add(measure == Dir.Y
                ? new PlanLine(lo, center, hi, center)
                : new PlanLine(center, lo, center, hi));
            wallSegs.Add(measure == Dir.Y
                ? new WallSeg(wall.Id.Value, lo, center, hi, center, roomWalls.Contains(wall.Id.Value))
                : new WallSeg(wall.Id.Value, center, lo, center, hi, roomWalls.Contains(wall.Id.Value)));
            foreach (var layer in new[] { ShellLayerType.Exterior, ShellLayerType.Interior })
            {
                IList<Reference> faces;
                try { faces = HostObjectUtils.GetSideFaces(wall, layer); }
                catch (Autodesk.Revit.Exceptions.ArgumentException) { continue; }
                foreach (var reference in faces)
                {
                    if (wall.GetGeometryObjectFromReference(reference) is not PlanarFace face) continue;
                    var normal = face.FaceNormal;
                    if (!IsAlong(normal, measureAxis)) continue;
                    raw.Add(new Raw(measure, RefKind.InteriorFace, Along(face.Origin, measureAxis), lo, hi, $"Parede {wall.Name}", wall.Id.Value, reference)
                    { OwnLevel = viewLevel is null || wall.LevelId == viewLevel });
                }
            }
        }
        if (skewed > 0) warnings.Add($"{skewed} parede(s) fora do alinhamento das demais (inclinadas) foram ignoradas.");

        // Parede do pavimento de baixo (ou de cima) que a vista tambem mostra, exatamente sob a parede deste nivel: as faces coincidem e
        // so poluiriam as cadeias (a outra face dela vira um trecho de 15 cm). Fica a face da parede do nivel da vista.
        var stacked = 0;
        var keptFaces = new List<Raw>();
        foreach (var face in raw.OrderBy(r => r.OwnLevel ? 0 : 1).ThenByDescending(r => r.PerpMax - r.PerpMin))
        {
            var twin = keptFaces.Any(k => k.Dir == face.Dir && k.ElementId != face.ElementId && Math.Abs(k.Pos - face.Pos) < 1
                                          && Math.Min(k.PerpMax, face.PerpMax) - Math.Max(k.PerpMin, face.PerpMin) >= 0.5 * Math.Min(k.PerpMax - k.PerpMin, face.PerpMax - face.PerpMin));
            if (twin) stacked++; else keptFaces.Add(face);
        }
        if (stacked > 0) { raw.Clear(); raw.AddRange(keptFaces); }

        // A planta costuma mostrar o terreno: muros de divisa e paredes soltas nao sao a edificacao. Sem esse filtro, a cota total mede o
        // lote e as cadeias de fachada perdem os vaos. Quem selecionou paredes antes de abrir ja escolheu o que cotar.
        HashSet<long>? buildingWalls = null;
        if (restrict is null && wallSegs.Count > 1)
        {
            var found = BuildingFinder.Find(wallSegs);
            if (found.Left.Count > 0)
            {
                buildingWalls = found.Keep.ToHashSet();
                raw.RemoveAll(r => !buildingWalls.Contains(r.ElementId));
                warnings.Add($"{found.Left.Count} parede(s) fora da edificação (muros, divisas, paredes soltas no terreno) ficaram fora das cadeias. Para cotá-las, selecione-as no Revit antes de abrir o GB Cotas.");
            }
        }
        if (curtain > 0) warnings.Add($"{curtain} parede(s)-cortina foram ignoradas.");

        var xRefs = raw.Where(r => r.Dir == Dir.X).ToList();
        var yRefs = raw.Where(r => r.Dir == Dir.Y).ToList();
        if (xRefs.Count == 0 || yRefs.Count == 0)
            throw new InvalidOperationException($"Não encontrei paredes retas e paralelas nas duas direções (paredes ignoradas: {skewed} inclinadas, {curtain} cortina). " + string.Join(" ", warnings));
        var building = new Box(xRefs.Min(r => r.Pos), yRefs.Min(r => r.Pos), xRefs.Max(r => r.Pos), yRefs.Max(r => r.Pos));
        for (var i = 0; i < raw.Count; i++)
        {
            var r = raw[i];
            var min = r.Dir == Dir.X ? building.MinX : building.MinY;
            var max = r.Dir == Dir.X ? building.MaxX : building.MaxY;
            if (Math.Abs(r.Pos - min) <= 2 || Math.Abs(r.Pos - max) <= 2) raw[i] = r with { Kind = RefKind.ExteriorFace };
        }

        // ---- eixos
        foreach (var grid in new FilteredElementCollector(doc, view.Id).OfClass(typeof(Grid)).Cast<Grid>().Where(Allowed))
        {
            if (grid.Curve is not Line line) continue;
            var along = line.Direction;
            if (IsAlong(along, up))
            {
                var p0 = Along(line.GetEndPoint(0), up);
                var p1 = Along(line.GetEndPoint(1), up);
                raw.Add(new Raw(Dir.X, RefKind.Axis, Along(line.GetEndPoint(0), right), Math.Min(p0, p1), Math.Max(p0, p1), $"Eixo {grid.Name}", grid.Id.Value, new Reference(grid)));
            }
            else if (IsAlong(along, right))
            {
                var p0 = Along(line.GetEndPoint(0), right);
                var p1 = Along(line.GetEndPoint(1), right);
                raw.Add(new Raw(Dir.Y, RefKind.Axis, Along(line.GetEndPoint(0), up), Math.Min(p0, p1), Math.Max(p0, p1), $"Eixo {grid.Name}", grid.Id.Value, new Reference(grid)));
            }
        }

        // ---- portas e janelas: a posicao de cada plano sai de cotas descartaveis (a API nao da a geometria do plano de referencia)
        var unresolved = 0;
        var openings = new List<FamilyInstance>();
        foreach (var category in new[] { BuiltInCategory.OST_Doors, BuiltInCategory.OST_Windows })
            openings.AddRange(new FilteredElementCollector(doc, view.Id).OfCategory(category).WhereElementIsNotElementType().OfType<FamilyInstance>().Where(Allowed)
                .Where(o => buildingWalls is null || o.Host is not Wall host || buildingWalls.Contains(host.Id.Value)));
        if (openings.Count > 0)
        {
            using var probe = new Transaction(doc, "GB Cotas: leitura das aberturas");
            probe.Start();
            try
            {
                foreach (var opening in openings)
                {
                    var resolved = ResolveOpening(doc, view, opening, origin, right, up);
                    if (resolved.Count < 2) { unresolved++; continue; }
                    raw.AddRange(resolved);
                }
            }
            finally
            {
                probe.RollBack();   // nada do que a leitura criou fica no projeto
            }
        }
        if (unresolved > 0) warnings.Add($"{unresolved} abertura(s) sem planos de referência utilizáveis (esquerda/direita) ou fora do alinhamento da vista foram ignoradas.");

        // ---- pilares: face a face de pilar, que e como o estrutural cota (a vista estrutural aceita EngineeringPlan)
        var columnFaces = 0;
        foreach (var category in new[] { BuiltInCategory.OST_StructuralColumns, BuiltInCategory.OST_Columns })
        {
            foreach (var column in new FilteredElementCollector(doc, view.Id).OfCategory(category).WhereElementIsNotElementType().OfType<FamilyInstance>().Where(Allowed))
            {
                var bb = column.get_BoundingBox(view);
                if (bb is null) continue;
                var xs = new List<double>();
                var ys = new List<double>();
                foreach (var x in new[] { bb.Min.X, bb.Max.X })
                    foreach (var y in new[] { bb.Min.Y, bb.Max.Y })
                    {
                        var corner = new XYZ(x, y, bb.Min.Z) - origin;
                        xs.Add(corner.DotProduct(right) * FtToMm);
                        ys.Add(corner.DotProduct(up) * FtToMm);
                    }
                var x0 = xs.Min(); var x1 = xs.Max(); var y0 = ys.Min(); var y1 = ys.Max();
                if (buildingWalls is not null && !building.Expand(1000).Contains((x0 + x1) / 2, (y0 + y1) / 2)) continue;   // pilar do terreno
                var options = new Options { View = view, ComputeReferences = true, IncludeNonVisibleObjects = false };
                var seen = new HashSet<(Dir, long)>();
                foreach (var solid in column.get_Geometry(options)?.OfType<Solid>() ?? Array.Empty<Solid>())
                {
                    if (solid.Volume <= 0) continue;
                    foreach (var planar in solid.Faces.OfType<PlanarFace>())
                    {
                        if (planar.Reference is null) continue;
                        Dir dir;
                        XYZ axis;
                        if (IsAlong(planar.FaceNormal, right)) { dir = Dir.X; axis = right; }
                        else if (IsAlong(planar.FaceNormal, up)) { dir = Dir.Y; axis = up; }
                        else continue;
                        var pos = Math.Round(Along(planar.Origin, axis), 1);   // Along ja esta em mm
                        if (!seen.Add((dir, (long)Math.Round(pos * 10)))) continue;
                        raw.Add(new Raw(dir, RefKind.Column, pos, dir == Dir.X ? y0 : x0, dir == Dir.X ? y1 : x1, $"Pilar {column.Name}", column.Id.Value, planar.Reference));
                        columnFaces++;
                    }
                }
            }
        }
        if (columnFaces > 0) warnings.Add($"{columnFaces} face(s) de pilar usada(s) como referência.");

        // ---- ids estaveis (ordem por direcao e posicao) e o resumo
        var ordered = raw.OrderBy(r => r.Dir).ThenBy(r => r.Pos).ThenBy(r => r.Kind).ThenBy(r => r.ElementId).ToList();
        var refs = new List<RefPoint>();
        var map = new Dictionary<string, Reference>(StringComparer.Ordinal);
        var refByRaw = new Dictionary<Raw, string>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < ordered.Count; i++)
        {
            var r = ordered[i];
            var id = $"r{i + 1:000}";
            refs.Add(new RefPoint(id, r.Dir, r.Kind, Math.Round(r.Pos, 1), Math.Round(r.PerpMin, 1), Math.Round(r.PerpMax, 1), r.Label, r.ElementId, r.HostId));
            map[id] = r.Reference;
            refByRaw[r] = id;
        }

        var rooms = CollectRooms(doc, view, origin, right, up, ordered, refByRaw, pickedRooms, warnings);
        var obstacles = CollectObstacles(doc, view, origin, right, up);
        var existingDims = new FilteredElementCollector(doc, view.Id).OfClass(typeof(Dimension)).GetElementCount();
        if (existingDims > 0)
            warnings.Add($"A vista já tem {existingDims} cota(s): as novas cadeias desviam delas e podem ficar mais afastadas do prédio. Para recotar do zero, apague as cotas antigas antes.");
        var summary = new ViewSummary(view.Scale <= 0 ? 100 : view.Scale, view.Name, view.Discipline.ToString(), building, refs, obstacles, rooms);
        return new Extraction { Summary = summary, References = map, Warnings = warnings, Origin = origin, Right = right, Up = up, Segments = segments };
    }

    /// <summary>Paredes que delimitam algum ambiente da vista (pesam mais na escolha da edificacao).</summary>
    private static HashSet<long> RoomBoundingWalls(Document doc, View view)
    {
        var result = new HashSet<long>();
        var options = new SpatialElementBoundaryOptions();
        foreach (var room in new FilteredElementCollector(doc, view.Id).OfCategory(BuiltInCategory.OST_Rooms).WhereElementIsNotElementType().OfType<Room>())
        {
            IList<IList<BoundarySegment>>? loops;
            try { loops = room.GetBoundarySegments(options); }
            catch (Exception error) when (error is Autodesk.Revit.Exceptions.ApplicationException or Autodesk.Revit.Exceptions.InvalidOperationException) { continue; }
            if (loops is null) continue;
            foreach (var segment in loops.SelectMany(l => l))
                if (segment.ElementId is not null && segment.ElementId != ElementId.InvalidElementId) result.Add(segment.ElementId.Value);
        }
        return result;
    }

    private static bool IsAlong(XYZ direction, XYZ axis) => direction.CrossProduct(axis).GetLength() <= AngleTolerance;

    /// <summary>
    /// A base do desenho: a direcao dominante das paredes (a mais longa e as que sao paralelas ou perpendiculares a ela). Numa planta
    /// alinhada com a vista e a propria vista; numa planta de locacao girada ou numa obra torta, os eixos giram junto e as cotas saem
    /// paralelas as paredes.
    /// </summary>
    private static (XYZ U, XYZ V, double AngleDegrees, double Share) DominantBasis(Document doc, View view, Func<Element, bool> allowed)
    {
        var right = view.RightDirection;
        var up = view.UpDirection;
        var items = new List<(double Angle, double Length)>();
        foreach (var wall in new FilteredElementCollector(doc, view.Id).OfClass(typeof(Wall)).Cast<Wall>().Where(w => allowed(w)))
        {
            if (wall.Location is not LocationCurve { Curve: Line line } || wall.CurtainGrid is not null) continue;
            var d = line.Direction;
            var angle = Math.Atan2(d.DotProduct(up), d.DotProduct(right));
            angle = ((angle % (Math.PI / 2)) + Math.PI / 2) % (Math.PI / 2);       // 0..90 graus: paralela ou perpendicular e o mesmo eixo
            items.Add((angle, line.Length));
        }
        if (items.Count == 0) return (right, up, 0, 0);
        var total = items.Sum(i => i.Length);
        var best = items.OrderByDescending(i => i.Length).Take(30)
            .Select(seed => (Seed: seed.Angle, Weight: items.Where(i => Near(i.Angle, seed.Angle)).Sum(i => i.Length)))
            .OrderByDescending(c => c.Weight).First();
        var members = items.Where(i => Near(i.Angle, best.Seed)).ToList();
        // media ponderada com o salto de 90 graus tratado (angulos perto de 0 e de 90 sao o mesmo)
        var sin = members.Sum(m => Math.Sin(4 * m.Angle) * m.Length);
        var cos = members.Sum(m => Math.Cos(4 * m.Angle) * m.Length);
        var theta = (Math.Atan2(sin, cos) / 4 + Math.PI / 2) % (Math.PI / 2);
        if (theta > Math.PI / 4) theta -= Math.PI / 2;
        if (Math.Abs(theta) < 1e-9) theta = 0;
        var u = right * Math.Cos(theta) + up * Math.Sin(theta);
        var v = right * -Math.Sin(theta) + up * Math.Cos(theta);
        return (u, v, theta * 180 / Math.PI, best.Weight / total);
    }

    private static bool Near(double a, double b)
    {
        var d = Math.Abs(a - b);
        return Math.Min(d, Math.PI / 2 - d) <= 1e-5;
    }

    private sealed record Raw(Dir Dir, RefKind Kind, double Pos, double PerpMin, double PerpMax, string Label, long ElementId, Reference Reference, long? HostId = null)
    {
        /// <summary>A parede e do nivel da vista (e nao uma parede de outro pavimento que a vista tambem mostra).</summary>
        public bool OwnLevel { get; init; } = true;
    }

    private static List<Raw> ResolveOpening(Document doc, View view, FamilyInstance opening, XYZ origin, XYZ right, XYZ up)
    {
        var result = new List<Raw>();
        if (opening.Location is not LocationPoint location) return result;
        var hand = opening.HandOrientation;
        Dir measure;
        XYZ axis, other;
        if (IsAlong(hand, right)) { measure = Dir.X; axis = right; other = up; }
        else if (IsAlong(hand, up)) { measure = Dir.Y; axis = up; other = right; }
        else return result;

        var center = opening.GetReferences(FamilyInstanceReferenceType.CenterLeftRight).FirstOrDefault();
        if (center is null) return result;
        var candidates = opening.GetReferences(FamilyInstanceReferenceType.Left)
            .Concat(opening.GetReferences(FamilyInstanceReferenceType.Right))
            .Concat(opening.GetReferences(FamilyInstanceReferenceType.StrongReference)).ToList();
        if (candidates.Count == 0) return result;

        var point = location.Point;
        var centerPos = (point - origin).DotProduct(axis);                     // o plano central passa pelo ponto da familia
        var otherPos = (point - origin).DotProduct(other);
        var lineStart = origin + axis * (centerPos - 4) + other * (otherPos + 3);
        var lineEnd = origin + axis * (centerPos + 4) + other * (otherPos + 3);
        var line = Line.CreateBound(lineStart, lineEnd);

        var found = new List<(double Pos, Reference Reference)>();
        foreach (var candidate in candidates)
        {
            var refs = new ReferenceArray();
            refs.Append(center);
            refs.Append(candidate);
            try
            {
                var dimension = doc.Create.NewDimension(view, line, refs);
                if (dimension is null || !dimension.IsValidObject) continue;
                var value = dimension.Value ?? 0;
                // A origem de uma cota de dois pontos fica no meio dos dois: o plano candidato esta no simetrico do central.
                var pos = 2 * (dimension.Origin - origin).DotProduct(axis) - centerPos;
                if (value > 0.01 && Math.Abs(Math.Abs(pos - centerPos) - value) < 0.01) found.Add((pos, candidate));
            }
            catch (Exception error) when (error is Autodesk.Revit.Exceptions.ArgumentException or Autodesk.Revit.Exceptions.InvalidOperationException)
            {
                // Plano que nao e paralelo a esta direcao (por exemplo o do peitoril): nao serve.
            }
        }

        var left = found.Where(f => centerPos - f.Pos > MinOpeningHalfMm / FtToMm).OrderBy(f => centerPos - f.Pos).FirstOrDefault();
        var rightSide = found.Where(f => f.Pos - centerPos > MinOpeningHalfMm / FtToMm).OrderBy(f => f.Pos - centerPos).FirstOrDefault();
        if (left.Reference is null || rightSide.Reference is null) return result;

        // A faixa perpendicular e a da espessura da parede que hospeda (e o que diz a que fachada a abertura pertence).
        var thickness = (opening.Host as Wall)?.Width ?? 0.5;
        var perpMin = (otherPos - thickness / 2) * FtToMm;
        var perpMax = (otherPos + thickness / 2) * FtToMm;
        var label = $"{opening.Category?.Name}: {opening.Symbol?.FamilyName} - {opening.Name}";
        var host = (opening.Host as Wall)?.Id.Value;
        result.Add(new Raw(measure, RefKind.Opening, left.Pos * FtToMm, perpMin, perpMax, label + " (esq.)", opening.Id.Value, left.Reference, host));
        result.Add(new Raw(measure, RefKind.Opening, rightSide.Pos * FtToMm, perpMin, perpMax, label + " (dir.)", opening.Id.Value, rightSide.Reference, host));
        return result;
    }

    /// <summary>
    /// Ambientes da vista. Os circuitos vem do proprio Revit (SpatialElement.GetBoundarySegments) e dizem quais paredes delimitam cada
    /// ambiente; cada parede ja esta na lista de referencias com as duas faces, entao basta escolher a face do lado do ambiente. As
    /// aberturas que estao naquelas paredes e dentro do retangulo do ambiente tambem entram (sao os vaos da cadeia interna).
    /// </summary>
    private static List<RoomRef> CollectRooms(Document doc, View view, XYZ origin, XYZ right, XYZ up, List<Raw> ordered, Dictionary<Raw, string> refByRaw, ISet<long> pickedRooms, List<string> warnings)
    {
        var result = new List<RoomRef>();
        var options = new SpatialElementBoundaryOptions { SpatialElementBoundaryLocation = SpatialElementBoundaryLocation.Finish };
        double X(XYZ p) => (p - origin).DotProduct(right) * FtToMm;
        double Y(XYZ p) => (p - origin).DotProduct(up) * FtToMm;
        var skipped = 0;

        foreach (var room in new FilteredElementCollector(doc, view.Id).OfCategory(BuiltInCategory.OST_Rooms).WhereElementIsNotElementType().OfType<Room>().OrderBy(r => r.Number, StringComparer.Ordinal))
        {
            if (result.Count >= 200) break;
            IList<IList<BoundarySegment>>? loops;
            try { loops = room.GetBoundarySegments(options); }
            catch (Exception error) when (error is Autodesk.Revit.Exceptions.ApplicationException or Autodesk.Revit.Exceptions.InvalidOperationException) { skipped++; continue; }
            if (loops is null || loops.Count == 0) { skipped++; continue; }

            var xs = new List<double>();
            var ys = new List<double>();
            var ids = new List<(Dir Dir, string Id)>();
            var walls = new HashSet<long>();
            foreach (var segment in loops.SelectMany(loop => loop))
            {
                var curve = segment.GetCurve();
                if (curve is null) continue;
                var p0 = curve.GetEndPoint(0);
                var p1 = curve.GetEndPoint(1);
                var ax = X(p0); var ay = Y(p0);
                var bx = X(p1); var by = Y(p1);
                xs.Add(ax); xs.Add(bx); ys.Add(ay); ys.Add(by);
                if (segment.ElementId is null || segment.ElementId == ElementId.InvalidElementId) continue;
                var wallId = segment.ElementId.Value;
                walls.Add(wallId);

                // Parede ao longo de x produz referencia em y (e vice-versa); a face do lado do ambiente e a mais proxima do contorno.
                var alongX = Math.Abs(bx - ax) >= Math.Abs(by - ay);
                var dir = alongX ? Dir.Y : Dir.X;
                var target = alongX ? (ay + by) / 2 : (ax + bx) / 2;
                var face = ordered.Where(r => r.ElementId == wallId && r.Dir == dir && r.Kind != RefKind.Opening)
                    .OrderBy(r => Math.Abs(r.Pos - target)).FirstOrDefault();
                if (face is not null && Math.Abs(face.Pos - target) <= 400 && refByRaw.TryGetValue(face, out var faceId)) ids.Add((dir, faceId));
            }
            if (xs.Count == 0) { skipped++; continue; }

            var minX = xs.Min(); var maxX = xs.Max();
            var minY = ys.Min(); var maxY = ys.Max();
            foreach (var opening in ordered.Where(r => r.Kind == RefKind.Opening && r.HostId.HasValue && walls.Contains(r.HostId.Value)))
            {
                var inside = opening.Dir == Dir.X
                    ? opening.Pos >= minX - 1 && opening.Pos <= maxX + 1 && opening.PerpMax >= minY - 1 && opening.PerpMin <= maxY + 1
                    : opening.Pos >= minY - 1 && opening.Pos <= maxY + 1 && opening.PerpMax >= minX - 1 && opening.PerpMin <= maxX + 1;
                if (inside && refByRaw.TryGetValue(opening, out var openingId)) ids.Add((opening.Dir, openingId));
            }

            if (maxX - minX < 600 || maxY - minY < 600) { skipped++; continue; }
            var distinct = ids.GroupBy(i => i.Id, StringComparer.Ordinal).Select(g => g.First().Id).ToList();
            if (distinct.Count < 2) { skipped++; continue; }

            var name = string.IsNullOrWhiteSpace(room.Name) ? room.Number : room.Name.Trim();
            result.Add(new RoomRef($"q{result.Count + 1:00}", name, new Box(minX, minY, maxX, maxY), distinct, pickedRooms.Contains(room.Id.Value)));
        }

        if (skipped > 0) warnings.Add($"{skipped} ambiente(s) sem contorno fechado nesta vista (ou pequenos demais) foram ignorados.");
        return result;
    }

    private static List<Box> CollectObstacles(Document doc, View view, XYZ origin, XYZ right, XYZ up)
    {
        var boxes = new List<Box>();
        void AddAll(FilteredElementCollector collector)
        {
            foreach (var element in collector)
            {
                var bb = element.get_BoundingBox(view);
                if (bb is null) continue;
                var xs = new List<double>();
                var ys = new List<double>();
                foreach (var x in new[] { bb.Min.X, bb.Max.X })
                    foreach (var y in new[] { bb.Min.Y, bb.Max.Y })
                        foreach (var z in new[] { bb.Min.Z, bb.Max.Z })
                        {
                            var p = new XYZ(x, y, z) - origin;
                            xs.Add(p.DotProduct(right) * FtToMm);
                            ys.Add(p.DotProduct(up) * FtToMm);
                        }
                boxes.Add(new Box(xs.Min(), ys.Min(), xs.Max(), ys.Max()));
            }
        }
        AddAll(new FilteredElementCollector(doc, view.Id).OfClass(typeof(Dimension)));
        AddAll(new FilteredElementCollector(doc, view.Id).OfClass(typeof(TextNote)));
        AddAll(new FilteredElementCollector(doc, view.Id).OfClass(typeof(IndependentTag)));
        AddAll(new FilteredElementCollector(doc, view.Id).OfCategory(BuiltInCategory.OST_RoomTags).WhereElementIsNotElementType());
        return boxes;
    }
}
