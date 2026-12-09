using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using Autodesk.Revit.UI;
using Gestaobim.Layout.Core;

namespace Gestaobim.Layout.Revit;

/// <summary>
/// Extrai a planta atual do Revit (paredes, portas, janelas, ambientes e moveis convertidos em retangulos com as mesmas medidas)
/// e tambem consegue extrair linhas base de arquivos DWG/DXF.
/// </summary>
public static class ProjectExtractor
{
    private static readonly BuiltInCategory[] FurnitureCategories =
    [
        BuiltInCategory.OST_Furniture,
        BuiltInCategory.OST_FurnitureSystems,
        BuiltInCategory.OST_Casework,
        BuiltInCategory.OST_PlumbingFixtures,
        BuiltInCategory.OST_SpecialityEquipment,
    ];

    public static RevitProjectSnapshot ExtractActiveView(UIApplication uiApp)
    {
        var uiDoc = uiApp.ActiveUIDocument ?? throw new InvalidOperationException("Abra um projeto no Revit antes de capturar a planta.");
        var doc = uiDoc.Document;
        var view = doc.ActiveView;
        if (view is not ViewPlan viewPlan)
            throw new InvalidOperationException("Abra uma planta de piso (Floor Plan) para capturar o projeto existente.");

        var level = viewPlan.GenLevel ?? new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().OrderBy(l => l.Elevation).FirstOrDefault()
                    ?? throw new InvalidOperationException("Não foi possível identificar o nível da planta.");

        // 1) Coleta paredes visiveis na vista
        var rawWalls = new List<(Wall Wall, XYZ A, XYZ B, double ThickMm, double HeightMm, bool IsExt, bool IsStruct)>();
        foreach (var wall in new FilteredElementCollector(doc, view.Id).OfClass(typeof(Wall)).Cast<Wall>())
        {
            if (wall.Location is not LocationCurve lc || lc.Curve is not Line line) continue;
            var a = line.GetEndPoint(0);
            var b = line.GetEndPoint(1);
            if (a.DistanceTo(b) < 0.1) continue;
            var thickMm = ArchPlanParser.FeetToMm(wall.Width);
            var hParam = wall.get_Parameter(BuiltInParameter.WALL_USER_HEIGHT_PARAM);
            var heightMm = hParam is not null && hParam.AsDouble() > 0.1 ? ArchPlanParser.FeetToMm(hParam.AsDouble()) : 3000.0;
            var isExt = wall.WallType.Function == WallFunction.Exterior;
            var isStruct = wall.StructuralUsage != Autodesk.Revit.DB.Structure.StructuralWallUsage.NonBearing;
            rawWalls.Add((wall, a, b, thickMm, heightMm, isExt, isStruct));
        }

        // 2) Coleta portas e janelas visiveis
        var rawOpenings = new List<(FamilyInstance Fi, string Kind, XYZ Pt, double WidthMm, double HeightMm, double SillMm, long? HostId)>();
        foreach (var (bic, kind) in new[] { (BuiltInCategory.OST_Doors, "door"), (BuiltInCategory.OST_Windows, "window") })
        {
            foreach (var fi in new FilteredElementCollector(doc, view.Id).OfCategory(bic).WhereElementIsNotElementType().OfType<FamilyInstance>())
            {
                if (fi.Location is not LocationPoint lp) continue;
                var wFt = GetDoubleParam(fi, BuiltInParameter.DOOR_WIDTH)
                          ?? GetDoubleParam(fi.Symbol, BuiltInParameter.DOOR_WIDTH)
                          ?? GetDoubleParam(fi.Symbol, BuiltInParameter.FAMILY_WIDTH_PARAM)
                          ?? GetDoubleParam(fi.Symbol, BuiltInParameter.GENERIC_WIDTH)
                          ?? (kind == "window" ? ArchPlanParser.MmToFeet(1200) : ArchPlanParser.MmToFeet(800));
                var hFt = GetDoubleParam(fi, BuiltInParameter.DOOR_HEIGHT)
                          ?? GetDoubleParam(fi.Symbol, BuiltInParameter.DOOR_HEIGHT)
                          ?? GetDoubleParam(fi.Symbol, BuiltInParameter.FAMILY_HEIGHT_PARAM)
                          ?? (kind == "window" ? ArchPlanParser.MmToFeet(1200) : ArchPlanParser.MmToFeet(2100));
                var sillFt = GetDoubleParam(fi, BuiltInParameter.INSTANCE_SILL_HEIGHT_PARAM) ?? (kind == "window" ? ArchPlanParser.MmToFeet(900) : 0);
                rawOpenings.Add((fi, kind, lp.Point, ArchPlanParser.FeetToMm(wFt), ArchPlanParser.FeetToMm(hFt), ArchPlanParser.FeetToMm(sillFt), fi.Host?.Id.Value));
            }
        }

        // 3) Coleta ambientes (Rooms)
        var rawRooms = new List<(Room Room, List<XYZ> Pts)>();
        var bOpt = new SpatialElementBoundaryOptions { SpatialElementBoundaryLocation = SpatialElementBoundaryLocation.Center };
        foreach (var room in new FilteredElementCollector(doc, view.Id).OfCategory(BuiltInCategory.OST_Rooms).WhereElementIsNotElementType().OfType<Room>())
        {
            if (room.Area <= 0.1) continue;
            var loops = room.GetBoundarySegments(bOpt);
            if (loops is null || loops.Count == 0) continue;
            var outer = loops[0];
            var pts = new List<XYZ>();
            foreach (var seg in outer)
            {
                var p = seg.GetCurve().GetEndPoint(0);
                if (pts.Count == 0 || pts[^1].DistanceTo(p) > 0.05) pts.Add(p);
            }
            if (pts.Count >= 3) rawRooms.Add((room, pts));
        }

        // 4) Coleta moveis existentes e calcula retangulos orientados com as MESMAS medidas (W x D)
        var rawFurniture = new List<(FamilyInstance Fi, XYZ Center, double WidthMm, double DepthMm, double HeightMm, int RotDeg, string Cat)>();
        foreach (var bic in FurnitureCategories)
        {
            foreach (var fi in new FilteredElementCollector(doc, view.Id).OfCategory(bic).WhereElementIsNotElementType().OfType<FamilyInstance>())
            {
                if (!TryMeasureFurnitureRectangle(fi, view, out var center, out var widthMm, out var depthMm, out var heightMm, out var rotDeg))
                    continue;
                rawFurniture.Add((fi, center, widthMm, depthMm, heightMm, rotDeg, fi.Category?.Name ?? "Mobiliário"));
            }
        }

        // Calcula caixa envolvente em pes para ancorar origem (0,0) no ArchLang
        var allXs = new List<double>();
        var allYs = new List<double>();
        foreach (var w in rawWalls) { allXs.Add(w.A.X); allXs.Add(w.B.X); allYs.Add(w.A.Y); allYs.Add(w.B.Y); }
        foreach (var r in rawRooms) foreach (var p in r.Pts) { allXs.Add(p.X); allYs.Add(p.Y); }
        // Usa a caixa inteira do movel (nao so o centro): senao um movel encostado na borda ganhava canto negativo,
        // era empurrado para 0 e, ao executar, o Revit o movia sem o estudo ter pedido.
        foreach (var f in rawFurniture)
        {
            var (fw, fd) = PlanGeometry.EffectiveSize(f.WidthMm, f.DepthMm, f.RotDeg);
            var hx = ArchPlanParser.MmToFeet(fw) * 0.5;
            var hy = ArchPlanParser.MmToFeet(fd) * 0.5;
            allXs.Add(f.Center.X - hx); allXs.Add(f.Center.X + hx);
            allYs.Add(f.Center.Y - hy); allYs.Add(f.Center.Y + hy);
        }

        if (allXs.Count == 0)
            throw new InvalidOperationException("A planta ativa não possui paredes, ambientes nem móveis visíveis para capturar.");

        var minXFt = allXs.Min();
        var maxXFt = allXs.Max();
        var minYFt = allYs.Min();
        var maxYFt = allYs.Max();
        var boundsWMm = Math.Max(1000, ArchPlanParser.FeetToMm(maxXFt - minXFt));
        var boundsHMm = Math.Max(1000, ArchPlanParser.FeetToMm(maxYFt - minYFt));

        Point2D ToArch(XYZ p) => new(
            Math.Round(ArchPlanParser.FeetToMm(p.X - minXFt), 1),
            Math.Round(ArchPlanParser.FeetToMm(maxYFt - p.Y), 1));

        var walls = rawWalls.Select(w => new ExistingWall(
            w.Wall.Id.Value,
            w.Wall.WallType.Name,
            ToArch(w.A),
            ToArch(w.B),
            Math.Round(w.ThickMm, 1),
            Math.Round(w.HeightMm, 1),
            w.IsExt,
            w.IsStruct)).ToList();

        var openings = rawOpenings.Select(o => new ExistingOpening(
            o.Fi.Id.Value,
            o.Kind,
            $"{o.Fi.Symbol.FamilyName}: {o.Fi.Name}",
            ToArch(o.Pt),
            Math.Round(o.WidthMm, 1),
            Math.Round(o.HeightMm, 1),
            Math.Round(o.SillMm, 1),
            o.HostId)).ToList();

        var rooms = new List<ExistingRoom>();
        var usedRoomIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (room, pts) in rawRooms)
        {
            // Room.Name devolve "Nome Numero"; o parametro ROOM_NAME tem so o nome.
            var roomName = room.get_Parameter(BuiltInParameter.ROOM_NAME)?.AsString();
            if (string.IsNullOrWhiteSpace(roomName)) roomName = room.Name;
            var baseId = RevitToArchSerializer.SanitizeId(string.IsNullOrWhiteSpace(roomName) ? $"amb_{room.Number}" : roomName);
            var id = baseId;
            var n = 2;
            while (!usedRoomIds.Add(id)) id = $"{baseId}_{n++}";
            var areaM2 = Math.Round(room.Area * 0.09290304, 2);
            rooms.Add(new ExistingRoom(room.Id.Value, id, string.IsNullOrWhiteSpace(roomName) ? id : roomName, areaM2, pts.Select(ToArch).ToList()));
        }

