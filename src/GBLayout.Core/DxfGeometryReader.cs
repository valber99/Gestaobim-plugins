using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace Gestaobim.Layout.Core;

/// <summary>
/// Leitor leve de arquivos DXF (ASCII) para criar um snapshot base (paredes/contornos/blocos)
/// quando o usuario escolhe "Criar do zero com DWG/DXF".
/// </summary>
public static class DxfGeometryReader
{
    /// <param name="unitScaleToMm">Forca a escala (mm por unidade do desenho). Null = usa $INSUNITS do cabecalho ou adivinha pelo tamanho.</param>
    public static RevitProjectSnapshot ReadDxf(string filePath, double? unitScaleToMm = null)
    {
        var lines = File.ReadAllLines(filePath);
        double? headerScale = null;
        var rawSegments = new List<(Point2D A, Point2D B, string Layer)>();
        var rawBlocks = new List<(string Name, double X, double Y, double RotDeg)>();

        bool inEntities = false;
        int i = 0;
        while (i + 1 < lines.Length)
        {
            var code = lines[i].Trim();
            var val = lines[i + 1].Trim();
            i += 2;

            if (code == "9" && val == "$INSUNITS" && i + 1 < lines.Length && lines[i].Trim() == "70")
            {
                if (int.TryParse(lines[i + 1].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var insUnits))
                    headerScale = InsUnitsToMm(insUnits);
                i += 2;
                continue;
            }
            if (code == "2" && val == "ENTITIES") { inEntities = true; continue; }
            if (code == "0" && val == "ENDSEC" && inEntities) break;
            if (!inEntities || code != "0") continue;

            if (val == "LINE")
            {
                double x1 = 0, y1 = 0, x2 = 0, y2 = 0;
                string layer = "0";
                while (i + 1 < lines.Length && lines[i].Trim() != "0")
                {
                    var c = lines[i].Trim();
                    var v = lines[i + 1].Trim();
                    i += 2;
                    if (c == "8") layer = v;
                    else if (c == "10") x1 = ParseD(v);
                    else if (c == "20") y1 = ParseD(v);
                    else if (c == "11") x2 = ParseD(v);
                    else if (c == "21") y2 = ParseD(v);
                }
                if (double.Hypot(x2 - x1, y2 - y1) > 1e-3)
                    rawSegments.Add((new Point2D(x1, y1), new Point2D(x2, y2), layer));
            }
            else if (val == "LWPOLYLINE")
            {
                string layer = "0";
                bool closed = false;
                var pts = new List<Point2D>();
                double? curX = null;
                while (i + 1 < lines.Length && lines[i].Trim() != "0")
                {
                    var c = lines[i].Trim();
                    var v = lines[i + 1].Trim();
                    i += 2;
                    if (c == "8") layer = v;
                    else if (c == "70" && int.TryParse(v, out var flags)) closed = (flags & 1) != 0;
                    else if (c == "10") curX = ParseD(v);
                    else if (c == "20" && curX.HasValue)
                    {
                        pts.Add(new Point2D(curX.Value, ParseD(v)));
                        curX = null;
                    }
                }
                for (var k = 0; k < pts.Count - 1; k++)
                    rawSegments.Add((pts[k], pts[k + 1], layer));
                if (closed && pts.Count >= 3)
                    rawSegments.Add((pts[^1], pts[0], layer));
            }
            else if (val == "INSERT")
            {
                string name = "Bloco";
                double x = 0, y = 0, rot = 0;
                while (i + 1 < lines.Length && lines[i].Trim() != "0")
                {
                    var c = lines[i].Trim();
                    var v = lines[i + 1].Trim();
                    i += 2;
                    if (c == "2") name = v;
                    else if (c == "10") x = ParseD(v);
                    else if (c == "20") y = ParseD(v);
                    else if (c == "50") rot = ParseD(v);
                }
                rawBlocks.Add((name, x, y, rot));
            }
        }

        if (rawSegments.Count == 0)
            throw new InvalidOperationException("Nenhuma linha ou polilinha encontrada no arquivo DXF.");

        // Auto-detecta escala se o desenho parecer ja estar em milimetros ou centimetros
        var minX = rawSegments.Min(s => Math.Min(s.A.X, s.B.X));
        var maxX = rawSegments.Max(s => Math.Max(s.A.X, s.B.X));
        var minY = rawSegments.Min(s => Math.Min(s.A.Y, s.B.Y));
        var maxY = rawSegments.Max(s => Math.Max(s.A.Y, s.B.Y));
        var span = Math.Max(maxX - minX, maxY - minY);

        var scale = unitScaleToMm ?? headerScale ?? GuessScaleToMm(span);

        var boundsW = (maxX - minX) * scale;
        var boundsH = (maxY - minY) * scale;

        Point2D ToArch(Point2D p) => new(
            Math.Round((p.X - minX) * scale, 1),
            Math.Round((maxY - p.Y) * scale, 1));

        // Limita aos 250 segmentos mais longos (>= 250 mm) para nao estourar o contexto da IA
        var walls = rawSegments
            .Select(s => (A: ToArch(s.A), B: ToArch(s.B), s.Layer))
            .Where(s => double.Hypot(s.B.X - s.A.X, s.B.Y - s.A.Y) >= 250)
            .OrderByDescending(s => double.Hypot(s.B.X - s.A.X, s.B.Y - s.A.Y))
            .Take(250)
            .Select((s, idx) => new ExistingWall(
                ElementId: 0,
                TypeName: s.Layer,
                Start: s.A,
                End: s.B,
                ThicknessMm: 150,
                HeightMm: 3000,
                IsExterior: s.Layer.Contains("ext", StringComparison.OrdinalIgnoreCase) || s.Layer.Contains("wall", StringComparison.OrdinalIgnoreCase),
                IsStructural: false))
            .ToList();

        var furn = rawBlocks
            .Take(60)
            .Select((b, idx) =>
            {
                var p = ToArch(new Point2D(b.X, b.Y));
                var cat = RevitToArchSerializer.MapToArchFurnitureCategory(b.Name, "Furniture");
                return new ExistingFurniture(
                    ElementId: 0,
                    ArchId: $"dxf_blk_{idx + 1}",
                    Category: "DXF Block",
                    ArchCategory: cat,
                    Label: b.Name,
                    FamilyName: b.Name,
                    TypeName: b.Name,
                    XMm: p.X,
                    YMm: p.Y,
                    WidthMm: 800,
                    DepthMm: 600,
                    HeightMm: 750,
                    RotationDeg: (int)Math.Round(b.RotDeg),
                    RoomId: null);
            })
            .ToList();

        return new RevitProjectSnapshot(
            SourceName: Path.GetFileNameWithoutExtension(filePath),
            LevelName: "Nível 1",
            OriginXFt: 0,
            OriginYFt: 0,
            ElevationFt: 0,
            BoundsWidthMm: Math.Round(boundsW, 1),
            BoundsHeightMm: Math.Round(boundsH, 1),
            Walls: walls,
            Openings: [],
            Rooms: [],
            Furniture: furn);
    }

    /// <summary>Converte o codigo $INSUNITS do DXF em mm por unidade. 0 (sem unidade) ou desconhecido = null.</summary>
    public static double? InsUnitsToMm(int insUnits) => insUnits switch
    {
        1 => 25.4,     // polegadas
        2 => 304.8,    // pes
        4 => 1.0,      // milimetros
        5 => 10.0,     // centimetros
        6 => 1000.0,   // metros
        14 => 100.0,   // decimetros
        _ => null,
    };

    /// <summary>Sem $INSUNITS: um desenho de planta com mais de 1500 unidades esta em mm; mais de 150, em cm; senao, em metros.</summary>
    public static double GuessScaleToMm(double span) =>
        span > 1500 ? 1.0 : span > 150 ? 10.0 : 1000.0;

    private static double ParseD(string s) =>
        double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : 0;
}
