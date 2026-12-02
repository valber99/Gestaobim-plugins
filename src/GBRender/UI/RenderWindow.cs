using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Gestaobim.Ai;
using Gestaobim.Ai.Higgsfield;
using Gestaobim.Ai.Revit;
using Gestaobim.Render.Core;
using Gestaobim.Render.Revit;

namespace Gestaobim.Render.UI;

/// <summary>
/// Janela do GB Render: selecao rapida de provedor/modelo e configuracoes a esquerda, preview interativo com troca de
/// camadas a direita, cancelamento seguro ao fechar, geracao de camadas (sem IA), render com IA e edicao localizada.
/// </summary>
public static class RenderWindow
{
    public const string Title = "GB Render";

    private const string AutoModelLabel = "(automático)";
    private const string ProviderGatewayLabel = "Gateway local (Contas OAuth)";
    private const string ProviderOpenAiLabel = "OpenAI API direta (Chave API)";
    private const string ProviderHiggsfieldLabel = "Higgsfield (MCP)";
    private const string EditPlaceholder = "Ex.: trocar o revestimento por madeira ripada clara";

    /// <summary>Ids de elementos de vinculo chegam deslocados em 10^10 e nao existem no documento hospedeiro.</summary>
    private const long LinkOffset = 10_000_000_000L;

    private static Window? _open;
    private static string _openKey = "";

    public static void Show(ExtractedScene scene, string projectName, Autodesk.Revit.UI.UIDocument uiDoc)
    {
        // Instancia unica: clicar de novo no botao nao abre uma segunda janela.
        var key = projectName + "|" + scene.ViewName;
        if (_open is { IsLoaded: true })
        {
            // Mesma vista: so traz para a frente. Outra vista ou projeto: fecha e abre de novo.
            if (_openKey == key) { _open.Activate(); return; }
            try { _open.Close(); } catch { }
        }

        var settings = AiSettings.Load();
        // Nao e "using": a janela agora e modeless e o CTS vive ate ela fechar (o Closed descarta).
        var windowCts = new CancellationTokenSource();
        var closed = false;
        var gatewayModelInfos = new List<ModelInfo>();
        var gatewayModelIds = new List<string>();
        var openAiLiveModels = new List<string>(AiSettings.KnownOpenAiImageModels);
        var higgsfieldModels = new List<string>(HiggsfieldClient.KnownImageModels);
        var suppressModelEvents = false;

        // ---- Coluna esquerda: controles em cards
        var leftStack = new StackPanel { Margin = new Thickness(14, 12, 10, 12) };

        foreach (var warning in scene.Warnings)
        {
            leftStack.Children.Add(new Border
            {
                Background = AiUi.WarnBg,
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(10, 6, 10, 6),
                Margin = new Thickness(0, 0, 0, 8),
                Child = new TextBlock { Text = warning, FontSize = 11.5, Foreground = AiUi.WarnFg, TextWrapping = TextWrapping.Wrap },
            });
        }

        // Card 1: Configuracao do render
        var cfgPanel = new StackPanel();

        // -- Secao de Provedor e Modelo direto na janela do Render
        var aiRow1 = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        var provLbl = new TextBlock { Text = "Provedor:", VerticalAlignment = VerticalAlignment.Center, Foreground = AiUi.TitleFg, Width = 66 };
        var configButton = AiUi.SecondaryButton("Configurar IA…");
        configButton.Padding = new Thickness(10, 4, 10, 4);
        configButton.Margin = new Thickness(6, 0, 0, 0);
        var refreshModelsButton = AiUi.SecondaryButton("↻");
        refreshModelsButton.Padding = new Thickness(8, 4, 8, 4);
        refreshModelsButton.Margin = new Thickness(6, 0, 0, 0);
        refreshModelsButton.ToolTip = "Recarregar lista de modelos disponíveis nas contas e chaves configuradas";
        var providerBox = new ComboBox { Padding = new Thickness(6, 4, 6, 4) };
        providerBox.Items.Add(ProviderGatewayLabel);
        providerBox.Items.Add(ProviderOpenAiLabel);
        providerBox.Items.Add(ProviderHiggsfieldLabel);
        providerBox.SelectedIndex = settings.UsesHiggsfield ? 2 : settings.UsesOpenAiDirect ? 1 : 0;
        DockPanel.SetDock(provLbl, Dock.Left);
        DockPanel.SetDock(configButton, Dock.Right);
        DockPanel.SetDock(refreshModelsButton, Dock.Right);
        aiRow1.Children.Add(provLbl);
        aiRow1.Children.Add(configButton);
        aiRow1.Children.Add(refreshModelsButton);
        aiRow1.Children.Add(providerBox);
        cfgPanel.Children.Add(aiRow1);

        var aiRow2 = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
        var modelLbl = new TextBlock { Text = "Modelo:", VerticalAlignment = VerticalAlignment.Center, Foreground = AiUi.TitleFg, Width = 66 };
        var modelBox = new ComboBox { IsEditable = true, Padding = new Thickness(6, 4, 6, 4) };
        DockPanel.SetDock(modelLbl, Dock.Left);
        aiRow2.Children.Add(modelLbl);
        aiRow2.Children.Add(modelBox);
        cfgPanel.Children.Add(aiRow2);

        var modelWarn = new TextBlock
        {
            Foreground = AiUi.WarnFg,
            Background = AiUi.WarnBg,
            Padding = new Thickness(8, 5, 8, 5),
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed,
            Margin = new Thickness(0, 2, 0, 6),
        };
        cfgPanel.Children.Add(modelWarn);

        var aiStatusHint = new TextBlock
        {
            Foreground = AiUi.MutedFg,
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 8),
        };
        cfgPanel.Children.Add(aiStatusHint);

        // -- Qualidade e proporcao
        var topRow = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        var qualLbl = new TextBlock { Text = "Qualidade:", VerticalAlignment = VerticalAlignment.Center, Foreground = AiUi.TitleFg, Width = 66 };
        var quality = new ComboBox { SelectedIndex = 1, Width = 155, Padding = new Thickness(6, 4, 6, 4) };
        quality.Items.Add("Rascunho (1K)");
        quality.Items.Add("Padrão (2K)");
        quality.Items.Add("Alta (4K)");
        var ratioText = new TextBlock
        {
            Text = $"Proporção {RenderJob.SupportedAspectRatio(scene.Camera.Aspect)}",
            Foreground = AiUi.MutedFg,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right,
            ToolTip = $"Enquadramento lido da vista, ajustado à proporção que o modelo de imagem aceita ({scene.Scene.TriangleCount:N0} triângulos de {scene.Scene.Elements.Count:N0} elementos).",
        };
        DockPanel.SetDock(qualLbl, Dock.Left);
        DockPanel.SetDock(quality, Dock.Left);
        topRow.Children.Add(qualLbl);
        topRow.Children.Add(quality);
        topRow.Children.Add(ratioText);
        cfgPanel.Children.Add(topRow);

