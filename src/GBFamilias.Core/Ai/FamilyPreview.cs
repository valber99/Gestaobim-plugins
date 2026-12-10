using System.Globalization;
using System.Text;

namespace Gestaobim.Familias.Core.Ai;

/// <summary>Um poligono ja em coordenadas de tela do painel (para o SVG e para a janela desenharem igual).</summary>
public sealed record PreviewPoly(IReadOnlyList<P2> Points, string? Fill, string Stroke, bool Dashed = false, bool Closed = true, double Width = 1);

public sealed record PreviewText(P2 At, string Text, double Size, string Color = "#475569", bool Center = false);

public sealed record PreviewPanel(string Title, double X, double Y, double Width, double Height, IReadOnlyList<PreviewPoly> Polys, IReadOnlyList<PreviewText> Texts);

public sealed record PreviewScene(double Width, double Height, IReadOnlyList<PreviewPanel> Panels, string Caption)
{
    private static string F(double v) => v.ToString("0.#", CultureInfo.InvariantCulture);

    public string ToSvg()
    {
        var sb = new StringBuilder();
        sb.Append($"<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 {F(Width)} {F(Height)}\" width=\"{F(Width)}\" height=\"{F(Height)}\" font-family=\"Segoe UI, Arial, sans-serif\">\n");
        sb.Append($"<rect width=\"{F(Width)}\" height=\"{F(Height)}\" fill=\"#FFFFFF\"/>\n");
        foreach (var panel in Panels)
        {
            sb.Append($"<g transform=\"translate({F(panel.X)},{F(panel.Y)})\">\n");
            sb.Append($"<rect width=\"{F(panel.Width)}\" height=\"{F(panel.Height)}\" fill=\"#F8FAFC\" stroke=\"#E2E8F0\"/>\n");
            sb.Append($"<text x=\"10\" y=\"18\" font-size=\"12\" fill=\"#0F172A\" font-weight=\"600\">{Escape(panel.Title)}</text>\n");
            foreach (var poly in panel.Polys)
            {
                var points = string.Join(" ", poly.Points.Select(p => $"{F(p.U)},{F(p.V)}"));
                var tag = poly.Closed ? "polygon" : "polyline";
                var dash = poly.Dashed ? " stroke-dasharray=\"5 3\"" : "";
                sb.Append($"<{tag} points=\"{points}\" fill=\"{poly.Fill ?? "none"}\" stroke=\"{poly.Stroke}\" stroke-width=\"{F(poly.Width)}\" stroke-linejoin=\"round\"{dash}/>\n");
            }
            foreach (var text in panel.Texts)
                sb.Append($"<text x=\"{F(text.At.U)}\" y=\"{F(text.At.V)}\" font-size=\"{F(text.Size)}\" fill=\"{text.Color}\"{(text.Center ? " text-anchor=\"middle\"" : "")}>{Escape(text.Text)}</text>\n");
            sb.Append("</g>\n");
        }
        sb.Append("</svg>\n");
        return sb.ToString();
    }

    private static string Escape(string s) => s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");
}

/// <summary>
/// A previa da familia: as pecas viram uma malha simples e cada vista (isometrica, planta, frente, lateral) e pintada de tras
/// para a frente. E o que o construtor vai criar no Revit, calculado dos mesmos numeros, sem chamar a IA.
/// </summary>
public static class FamilyPreview
{
    private sealed record Face(IReadOnlyList<P3> Points, string Color, bool Void, bool Smooth);

    private static readonly string[] Palette = ["#D6C2A8", "#B8C4D0", "#C9D6C2", "#D9C9D6", "#E0D2B0", "#BFD3D6"];
    private const int Segments = 24;

    public static PreviewScene Build(FamilySpec spec, IReadOnlyDictionary<string, double>? values = null, double panelWidth = 330, double panelHeight = 270)
    {
        var v = values ?? spec.Values();
        return spec.Kind.Flat ? Flat(spec, v, panelWidth * 2, panelHeight * 2) : Solid3D(spec, v, panelWidth, panelHeight);
    }

