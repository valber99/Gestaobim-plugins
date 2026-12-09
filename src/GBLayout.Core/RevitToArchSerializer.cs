using System;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Gestaobim.Layout.Core;

/// <summary>
/// Serializa um snapshot do projeto Revit (ou DWG) em codigo .arch inicial,
/// convertendo os moveis existentes em retangulos com exatamente as mesmas medidas e IDs rastreaveis (`rvt_<ElementId>`).
/// </summary>
public static class RevitToArchSerializer
{
    public static string Serialize(RevitProjectSnapshot snap)
    {
        var sb = new StringBuilder();
        var title = Escape(string.IsNullOrWhiteSpace(snap.SourceName) ? "Projeto Existente" : snap.SourceName);
        sb.AppendLine($"plan \"{title}\" {{");
        sb.AppendLine("  units mm");
        sb.AppendLine("  grid 50");
        sb.AppendLine("  dims auto all");
        sb.AppendLine();

        // Ambientes existentes
        if (snap.Rooms.Count > 0)
        {
            sb.AppendLine("  # Ambientes existentes");
            foreach (var r in snap.Rooms)
            {
                var safeId = SanitizeId(r.Id);
                var label = Escape(r.Name);
                var uses = InferRoomUse(r.Name);
                if (r.Polygon.Count == 4 && IsAxisAlignedRect(r.Polygon, out var rx, out var ry, out var rw, out var rh))
                {
                    sb.AppendLine(FormattableString.Invariant(
                        $"  room id={safeId} at ({Math.Round(rx):F0},{Math.Round(ry):F0}) size {Math.Round(rw):F0}x{Math.Round(rh):F0} label \"{label}\" uses {uses}"));
                }
                else if (r.Polygon.Count >= 3)
                {
                    var pts = string.Join(" ", r.Polygon.Select(p => FormattableString.Invariant($"({Math.Round(p.X):F0},{Math.Round(p.Y):F0})")));
                    sb.AppendLine($"  room id={safeId} polygon {pts} label \"{label}\" uses {uses}");
                }
            }
            sb.AppendLine();
        }

        // Paredes existentes
        if (snap.Walls.Count > 0)
        {
            sb.AppendLine("  # Paredes existentes");
            var idx = 0;
            foreach (var w in snap.Walls)
            {
                var cat = w.IsExterior ? "exterior" : "partition";
                var wid = w.ElementId > 0 ? $"w_rvt_{w.ElementId}" : $"w_base_{++idx}";
                var thick = Math.Max(50, Math.Round(w.ThicknessMm));
                sb.AppendLine(FormattableString.Invariant(
                    $"  wall id={wid} {cat} thickness {thick:F0} status existing {{ ({Math.Round(w.Start.X):F0},{Math.Round(w.Start.Y):F0}) ({Math.Round(w.End.X):F0},{Math.Round(w.End.Y):F0}) }}"));
            }
            sb.AppendLine();
        }

        // Portas e janelas existentes
        if (snap.Openings.Count > 0)
        {
            sb.AppendLine("  # Portas e janelas existentes");
            var idx = 0;
            foreach (var op in snap.Openings)
            {
                var oid = op.ElementId > 0 ? $"op_rvt_{op.ElementId}" : $"op_base_{++idx}";
                var w = Math.Max(400, Math.Round(op.WidthMm));
                var wallRef = op.HostWallId is > 0 ? $" wall w_rvt_{op.HostWallId}" : "";
                if (op.Kind == "window")
                {
                    sb.AppendLine(FormattableString.Invariant(
                        $"  window id={oid} at ({Math.Round(op.Center.X):F0},{Math.Round(op.Center.Y):F0}) width {w:F0}{wallRef}"));
                }
                else
                {
                    sb.AppendLine(FormattableString.Invariant(
                        $"  door id={oid} at ({Math.Round(op.Center.X):F0},{Math.Round(op.Center.Y):F0}) width {w:F0}{wallRef}"));
                }
            }
            sb.AppendLine();
        }

        // Moveis existentes convertidos em retangulos com exatamente as mesmas medidas
        if (snap.Furniture.Count > 0)
        {
            sb.AppendLine("  # Moveis existentes do Revit (retangulos com medidas exatas - PRESERVAR id=rvt_* e size WxH)");
            foreach (var f in snap.Furniture)
            {
                var w = Math.Max(100, Math.Round(f.WidthMm));
                var d = Math.Max(100, Math.Round(f.DepthMm));
                var rot = NormalizeRightAngle(f.RotationDeg);
                var label = Escape(f.Label);
                sb.AppendLine(FormattableString.Invariant(
                    $"  furniture {f.ArchCategory} id={f.ArchId} at ({Math.Round(f.XMm):F0},{Math.Round(f.YMm):F0}) size {w:F0}x{d:F0} rotate {rot} label \"{label}\""));
            }
        }

        sb.AppendLine("}");
        return sb.ToString();
    }

