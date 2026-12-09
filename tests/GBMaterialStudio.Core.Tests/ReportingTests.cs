using Gestaobim.MaterialStudio.Core;
using Xunit;

namespace GBMaterialStudio.Core.Tests;

public class ReportTests
{
    [Fact]
    public void Header_comes_first_and_each_material_takes_one_line()
    {
        var csv = Report.Csv([
            new ReportLine("Concreto", "Concreto", 0, false, "", []),
            new ReportLine("Grama", "Pisos", 3, false, "Grama 2", ["tipo: Pisos / Grama"]),
        ]);
        var lines = csv.Split('\n');
        Assert.Equal(Report.Header, lines[0]);
        Assert.Equal(3, lines.Length);
        Assert.Equal("Concreto;Concreto;0;não usado;;", lines[1]);
        Assert.EndsWith("tipo: Pisos / Grama", lines[2]);
    }

    [Fact]
    public void Fields_with_separator_or_quotes_are_quoted()
    {
        var csv = Report.Csv([new ReportLine("Concreto; C25", "Concreto", 1, false, "", ["categoria: \"Pisos\""])]);
        Assert.Contains("\"Concreto; C25\"", csv);
        Assert.Contains("\"categoria: \"\"Pisos\"\"\"", csv);
    }

    [Fact]
    public void Protected_material_reads_as_in_use_by_revit()
    {
        var csv = Report.Csv([new ReportLine("Padrao", "Geral", 0, true, "", [])]);
        Assert.Contains(";0;em uso (Revit);;", csv);
    }

    [Fact]
    public void Names_that_Excel_would_read_as_formulas_get_an_apostrophe()
    {
        var csv = Report.Csv([new ReportLine("=HYPERLINK(\"x\")", "-Vidro", 1, false, "@ref", ["+tipo"])]);
        var line = csv.Split('\n')[1];
        Assert.StartsWith("\"'=HYPERLINK(\"\"x\"\")\";'-Vidro;1;", line);
        Assert.EndsWith(";'@ref;'+tipo", line);
        Assert.Contains("'=SOMA", Report.FamiliesCsv([new FamilyLine("=SOMA(A1)", 1, 0, [])]));
        Assert.Contains("\nConcreto;", Report.Csv([new ReportLine("Concreto", "Geral", 1, false, "", [])]));
    }
}