    // ---- 3D ----

    private static PreviewScene Solid3D(FamilySpec spec, IReadOnlyDictionary<string, double> values, double pw, double ph)
    {
        var shapes = spec.Shapes(values);
        var faces = new List<Face>();
        for (var i = 0; i < shapes.Count; i++)
        {
            var source = shapes[i].Source;
            var color = spec.Param(source.Material)?.Color ?? Palette[i % Palette.Length];
            var smooth = shapes[i] is CylinderShape or RevolveShape or SphereShape or SweepShape { Round: true };
            faces.AddRange(Mesh(shapes[i]).Select(points => new Face(points, color, source.Void, smooth && points.Count == 4)));
        }

        var all = shapes.Where(s => !s.Source.Void).DefaultIfEmpty(shapes[0]).Select(s => s.Bounds()).ToList();
        var (minX, minY, minZ) = (all.Min(b => b.Min.X), all.Min(b => b.Min.Y), all.Min(b => b.Min.Z));
        var (maxX, maxY, maxZ) = (all.Max(b => b.Max.X), all.Max(b => b.Max.Y), all.Max(b => b.Max.Z));
        var caption = $"{maxX - minX:0} × {maxY - minY:0} × {maxZ - minZ:0} mm (largura × profundidade × altura)";

        var s2 = Math.Sqrt(2);
        var s3 = Math.Sqrt(3);
        var s6 = Math.Sqrt(6);
        // (x de tela, y de tela, profundidade: maior = mais perto do observador, normal para a luz)
        (Func<P3, (double X, double Y, double D)> Project, (double X, double Y, double Z) Eye)[] views =
        [
            (p => ((p.X + p.Y) / s2, -(-p.X + p.Y + 2 * p.Z) / s6, (p.X - p.Y + p.Z) / s3), (1 / s3, -1 / s3, 1 / s3)),
            (p => (p.X, -p.Y, p.Z), (0, 0, 1)),
            (p => (p.X, -p.Z, -p.Y), (0, -1, 0)),
            (p => (p.Y, -p.Z, p.X), (1, 0, 0)),
        ];
        string[] titles = ["Perspectiva", "Planta (de cima)", "Frente", "Lateral direita"];

        // As tres vistas ortogonais usam a mesma escala, para as medidas baterem de uma para a outra.
        var orthoScale = double.MaxValue;
        for (var i = 1; i < views.Length; i++) orthoScale = Math.Min(orthoScale, FitScale(faces, views[i].Project, pw, ph));

        var panels = new List<PreviewPanel>();
        for (var i = 0; i < views.Length; i++)
        {
            var scale = i == 0 ? FitScale(faces, views[i].Project, pw, ph) : orthoScale;
            var polys = Paint(faces, views[i].Project, views[i].Eye, scale, pw, ph);
            var texts = new List<PreviewText>();
            if (i == 1) texts.Add(new PreviewText(new P2(pw / 2, ph - 8), $"{maxX - minX:0} × {maxY - minY:0}", 11, Center: true));
            if (i == 2) texts.Add(new PreviewText(new P2(pw / 2, ph - 8), $"{maxX - minX:0} × {maxZ - minZ:0}", 11, Center: true));
            if (i == 3) texts.Add(new PreviewText(new P2(pw / 2, ph - 8), $"{maxY - minY:0} × {maxZ - minZ:0}", 11, Center: true));
            panels.Add(new PreviewPanel(titles[i], i % 2 * pw, i / 2 * ph, pw, ph, polys, texts));
        }
        return new PreviewScene(pw * 2, ph * 2, panels, caption);
    }

    private static double FitScale(List<Face> faces, Func<P3, (double X, double Y, double D)> project, double pw, double ph)
    {
        var pts = faces.SelectMany(f => f.Points).Select(project).ToList();
        if (pts.Count == 0) return 1;
        var w = Math.Max(pts.Max(p => p.X) - pts.Min(p => p.X), 1);
        var h = Math.Max(pts.Max(p => p.Y) - pts.Min(p => p.Y), 1);
        return Math.Min((pw - 40) / w, (ph - 64) / h);
    }

