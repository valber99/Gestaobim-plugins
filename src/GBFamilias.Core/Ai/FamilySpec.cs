using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Gestaobim.Familias.Core.Ai;

/// <summary>Como a familia e construida: com restricoes (os parametros movem a geometria) ou so com a forma fiel.</summary>
public enum FamilyMode { Parametric, Faithful }

public enum ParamKind { Length, Number, Integer, Angle, Material, YesNo, Text }

/// <summary>Uma categoria que o criador sabe montar: a chave do JSON, o nome para o usuario e se e so 2D.</summary>
public sealed record FamilyKind(string Key, string Label, bool Flat = false, bool Hosted = false)
{
    public static readonly IReadOnlyList<FamilyKind> All =
    [
        new("furniture", "Mobiliário"),
        new("casework", "Armários e bancadas"),
        new("generic", "Modelo genérico"),
        new("plumbing", "Louças e metais"),
        new("equipment", "Equipamento"),
        new("lighting", "Luminária"),
        new("door", "Porta", Hosted: true),
        new("window", "Janela", Hosted: true),
        new("detail", "Item de detalhe (2D)", Flat: true),
        new("annotation", "Anotação genérica (2D)", Flat: true),
    ];

    public static FamilyKind? Find(string? key) =>
        All.FirstOrDefault(k => string.Equals(k.Key, key?.Trim(), StringComparison.OrdinalIgnoreCase));
}

/// <summary>Um parametro da familia. Numeros em mm (comprimento), graus (angulo) ou puros; material e texto em <see cref="Text"/>.</summary>
public sealed record FamilyParam(string Name, ParamKind Kind, double Number, string Text, bool Instance, Expr? Formula = null, string? Color = null)
{
    public bool IsNumeric => Kind is ParamKind.Length or ParamKind.Number or ParamKind.Integer or ParamKind.Angle or ParamKind.YesNo;

    /// <summary>0 = numero puro, 1 = comprimento (para as unidades da formula do Revit).</summary>
    public int Degree => Kind == ParamKind.Length ? 1 : 0;
}

public sealed record FamilyType(string Name, IReadOnlyDictionary<string, double> Numbers, IReadOnlyDictionary<string, string> Texts);

public readonly record struct P2(double U, double V);
public readonly record struct P3(double X, double Y, double Z);

/// <summary>Uma peca 3D. As medidas sao expressoes; <see cref="Eval"/> devolve a peca em numeros para a previa e o construtor.</summary>
public abstract record Solid(string Id, bool Void, string? Material, string? Visible)
{
    public abstract IEnumerable<Expr> Exprs();
    public abstract SolidShape Eval(Func<string, double> get);
}

public sealed record BoxSolid(string Id, bool Void, string? Material, string? Visible, Expr X1, Expr X2, Expr Y1, Expr Y2, Expr Z1, Expr Z2)
    : Solid(Id, Void, Material, Visible)
{
    public override IEnumerable<Expr> Exprs() => [X1, X2, Y1, Y2, Z1, Z2];
    public override SolidShape Eval(Func<string, double> get) =>
        new BoxShape(this, X1.Eval(get), X2.Eval(get), Y1.Eval(get), Y2.Eval(get), Z1.Eval(get), Z2.Eval(get));
}

/// <summary>Cilindro: eixo x, y ou z; o centro sao as duas coordenadas perpendiculares ao eixo (z: x,y · x: y,z · y: x,z).</summary>
public sealed record CylinderSolid(string Id, bool Void, string? Material, string? Visible, char Axis, Expr C1, Expr C2, Expr Radius, Expr From, Expr To)
    : Solid(Id, Void, Material, Visible)
{
    public override IEnumerable<Expr> Exprs() => [C1, C2, Radius, From, To];
    public override SolidShape Eval(Func<string, double> get) =>
        new CylinderShape(this, Axis, C1.Eval(get), C2.Eval(get), Radius.Eval(get), From.Eval(get), To.Eval(get));
}

/// <summary>Perfil fechado extrudado. Plano "xy" (sobe em z), "xz" (avanca em y) ou "yz" (avanca em x).</summary>
public sealed record ExtrusionSolid(string Id, bool Void, string? Material, string? Visible, string Plane, IReadOnlyList<(Expr U, Expr V)> Profile, Expr From, Expr To)
    : Solid(Id, Void, Material, Visible)
{
    public override IEnumerable<Expr> Exprs() => Profile.SelectMany(p => new[] { p.U, p.V }).Concat([From, To]);
    public override SolidShape Eval(Func<string, double> get) =>
        new ExtrusionShape(this, Plane, Profile.Select(p => new P2(p.U.Eval(get), p.V.Eval(get))).ToList(), From.Eval(get), To.Eval(get));
}

/// <summary>Perfil (raio, altura no eixo) girado em torno de um eixo.</summary>
public sealed record RevolveSolid(string Id, bool Void, string? Material, string? Visible, char Axis, Expr C1, Expr C2, IReadOnlyList<(Expr R, Expr H)> Profile)
    : Solid(Id, Void, Material, Visible)
{
    public override IEnumerable<Expr> Exprs() => Profile.SelectMany(p => new[] { p.R, p.H }).Concat([C1, C2]);
    public override SolidShape Eval(Func<string, double> get) =>
        new RevolveShape(this, Axis, C1.Eval(get), C2.Eval(get), Profile.Select(p => new P2(p.R.Eval(get), p.H.Eval(get))).ToList());
}

/// <summary>Tubo ou barra ao longo de um caminho (pontos num mesmo plano). Secao redonda (raio) ou retangular (largura x altura).</summary>
public sealed record SweepSolid(string Id, bool Void, string? Material, string? Visible, IReadOnlyList<(Expr X, Expr Y, Expr Z)> Path, Expr? Radius, Expr? Width, Expr? Height)
    : Solid(Id, Void, Material, Visible)
{
    public override IEnumerable<Expr> Exprs() =>
        Path.SelectMany(p => new[] { p.X, p.Y, p.Z }).Concat(new[] { Radius, Width, Height }.OfType<Expr>());
    public override SolidShape Eval(Func<string, double> get) =>
        new SweepShape(this, Path.Select(p => new P3(p.X.Eval(get), p.Y.Eval(get), p.Z.Eval(get))).ToList(),
            Radius?.Eval(get) ?? 0, Width?.Eval(get) ?? 0, Height?.Eval(get) ?? 0);
}

