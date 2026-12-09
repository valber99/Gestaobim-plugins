using System.Globalization;
using System.Text;

namespace Gestaobim.MaterialStudio.Core;

/// <summary>Uma linha do relatorio de organizacao, ja resolvida para texto.</summary>
public sealed record ReportLine(
    string Name, string Class, int Usage, bool Protected, string DuplicateOf, IReadOnlyList<string> Uses)
{
    /// <summary>Como o material aparece na janela: em uso, nao usado ou protegido pelo proprio Revit.</summary>
    public string Situation => Protected ? "em uso (Revit)" : Usage > 0 ? "em uso" : "não usado";

    public string Where => string.Join(" | ", Uses);
}

/// <summary>Uma familia analisada: quantos materiais tem e quais estao sem uso.</summary>
public sealed record FamilyLine(string Name, int Materials, int Unused, IReadOnlyList<string> UnusedNames);

public static class Report
{
    public const string Header = "Nome;Classe;Usos;Situação;Duplicado de;Onde é usado";

    /// <summary>
    /// CSV com ';', o separador que o Excel em portugues espera. Campo com separador, aspas ou quebra de linha vai
    /// entre aspas, com as aspas dobradas.
    /// </summary>
    public static string Csv(IEnumerable<ReportLine> lines)
    {
        var text = new StringBuilder(Header);
        foreach (var line in lines)
        {
            text.Append('\n');
            text.AppendJoin(';',
                Field(line.Name),
                Field(line.Class),
                line.Usage.ToString(CultureInfo.InvariantCulture),
                Field(line.Situation),
                Field(line.DuplicateOf),
                Field(line.Where));
        }
        return text.ToString();
    }

    public const string FamiliesTitle = "Famílias analisadas";
    public const string FamiliesHeader = "Nome;Materiais;Sem uso;Quais";

    /// <summary>A secao das familias, no mesmo formato da lista de materiais (mesmo separador e mesmas aspas).</summary>
    public static string FamiliesCsv(IEnumerable<FamilyLine> families)
    {
        var text = new StringBuilder(FamiliesTitle).Append('\n').Append(FamiliesHeader);
        foreach (var family in families)
        {
            text.Append('\n');
            text.AppendJoin(';',
                Field(family.Name),
                family.Materials.ToString(CultureInfo.InvariantCulture),
                family.Unused.ToString(CultureInfo.InvariantCulture),
                Field(string.Join(" | ", family.UnusedNames)));
        }
        return text.ToString();
    }

    /// <summary>
    /// Texto que comeca com =, +, -, @, tab ou CR o Excel le como formula (e pode executar comando). Um apostrofo na frente faz o Excel
    /// mostrar o nome como texto, igual ao que esta no Revit.
    /// </summary>
    private static string Field(string? value)
    {
        var text = value ?? "";
        if (text.Length > 0 && text[0] is '=' or '+' or '-' or '@' or '\t' or '\r') text = "'" + text;
        if (text.IndexOfAny([';', '"', '\n', '\r']) < 0) return text;
        return '"' + text.Replace("\"", "\"\"") + '"';
    }
}
