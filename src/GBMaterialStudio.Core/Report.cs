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

    private static string Field(string? value)
    {
        var text = value ?? "";
        if (text.IndexOfAny([';', '"', '\n', '\r']) < 0) return text;
        return '"' + text.Replace("\"", "\"\"") + '"';
    }
}