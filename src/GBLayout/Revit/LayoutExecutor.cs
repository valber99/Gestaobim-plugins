using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;
using Autodesk.Revit.UI;
using Gestaobim.Layout.Core;

namespace Gestaobim.Layout.Revit;

public sealed record LayoutExecutionReport(
    int WallsCreated,
    int DoorsCreated,
    int WindowsCreated,
    int RoomsCreated,
    int ExistingFurnitureMoved,
    int NewFurnitureBlocksCreated,
    string? DesignOptionName,
    IReadOnlyList<string> Warnings,
    int ExistingElementsKept = 0,
    int ExistingWallsDemolished = 0);

/// <summary>
/// Executa o layout ArchLang aprovado no Revit dentro de uma unica TransactionGroup (1 Ctrl+Z desfaz tudo):
/// - Cria paredes, portas, janelas e ambientes;
/// - Move/gira moveis existentes (pelo ElementId mapeado em id=rvt_*);
/// - Cria blocos retangulares 3D/2D (DirectShape em OST_Furniture) com as medidas exatas para moveis novos;
/// - Permite aplicar direto na planta ativa OU na Opcao de Projeto ativa (Design Option).
/// A API do Revit nao deixa trocar a opcao de um elemento depois de criado (DESIGN_OPTION_ID e somente leitura):
/// o que e criado com uma opcao ativa vai para ela. Por isso o modo "Opcao de Projeto" exige uma opcao ativa.
/// </summary>
public static class LayoutExecutor
{
    public static LayoutExecutionReport Execute(
        UIApplication uiApp,
        CompiledPlan plan,
        RevitProjectSnapshot? snapshot,
        LayoutApplyMode applyMode,
        string optionDisplayName)
    {
        var uiDoc = uiApp.ActiveUIDocument ?? throw new InvalidOperationException("Nenhum projeto aberto no Revit.");
        var doc = uiDoc.Document;
        var view = doc.ActiveView;
        var level = (view as ViewPlan)?.GenLevel
                    ?? new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().OrderBy(l => l.Elevation).FirstOrDefault()
                    ?? throw new InvalidOperationException("Nenhum nível encontrado no projeto.");

        var originXFt = snapshot?.OriginXFt ?? 0.0;
        var originYFt = snapshot?.OriginYFt ?? 0.0;
        // O eixo Y do .arch e invertido em relacao ao Revit usando a altura do MESMO sistema em que o snapshot foi
        // medido. Usar a altura do plano novo (maior, se a IA ampliou a planta) deslocava tudo para cima.
        var boundsHMm = snapshot is { BoundsHeightMm: > 0 } ? snapshot.BoundsHeightMm : plan.BoundsHeightMm;
        if (boundsHMm <= 0) boundsHMm = 10000;

        var warnings = new List<string>();
        int wallsCreated = 0, wallsDemolished = 0, doorsCreated = 0, windowsCreated = 0, roomsCreated = 0, movedFurn = 0, newFurn = 0;
        string? createdOptionName = null;

        var wallTypes = new FilteredElementCollector(doc).OfClass(typeof(WallType)).Cast<WallType>()
            .Where(wt => wt.Kind == WallKind.Basic).ToList();
        if (wallTypes.Count == 0)
            throw new InvalidOperationException("O projeto não possui tipos de parede básica (Basic Wall).");

        var doorSymbols = new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_Doors).OfClass(typeof(FamilySymbol)).Cast<FamilySymbol>().ToList();
        var windowSymbols = new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_Windows).OfClass(typeof(FamilySymbol)).Cast<FamilySymbol>().ToList();

        var activeOptId = DesignOption.GetActiveDesignOptionId(doc);
        var hasActiveOption = activeOptId != ElementId.InvalidElementId;
        var isolateFromExisting = applyMode == LayoutApplyMode.NewDesignOption;
        if (isolateFromExisting)
        {
            if (!hasActiveOption)
                throw new InvalidOperationException(
                    "Para criar o estudo numa Opção de Projeto, ative uma opção no Revit (Gerenciar → Opções de Projeto, ou a lista de opções na barra de status) e execute de novo. " +
                    "O Revit só coloca numa opção os elementos criados enquanto ela está ativa.");
            createdOptionName = doc.GetElement(activeOptId)?.Name ?? "Opção ativa";
        }
        else if (hasActiveOption)
        {
            createdOptionName = doc.GetElement(activeOptId)?.Name ?? "Opção ativa";
            warnings.Add($"Há uma Opção de Projeto ativa ({createdOptionName}); o Revit criou os elementos nela, não no modelo principal.");
        }

        // Elementos do projeto capturado que continuam no modelo (para nao duplicar e para hospedar portas/janelas).
        var existingWallIds = new HashSet<long>();
        var hostWalls = new List<(Wall Wall, XYZ A, XYZ B)>();
        var liveExistingWalls = new List<ExistingWall>();
        foreach (var ew in snapshot?.Walls ?? [])
        {
            if (ew.ElementId <= 0) continue;
            if (doc.GetElement(new ElementId(ew.ElementId)) is Wall ewall && ewall.Location is LocationCurve { Curve: Line eline })
            {
                existingWallIds.Add(ew.ElementId);
                liveExistingWalls.Add(ew);
                hostWalls.Add((ewall, eline.GetEndPoint(0), eline.GetEndPoint(1)));
            }
        }
        var keptExisting = 0;

        using var group = new TransactionGroup(doc, $"GB Layout — {optionDisplayName}");
        group.Start();

        var createdWalls = new List<(Wall Wall, XYZ A, XYZ B)>();

        // 1) Criar paredes
        using (var tx = new Transaction(doc, "Criar paredes do estudo"))
        {
            tx.Start();
            foreach (var w in plan.Walls)
            {
                var trackedId = PlanGeometry.TryParseTrackedId(w.Id, "w_rvt_");
                var isTrackedLive = trackedId is long tid && existingWallIds.Contains(tid);
                if (string.Equals(w.Status, "demolish", StringComparison.OrdinalIgnoreCase))
                {
                    if (isTrackedLive && trackedId is long demId)
                    {
                        // Nao apaga: marca a fase de demolicao (da para desfazer pelas propriedades da parede).
                        var why = TryMarkDemolished(doc, view, new ElementId(demId), hasActiveOption);
                        if (why is null)
                        {
                            wallsDemolished++;
                            // Parede demolida nao hospeda portas/janelas novas nem impede uma parede nova no mesmo lugar.
                            hostWalls.RemoveAll(h => h.Wall.Id.Value == demId);
                            liveExistingWalls.RemoveAll(ew => ew.ElementId == demId);
                        }
                        else
                            warnings.Add($"Parede existente {trackedId} está marcada para demolir no estudo; ela não foi demolida ({why}). Ajuste a fase no Revit se for o caso.");
                    }
                    continue;
                }
                // Parede do projeto que o estudo manteve: ja existe no Revit, nao recria.
                if (isTrackedLive && !string.Equals(w.Status, "new", StringComparison.OrdinalIgnoreCase))
                {
                    keptExisting++;
                    continue;
                }
                // Parede nova desenhada exatamente sobre uma existente (ex.: `walls from rooms` no contorno atual).
                if (liveExistingWalls.Any(ew => PlanGeometry.IsCoveredBy(w.Start, w.End, ew.Start, ew.End, Math.Max(60, ew.ThicknessMm * 0.5))))
                {
                    keptExisting++;
                    continue;
                }
                var (ax, ay) = ArchPlanParser.ArchToRevitFeet(w.Start, originXFt, originYFt, boundsHMm);
                var (bx, by) = ArchPlanParser.ArchToRevitFeet(w.End, originXFt, originYFt, boundsHMm);
                var pA = new XYZ(ax, ay, level.Elevation);
                var pB = new XYZ(bx, by, level.Elevation);
                if (pA.DistanceTo(pB) < 0.1) continue;

                var wt = PickClosestWallType(wallTypes, w.ThicknessMm, w.Category == "exterior");
                var heightFt = ArchPlanParser.MmToFeet(w.HeightMm > 100 ? w.HeightMm : 3000.0);
                try
                {
                    var wall = Wall.Create(doc, Line.CreateBound(pA, pB), wt.Id, level.Id, heightFt, 0, false, false);
                    createdWalls.Add((wall, pA, pB));
                    wallsCreated++;
                }
                catch (Exception ex)
                {
                    warnings.Add($"Parede {w.Id}: {ex.Message}");
                }
            }
            tx.Commit();
        }

        // 2) Criar portas e janelas hospedadas nas paredes
        hostWalls.AddRange(createdWalls);
        if (plan.Openings.Count > 0 && hostWalls.Count > 0)
        {
            using var tx = new Transaction(doc, "Inserir portas e janelas do estudo");
            tx.Start();
            foreach (var op in plan.Openings)
            {
                if (string.Equals(op.Kind, "opening", StringComparison.OrdinalIgnoreCase)) continue;
                if (PlanGeometry.TryParseTrackedId(op.Id, "op_rvt_") is long opId && doc.GetElement(new ElementId(opId)) is FamilyInstance)
                {
                    keptExisting++; // porta/janela que ja existe no projeto
                    continue;
                }
                var isWindow = string.Equals(op.Kind, "window", StringComparison.OrdinalIgnoreCase);
                var symbols = isWindow ? windowSymbols : doorSymbols;
                if (symbols.Count == 0)
                {
                    warnings.Add($"Nenhuma família de {(isWindow ? "janela" : "porta")} carregada no projeto.");
                    continue;
                }

                var (ox, oy) = ArchPlanParser.ArchToRevitFeet(new Point2D(op.X, op.Y), originXFt, originYFt, boundsHMm);
                var pt = new XYZ(ox, oy, level.Elevation);
                var host = FindNearestWall(hostWalls, pt, maxDistFt: 1.5);
                if (host is null)
                {
                    warnings.Add($"Abertura {op.Id}: nenhuma parede próxima encontrada para hospedar.");
                    continue;
                }

                var sym = PickClosestOpeningSymbol(symbols, op.WidthMm);
                if (!sym.IsActive) sym.Activate();

                try
                {
                    var inst = doc.Create.NewFamilyInstance(pt, sym, host, level, StructuralType.NonStructural);
                    if (isWindow && op.SillMm >= 0)
                    {
                        var sillP = inst.get_Parameter(BuiltInParameter.INSTANCE_SILL_HEIGHT_PARAM);
                        if (sillP is not null && !sillP.IsReadOnly)
                            sillP.Set(ArchPlanParser.MmToFeet(op.SillMm));
                    }
                    if (isWindow) windowsCreated++; else doorsCreated++;
                }
                catch (Exception ex)
                {
                    warnings.Add($"Abertura {op.Id}: {ex.Message}");
                }
            }
            tx.Commit();
        }

        // 3) Criar ambientes (Rooms)
        if (plan.Rooms.Count > 0)
        {
            using var tx = new Transaction(doc, "Criar ambientes do estudo");
            tx.Start();
            foreach (var r in plan.Rooms)
            {
                // Ponto interno de verdade (o centro da caixa de um ambiente em L pode cair fora dele).
                var inner = PlanGeometry.InteriorPoint(r);
                var (rx, ry) = ArchPlanParser.ArchToRevitFeet(inner, originXFt, originYFt, boundsHMm);
                try
                {
                    var probe = new XYZ(rx, ry, level.Elevation + 1.0);
                    if (doc.GetRoomAtPoint(probe) is not null)
                    {
                        keptExisting++; // ja existe um ambiente nesse lugar: nao cria outro (o Revit avisaria de ambiente duplicado)
                        continue;
                    }
                    var room = doc.Create.NewRoom(level, new UV(rx, ry));
                    if (room is not null)
                    {
                        room.Name = string.IsNullOrWhiteSpace(r.Label) ? r.Id : r.Label;
                        roomsCreated++;
                    }
                }
                catch (Exception ex)
                {
                    warnings.Add($"Ambiente {r.Label}: {ex.Message}");
                }
            }
            tx.Commit();
        }

        // 4) Mover moveis existentes (id=rvt_*) e criar blocos retangulares para moveis novos
        if (plan.Furniture.Count > 0)
        {
            // Blocos de DXF tem ElementId 0 (varios iguais): ToDictionary direto lancava "chave duplicada".
            var existingMap = (snapshot?.Furniture ?? [])
                .Where(f => f.ElementId > 0)
                .GroupBy(f => f.ElementId)
                .ToDictionary(g => g.Key, g => g.First());

            using var tx = new Transaction(doc, "Posicionar móveis do estudo");
            tx.Start();
            foreach (var f in plan.Furniture)
            {
                var (effW, effD) = PlanGeometry.EffectiveSize(f.WidthMm, f.DepthMm, f.RotationDeg);
                var centerMm = new Point2D(f.X + effW * 0.5, f.Y + effD * 0.5);
                var (txFt, tyFt) = ArchPlanParser.ArchToRevitFeet(centerMm, originXFt, originYFt, boundsHMm);

                // Se e um movel existente do projeto e estamos aplicando diretamente na planta, move/gira o original!
                // Na Opcao de Projeto o original fica onde esta e o estudo ganha um bloco no lugar novo.
                if (f.ExistingRevitElementId is long elemIdVal && !isolateFromExisting)
                {
                    var elem = doc.GetElement(new ElementId(elemIdVal));
                    if (elem is FamilyInstance fi)
                    {
                        var reason = "sem caixa envolvente";
                        try
                        {
                            var bb = fi.get_BoundingBox(null);
                            if (bb is not null)
                            {
                                var curCenter = (bb.Min + bb.Max) * 0.5;
                                var delta = new XYZ(txFt - curCenter.X, tyFt - curCenter.Y, 0);
                                if (delta.GetLength() > 0.01)
                                    ElementTransformUtils.MoveElement(doc, fi.Id, delta);

                                if (existingMap.TryGetValue(elemIdVal, out var orig))
                                {
                                    var dDeg = NormalizeAngleDelta(f.RotationDeg - orig.RotationDeg);
                                    if (Math.Abs(dDeg) >= 5)
                                    {
                                        // ArchLang CW -> Revit CCW (sinal invertido)
                                        var rad = -dDeg * Math.PI / 180.0;
                                        var axis = Line.CreateBound(new XYZ(txFt, tyFt, level.Elevation), new XYZ(txFt, tyFt, level.Elevation + 10));
                                        ElementTransformUtils.RotateElement(doc, fi.Id, axis, rad);
                                    }
                                }
                                movedFurn++;
                                continue;
                            }
                        }
                        catch (Exception ex)
                        {
                            reason = ex.Message;
                        }
                        // Nao cria um bloco duplicado de um movel que existe e so nao pode ser movido.
                        warnings.Add($"Móvel existente {f.Label} ({elemIdVal}) não foi movido: {reason}");
                        continue;
                    }
                }

                // Movel novo (ou estudo em Design Option): cria bloco retangular DirectShape com as medidas exatas
                try
                {
                    var heightMm = (f.ExistingRevitElementId is long eid && existingMap.TryGetValue(eid, out var origF))
                        ? origF.HeightMm
                        : GuessFurnitureHeightMm(f.Category);
                    var shape = CreateFurnitureBlock(doc, txFt, tyFt, level.Elevation, f.WidthMm, f.DepthMm, heightMm, f.RotationDeg, f.Label);
                    if (shape is not null)
                        newFurn++;
                }
                catch (Exception ex)
                {
                    warnings.Add($"Bloco de móvel {f.Label}: {ex.Message}");
                }
            }
            tx.Commit();
        }

        group.Assimilate();
        return new LayoutExecutionReport(wallsCreated, doorsCreated, windowsCreated, roomsCreated, movedFurn, newFurn, createdOptionName, warnings, keptExisting, wallsDemolished);
    }

    private static DirectShape? CreateFurnitureBlock(
        Document doc, double cxFt, double cyFt, double elevFt,
        double widthMm, double depthMm, double heightMm, int rotationDeg, string label)
    {
        var hw = ArchPlanParser.MmToFeet(Math.Max(100, widthMm)) * 0.5;
        var hd = ArchPlanParser.MmToFeet(Math.Max(100, depthMm)) * 0.5;
        var h = ArchPlanParser.MmToFeet(Math.Clamp(heightMm, 150, 2400));

        var rad = -PlanGeometry.NormalizeDegrees(rotationDeg) * Math.PI / 180.0;
        var cos = Math.Cos(rad);
        var sin = Math.Sin(rad);
        XYZ Pt(double lx, double ly) => new(cxFt + lx * cos - ly * sin, cyFt + lx * sin + ly * cos, elevFt);

        var p0 = Pt(-hw, -hd);
        var p1 = Pt(hw, -hd);
        var p2 = Pt(hw, hd);
        var p3 = Pt(-hw, hd);

        var loop = new CurveLoop();
        loop.Append(Line.CreateBound(p0, p1));
        loop.Append(Line.CreateBound(p1, p2));
        loop.Append(Line.CreateBound(p2, p3));
        loop.Append(Line.CreateBound(p3, p0));

        var solid = GeometryCreationUtilities.CreateExtrusionGeometry([loop], XYZ.BasisZ, h);
        var ds = DirectShape.CreateElement(doc, new ElementId(BuiltInCategory.OST_Furniture));
        ds.ApplicationId = "GestaoBIM.GBLayout";
        ds.ApplicationDataId = Guid.NewGuid().ToString("N");
        ds.Name = string.IsNullOrWhiteSpace(label) ? "Móvel (Estudo)" : label;
        ds.SetShape([solid]);

        var comments = ds.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS);
        if (comments is not null && !comments.IsReadOnly)
            comments.Set($"GB Layout: {label} ({Math.Round(widthMm)}x{Math.Round(depthMm)}mm)");
        return ds;
    }

    private static WallType PickClosestWallType(List<WallType> types, double targetThicknessMm, bool preferExterior)
    {
        var targetFt = ArchPlanParser.MmToFeet(targetThicknessMm);
        return types
            .OrderBy(t => Math.Abs(t.Width - targetFt) + (preferExterior && t.Function == WallFunction.Exterior ? -0.05 : 0))
            .First();
    }

    private static FamilySymbol PickClosestOpeningSymbol(List<FamilySymbol> symbols, double targetWidthMm)
    {
        var targetFt = ArchPlanParser.MmToFeet(targetWidthMm);
        double WidthOf(FamilySymbol s)
        {
            var p = s.get_Parameter(BuiltInParameter.DOOR_WIDTH)
                    ?? s.get_Parameter(BuiltInParameter.FAMILY_WIDTH_PARAM)
                    ?? s.get_Parameter(BuiltInParameter.GENERIC_WIDTH);
            return p is not null && p.HasValue ? p.AsDouble() : targetFt;
        }
        return symbols.OrderBy(s => Math.Abs(WidthOf(s) - targetFt)).First();
    }

    private static Wall? FindNearestWall(List<(Wall Wall, XYZ A, XYZ B)> walls, XYZ pt, double maxDistFt)
    {
        Wall? best = null;
        var bestDist = maxDistFt;
        foreach (var (wall, a, b) in walls)
        {
            var d = DistancePointToSegment2D(pt, a, b);
            if (d < bestDist)
            {
                bestDist = d;
                best = wall;
            }
        }
        return best;
    }

    private static double DistancePointToSegment2D(XYZ p, XYZ a, XYZ b)
    {
        var dx = b.X - a.X;
        var dy = b.Y - a.Y;
        var lenSq = dx * dx + dy * dy;
        if (lenSq < 1e-9) return double.Hypot(p.X - a.X, p.Y - a.Y);
        var t = Math.Clamp(((p.X - a.X) * dx + (p.Y - a.Y) * dy) / lenSq, 0, 1);
        return double.Hypot(p.X - (a.X + t * dx), p.Y - (a.Y + t * dy));
    }

    /// <summary>
    /// Marca a parede como demolida na fase da vista ativa, sem apaga-la. Devolve null se deu certo ou o motivo
    /// de nao ter feito: so demole parede do modelo principal, criada numa fase ANTERIOR a da vista e ainda nao
    /// demolida (assim nunca vira "temporaria" nem muda algo que outra fase ja decidiu).
    /// </summary>
    private static string? TryMarkDemolished(Document doc, View view, ElementId wallId, bool hasActiveOption)
    {
        if (hasActiveOption) return "há uma Opção de Projeto ativa";
        if (doc.GetElement(wallId) is not Wall wall) return "parede não encontrada";
        if (wall.DesignOption is not null) return "a parede pertence a uma Opção de Projeto";
        var viewPhaseId = view.get_Parameter(BuiltInParameter.VIEW_PHASE)?.AsElementId() ?? ElementId.InvalidElementId;
        if (viewPhaseId == ElementId.InvalidElementId) return "a vista ativa não tem fase";
        if (!wall.ArePhasesModifiable()) return "as fases dessa parede não podem ser alteradas";
        if (wall.DemolishedPhaseId != ElementId.InvalidElementId) return "ela já está demolida";
        var order = new List<ElementId>();
        foreach (Phase ph in doc.Phases) order.Add(ph.Id);
        var created = order.IndexOf(wall.CreatedPhaseId);
        var current = order.IndexOf(viewPhaseId);
        if (created < 0 || current < 0) return "fase não encontrada";
        if (created >= current) return "ela foi criada na fase da vista ativa, não é existente";
        try
        {
            wall.DemolishedPhaseId = viewPhaseId;
            return null;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    private static int NormalizeAngleDelta(int delta)
    {
        var d = delta % 360;
        if (d > 180) d -= 360;
        if (d < -180) d += 360;
        return d;
    }

    private static double GuessFurnitureHeightMm(string cat) => (cat ?? "").ToLowerInvariant() switch
    {
        "wardrobe" or "bookshelf" or "fridge" or "pantry" => 2100,
        "bed" or "double_bed" => 550,
        "sofa" or "loveseat" or "chair" => 800,
        "dining_table" or "workstation" or "meeting_table" => 750,
        "nightstand" or "side_table" => 550,
        "coffee_table" => 400,
        "counter" or "kitchen_sink" or "stove" => 900,
        "wc" or "basin" => 800,
        _ => 750,
    };
}
