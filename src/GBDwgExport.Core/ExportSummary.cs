using System.Text;

namespace Gestaobim.DwgExport.Core;

/// <summary>The text shown when an export ends. Pure, so the wording is tested without Revit.</summary>
public static class ExportSummary
{
    public const int MaxLosses = 6;
    public const int MaxFailures = 8;

    /// <param name="written">How many files the export left in the destination (merged drawing and images included).</param>
    /// <param name="mergedFile">The merged drawing, when the merge succeeded.</param>
    public static string Text(int written, string? mergedFile, CadcraftOutput.Summary? summary, TimeSpan elapsed,
        IReadOnlyList<string> losses, IReadOnlyList<string> failures)
    {
        var text = new StringBuilder();
        if (mergedFile is not null) text.AppendLine($"Desenho criado: {Path.GetFileName(mergedFile)}");
        else if (written == 0) text.AppendLine("Nenhum arquivo foi exportado.");
        else text.AppendLine(written == 1 ? "1 arquivo exportado." : $"{written} arquivos exportados.");

        if (summary is not null)
            text.AppendLine($"{Count(summary.Layouts.Count, "layout", "layouts")}, {Count(summary.Layers, "camada", "camadas")}, " +
                            $"{Count(summary.Entities, "entidade", "entidades")}.");
        text.AppendLine($"Tempo: {elapsed.TotalSeconds:0.#} s");

        if (losses.Count > 0)
        {
            text.AppendLine().AppendLine("A mesclagem avisou que não conseguiu manter este conteúdo:");
            List(text, losses, MaxLosses);
            text.AppendLine("Confira o desenho no AutoCAD antes de entregar. Para ter tudo, exporte com \"Um arquivo por folha ou vista\".");
        }
        if (failures.Count > 0)
        {
            text.AppendLine().AppendLine(failures.Count == 1 ? "1 problema:" : $"{failures.Count} problemas:");
            List(text, failures, MaxFailures);
        }
        return text.ToString().TrimEnd();
    }

    private static string Count(int count, string one, string many) => $"{count} {(count == 1 ? one : many)}";

    private static void List(StringBuilder text, IReadOnlyList<string> lines, int max)
    {
        foreach (var line in lines.Take(max)) text.AppendLine("  • " + line);
        if (lines.Count > max) text.AppendLine($"  … e mais {lines.Count - max}.");
    }
}