    public static string BuildFurnitureInventorySummary(RevitProjectSnapshot snap)
    {
        if (snap.Furniture.Count == 0) return "Nenhum móvel existente encontrado na vista.";
        var sb = new StringBuilder();
        sb.AppendLine("Inventário de móveis existentes no projeto (OBRIGATÓRIO manter o `id=rvt_...` e o `size WxH` exato ao reposicionar):");
        foreach (var f in snap.Furniture)
        {
            sb.AppendLine(FormattableString.Invariant(
                $"- id={f.ArchId} | tipo={f.ArchCategory} | nome=\"{f.Label}\" ({f.FamilyName}) | medidas EXATAS={Math.Round(f.WidthMm):F0}x{Math.Round(f.DepthMm):F0}mm"));
        }
        return sb.ToString();
    }

    /// <summary>
    /// Mapeia um movel do Revit para uma categoria do catalogo ArchLang. O nome da familia/tipo decide primeiro;
    /// a categoria do Revit so entra se o nome nao disser nada (antes "Aparelhos Sanitarios" fazia todo chuveiro
    /// e banheira virar vaso sanitario).
    /// </summary>
    public static string MapToArchFurnitureCategory(string familyAndTypeName, string revitCategory)
    {
        var byName = MapByText((familyAndTypeName ?? "").ToLowerInvariant());
        if (byName is not null) return byName;
        return MapByText((revitCategory ?? "").ToLowerInvariant()) ?? "sideboard"; // retangulo limpo generico no catalogo ArchLang
    }

    private static string? MapByText(string s)
    {
        if (s.Length == 0) return null;
        // Criado-mudo antes de "cama"/"bed" ("bedside table") e de "mesa" ("mesa de cabeceira" nao e mesa de jantar).
        if (s.Contains("cabeceira") || s.Contains("criado") || s.Contains("nightstand") || s.Contains("bedside")) return "nightstand";
        if (s.Contains("cama") || s.Contains("bed")) return s.Contains("casal") || s.Contains("queen") || s.Contains("king") ? "double_bed" : "bed";
        if (s.Contains("sofa") || s.Contains("sofá") || s.Contains("couch")) return "sofa";
        if (s.Contains("comoda") || s.Contains("cômoda") || s.Contains("dresser")) return "dresser";
        if (s.Contains("aparador") || s.Contains("sideboard") || s.Contains("buffet")) return "sideboard";
        if (s.Contains("mesa") || s.Contains("table")) return MapTable(s);
        if (s.Contains("escrivaninha") || s.Contains("desk") || s.Contains("estação") || s.Contains("workstation")) return "workstation";
        if (s.Contains("cadeira") || s.Contains("chair") || s.Contains("poltrona")) return "chair";
        if (s.Contains("armario") || s.Contains("armário") || s.Contains("guarda") || s.Contains("wardrobe") || s.Contains("closet")) return "wardrobe";
        if (s.Contains("estante") || s.Contains("bookshelf") || s.Contains("prateleira")) return "bookshelf";
        if (s.Contains("tv") || s.Contains("rack")) return "tv_unit";
        if (s.Contains("geladeira") || s.Contains("refrigerador") || s.Contains("fridge")) return "fridge";
        if (s.Contains("fogao") || s.Contains("fogão") || s.Contains("cooktop") || s.Contains("stove")) return "stove";
        if (s.Contains("pia") || s.Contains("cuba") || s.Contains("sink")) return s.Contains("coz") || s.Contains("kitchen") ? "kitchen_sink" : "basin";
        if (s.Contains("banheira") || s.Contains("bathtub")) return "bathtub";
        if (s.Contains("chuveiro") || s.Contains("box") || s.Contains("shower")) return "shower";
        if (s.Contains("vaso") || s.Contains("bacia") || s.Contains("sanit") || s.Contains("wc") || s.Contains("toilet")) return "wc";
        if (s.Contains("bancada") || s.Contains("balcao") || s.Contains("balcão") || s.Contains("counter")) return "counter";
        if (s.Contains("lavadora") || s.Contains("maquina") || s.Contains("máquina") || s.Contains("washer")) return "washer";
        return null;
    }