        cfgPanel.Children.Add(new TextBlock { Text = "Pedido do render", Foreground = AiUi.TitleFg, FontSize = 12.5, Margin = new Thickness(0, 0, 0, 3) });
        var prompt = new TextBox
        {
            Text = "Render fotorrealista editorial, luz natural rasante.",
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            Height = 52,
            Padding = new Thickness(6),
            BorderBrush = AiUi.SecondaryBorder,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        cfgPanel.Children.Add(prompt);

        cfgPanel.Children.Add(new TextBlock { Text = "Fundo (céu e entorno)", Foreground = AiUi.TitleFg, FontSize = 12.5, Margin = new Thickness(0, 7, 0, 3) });
        var environment = new TextBox
        {
            Text = "",
            Padding = new Thickness(6, 4, 6, 4),
            BorderBrush = AiUi.SecondaryBorder,
            ToolTip = "Ex.: fim de tarde tropical, vegetação costeira difusa, luz quente 3800K",
        };
        cfgPanel.Children.Add(environment);

        var replaceBackground = new CheckBox
        {
            Content = new TextBlock { Text = "Trocar o céu e o entorno visto pelas janelas (o resto da cena não muda)", TextWrapping = TextWrapping.Wrap },
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            IsChecked = true,
            Margin = new Thickness(0, 7, 0, 0),
            Foreground = AiUi.TitleFg,
        };
        var strip = new CheckBox
        {
            Content = new TextBlock { Text = "Não enviar fabricante e modelo das famílias", TextWrapping = TextWrapping.Wrap },
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            IsChecked = settings.StripManufacturers,
            Margin = new Thickness(0, 4, 0, 0),
            Foreground = AiUi.TitleFg,
        };
        cfgPanel.Children.Add(replaceBackground);
        cfgPanel.Children.Add(strip);

        cfgPanel.Children.Add(new TextBlock { Text = "Pasta de saída", Foreground = AiUi.TitleFg, FontSize = 12.5, Margin = new Thickness(0, 8, 0, 3) });
        var folder = new TextBox
        {
            Text = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "GestaoBIM", "Render", Sanitize($"{projectName}-{scene.ViewName}-{DateTime.Now:yyyyMMdd-HHmm}")),
            Padding = new Thickness(6, 4, 6, 4),
            BorderBrush = AiUi.SecondaryBorder,
        };
        folder.ToolTip = folder.Text;
        folder.TextChanged += (_, _) => folder.ToolTip = folder.Text;
        var browse = AiUi.SecondaryButton("Procurar…");
        browse.Margin = new Thickness(6, 0, 0, 0);
        var folderRow = new DockPanel();
        DockPanel.SetDock(browse, Dock.Right);
        folderRow.Children.Add(browse);
        folderRow.Children.Add(folder);
        cfgPanel.Children.Add(folderRow);

        var renderButton = AiUi.PrimaryButton("Gerar render com IA", isDefault: true);
        renderButton.Margin = new Thickness(0, 0, 8, 4);
        var layersButton = AiUi.SecondaryButton("Só as camadas (sem IA)");
        layersButton.ToolTip = "Grava clay, color-ID, profundidade, fundo e o manifesto BIM na pasta, sem chamar a IA. Serve para conferir o enquadramento e para retocar em outro programa.";
        layersButton.Margin = new Thickness(0, 0, 0, 4);
        var actions = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
        actions.Children.Add(renderButton);
        actions.Children.Add(layersButton);
        cfgPanel.Children.Add(actions);

        var (statusBox, statusText, statusBar) = AiUi.StatusBanner();
        cfgPanel.Children.Add(statusBox);

        leftStack.Children.Add(AiUi.Card("Configuração do render", cfgPanel));

        // Card 2: Edicao localizada
        var editPanel = new StackPanel();
        var objects = new ComboBox { IsEnabled = false, Padding = new Thickness(6, 4, 6, 4) };
        var showButton = AiUi.SecondaryButton("Mostrar no 3D");
        showButton.IsEnabled = false;
        showButton.Margin = new Thickness(6, 0, 0, 0);
        showButton.ToolTip = "Seleciona e enquadra estes elementos na vista 3D do Revit, sem sair do GB Render.";
        var objectRow = new DockPanel();
        DockPanel.SetDock(showButton, Dock.Right);
        objectRow.Children.Add(showButton);
        objectRow.Children.Add(objects);

        var instruction = new TextBox
        {
            Padding = new Thickness(6, 4, 6, 4),
            BorderBrush = AiUi.SecondaryBorder,
            IsEnabled = false,
            Margin = new Thickness(0, 6, 0, 0),
            Text = EditPlaceholder,
            Foreground = AiUi.MutedFg,
            ToolTip = "Descreva só o que muda nesse objeto: o resto da imagem fica protegido pela máscara.",
        };
        var placeholderOn = true;
        instruction.GotFocus += (_, _) =>
        {
            if (!placeholderOn) return;
            placeholderOn = false;
            instruction.Text = "";
            instruction.Foreground = AiUi.TitleFg;
        };
        instruction.LostFocus += (_, _) =>
        {
            if (placeholderOn || !string.IsNullOrWhiteSpace(instruction.Text)) return;
            placeholderOn = true;
            instruction.Text = EditPlaceholder;
            instruction.Foreground = AiUi.MutedFg;
        };
        string InstructionText() => placeholderOn ? "" : instruction.Text.Trim();
        var editButton = AiUi.SecondaryButton("Editar objeto selecionado");
        editButton.IsEnabled = false;
        editButton.HorizontalAlignment = HorizontalAlignment.Left;
        editButton.Margin = new Thickness(0, 8, 0, 0);
        editPanel.Children.Add(objectRow);
        editPanel.Children.Add(instruction);
        editPanel.Children.Add(editButton);
        editPanel.Children.Add(AiUi.Note("Após gerar camadas ou render, você pode localizar objetos no 3D. A edição por máscara fica disponível após o primeiro render."));
        leftStack.Children.Add(AiUi.Card("Editar um objeto do render", editPanel, new Thickness(0)));