/// <summary>Transicao entre dois perfis horizontais (base em z=From, topo em z=To): pes conicos, cupulas facetadas.</summary>
public sealed record BlendSolid(string Id, bool Void, string? Material, string? Visible, IReadOnlyList<(Expr U, Expr V)> Bottom, IReadOnlyList<(Expr U, Expr V)> Top, Expr From, Expr To)
    : Solid(Id, Void, Material, Visible)
{
    public override IEnumerable<Expr> Exprs() => Bottom.Concat(Top).SelectMany(p => new[] { p.U, p.V }).Concat([From, To]);
    public override SolidShape Eval(Func<string, double> get) =>
        new BlendShape(this, Bottom.Select(p => new P2(p.U.Eval(get), p.V.Eval(get))).ToList(),
            Top.Select(p => new P2(p.U.Eval(get), p.V.Eval(get))).ToList(), From.Eval(get), To.Eval(get));
}

public sealed record SphereSolid(string Id, bool Void, string? Material, string? Visible, Expr X, Expr Y, Expr Z, Expr Radius)
    : Solid(Id, Void, Material, Visible)
{
    public override IEnumerable<Expr> Exprs() => [X, Y, Z, Radius];
    public override SolidShape Eval(Func<string, double> get) => new SphereShape(this, X.Eval(get), Y.Eval(get), Z.Eval(get), Radius.Eval(get));
}

// ---- pecas em numeros ----

public abstract record SolidShape(Solid Source)
{
    /// <summary>null se a peca esta boa; senao, o motivo (para o validador tirar a peca e avisar).</summary>
    public abstract string? Problem();
    public abstract (P3 Min, P3 Max) Bounds();

    protected static string? Finite(params double[] values) =>
        values.Any(v => double.IsNaN(v) || double.IsInfinity(v) || Math.Abs(v) > FamilySpecParser.MaxCoordMm)
            ? $"medida fora do limite de {FamilySpecParser.MaxCoordMm / 1000:0} m" : null;

    public static double Area(IReadOnlyList<P2> poly)
    {
        double sum = 0;
        for (var i = 0; i < poly.Count; i++)
        {
            var a = poly[i];
            var b = poly[(i + 1) % poly.Count];
            sum += a.U * b.V - b.U * a.V;
        }
        return sum / 2;
    }
}

public sealed record BoxShape(Solid Source, double X1, double X2, double Y1, double Y2, double Z1, double Z2) : SolidShape(Source)
{
    public override string? Problem() =>
        Finite(X1, X2, Y1, Y2, Z1, Z2)
        ?? (X2 - X1 < FamilySpecParser.MinSizeMm || Y2 - Y1 < FamilySpecParser.MinSizeMm || Z2 - Z1 < FamilySpecParser.MinSizeMm
            ? "caixa com um lado menor que 1 mm (ou com os limites invertidos)" : null);
    public override (P3 Min, P3 Max) Bounds() => (new P3(X1, Y1, Z1), new P3(X2, Y2, Z2));
}

public sealed record CylinderShape(Solid Source, char Axis, double C1, double C2, double Radius, double From, double To) : SolidShape(Source)
{
    public override string? Problem() =>
        Finite(C1, C2, Radius, From, To)
        ?? (Radius < FamilySpecParser.MinSizeMm / 2 ? "cilindro com raio menor que 0,5 mm"
            : To - From < FamilySpecParser.MinSizeMm ? "cilindro com comprimento menor que 1 mm" : null);
    public override (P3 Min, P3 Max) Bounds() => Axis switch
    {
        'x' => (new P3(From, C1 - Radius, C2 - Radius), new P3(To, C1 + Radius, C2 + Radius)),
        'y' => (new P3(C1 - Radius, From, C2 - Radius), new P3(C1 + Radius, To, C2 + Radius)),
        _ => (new P3(C1 - Radius, C2 - Radius, From), new P3(C1 + Radius, C2 + Radius, To)),
    };
}

public sealed record ExtrusionShape(Solid Source, string Plane, IReadOnlyList<P2> Profile, double From, double To) : SolidShape(Source)
{
    public override string? Problem() =>
        Finite(Profile.SelectMany(p => new[] { p.U, p.V }).Concat([From, To]).ToArray())
        ?? (Profile.Count < 3 ? "perfil com menos de 3 pontos"
            : Math.Abs(Area(Profile)) < 1 ? "perfil sem area"
            : To - From < FamilySpecParser.MinSizeMm ? "extrusao com menos de 1 mm" : null);

    public P3 At(P2 p, double depth) => Plane switch
    {
        "xz" => new P3(p.U, depth, p.V),
        "yz" => new P3(depth, p.U, p.V),
        _ => new P3(p.U, p.V, depth),
    };

    public override (P3 Min, P3 Max) Bounds()
    {
        var pts = Profile.SelectMany(p => new[] { At(p, From), At(p, To) }).ToList();
        return (new P3(pts.Min(p => p.X), pts.Min(p => p.Y), pts.Min(p => p.Z)), new P3(pts.Max(p => p.X), pts.Max(p => p.Y), pts.Max(p => p.Z)));
    }
}

public sealed record RevolveShape(Solid Source, char Axis, double C1, double C2, IReadOnlyList<P2> Profile) : SolidShape(Source)
{
    public override string? Problem() =>
        Finite(Profile.SelectMany(p => new[] { p.U, p.V }).Concat([C1, C2]).ToArray())
        ?? (Profile.Count < 3 ? "perfil com menos de 3 pontos"
            : Profile.Any(p => p.U < -1e-6) ? "perfil de revolucao com raio negativo"
            : Math.Abs(Area(Profile)) < 1 ? "perfil sem area" : null);

    public override (P3 Min, P3 Max) Bounds()
    {
        var r = Profile.Max(p => p.U);
        var h1 = Profile.Min(p => p.V);
        var h2 = Profile.Max(p => p.V);
        return Axis switch
        {
            'x' => (new P3(h1, C1 - r, C2 - r), new P3(h2, C1 + r, C2 + r)),
            'y' => (new P3(C1 - r, h1, C2 - r), new P3(C1 + r, h2, C2 + r)),
            _ => (new P3(C1 - r, C2 - r, h1), new P3(C1 + r, C2 + r, h2)),
        };
    }
}