    private static List<PreviewPoly> Paint(List<Face> faces, Func<P3, (double X, double Y, double D)> project, (double X, double Y, double Z) eye, double scale, double pw, double ph)
    {
        var projected = faces.Select(f => (Face: f, Points: f.Points.Select(project).ToList())).ToList();
        var allPts = projected.SelectMany(p => p.Points).ToList();
        var cx = (allPts.Max(p => p.X) + allPts.Min(p => p.X)) / 2;
        var cy = (allPts.Max(p => p.Y) + allPts.Min(p => p.Y)) / 2;
        P2 Screen((double X, double Y, double D) p) => new((p.X - cx) * scale + pw / 2, (p.Y - cy) * scale + (ph - 10) / 2 + 8);

        var polys = new List<PreviewPoly>();
        foreach (var (face, points) in projected.Where(p => !p.Face.Void).OrderBy(p => p.Points.Max(q => q.D)).ThenBy(p => p.Points.Average(q => q.D)))
        {
            var n = Normal(face.Points);
            var facing = Math.Abs(n.X * eye.X + n.Y * eye.Y + n.Z * eye.Z);
            if (facing < 0.02) continue; // de perfil: nao aparece
            var light = 0.55 + 0.45 * Math.Abs(n.X * 0.35 + n.Y * -0.45 + n.Z * 0.82);
            var fill = Shade(face.Color, light);
            polys.Add(new PreviewPoly(points.Select(Screen).ToList(), fill, face.Smooth ? fill : "#475569", Width: 0.7));
        }
        foreach (var (face, points) in projected.Where(p => p.Face.Void))
        {
            var n = Normal(face.Points);
            if (Math.Abs(n.X * eye.X + n.Y * eye.Y + n.Z * eye.Z) < 0.02) continue;
            polys.Add(new PreviewPoly(points.Select(Screen).ToList(), null, "#DC2626", Dashed: true, Width: 0.8));
        }
        return polys;
    }

    private static (double X, double Y, double Z) Normal(IReadOnlyList<P3> pts)
    {
        // Newell: funciona para poligonos concavos tambem.
        double nx = 0, ny = 0, nz = 0;
        for (var i = 0; i < pts.Count; i++)
        {
            var a = pts[i];
            var b = pts[(i + 1) % pts.Count];
            nx += (a.Y - b.Y) * (a.Z + b.Z);
            ny += (a.Z - b.Z) * (a.X + b.X);
            nz += (a.X - b.X) * (a.Y + b.Y);
        }
        var len = Math.Sqrt(nx * nx + ny * ny + nz * nz);
        return len < 1e-9 ? (0, 0, 0) : (nx / len, ny / len, nz / len);
    }

    private static string Shade(string hex, double factor)
    {
        var r = Convert.ToInt32(hex.Substring(1, 2), 16);
        var g = Convert.ToInt32(hex.Substring(3, 2), 16);
        var b = Convert.ToInt32(hex.Substring(5, 2), 16);
        int C(int c) => (int)Math.Clamp(Math.Round(c * factor), 0, 255);
        return $"#{C(r):X2}{C(g):X2}{C(b):X2}";
    }

    // ---- malha ----

    private static P3 OnAxis(char axis, double c1, double c2, double r, double angle, double h)
    {
        var a = c1 + r * Math.Cos(angle);
        var b = c2 + r * Math.Sin(angle);
        return axis switch { 'x' => new P3(h, a, b), 'y' => new P3(a, h, b), _ => new P3(a, b, h) };
    }