        // ---- Coluna direita: Preview com troca de camadas e metadados
        var layerViewBox = new ComboBox { Width = 148, Padding = new Thickness(6, 3, 6, 3), IsEnabled = false };
        layerViewBox.Items.Add("Render final");
        layerViewBox.Items.Add("Clay (geometria)");
        layerViewBox.Items.Add("Color-ID (objetos)");
        layerViewBox.Items.Add("Profundidade");
        layerViewBox.Items.Add("Fundo (máscara)");
        layerViewBox.SelectedIndex = 0;

        var previewMeta = new TextBlock
        {
            Foreground = AiUi.MutedFg,
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        var previewTopBar = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        var layerLbl = new TextBlock { Text = "Camada:", VerticalAlignment = VerticalAlignment.Center, Foreground = AiUi.TitleFg, FontSize = 12, Margin = new Thickness(0, 0, 6, 0) };
        DockPanel.SetDock(layerLbl, Dock.Left);
        DockPanel.SetDock(layerViewBox, Dock.Left);
        previewTopBar.Children.Add(layerLbl);
        previewTopBar.Children.Add(layerViewBox);
        previewTopBar.Children.Add(previewMeta);

        var previewImage = new Image { Stretch = Stretch.Uniform };
        var previewPlaceholder = new TextBlock
        {
            Text = "A pré-visualização do render\n(ou das camadas extraídas)\naparecerá aqui.",
            Foreground = AiUi.MutedFg,
            TextAlignment = TextAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            FontSize = 13,
        };
        var previewHost = new Grid { MinHeight = 360, Background = AiUi.WindowBg };
        previewHost.Children.Add(previewPlaceholder);
        previewHost.Children.Add(previewImage);

        var openImage = AiUi.SecondaryButton("Abrir imagem");
        openImage.IsEnabled = false;
        openImage.Margin = new Thickness(0, 0, 8, 0);
        var openFolder = AiUi.SecondaryButton("Abrir pasta");
        openFolder.Margin = new Thickness(0, 0, 12, 0);
        var highlightToggle = new CheckBox
        {
            Content = "Destacar objeto selecionado",
            IsChecked = true,
            IsEnabled = false,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = AiUi.TitleFg,
            FontSize = 12,
        };
        var previewBtns = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
        var leftPreviewBtns = new StackPanel { Orientation = Orientation.Horizontal };
        leftPreviewBtns.Children.Add(openImage);
        leftPreviewBtns.Children.Add(openFolder);
        DockPanel.SetDock(leftPreviewBtns, Dock.Left);
        DockPanel.SetDock(highlightToggle, Dock.Right);
        previewBtns.Children.Add(leftPreviewBtns);
        previewBtns.Children.Add(highlightToggle);

        var previewStack = new DockPanel();
        DockPanel.SetDock(previewTopBar, Dock.Top);
        DockPanel.SetDock(previewBtns, Dock.Bottom);
        previewStack.Children.Add(previewTopBar);
        previewStack.Children.Add(previewBtns);
        previewStack.Children.Add(new Border
        {
            BorderBrush = AiUi.CardBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Child = previewHost,
        });
        var rightCard = AiUi.Card("Pré-visualização", previewStack, new Thickness(6, 12, 14, 12));

        // Grid 2 colunas
        var bodyGrid = new Grid();
        bodyGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(492), MinWidth = 450 });
        bodyGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 340 });
        var leftScroll = new ScrollViewer
        {
            Content = leftStack,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };
        Grid.SetColumn(leftScroll, 0);
        Grid.SetColumn(rightCard, 1);
        bodyGrid.Children.Add(leftScroll);
        bodyGrid.Children.Add(rightCard);

        // Rodape
        var cancelButton = AiUi.SecondaryButton("Cancelar");
        cancelButton.Width = 100;
        cancelButton.IsEnabled = false;
        cancelButton.Margin = new Thickness(0, 0, 8, 0);
        cancelButton.ToolTip = "Interrompe o render em andamento e mantém a janela aberta.";
        var close = AiUi.SecondaryButton("Fechar");
        close.Width = 96;
        var footerButtons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        footerButtons.Children.Add(cancelButton);
        footerButtons.Children.Add(close);
        var footer = new Border
        {
            Background = Brushes.White,
            BorderBrush = AiUi.CardBorder,
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(16, 10, 16, 10),
            Child = footerButtons,
        };

        var subtitle = $"{projectName}  ·  vista {scene.ViewName}  ·  {scene.Scene.Elements.Count:N0} elementos";
        var header = AiUi.Header("GB Render — Render com IA", subtitle);

        var mainDock = new DockPanel { Background = AiUi.WindowBg };
        DockPanel.SetDock(header, Dock.Top);
        DockPanel.SetDock(footer, Dock.Bottom);
        mainDock.Children.Add(header);
        mainDock.Children.Add(footer);
        mainDock.Children.Add(bodyGrid);

        var window = new Window
        {
            Title = $"GB Render — {projectName}",
            Content = mainDock,
            Width = 1220,
            Height = 820,
            MinWidth = 940,
            MinHeight = 600,
            ResizeMode = ResizeMode.CanResizeWithGrip,
            ShowInTaskbar = true,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            FontFamily = new FontFamily("Segoe UI"),
            FontSize = 13,
            Background = AiUi.WindowBg,
        };
        Dialogs.Attach(window);

        RenderPasses? passes = null;
        RenderQuality? passesQuality = null;
        GeneratedRender? lastRender = null;
        string? previewPath = null;
        byte[]? previewBytes = null;
        var busy = false;

        CancellationTokenSource? runCts = null;
        var userCancelled = false;

        bool IsOpenAiDirectSelected() => providerBox.SelectedIndex == 1;
        bool IsHiggsfieldSelected() => providerBox.SelectedIndex == 2;
        string SelectedProviderValue() => IsHiggsfieldSelected() ? "higgsfield" : IsOpenAiDirectSelected() ? "openai" : "";
        string SelectedModelValue()
        {
            var text = modelBox.Text.Trim();
            return text == AutoModelLabel ? "" : text;
        }
        string? ActiveTargetModelForAspect()
        {
            var chosen = SelectedModelValue();
            if (chosen.Length > 0) return chosen;
            return IsOpenAiDirectSelected() ? "gpt-image-2" : null;
        }
        void UpdateRatioDisplay()
        {
            ratioText.Text = $"Proporção {RenderJob.SupportedAspectRatio(scene.Camera.Aspect, ActiveTargetModelForAspect())}";
        }

        void UpdateModelWarning()
        {
            if (IsHiggsfieldSelected())
            {
                if (!HiggsfieldAuth.IsConnected)
                {
                    modelWarn.Text = "Atenção: nenhuma conta Higgsfield conectada. Clique em \"Configurar IA…\" para conectar ou mude o provedor acima.";
                    modelWarn.Visibility = Visibility.Visible;
                }
                else
                {
                    modelWarn.Visibility = Visibility.Collapsed;
                }
                return;
            }
            if (IsOpenAiDirectSelected())
            {
                if (!settings.HasKey("codex"))
                {
                    modelWarn.Text = "Atenção: nenhuma chave de API da OpenAI configurada. Abra \"Configurar IA…\" > \"Contas e APIs\" ou troque o provedor acima.";
                    modelWarn.Visibility = Visibility.Visible;
                    return;
                }
                var chosenOa = SelectedModelValue();
                if (chosenOa.Length > 0 && chosenOa.StartsWith("dall-e-3", StringComparison.OrdinalIgnoreCase))
                {
                    modelWarn.Text = "Atenção: dall-e-3 não aceita as camadas do Revit. Escolha gpt-image-2 ou gpt-image-1.";
                    modelWarn.Visibility = Visibility.Visible;
                    return;
                }
                modelWarn.Visibility = Visibility.Collapsed;
                return;
            }
            var chosen = SelectedModelValue();
            if (chosen.Length == 0)
            {
                if (gatewayModelIds.Count > 0 && !gatewayModelIds.Any(AiUi.LooksLikeImageModel))
                {
                    modelWarn.Text = "Atenção: nenhum modelo de imagem apareceu nas contas do gateway. Conecte Antigravity/Gemini ou troque o provedor para OpenAI API direta / Higgsfield.";
                    modelWarn.Visibility = Visibility.Visible;
                }
                else
                {
                    modelWarn.Visibility = Visibility.Collapsed;
                }
                return;
            }
            if (chosen.StartsWith("gpt-image", StringComparison.OrdinalIgnoreCase) && settings.HasKey("codex"))
            {
                modelWarn.Text = $"Dica: para \"{chosen}\" com a sua chave OpenAI, troque o Provedor acima para \"OpenAI API direta (Chave API)\" (o Gateway OAuth/Codex costuma recusar gpt-image com 503).";
                modelWarn.Visibility = Visibility.Visible;
                return;
            }
            var warning = AiSettings.ImageModelWarning(chosen, gatewayModelIds.Count > 0 ? gatewayModelIds : null, hasOpenAiKey: false);
            if (warning is not null)
            {
                modelWarn.Text = "Atenção: " + warning;
                modelWarn.Visibility = Visibility.Visible;
            }
            else
            {
                modelWarn.Visibility = Visibility.Collapsed;
            }
        }

        void RefreshModelDropdown(string? preferredModel = null)
        {
            suppressModelEvents = true;
            try
            {
                modelBox.Items.Clear();
                modelBox.Items.Add(AutoModelLabel);
                if (IsHiggsfieldSelected())
                {
                    foreach (var m in higgsfieldModels) modelBox.Items.Add(m);
                    var desired = preferredModel ?? settings.HiggsfieldModel;
                    modelBox.Text = string.IsNullOrWhiteSpace(desired) ? AutoModelLabel : desired;
                    var session = HiggsfieldAuth.Current;
                    aiStatusHint.Text = session is { HasTokens: true }
                        ? $"Higgsfield conectada ({session.Label}) · {higgsfieldModels.Count} modelos disponíveis"
                        : "Higgsfield não conectada · abra \"Configurar IA…\" para fazer login";
                }
                else if (IsOpenAiDirectSelected())
                {
                    foreach (var m in openAiLiveModels) modelBox.Items.Add(m);
                    var desired = preferredModel ?? settings.OpenAiImageModel;
                    modelBox.Text = string.IsNullOrWhiteSpace(desired) ? AutoModelLabel : desired;
                    aiStatusHint.Text = settings.HasKey("codex")
                        ? $"OpenAI API direta (api.openai.com) · ● chave configurada ({openAiLiveModels.Count} modelo(s))"
                        : "OpenAI API direta · chave não configurada (abra \"Configurar IA…\")";
                }
                else
                {
                    var imgModels = gatewayModelIds
                        .Where(AiUi.LooksLikeImageModel)
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .OrderByDescending(m => m.Contains("gemini", StringComparison.OrdinalIgnoreCase))
                        .ThenByDescending(m => !AiSettings.IsTextToImageOnly(m))
                        .ThenByDescending(m => m.Contains("pro", StringComparison.OrdinalIgnoreCase))
                        .ThenBy(m => m, StringComparer.OrdinalIgnoreCase)
                        .ToList();
                    foreach (var m in imgModels) modelBox.Items.Add(m);
                    var desired = preferredModel ?? settings.ImageModel;
                    modelBox.Text = string.IsNullOrWhiteSpace(desired) ? AutoModelLabel : desired;
                    var oauthCount = OAuthLogin.ConnectedAccounts().Count;
                    var keyNames = settings.ProviderKeys().Select(k => AiSettings.ProviderDisplayName(k.Provider)).ToList();
                    var sourceSummary = new List<string>();
                    if (oauthCount > 0) sourceSummary.Add($"{oauthCount} conta(s) OAuth");
                    if (keyNames.Count > 0) sourceSummary.Add($"APIs: {string.Join(", ", keyNames)}");
                    aiStatusHint.Text = gatewayModelIds.Count > 0
                        ? $"Gateway pronto · {imgModels.Count} modelo(s) de imagem ({string.Join(" · ", sourceSummary)})"
                        : sourceSummary.Count > 0
                            ? $"Contas/chaves configuradas ({string.Join(" · ", sourceSummary)}) · clique em ↻ para listar modelos"
                            : "Nenhuma conta ou chave configurada no gateway · clique em \"Configurar IA…\"";
                }
            }
            finally
            {
                suppressModelEvents = false;
            }
            UpdateRatioDisplay();
            UpdateModelWarning();
        }

        void PersistSelectedAiChoice()
        {
            if (suppressModelEvents) return;
            settings.ImageProvider = SelectedProviderValue();
            var chosen = SelectedModelValue();
            if (IsHiggsfieldSelected()) settings.HiggsfieldModel = chosen;
            else if (IsOpenAiDirectSelected()) settings.OpenAiImageModel = chosen;
            else settings.ImageModel = chosen;
            try { settings.Save(); } catch { }
        }

        async Task LoadAvailableModelsAsync(bool showFeedback = false)
        {
            if (closed) return;
            refreshModelsButton.IsEnabled = false;
            if (showFeedback)
                AiUi.SetStatus(statusBox, statusText, statusBar, "Atualizando lista de modelos disponíveis…", StatusKind.Info, busy: true);
            else
                aiStatusHint.Text = "Consultando modelos disponíveis nas contas e chaves…";
            try
            {
                settings = AiSettings.Load();
                if (OAuthLogin.ConnectedAccounts().Count > 0 || settings.ProviderKeys().Count > 0)
                {
                    var endpoint = await GatewayHost.EnsureStartedAsync(settings.ProviderKeys(), windowCts.Token);
                    using var client = new AiClient(endpoint);
                    var infos = await client.ListModelInfosAsync(windowCts.Token);
                    if (closed) return;
                    gatewayModelInfos.Clear();
                    gatewayModelInfos.AddRange(infos);
                    gatewayModelIds.Clear();
                    gatewayModelIds.AddRange(infos.Select(m => m.Id).Distinct(StringComparer.OrdinalIgnoreCase));
                }
                else
                {
                    gatewayModelInfos.Clear();
                    gatewayModelIds.Clear();
                }
                if (closed) return;
                RefreshModelDropdown(SelectedModelValue());

                if (settings.Keys.TryGetValue("codex", out var openAiKey) && !string.IsNullOrWhiteSpace(openAiKey))
                {
                    try
                    {
                        using var oaClient = new AiClient("https://api.openai.com", openAiKey.Trim(), TimeSpan.FromSeconds(15), sendGoogleKeyHeader: false);
                        var oaModels = (await oaClient.ListModelsAsync(windowCts.Token))
                            .Where(AiClient.IsOpenAiImageModel)
                            .OrderByDescending(m => m.StartsWith("gpt-image-2", StringComparison.OrdinalIgnoreCase))
                            .ThenByDescending(m => m.StartsWith("gpt-image", StringComparison.OrdinalIgnoreCase))
                            .ThenBy(m => m, StringComparer.OrdinalIgnoreCase)
                            .ToList();
                        if (!closed && oaModels.Count > 0)
                        {
                            openAiLiveModels.Clear();
                            openAiLiveModels.AddRange(oaModels);
                            RefreshModelDropdown(SelectedModelValue());
                        }
                    }
                    catch (OperationCanceledException) { return; }
                    catch { /* mantem lista conhecida */ }
                }

                if (HiggsfieldAuth.IsConnected)
                {
                    try
                    {
                        using var hf = HiggsfieldClient.Create(typeof(RenderWindow).Assembly.GetName().Version?.ToString() ?? "1.0");
                        var hfList = await hf.ImageModelsAsync(windowCts.Token);
                        if (!closed && hfList.Count > 0)
                        {
                            higgsfieldModels.Clear();
                            higgsfieldModels.AddRange(hfList);
                        }
                    }
                    catch (OperationCanceledException) { return; }
                    catch { /* mantem lista conhecida da Higgsfield */ }
                }
                if (closed) return;
                RefreshModelDropdown(SelectedModelValue());
                if (showFeedback)
                {
                    var imgCount = IsHiggsfieldSelected()
                        ? higgsfieldModels.Count
                        : IsOpenAiDirectSelected()
                            ? AiSettings.KnownOpenAiImageModels.Count
                            : gatewayModelIds.Count(AiUi.LooksLikeImageModel);
                    var provName = IsHiggsfieldSelected() ? "Higgsfield" : IsOpenAiDirectSelected() ? "OpenAI API direta" : "Gateway local";
                    AiUi.SetStatus(statusBox, statusText, statusBar,
                        $"Modelos atualizados: {imgCount} modelo(s) de imagem disponíveis em {provName}.",
                        imgCount > 0 ? StatusKind.Ok : StatusKind.Warn);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception error)
            {
                if (!closed)
                {
                    RefreshModelDropdown(SelectedModelValue());
                    if (showFeedback)
                        AiUi.SetStatus(statusBox, statusText, statusBar, AiClient.DescribeError(error), StatusKind.Error);
                    else
                        aiStatusHint.Text = "Não foi possível consultar o gateway agora (clique em ↻ ou Configurar IA…).";
                }
            }
            finally
            {
                if (!closed) refreshModelsButton.IsEnabled = !busy;
            }
        }

        RefreshModelDropdown();

        providerBox.SelectionChanged += (_, _) =>
        {
            if (suppressModelEvents) return;
            RefreshModelDropdown();
            PersistSelectedAiChoice();
        };
        modelBox.SelectionChanged += (_, _) =>
        {
            if (suppressModelEvents) return;
            window.Dispatcher.BeginInvoke(new Action(() =>
            {
                if (closed) return;
                UpdateRatioDisplay();
                UpdateModelWarning();
                PersistSelectedAiChoice();
            }));
        };
        modelBox.LostFocus += (_, _) =>
        {
            UpdateModelWarning();
            PersistSelectedAiChoice();
        };
        modelBox.AddHandler(System.Windows.Controls.Primitives.TextBoxBase.TextChangedEvent, new TextChangedEventHandler((_, _) =>
        {
            if (!suppressModelEvents) UpdateModelWarning();
        }));
        refreshModelsButton.Click += async (_, _) =>
        {
            if (!busy && !closed) await LoadAvailableModelsAsync(showFeedback: true);
        };

        window.Loaded += async (_, _) => await LoadAvailableModelsAsync(showFeedback: false);

        window.Closing += (_, _) =>
        {
            closed = true;
            try { windowCts.Cancel(); } catch { }
        };
        window.Closed += (_, _) =>
        {
            closed = true;
            try { windowCts.Cancel(); } catch { }
            try { windowCts.Dispose(); } catch { }
            if (ReferenceEquals(_open, window)) _open = null;
        };

        browse.Click += (_, _) =>
        {
            if (Dialogs.PickFolder(Path.GetDirectoryName(folder.Text), "Pasta onde ficam as camadas e os renders") is { } chosen) folder.Text = chosen;
        };

        configButton.Click += async (_, _) =>
        {
            AiSettingsWindow.ShowDialog();
            settings = AiSettings.Load();
            strip.IsChecked = settings.StripManufacturers;
            suppressModelEvents = true;
            providerBox.SelectedIndex = settings.UsesHiggsfield ? 2 : settings.UsesOpenAiDirect ? 1 : 0;
            suppressModelEvents = false;
            RefreshModelDropdown();
            await LoadAvailableModelsAsync(showFeedback: false);
        };

        CancellationToken StartRun()
        {
            try { runCts?.Dispose(); } catch { }
            runCts = CancellationTokenSource.CreateLinkedTokenSource(windowCts.Token);
            userCancelled = false;
            return runCts.Token;
        }

        void EndRun()
        {
            try { runCts?.Dispose(); } catch { }
            runCts = null;
        }

        RenderQuality SelectedQuality() => quality.SelectedIndex switch { 0 => RenderQuality.OneK, 2 => RenderQuality.FourK, _ => RenderQuality.TwoK };

        ManifestOptions Options() => new()
        {
            UserPrompt = prompt.Text.Trim(),
            TargetEnvironment = environment.Text.Trim(),
            BackgroundMode = replaceBackground.IsChecked == true ? "replace_exterior_only" : "keep_background",
            StripManufacturers = strip.IsChecked == true,
            Swatches = scene.Swatches,
        };

        void SetBusy(bool value)
        {
            busy = value;
            layersButton.IsEnabled = renderButton.IsEnabled = configButton.IsEnabled = refreshModelsButton.IsEnabled = !value;
            providerBox.IsEnabled = modelBox.IsEnabled = quality.IsEnabled = !value;
            prompt.IsEnabled = environment.IsEnabled = replaceBackground.IsEnabled = strip.IsEnabled = !value;
            folder.IsEnabled = browse.IsEnabled = !value;
            cancelButton.IsEnabled = value;

            var hasObjects = passes is not null && objects.Items.Count > 0;
            var hasRender = lastRender is not null;
            objects.IsEnabled = !value && hasObjects;
            showButton.IsEnabled = !value && hasObjects;
            highlightToggle.IsEnabled = !value && hasObjects;
            layerViewBox.IsEnabled = !value && (passes is not null || hasRender);
            instruction.IsEnabled = !value && hasRender && hasObjects;
            editButton.IsEnabled = !value && hasRender && hasObjects;
        }

        void ShowRaw(byte[] bytes)
        {
            try
            {
                using var ms = new MemoryStream(bytes);
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.StreamSource = ms;
                bmp.EndInit();
                bmp.Freeze();
                previewImage.Source = bmp;
                previewPlaceholder.Visibility = Visibility.Collapsed;
            }
            catch { }
        }

        List<long> SelectedIds(JsonObject obj) =>
            obj["element_ids"] is JsonArray many
                ? many.Select(n => n!.GetValue<long>()).ToList()
                : [long.Parse(obj["id"]!.ToString().Replace("elem_", ""))];

        /// <summary>Pinta na previa a regiao do objeto escolhido, com a mesma mascara que a IA vai receber na edicao.</summary>
        void ApplyHighlight()
        {
            if (previewBytes is null || closed) return;
            if (passes is null || highlightToggle.IsChecked != true || objects.SelectedItem is not ComboBoxItem { Tag: JsonObject obj })
            {
                ShowRaw(previewBytes);
                return;
            }
            try
            {
                var wanted = SelectedIds(obj).ToHashSet();
                var indexes = new List<int>();
                for (var i = 0; i < passes.Raster.Elements.Count; i++)
                    if (wanted.Contains(passes.Raster.Elements[i].Id)) indexes.Add(i);
                if (indexes.Count == 0) { ShowRaw(previewBytes); return; }
                var render = WpfDecoder.Decode(previewBytes);
                if (render is null) { ShowRaw(previewBytes); return; }
                var mask = Layers.ObjectMask(passes.Raster, indexes);
                ShowRaw(Png.Encode(Overlay.Highlight(render, mask, 47, 111, 237)));
            }
            catch (Exception)
            {
                // Destaque e enfeite: se falhar, a imagem original continua valendo.
                ShowRaw(previewBytes);
            }
        }

        void ShowPreviewBytes(byte[] bytes, string? filePath)
        {
            previewBytes = bytes;
            previewPath = filePath;
            openImage.IsEnabled = !string.IsNullOrEmpty(filePath) && File.Exists(filePath);
            ShowRaw(bytes);
            ApplyHighlight();
        }

        void UpdatePreviewForSelectedLayer()
        {
            if (closed) return;
            var outDir = folder.Text.Trim();
            var currentRender = lastRender;
            var currentPasses = passes;
            if (layerViewBox.SelectedIndex == 0 && currentRender is not null)
            {
                ShowPreviewBytes(currentRender.Bytes, currentRender.ImagePath);
                return;
            }
            if (currentPasses is null) return;
            switch (layerViewBox.SelectedIndex)
            {
                case 0:
                case 1:
                    ShowPreviewBytes(Png.Encode(currentPasses.Layers.Clay), Path.Combine(outDir, RenderBundle.ClayName));
                    break;
                case 2:
                    ShowPreviewBytes(Png.Encode(currentPasses.Layers.ColorId), Path.Combine(outDir, RenderBundle.ColorIdName));
                    break;
                case 3:
                    ShowPreviewBytes(Png.Encode(currentPasses.Layers.Depth), Path.Combine(outDir, RenderBundle.DepthName));
                    break;
                case 4:
                    ShowPreviewBytes(Png.Encode(currentPasses.Layers.Background), Path.Combine(outDir, RenderBundle.BackgroundName));
                    break;
            }
        }

        layerViewBox.SelectionChanged += (_, _) => UpdatePreviewForSelectedLayer();
        highlightToggle.Checked += (_, _) => ApplyHighlight();
        highlightToggle.Unchecked += (_, _) => ApplyHighlight();

        void PostStatus(string message, StatusKind kind)
        {
            try
            {
                window.Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (!closed) AiUi.SetStatus(statusBox, statusText, statusBar, message, kind);
                }));
            }
            catch { }
        }

        /// <summary>Seleciona e enquadra no Revit 3D os elementos do objeto escolhido.</summary>
        void ShowInRevit(List<long> ids, string description)
        {
            var host = ids.Where(id => id < LinkOffset).Distinct().ToList();
            if (host.Count == 0)
            {
                AiUi.SetStatus(statusBox, statusText, statusBar, $"\"{description}\" vem de um modelo vinculado; o Revit não deixa selecionar esse elemento no projeto.", StatusKind.Warn);
                return;
            }
            try
            {
                RevitDispatcher.Post(app =>
                {
                    var live = app.ActiveUIDocument;
                    if (live is null) { PostStatus("Abra o projeto para mostrar o objeto no Revit.", StatusKind.Warn); return; }
                    var elements = new List<Autodesk.Revit.DB.ElementId>();
                    foreach (var id in host)
                    {
                        var elementId = new Autodesk.Revit.DB.ElementId(id);
                        if (live.Document.GetElement(elementId) is not null) elements.Add(elementId);
                    }
                    if (elements.Count == 0)
                    {
                        PostStatus($"\"{description}\" não existe mais no projeto (foi apagado ou a vista mudou).", StatusKind.Warn);
                        return;
                    }
                    live.Selection.SetElementIds(elements);
                    live.ShowElements(elements);
                    PostStatus($"Selecionado no 3D: {description}.", StatusKind.Info);
                });
            }
            catch (Exception error)
            {
                AiUi.SetStatus(statusBox, statusText, statusBar, "Não consegui mostrar no Revit: " + error.Message, StatusKind.Error);
            }
        }

        void ShowSelectedInRevit()
        {
            if (objects.SelectedItem is not ComboBoxItem { Tag: JsonObject obj }) return;
            ShowInRevit(SelectedIds(obj), obj["family_type"]?.ToString() ?? obj["category"]?.ToString() ?? "objeto");
        }

        async Task<RenderPasses> EnsurePasses(CancellationToken token)
        {
            var q = SelectedQuality();
            var options = Options();
            var targetModel = ActiveTargetModelForAspect();
            AiUi.SetStatus(statusBox, statusText, statusBar, "Calculando camadas alinhadas (clay, color-ID, profundidade e fundo)…", StatusKind.Info, busy: true);
            var built = await Task.Run(() => RenderJob.BuildPasses(scene.Scene, scene.Camera, q, scene.Meta, options, targetModel), token);
            passes = built;
            passesQuality = q;

            var previous = (objects.SelectedItem as ComboBoxItem)?.Tag is JsonObject prev ? prev["id"]?.ToString() : null;
            objects.Items.Clear();
            foreach (var o in built.Manifest.Manifest["scene_objects"]!.AsArray().OfType<JsonObject>().OrderByDescending(o => o["coverage"]!.GetValue<double>()))
                objects.Items.Add(new ComboBoxItem { Content = $"{o["family_type"] ?? o["category"]}  ({o["coverage"]!.GetValue<double>():P1} da imagem)", Tag = o });
            if (previous is not null)
                foreach (var item in objects.Items.OfType<ComboBoxItem>())
                    if (item.Tag is JsonObject candidate && candidate["id"]?.ToString() == previous) { objects.SelectedItem = item; break; }
            if (objects.SelectedIndex < 0 && objects.Items.Count > 0) objects.SelectedIndex = 0;
            return built;
        }

        objects.SelectionChanged += (_, _) =>
        {
            ApplyHighlight();
            showButton.IsEnabled = !busy && objects.Items.Count > 0;
        };
        showButton.Click += (_, _) => ShowSelectedInRevit();

        cancelButton.Click += (_, _) =>
        {
            userCancelled = true;
            try { runCts?.Cancel(); } catch { }
            AiUi.SetStatus(statusBox, statusText, statusBar, "Cancelando…", StatusKind.Warn, busy: true);
        };

        close.Click += (_, _) => window.Close();

        layersButton.Click += async (_, _) =>
        {
            if (busy || closed) return;
            SetBusy(true);
            var token = StartRun();
            try
            {
                var built = await EnsurePasses(token);
                var outDir = folder.Text.Trim();
                var zip = await Task.Run(() => RenderJob.WritePasses(built, outDir), token);
                if (closed) return;
                layerViewBox.SelectedIndex = 1;
                ShowPreviewBytes(Png.Encode(built.Layers.Clay), Path.Combine(outDir, RenderBundle.ClayName));
                previewMeta.Text = $"{built.Width}×{built.Height} · {RenderJob.SupportedAspectRatio((double)built.Width / built.Height)} · {built.Manifest.ObjectCount} objetos (sem IA)";
                AiUi.SetStatus(statusBox, statusText, statusBar,
                    $"Camadas gravadas e conferidas ({built.Width}×{built.Height}, {built.Manifest.ObjectCount} objetos). Pacote: {zip}",
                    StatusKind.Ok);
            }
            catch (OperationCanceledException)
            {
                if (!closed) AiUi.SetStatus(statusBox, statusText, statusBar, userCancelled ? "Cancelado." : "A vista demorou demais para ser processada.", StatusKind.Warn);
            }
            catch (Exception error)
            {
                if (!closed) AiUi.SetStatus(statusBox, statusText, statusBar, AiClient.DescribeError(error), StatusKind.Error);
            }
            finally
            {
                EndRun();
                if (!closed) SetBusy(false);
            }
        };

        renderButton.Click += async (_, _) =>
        {
            if (busy || closed) return;
            if (!settings.PrivacyAcknowledged)
            {
                if (MessageBox.Show(window, AiSettingsWindow.PrivacyNote + "\n\nContinuar?", Title, MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
                settings.PrivacyAcknowledged = true;
                settings.Save();
            }
            PersistSelectedAiChoice();
            SetBusy(true);
            var token = StartRun();
            try
            {
                var built = await EnsurePasses(token);
                if (closed) return;
                layerViewBox.SelectedIndex = 1;
                ShowPreviewBytes(Png.Encode(built.Layers.Clay), null);
                previewMeta.Text = $"{built.Width}×{built.Height} · {RenderJob.SupportedAspectRatio((double)built.Width / built.Height)} · gerando…";
                AiUi.SetStatus(statusBox, statusText, statusBar, "Conectando ao provedor de IA…", StatusKind.Info, busy: true);
                using var connection = await AiService.ConnectAsync(token, SelectedProviderValue(), SelectedModelValue());
                if (closed) return;
                var model = connection.ImageModel;
                if (model.Length == 0) throw new AiException("Nenhum modelo de imagem disponível. Clique em \"Configurar IA…\" e conecte uma conta ou chave de API.");
                var aspect = RenderJob.SupportedAspectRatio((double)built.Width / built.Height, model);
                AiUi.SetStatus(statusBox, statusText, statusBar, $"Gerando render com {model} ({aspect})… pode levar alguns minutos.", StatusKind.Info, busy: true);
                var render = await RenderJob.GenerateAsync(connection.Client, model, built, SelectedQuality(), folder.Text.Trim(), token: connection.ClientToken, cancel: token);
                if (closed) return;
                lastRender = render;
                layerViewBox.SelectedIndex = 0;
                ShowPreviewBytes(render.Bytes, render.ImagePath);
                previewMeta.Text = $"{built.Width}×{built.Height} · {aspect} · {model} · {render.Report.DurationSeconds:0} s";
                AiUi.SetStatus(statusBox, statusText, statusBar, $"Render pronto em {render.Report.DurationSeconds:0} s ({model}): {render.ImagePath}", StatusKind.Ok);
            }
            catch (OperationCanceledException)
            {
                if (!closed)
                {
                    previewMeta.Text = passes is not null ? $"{passes.Width}×{passes.Height} · cancelado" : "";
                    AiUi.SetStatus(statusBox, statusText, statusBar, userCancelled ? "Render cancelado. A janela segue aberta." : "O modelo de imagem demorou demais para responder. Tente de novo ou use uma qualidade menor.", StatusKind.Warn);
                }
            }
            catch (Exception error)
            {
                if (!closed)
                {
                    previewMeta.Text = passes is not null ? $"{passes.Width}×{passes.Height} · erro na geração" : "";
                    AiUi.SetStatus(statusBox, statusText, statusBar, AiClient.DescribeError(error), StatusKind.Error);
                }
            }
            finally
            {
                EndRun();
                if (!closed) SetBusy(false);
            }
        };

        editButton.Click += async (_, _) =>
        {
            if (busy || closed || passes is null || lastRender is null || objects.SelectedItem is not ComboBoxItem { Tag: JsonObject chosen }) return;
            var instructionText = InstructionText();
            if (instructionText.Length == 0)
            {
                AiUi.SetStatus(statusBox, statusText, statusBar, "Diga o que mudar no objeto selecionado.", StatusKind.Warn);
                return;
            }
            PersistSelectedAiChoice();
            // Antes de editar, mostra o objeto no 3D: o usuario confere que escolheu o elemento certo.
            ShowSelectedInRevit();
            SetBusy(true);
            var token = StartRun();
            try
            {
                var ids = SelectedIds(chosen);
                var description = chosen["family_type"]?.ToString() ?? chosen["category"]!.ToString();
                AiUi.SetStatus(statusBox, statusText, statusBar, $"Editando {description}…", StatusKind.Info, busy: true);
                using var connection = await AiService.ConnectAsync(token, SelectedProviderValue(), SelectedModelValue());
                if (closed) return;
                var model = connection.ImageModel;
                if (model.Length == 0) throw new AiException("Nenhum modelo de imagem disponível. Clique em \"Configurar IA…\" e conecte uma conta ou chave de API.");
                RawImage? DecodeOnUi(byte[] bytes)
                {
                    if (closed) return null;
                    try { return window.Dispatcher.Invoke(() => WpfDecoder.Decode(bytes)); }
                    catch (Exception) { return null; }
                }
                var edited = await RenderJob.EditAsync(connection.Client, model, passes, lastRender.Bytes, ids, instructionText, description,
                    passesQuality ?? RenderQuality.TwoK, folder.Text.Trim(), DecodeOnUi, token: connection.ClientToken, cancel: token, previousRenderMime: lastRender.Mime);
                if (closed) return;
                lastRender = edited.Render;
                layerViewBox.SelectedIndex = 0;
                ShowPreviewBytes(edited.Render.Bytes, edited.Render.ImagePath);
                previewMeta.Text = $"{passes.Width}×{passes.Height} · {model} · edição em {edited.Render.Report.DurationSeconds:0} s";
                var kind = edited.Check is { Ok: true } ? StatusKind.Ok : StatusKind.Warn;
                AiUi.SetStatus(statusBox, statusText, statusBar,
                    $"Edição pronta ({model}): {edited.Render.ImagePath}" + (edited.Check is { } c ? $" · mudou {c.ChangedInside:P0} do objeto e {c.ChangedOutside:P1} do resto." : ""),
                    kind);
            }
            catch (OperationCanceledException)
            {
                if (!closed) AiUi.SetStatus(statusBox, statusText, statusBar, userCancelled ? "Edição cancelada." : "O modelo de imagem demorou demais para responder. Tente de novo.", StatusKind.Warn);
            }
            catch (Exception error)
            {
                if (!closed) AiUi.SetStatus(statusBox, statusText, statusBar, AiClient.DescribeError(error), StatusKind.Error);
            }
            finally
            {
                EndRun();
                if (!closed) SetBusy(false);
            }
        };

        openImage.Click += (_, _) =>
        {
            try
            {
                if (!string.IsNullOrEmpty(previewPath) && File.Exists(previewPath))
                    Process.Start(new ProcessStartInfo(previewPath) { UseShellExecute = true });
            }
            catch (Exception error) { AiUi.SetStatus(statusBox, statusText, statusBar, error.Message, StatusKind.Error); }
        };

        openFolder.Click += (_, _) =>
        {
            try
            {
                Directory.CreateDirectory(folder.Text.Trim());
                Process.Start(new ProcessStartInfo(folder.Text.Trim()) { UseShellExecute = true });
            }
            catch (Exception error) { AiUi.SetStatus(statusBox, statusText, statusBar, error.Message, StatusKind.Error); }
        };

        _open = window;
        _openKey = key;
        window.Show();
    }

    // Chaves do nome da vista ("{3D}") nao sao proibidas no Windows, mas sujam o caminho; aqui elas saem.
    private static string Sanitize(string name) => string.Concat(name
        .Replace("{", string.Empty)
        .Replace("}", string.Empty)
        .Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c)).Trim();
}

/// <summary>Decodifica PNG, JPEG ou WebP com o WPF para pixels RGB (a conferencia da edicao aceita qualquer formato que o modelo devolver).</summary>
internal static class WpfDecoder
{
    public static RawImage? Decode(byte[] bytes)
    {
        try
        {
            using var stream = new MemoryStream(bytes);
            var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            var frame = new FormatConvertedBitmap(decoder.Frames[0], PixelFormats.Bgra32, null, 0);
            var width = frame.PixelWidth;
            var height = frame.PixelHeight;
            var bgra = new byte[width * height * 4];
            frame.CopyPixels(bgra, width * 4, 0);
            var rgb = new byte[width * height * 3];
            for (var i = 0; i < width * height; i++)
            {
                rgb[i * 3] = bgra[i * 4 + 2];
                rgb[i * 3 + 1] = bgra[i * 4 + 1];
                rgb[i * 3 + 2] = bgra[i * 4];
            }
            return new RawImage(width, height, PngKind.Rgb8, rgb);
        }
        catch (Exception)
        {
            return null;
        }
    }
}