public sealed record SweepShape(Solid Source, IReadOnlyList<P3> Path, double Radius, double Width, double Height) : SolidShape(Source)
{
    public bool Round => Radius > 0;
    public double Half => Round ? Radius : Math.Max(Width, Height) / 2;

    public override string? Problem()
    {
        var bad = Finite(Path.SelectMany(p => new[] { p.X, p.Y, p.Z }).Concat([Radius, Width, Height]).ToArray());
        if (bad is not null) return bad;
        if (Path.Count < 2) return "caminho com menos de 2 pontos";
        for (var i = 1; i < Path.Count; i++)
            if (Dist(Path[i - 1], Path[i]) < FamilySpecParser.MinSizeMm) return "caminho com dois pontos seguidos no mesmo lugar";
        if (!Round && (Width < FamilySpecParser.MinSizeMm || Height < FamilySpecParser.MinSizeMm)) return "secao do tubo sem tamanho (informe radius ou width e height)";
        if (Round && Radius < FamilySpecParser.MinSizeMm / 2) return "raio do tubo menor que 0,5 mm";
        return Planar() ? null : "os pontos do caminho nao estao num mesmo plano";
    }

    private static double Dist(P3 a, P3 b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y) + (a.Z - b.Z) * (a.Z - b.Z));

    private bool Planar()
    {
        if (Path.Count < 4) return true;
        (double X, double Y, double Z)? normal = null;
        var o = Path[0];
        for (var i = 1; i + 1 < Path.Count && normal is null; i++)
        {
            var a = (X: Path[i].X - o.X, Y: Path[i].Y - o.Y, Z: Path[i].Z - o.Z);
            var b = (X: Path[i + 1].X - o.X, Y: Path[i + 1].Y - o.Y, Z: Path[i + 1].Z - o.Z);
            var n = (X: a.Y * b.Z - a.Z * b.Y, Y: a.Z * b.X - a.X * b.Z, Z: a.X * b.Y - a.Y * b.X);
            var len = Math.Sqrt(n.X * n.X + n.Y * n.Y + n.Z * n.Z);
            if (len > 1e-6) normal = (n.X / len, n.Y / len, n.Z / len);
        }
        if (normal is null) return true; // todos em linha
        return Path.All(p => Math.Abs((p.X - o.X) * normal.Value.X + (p.Y - o.Y) * normal.Value.Y + (p.Z - o.Z) * normal.Value.Z) < 1);
    }

    public override (P3 Min, P3 Max) Bounds() => BoundsWith(Half);

    /// <summary>A caixa do tubo com essa meia-secao: cada trecho so engorda nas direcoes perpendiculares a ele.</summary>
    public (P3 Min, P3 Max) BoundsWith(double half)
    {
        double minX = double.MaxValue, minY = double.MaxValue, minZ = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue, maxZ = double.MinValue;
        for (var i = 1; i < Path.Count; i++)
        {
            var (a, b) = (Path[i - 1], Path[i]);
            var length = Math.Max(Dist(a, b), 1e-9);
            double Fat(double delta) => half * Math.Sqrt(Math.Max(0, 1 - delta / length * (delta / length)));
            var (fx, fy, fz) = (Fat(b.X - a.X), Fat(b.Y - a.Y), Fat(b.Z - a.Z));
            minX = Math.Min(minX, Math.Min(a.X, b.X) - fx); maxX = Math.Max(maxX, Math.Max(a.X, b.X) + fx);
            minY = Math.Min(minY, Math.Min(a.Y, b.Y) - fy); maxY = Math.Max(maxY, Math.Max(a.Y, b.Y) + fy);
            minZ = Math.Min(minZ, Math.Min(a.Z, b.Z) - fz); maxZ = Math.Max(maxZ, Math.Max(a.Z, b.Z) + fz);
        }
        return (new P3(minX, minY, minZ), new P3(maxX, maxY, maxZ));
    }
}

public sealed record BlendShape(Solid Source, IReadOnlyList<P2> Bottom, IReadOnlyList<P2> Top, double From, double To) : SolidShape(Source)
{
    public override string? Problem() =>
        Finite(Bottom.Concat(Top).SelectMany(p => new[] { p.U, p.V }).Concat([From, To]).ToArray())
        ?? (Bottom.Count < 3 || Top.Count < 3 ? "perfil com menos de 3 pontos"
            : Math.Abs(Area(Bottom)) < 1 || Math.Abs(Area(Top)) < 1 ? "perfil sem area"
            : To - From < FamilySpecParser.MinSizeMm ? "transicao com menos de 1 mm de altura" : null);

    public override (P3 Min, P3 Max) Bounds()
    {
        var all = Bottom.Concat(Top).ToList();
        return (new P3(all.Min(p => p.U), all.Min(p => p.V), From), new P3(all.Max(p => p.U), all.Max(p => p.V), To));
    }
}

public sealed record SphereShape(Solid Source, double X, double Y, double Z, double Radius) : SolidShape(Source)
{
    public override string? Problem() => Finite(X, Y, Z, Radius) ?? (Radius < FamilySpecParser.MinSizeMm / 2 ? "esfera com raio menor que 0,5 mm" : null);
    public override (P3 Min, P3 Max) Bounds() => (new P3(X - Radius, Y - Radius, Z - Radius), new P3(X + Radius, Y + Radius, Z + Radius));
}

/// <summary>Um traco de familia 2D (item de detalhe ou anotacao), ja em numeros (mm).</summary>
public sealed record Stroke(string Kind, IReadOnlyList<P2> Points, double Radius = 0, double StartDeg = 0, double EndDeg = 360, bool Closed = false, bool Filled = false, string Text = "", double Size = 2.5);