    private static IEnumerable<IReadOnlyList<P3>> Mesh(SolidShape shape)
    {
        switch (shape)
        {
            case BoxShape b:
                return Prism([new P3(b.X1, b.Y1, b.Z1), new P3(b.X2, b.Y1, b.Z1), new P3(b.X2, b.Y2, b.Z1), new P3(b.X1, b.Y2, b.Z1)],
                             [new P3(b.X1, b.Y1, b.Z2), new P3(b.X2, b.Y1, b.Z2), new P3(b.X2, b.Y2, b.Z2), new P3(b.X1, b.Y2, b.Z2)]);
            case CylinderShape c:
                return Lathe(c.Axis, c.C1, c.C2, [new P2(0, c.From), new P2(c.Radius, c.From), new P2(c.Radius, c.To), new P2(0, c.To)]);
            case ExtrusionShape e:
                return Prism(e.Profile.Select(p => e.At(p, e.From)).ToList(), e.Profile.Select(p => e.At(p, e.To)).ToList());
            case RevolveShape r:
                return Lathe(r.Axis, r.C1, r.C2, r.Profile);
            case SphereShape s:
            {
                var profile = new List<P2>();
                for (var i = 0; i <= 12; i++)
                {
                    var a = -Math.PI / 2 + Math.PI * i / 12;
                    profile.Add(new P2(s.Radius * Math.Cos(a), s.Z + s.Radius * Math.Sin(a)));
                }
                return Lathe('z', s.X, s.Y, profile);
            }
            case BlendShape b:
            {
                var bottom = b.Bottom.Select(p => new P3(p.U, p.V, b.From)).ToList();
                var top = b.Top.Select(p => new P3(p.U, p.V, b.To)).ToList();
                return bottom.Count == top.Count ? Prism(bottom, top) : [bottom, top];
            }
            case SweepShape s:
                return Tube(s);
            default:
                return [];
        }
    }

    private static List<IReadOnlyList<P3>> Prism(IReadOnlyList<P3> bottom, IReadOnlyList<P3> top)
    {
        var faces = new List<IReadOnlyList<P3>> { bottom, top };
        for (var i = 0; i < bottom.Count; i++)
        {
            var j = (i + 1) % bottom.Count;
            faces.Add([bottom[i], bottom[j], top[j], top[i]]);
        }
        return faces;
    }

    private static List<IReadOnlyList<P3>> Lathe(char axis, double c1, double c2, IReadOnlyList<P2> profile)
    {
        var faces = new List<IReadOnlyList<P3>>();
        for (var i = 0; i < profile.Count; i++)
        {
            var a = profile[i];
            var b = profile[(i + 1) % profile.Count];
            if (a.U < 1e-6 && b.U < 1e-6) continue; // trecho em cima do eixo
            for (var s = 0; s < Segments; s++)
            {
                var t1 = 2 * Math.PI * s / Segments;
                var t2 = 2 * Math.PI * (s + 1) / Segments;
                faces.Add([OnAxis(axis, c1, c2, a.U, t1, a.V), OnAxis(axis, c1, c2, a.U, t2, a.V), OnAxis(axis, c1, c2, b.U, t2, b.V), OnAxis(axis, c1, c2, b.U, t1, b.V)]);
            }
        }
        return faces;
    }

    private static List<IReadOnlyList<P3>> Tube(SweepShape sweep)
    {
        var faces = new List<IReadOnlyList<P3>>();
        for (var i = 1; i < sweep.Path.Count; i++)
        {
            var a = sweep.Path[i - 1];
            var b = sweep.Path[i];
            var d = (X: b.X - a.X, Y: b.Y - a.Y, Z: b.Z - a.Z);
            var len = Math.Sqrt(d.X * d.X + d.Y * d.Y + d.Z * d.Z);
            if (len < 1e-6) continue;
            d = (d.X / len, d.Y / len, d.Z / len);
            // dois vetores perpendiculares ao trecho
            var helper = Math.Abs(d.Z) < 0.9 ? (X: 0.0, Y: 0.0, Z: 1.0) : (X: 1.0, Y: 0.0, Z: 0.0);
            var u = (X: d.Y * helper.Z - d.Z * helper.Y, Y: d.Z * helper.X - d.X * helper.Z, Z: d.X * helper.Y - d.Y * helper.X);
            var ul = Math.Sqrt(u.X * u.X + u.Y * u.Y + u.Z * u.Z);
            u = (u.X / ul, u.Y / ul, u.Z / ul);
            var w = (X: d.Y * u.Z - d.Z * u.Y, Y: d.Z * u.X - d.X * u.Z, Z: d.X * u.Y - d.Y * u.X);

            var section = new List<(double U, double W)>();
            if (sweep.Round)
                for (var s = 0; s < 12; s++) section.Add((sweep.Radius * Math.Cos(2 * Math.PI * s / 12), sweep.Radius * Math.Sin(2 * Math.PI * s / 12)));
            else
                section.AddRange([(-sweep.Width / 2, -sweep.Height / 2), (sweep.Width / 2, -sweep.Height / 2), (sweep.Width / 2, sweep.Height / 2), (-sweep.Width / 2, sweep.Height / 2)]);

            P3 At(P3 o, (double U, double W) p) => new(o.X + u.X * p.U + w.X * p.W, o.Y + u.Y * p.U + w.Y * p.W, o.Z + u.Z * p.U + w.Z * p.W);
            faces.AddRange(Prism(section.Select(p => At(a, p)).ToList(), section.Select(p => At(b, p)).ToList()));
        }
        return faces;
    }

