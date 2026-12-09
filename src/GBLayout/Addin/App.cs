using System.Reflection;
using System.Windows.Media.Imaging;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Gestaobim.Ai.Revit;
using Gestaobim.Layout.Revit;

namespace Gestaobim.Layout.Addin;

/// <summary>Cria o botao "Estudo de Layout" no painel "IA" da aba "Gestão BIM".</summary>
public sealed class App : IExternalApplication
{
    private const string PanelName = AiRibbon.ConfigPanelName;
    private static AiUpdateNotifier? _updates;

    public Result OnStartup(UIControlledApplication application)
    {
        try
        {
            BuildRibbon(application);
        }
        catch (Exception error)
        {
            TaskDialog.Show("GB Layout", $"Não foi possível criar o botão Estudo de Layout.\n\n{error.Message}");
            return Result.Failed;
        }
        return Result.Succeeded;
    }

    public Result OnShutdown(UIControlledApplication application)
    {
        try { Gestaobim.Ai.GatewayHost.Stop(); } catch (Exception) { }
        return Result.Succeeded;
    }

    private static void BuildRibbon(UIControlledApplication application)
    {
        AiRibbon.EnsureTab(application);
        var assembly = Assembly.GetExecutingAssembly().Location;
        _updates = new AiUpdateNotifier("GB Layout", Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 0, 0), Icon, Details);
        Gestaobim.Shared.AboutHub.Register(application, AiRibbon.TabName, "GB Layout", _updates.BuildAboutSection, Icon, assembly, typeof(AboutCommand).FullName!);

        AiRibbon.EnsureConfigButton(application, assembly, Icon);
        var panel = AiRibbon.Panel(application, PanelName);
        panel.AddItem(new PushButtonData("GBLayoutIa", "Estudo de\nLayout", assembly, typeof(LayoutCommand).FullName!)
        {
            ToolTip = "Gera até 4 estudos rápidos de layout com IA e ArchLang a partir do projeto, imagem, PDF ou DWG, permite refinar uma opção via chat e executa a planta aprovada no Revit.",
            LargeImage = Icon("layout"),
            Image = Icon("layout"),
        });
        _updates.Start(application);
    }

    private static string[] Details() =>
    [
        "Motor ArchLang atualizável com 1 clique diretamente na janela do plugin.",
        "Converte móveis existentes em retângulos com as mesmas medidas e aplica no Revit com 1 Ctrl+Z.",
    ];

    internal static BitmapImage Icon(string name)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream($"Icons.{name}.png")
                           ?? throw new InvalidOperationException($"Ícone não encontrado: {name}");
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.StreamSource = stream;
        image.EndInit();
        image.Freeze();
        return image;
    }
}

[Transaction(TransactionMode.Manual)]
public sealed class LayoutCommand : IExternalCommand
{
    public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements) =>
        CommandRunner.Run(commandData, ref message, LayoutFlow.Title, LayoutFlow.Run);
}

[Transaction(TransactionMode.Manual)]
public sealed class AboutCommand : IExternalCommand
{
    public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
    {
        Gestaobim.Shared.AboutHub.ShowAll(App.Icon);
        return Result.Succeeded;
    }
}
