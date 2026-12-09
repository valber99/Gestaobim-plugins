using Autodesk.Revit.UI;
using Gestaobim.Ai.Revit;
using Gestaobim.Layout.UI;

namespace Gestaobim.Layout.Revit;

/// <summary>Mantem uma janela unica (modeless) do GB Layout acoplada ao Revit.</summary>
public static class LayoutFlow
{
    public const string Title = "GB Layout — Estudos Rápidos com ArchLang";
    private static LayoutWindow? _window;

    public static void Run(UIApplication uiApp)
    {
        RevitDispatcher.Ensure();
        if (_window is { IsLoaded: true })
        {
            _window.Activate();
            _window.Focus();
            return;
        }

        _window = new LayoutWindow(uiApp);
        Dialogs.Attach(_window);
        _window.Closed += (_, _) => _window = null;
        _window.Show();
    }
}