    // ---- 2D ----

    private static PreviewScene Flat(FamilySpec spec, IReadOnlyDictionary<string, double> values, double width, double height)
    {
        var strokes = spec.StrokesAt(values).OfType<Stroke>().ToList();
        var outline = strokes.SelectMany(Outline).ToList();
        if (outline.Count == 0) outline.Add(new P2(0, 0));
        var (minX, maxX, minY, maxY) = (outline.Min(p => p.U), outline.Max(p => p.U), outline.Min(p => p.V), outline.Max(p => p.V));
        var scale = Math.Min((width - 60) / Math.Max(maxX - minX, 1), (height - 80) / Math.Max(maxY - minY, 1));
        P2 Screen(P2 p) => new((p.U - (minX + maxX) / 2) * scale + width / 2, -(p.V - (minY + maxY) / 2) * scale + height / 2 + 6);

        var polys = new List<PreviewPoly>();
        var texts = new List<PreviewText>();
        foreach (var stroke in strokes)
        {
            if (stroke.Kind == "text")
            {
                texts.Add(new PreviewText(Screen(stroke.Points[0]), stroke.Text, Math.Clamp(stroke.Size * scale, 8, 28), "#0F172A"));
                continue;
            }
            var closed = stroke.Kind == "circle" || stroke.Closed;
            polys.Add(new PreviewPoly(Outline(stroke).Select(Screen).ToList(), stroke.Filled ? "#CBD5E1" : null, "#0F172A", Closed: closed, Width: 1.2));
        }
        texts.Add(new PreviewText(new P2(width / 2, height - 10), $"{maxX - minX:0.#} × {maxY - minY:0.#} mm", 11, Center: true));
        var panel = new PreviewPanel(spec.Kind.Label, 0, 0, width, height, polys, texts);
        return new PreviewScene(width, height, [panel], $"{maxX - minX:0.#} × {maxY - minY:0.#} mm");
    }

    /// <summary>Os pontos de um traco (circulos e arcos viram poligonais).</summary>
    public static IReadOnlyList<P2> Outline(Stroke stroke)
    {
        switch (stroke.Kind)
        {
            case "circle":
            case "arc":
            {
                var c = stroke.Points[0];
                var (start, end) = stroke.Kind == "circle" ? (0.0, 360.0) : (stroke.StartDeg, stroke.EndDeg);
                var steps = Math.Max(8, (int)Math.Ceiling(Math.Abs(end - start) / 10));
                var points = new List<P2>();
                for (var i = 0; i <= steps; i++)
                {
                    var a = (start + (end - start) * i / steps) * Math.PI / 180;
                    points.Add(new P2(c.U + stroke.Radius * Math.Cos(a), c.V + stroke.Radius * Math.Sin(a)));
                }
                if (stroke.Kind == "circle") points.RemoveAt(points.Count - 1);
                return points;
            }
            default:
                return stroke.Points;
        }
    }
}
