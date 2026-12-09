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

    private const string AutoModelLabel = "Automático (o mais fiel disponível)";
    private const string ProviderGatewayLabel = "Contas conectadas (Gemini e outras)";
    private const string ProviderOpenAiLabel = "OpenAI (chave de API)";
    private const string ProviderHiggsfieldLabel = "Higgsfield";

    /// <summary>Estilos prontos: so luz, clima e acabamento (a geometria vem do Revit).</summary>
    private static readonly (string Label, string Text)[] StylePresets =
    [
        ("Dia claro", "Fotografia de arquitetura em dia ensolarado, céu azul com poucas nuvens, sombras nítidas, materiais realistas, cores naturais."),
        ("Fim de tarde", "Fotografia de arquitetura no fim de tarde, luz dourada rasante, sombras longas e suaves, céu quente."),
        ("Nublado", "Fotografia de arquitetura em dia nublado, luz difusa e uniforme, sem sombras duras, tons neutros."),
        ("Noite", "Fotografia de arquitetura na hora azul, luzes internas acesas e quentes, céu azul profundo, reflexos nos vidros."),
        ("Interior", "Fotografia de interiores, luz natural entrando pelas janelas, iluminação suave e equilibrada, acabamento editorial."),
        ("Maquete", "Maquete física branca fosca, fundo neutro claro, luz de estúdio suave, sombras de contato."),
    ];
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

        // ---- Coluna esquerda: motor de IA, imagem, mais opcoes e edicao; as acoes ficam numa barra fixa embaixo
        var leftStack = new StackPanel { Margin = new Thickness(14, 12, 10, 8) };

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

        static TextBlock FieldLabel(string text, double top = 0) => new()
        {
            Text = text,
            Foreground = AiUi.TitleFg,
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, top, 0, 4),
        };

        // Card 1: motor de IA (provedor e modelo)
        var aiPanel = new StackPanel();
        var providerBox = new ComboBox { Padding = new Thickness(6, 4, 6, 4) };
        providerBox.Items.Add(ProviderGatewayLabel);
        providerBox.Items.Add(ProviderOpenAiLabel);
        providerBox.Items.Add(ProviderHiggsfieldLabel);
        providerBox.SelectedIndex = settings.UsesHiggsfield ? 2 : settings.UsesOpenAiDirect ? 1 : 0;
        var configButton = AiUi.SecondaryButton("Contas e chaves…");
        configButton.Padding = new Thickness(10, 4, 10, 4);
        configButton.Margin = new Thickness(6, 0, 0, 0);
        configButton.ToolTip = "Conectar contas (OAuth), chaves de API e a conta Higgsfield.";
        var providerRow = new DockPanel();
        DockPanel.SetDock(configButton, Dock.Right);
        providerRow.Children.Add(configButton);
        providerRow.Children.Add(providerBox);
        aiPanel.Children.Add(FieldLabel("Provedor"));
        aiPanel.Children.Add(providerRow);

        var modelBox = new ComboBox { Padding = new Thickness(6, 4, 6, 4), MaxDropDownHeight = 380 };
        var refreshModelsButton = AiUi.SecondaryButton("↻");
        refreshModelsButton.Padding = new Thickness(10, 4, 10, 4);
        refreshModelsButton.Margin = new Thickness(6, 0, 0, 0);
        refreshModelsButton.ToolTip = "Recarregar a lista de modelos das contas e chaves configuradas";
        var modelRow = new DockPanel();
        DockPanel.SetDock(refreshModelsButton, Dock.Right);
        modelRow.Children.Add(refreshModelsButton);
        modelRow.Children.Add(modelBox);
        aiPanel.Children.Add(FieldLabel("Modelo", 10));
        aiPanel.Children.Add(modelRow);

        var modelWarn = new TextBlock
        {
            Foreground = AiUi.WarnFg,
            Background = AiUi.WarnBg,
            Padding = new Thickness(8, 5, 8, 5),
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed,
            Margin = new Thickness(0, 6, 0, 0),
        };
        aiPanel.Children.Add(modelWarn);

        var aiStatusHint = new TextBlock
        {
            Foreground = AiUi.MutedFg,
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 6, 0, 0),
        };
        aiPanel.Children.Add(aiStatusHint);
        leftStack.Children.Add(AiUi.Card("Motor de IA", aiPanel));

        // Card 2: a imagem (fidelidade, qualidade, estilo e fundo)
        var imagePanel = new StackPanel();
        var fidelityBox = new ComboBox { Padding = new Thickness(6, 4, 6, 4), SelectedIndex = -1 };
        fidelityBox.Items.Add("Fiel ao modelo do Revit (recomendado)");
        fidelityBox.Items.Add("Avançado: todas as camadas e o manifesto");
        fidelityBox.SelectedIndex = 0;
        var fidelityNote = AiUi.Note("");
        fidelityNote.Margin = new Thickness(0, 4, 0, 0);
        void UpdateFidelityNote() => fidelityNote.Text = fidelityBox.SelectedIndex == 0
            ? "A IA recebe só a vista com os contornos e a lista de materiais: troca materiais, luz e céu, sem mexer na câmera nem na geometria."
            : "Manda clay, color-ID, profundidade, fundo e o manifesto completo. Dá controle por objeto, mas muitos modelos reinventam a cena.";
        UpdateFidelityNote();
        imagePanel.Children.Add(FieldLabel("Fidelidade"));
        imagePanel.Children.Add(fidelityBox);
        imagePanel.Children.Add(fidelityNote);

        var qualityRow = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
        var qualLbl = new TextBlock { Text = "Qualidade", VerticalAlignment = VerticalAlignment.Center, Foreground = AiUi.TitleFg, FontWeight = FontWeights.SemiBold, FontSize = 12.5, Width = 76 };
        var quality = new ComboBox { SelectedIndex = 1, Width = 150, Padding = new Thickness(6, 4, 6, 4) };
        quality.Items.Add("Rascunho (1K)");
        quality.Items.Add("Padrão (2K)");
        quality.Items.Add("Alta (4K)");
        quality.SelectedIndex = 1;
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
        qualityRow.Children.Add(qualLbl);
        qualityRow.Children.Add(quality);
        qualityRow.Children.Add(ratioText);
        imagePanel.Children.Add(qualityRow);

        imagePanel.Children.Add(FieldLabel("Estilo", 12));
        var prompt = new TextBox
        {
            Text = "Fotografia de arquitetura, luz natural suave, materiais realistas, cores naturais.",
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            Height = 60,
            Padding = new Thickness(6),
            BorderBrush = AiUi.SecondaryBorder,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            ToolTip = "Descreva luz, clima e acabamento. A geometria e a câmera vêm do Revit e não mudam.",
        };
        var presets = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
        var presetButtons = new List<Button>();
        foreach (var (label, text) in StylePresets)
        {
            var b = AiUi.SecondaryButton(label);
            b.Padding = new Thickness(9, 2, 9, 2);
            b.Margin = new Thickness(0, 0, 6, 6);
            b.FontSize = 12;
            b.ToolTip = text;
            b.Click += (_, _) => prompt.Text = text;
            presets.Children.Add(b);
            presetButtons.Add(b);
        }
        imagePanel.Children.Add(presets);
        imagePanel.Children.Add(prompt);

        imagePanel.Children.Add(FieldLabel("Céu e entorno", 12));
        var environment = new TextBox
        {
            Text = "",
            Padding = new Thickness(6, 4, 6, 4),
            BorderBrush = AiUi.SecondaryBorder,
            ToolTip = "Ex.: fim de tarde tropical, vegetação costeira difusa. Vazio = um céu natural que combine com a cena.",
        };
        imagePanel.Children.Add(environment);
        var replaceBackground = new CheckBox
        {
            Content = new TextBlock { Text = "Preencher o céu e o entorno (as áreas vazias da vista)", TextWrapping = TextWrapping.Wrap },
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            IsChecked = true,
            Margin = new Thickness(0, 7, 0, 0),
            Foreground = AiUi.TitleFg,
        };
        imagePanel.Children.Add(replaceBackground);
        var transparentBox = new CheckBox
        {
            Content = new TextBlock { Text = "Fundo transparente (PNG) — só o Nano Banana 3", TextWrapping = TextWrapping.Wrap },
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            IsChecked = false,
            Margin = new Thickness(0, 5, 0, 0),
            Foreground = AiUi.TitleFg,
            ToolTip = "O céu e o entorno saem transparentes: só a edificação, pronta para montar sobre outra foto ou prancha.",
        };
        void SyncBackgroundOptions()
        {
            var transparent = transparentBox.IsChecked == true;
            replaceBackground.IsEnabled = environment.IsEnabled = !transparent && transparentBox.IsEnabled;
        }
        transparentBox.Checked += (_, _) => SyncBackgroundOptions();
        transparentBox.Unchecked += (_, _) => SyncBackgroundOptions();
        imagePanel.Children.Add(transparentBox);
        leftStack.Children.Add(AiUi.Card("Imagem", imagePanel));

        // Mais opcoes (fechado por padrao): privacidade e pasta de saida
        var morePanel = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
        var strip = new CheckBox
        {
            Content = new TextBlock { Text = "Não enviar fabricante e modelo das famílias", TextWrapping = TextWrapping.Wrap },
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            IsChecked = settings.StripManufacturers,
            Foreground = AiUi.TitleFg,
        };
        morePanel.Children.Add(strip);
        morePanel.Children.Add(FieldLabel("Pasta de saída", 10));
        var folder = new TextBox
        {
            Text = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "GestaoBIM", "Render", RenderJob.OutputFolderName(projectName, scene.ViewName, DateTime.Now)),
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
        morePanel.Children.Add(folderRow);
        var more = new Expander
        {
            Header = new TextBlock { Text = "Mais opções (privacidade e pasta de saída)", Foreground = AiUi.TitleFg, FontWeight = FontWeights.SemiBold, FontSize = 12.5 },
            Content = morePanel,
            IsExpanded = false,
        };
        leftStack.Children.Add(AiUi.Card(null, more));

        // Card 3: Edicao localizada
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
        var colorBox = new TextBox
        {
            Padding = new Thickness(6, 4, 6, 4),
            BorderBrush = AiUi.SecondaryBorder,
            IsEnabled = false,
            Width = 96,
            MaxLength = 7,
            ToolTip = "Opcional: código da cor (ex.: #C8A27A). O Nano Banana 3 aplica exatamente essa cor no objeto.",
        };
        var colorSwatch = new Border { Width = 22, Height = 22, Margin = new Thickness(6, 0, 0, 0), BorderBrush = AiUi.SecondaryBorder, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(3) };
        colorBox.TextChanged += (_, _) =>
        {
            var hex = RenderPrompt.NormalizeHex(colorBox.Text);
            try { colorSwatch.Background = hex is null ? Brushes.Transparent : (Brush)new BrushConverter().ConvertFromString(hex)!; }
            catch { colorSwatch.Background = Brushes.Transparent; }
        };
        var colorRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0) };
        colorRow.Children.Add(new TextBlock { Text = "Cor exata (hex, opcional)", VerticalAlignment = VerticalAlignment.Center, Foreground = AiUi.TitleFg, FontSize = 12, Margin = new Thickness(0, 0, 8, 0) });
        colorRow.Children.Add(colorBox);
        colorRow.Children.Add(colorSwatch);
        editPanel.Children.Add(objectRow);
        editPanel.Children.Add(instruction);
        editPanel.Children.Add(colorRow);
        editPanel.Children.Add(editButton);
        var editHint = AiUi.Note("Disponível depois do primeiro render: escolha o objeto, diga o que muda e só a área dele é refeita.");
        editPanel.Children.Add(editHint);
        leftStack.Children.Add(AiUi.Card("Editar um objeto do render", editPanel, new Thickness(0)));

        // Barra de acoes fixa (nao rola com os cartoes)
        var renderButton = AiUi.PrimaryButton("Gerar render com IA", isDefault: true);
        renderButton.Padding = new Thickness(16, 8, 16, 8);
        renderButton.FontSize = 14;
        var layersButton = AiUi.SecondaryButton("Só as camadas");
        layersButton.ToolTip = "Grava o guia, clay, color-ID, profundidade, fundo e o manifesto BIM na pasta, sem chamar a IA. Serve para conferir o enquadramento e para retocar em outro programa.";
        layersButton.Margin = new Thickness(8, 0, 0, 0);
        var actions = new Grid();
        actions.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        actions.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(layersButton, 1);
        actions.Children.Add(renderButton);
        actions.Children.Add(layersButton);
        var (statusBox, statusText, statusBar) = AiUi.StatusBanner();
        var actionStack = new StackPanel();
        actionStack.Children.Add(actions);
        actionStack.Children.Add(statusBox);
        var actionBar = new Border
        {
            Background = Brushes.White,
            BorderBrush = AiUi.CardBorder,
            BorderThickness = new Thickness(0, 1, 1, 0),
            Padding = new Thickness(14, 10, 10, 10),
            Child = actionStack,
        };

        // ---- Coluna direita: Preview com troca de camadas e metadados
        var layerViewBox = new ComboBox { Width = 148, Padding = new Thickness(6, 3, 6, 3), IsEnabled = false };
        layerViewBox.Items.Add("Render final");
        layerViewBox.Items.Add("Clay (geometria)");
        layerViewBox.Items.Add("Color-ID (objetos)");
        layerViewBox.Items.Add("Profundidade");
        layerViewBox.Items.Add("Fundo (máscara)");
        layerViewBox.Items.Add("Guia (o que a IA recebe)");
        layerViewBox.SelectedIndex = 0;

        // Nota da conferencia de geometria do ultimo render (aparece so depois de gerar).
        var geometryBadgeText = new TextBlock { FontSize = 11.5, FontWeight = FontWeights.SemiBold };
        var geometryBadge = new Border
        {
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(9, 2, 9, 2),
            Margin = new Thickness(10, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
            Child = geometryBadgeText,
            ToolTip = "Quanto as bordas do render caem sobre os contornos do modelo. Baixo = a IA mudou a câmera ou a geometria.",
        };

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
        DockPanel.SetDock(geometryBadge, Dock.Left);
        previewTopBar.Children.Add(layerLbl);
        previewTopBar.Children.Add(layerViewBox);
        previewTopBar.Children.Add(geometryBadge);
        previewTopBar.Children.Add(previewMeta);

        var previewImage = new Image { Stretch = Stretch.Uniform };
        var previewPlaceholder = new TextBlock
        {
            Text = "Nada gerado ainda.\n\nClique em \"Gerar render com IA\" para o render\nou em \"Só as camadas\" para conferir o enquadramento sem IA.",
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
        openFolder.Margin = new Thickness(0, 0, 8, 0);
        var compareButton = AiUi.SecondaryButton("Comparar (segure)");
        compareButton.IsEnabled = false;
        compareButton.Margin = new Thickness(0, 0, 12, 0);
        compareButton.ToolTip = "Enquanto o botão estiver pressionado a prévia mostra o guia do Revit no lugar do render.";
        var highlightToggle = new CheckBox
        {
            Content = "Destacar objeto selecionado",
            // Desligado: ligado, todo render aparecia com o maior objeto (o piso) pintado de azul na previa.
            IsChecked = false,
            IsEnabled = false,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = AiUi.TitleFg,
            FontSize = 12,
        };
        var upscale4k = AiUi.SecondaryButton("Ampliar 4K");
        var upscale8k = AiUi.SecondaryButton("8K");
        upscale4k.IsEnabled = upscale8k.IsEnabled = false;
        upscale4k.Margin = new Thickness(0, 0, 4, 0);
        upscale8k.Margin = new Thickness(0, 0, 12, 0);
        upscale4k.ToolTip = "Amplia o render atual com o Nano Banana 3 sem redesenhar a cena (mais pixels e detalhe). Salva uma imagem nova.";
        upscale8k.ToolTip = "Amplia para 8K. Precisa de um render 2K ou maior: amplie para 4K antes, se for 1K.";
        var previewBtns = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
        var leftPreviewBtns = new StackPanel { Orientation = Orientation.Horizontal };
        leftPreviewBtns.Children.Add(openImage);
        leftPreviewBtns.Children.Add(openFolder);
        leftPreviewBtns.Children.Add(compareButton);
        leftPreviewBtns.Children.Add(upscale4k);
        leftPreviewBtns.Children.Add(upscale8k);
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
        bodyGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(470), MinWidth = 430 });
        bodyGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 340 });
        var leftScroll = new ScrollViewer
        {
            Content = leftStack,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };
        var leftColumn = new DockPanel();
        DockPanel.SetDock(actionBar, Dock.Bottom);
        leftColumn.Children.Add(actionBar);
        leftColumn.Children.Add(leftScroll);
        Grid.SetColumn(leftColumn, 0);
        Grid.SetColumn(rightCard, 1);
        bodyGrid.Children.Add(leftColumn);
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

        // passes: as camadas mais recentes (a lista de objetos e a previa das camadas). renderPasses: as camadas com que o
        // lastRender foi gerado; a mascara da edicao, o destaque e o "comparar" sobre o render usam estas, senao saem desalinhados
        // quando o usuario gera "So as camadas" ou um render falha depois de um render bom.
        RenderPasses? passes = null;
        RenderPasses? renderPasses = null;
        RenderQuality renderQuality = RenderQuality.TwoK;
        string? layersFolder = null;
        GeneratedRender? lastRender = null;
        string? previewPath = null;
        byte[]? previewBytes = null;
        RenderPasses? previewPasses = null;
        var comparing = false;
        var busy = false;

        CancellationTokenSource? runCts = null;
        var userCancelled = false;

        bool IsOpenAiDirectSelected() => providerBox.SelectedIndex == 1;
        bool IsHiggsfieldSelected() => providerBox.SelectedIndex == 2;
        string SelectedProviderValue() => IsHiggsfieldSelected() ? "higgsfield" : IsOpenAiDirectSelected() ? "openai" : "";
        string SelectedModelValue() => (modelBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "";

        static ComboBoxItem ModelItem(string id, string? hintOverride = null)
        {
            var fit = AiSettings.ClassifyImageModel(id);
            var hint = hintOverride ?? AiSettings.ImageModelHint(fit);
            return new ComboBoxItem
            {
                Content = hint.Length > 0 ? $"{id}   —   {hint}" : id,
                Tag = id,
                IsEnabled = fit != AiSettings.ImageModelFit.Unusable,
                FontWeight = fit == AiSettings.ImageModelFit.Recommended ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = fit is AiSettings.ImageModelFit.FreeStyle or AiSettings.ImageModelFit.Unusable ? AiUi.MutedFg : AiUi.TitleFg,
            };
        }

        /// <summary>Preenche o seletor: automatico, depois os modelos do mais fiel ao menos fiel, e o modelo salvo se ele sumiu da lista.</summary>
        void FillModels(IEnumerable<string> models, string? desired)
        {
            modelBox.Items.Clear();
            modelBox.Items.Add(new ComboBoxItem { Content = AutoModelLabel, Tag = "" });
            foreach (var m in AiSettings.RankImageModels(models)) modelBox.Items.Add(ModelItem(m));
            var wanted = (desired ?? "").Trim();
            var match = modelBox.Items.OfType<ComboBoxItem>().FirstOrDefault(i => string.Equals(i.Tag as string, wanted, StringComparison.OrdinalIgnoreCase));
            if (match is null && wanted.Length > 0)
            {
                match = ModelItem(wanted, "escolhido antes · não listado agora");
                modelBox.Items.Add(match);
            }
            modelBox.SelectedItem = match ?? modelBox.Items[0];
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
                    modelWarn.Text = "Atenção: nenhuma conta Higgsfield conectada. Clique em \"Contas e chaves…\" para conectar ou mude o provedor acima.";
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
                    modelWarn.Text = "Atenção: nenhuma chave de API da OpenAI configurada. Abra \"Contas e chaves…\" ou troque o provedor acima.";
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
                    modelWarn.Text = "Atenção: nenhum modelo de imagem apareceu nas contas conectadas. Conecte uma conta Gemini/Antigravity em \"Contas e chaves…\" ou troque o provedor para OpenAI (chave de API) ou Higgsfield.";
                    modelWarn.Visibility = Visibility.Visible;
                }
                else
                {
                    modelWarn.Visibility = Visibility.Collapsed;
                }
                return;
            }
            if (AiSettings.ClassifyImageModel(chosen) == AiSettings.ImageModelFit.FreeStyle)
            {
                modelWarn.Text = $"\"{chosen}\" usa a vista só como inspiração e costuma mudar a câmera e a geometria. Para um render fiel ao projeto, escolha um modelo marcado como recomendado.";
                modelWarn.Visibility = Visibility.Visible;
                return;
            }
            if (chosen.StartsWith("gpt-image", StringComparison.OrdinalIgnoreCase) && settings.HasKey("codex"))
            {
                modelWarn.Text = $"Dica: para \"{chosen}\" com a sua chave OpenAI, troque o Provedor acima para \"OpenAI (chave de API)\" (as contas conectadas costumam recusar gpt-image com erro 503).";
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
                if (IsHiggsfieldSelected())
                {
                    FillModels(higgsfieldModels, preferredModel ?? settings.HiggsfieldModel);
                    var session = HiggsfieldAuth.Current;
                    aiStatusHint.Text = session is { HasTokens: true }
                        ? $"Higgsfield conectada ({session.Label}) · {higgsfieldModels.Count} modelos disponíveis"
                        : "Higgsfield não conectada · abra \"Contas e chaves…\" para fazer login";
                }
                else if (IsOpenAiDirectSelected())
                {
                    FillModels(openAiLiveModels, preferredModel ?? settings.OpenAiImageModel);
                    aiStatusHint.Text = settings.HasKey("codex")
                        ? $"OpenAI (api.openai.com) · chave configurada · {openAiLiveModels.Count} modelo(s)"
                        : "OpenAI · chave de API não configurada (abra \"Contas e chaves…\")";
                }
                else
                {
                    var imgModels = gatewayModelIds.Where(AiUi.LooksLikeImageModel).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                    FillModels(imgModels, preferredModel ?? settings.ImageModel);
                    var oauthCount = OAuthLogin.ConnectedAccounts().Count;
                    var keyNames = settings.ProviderKeys().Select(k => AiSettings.ProviderDisplayName(k.Provider)).ToList();
                    var sourceSummary = new List<string>();
                    if (oauthCount > 0) sourceSummary.Add($"{oauthCount} conta(s) OAuth");
                    if (keyNames.Count > 0) sourceSummary.Add($"APIs: {string.Join(", ", keyNames)}");
                    aiStatusHint.Text = gatewayModelIds.Count > 0
                        ? imgModels.Count > 0
                            ? $"Contas prontas · {imgModels.Count} modelo(s) de imagem ({string.Join(" · ", sourceSummary)})"
                            : $"As contas conectadas não oferecem modelo de imagem ({string.Join(" · ", sourceSummary)})"
                        : sourceSummary.Count > 0
                            ? $"Contas/chaves configuradas ({string.Join(" · ", sourceSummary)}) · clique em ↻ para listar modelos"
                            : "Nenhuma conta ou chave configurada · clique em \"Contas e chaves…\"";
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
                            ? openAiLiveModels.Count
                            : gatewayModelIds.Count(AiUi.LooksLikeImageModel);
                    var provName = IsHiggsfieldSelected() ? "Higgsfield" : IsOpenAiDirectSelected() ? "OpenAI (chave de API)" : "contas conectadas";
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
                        aiStatusHint.Text = "Não foi possível listar os modelos agora. Clique em ↻ para tentar de novo ou confira \"Contas e chaves…\".";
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
        fidelityBox.SelectionChanged += (_, _) => UpdateFidelityNote();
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
            providerBox.IsEnabled = modelBox.IsEnabled = quality.IsEnabled = fidelityBox.IsEnabled = !value;
            foreach (var b in presetButtons) b.IsEnabled = !value;
            compareButton.IsEnabled = !value && lastRender is not null && renderPasses?.Layers.Guide is not null;
            prompt.IsEnabled = strip.IsEnabled = transparentBox.IsEnabled = !value;
            SyncBackgroundOptions();
            upscale4k.IsEnabled = upscale8k.IsEnabled = !value && lastRender is not null;
            folder.IsEnabled = browse.IsEnabled = !value;
            cancelButton.IsEnabled = value;

            var hasObjects = passes is not null && objects.Items.Count > 0;
            var hasRender = lastRender is not null;
            objects.IsEnabled = !value && hasObjects;
            showButton.IsEnabled = !value && hasObjects;
            highlightToggle.IsEnabled = !value && hasObjects;
            layerViewBox.IsEnabled = !value && (passes is not null || hasRender);
            instruction.IsEnabled = colorBox.IsEnabled = !value && hasRender && hasObjects;
            editButton.IsEnabled = !value && hasRender && hasObjects;
            UpdateEditHint();
        }

        // Estado do cartao de edicao: explica por que esta desligado (sem render, sem objetos editaveis) ou o que fazer.
        void UpdateEditHint()
        {
            if (passes is not null && objects.Items.Count == 0)
                editHint.Text = "Nenhum objeto desta vista ocupa área suficiente da imagem para ser editado sozinho.";
            else if (lastRender is null)
                editHint.Text = "Disponível depois do primeiro render: escolha o objeto, diga o que muda e só a área dele é refeita.";
            else
                editHint.Text = "A edição refaz só a área do objeto (todos os elementos do mesmo tipo e material) e salva uma imagem nova; o render anterior fica na pasta.";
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

        static List<long> SelectedIds(JsonObject obj) =>
            obj["element_ids"] is JsonArray many
                ? many.Select(n => n is JsonValue v && v.TryGetValue<long>(out var id) ? id : 0).Where(id => id != 0).Distinct().ToList()
                : [];

        /// <summary>Pinta na previa a regiao do objeto escolhido, com a mesma mascara que a IA vai receber na edicao.</summary>
        void ApplyHighlight()
        {
            if (previewBytes is null || closed) return;
            // A mascara sai das camadas da imagem que esta na previa (as do render, se a previa e o render).
            var source = previewPasses;
            if (source is null || highlightToggle.IsChecked != true || objects.SelectedItem is not ComboBoxItem { Tag: JsonObject obj })
            {
                ShowRaw(previewBytes);
                return;
            }
            try
            {
                var wanted = SelectedIds(obj).ToHashSet();
                var indexes = new List<int>();
                for (var i = 0; i < source.Raster.Elements.Count; i++)
                    if (wanted.Contains(source.Raster.Elements[i].Id)) indexes.Add(i);
                if (indexes.Count == 0) { ShowRaw(previewBytes); return; }
                var render = WpfDecoder.Decode(previewBytes);
                if (render is null) { ShowRaw(previewBytes); return; }
                var mask = Layers.ObjectMask(source.Raster, indexes);
                ShowRaw(Png.Encode(Overlay.Highlight(render, mask, 47, 111, 237)));
            }
            catch (Exception)
            {
                // Destaque e enfeite: se falhar, a imagem original continua valendo.
                ShowRaw(previewBytes);
            }
        }

        void ShowPreviewBytes(byte[] bytes, string? filePath, RenderPasses? source)
        {
            previewBytes = bytes;
            previewPath = filePath;
            previewPasses = source;
            openImage.IsEnabled = !string.IsNullOrEmpty(filePath) && File.Exists(filePath);
            ShowRaw(bytes);
            ApplyHighlight();
        }

        void UpdatePreviewForSelectedLayer()
        {
            if (closed) return;
            var currentRender = lastRender;
            var currentPasses = passes;
            if (layerViewBox.SelectedIndex == 0 && currentRender is not null)
            {
                ShowPreviewBytes(currentRender.Bytes, currentRender.ImagePath, renderPasses);
                return;
            }
            if (currentPasses is null) return;
            // "Abrir imagem" so abre o arquivo se estas camadas foram gravadas ("So as camadas"); um clay.png antigo na pasta seria outro.
            string? FileOf(string name) => layersFolder is null ? null : Path.Combine(layersFolder, name);
            switch (layerViewBox.SelectedIndex)
            {
                case 0:
                case 1:
                    ShowPreviewBytes(Png.Encode(currentPasses.Layers.Clay), FileOf(RenderBundle.ClayName), currentPasses);
                    break;
                case 2:
                    ShowPreviewBytes(Png.Encode(currentPasses.Layers.ColorId), FileOf(RenderBundle.ColorIdName), currentPasses);
                    break;
                case 3:
                    ShowPreviewBytes(Png.Encode(currentPasses.Layers.Depth), FileOf(RenderBundle.DepthName), currentPasses);
                    break;
                case 4:
                    ShowPreviewBytes(Png.Encode(currentPasses.Layers.Background), FileOf(RenderBundle.BackgroundName), currentPasses);
                    break;
                case 5:
                    if (currentPasses.Layers.Guide is { } guide) ShowPreviewBytes(Png.Encode(guide), FileOf(RenderJob.GuideName), currentPasses);
                    break;
            }
        }

        layerViewBox.SelectionChanged += (_, _) => UpdatePreviewForSelectedLayer();

        // Comparar: enquanto o botao esta pressionado, o guia com que o render foi gerado ocupa a previa.
        void ShowGuideWhilePressed()
        {
            if (renderPasses?.Layers.Guide is not { } guide) return;
            comparing = true;
            ShowRaw(Png.Encode(guide));
        }
        void RestoreAfterCompare()
        {
            // So refaz a previa se o guia estava na tela (sair com o mouse do botao sem clicar nao redecodifica um render 4K).
            if (!comparing) return;
            comparing = false;
            if (previewBytes is not null) ApplyHighlight();
        }
        compareButton.PreviewMouseLeftButtonDown += (_, _) => ShowGuideWhilePressed();
        compareButton.PreviewMouseLeftButtonUp += (_, _) => RestoreAfterCompare();
        compareButton.MouseLeave += (_, _) => RestoreAfterCompare();

        void ShowGeometryScore(RenderReport report)
        {
            if (report.GeometryScore is not { } score)
            {
                geometryBadge.Visibility = Visibility.Collapsed;
                return;
            }
            var verdict = score >= GeometryCheck.GoodScore ? GeometryVerdict.Good : score >= GeometryCheck.PartialScore ? GeometryVerdict.Partial : GeometryVerdict.Poor;
            geometryBadgeText.Text = verdict switch
            {
                GeometryVerdict.Good => $"Geometria preservada · {score:P0}",
                GeometryVerdict.Partial => $"Geometria parcial · {score:P0}",
                _ => $"Geometria alterada · {score:P0}",
            };
            geometryBadge.Background = verdict == GeometryVerdict.Good ? AiUi.OkBg : verdict == GeometryVerdict.Partial ? AiUi.WarnBg : AiUi.ErrBg;
            geometryBadgeText.Foreground = verdict == GeometryVerdict.Good ? AiUi.OkFg : verdict == GeometryVerdict.Partial ? AiUi.WarnFg : AiUi.ErrFg;
            geometryBadge.Visibility = Visibility.Visible;
        }

        RawImage? DecodeOnUi(byte[] bytes)
        {
            if (closed) return null;
            try { return window.Dispatcher.Invoke(() => WpfDecoder.Decode(bytes)); }
            catch (Exception) { return null; }
        }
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
        void ShowInRevit(List<long> ids, string description, bool quiet = false)
        {
            var host = ids.Where(id => id < LinkOffset).Distinct().ToList();
            if (host.Count == 0)
            {
                if (quiet) return;
                AiUi.SetStatus(statusBox, statusText, statusBar, $"\"{description}\" vem de um modelo vinculado; o Revit não deixa selecionar esse elemento no projeto.", StatusKind.Warn);
                return;
            }
            try
            {
                RevitDispatcher.Post(app =>
                {
                    var live = app.ActiveUIDocument;
                    // quiet: antes de uma edicao, o aviso do Revit nao pode tomar o lugar de "Editando..." na barra de status.
                    if (live is null) { if (!quiet) PostStatus("Abra o projeto para mostrar o objeto no Revit.", StatusKind.Warn); return; }
                    var elements = new List<Autodesk.Revit.DB.ElementId>();
                    foreach (var id in host)
                    {
                        var elementId = new Autodesk.Revit.DB.ElementId(id);
                        if (live.Document.GetElement(elementId) is not null) elements.Add(elementId);
                    }
                    if (elements.Count == 0)
                    {
                        if (!quiet) PostStatus($"\"{description}\" não existe mais no projeto (foi apagado ou a vista mudou).", StatusKind.Warn);
                        return;
                    }
                    live.Selection.SetElementIds(elements);
                    live.ShowElements(elements);
                    if (!quiet) PostStatus($"Selecionado no 3D: {description}.", StatusKind.Info);
                });
            }
            catch (Exception error)
            {
                if (!quiet) AiUi.SetStatus(statusBox, statusText, statusBar, "Não consegui mostrar no Revit: " + error.Message, StatusKind.Error);
            }
        }

        void ShowSelectedInRevit(bool quiet = false)
        {
            if (objects.SelectedItem is not ComboBoxItem { Tag: JsonObject obj }) return;
            ShowInRevit(SelectedIds(obj), obj["family_type"]?.ToString() ?? obj["category"]?.ToString() ?? "objeto", quiet);
        }

        // Confere a pasta de saida antes de comecar; se nao serve, abre "Mais opcoes" e explica.
        string? OutputFolder()
        {
            var resolved = RenderJob.ResolveOutputFolder(folder.Text, out var problem);
            if (resolved is not null) return resolved;
            more.IsExpanded = true;
            AiUi.SetStatus(statusBox, statusText, statusBar, problem ?? "A pasta de saída não é válida.", StatusKind.Warn);
            folder.Focus();
            return null;
        }

        /// <summary>Monta as camadas. <paramref name="targetModel"/> e o modelo que vai gerar: a proporcao das camadas segue o que ele aceita.</summary>
        async Task<RenderPasses> EnsurePasses(CancellationToken token, string? targetModel)
        {
            var q = SelectedQuality();
            var options = Options();
            AiUi.SetStatus(statusBox, statusText, statusBar, "Calculando camadas alinhadas (clay, color-ID, profundidade e fundo)…", StatusKind.Info, busy: true);
            var built = await Task.Run(() => RenderJob.BuildPasses(scene.Scene, scene.Camera, q, scene.Meta, options, targetModel), token);
            token.ThrowIfCancellationRequested();
            passes = built;
            layersFolder = null;

            var previous = (objects.SelectedItem as ComboBoxItem)?.Tag is JsonObject prev ? prev["id"]?.ToString() : null;
            objects.Items.Clear();
            // Um item por tipo (todas as paredes "Genérico - 150mm" juntas) e so o que aparece na imagem.
            foreach (var t in EditTargets.Build(built.Manifest.Manifest))
                objects.Items.Add(new ComboBoxItem
                {
                    Content = t.Label(),
                    ToolTip = t.Count > 1 ? $"{t.Count} elementos do Revit deste tipo; a edição muda todos juntos." : null,
                    Tag = new JsonObject
                    {
                        ["id"] = t.Key,
                        ["category"] = t.Category,
                        ["family_type"] = t.Name,
                        ["element_ids"] = new JsonArray(t.ElementIds.Select(id => (JsonNode?)id).ToArray()),
                        ["coverage"] = t.Coverage,
                    },
                });
            if (previous is not null)
                foreach (var item in objects.Items.OfType<ComboBoxItem>())
                    if (item.Tag is JsonObject candidate && candidate["id"]?.ToString() == previous) { objects.SelectedItem = item; break; }
            if (objects.SelectedIndex < 0 && objects.Items.Count > 0) objects.SelectedIndex = 0;
            UpdateEditHint();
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
            if (OutputFolder() is not { } outDir) return;
            SetBusy(true);
            var token = StartRun();
            try
            {
                var built = await EnsurePasses(token, ActiveTargetModelForAspect());
                if (closed) return;
                AiUi.SetStatus(statusBox, statusText, statusBar, "Gravando e conferindo as camadas…", StatusKind.Info, busy: true);
                var zip = await Task.Run(() => RenderJob.WritePasses(built, outDir), token);
                if (closed) return;
                if (ReferenceEquals(passes, built)) layersFolder = outDir;
                layerViewBox.SelectedIndex = 1;
                ShowPreviewBytes(Png.Encode(built.Layers.Clay), Path.Combine(outDir, RenderBundle.ClayName), built);
                previewMeta.Text = $"{built.Width}×{built.Height} · {RenderJob.SupportedAspectRatio((double)built.Width / built.Height)} · {built.Manifest.ObjectCount} objetos (sem IA)";
                AiUi.SetStatus(statusBox, statusText, statusBar,
                    $"Camadas gravadas e conferidas ({built.Width}×{built.Height}, {built.Manifest.ObjectCount} objetos). Pacote: {zip}",
                    StatusKind.Ok);
            }
            catch (OperationCanceledException)
            {
                if (!closed) AiUi.SetStatus(statusBox, statusText, statusBar, userCancelled ? "Cancelado. Nenhuma camada foi gravada." : "A vista demorou demais para ser processada.", StatusKind.Warn);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                if (!closed) AiUi.SetStatus(statusBox, statusText, statusBar, $"Não foi possível gravar na pasta de saída ({outDir}): {error.Message}", StatusKind.Error);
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
            if (OutputFolder() is not { } outDir) return;
            if (!settings.PrivacyAcknowledged)
            {
                if (MessageBox.Show(window, AiSettingsWindow.PrivacyNote + "\n\nContinuar?", Title, MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
                settings.PrivacyAcknowledged = true;
                // Falha ao gravar a configuracao nao impede o render (so pergunta de novo na proxima vez).
                try { settings.Save(); } catch { }
            }
            PersistSelectedAiChoice();
            SetBusy(true);
            var token = StartRun();
            try
            {
                geometryBadge.Visibility = Visibility.Collapsed;
                // Conecta primeiro: no modo automatico so aqui se sabe o modelo, e a proporcao das camadas depende dele.
                AiUi.SetStatus(statusBox, statusText, statusBar, "Conectando ao provedor de IA…", StatusKind.Info, busy: true);
                using var connection = await AiService.ConnectAsync(token, SelectedProviderValue(), SelectedModelValue());
                if (closed) return;
                var model = connection.ImageModel;
                if (string.IsNullOrWhiteSpace(model)) throw new AiException("Nenhum modelo de imagem disponível. Clique em \"Contas e chaves…\" e conecte uma conta ou chave de API.");
                var built = await EnsurePasses(token, model);
                if (closed) return;
                layerViewBox.SelectedIndex = 1;
                ShowPreviewBytes(Png.Encode(built.Layers.Clay), null, built);
                var aspect = RenderJob.SupportedAspectRatio((double)built.Width / built.Height, model);
                previewMeta.Text = $"{built.Width}×{built.Height} · {aspect} · gerando com {model}…";
                AiUi.SetStatus(statusBox, statusText, statusBar, $"Gerando render com {model} ({aspect})… pode levar alguns minutos. \"Cancelar\" interrompe.", StatusKind.Info, busy: true);
                var fidelity = fidelityBox.SelectedIndex == 1 ? RenderFidelity.AllLayers : RenderFidelity.Strict;
                var q = SelectedQuality();
                var render = await RenderJob.GenerateAsync(connection.Client, model, built, q, outDir, token: connection.ClientToken, cancel: token,
                    fidelity: fidelity, decoder: DecodeOnUi, transparentBackground: transparentBox.IsChecked == true);
                if (closed) return;
                lastRender = render;
                renderPasses = built;
                renderQuality = q;
                layerViewBox.SelectedIndex = 0;
                ShowPreviewBytes(render.Bytes, render.ImagePath, built);
                ShowGeometryScore(render.Report);
                previewMeta.Text = $"{built.Width}×{built.Height} · {aspect} · {model} · {render.Report.DurationSeconds:0} s";
                if (render.Report.GeometryScore is { } geo && geo < GeometryCheck.PartialScore)
                    AiUi.SetStatus(statusBox, statusText, statusBar,
                        $"Render salvo, mas {model} mudou a câmera ou a geometria (aderência {geo:P0}). Gere de novo"
                        + (fidelity == RenderFidelity.Strict ? "" : " no modo \"Fiel ao modelo\"")
                        + " ou escolha um modelo marcado como recomendado. Arquivo: " + render.ImagePath,
                        StatusKind.Warn);
                else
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
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                if (!closed)
                {
                    previewMeta.Text = passes is not null ? $"{passes.Width}×{passes.Height} · erro ao salvar" : "";
                    AiUi.SetStatus(statusBox, statusText, statusBar, $"Não foi possível gravar o render na pasta de saída ({outDir}): {error.Message}", StatusKind.Error);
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
                if (!closed)
                {
                    SetBusy(false);
                    // Falhou ou cancelou depois de um render bom: a previa volta ao render que continua valendo.
                    if (lastRender is not null && layerViewBox.SelectedIndex != 0) layerViewBox.SelectedIndex = 0;
                }
            }
        };

        editButton.Click += async (_, _) =>
        {
            if (busy || closed) return;
            if (lastRender is null || renderPasses is null)
            {
                AiUi.SetStatus(statusBox, statusText, statusBar, "Gere um render antes de editar um objeto.", StatusKind.Warn);
                return;
            }
            if (objects.SelectedItem is not ComboBoxItem { Tag: JsonObject chosen })
            {
                AiUi.SetStatus(statusBox, statusText, statusBar, "Escolha na lista o objeto que vai mudar.", StatusKind.Warn);
                return;
            }
            var instructionText = InstructionText();
            if (instructionText.Length == 0)
            {
                AiUi.SetStatus(statusBox, statusText, statusBar, "Diga o que mudar no objeto selecionado.", StatusKind.Warn);
                instruction.Focus();
                return;
            }
            var colorText = colorBox.Text.Trim();
            var exactColor = RenderPrompt.NormalizeHex(colorText);
            if (colorText.Length > 0 && exactColor is null)
            {
                AiUi.SetStatus(statusBox, statusText, statusBar, "A cor exata precisa ser um código hex, como #C8A27A (ou deixe o campo vazio).", StatusKind.Warn);
                colorBox.Focus();
                return;
            }
            var ids = SelectedIds(chosen);
            if (ids.Count == 0)
            {
                AiUi.SetStatus(statusBox, statusText, statusBar, "Este item da lista não tem elementos do Revit associados. Gere as camadas de novo.", StatusKind.Warn);
                return;
            }
            if (OutputFolder() is not { } outDir) return;
            var basePasses = renderPasses;
            var baseRender = lastRender;
            PersistSelectedAiChoice();
            // Antes de editar, mostra o objeto no 3D: o usuario confere que escolheu o elemento certo (sem mexer na barra de status).
            ShowSelectedInRevit(quiet: true);
            SetBusy(true);
            var token = StartRun();
            try
            {
                var description = chosen["family_type"]?.ToString() ?? chosen["category"]?.ToString() ?? "objeto";
                AiUi.SetStatus(statusBox, statusText, statusBar, $"Conectando para editar {description}…", StatusKind.Info, busy: true);
                using var connection = await AiService.ConnectAsync(token, SelectedProviderValue(), SelectedModelValue());
                if (closed) return;
                var model = connection.ImageModel;
                if (string.IsNullOrWhiteSpace(model)) throw new AiException("Nenhum modelo de imagem disponível. Clique em \"Contas e chaves…\" e conecte uma conta ou chave de API.");
                AiUi.SetStatus(statusBox, statusText, statusBar, $"Editando {description} com {model}… \"Cancelar\" interrompe.", StatusKind.Info, busy: true);
                var edited = await RenderJob.EditAsync(connection.Client, model, basePasses, baseRender.Bytes, ids, instructionText, description,
                    renderQuality, outDir, DecodeOnUi, token: connection.ClientToken, cancel: token, previousRenderMime: baseRender.Mime, exactColor: exactColor);
                if (closed) return;
                lastRender = edited.Render;
                layerViewBox.SelectedIndex = 0;
                ShowPreviewBytes(edited.Render.Bytes, edited.Render.ImagePath, basePasses);
                ShowGeometryScore(edited.Render.Report);
                previewMeta.Text = $"{basePasses.Width}×{basePasses.Height} · {model} · edição em {edited.Render.Report.DurationSeconds:0} s";
                var kind = edited.Check is { Ok: true } || (edited.Render.Report.Composited == true && edited.Check is { ChangedInside: >= 0.15 }) ? StatusKind.Ok : StatusKind.Warn;
                var report = edited.Render.Report;
                var summary = edited.Check switch
                {
                    { ChangedInside: < 0.15 } c when report.Composited == true => $" Confira: o modelo mudou só {c.ChangedInside:P0} do objeto. Tente descrever a mudança de outro jeito.",
                    { } c when report.Composited == true => $" Mudou {c.ChangedInside:P0} do objeto; o resto da imagem ficou igual ao render anterior"
                        + (report.ModelChangedOutsideMask is > 0.02 and var o ? $" (o modelo tinha redesenhado {o:P0} fora do objeto e isso foi descartado)." : "."),
                    { Ok: true } c => $" Mudou {c.ChangedInside:P0} do objeto e {c.ChangedOutside:P1} do resto.",
                    { } c => $" Confira: mudou {c.ChangedInside:P0} do objeto e {c.ChangedOutside:P1} do resto (a edição deveria ficar só no objeto).",
                    null => " A conferência da edição não pôde ser feita (formato da imagem).",
                };
                if (report.NativeMask == true) summary += " (máscara nativa do Nano Banana 3)";
                AiUi.SetStatus(statusBox, statusText, statusBar, $"Edição pronta ({model}): {edited.Render.ImagePath}." + summary, kind);
            }
            catch (OperationCanceledException)
            {
                if (!closed) AiUi.SetStatus(statusBox, statusText, statusBar, userCancelled ? "Edição cancelada. O render anterior continua valendo." : "O modelo de imagem demorou demais para responder. Tente de novo.", StatusKind.Warn);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                if (!closed) AiUi.SetStatus(statusBox, statusText, statusBar, $"Não foi possível gravar a edição na pasta de saída ({outDir}): {error.Message}", StatusKind.Error);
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

        async Task UpscaleCurrent(string size)
        {
            if (busy || closed || lastRender is null) return;
            if (OutputFolder() is not { } outDir) return;
            var source = lastRender;
            var sourcePasses = renderPasses;
            PersistSelectedAiChoice();
            SetBusy(true);
            var token = StartRun();
            try
            {
                AiUi.SetStatus(statusBox, statusText, statusBar, $"Conectando para ampliar para {size}…", StatusKind.Info, busy: true);
                using var connection = await AiService.ConnectAsync(token, SelectedProviderValue(), SelectedModelValue());
                if (closed) return;
                var model = connection.ImageModel;
                if (!AiSettings.IsNanoBanana3(model))
                    throw new InvalidOperationException($"A ampliação usa o Nano Banana 3, e o modelo escolhido é {model}. Escolha gemini-nano-banana-3 em \"Modelo\".");
                AiUi.SetStatus(statusBox, statusText, statusBar, $"Ampliando para {size} com {model}… pode levar alguns minutos.", StatusKind.Info, busy: true);
                var upscaled = await RenderJob.UpscaleAsync(connection.Client, model, source.Bytes, source.Mime, size, outDir, connection.ClientToken, token);
                if (closed) return;
                lastRender = upscaled;
                layerViewBox.SelectedIndex = 0;
                ShowPreviewBytes(upscaled.Bytes, upscaled.ImagePath, sourcePasses);
                previewMeta.Text = $"{upscaled.Report.Note} · {model} · {upscaled.Report.DurationSeconds:0} s";
                AiUi.SetStatus(statusBox, statusText, statusBar, $"Imagem ampliada ({upscaled.Report.Note}): {upscaled.ImagePath}", StatusKind.Ok);
            }
            catch (OperationCanceledException)
            {
                if (!closed) AiUi.SetStatus(statusBox, statusText, statusBar, userCancelled ? "Ampliação cancelada." : "A ampliação demorou demais. Tente 4K em vez de 8K.", StatusKind.Warn);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                if (!closed) AiUi.SetStatus(statusBox, statusText, statusBar, $"Não foi possível gravar a imagem ampliada ({outDir}): {error.Message}", StatusKind.Error);
            }
            catch (InvalidOperationException error)
            {
                if (!closed) AiUi.SetStatus(statusBox, statusText, statusBar, error.Message, StatusKind.Warn);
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
        }
        upscale4k.Click += async (_, _) => await UpscaleCurrent("4K");
        upscale8k.Click += async (_, _) => await UpscaleCurrent("8K");

        openImage.Click += (_, _) =>
        {
            try
            {
                if (!string.IsNullOrEmpty(previewPath) && File.Exists(previewPath))
                    Process.Start(new ProcessStartInfo(previewPath) { UseShellExecute = true });
            }
            catch (Exception error) { AiUi.SetStatus(statusBox, statusText, statusBar, "Não foi possível abrir a imagem: " + error.Message, StatusKind.Error); }
        };

        openFolder.Click += (_, _) =>
        {
            if (OutputFolder() is not { } outDir) return;
            try
            {
                Directory.CreateDirectory(outDir);
                Process.Start(new ProcessStartInfo(outDir) { UseShellExecute = true });
            }
            catch (Exception error) { AiUi.SetStatus(statusBox, statusText, statusBar, $"Não foi possível abrir a pasta {outDir}: {error.Message}", StatusKind.Error); }
        };

        _open = window;
        _openKey = key;
        window.Show();
    }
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