/// <summary>Um traco de familia 2D como a IA escreveu: cada coordenada e uma conta com parametros (ou um numero).</summary>
public sealed record StrokeDef(string Kind, IReadOnlyList<(Expr U, Expr V)> Points, Expr? Radius = null, double StartDeg = 0, double EndDeg = 360,
    bool Closed = false, bool Filled = false, string Text = "", double Size = 2.5)
{
    public IEnumerable<Expr> Exprs() => Points.SelectMany(p => new[] { p.U, p.V }).Concat(Radius is null ? [] : [Radius]);

    /// <summary>O traco em numeros; null quando, com essas medidas, ele nao tem tamanho.</summary>
    public Stroke? Eval(Func<string, double> get)
    {
        var points = Points.Select(p => new P2(p.U.Eval(get), p.V.Eval(get))).ToList();
        var radius = Radius?.Eval(get) ?? 0;
        if (points.Any(p => !double.IsFinite(p.U) || !double.IsFinite(p.V) || Math.Abs(p.U) > FamilySpecParser.MaxCoordMm || Math.Abs(p.V) > FamilySpecParser.MaxCoordMm)) return null;
        switch (Kind)
        {
            case "line":
                if (Math.Abs(points[0].U - points[1].U) + Math.Abs(points[0].V - points[1].V) < 0.01) return null;
                break;
            case "poly":
                for (var i = 0; i + 1 < points.Count; i++)
                    if (Math.Abs(points[i].U - points[i + 1].U) + Math.Abs(points[i].V - points[i + 1].V) < 0.01) return null;
                if (Closed && Math.Abs(SolidShape.Area(points)) < 0.0001) return null;
                break;
            case "circle" or "arc":
                if (!double.IsFinite(radius) || radius < 0.01) return null;
                break;
        }
        return new Stroke(Kind, points, radius, StartDeg, EndDeg, Closed, Filled, Text, Size);
    }
}

/// <summary>O que o validador tirou ou ajustou (aviso) ou recusou (erro).</summary>
public sealed record SpecIssue(string Where, string Message);