        var furniture = new List<ExistingFurniture>();
        foreach (var f in rawFurniture)
        {
            var centerArch = ToArch(f.Center);
            // No ArchLang `at (x,y)` e o canto superior-esquerdo do retangulo
            var (effW, effD) = PlanGeometry.EffectiveSize(f.WidthMm, f.DepthMm, f.RotDeg);
            var topLeftX = Math.Max(0, centerArch.X - effW / 2.0);
            var topLeftY = Math.Max(0, centerArch.Y - effD / 2.0);
            var famName = f.Fi.Symbol?.FamilyName ?? "Móvel";
            var typeName = f.Fi.Name ?? "";
            var label = string.IsNullOrWhiteSpace(famName) ? typeName : famName;
            var archCat = RevitToArchSerializer.MapToArchFurnitureCategory($"{famName} {typeName}", f.Cat);
            furniture.Add(new ExistingFurniture(
                ElementId: f.Fi.Id.Value,
                ArchId: $"rvt_{f.Fi.Id.Value}",
                Category: f.Cat,
                ArchCategory: archCat,
                Label: label,
                FamilyName: famName,
                TypeName: typeName,
                XMm: Math.Round(topLeftX, 1),
                YMm: Math.Round(topLeftY, 1),
                WidthMm: Math.Round(f.WidthMm, 1),
                DepthMm: Math.Round(f.DepthMm, 1),
                HeightMm: Math.Round(f.HeightMm, 1),
                RotationDeg: f.RotDeg,
                RoomId: null));
        }

