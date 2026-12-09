using System.Diagnostics;
using System.Windows.Input;
using Autodesk.Revit.UI;
using Gestaobim.DwgExport.Core;
using Gestaobim.DwgExport.Revit;
using Gestaobim.DwgExport.UI;

namespace Gestaobim.DwgExport.Addin;

internal static class Flows
{
    public static void Export(UIApplication app, OutputMode? mode = null, bool views = false)
    {
        var doc = app.ActiveUIDocument?.Document;
        if (doc is null || doc.IsFamilyDocument)
        {
            Dialogs.Alert("Abra um projeto do Revit para exportar. Em uma família não há folhas nem vistas para exportar.");
            return;
        }

        var settings = ExportSettings.Load();
        if (mode is { } forcedMode) settings.Mode = forcedMode;
        var window = new ExportWindow(doc, settings, views);
        if (window.ShowDialog() != true || window.Request is not { } request) return;

        var plan = ExportService.Plan(request);
        if (plan.PathsTooLong.Count > 0)
        {
            // The Windows path limit: offer the Desktop, in a folder named after the project, before giving up.
            var desktop = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), FileNamer.Sanitize(request.ProjectName));
            var fallback = request with { Folder = desktop };
            var fallbackPlan = ExportService.Plan(fallback);
            if (fallbackPlan.PathsTooLong.Count == 0 && Dialogs.Alert(
                    $"O caminho completo de {plan.PathsTooLong.Count} arquivo(s) passa de {FileNamer.MaxPath} caracteres.\n\n" +
                    $"Salvar na Área de Trabalho, na pasta:\n{desktop}?", ask: true))
            {
                request = fallback;
                plan = fallbackPlan;
            }
            else
            {
                Dialogs.Alert($"O caminho completo destes arquivos passa de {FileNamer.MaxPath} caracteres:\n\n" +
                              string.Join("\n", plan.PathsTooLong.Take(10)) + (plan.PathsTooLong.Count > 10 ? "\n..." : "") +
                              "\n\nEscolha uma pasta mais curta ou renomeie as folhas.", warning: true);
                return;
            }
        }

        if (plan.Existing.Count > 0 && !Dialogs.Alert(
                $"{plan.Existing.Count} arquivo(s) já existem na pasta:\n\n{string.Join("\n", plan.Existing.Take(8).Select(Path.GetFileName))}" +
                (plan.Existing.Count > 8 ? "\n..." : "") + "\n\nDeseja sobrescrever?", ask: true))
            return;

        ExportReport report;
        var previous = Mouse.OverrideCursor;
        Mouse.OverrideCursor = Cursors.Wait;
        var progress = new ProgressWindow();
        progress.Show();
        try
        {
            report = ExportService.Run(doc, request, plan, progress.Update);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ExportException)
        {
            // For example a destination folder that cannot be created: say so plainly instead of a stack trace.
            progress.Close();
            Mouse.OverrideCursor = previous;
            Dialogs.Alert($"A exportação não pôde começar:\n{error.Message}", warning: true);
            return;
        }
        finally
        {
            if (progress.IsVisible) progress.Close();
            Mouse.OverrideCursor = previous;
        }

        Dialogs.Alert(Summarize(report), warning: report.Failures.Count > 0 || report.Written.Count == 0);
        if (request.Folder.Length > 0 && Directory.Exists(request.Folder) && report.Written.Count > 0 && ExportSettings.Load().OpenFolder)
            Open(report.MergedFile ?? report.Written[0]);
    }

    public static string Summarize(ExportReport report) =>
        ExportSummary.Text(report.Written.Count, report.MergedFile, report.MergedSummary, report.Elapsed, report.Losses, report.Failures);

    private static void Open(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
        }
        catch (Exception)
        {
            // Opening the folder is a convenience; the export already succeeded.
        }
    }

    public static void SaveSettings()
    {
        var file = Dialogs.PickFile(save: true, "Configurações GB DWG Export (*.zip)|*.zip", "Exportar configurações", "GBDwgExport-configuracoes.zip");
        if (file is null) return;
        try
        {
            SettingsTransfer.Export(ExportSettings.Load(), file, typeof(Flows).Assembly.GetName().Version?.ToString(3) ?? "0");
            Dialogs.Alert($"Configurações salvas em:\n{file}");
        }
        catch (TransferException error)
        {
            Dialogs.Alert(error.Message, warning: true);
        }
    }

    public static void LoadSettings()
    {
        var file = Dialogs.PickFile(save: false, "Configurações GB DWG Export (*.zip)|*.zip", "Importar configurações");
        if (file is null) return;
        try
        {
            SettingsTransfer.Import(file).Save();
            Dialogs.Alert("Configurações importadas. Elas valem na próxima vez que você abrir uma janela de exportação.");
        }
        catch (TransferException error)
        {
            Dialogs.Alert(error.Message, warning: true);
        }
    }
}