    /// <summary>
    /// Tipo de mesa no catalogo ArchLang (nightstand/coffee_table/side_table/console_table/meeting_table/
    /// workstation/dining_table). So "jantar" ou "mesa" sem qualificador viram mesa de jantar.
    /// </summary>
    private static string MapTable(string s)
    {
        if (s.Contains("reuni") || s.Contains("meeting") || s.Contains("conferen")) return "meeting_table";
        if (s.Contains("centro") || s.Contains("coffee")) return "coffee_table";
        if (s.Contains("lateral") || s.Contains("apoio") || s.Contains("canto") || s.Contains("side")) return "side_table";
        if (s.Contains("console")) return "console_table";
        if (s.Contains("escrit") || s.Contains("estudo") || s.Contains("computador") || s.Contains("trabalho")
            || s.Contains("desk") || s.Contains("office")) return "workstation";
        return "dining_table";
    }

    public static string InferRoomUse(string name)
    {
        var s = (name ?? "").ToLowerInvariant();
        // Areas molhadas primeiro: "Banheiro Suíte" e banheiro, nao quarto.
        if (s.Contains("lavabo")) return "wc";
        if (s.Contains("banh") || s.Contains("bwc") || s.Contains("bath")) return "bath";
        if (s.Contains("wc")) return "wc";
        if (s.Contains("coz") || s.Contains("kitchen")) return "kitchen";
        if ((s.Contains("jantar") || s.Contains("dining")) && !s.Contains("estar") && !s.Contains("living")) return "dining";
        if (s.Contains("sala") || s.Contains("estar") || s.Contains("living")) return "living";
        if (s.Contains("quarto") || s.Contains("dorm") || s.Contains("suíte") || s.Contains("suite") || s.Contains("bed")) return "bedroom";
        if (s.Contains("escrit") || s.Contains("home") || s.Contains("office") || s.Contains("trab")) return "office";
        if (s.Contains("hall") || s.Contains("corredor") || s.Contains("circ")) return "hall";
        if (s.Contains("serv") || s.Contains("lavand") || s.Contains("util")) return "utility";
        if (s.Contains("dep") || s.Contains("closet") || s.Contains("desp") || s.Contains("stor")) return "storage";
        if (s.Contains("garag")) return "garage";
        return "living";
    }

    public static string SanitizeId(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "r_1";
        var sb = new StringBuilder();
        foreach (var ch in raw.ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(ch) || ch == '_') sb.Append(ch);
            else if (ch is ' ' or '-' or '.') sb.Append('_');
        }
        var res = sb.ToString().Trim('_');
        if (res.Length == 0 || char.IsDigit(res[0])) res = "r_" + res;
        return res;
    }

    private static int NormalizeRightAngle(int deg)
    {
        var n = ((deg % 360) + 360) % 360;
        var snapped = (int)(Math.Round(n / 90.0) * 90) % 360;
        return snapped;
    }

    private static bool IsAxisAlignedRect(System.Collections.Generic.IReadOnlyList<Point2D> poly, out double x, out double y, out double w, out double h)
    {
        x = poly.Min(p => p.X);
        y = poly.Min(p => p.Y);
        var maxX = poly.Max(p => p.X);
        var maxY = poly.Max(p => p.Y);
        w = maxX - x;
        h = maxY - y;
        if (w < 10 || h < 10) return false;
        foreach (var p in poly)
        {
            var onX = Math.Abs(p.X - x) < 10 || Math.Abs(p.X - maxX) < 10;
            var onY = Math.Abs(p.Y - y) < 10 || Math.Abs(p.Y - maxY) < 10;
            if (!onX || !onY) return false;
        }
        return true;
    }

    /// <summary>Texto seguro dentro de aspas no .arch: sem aspas duplas nem quebras de linha (que quebrariam o parser).</summary>
    public static string Escape(string? s) => (s ?? "")
        .Replace("\\", "\\\\")
        .Replace("\"", "'")
        .Replace("\r\n", " ")
        .Replace('\r', ' ')
        .Replace('\n', ' ')
        .Replace('\t', ' ')
        .Trim();
}
