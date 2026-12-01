using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Autodesk.Revit.UI;

namespace Gestaobim.Shared;

/// <summary>
/// Aviso de versao nova que nao da para nao ver: um quadro do Revit com o botao de baixar, mostrado uma vez por sessao
/// assim que qualquer plugin encontra uma versao mais nova. O botao "Sobre" muda de texto junto e a bolinha vermelha
/// continua; antes o unico sinal era a bolinha no icone, e passava despercebido.
/// </summary>
public static class UpdateBanner
{
    /// <summary>Pagina de releases: o instalador unico e sempre o da ultima versao.</summary>
    public const string ReleasesUrl = "https://github.com/valber99/Gestaobim-plugins/releases/latest";

    private const string SessionKey = "GestaoBIM.UpdateBanner.Session";

    /// <summary>
    /// Mostra o quadro uma vez por sessao do Revit. Precisa rodar na thread da interface (o AboutHub chama do Idling e do
    /// clique do botao). Sem versao nova, ou se o quadro ja apareceu, nao faz nada; nunca lanca, porque aviso nao pode
    /// atrapalhar a inicializacao do Revit.
    /// </summary>
    public static void MaybeAnnounce(IReadOnlyDictionary<string, string> updates)
    {
        if (updates is null || updates.Count == 0) return;
        try
        {
            // Uma vez por sessao: o mesmo objeto fica no AppDomain, compartilhado pelas copias deste arquivo em cada plugin.
            if (AppDomain.CurrentDomain.GetData(SessionKey) is true) return;
            AppDomain.CurrentDomain.SetData(SessionKey, true);

            // Versao se compara como numero (0.5.9 < 0.5.10); ordem de texto poria a 0.5.9 no topo para sempre.
            var versions = updates.Values
                .Select(text => Version.TryParse(text.TrimStart('v', 'V'), out var parsed) ? parsed : null)
                .Where(parsed => parsed is not null)
                .OrderBy(parsed => parsed)
                .ToList();
            var newest = versions.Count > 0 ? versions[^1]!.ToString(3) : updates.Values.FirstOrDefault() ?? "?";
            var installed = typeof(UpdateBanner).Assembly.GetName().Version?.ToString(3) ?? "instalada";
            var list = string.Join("\n", updates
                .OrderBy(p => p.Key, StringComparer.CurrentCultureIgnoreCase)
                .Select(p => $"{p.Key}: {p.Value}"));

            var dialog = new TaskDialog("Gestão BIM — nova versão")
            {
                MainIcon = TaskDialogIcon.TaskDialogIconWarning,
                MainInstruction = $"Nova versão do Gestão BIM disponível: {newest}",
                MainContent =
                    $"Você está na {installed}. O instalador único atualiza os cinco plugins (Revit 2025, 2026 e 2027) "
                    + "e mantém o catálogo e as famílias já baixadas.\n\n"
                    + "Feche o Revit e execute o instalador baixado: ele recusa instalar com o Revit aberto.\n\n"
                    + "Plugins com versão nova:\n" + list,
                FooterText = "O aviso aparece uma vez por sessão do Revit. O botão \"Sobre\" continua mostrando o estado de cada plugin.",
                CommonButtons = TaskDialogCommonButtons.Close,
                DefaultButton = TaskDialogResult.Close,
            };
            dialog.AddCommandLink(TaskDialogCommandLinkId.CommandLink1, "Baixar o instalador agora (abre o navegador)");
            dialog.AddCommandLink(TaskDialogCommandLinkId.CommandLink2, "Agora não");
            if (dialog.Show() != TaskDialogResult.CommandLink1) return;
            Process.Start(new ProcessStartInfo(ReleasesUrl) { UseShellExecute = true });
        }
        catch (Exception)
        {
            // Sem interface (ou sem navegador): o botao "Sobre" continua funcionando como antes.
        }
    }
}