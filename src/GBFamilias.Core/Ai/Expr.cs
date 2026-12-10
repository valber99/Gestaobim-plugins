using System.Globalization;
using System.Text;

namespace Gestaobim.Familias.Core.Ai;

/// <summary>Erro numa expressao de medida ("Largura / 2 - 60").</summary>
public sealed class ExprException(string message) : Exception(message);

/// <summary>
/// Uma medida da familia: numero (mm) ou conta com parametros (+ - * / e parenteses). O mesmo texto serve para a previa
/// (<see cref="Eval"/>) e para a formula do Revit (<see cref="ToRevit"/>), que precisa das unidades certas e nao depende
/// do separador decimal do Windows.
/// </summary>
public abstract record Expr
{
    public abstract double Eval(Func<string, double> get);
    public abstract IEnumerable<string> Names();

    /// <summary>A expressao e so o nome de um parametro (pode rotular uma cota direto, sem parametro auxiliar).</summary>
    public string? AsName => this is Var v ? v.Name : null;

    /// <summary>Um numero fixo (nenhum parametro entra na conta).</summary>
    public bool IsConstant => !Names().Any();

    public sealed record Num(double Value) : Expr
    {
        public override double Eval(Func<string, double> get) => Value;
        public override IEnumerable<string> Names() => [];
    }

    public sealed record Var(string Name) : Expr
    {
        public override double Eval(Func<string, double> get) => get(Name);
        public override IEnumerable<string> Names() => [Name];
    }

    public sealed record Neg(Expr Inner) : Expr
    {
        public override double Eval(Func<string, double> get) => -Inner.Eval(get);
        public override IEnumerable<string> Names() => Inner.Names();
    }

    public sealed record Bin(char Op, Expr Left, Expr Right) : Expr
    {
        public override double Eval(Func<string, double> get)
        {
            var l = Left.Eval(get);
            var r = Right.Eval(get);
            return Op switch
            {
                '+' => l + r,
                '-' => l - r,
                '*' => l * r,
                '/' => Math.Abs(r) < 1e-12 ? throw new ExprException("Divisao por zero.") : l / r,
                _ => throw new ExprException($"Operador desconhecido: {Op}"),
            };
        }

        public override IEnumerable<string> Names() => Left.Names().Concat(Right.Names());
    }

    public static Expr Constant(double value) => new Num(value);

    // ---- leitura ----

    /// <summary>
    /// Le a expressao. Os nomes de parametro podem ter espacos e acentos ("Altura do Tampo"): vale o maior nome conhecido
    /// que casa naquele ponto, sem diferenciar maiusculas.
    /// </summary>
    public static Expr Parse(string text, IReadOnlyCollection<string> names)
    {
        var parser = new Parser(text ?? "", names.OrderByDescending(n => n.Length).ToList());
        var expr = parser.Sum();
        parser.SkipSpaces();
        if (!parser.AtEnd) throw new ExprException($"Sobrou texto na medida \"{text}\" a partir de \"{parser.Rest}\".");
        return expr;
    }

    private sealed class Parser(string text, List<string> names)
    {
        private int _pos;

        public bool AtEnd => _pos >= text.Length;
        public string Rest => text[_pos..];

        public void SkipSpaces()
        {
            while (_pos < text.Length && char.IsWhiteSpace(text[_pos])) _pos++;
        }

        public Expr Sum()
        {
            var left = Product();
            while (true)
            {
                SkipSpaces();
                if (AtEnd || (text[_pos] != '+' && text[_pos] != '-')) return left;
                var op = text[_pos++];
                left = new Bin(op, left, Product());
            }
        }

        private Expr Product()
        {
            var left = Unary();
            while (true)
            {
                SkipSpaces();
                if (AtEnd || (text[_pos] != '*' && text[_pos] != '/')) return left;
                var op = text[_pos++];
                left = new Bin(op, left, Unary());
            }
        }

        private Expr Unary()
        {
            SkipSpaces();
            if (AtEnd) throw new ExprException($"A medida \"{text}\" termina no meio da conta.");
            if (text[_pos] == '-') { _pos++; return new Neg(Unary()); }
            if (text[_pos] == '+') { _pos++; return Unary(); }
            if (text[_pos] == '(')
            {
                _pos++;
                var inner = Sum();
                SkipSpaces();
                if (AtEnd || text[_pos] != ')') throw new ExprException($"Falta fechar um parentese em \"{text}\".");
                _pos++;
                return inner;
            }
            if (char.IsDigit(text[_pos]) || text[_pos] == '.') return Number();
            foreach (var name in names)
            {
                if (_pos + name.Length > text.Length) continue;
                if (string.Compare(text, _pos, name, 0, name.Length, StringComparison.OrdinalIgnoreCase) != 0) continue;
                var end = _pos + name.Length;
                if (end < text.Length && (char.IsLetterOrDigit(text[end]) || text[end] == '_')) continue;
                _pos = end;
                return new Var(name);
            }
            throw new ExprException($"Na medida \"{text}\", \"{Rest.Trim()}\" nao e um numero nem um parametro da familia.");
        }

