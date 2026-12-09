using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;

namespace Gestaobim.Layout.Core;

/// <summary>
/// Converte o JSON compilado do ArchLang (`compile -f json` + `describe --json`) em geometria resolvida
/// pronta para ser criada no Revit (paredes, aberturas, ambientes e moveis).
/// </summary>
public static class ArchPlanParser
{
    public const double MmPerFoot = 304.8;

    public static double MmToFeet(double mm) => mm / MmPerFoot;
    public static double FeetToMm(double feet) => feet * MmPerFoot;

    /// <summary>
    /// Converte um ponto (x, y) em mm do sistema ArchLang (+x direita, +y baixo)
    /// para pes do Revit (+x direita, +y cima), ancorado na origem do snapshot.
    /// </summary>
    public static (double XFt, double YFt) ArchToRevitFeet(Point2D p, double originXFt, double originYFt, double boundsHeightMm)
    {
        var xFt = originXFt + MmToFeet(p.X);
        var yFt = originYFt + MmToFeet(boundsHeightMm - p.Y);
        return (xFt, yFt);
    }

    public static CompiledPlan Parse(string planJson, string? describeJson = null)
    {
        var root = JsonNode.Parse(planJson) as JsonObject
                   ?? throw new InvalidOperationException("Plan JSON inválido retornado pelo ArchLang.");
        var desc = string.IsNullOrWhiteSpace(describeJson) ? null : JsonNode.Parse(describeJson) as JsonObject;

        var planName = Str(root["plan"]) ?? "Estudo";
        var caption = Str(desc?["caption"]) ?? "";
        var defaultWallHeightMm = Num(desc?["heights"]?["storey_height"], 3000.0);
        if (defaultWallHeightMm <= 0) defaultWallHeightMm = 3000.0;

        var rooms = new List<CompiledRoom>();
        foreach (var r in (root["rooms"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var id = Str(r["id"]) ?? $"room_{rooms.Count + 1}";
            var label = Str(r["label"]) ?? id;
            var roomType = Str(r["room_type"]) ?? "Room";
            var x = Num(r["x"]);
            var y = Num(r["y"]);
            var w = Num(r["width"]);
            var h = Num(r["height"]);
            var area = Num(r["area"]);

            var poly = new List<Point2D>();
            foreach (var pt in (r["floor_polygon"] as JsonArray ?? []).OfType<JsonObject>())
                poly.Add(new Point2D(Num(pt["x"]), Num(pt["y"])));
            if (poly.Count < 3 && w > 0 && h > 0)
            {
                poly.Add(new Point2D(x, y));
                poly.Add(new Point2D(x + w, y));
                poly.Add(new Point2D(x + w, y + h));
                poly.Add(new Point2D(x, y + h));
            }
            if (area <= 0 && w > 0 && h > 0) area = (w * h) / 1_000_000.0;
            rooms.Add(new CompiledRoom(id, label, roomType, x, y, w, h, Math.Round(area, 2), poly));
        }

        var walls = new List<CompiledWall>();
        var explicitWalls = root["walls"] as JsonArray;
        if (explicitWalls is { Count: > 0 })
        {
            var wIdx = 0;
            foreach (var w in explicitWalls.OfType<JsonObject>())
            {
                var wid = Str(w["id"]) ?? $"wall_{++wIdx}";
                var cat = Str(w["category"]) ?? "exterior";
                var status = Str(w["status"]) ?? "new";
                var thick = Num(w["thickness"], cat == "exterior" ? 200 : 100);
                var height = Num(w["height"], defaultWallHeightMm);
                var pts = (w["points"] as JsonArray ?? []).OfType<JsonObject>()
                    .Select(p => new Point2D(Num(p["x"]), Num(p["y"]))).ToList();
                var closed = w["closed"] is JsonValue cv && cv.TryGetValue<bool>(out var cb) && cb;
                for (var i = 0; i < pts.Count - 1; i++)
                {
                    if (Dist(pts[i], pts[i + 1]) > 1.0)
                        walls.Add(new CompiledWall($"{wid}_{i + 1}", cat, thick, height, pts[i], pts[i + 1], status));
                }
                if (closed && pts.Count >= 3 && Dist(pts[^1], pts[0]) > 1.0)
                    walls.Add(new CompiledWall($"{wid}_close", cat, thick, height, pts[^1], pts[0], status));
            }
        }

        // Deriva paredes de `walls_from_rooms` quando presentes
        if (root["walls_from_rooms"] is JsonObject wfr && rooms.Count > 0)
        {
            var extThick = Num(wfr["exterior"], 200);
            var partThick = Num(wfr["partition"], 100);
            var openPairs = ExtractOpenRoomPairs(wfr, desc);
            var derived = DeriveWallsFromRooms(rooms, extThick, partThick, defaultWallHeightMm, openPairs);
            walls.AddRange(derived);
        }

        // Se nao veio nenhuma parede explicita nem walls_from_rooms, deriva contorno padrao das salas
        if (walls.Count == 0 && rooms.Count > 0)
            walls.AddRange(DeriveWallsFromRooms(rooms, 200, 100, defaultWallHeightMm, new HashSet<string>(StringComparer.OrdinalIgnoreCase)));

        var openings = new List<CompiledOpening>();
        foreach (var op in (root["openings"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var kind = Str(op["kind"]) ?? "door";
            var id = Str(op["id"]) ?? $"{kind}_{openings.Count + 1}";
            var x = Num(op["x"]);
            var y = Num(op["y"]);
            var width = Num(op["width"], kind == "window" ? 1200 : 800);
            var sill = Num(op["sill"], kind == "window" ? 900 : 0);
            var head = Num(op["head"], 2100);
            var hinge = Str(op["hinge"]);
            var swing = Str(op["swing"]);
            openings.Add(new CompiledOpening(id, kind, x, y, width, sill, head, hinge, swing));
        }

        var furniture = new List<CompiledFurniture>();
        foreach (var f in (root["furniture"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var id = Str(f["id"]) ?? $"furn_{furniture.Count + 1}";
            var cat = Str(f["category"]) ?? "furniture";
            var label = Str(f["label"]) ?? cat;
            var x = Num(f["x"]);
            var y = Num(f["y"]);
            var w = Num(f["width"], 600);
            var h = Num(f["height"], 600);
            var rot = PlanGeometry.NormalizeDegrees((int)Math.Round(Num(f["rotate"], 0)));
            var roomId = Str(f["room"]);
            long? existingId = TryParseRevitElementId(id);
            furniture.Add(new CompiledFurniture(id, cat, label, x, y, w, h, rot, roomId, existingId));
        }

        var totalArea = Num(root["total_area"], rooms.Sum(r => r.AreaM2));
        var boundsW = Num(desc?["bbox"]?["w"]);
        var boundsH = Num(desc?["bbox"]?["h"]);
        if (boundsW <= 0 || boundsH <= 0)
        {
            var allPts = rooms.SelectMany(r => r.Polygon)
                .Concat(walls.SelectMany(w => new[] { w.Start, w.End }))
                .ToList();
            if (allPts.Count > 0)
            {
                boundsW = allPts.Max(p => p.X);
                boundsH = allPts.Max(p => p.Y);
            }
        }

        return new CompiledPlan(
            planName,
            caption,
            Math.Round(totalArea, 2),
            boundsW,
            boundsH,
            walls,
            rooms,
            openings,
            furniture);
    }

    public static long? TryParseRevitElementId(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        if (id.StartsWith("rvt_", StringComparison.OrdinalIgnoreCase))
        {
            var rest = id[4..];
            var underscore = rest.IndexOf('_');
            var numPart = underscore >= 0 ? rest[..underscore] : rest;
            if (long.TryParse(numPart, NumberStyles.Integer, CultureInfo.InvariantCulture, out var elemId))
                return elemId;
        }
        return null;
    }

    private static HashSet<string> ExtractOpenRoomPairs(JsonObject wfr, JsonObject? desc)
    {
        var open = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (wfr["open"] is JsonArray openArr)
        {
            foreach (var item in openArr.OfType<JsonArray>())
            {
                if (item.Count >= 2)
                {
                    var a = Str(item[0]) ?? "";
                    var b = Str(item[1]) ?? "";
                    open.Add(PairKey(a, b));
                }
            }
        }
        // Tambem verifica se derived_walls do describe --json omitiu algum par adjacente
        if (desc?["derived_walls"] is JsonArray dw && desc["rooms"] is JsonArray descRooms)
        {
            var walledPairs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var w in dw.OfType<JsonObject>())
            {
                if (w["between"] is JsonArray bet && bet.Count >= 2)
                    walledPairs.Add(PairKey(Str(bet[0]) ?? "", Str(bet[1]) ?? ""));
            }
            if (walledPairs.Count > 0)
            {
                foreach (var r in descRooms.OfType<JsonObject>())
                {
                    var rid = Str(r["id"]) ?? "";
                    foreach (var adj in (r["adjacent"] as JsonArray ?? []).Select(n => Str(n) ?? ""))
                    {
                        var pk = PairKey(rid, adj);
                        if (!string.IsNullOrEmpty(rid) && !string.IsNullOrEmpty(adj) && !walledPairs.Contains(pk))
                            open.Add(pk);
                    }
                }
            }
        }
        return open;
    }

    private static string PairKey(string a, string b) =>
        string.Compare(a, b, StringComparison.OrdinalIgnoreCase) <= 0 ? $"{a}|{b}" : $"{b}|{a}";

    /// <summary>
    /// Deriva paredes externas e divisorias internas a partir dos poligonos dos ambientes,
    /// dividindo arestas sobrepostas em subsegmentos atomicos para separar corretamente exterior vs divisoria.
    /// </summary>
    public static List<CompiledWall> DeriveWallsFromRooms(
        IReadOnlyList<CompiledRoom> rooms,
        double exteriorThicknessMm,
        double partitionThicknessMm,
        double heightMm,
        HashSet<string> openRoomPairs)
    {
        var rawEdges = new List<(string RoomId, Point2D A, Point2D B)>();
        foreach (var room in rooms)
        {
            var poly = room.Polygon;
            for (var i = 0; i < poly.Count; i++)
            {
                var a = poly[i];
                var b = poly[(i + 1) % poly.Count];
                if (Dist(a, b) > 1.0)
                    rawEdges.Add((room.Id, a, b));
            }
        }

        // Agrupa arestas por linha suporte (horizontal/vertical ou inclinada)
        var atomicSegments = new Dictionary<string, (Point2D A, Point2D B, HashSet<string> Rooms)>();

        // Coleta todos os pontos de corte (vertices de todos os rooms) que caem sobre cada aresta
        var allVertices = rooms.SelectMany(r => r.Polygon).ToList();
        foreach (var (roomId, a, b) in rawEdges)
        {
            var cuts = new List<double> { 0.0, 1.0 };
            var dx = b.X - a.X;
            var dy = b.Y - a.Y;
            var lenSq = dx * dx + dy * dy;
            if (lenSq < 1.0) continue;

            foreach (var v in allVertices)
            {
                var t = ((v.X - a.X) * dx + (v.Y - a.Y) * dy) / lenSq;
                if (t <= 0.0001 || t >= 0.9999) continue;
                var px = a.X + t * dx;
                var py = a.Y + t * dy;
                if (double.Hypot(v.X - px, v.Y - py) <= 2.0)
                    cuts.Add(t);
            }
            cuts.Sort();

            for (var i = 0; i < cuts.Count - 1; i++)
            {
                if (cuts[i + 1] - cuts[i] < 1e-4) continue;
                var p1 = new Point2D(Math.Round(a.X + cuts[i] * dx, 1), Math.Round(a.Y + cuts[i] * dy, 1));
                var p2 = new Point2D(Math.Round(a.X + cuts[i + 1] * dx, 1), Math.Round(a.Y + cuts[i + 1] * dy, 1));
                if (Dist(p1, p2) < 5.0) continue;

                var (s1, s2) = OrderPoints(p1, p2);
                var key = $"{Math.Round(s1.X):F0},{Math.Round(s1.Y):F0}->{Math.Round(s2.X):F0},{Math.Round(s2.Y):F0}";
                if (!atomicSegments.TryGetValue(key, out var entry))
                {
                    entry = (s1, s2, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
                    atomicSegments[key] = entry;
                }
                entry.Rooms.Add(roomId);
            }
        }

        var walls = new List<CompiledWall>();
        var idx = 0;
        foreach (var (_, (a, b, rset)) in atomicSegments)
        {
            if (rset.Count >= 2)
            {
                var pair = rset.Take(2).ToList();
                if (openRoomPairs.Contains(PairKey(pair[0], pair[1])))
                    continue; // vao aberto entre os dois ambientes
                walls.Add(new CompiledWall($"part_{++idx}", "partition", partitionThicknessMm, heightMm, a, b, "new"));
            }
            else
            {
                walls.Add(new CompiledWall($"ext_{++idx}", "exterior", exteriorThicknessMm, heightMm, a, b, "new"));
            }
        }

        return MergeCollinearWalls(walls);
    }

    private static List<CompiledWall> MergeCollinearWalls(List<CompiledWall> input)
    {
        var result = new List<CompiledWall>(input);
        bool merged;
        do
        {
            merged = false;
            for (var i = 0; i < result.Count && !merged; i++)
            {
                for (var j = i + 1; j < result.Count && !merged; j++)
                {
                    var w1 = result[i];
                    var w2 = result[j];
                    if (w1.Category != w2.Category || Math.Abs(w1.ThicknessMm - w2.ThicknessMm) > 1.0) continue;
                    if (!AreCollinear(w1.Start, w1.End, w2.Start, w2.End)) continue;

                    Point2D? ns = null, ne = null;
                    if (Dist(w1.End, w2.Start) < 2.0) { ns = w1.Start; ne = w2.End; }
                    else if (Dist(w2.End, w1.Start) < 2.0) { ns = w2.Start; ne = w1.End; }
                    else if (Dist(w1.End, w2.End) < 2.0) { ns = w1.Start; ne = w2.Start; }
                    else if (Dist(w1.Start, w2.Start) < 2.0) { ns = w1.End; ne = w2.End; }

                    if (ns is not null && ne is not null && Dist(ns, ne) > 5.0)
                    {
                        var (o1, o2) = OrderPoints(ns, ne);
                        result[i] = w1 with { Start = o1, End = o2 };
                        result.RemoveAt(j);
                        merged = true;
                    }
                }
            }
        } while (merged);

        return result;
    }

    private static bool AreCollinear(Point2D a1, Point2D a2, Point2D b1, Point2D b2)
    {
        var dx1 = a2.X - a1.X;
        var dy1 = a2.Y - a1.Y;
        var dx2 = b2.X - b1.X;
        var dy2 = b2.Y - b1.Y;
        var len1 = double.Hypot(dx1, dy1);
        var len2 = double.Hypot(dx2, dy2);
        if (len1 < 1.0 || len2 < 1.0) return false;
        var cross = Math.Abs((dx1 * dy2 - dy1 * dx2) / (len1 * len2));
        if (cross > 0.01) return false;
        // Verifica tambem distancia de b1 a linha de a1->a2
        var dist = Math.Abs((b1.X - a1.X) * dy1 - (b1.Y - a1.Y) * dx1) / len1;
        return dist <= 2.0;
    }

    private static (Point2D, Point2D) OrderPoints(Point2D a, Point2D b) =>
        (a.X < b.X - 0.5 || (Math.Abs(a.X - b.X) <= 0.5 && a.Y <= b.Y)) ? (a, b) : (b, a);

    private static double Dist(Point2D a, Point2D b) => double.Hypot(a.X - b.X, a.Y - b.Y);

    /// <summary>Le texto de um no JSON aceitando tambem numeros (ex.: <c>"id": 12</c>); nunca lanca excecao.</summary>
    private static string? Str(JsonNode? node)
    {
        if (node is not JsonValue v) return null;
        if (v.TryGetValue<string>(out var s)) return s;
        if (v.TryGetValue<double>(out var d)) return d.ToString(CultureInfo.InvariantCulture);
        if (v.TryGetValue<bool>(out var b)) return b ? "true" : "false";
        return null;
    }

    private static double Num(JsonNode? node, double fallback = 0)
    {
        if (node is null) return fallback;
        try { return node.GetValue<double>(); }
        catch { return fallback; }
    }
}