        return new RevitProjectSnapshot(
            SourceName: string.IsNullOrWhiteSpace(doc.Title) ? view.Name : doc.Title,
            LevelName: level.Name,
            OriginXFt: minXFt,
            OriginYFt: minYFt,
            ElevationFt: level.Elevation,
            BoundsWidthMm: Math.Round(boundsWMm, 1),
            BoundsHeightMm: Math.Round(boundsHMm, 1),
            Walls: walls,
            Openings: openings,
            Rooms: rooms,
            Furniture: furniture);
    }

    /// <summary>
    /// Extrai geometria de um DWG (via importacao temporaria com RollBack no Revit) ou de um DXF (leitor puro).
    /// </summary>
    public static RevitProjectSnapshot ExtractFromCadFile(UIApplication uiApp, string filePath)
    {
        var ext = Path.GetExtension(filePath).ToLowerInvariant();
        if (ext == ".dxf")
            return DxfGeometryReader.ReadDxf(filePath);

        if (ext != ".dwg")
            throw new InvalidOperationException("Selecione um arquivo .dwg ou .dxf.");

        var uiDoc = uiApp.ActiveUIDocument ?? throw new InvalidOperationException("Abra um projeto no Revit para importar a geometria do DWG.");
        var doc = uiDoc.Document;
        var view = doc.ActiveView;
        if (view is not ViewPlan viewPlan)
            throw new InvalidOperationException("Abra uma planta de piso para ler o arquivo DWG.");

        var segments = new List<(XYZ A, XYZ B)>();
        using (var tx = new Transaction(doc, "GB Layout — Leitura temporária de DWG"))
        {
            tx.Start();
            try
            {
                var opts = new DWGImportOptions
                {
                    ColorMode = ImportColorMode.Preserved,
                    Placement = ImportPlacement.Origin,
                    Unit = ImportUnit.Default,
                    ThisViewOnly = true,
                };
                if (doc.Import(filePath, opts, viewPlan, out var elemId) && elemId != ElementId.InvalidElementId)
                {
                    if (doc.GetElement(elemId) is ImportInstance imp)
                    {
                        var gOpt = new Options { View = viewPlan, ComputeReferences = false };
                        var ge = imp.get_Geometry(gOpt);
                        if (ge is not null)
                            CollectLinesFromGeometry(ge, Transform.Identity, segments);
                    }
                }
            }
            finally
            {
                tx.RollBack(); // Nunca suja o projeto do usuario
            }
        }

        if (segments.Count == 0)
            throw new InvalidOperationException("Não foi possível extrair linhas do arquivo DWG. Verifique se o DWG contém linhas 2D na planta.");

        var minX = segments.Min(s => Math.Min(s.A.X, s.B.X));
        var maxX = segments.Max(s => Math.Max(s.A.X, s.B.X));
        var minY = segments.Min(s => Math.Min(s.A.Y, s.B.Y));
        var maxY = segments.Max(s => Math.Max(s.A.Y, s.B.Y));
        var boundsWMm = Math.Max(1000, ArchPlanParser.FeetToMm(maxX - minX));
        var boundsHMm = Math.Max(1000, ArchPlanParser.FeetToMm(maxY - minY));

        Point2D ToArch(XYZ p) => new(
            Math.Round(ArchPlanParser.FeetToMm(p.X - minX), 1),
            Math.Round(ArchPlanParser.FeetToMm(maxY - p.Y), 1));

        var walls = segments
            .Select(s => (A: ToArch(s.A), B: ToArch(s.B)))
            .Where(s => double.Hypot(s.B.X - s.A.X, s.B.Y - s.A.Y) >= 250)
            .OrderByDescending(s => double.Hypot(s.B.X - s.A.X, s.B.Y - s.A.Y))
            .Take(250)
            .Select(s => new ExistingWall(0, "DWG", s.A, s.B, 150, 3000, true, false))
            .ToList();

        var level = viewPlan.GenLevel;
        return new RevitProjectSnapshot(
            SourceName: Path.GetFileNameWithoutExtension(filePath),
            LevelName: level?.Name ?? "Nível 1",
            OriginXFt: minX,
            OriginYFt: minY,
            ElevationFt: level?.Elevation ?? 0,
            BoundsWidthMm: Math.Round(boundsWMm, 1),
            BoundsHeightMm: Math.Round(boundsHMm, 1),
            Walls: walls,
            Openings: [],
            Rooms: [],
            Furniture: []);
    }

    private static void CollectLinesFromGeometry(GeometryElement ge, Transform xf, List<(XYZ A, XYZ B)> target)
    {
        foreach (var obj in ge)
        {
            if (obj is Line line)
            {
                var a = xf.OfPoint(line.GetEndPoint(0));
                var b = xf.OfPoint(line.GetEndPoint(1));
                if (a.DistanceTo(b) > 0.2) target.Add((a, b));
            }
            else if (obj is PolyLine pl)
            {
                var pts = pl.GetCoordinates();
                for (var i = 0; i < pts.Count - 1; i++)
                {
                    var a = xf.OfPoint(pts[i]);
                    var b = xf.OfPoint(pts[i + 1]);
                    if (a.DistanceTo(b) > 0.2) target.Add((a, b));
                }
            }
            else if (obj is GeometryInstance gi)
            {
                var sub = gi.GetSymbolGeometry();
                if (sub is not null)
                    CollectLinesFromGeometry(sub, xf.Multiply(gi.Transform), target);
            }
        }
    }

    /// <summary>
    /// Mede a largura e profundidade reais de um movel no sistema local da familia (para preservar as medidas exatas
    /// mesmo quando rotacionado) e retorna seu centro e rotacao em graus no plano XY.
    /// </summary>
    private static bool TryMeasureFurnitureRectangle(
        FamilyInstance fi, View view,
        out XYZ center, out double widthMm, out double depthMm, out double heightMm, out int rotDeg)
    {
        center = XYZ.Zero;
        widthMm = depthMm = heightMm = 0;
        rotDeg = 0;

        var bbWorld = fi.get_BoundingBox(view) ?? fi.get_BoundingBox(null);
        if (bbWorld is null) return false;

        center = (bbWorld.Min + bbWorld.Max) * 0.5;
        heightMm = Math.Clamp(ArchPlanParser.FeetToMm(bbWorld.Max.Z - bbWorld.Min.Z), 150, 3000);

        // Calcula rotacao no plano XY a partir do Transform da instancia
        var xf = fi.GetTransform();
        var angleRad = Math.Atan2(xf.BasisX.Y, xf.BasisX.X);
        // No Revit +Y e cima (CCW positivo); no ArchLang +Y e baixo (CW positivo)
        var archDeg = (int)Math.Round((-angleRad * 180.0 / Math.PI) % 360.0);
        if (archDeg < 0) archDeg += 360;
        rotDeg = ((int)(Math.Round(archDeg / 90.0) * 90)) % 360;

        // Tenta medir BoundingBox no espaco local da familia para ter WxD exatos independentemente da rotacao
        try
        {
            var inv = xf.Inverse;
            var gOpt = new Options { DetailLevel = ViewDetailLevel.Coarse, ComputeReferences = false };
            var ge = fi.get_Geometry(gOpt);
            double minLx = double.MaxValue, maxLx = double.MinValue;
            double minLy = double.MaxValue, maxLy = double.MinValue;
            if (ge is not null)
            {
                MeasureLocalBounds(ge, inv, ref minLx, ref maxLx, ref minLy, ref maxLy);
            }
            if (maxLx > minLx + 0.05 && maxLy > minLy + 0.05)
            {
                widthMm = ArchPlanParser.FeetToMm(maxLx - minLx);
                depthMm = ArchPlanParser.FeetToMm(maxLy - minLy);
                if (widthMm >= 100 && depthMm >= 100 && widthMm <= 12000 && depthMm <= 12000)
                    return true;
            }
        }
        catch (Exception) { }

        // Fallback: BoundingBox mundial
        var wx = ArchPlanParser.FeetToMm(bbWorld.Max.X - bbWorld.Min.X);
        var wy = ArchPlanParser.FeetToMm(bbWorld.Max.Y - bbWorld.Min.Y);
        if (wx < 100 || wy < 100 || wx > 12000 || wy > 12000) return false;
        (widthMm, depthMm) = PlanGeometry.EffectiveSize(wx, wy, rotDeg);
        return true;
    }

    private static void MeasureLocalBounds(GeometryElement ge, Transform inv, ref double minX, ref double maxX, ref double minY, ref double maxY)
    {
        foreach (var obj in ge)
        {
            if (obj is Solid s && s.Volume > 1e-6)
            {
                foreach (Edge edge in s.Edges)
                {
                    foreach (var pt in edge.Tessellate())
                    {
                        var lp = inv.OfPoint(pt);
                        if (lp.X < minX) minX = lp.X;
                        if (lp.X > maxX) maxX = lp.X;
                        if (lp.Y < minY) minY = lp.Y;
                        if (lp.Y > maxY) maxY = lp.Y;
                    }
                }
            }
            else if (obj is GeometryInstance gi)
            {
                var instGeom = gi.GetInstanceGeometry();
                if (instGeom is not null)
                    MeasureLocalBounds(instGeom, inv, ref minX, ref maxX, ref minY, ref maxY);
            }
        }
    }

    private static double? GetDoubleParam(Element e, BuiltInParameter bip)
    {
        var p = e.get_Parameter(bip);
        if (p is not null && p.HasValue && p.StorageType == StorageType.Double)
        {
            var v = p.AsDouble();
            if (v > 0.01) return v;
        }
        return null;
    }
}