        private Expr Number()
        {
            var start = _pos;
            while (_pos < text.Length && (char.IsDigit(text[_pos]) || text[_pos] == '.')) _pos++;
            if (!double.TryParse(text.AsSpan(start, _pos - start), NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
                throw new ExprException($"Numero invalido em \"{text}\".");
            // "60 mm" ou "60mm": a unidade e sempre milimetro.
            var save = _pos;
            SkipSpaces();
            if (_pos + 1 < text.Length && string.Compare(text, _pos, "mm", 0, 2, StringComparison.OrdinalIgnoreCase) == 0
                && (_pos + 2 >= text.Length || !char.IsLetterOrDigit(text[_pos + 2]))) _pos += 2;
            else _pos = save;
            return new Num(value);
        }
    }

    // ---- formula do Revit ----

    /// <summary>
    /// O texto da formula no Revit. <paramref name="degreeOf"/> diz o que cada parametro e (1 = comprimento, 0 = numero puro);
    /// um numero somado a um comprimento sai com "mm", e os decimais saem como fracao de inteiros ("(125 mm / 10)"), que o
    /// Revit le igual com virgula ou ponto como separador decimal do Windows.
    /// </summary>
    public string ToRevit(Func<string, int> degreeOf, int expected = 1, Func<string, string>? rename = null) =>
        Render(this, degreeOf, expected, rename ?? (n => n));

    private static int? Degree(Expr e, Func<string, int> degreeOf) => e switch
    {
        Num => null,
        Var v => degreeOf(v.Name),
        Neg n => Degree(n.Inner, degreeOf),
        Bin { Op: '+' or '-' } b => Degree(b.Left, degreeOf) ?? Degree(b.Right, degreeOf),
        Bin { Op: '*' } b => (Degree(b.Left, degreeOf), Degree(b.Right, degreeOf)) switch
        {
            (null, null) => null,
            var (l, r) => (l ?? 0) + (r ?? 0),
        },
        Bin b => (Degree(b.Left, degreeOf), Degree(b.Right, degreeOf)) switch
        {
            (null, null) => null,
            var (l, r) => (l ?? 0) - (r ?? 0),
        },
        _ => null,
    };

    private static string Render(Expr e, Func<string, int> degreeOf, int expected, Func<string, string> rename)
    {
        switch (e)
        {
            case Num n:
                return Number(n.Value, expected == 1);
            case Var v:
                return rename(v.Name);
            case Neg n:
                return n.Inner is Num or Var ? "-" + Render(n.Inner, degreeOf, expected, rename) : "-(" + Render(n.Inner, degreeOf, expected, rename) + ")";
            case Bin { Op: '+' or '-' } b:
            {
                var right = Render(b.Right, degreeOf, expected, rename);
                if (b.Op == '-' && b.Right is Bin { Op: '+' or '-' }) right = "(" + right + ")";
                return Render(b.Left, degreeOf, expected, rename) + " " + b.Op + " " + right;
            }
            case Bin b:
            {
                var dl = Degree(b.Left, degreeOf);
                var dr = Degree(b.Right, degreeOf);
                int el, er;
                if (b.Op == '*')
                {
                    if (dl is null && dr is null) { el = expected; er = 0; }
                    else if (dl is null) { er = dr!.Value; el = expected - er; }
                    else if (dr is null) { el = dl.Value; er = expected - el; }
                    else { el = dl.Value; er = dr.Value; }
                }
                else
                {
                    er = dr ?? 0;
                    el = dl ?? expected + er;
                }
                var left = Render(b.Left, degreeOf, el, rename);
                var right = Render(b.Right, degreeOf, er, rename);
                if (b.Left is Bin { Op: '+' or '-' }) left = "(" + left + ")";
                if (b.Right is Bin) right = "(" + right + ")";
                return left + " " + b.Op + " " + right;
            }
            default:
                throw new ExprException("Expressao desconhecida.");
        }
    }

    private static string Number(double value, bool length)
    {
        var unit = length ? " mm" : "";
        var rounded = Math.Round(value, 4);
        if (Math.Abs(rounded - Math.Round(rounded)) < 1e-9)
            return ((long)Math.Round(rounded)).ToString(CultureInfo.InvariantCulture) + unit;
        long den = 1;
        var scaled = rounded;
        while (Math.Abs(scaled - Math.Round(scaled)) > 1e-9 && den < 10000) { scaled *= 10; den *= 10; }
        var num = (long)Math.Round(scaled);
        var sb = new StringBuilder();
        if (num < 0) sb.Append('-');
        sb.Append('(').Append(Math.Abs(num).ToString(CultureInfo.InvariantCulture)).Append(unit).Append(" / ")
          .Append(den.ToString(CultureInfo.InvariantCulture)).Append(')');
        return sb.ToString();
    }
}