/// <summary>A familia inteira, validada.</summary>
public sealed record FamilySpec(
    string Name,
    FamilyKind Kind,
    FamilyMode Mode,
    IReadOnlyList<FamilyParam> Params,
    IReadOnlyList<FamilyType> Types,
    IReadOnlyList<Solid> Solids,
    IReadOnlyList<Stroke> Strokes,
    string Notes,
    JsonObject Source)
{
    /// <summary>Os tracos 2D com as contas (familias de detalhe e anotacao). <see cref="Strokes"/> sao eles nas medidas padrao.</summary>
    public IReadOnlyList<StrokeDef> Lines { get; init; } = [];

    /// <summary>Os tracos 2D nessas medidas; null onde o traco nao fecha.</summary>
    public IReadOnlyList<Stroke?> StrokesAt(IReadOnlyDictionary<string, double>? values = null)
    {
        var v = values ?? Values();
        return Lines.Select(l => l.Eval(n => v[n])).ToList();
    }

    public FamilyParam? Param(string? name) =>
        name is null ? null : Params.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>Os valores numericos de todos os parametros (formulas resolvidas), com os do tipo por cima quando informado.</summary>
    public Dictionary<string, double> Values(FamilyType? type = null, IReadOnlyDictionary<string, double>? overrides = null)
    {
        var values = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in Params.Where(p => p.IsNumeric)) values[p.Name] = p.Number;
        if (type is not null) foreach (var (k, v) in type.Numbers) if (values.ContainsKey(k)) values[k] = v;
        if (overrides is not null) foreach (var (k, v) in overrides) if (values.ContainsKey(k)) values[k] = v;
        var formulas = Params.Where(p => p.Formula is not null && p.IsNumeric).ToList();
        for (var pass = 0; pass <= formulas.Count; pass++)
        {
            var changed = false;
            foreach (var p in formulas)
            {
                var v = p.Formula!.Eval(n => values[n]);
                if (Math.Abs(v - values[p.Name]) > 1e-9) { values[p.Name] = v; changed = true; }
            }
            if (!changed) return values;
        }
        throw new ExprException("As formulas dos parametros dependem umas das outras em circulo.");
    }

    public IReadOnlyList<SolidShape> Shapes(IReadOnlyDictionary<string, double>? values = null)
    {
        var v = values ?? Values();
        return Solids.Select(s => s.Eval(n => v[n])).ToList();
    }

    /// <summary>A mesma familia com outros valores padrao (o usuario editou as medidas na janela), validada de novo.</summary>
    public FamilySpecResult WithValues(IReadOnlyDictionary<string, double> numbers)
    {
        // As pecas ja estao com as faixas na ordem certa: uma medida nova que inverta uma delas e erro do usuario, e nao algo
        // para "consertar" trocando os limites (o que criaria, por exemplo, um pe abaixo do piso).
        try
        {
            var values = Values(null, numbers);
            var broken = Solids.Select(s => (s.Id, Problem: s.Eval(n => values[n]).Problem())).Where(p => p.Problem is not null).ToList();
            if (broken.Count > 0)
                return new FamilySpecResult(null, broken.Select(p => new SpecIssue(p.Id, $"a peca \"{p.Id}\" nao fecha ({p.Problem}).")).ToList(), []);
            var lost = StrokesAt(values).Select((stroke, i) => (stroke, i)).Where(t => t.stroke is null).Select(t => t.i + 1).ToList();
            if (lost.Count > 0)
                return new FamilySpecResult(null, [new SpecIssue("lines", $"com essas medidas o traco {string.Join(", ", lost)} fica sem tamanho.")], []);
        }
        catch (ExprException error)
        {
            return new FamilySpecResult(null, [new SpecIssue("(medidas)", error.Message)], []);
        }
        var json = (JsonObject)JsonNode.Parse(Source.ToJsonString())!;
        if (json["parameters"] is JsonArray list)
            foreach (var item in list.OfType<JsonObject>())
            {
                var name = item["name"]?.ToString() ?? "";
                var key = numbers.Keys.FirstOrDefault(k => string.Equals(k, name, StringComparison.OrdinalIgnoreCase));
                if (key is null) continue;
                var kind = Param(name)?.Kind;
                item["value"] = kind == ParamKind.YesNo ? numbers[key] != 0 : numbers[key];
            }
        // Os tipos que repetiam a medida antiga acompanham a edicao; os que tinham um valor proprio (outro tamanho) ficam.
        if (json["types"] is JsonArray types)
            foreach (var type in types.OfType<JsonObject>())
            {
                if (type["values"] is not JsonObject typeValues) continue;
                foreach (var key in typeValues.Select(v => v.Key).ToList())
                {
                    var param = Param(key);
                    var edited = numbers.Keys.FirstOrDefault(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase));
                    if (param is null || edited is null || param.Kind == ParamKind.YesNo || !param.IsNumeric) continue;
                    if (typeValues[key] is JsonValue old && old.TryGetValue<double>(out var was) && Math.Abs(was - param.Number) < 0.005
                        && Math.Abs(numbers[edited] - param.Number) > 0.005)
                        typeValues[key] = numbers[edited];
                }
            }
        return FamilySpecParser.Parse(json.ToJsonString(), Mode, Kind.Key);
    }

    public string ToJson(bool indented = false) =>
        Source.ToJsonString(new JsonSerializerOptions { WriteIndented = indented, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
}

public sealed record FamilySpecResult(FamilySpec? Spec, IReadOnlyList<SpecIssue> Errors, IReadOnlyList<SpecIssue> Fixes)
{
    public bool Ok => Spec is not null && Errors.Count == 0;
}

/// <summary>Le e confere o JSON da familia. Uma peca ruim sai sozinha (aviso); so vira erro o que impede a familia de existir.</summary>
public static class FamilySpecParser
{
    public const double MinSizeMm = 1;
    public const double MaxCoordMm = 30_000;
    public const int MaxSolids = 120;
    public const int MaxParams = 40;
    private const string BadNameChars = "+-*/()[]{}<>|:;,\"'\\=^!&%#$@~`?";

    public static FamilySpecResult Parse(string json, FamilyMode mode, string defaultKind)
    {
        var errors = new List<SpecIssue>();
        var fixes = new List<SpecIssue>();
        JsonObject root;
        try
        {
            if (JsonNode.Parse(json, documentOptions: new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip }) is not JsonObject obj)
                return Fail("(familia)", "A resposta nao e um objeto JSON.");
            root = obj;
        }
        catch (JsonException error)
        {
            return Fail("(familia)", "JSON invalido: " + error.Message);
        }

        var kind = FamilyKind.Find(Str(root["category"])) ?? FamilyKind.Find(defaultKind) ?? FamilyKind.All[2];
        if (FamilyKind.Find(Str(root["category"])) is null && Str(root["category"]).Length > 0)
            fixes.Add(new SpecIssue("category", $"Categoria \"{Str(root["category"])}\" desconhecida; usei \"{kind.Label}\"."));
        root["category"] = kind.Key;

        var name = CleanFileName(Str(root["name"]));
        if (name.Length == 0) name = "Familia IA";
        root["name"] = name;

        // ---- parametros ----
        var parameters = new List<(FamilyParam Param, string? Formula)>();
        if (root["parameters"] is JsonArray paramArray)
        {
            for (var i = 0; i < paramArray.Count; i++)
            {
                if (paramArray[i] is not JsonObject item) { fixes.Add(new SpecIssue($"parameters[{i}]", "Entrada mal formada; ignorada.")); continue; }
                var pname = Str(item["name"]).Trim();
                if (pname.Length == 0 || pname.IndexOfAny(BadNameChars.ToCharArray()) >= 0 || char.IsDigit(pname[0]))
                {
                    fixes.Add(new SpecIssue($"parameters[{i}]", $"Nome de parametro invalido (\"{pname}\"); ignorado."));
                    continue;
                }
                if (parameters.Any(p => string.Equals(p.Param.Name, pname, StringComparison.OrdinalIgnoreCase)))
                {
                    fixes.Add(new SpecIssue(pname, "Parametro repetido; ficou o primeiro."));
                    continue;
                }
                if (!TryKind(Str(item["type"]), out var pkind))
                {
                    fixes.Add(new SpecIssue(pname, $"Tipo de parametro desconhecido (\"{Str(item["type"])}\"); tratei como comprimento."));
                    pkind = ParamKind.Length;
                }
                var number = 0.0;
                var text = "";
                var value = item["value"];
                switch (pkind)
                {
                    case ParamKind.Material or ParamKind.Text:
                        text = Str(value);
                        break;
                    case ParamKind.YesNo:
                        number = Truthy(value) ? 1 : 0;
                        break;
                    default:
                        if (!TryNumber(value, out number)) { fixes.Add(new SpecIssue(pname, "Valor nao numerico; usei 0.")); number = 0; }
                        if (pkind == ParamKind.Integer) number = Math.Round(number);
                        break;
                }
                var instance = Truthy(item["instance"]);
                var color = NormalizeColor(Str(item["color"]));
                var formula = Str(item["formula"]).Trim();
                parameters.Add((new FamilyParam(pname, pkind, number, text, instance, null, color), formula.Length > 0 ? formula : null));
            }
        }
        if (parameters.Count > MaxParams)
        {
            fixes.Add(new SpecIssue("parameters", $"Mais de {MaxParams} parametros; os ultimos sairam."));
            parameters = parameters.Take(MaxParams).ToList();
        }

        // Porta e janela usam a Largura e a Altura do template (que ja movem a abertura na parede).
        if (kind.Hosted)
        {
            EnsureLength("Largura", kind.Key == "door" ? 800 : 1200);
            EnsureLength("Altura", kind.Key == "door" ? 2100 : 1200);
        }

        void EnsureLength(string pname, double fallback)
        {
            var index = parameters.FindIndex(p => string.Equals(p.Param.Name, pname, StringComparison.OrdinalIgnoreCase));
            if (index < 0) { parameters.Insert(0, (new FamilyParam(pname, ParamKind.Length, fallback, "", false), null)); return; }
            var current = parameters[index].Param;
            if (current.Kind != ParamKind.Length || current.Number < 100)
                parameters[index] = (current with { Kind = ParamKind.Length, Number = current.Number < 100 ? fallback : current.Number, Instance = false }, null);
            else parameters[index] = (current with { Instance = false }, null);
        }

        var names = parameters.Where(p => p.Param.IsNumeric && p.Param.Kind != ParamKind.YesNo).Select(p => p.Param.Name).ToList();

        // ---- formulas ----
        var paramList = new List<FamilyParam>();
        foreach (var (param, formula) in parameters)
        {
            if (formula is null || !param.IsNumeric || param.Kind == ParamKind.YesNo) { paramList.Add(param); continue; }
            try
            {
                var expr = Expr.Parse(formula, names);
                if (expr.Names().Any(n => string.Equals(n, param.Name, StringComparison.OrdinalIgnoreCase)))
                    throw new ExprException("a formula usa o proprio parametro");
                paramList.Add(param with { Formula = expr });
            }
            catch (ExprException error)
            {
                fixes.Add(new SpecIssue(param.Name, $"Formula ignorada ({error.Message})."));
                paramList.Add(param);
            }
        }

        // ---- pecas ----
        var solids = new List<Solid>();
        var materialParams = new List<FamilyParam>();
        if (!kind.Flat && root["solids"] is JsonArray solidArray)
        {
            var usedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < solidArray.Count; i++)
            {
                if (solidArray[i] is not JsonObject item) { fixes.Add(new SpecIssue($"solids[{i}]", "Entrada mal formada; ignorada.")); continue; }
                var id = Str(item["id"]).Trim();
                if (id.Length == 0 || !usedIds.Add(id)) { id = $"peca{i + 1}"; usedIds.Add(id); item["id"] = id; }
                try
                {
                    var solid = ParseSolid(item, id, names);
                    solids.Add(solid);
                }
                catch (Exception error) when (error is ExprException or FormatException)
                {
                    fixes.Add(new SpecIssue(id, $"Peca ignorada: {error.Message}"));
                }
            }
        }
        if (solids.Count > MaxSolids)
        {
            fixes.Add(new SpecIssue("solids", $"Mais de {MaxSolids} pecas; as ultimas sairam."));
            solids = solids.Take(MaxSolids).ToList();
        }

        // material/visible: precisam apontar para parametros do tipo certo; material sem parametro vira um parametro novo.
        for (var i = 0; i < solids.Count; i++)
        {
            var solid = solids[i];
            if (solid.Material is { Length: > 0 } material)
            {
                var existing = paramList.FirstOrDefault(p => string.Equals(p.Name, material, StringComparison.OrdinalIgnoreCase));
                if (existing is null)
                {
                    var created = new FamilyParam(material, ParamKind.Material, 0, material, false);
                    if (material.IndexOfAny(BadNameChars.ToCharArray()) >= 0 || paramList.Count >= MaxParams) solid = solid with { Material = null };
                    else paramList.Add(created);
                }
                else if (existing.Kind != ParamKind.Material)
                {
                    fixes.Add(new SpecIssue(solid.Id, $"\"{material}\" nao e um parametro de material; a peca ficou sem material."));
                    solid = solid with { Material = null };
                }
                else solid = solid with { Material = existing.Name };
            }
            else if (solid.Material is not null) solid = solid with { Material = null };

            if (solid.Visible is { Length: > 0 } visible)
            {
                var existing = paramList.FirstOrDefault(p => string.Equals(p.Name, visible, StringComparison.OrdinalIgnoreCase));
                if (existing is null || existing.Kind != ParamKind.YesNo)
                {
                    fixes.Add(new SpecIssue(solid.Id, $"\"{visible}\" nao e um parametro sim/nao; a peca fica sempre visivel."));
                    solid = solid with { Visible = null };
                }
                else solid = solid with { Visible = existing.Name };
            }
            else if (solid.Visible is not null) solid = solid with { Visible = null };
            solids[i] = solid;
        }

        var spec = new FamilySpec(name, kind, mode, paramList, [], solids, [], Str(root["notes"]), root);

        Dictionary<string, double> values;
        try
        {
            values = spec.Values();
        }
        catch (ExprException error)
        {
            return Fail("parameters", error.Message);
        }

        // confere as pecas com os valores padrao; inverte faixas trocadas; tira o que nao fecha.
        var kept = new List<Solid>();
        foreach (var raw in solids)
        {
            var solid = Normalize(raw, values);
            string? problem;
            try { problem = solid.Eval(n => values[n]).Problem(); }
            catch (ExprException error) { problem = error.Message; }
            if (problem is null) kept.Add(solid);
            else fixes.Add(new SpecIssue(solid.Id, $"Peca ignorada: {problem}."));
        }
        if (kept.Count > 0 && kept.All(s => s.Void))
        {
            fixes.Add(new SpecIssue("solids", "So havia vazios (void); sem pecas solidas eles sairam."));
            kept.Clear();
        }

        // ---- tracos 2D ----
        var strokes = new List<Stroke>();
        var lines = new List<StrokeDef>();
        if (kind.Flat && root["lines"] is JsonArray lineArray)
        {
            for (var i = 0; i < lineArray.Count; i++)
            {
                if (lineArray[i] is not JsonObject item) continue;
                try
                {
                    var def = ParseStroke(item, names, values);
                    var stroke = def?.Eval(n => values[n]);
                    if (def is not null && stroke is not null) { lines.Add(def); strokes.Add(stroke); }
                    else fixes.Add(new SpecIssue($"lines[{i}]", "Traco ignorado (tipo desconhecido ou sem tamanho)."));
                }
                catch (Exception error) when (error is ExprException or FormatException)
                {
                    fixes.Add(new SpecIssue($"lines[{i}]", $"Traco ignorado: {error.Message}"));
                }
            }
        }

        if (kind.Flat && strokes.Count == 0) errors.Add(new SpecIssue("lines", "Uma familia 2D precisa de pelo menos um traco valido em \"lines\"."));
        if (!kind.Flat && kept.Count == 0) errors.Add(new SpecIssue("solids", "A familia precisa de pelo menos uma peca valida em \"solids\"."));

        // ---- tipos ----
        var types = new List<FamilyType>();
        if (root["types"] is JsonArray typeArray)
        {
            foreach (var node in typeArray.OfType<JsonObject>())
            {
                var tname = CleanFileName(Str(node["name"]));
                if (tname.Length == 0 || types.Any(t => string.Equals(t.Name, tname, StringComparison.OrdinalIgnoreCase))) continue;
                var numbers = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                var texts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                if (node["values"] is JsonObject vals)
                    foreach (var (key, value) in vals)
                    {
                        var param = paramList.FirstOrDefault(p => string.Equals(p.Name, key, StringComparison.OrdinalIgnoreCase));
                        if (param is null) { fixes.Add(new SpecIssue($"tipo {tname}", $"\"{key}\" nao e um parametro; ignorado.")); continue; }
                        if (param.Instance || param.Formula is not null) continue;
                        if (param.Kind is ParamKind.Material or ParamKind.Text) texts[param.Name] = Str(value);
                        else if (param.Kind == ParamKind.YesNo) numbers[param.Name] = Truthy(value) ? 1 : 0;
                        else if (TryNumber(value, out var number)) numbers[param.Name] = number;
                    }
                var type = new FamilyType(tname, numbers, texts);
                try
                {
                    var typeValues = (spec with { Solids = kept }).Values(type);
                    var bad = kept.Select(s => (s.Id, Problem: s.Eval(n => typeValues[n]).Problem())).FirstOrDefault(p => p.Problem is not null);
                    if (bad.Problem is not null) { fixes.Add(new SpecIssue($"tipo {tname}", $"Tipo ignorado: com essas medidas a peca \"{bad.Id}\" nao fecha ({bad.Problem}).")); continue; }
                    if (lines.Any(l => l.Eval(n => typeValues[n]) is null)) { fixes.Add(new SpecIssue($"tipo {tname}", "Tipo ignorado: com essas medidas um traco fica sem tamanho.")); continue; }
                }
                catch (ExprException error)
                {
                    fixes.Add(new SpecIssue($"tipo {tname}", $"Tipo ignorado: {error.Message}"));
                    continue;
                }
                types.Add(type);
            }
        }

        spec = spec with { Solids = kept, Strokes = strokes, Lines = lines, Types = types };
        if (kind.Flat)
        {
            // Familia 2D: so ficam os parametros numericos que algum traco usa (direto ou por formula). No modo forma fiel o
            // desenho e fixo, entao nenhum parametro fica.
            var used = new HashSet<string>(lines.SelectMany(l => l.Exprs()).SelectMany(e => e.Names()), StringComparer.OrdinalIgnoreCase);
            for (var grew = true; grew;)
            {
                grew = false;
                foreach (var p in spec.Params.Where(p => p.Formula is not null && used.Contains(p.Name)))
                    foreach (var n in p.Formula!.Names()) grew |= used.Add(n);
            }
            var keep = mode == FamilyMode.Parametric
                ? spec.Params.Where(p => p.IsNumeric && p.Kind != ParamKind.YesNo && used.Contains(p.Name)).ToList()
                : [];
            spec = spec with { Params = keep, Types = keep.Count == 0 ? [] : types };
            if (keep.Count == 0)
                spec = spec with
                {
                    Lines = strokes.Select(k => new StrokeDef(k.Kind, k.Points.Select(q => (Expr.Constant(q.U), Expr.Constant(q.V))).ToList(),
                        k.Radius > 0 ? Expr.Constant(k.Radius) : null, k.StartDeg, k.EndDeg, k.Closed, k.Filled, k.Text, k.Size)).ToList(),
                };
        }
        return new FamilySpecResult(errors.Count == 0 ? spec : null, errors, fixes);

        FamilySpecResult Fail(string where, string message) => new(null, [new SpecIssue(where, message)], fixes);
    }

    private static Solid ParseSolid(JsonObject item, string id, List<string> names)
    {
        Expr E(JsonNode? node, string what)
        {
            if (node is null) throw new FormatException($"falta \"{what}\"");
            if (node is JsonValue value && value.TryGetValue<double>(out var number)) return Expr.Constant(number);
            return Expr.Parse(node.ToString(), names);
        }
        (Expr, Expr) Pair(JsonNode? node, string what)
        {
            if (node is not JsonArray { Count: 2 } array) throw new FormatException($"\"{what}\" precisa de 2 valores");
            return (E(array[0], what), E(array[1], what));
        }
        List<(Expr, Expr)> Points(JsonNode? node, string what)
        {
            if (node is not JsonArray array) throw new FormatException($"falta \"{what}\"");
            return array.Select(p => Pair(p, what)).ToList();
        }
        char Axis()
        {
            var axis = Str(item["axis"]).Trim().ToLowerInvariant();
            return axis is "x" or "y" ? axis[0] : 'z';
        }

        var isVoid = Truthy(item["void"]);
        var material = item["material"] is null ? null : Str(item["material"]).Trim();
        var visible = item["visible"] is null ? null : Str(item["visible"]).Trim();
        var shape = Str(item["shape"]).Trim().ToLowerInvariant();
        switch (shape)
        {
            case "box":
            {
                var (x1, x2) = Pair(item["x"], "x");
                var (y1, y2) = Pair(item["y"], "y");
                var (z1, z2) = Pair(item["z"], "z");
                return new BoxSolid(id, isVoid, material, visible, x1, x2, y1, y2, z1, z2);
            }
            case "cylinder":
            {
                var (c1, c2) = Pair(item["center"], "center");
                return new CylinderSolid(id, isVoid, material, visible, Axis(), c1, c2, E(item["radius"], "radius"), E(item["from"], "from"), E(item["to"], "to"));
            }
            case "extrusion":
            {
                var plane = Str(item["plane"]).Trim().ToLowerInvariant();
                if (plane is not ("xy" or "xz" or "yz")) plane = "xy";
                return new ExtrusionSolid(id, isVoid, material, visible, plane, Points(item["profile"], "profile"), E(item["from"], "from"), E(item["to"], "to"));
            }
            case "revolve":
            {
                var (c1, c2) = item["center"] is null ? (Expr.Constant(0), Expr.Constant(0)) : Pair(item["center"], "center");
                return new RevolveSolid(id, isVoid, material, visible, Axis(), c1, c2, Points(item["profile"], "profile"));
            }
            case "sweep":
            {
                if (item["path"] is not JsonArray path) throw new FormatException("falta \"path\"");
                var points = path.Select(p => p is JsonArray { Count: 3 } a
                    ? (E(a[0], "path"), E(a[1], "path"), E(a[2], "path"))
                    : throw new FormatException("cada ponto de \"path\" precisa de 3 valores")).ToList();
                return new SweepSolid(id, isVoid, material, visible, points,
                    item["radius"] is null ? null : E(item["radius"], "radius"),
                    item["width"] is null ? null : E(item["width"], "width"),
                    item["height"] is null ? null : E(item["height"], "height"));
            }
            case "blend":
                return new BlendSolid(id, isVoid, material, visible, Points(item["bottom"], "bottom"), Points(item["top"], "top"), E(item["from"], "from"), E(item["to"], "to"));
            case "sphere":
            {
                if (item["center"] is not JsonArray { Count: 3 } c) throw new FormatException("\"center\" da esfera precisa de 3 valores");
                return new SphereSolid(id, isVoid, material, visible, E(c[0], "center"), E(c[1], "center"), E(c[2], "center"), E(item["radius"], "radius"));
            }
            default:
                throw new FormatException($"forma desconhecida (\"{shape}\")");
        }
    }

    /// <summary>Faixas escritas ao contrario ("z": [Altura, 0]) sao invertidas em vez de recusadas.</summary>
    private static Solid Normalize(Solid solid, Dictionary<string, double> values)
    {
        double V(Expr e) { try { return e.Eval(n => values[n]); } catch (ExprException) { return double.NaN; } }
        switch (solid)
        {
            case BoxSolid b:
                if (V(b.X1) > V(b.X2)) b = b with { X1 = b.X2, X2 = b.X1 };
                if (V(b.Y1) > V(b.Y2)) b = b with { Y1 = b.Y2, Y2 = b.Y1 };
                if (V(b.Z1) > V(b.Z2)) b = b with { Z1 = b.Z2, Z2 = b.Z1 };
                return b;
            case CylinderSolid c when V(c.From) > V(c.To):
                return c with { From = c.To, To = c.From };
            case ExtrusionSolid e when V(e.From) > V(e.To):
                return e with { From = e.To, To = e.From };
            case BlendSolid b when V(b.From) > V(b.To):
                return b with { From = b.To, To = b.From, Bottom = b.Top, Top = b.Bottom };
            default:
                return solid;
        }
    }

    private static StrokeDef? ParseStroke(JsonObject item, List<string> names, Dictionary<string, double> values)
    {
        Expr E(JsonNode? node, string what)
        {
            if (node is null) throw new FormatException($"falta \"{what}\"");
            if (node is JsonValue value && value.TryGetValue<double>(out var number)) return Expr.Constant(number);
            return Expr.Parse(node.ToString(), names);
        }
        double N(JsonNode? node, string what) => E(node, what).Eval(n => values[n]);
        (Expr U, Expr V) Point(JsonNode? node, string what) =>
            node is JsonArray { Count: 2 } a ? (E(a[0], what), E(a[1], what)) : throw new FormatException($"\"{what}\" precisa de 2 valores");

        var filled = Truthy(item["filled"]);
        switch (Str(item["type"]).Trim().ToLowerInvariant())
        {
            case "line":
                return new StrokeDef("line", [Point(item["from"], "from"), Point(item["to"], "to")]);
            case "rect":
            {
                var x = Point(item["x"], "x");
                var y = Point(item["y"], "y");
                return new StrokeDef("poly", [(x.U, y.U), (x.V, y.U), (x.V, y.V), (x.U, y.V)], Closed: true, Filled: filled);
            }
            case "polyline":
            {
                if (item["points"] is not JsonArray array || array.Count < 2) return null;
                var points = array.Select(p => Point(p, "points")).ToList();
                var closed = Truthy(item["closed"]) || filled;
                return closed && points.Count < 3 ? null : new StrokeDef("poly", points, Closed: closed, Filled: filled && closed);
            }
            case "circle":
                return new StrokeDef("circle", [Point(item["center"], "center")], E(item["radius"], "radius"), Filled: filled);
            case "arc":
            {
                var start = N(item["start"], "start");
                var end = N(item["end"], "end");
                if (Math.Abs(end - start) < 0.5) return null;
                return new StrokeDef("arc", [Point(item["center"], "center")], E(item["radius"], "radius"), start, end);
            }
            case "text":
            {
                var text = Str(item["text"]).Trim();
                var size = item["size"] is null ? 2.5 : N(item["size"], "size");
                return text.Length == 0 ? null : new StrokeDef("text", [Point(item["at"], "at")], Text: text, Size: Math.Clamp(size, 0.5, 500));
            }
            default:
                return null;
        }
    }

    // ---- utilidades ----

    public static string CleanFileName(string name)
    {
        var bad = Path.GetInvalidFileNameChars().Concat("{}[]|;<>?`~").ToHashSet();
        var clean = new string(name.Where(c => !bad.Contains(c) && !char.IsControl(c)).ToArray()).Trim().TrimEnd('.');
        return clean.Length > 60 ? clean[..60].Trim() : clean;
    }

    private static string Str(JsonNode? node) => node switch
    {
        null => "",
        JsonValue v when v.TryGetValue<string>(out var s) => s,
        _ => node.ToString(),
    };

    private static bool Truthy(JsonNode? node)
    {
        if (node is not JsonValue value) return false;
        if (value.TryGetValue<bool>(out var b)) return b;
        if (value.TryGetValue<double>(out var d)) return d != 0;
        var s = value.ToString().Trim().ToLowerInvariant();
        return s is "true" or "sim" or "yes" or "1";
    }

    private static bool TryNumber(JsonNode? node, out double number)
    {
        number = 0;
        if (node is not JsonValue value) return false;
        if (value.TryGetValue<double>(out number)) return !double.IsNaN(number) && !double.IsInfinity(number);
        var text = value.ToString().Trim().Replace("mm", "", StringComparison.OrdinalIgnoreCase).Trim();
        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out number);
    }

    private static bool TryKind(string text, out ParamKind kind)
    {
        switch (text.Trim().ToLowerInvariant())
        {
            case "length" or "comprimento": kind = ParamKind.Length; return true;
            case "number" or "numero" or "número": kind = ParamKind.Number; return true;
            case "integer" or "inteiro": kind = ParamKind.Integer; return true;
            case "angle" or "angulo" or "ângulo": kind = ParamKind.Angle; return true;
            case "material": kind = ParamKind.Material; return true;
            case "yesno" or "yes/no" or "bool" or "boolean" or "simnao": kind = ParamKind.YesNo; return true;
            case "text" or "texto" or "string": kind = ParamKind.Text; return true;
            default: kind = ParamKind.Length; return false;
        }
    }

    private static string? NormalizeColor(string color)
    {
        var c = color.Trim().TrimStart('#');
        if (c.Length == 3) c = string.Concat(c.Select(ch => $"{ch}{ch}"));
        return c.Length == 6 && c.All(Uri.IsHexDigit) ? "#" + c.ToUpperInvariant() : null;
    }
}
