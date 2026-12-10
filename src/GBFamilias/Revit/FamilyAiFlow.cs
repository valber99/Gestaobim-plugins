using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Gestaobim.Familias.Core.Ai;
using Gestaobim.Familias.UI;

namespace Gestaobim.Familias.Revit;

/// <summary>O fluxo do botao "Criar com IA": le a selecao, abre a janela, constroi a familia e conta o que aconteceu.</summary>
public static class FamilyAiFlow
{
    public static void Run(UIApplication app)
    {
        // A camada de IA compartilhada tem a propria nocao de sessao do Revit (janela de configuracao, dialogos).
        Gestaobim.Ai.Revit.RevitContext.UiApplication = app;
        Gestaobim.Ai.Revit.RevitDispatcher.Ensure();

        var uiDoc = app.ActiveUIDocument;
        var project = uiDoc?.Document is { IsFamilyDocument: false } open ? open : null;
        var (selection, count) = project is null ? (null, 0) : SelectionReader.Summarize(uiDoc);

        var choice = FamilyAiWindow.Show(selection, count, project is not null);
        if (choice is null) return;

        var spec = choice.Spec;
        var template = TemplateLocator.Find(app.Application, spec.Kind, choice.TemplateFolder);
        if (template is null)
        {
            Dialogs.Alert(TemplateLocator.MissingMessage(spec.Kind), FamilyAiWindow.Title);
            return;
        }

        var path = Path.Combine(choice.SaveFolder, FamilyTemplates.FileName(spec));
        BuildReport report;
        try
        {
            report = FamilyBuilder.Build(app.Application, spec, template, path, choice.LoadIntoProject ? project : null);
        }
        catch (Exception error) when (error is InvalidOperationException or IOException or UnauthorizedAccessException
                                          or Autodesk.Revit.Exceptions.ApplicationException)
        {
            Dialogs.Alert("A família não pôde ser criada.\n\n" + error.Message, FamilyAiWindow.Title);
            return;
        }

        var text = Summary(spec, report);
        var canPlace = report.Loaded && project is not null && report.LoadedFamilyId is not null && !spec.Kind.Flat;
        if (!canPlace)
        {
            Dialogs.Alert(text, FamilyAiWindow.Title);
            return;
        }
        if (!Dialogs.Alert(text + "\n\nPosicionar a família no projeto agora?", FamilyAiWindow.Title, ask: true)) return;
        Place(uiDoc!, project!, report.LoadedFamilyId!);
    }

    public static string Summary(FamilySpec spec, BuildReport report)
    {
        var lines = new List<string>
        {
            $"Família \"{report.FamilyName}\" criada.",
            spec.Kind.Flat
                ? $"{report.StrokesBuilt} traço(s), {report.Types} tipo(s), em {spec.Kind.Label}."
                : $"{report.SolidsBuilt} de {spec.Solids.Count} peça(s), {report.Types} tipo(s), categoria {spec.Kind.Label}.",
        };
        var noun = spec.Kind.Flat ? "traço(s)" : "peça(s)";
        var fixedOnes = spec.Kind.Flat ? "Ficaram fixos" : "Ficaram fixas";
        if (spec.Mode == FamilyMode.Parametric && report.Driven > 0)
        {
            lines.Add(report.Following == report.Driven
                ? $"Teste de flexão: {(spec.Kind.Flat ? "os" : "as")} {report.Driven} {noun} {(spec.Kind.Flat ? "ligados" : "ligadas")} a parâmetros acompanharam a mudança das medidas."
                : $"Teste de flexão: {report.Following} de {report.Driven} {noun} acompanharam a mudança das medidas. {fixedOnes}: {string.Join(", ", report.NotFollowing.Take(8))}{(report.NotFollowing.Count > 8 ? "…" : "")}.");
        }
        else if (spec.Mode == FamilyMode.Parametric && spec.Kind.Flat)
        {
            lines.Add("O desenho não usa parâmetros: as medidas são fixas.");
        }
        else if (spec.Mode == FamilyMode.Faithful)
        {
            lines.Add(spec.Kind.Flat ? "Modo forma fiel: o desenho é fixo." : "Modo forma fiel: a geometria é fixa; os parâmetros ficam registrados, mas não a movem.");
        }
        lines.Add("");
        lines.Add("Arquivo: " + report.SavedPath);
        if (report.Loaded) lines.Add("Carregada no projeto aberto.");
        if (report.Warnings.Count > 0)
        {
            lines.Add("");
            lines.Add("Avisos:");
            lines.AddRange(report.Warnings.Take(8).Select(w => "• " + w));
            if (report.Warnings.Count > 8) lines.Add($"• … e mais {report.Warnings.Count - 8}.");
        }
        return string.Join("\n", lines);
    }

    private static void Place(UIDocument uiDoc, Document doc, ElementId familyId)
    {
        if (doc.GetElement(familyId) is not Family family) return;
        var symbol = family.GetFamilySymbolIds().Select(doc.GetElement).OfType<FamilySymbol>()
            .OrderBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase).FirstOrDefault();
        if (symbol is null) return;
        if (!symbol.IsActive)
        {
            using var activate = new Transaction(doc, "GB Famílias: ativar tipo");
            activate.Start();
            symbol.Activate();
            doc.Regenerate();
            activate.Commit();
        }
        try
        {
            uiDoc.PromptForFamilyInstancePlacement(symbol);
        }
        catch (Autodesk.Revit.Exceptions.OperationCanceledException)
        {
            // Esc: a familia continua carregada.
        }
        catch (Exception error) when (error is Autodesk.Revit.Exceptions.ArgumentException or Autodesk.Revit.Exceptions.InvalidOperationException)
        {
            Dialogs.Alert($"A família \"{family.Name}\" foi carregada, mas não pode ser posicionada nesta vista. Procure-a no Navegador de Projeto.", FamilyAiWindow.Title);
        }
    }
}
