using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Autodesk.Revit.UI;
using Gestaobim.Ai.Revit;
using Gestaobim.Layout.Core;
using Gestaobim.Layout.Revit;
using ComboBox = System.Windows.Controls.ComboBox;
using Image = System.Windows.Controls.Image;
using TextBox = System.Windows.Controls.TextBox;

namespace Gestaobim.Layout.UI;

/// <summary>
/// Janela principal do GB Layout:
/// - Configura entrada (Projeto existente do Revit, do zero, Imagem/PDF ou DWG/DXF) e referencias visuais;
/// - Gera 4 estudos de layout em paralelo via ArchLang + GBAi;
/// - Permite escolher 1 opcao para refinar via chat com historico e ambientes travados;
/// - Executa a planta aprovada no Revit (direto na planta ativa ou em Opcao de Projeto).
/// </summary>
public sealed class LayoutWindow : Window
{
    private readonly UIApplication _uiApp;
    private readonly ArchLangRunner _archLang = new();

    // Cada origem guarda a sua captura; a usada na geracao fica em _studySnapshot para a execucao usar a MESMA origem
    // (antes um estudo "do zero" era aplicado com o deslocamento da ultima planta capturada).
    private RevitProjectSnapshot? _revitSnapshot;
    private RevitProjectSnapshot? _cadSnapshot;
    private RevitProjectSnapshot? _studySnapshot;
    private bool _busy;
    private bool _applying;
    private readonly List<ReferenceAsset> _references = [];
    private List<LayoutVariant> _variants = [];
    private LayoutVariant? _activeVariant;
    private CancellationTokenSource? _cts;

    // Header / ArchLang status
    private readonly TextBlock _archVersionLabel = new() { Foreground = AiUi.HeaderSub, FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center };

    // Entrada e briefing
    private readonly ComboBox _sourceCombo = new() { Margin = new Thickness(0, 4, 0, 6) };
    private readonly Button _captureRevitBtn;
    private readonly Button _importDwgBtn;
    private readonly TextBlock _sourceSummary = AiUi.Note("");
    private readonly ListBox _refList = new() { Height = 78, Margin = new Thickness(0, 4, 0, 4), FontSize = 11.5 };
    private readonly TextBox _scaleHintBox = new() { Margin = new Thickness(0, 4, 0, 6), Padding = new Thickness(6, 4, 6, 4) };
    private readonly TextBox _briefBox = new()
    {
        Height = 96,
        AcceptsReturn = true,
        TextWrapping = TextWrapping.Wrap,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        Padding = new Thickness(6),
        Text = "Crie 4 estudos de layout bem distribuídos, com boa circulação e aproveitamento de luz natural. Preserve todos os móveis existentes mantendo suas dimensões exatas.",
    };
    private readonly ComboBox _countCombo = new() { Width = 110 };
    private readonly ComboBox _modelCombo = new() { MinWidth = 150 };
    private readonly Button _generateBtn;
    private readonly Button _cancelBtn;

    // Status global
    private readonly Border _statusBox;
    private readonly TextBlock _statusText;
    private readonly ProgressBar _statusBar;

    // Area principal (Grade 2x2 vs Modo Foco/Chat)
    private readonly TabControl _mainTabs = new() { Background = Brushes.Transparent, BorderThickness = new Thickness(0) };
    private readonly TabItem _gridTab;
    private readonly TabItem _focusTab;
    private readonly Grid _cardsGrid = new();

    // Controles da aba Foco + Chat
    private readonly TextBlock _focusTitle = new() { FontSize = 14, FontWeight = FontWeights.SemiBold, Foreground = AiUi.TitleFg };
    private readonly TextBlock _focusStats = AiUi.Note("");
    private readonly Image _focusPngImage = new() { Stretch = Stretch.Uniform };
    private readonly PlanCanvasPreview _focusPreview = new() { MinHeight = 320 };
    private readonly TextBox _archEditor = new()
    {
        FontFamily = new FontFamily("Consolas"),
        FontSize = 11.5,
        AcceptsReturn = true,
        TextWrapping = TextWrapping.NoWrap,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        Padding = new Thickness(6),
    };
    private readonly WrapPanel _lockRoomsPanel = new() { Margin = new Thickness(0, 4, 0, 4) };
    private readonly ComboBox _revisionCombo = new() { MinWidth = 170 };
    private readonly ComboBox _applyModeCombo = new() { MinWidth = 220 };
    private readonly ListBox _chatList = new() { FontSize = 12, BorderBrush = AiUi.CardBorder };
    private readonly TextBox _chatInput = new() { Height = 54, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Padding = new Thickness(6) };
    private readonly Button _sendChatBtn;
    private readonly Button _applyRevitBtn;
    private readonly Button _recompileBtn;
    private readonly Button _openSvgBtn;
    private readonly TextBlock _lockRoomsEmpty = AiUi.Note("Os ambientes aparecem aqui depois que a opção compilar.", new Thickness(0, 2, 0, 2));

    public LayoutWindow(UIApplication uiApp)
    {
        _uiApp = uiApp;
        Title = LayoutFlow.Title;
        Width = 1260;
        Height = 820;
        MinWidth = 1040;
        MinHeight = 680;
        Background = AiUi.WindowBg;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        _captureRevitBtn = AiUi.SecondaryButton("Capturar planta ativa do Revit");
        _captureRevitBtn.Click += (_, _) => CaptureActiveRevitPlan();

        _importDwgBtn = AiUi.SecondaryButton("Importar DWG / DXF…");
        _importDwgBtn.Click += (_, _) => ImportCadFile();

        _generateBtn = AiUi.PrimaryButton("Gerar Estudos de Layout", isDefault: false);
        _generateBtn.Click += async (_, _) => await GenerateStudiesAsync();

        _cancelBtn = AiUi.SecondaryButton("Cancelar");
        _cancelBtn.IsEnabled = false;
        _cancelBtn.Click += (_, _) => _cts?.Cancel();

        _sendChatBtn = AiUi.PrimaryButton("Enviar ajuste");
        _sendChatBtn.ToolTip = "Envia o pedido para a IA alterar só esta opção (atalho: Ctrl+Enter).";
        _sendChatBtn.Click += async (_, _) => await SendChatRefinementAsync();
        _chatInput.KeyDown += async (_, e) =>
        {
            if (e.Key == System.Windows.Input.Key.Enter && System.Windows.Input.Keyboard.Modifiers == System.Windows.Input.ModifierKeys.Control)
            {
                e.Handled = true;
                await SendChatRefinementAsync();
            }
        };
        _chatInput.ToolTip = "Ex.: \"aumente a suíte para 3,6 m de largura e mova o banheiro para o fundo\". Ctrl+Enter envia.";

        _applyRevitBtn = AiUi.PrimaryButton("Executar planta no Revit");
        _applyRevitBtn.Click += (_, _) => ApplyVariantToRevit(_activeVariant);

        _recompileBtn = AiUi.SecondaryButton("Recompilar código .arch");
        _recompileBtn.Click += async (_, _) => await RecompileEditedArchAsync();

        _openSvgBtn = AiUi.SecondaryButton("Abrir SVG");
        _openSvgBtn.ToolTip = "Abre a planta desta opção em SVG no navegador padrão.";
        _openSvgBtn.Click += (_, _) => OpenSvgInBrowser(_activeVariant);

        (_statusBox, _statusText, _statusBar) = AiUi.StatusBanner();

        // Preenche combos
        _sourceCombo.Items.Add("Projeto existente no Revit");
        _sourceCombo.Items.Add("Criar do zero (texto / briefing)");
        _sourceCombo.Items.Add("Criar do zero com Imagem ou PDF");
        _sourceCombo.Items.Add("Criar do zero com DWG / DXF");
        _sourceCombo.SelectedIndex = 0;
        _sourceCombo.SelectionChanged += (_, _) => UpdateSourceControlsVisibility();

        _countCombo.Items.Add("4 estudos");
        _countCombo.Items.Add("2 estudos");
        _countCombo.Items.Add("1 estudo");
        _countCombo.SelectedIndex = 0;

        _applyModeCombo.Items.Add("Aplicar direto na planta ativa (1 Ctrl+Z desfaz)");
        _applyModeCombo.Items.Add("Criar na Opção de Projeto ativa (Design Option)");
        _applyModeCombo.SelectedIndex = 0;
        _applyModeCombo.ToolTip = "Na Opção de Projeto ativa, os móveis existentes ficam no lugar e o estudo ganha blocos novos. Ative a opção no Revit antes de executar.";
        System.Windows.Automation.AutomationProperties.SetName(_applyModeCombo, "Onde executar a planta");
        System.Windows.Automation.AutomationProperties.SetName(_sourceCombo, "Base do estudo");
        System.Windows.Automation.AutomationProperties.SetName(_countCombo, "Quantidade de estudos");
        System.Windows.Automation.AutomationProperties.SetName(_modelCombo, "Modelo de IA");
        System.Windows.Automation.AutomationProperties.SetName(_briefBox, "Briefing do estudo");
        System.Windows.Automation.AutomationProperties.SetName(_chatInput, "Pedido de ajuste para a IA");
        System.Windows.Automation.AutomationProperties.SetName(_archEditor, "Código ArchLang da opção");
        System.Windows.Automation.AutomationProperties.SetName(_scaleHintBox, "Escala ou cota de referência");

        _revisionCombo.SelectionChanged += (_, _) => OnRevisionSelected();

        _gridTab = new TabItem { Header = "Estudos gerados", Content = BuildGridTabContent() };
        _focusTab = new TabItem { Header = "Refinar opção no chat", Content = BuildFocusTabContent() };
        _mainTabs.Items.Add(_gridTab);
        _mainTabs.Items.Add(_focusTab);

        Content = BuildRootLayout();
        RefreshReferenceList();
        RefreshFocusPanel();

        Loaded += async (_, _) =>
        {
            await RefreshArchLangStatusAsync();
            await LoadAiModelsAsync();
        };
        // Fechar a janela no meio de uma geracao cancela as chamadas de IA/ArchLang em andamento.
        Closed += (_, _) => { try { _cts?.Cancel(); } catch (ObjectDisposedException) { } };
    }

    private UIElement BuildRootLayout()
    {
        var root = new DockPanel();

        // Header com status e botao de atualizacao do ArchLang
        var headerGrid = new Grid { Background = AiUi.HeaderBg };
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var titleStack = new StackPanel { Margin = new Thickness(18, 12, 18, 12) };
        titleStack.Children.Add(new TextBlock { Text = "GB Layout — Estudos Rápidos com ArchLang", Foreground = Brushes.White, FontSize = 16.5, FontWeight = FontWeights.SemiBold });
        titleStack.Children.Add(new TextBlock { Text = "Gere até 4 variações em paralelo, refine uma opção pelo chat (as medidas dos móveis existentes são preservadas) e execute no Revit.", Foreground = AiUi.HeaderSub, FontSize = 11.5, Margin = new Thickness(0, 2, 0, 0), TextWrapping = TextWrapping.Wrap });
        Grid.SetColumn(titleStack, 0);
        headerGrid.Children.Add(titleStack);

        var rightHeader = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 16, 0) };
        rightHeader.Children.Add(_archVersionLabel);
        var cfgBtn = AiUi.SecondaryButton("Configurar IA");
        cfgBtn.Margin = new Thickness(12, 0, 0, 0);
        cfgBtn.Click += async (_, _) =>
        {
            AiSettingsWindow.ShowDialog();
            await LoadAiModelsAsync();
        };
        rightHeader.Children.Add(cfgBtn);
        Grid.SetColumn(rightHeader, 1);
        headerGrid.Children.Add(rightHeader);

        DockPanel.SetDock(headerGrid, Dock.Top);
        root.Children.Add(headerGrid);

        // Corpo principal: coluna esquerda (entradas) + coluna direita (4 cards / chat)
        var body = new Grid { Margin = new Thickness(12) };
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(340) });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var leftScroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        leftScroll.Content = BuildLeftPanel();
        Grid.SetColumn(leftScroll, 0);
        body.Children.Add(leftScroll);

        Grid.SetColumn(_mainTabs, 2);
        body.Children.Add(_mainTabs);

        root.Children.Add(body);
        return root;
    }

    private UIElement BuildLeftPanel()
    {
        var stack = new StackPanel();

        // Card 1: Origem do projeto
        var srcStack = new StackPanel();
        srcStack.Children.Add(new TextBlock { Text = "Base do estudo:", FontSize = 12, Foreground = AiUi.TitleFg });
        srcStack.Children.Add(_sourceCombo);
        var btnRow = new WrapPanel { Margin = new Thickness(0, 2, 0, 4) };
        _captureRevitBtn.Margin = new Thickness(0, 0, 6, 4);
        btnRow.Children.Add(_captureRevitBtn);
        btnRow.Children.Add(_importDwgBtn);
        srcStack.Children.Add(btnRow);
        srcStack.Children.Add(_sourceSummary);
        stack.Children.Add(AiUi.Card("1. Origem da Planta", srcStack));

        // Card 2: Imagens e PDFs de referencia
        var refStack = new StackPanel();
        var refBtns = new WrapPanel { Margin = new Thickness(0, 0, 0, 4) };
        var addBaseBtn = AiUi.SecondaryButton("+ Planta Base (Img/PDF)");
        addBaseBtn.Margin = new Thickness(0, 0, 6, 4);
        addBaseBtn.Click += async (_, _) => await AddReferenceFileAsync(ReferenceRole.BasePlan);
        var addStyleBtn = AiUi.SecondaryButton("+ Referência (Img/PDF)");
        addStyleBtn.Margin = new Thickness(0, 0, 6, 4);
        addStyleBtn.Click += async (_, _) => await AddReferenceFileAsync(ReferenceRole.StyleReference);
        var removeRefBtn = AiUi.SecondaryButton("Remover");
        removeRefBtn.Margin = new Thickness(0, 0, 6, 4);
        removeRefBtn.ToolTip = "Remove a imagem selecionada na lista (ou tecle Delete na lista).";
        removeRefBtn.Click += (_, _) => RemoveSelectedReference();
        var clearRefBtn = AiUi.SecondaryButton("Limpar");
        clearRefBtn.Margin = new Thickness(0, 0, 0, 4);
        clearRefBtn.ToolTip = "Remove todas as imagens de referência.";
        clearRefBtn.Click += (_, _) => { _references.Clear(); RefreshReferenceList(); };
        refBtns.Children.Add(addBaseBtn);
        refBtns.Children.Add(addStyleBtn);
        refBtns.Children.Add(removeRefBtn);
        refBtns.Children.Add(clearRefBtn);
        refStack.Children.Add(refBtns);
        _refList.KeyDown += (_, e) =>
        {
            if (e.Key == System.Windows.Input.Key.Delete) { e.Handled = true; RemoveSelectedReference(); }
        };
        refStack.Children.Add(_refList);
        refStack.Children.Add(AiUi.Note("Planta base = desenho a reconstruir em escala. Referência = inspiração de distribuição. PDFs entram com até 3 páginas.", new Thickness(0, 0, 0, 2)));
        refStack.Children.Add(new TextBlock { Text = "Escala / cota de referência (opcional):", FontSize = 11.5, Foreground = AiUi.MutedFg, Margin = new Thickness(0, 4, 0, 0) });
        _scaleHintBox.ToolTip = "Ex: largura total 10m x 7m, ou parede frontal = 6.5m";
        refStack.Children.Add(_scaleHintBox);
        stack.Children.Add(AiUi.Card("2. Imagens e PDFs de Referência", refStack));

        // Card 3: Briefing e Geracao
        var briefStack = new StackPanel();
        briefStack.Children.Add(new TextBlock { Text = "Programa de necessidades e restrições:", FontSize = 11.5, Foreground = AiUi.MutedFg, Margin = new Thickness(0, 0, 0, 4) });
        briefStack.Children.Add(_briefBox);

        var optsGrid = new Grid { Margin = new Thickness(0, 8, 0, 8) };
        optsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        optsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        optsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        optsGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        optsGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var countLabel = new TextBlock { Text = "Quantidade:", FontSize = 11.5, Foreground = AiUi.MutedFg, Margin = new Thickness(0, 0, 0, 2) };
        var modelLabel = new TextBlock { Text = "Modelo de IA:", FontSize = 11.5, Foreground = AiUi.MutedFg, Margin = new Thickness(0, 0, 0, 2) };
        Grid.SetColumn(countLabel, 0);
        Grid.SetColumn(modelLabel, 2);
        Grid.SetRow(_countCombo, 1);
        Grid.SetRow(_modelCombo, 1);
        Grid.SetColumn(_countCombo, 0);
        Grid.SetColumn(_modelCombo, 2);
        optsGrid.Children.Add(countLabel);
        optsGrid.Children.Add(modelLabel);
        optsGrid.Children.Add(_countCombo);
        optsGrid.Children.Add(_modelCombo);
        briefStack.Children.Add(optsGrid);

        var actionRow = new StackPanel { Orientation = Orientation.Horizontal };
        actionRow.Children.Add(_generateBtn);
        _cancelBtn.Margin = new Thickness(8, 0, 0, 0);
        actionRow.Children.Add(_cancelBtn);
        briefStack.Children.Add(actionRow);
        briefStack.Children.Add(_statusBox);

        stack.Children.Add(AiUi.Card("3. Briefing e Geração", briefStack));
        return stack;
    }

    private UIElement BuildGridTabContent()
    {
        _cardsGrid.Margin = new Thickness(4);
        _cardsGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        _cardsGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        _cardsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _cardsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        RenderEmptyCardsPlaceholder();
        return _cardsGrid;
    }

    private UIElement BuildFocusTabContent()
    {
        var grid = new Grid { Margin = new Thickness(4) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.35, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        // Esquerda do foco: Preview + Aba codigo .arch + Ambientes travados + Aplicar no Revit
        var leftDock = new DockPanel();

        var topBar = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        var titleBox = new StackPanel();
        titleBox.Children.Add(_focusTitle);
        titleBox.Children.Add(_focusStats);
        DockPanel.SetDock(titleBox, Dock.Left);
        topBar.Children.Add(titleBox);

        var topActions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        var revLabel = new TextBlock { Text = "Revisão:", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0), FontSize = 11.5, Foreground = AiUi.MutedFg };
        _openSvgBtn.Margin = new Thickness(8, 0, 0, 0);
        _revisionCombo.ToolTip = "Volta para uma versão anterior desta opção (as revisões ficam guardadas).";
        System.Windows.Automation.AutomationProperties.SetName(_revisionCombo, "Revisão da opção");
        topActions.Children.Add(revLabel);
        topActions.Children.Add(_revisionCombo);
        topActions.Children.Add(_openSvgBtn);
        DockPanel.SetDock(topActions, Dock.Right);
        topBar.Children.Add(topActions);

        DockPanel.SetDock(topBar, Dock.Top);
        leftDock.Children.Add(topBar);

        // Rodape de execucao no Revit
        var applyBar = new Border
        {
            Background = Brushes.White,
            BorderBrush = AiUi.CardBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10),
            Margin = new Thickness(0, 8, 0, 0),
        };
        var applyStack = new StackPanel();
        applyStack.Children.Add(new TextBlock { Text = "Travar ambientes ao editar no chat (opcional):", FontSize = 11.5, FontWeight = FontWeights.SemiBold, Foreground = AiUi.TitleFg });
        applyStack.Children.Add(AiUi.Note("A IA é instruída a não mudar posição nem medidas dos ambientes marcados.", new Thickness(0, 1, 0, 0)));
        applyStack.Children.Add(_lockRoomsEmpty);
        applyStack.Children.Add(_lockRoomsPanel);
        var execRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0) };
        execRow.Children.Add(_applyModeCombo);
        _applyRevitBtn.Margin = new Thickness(10, 0, 0, 0);
        execRow.Children.Add(_applyRevitBtn);
        applyStack.Children.Add(execRow);
        applyBar.Child = applyStack;
        DockPanel.SetDock(applyBar, Dock.Bottom);
        leftDock.Children.Add(applyBar);

        // Abas Preview Arquitetonico (PNG ArchLang) vs Mapa Moveis Revit vs Codigo .arch
        var viewTabs = new TabControl();
        RenderOptions.SetBitmapScalingMode(_focusPngImage, BitmapScalingMode.HighQuality);
        var pngBorder = new Border { Background = Brushes.White, BorderBrush = AiUi.CardBorder, BorderThickness = new Thickness(1), Padding = new Thickness(4), Child = _focusPngImage };
        viewTabs.Items.Add(new TabItem { Header = "Planta ArchLang", Content = pngBorder });

        var prevDock = new DockPanel();
        var legend = AiUi.Note("Azul = móvel existente do Revit (será movido) · Laranja = móvel novo (bloco) · Verde tracejado = ambiente travado", new Thickness(4, 4, 4, 4));
        DockPanel.SetDock(legend, Dock.Bottom);
        prevDock.Children.Add(legend);
        prevDock.Children.Add(_focusPreview);
        var prevBorder = new Border { Background = Brushes.White, BorderBrush = AiUi.CardBorder, BorderThickness = new Thickness(1), Child = prevDock };
        viewTabs.Items.Add(new TabItem { Header = "Prévia de móveis e ambientes", Content = prevBorder });

        var codeDock = new DockPanel();
        var codeBar = new DockPanel { Margin = new Thickness(0, 6, 0, 0) };
        _recompileBtn.HorizontalAlignment = HorizontalAlignment.Right;
        DockPanel.SetDock(_recompileBtn, Dock.Right);
        codeBar.Children.Add(_recompileBtn);
        codeBar.Children.Add(AiUi.Note("Edite à mão e recompile; cada recompilação vira uma revisão.", new Thickness(0, 0, 8, 0)));
        DockPanel.SetDock(codeBar, Dock.Bottom);
        codeDock.Children.Add(codeBar);
        codeDock.Children.Add(_archEditor);
        viewTabs.Items.Add(new TabItem { Header = "Código ArchLang (.arch)", Content = codeDock });

        leftDock.Children.Add(viewTabs);
        Grid.SetColumn(leftDock, 0);
        grid.Children.Add(leftDock);

        // Direita do foco: Chat iterativo da opcao selecionada
        var chatDock = new DockPanel();
        var chatHeader = new TextBlock
        {
            Text = "Chat de refinamento (aplica apenas nesta opção)",
            FontWeight = FontWeights.SemiBold,
            FontSize = 13,
            Foreground = AiUi.TitleFg,
            Margin = new Thickness(0, 0, 0, 6),
        };
        DockPanel.SetDock(chatHeader, Dock.Top);
        chatDock.Children.Add(chatHeader);

        var chatInputStack = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
        chatInputStack.Children.Add(new TextBlock { Text = "Seu pedido (Ctrl+Enter envia):", FontSize = 11.5, Foreground = AiUi.MutedFg, Margin = new Thickness(0, 0, 0, 3) });
        chatInputStack.Children.Add(_chatInput);
        var chatBtnRow = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 6, 0, 0) };
        chatBtnRow.Children.Add(_sendChatBtn);
        chatInputStack.Children.Add(chatBtnRow);
        DockPanel.SetDock(chatInputStack, Dock.Bottom);
        chatDock.Children.Add(chatInputStack);

        chatDock.Children.Add(_chatList);
        var chatCard = new Border
        {
            Background = Brushes.White,
            BorderBrush = AiUi.CardBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10),
            Child = chatDock,
        };
        Grid.SetColumn(chatCard, 2);
        grid.Children.Add(chatCard);

        return grid;
    }

    private void RenderEmptyCardsPlaceholder()
    {
        _cardsGrid.Children.Clear();
        for (var i = 0; i < 4; i++)
        {
            var card = new Border
            {
                Background = Brushes.White,
                BorderBrush = AiUi.CardBorder,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Margin = new Thickness(5),
                Padding = new Thickness(12),
                Child = new TextBlock
                {
                    Text = $"Opção {i + 1}\n\nEscolha a base do estudo, escreva o briefing e clique em \"Gerar Estudos de Layout\".",
                    Foreground = AiUi.MutedFg,
                    TextAlignment = TextAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextWrapping = TextWrapping.Wrap,
                },
            };
            Grid.SetRow(card, i / 2);
            Grid.SetColumn(card, i % 2);
            _cardsGrid.Children.Add(card);
        }
    }

    /// <summary>Quantas opcoes a geracao em andamento vai devolver (as que faltam aparecem como "gerando").</summary>
    private int _generatingSlots;

    private void RenderVariantCards()
    {
        _cardsGrid.Children.Clear();
        var slots = Math.Min(4, Math.Max(_variants.Count, _generatingSlots));
        for (var i = 0; i < slots; i++)
        {
            var v = _variants.FirstOrDefault(x => x.Index == i + 1) ?? (_generatingSlots == 0 && i < _variants.Count ? _variants[i] : null);
            if (v is null)
            {
                var pending = new Border
                {
                    Background = Brushes.White,
                    BorderBrush = AiUi.CardBorder,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(6),
                    Margin = new Thickness(5),
                    Padding = new Thickness(12),
                    Child = new TextBlock
                    {
                        Text = $"Opção {i + 1}\n\nGerando e conferindo no ArchLang…\nAparece aqui assim que ficar pronta.",
                        Foreground = AiUi.MutedFg,
                        TextAlignment = TextAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center,
                        TextWrapping = TextWrapping.Wrap,
                    },
                };
                Grid.SetRow(pending, i / 2);
                Grid.SetColumn(pending, i % 2);
                _cardsGrid.Children.Add(pending);
                continue;
            }
            var dock = new DockPanel();

            var top = new StackPanel { Margin = new Thickness(0, 0, 0, 6) };
            top.Children.Add(new TextBlock { Text = v.Title, FontWeight = FontWeights.SemiBold, FontSize = 13, Foreground = AiUi.TitleFg });
            var existCount = v.Plan?.Furniture.Count(f => f.ExistingRevitElementId.HasValue) ?? 0;
            var newCount = (v.Plan?.Furniture.Count ?? 0) - existCount;
            var scorePart = v.TasteScore.HasValue ? $"Nota {v.TasteScore:0}% · " : "";
            var warnPart = v.ErrorCount > 0
                ? $" · {v.ErrorCount} erro(s), {v.WarningCount} aviso(s)"
                : v.WarningCount > 0 ? $" · {v.WarningCount} aviso(s)" : " · sem avisos";
            var summaryText = v.Plan is not null
                ? $"{scorePart}{v.Plan.TotalAreaM2:0.0} m² · {v.Plan.Rooms.Count} ambientes · móveis: {existCount} existentes + {newCount} novos{warnPart}"
                : (v.ErrorMessage ?? "Não compilou. Abra no chat para pedir correção ou edite o código .arch.");
            top.Children.Add(new TextBlock
            {
                Text = summaryText,
                FontSize = 11,
                Foreground = v.IsValid ? (v.WarningCount == 0 ? AiUi.OkFg : AiUi.WarnFg) : AiUi.ErrFg,
                TextWrapping = TextWrapping.Wrap,
            });
            DockPanel.SetDock(top, Dock.Top);
            dock.Children.Add(top);

            var bottom = new WrapPanel { Margin = new Thickness(0, 6, 0, 0), HorizontalAlignment = HorizontalAlignment.Right };
            var chatBtn = AiUi.PrimaryButton("Escolher e refinar");
            chatBtn.ToolTip = "Abre esta opção na aba de chat para ajustes, revisões e execução no Revit.";
            chatBtn.Padding = new Thickness(10, 5, 10, 5);
            chatBtn.FontSize = 11.5;
            chatBtn.Click += (_, _) => OpenVariantInFocus(v);

            var svgBtn = AiUi.SecondaryButton("SVG");
            svgBtn.ToolTip = "Abre a planta desta opção em SVG no navegador.";
            svgBtn.IsEnabled = !string.IsNullOrWhiteSpace(v.SvgContent);
            svgBtn.Padding = new Thickness(8, 5, 8, 5);
            svgBtn.FontSize = 11.5;
            svgBtn.Margin = new Thickness(6, 0, 0, 0);
            svgBtn.Click += (_, _) => OpenSvgInBrowser(v);

            var applyBtn = AiUi.SecondaryButton("Aplicar no Revit");
            applyBtn.Padding = new Thickness(8, 5, 8, 5);
            applyBtn.FontSize = 11.5;
            applyBtn.Margin = new Thickness(6, 0, 0, 0);
            applyBtn.IsEnabled = v.Plan is not null && !_busy && !_applying;
            applyBtn.ToolTip = "Executa esta opção no Revit sem passar pelo chat.";
            applyBtn.Click += (_, _) => ApplyVariantToRevit(v);

            bottom.Children.Add(chatBtn);
            bottom.Children.Add(svgBtn);
            bottom.Children.Add(applyBtn);
            DockPanel.SetDock(bottom, Dock.Bottom);
            dock.Children.Add(bottom);

            UIElement previewVisual;
            var bmp = BytesToBitmap(v.PreviewPngBytes);
            if (bmp is not null)
            {
                var img = new Image { Source = bmp, Stretch = Stretch.Uniform, MinHeight = 160 };
                RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
                previewVisual = img;
            }
            else
            {
                var preview = new PlanCanvasPreview { MinHeight = 160 };
                preview.SetPlan(v.Plan, v.LockedRooms);
                previewVisual = preview;
            }
            dock.Children.Add(new Border { Background = Brushes.White, BorderBrush = AiUi.CardBorder, BorderThickness = new Thickness(1), Padding = new Thickness(2), Child = previewVisual });

            var card = new Border
            {
                Background = Brushes.White,
                BorderBrush = ReferenceEquals(v, _activeVariant) ? AiUi.PrimaryBg : AiUi.CardBorder,
                BorderThickness = new Thickness(ReferenceEquals(v, _activeVariant) ? 2 : 1),
                CornerRadius = new CornerRadius(6),
                Margin = new Thickness(5),
                Padding = new Thickness(10),
                Child = dock,
            };
            Grid.SetRow(card, i / 2);
            Grid.SetColumn(card, i % 2);
            _cardsGrid.Children.Add(card);
        }
    }

    private void OpenVariantInFocus(LayoutVariant variant)
    {
        _activeVariant = variant;
        RefreshFocusPanel();
        RenderVariantCards();
        _mainTabs.SelectedItem = _focusTab;
    }

    private void RefreshFocusPanel()
    {
        var v = _activeVariant;
        if (v is null)
        {
            // Estado vazio: nada para refinar ainda.
            _focusTitle.Text = "Nenhuma opção escolhida";
            _focusStats.Text = "Gere os estudos e clique em \"Escolher e refinar\" numa das opções.";
            _focusPngImage.Source = null;
            _focusPreview.SetPlan(null);
            _archEditor.Text = "";
            _lockRoomsPanel.Children.Clear();
            _lockRoomsEmpty.Visibility = Visibility.Visible;
            _revisionCombo.Items.Clear();
            _chatList.Items.Clear();
            UpdateActionStates();
            return;
        }

        _focusTitle.Text = v.Title;
        _focusStats.Text = BuildFocusStats(v);
        _focusPngImage.Source = BytesToBitmap(v.PreviewPngBytes);
        _focusPreview.SetPlan(v.Plan, v.LockedRooms);
        _archEditor.Text = v.ArchSource;
        RebuildLockRooms(v);

        // Revisoes (sem disparar a troca de revisao enquanto a lista e montada)
        _suppressRevisionChange = true;
        try
        {
            _revisionCombo.Items.Clear();
            foreach (var rev in v.Revisions)
                _revisionCombo.Items.Add($"Rev {rev.RevisionNumber}: {rev.Note}");
            if (_revisionCombo.Items.Count > 0)
                _revisionCombo.SelectedIndex = _revisionCombo.Items.Count - 1;
        }
        finally
        {
            _suppressRevisionChange = false;
        }

        // Historico do chat (exibe mensagens de usuario e resumo das respostas)
        _chatList.Items.Clear();
        var firstUser = true;
        foreach (var m in v.ChatHistory.Where(m => m.Role != "system"))
        {
            var isUser = m.Role == "user";
            string previewText;
            if (isUser && firstUser)
            {
                // A 1a mensagem e o prompt tecnico inteiro (briefing + diretriz + base); mostra so o resumo.
                previewText = $"Pedido inicial do estudo \"{v.Title}\" (briefing + diretriz da opção).";
                firstUser = false;
            }
            else if (isUser)
            {
                previewText = m.Content.Trim();
            }
            else
            {
                previewText = "Layout atualizado e compilado no ArchLang.";
            }
            if (previewText.Length > 260) previewText = previewText[..260] + "…";
            _chatList.Items.Add(new ListBoxItem
            {
                Content = new TextBlock
                {
                    Text = (isUser ? "Você: " : "IA: ") + previewText,
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = isUser ? AiUi.TitleFg : AiUi.InfoFg,
                    Margin = new Thickness(2, 3, 2, 3),
                },
            });
        }
        if (_chatList.Items.Count == 0)
            _chatList.Items.Add(new ListBoxItem { Content = AiUi.Note("Ainda sem conversa. Escreva abaixo o que mudar nesta opção.", new Thickness(2)), IsEnabled = false });
        _chatList.ScrollIntoView(_chatList.Items[^1]);

        UpdateActionStates();
    }

    private static string BuildFocusStats(LayoutVariant v)
    {
        if (v.Plan is null)
            return v.ErrorMessage ?? "Sem compilação válida. Peça uma correção no chat ou edite o código .arch.";
        var scorePart = v.TasteScore.HasValue ? $"Nota {v.TasteScore:0}% · " : "";
        var diag = v.ErrorCount > 0 ? $"{v.ErrorCount} erro(s), {v.WarningCount} aviso(s)" : $"{v.WarningCount} aviso(s)";
        return $"{scorePart}{v.Plan.TotalAreaM2:0.0} m² · {v.Plan.Rooms.Count} ambientes · {v.Plan.Walls.Count} paredes · {v.Plan.Furniture.Count} móveis · {diag}";
    }

    private void RebuildLockRooms(LayoutVariant v)
    {
        _lockRoomsPanel.Children.Clear();
        var rooms = v.Plan?.Rooms ?? [];
        _lockRoomsEmpty.Visibility = rooms.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var r in rooms)
        {
            var cb = new CheckBox
            {
                Content = string.IsNullOrWhiteSpace(r.Label) ? r.Id : r.Label,
                IsChecked = v.LockedRooms.Contains(r.Id),
                Margin = new Thickness(0, 2, 10, 2),
                FontSize = 11.5,
                ToolTip = $"Travar \"{r.Label}\" ({r.AreaM2:0.0} m²) nas próximas alterações pelo chat.",
            };
            var roomId = r.Id;
            cb.Checked += (_, _) => { v.LockedRooms.Add(roomId); _focusPreview.SetPlan(v.Plan, v.LockedRooms); };
            cb.Unchecked += (_, _) => { v.LockedRooms.Remove(roomId); _focusPreview.SetPlan(v.Plan, v.LockedRooms); };
            _lockRoomsPanel.Children.Add(cb);
        }
    }

    private bool _suppressRevisionChange;

    private void OnRevisionSelected()
    {
        if (_suppressRevisionChange || _activeVariant is null) return;
        var v = _activeVariant;
        var idx = _revisionCombo.SelectedIndex;
        if (idx < 0 || idx >= v.Revisions.Count) return;
        var rev = v.Revisions[idx];
        v.ArchSource = rev.ArchSource;
        v.SvgContent = rev.SvgContent;
        v.PreviewPngBytes = rev.PreviewPngBytes;
        v.Plan = rev.Plan;
        v.Diagnostics = rev.Diagnostics.ToList();
        v.TasteScore = rev.TasteScore;
        v.TasteAdvice = [];
        // A revisao nao guarda a mensagem de erro: sem planta, mostra a dica padrao em vez de um erro de outra revisao.
        v.ErrorMessage = rev.Plan is null ? "Esta revisão não compilou." : null;
        _focusStats.Text = BuildFocusStats(v);
        _focusPngImage.Source = BytesToBitmap(rev.PreviewPngBytes);
        _focusPreview.SetPlan(rev.Plan, v.LockedRooms);
        _archEditor.Text = rev.ArchSource;
        RebuildLockRooms(v);
        RenderVariantCards();
        UpdateActionStates();
    }

    private void UpdateSourceControlsVisibility()
    {
        var idx = _sourceCombo.SelectedIndex;
        _captureRevitBtn.Visibility = idx == 0 ? Visibility.Visible : Visibility.Collapsed;
        _importDwgBtn.Visibility = idx == 3 ? Visibility.Visible : Visibility.Collapsed;
        _sourceSummary.Text = idx switch
        {
            0 => _revitSnapshot is { } r
                ? DescribeRevitSnapshot(r)
                : "Abra uma planta de piso no Revit e clique em \"Capturar planta ativa do Revit\".",
            1 => "A IA cria a planta só a partir do briefing (card 3).",
            2 => _references.Any(r => r.Role == ReferenceRole.BasePlan)
                ? "A planta base do card 2 será reconstruída em escala."
                : "Adicione a planta em \"+ Planta Base\" no card 2 (imagem ou PDF).",
            3 => _cadSnapshot is { } c
                ? DescribeCadSnapshot(c)
                : "Clique em \"Importar DWG / DXF…\" para ler as linhas do desenho.",
            _ => "",
        };
    }

    private static string DescribeRevitSnapshot(RevitProjectSnapshot snap) =>
        $"Capturado: {snap.SourceName} ({snap.LevelName}) — {snap.Walls.Count} paredes, {snap.Openings.Count} portas/janelas, {snap.Rooms.Count} ambientes e {snap.Furniture.Count} móveis (medidas exatas).";

    private static string DescribeCadSnapshot(RevitProjectSnapshot snap) =>
        $"CAD importado: {snap.SourceName} — {snap.Walls.Count} linhas usadas, {snap.BoundsWidthMm / 1000.0:0.0} m × {snap.BoundsHeightMm / 1000.0:0.0} m.";

    private void CaptureActiveRevitPlan()
    {
        if (_reading) return;
        SetReading(true);
        SetStatus("Capturando planta ativa do Revit…", StatusKind.Info, busy: true);
        try
        {
            RevitDispatcher.Post(app =>
            {
                try
                {
                    var snap = ProjectExtractor.ExtractActiveView(app);
                    Dispatcher.Invoke(() =>
                    {
                        SetReading(false);
                        _revitSnapshot = snap;
                        UpdateSourceControlsVisibility();
                        SetStatus($"Planta capturada: {snap.Furniture.Count} móveis existentes mapeados.", StatusKind.Ok);
                    });
                }
                catch (Exception ex)
                {
                    Dispatcher.Invoke(() => { SetReading(false); SetStatus(ex.Message, StatusKind.Error); });
                }
            });
        }
        catch (Exception ex)
        {
            SetReading(false);
            SetStatus(ex.Message, StatusKind.Error);
        }
    }

    // Captura/importacao em andamento: os dois botoes ficam desligados para um 2o clique nao enfileirar outra leitura.
    private bool _reading;

    private void SetReading(bool reading)
    {
        _reading = reading;
        _captureRevitBtn.IsEnabled = !reading;
        _importDwgBtn.IsEnabled = !reading;
    }

    private void ImportCadFile()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Selecionar planta DWG ou DXF",
            Filter = "Arquivos CAD (*.dwg;*.dxf)|*.dwg;*.dxf|DXF (*.dxf)|*.dxf|DWG (*.dwg)|*.dwg",
        };
        if (dlg.ShowDialog(this) != true) return;

        var path = dlg.FileName;
        if (_reading) return;
        SetReading(true);
        SetStatus($"Lendo geometria de {Path.GetFileName(path)}…", StatusKind.Info, busy: true);
        try
        {
            RevitDispatcher.Post(app =>
            {
                try
                {
                    var snap = ProjectExtractor.ExtractFromCadFile(app, path);
                    Dispatcher.Invoke(() =>
                    {
                        SetReading(false);
                        _cadSnapshot = snap;
                        UpdateSourceControlsVisibility();
                        SetStatus("Geometria do CAD lida. Escreva o briefing e gere os estudos.", StatusKind.Ok);
                    });
                }
                catch (Exception ex)
                {
                    Dispatcher.Invoke(() => { SetReading(false); SetStatus(ex.Message, StatusKind.Error); });
                }
            });
        }
        catch (Exception ex)
        {
            SetReading(false);
            SetStatus(ex.Message, StatusKind.Error);
        }
    }

    private async Task AddReferenceFileAsync(ReferenceRole role)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = role == ReferenceRole.BasePlan ? "Selecionar planta base (imagem ou PDF)" : "Selecionar imagem ou PDF de referência",
            Filter = "Imagens e PDF (*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.tif;*.tiff;*.pdf)|*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.tif;*.tiff;*.pdf",
            Multiselect = true,
        };
        if (dlg.ShowDialog(this) != true) return;

        SetStatus("Carregando imagem/PDF de referência…", StatusKind.Info, busy: true);
        var failed = new List<string>();
        foreach (var file in dlg.FileNames)
        {
            try
            {
                var loaded = await Task.Run(() => PdfAndImageLoader.LoadFileAsync(file, role));
                _references.AddRange(loaded);
            }
            catch (Exception ex)
            {
                // Um arquivo ruim nao descarta os outros que ja foram escolhidos.
                failed.Add($"{Path.GetFileName(file)}: {ex.Message}");
            }
        }
        RefreshReferenceList();
        if (failed.Count > 0)
            SetStatus($"Não foi possível carregar {failed.Count} arquivo(s):\n{string.Join("\n", failed)}", StatusKind.Error);
        else
            SetStatus($"{_references.Count} imagem(ns) de referência pronta(s).", StatusKind.Ok);
    }

    private void RemoveSelectedReference()
    {
        var idx = _refList.SelectedIndex;
        if (idx < 0 || idx >= _references.Count)
        {
            SetStatus("Selecione na lista a imagem que quer remover.", StatusKind.Warn);
            return;
        }
        _references.RemoveAt(idx);
        RefreshReferenceList();
    }

    private void RefreshReferenceList()
    {
        _refList.Items.Clear();
        foreach (var r in _references)
        {
            var tag = r.Role == ReferenceRole.BasePlan ? "[Planta base]" : "[Referência]";
            _refList.Items.Add($"{tag} {r.Label} ({Math.Max(1, r.Bytes.Length / 1024)} KB)");
        }
        if (_references.Count == 0)
            _refList.Items.Add(new ListBoxItem { Content = "Nenhuma imagem adicionada.", IsEnabled = false, Foreground = AiUi.MutedFg });
        UpdateSourceControlsVisibility();
    }

    private async Task RefreshArchLangStatusAsync()
    {
        // GetStatus roda `node -v` (ate 5 s): fora da thread da interface para a janela nao congelar ao abrir.
        var st = await Task.Run(() => _archLang.GetStatus());
        _archVersionLabel.Text = ArchLangRunner.Describe(st);
        _archVersionLabel.ToolTip = st.InstalledLocally
            ? $"Compilador de plantas que vem com o Gestão BIM ({st.InstallDir}). Ele é atualizado junto com o plugin."
            : ArchLangRunner.MissingMessage;
        if (!st.InstalledLocally || !st.NodeAvailable)
            SetStatus(ArchLangRunner.MissingMessage, StatusKind.Error);
    }

    private async Task LoadAiModelsAsync()
    {
        try
        {
            using var conn = await AiService.ConnectAsync();
            var previous = _modelCombo.SelectedItem as string;
            _modelCombo.Items.Clear();
            var textModels = conn.Models.Where(m => !AiUi.LooksLikeImageModel(m)).ToList();
            if (textModels.Count == 0) textModels = conn.Models.ToList();
            foreach (var m in textModels) _modelCombo.Items.Add(m);
            if (previous is not null && _modelCombo.Items.Contains(previous))
                _modelCombo.SelectedItem = previous;
            else if (!string.IsNullOrWhiteSpace(conn.PlanModel) && _modelCombo.Items.Contains(conn.PlanModel))
                _modelCombo.SelectedItem = conn.PlanModel;
            else if (_modelCombo.Items.Count > 0)
                _modelCombo.SelectedIndex = 0;
        }
        catch (Exception ex)
        {
            SetStatus($"IA ainda não conectada: {ex.Message}\nUse \"Configurar IA\" no topo da janela.", StatusKind.Warn);
        }
    }

    private async Task GenerateStudiesAsync()
    {
        if (_busy) return;
        var sourceKind = _sourceCombo.SelectedIndex switch
        {
            0 => LayoutSourceKind.ExistingRevit,
            1 => LayoutSourceKind.FromScratch,
            2 => LayoutSourceKind.FromImage,
            3 => LayoutSourceKind.FromDwg,
            _ => LayoutSourceKind.FromScratch,
        };

        if (sourceKind == LayoutSourceKind.ExistingRevit && _revitSnapshot is null)
        {
            SetStatus("Clique em \"Capturar planta ativa do Revit\" primeiro (ou troque a base para \"Criar do zero\").", StatusKind.Warn);
            return;
        }
        if (sourceKind == LayoutSourceKind.FromDwg && _cadSnapshot is null)
        {
            SetStatus("Clique em \"Importar DWG / DXF…\" primeiro para ler o desenho.", StatusKind.Warn);
            return;
        }
        if (sourceKind == LayoutSourceKind.FromImage && _references.Count == 0)
        {
            SetStatus("Adicione pelo menos uma imagem ou PDF em \"2. Imagens e PDFs de referência\".", StatusKind.Warn);
            return;
        }
        if (sourceKind == LayoutSourceKind.FromScratch && string.IsNullOrWhiteSpace(_briefBox.Text))
        {
            SetStatus("Escreva o briefing (ambientes, áreas, restrições) para criar do zero.", StatusKind.Warn);
            return;
        }

        // Gerar de novo troca todas as opcoes: avisa antes de perder ajustes feitos no chat ou no codigo .arch.
        var refined = _variants.Count(v => v.Revisions.Count > 1);
        if (refined > 0 && !Dialogs.Alert(
                $"Gerar de novo substitui os estudos atuais. {refined} opção(ões) já tem ajustes feitos no chat ou no código .arch, que serão perdidos.\n\nGerar novos estudos mesmo assim?",
                LayoutFlow.Title, ask: true))
            return;

        var count = _countCombo.SelectedIndex switch { 1 => 2, 2 => 1, _ => 4 };
        var snapshot = sourceKind switch
        {
            LayoutSourceKind.ExistingRevit => _revitSnapshot,
            LayoutSourceKind.FromDwg => _cadSnapshot,
            _ => null,
        };
        _cts = new CancellationTokenSource();
        SetBusy(true);
        SetStatus($"Conectando à IA e gerando {count} estudo(s) em paralelo via ArchLang…", StatusKind.Info, busy: true);

        try
        {
            using var conn = await AiService.ConnectAsync(_cts.Token);
            var model = _modelCombo.SelectedItem as string ?? conn.PlanModel;
            if (string.IsNullOrWhiteSpace(model))
                throw new InvalidOperationException(AiService.NoModelsMessage);

            var orchestrator = new LayoutStudyOrchestrator(conn.Client, _archLang, model);
            var request = new StudyRequest(
                SourceKind: sourceKind,
                UserBrief: _briefBox.Text.Trim(),
                Snapshot: snapshot,
                BaseArchCode: null,
                References: _references.ToList(),
                ReferenceScaleHint: _scaleHintBox.Text.Trim(),
                VariantCount: count,
                Theme: "presentation");

            var started = DateTime.Now;
            var progress = new Progress<string>(m => SetStatus($"{m}\n({(DateTime.Now - started).TotalMinutes:0.0} min — modelos maiores levam alguns minutos por opção)", StatusKind.Info, busy: true));
            _variants = [];
            _activeVariant = null;
            _generatingSlots = count;
            RenderVariantCards();
            RefreshFocusPanel();
            _mainTabs.SelectedItem = _gridTab;
            var ready = new Progress<LayoutVariant>(v =>
            {
                if (_variants.Any(x => x.Index == v.Index)) return;
                _variants.Add(v);
                RenderVariantCards();
            });
            var results = await orchestrator.GenerateStudiesAsync(request, progress, _cts.Token, ready);

            _generatingSlots = 0;
            _variants = results.ToList();
            _studySnapshot = snapshot;
            _activeVariant = _variants.FirstOrDefault(v => v.IsValid) ?? _variants.FirstOrDefault();
            RenderVariantCards();
            RefreshFocusPanel();
            _mainTabs.SelectedItem = _gridTab;

            var okCount = _variants.Count(v => v.IsValid);
            SetStatus(okCount > 0
                    ? $"Pronto: {okCount} de {_variants.Count} estudo(s) compilado(s). Escolha uma opção para refinar no chat ou aplicar no Revit."
                    : $"Nenhum dos {_variants.Count} estudo(s) compilou. Veja o motivo em cada card, ajuste o briefing e gere de novo.",
                okCount > 0 ? StatusKind.Ok : StatusKind.Warn);
        }
        catch (OperationCanceledException)
        {
            SetStatus(_variants.Count > 0
                ? $"Geração cancelada. {_variants.Count} opção(ões) já prontas continuam na tela."
                : "Geração cancelada.", StatusKind.Warn);
        }
        catch (Exception ex)
        {
            SetStatus(ex.Message, StatusKind.Error);
        }
        finally
        {
            _generatingSlots = 0;
            _variants = _variants.OrderBy(v => v.Index).ToList();
            _activeVariant ??= _variants.FirstOrDefault(v => v.IsValid) ?? _variants.FirstOrDefault();
            if (_variants.Count > 0) RenderVariantCards(); else RenderEmptyCardsPlaceholder();
            RefreshFocusPanel();
            SetBusy(false);
            _cts?.Dispose();
            _cts = null;
        }
    }

    private async Task SendChatRefinementAsync()
    {
        if (_busy) return;
        var variant = _activeVariant;
        if (variant is null)
        {
            SetStatus("Escolha primeiro uma opção na aba \"Estudos gerados\".", StatusKind.Warn);
            return;
        }
        var msg = _chatInput.Text.Trim();
        if (string.IsNullOrWhiteSpace(msg))
        {
            SetStatus("Escreva o que a IA deve mudar nesta opção.", StatusKind.Warn);
            _chatInput.Focus();
            return;
        }

        _cts = new CancellationTokenSource();
        SetBusy(true);
        SetStatus($"Refinando \"{variant.Title}\" via chat…", StatusKind.Info, busy: true);
        try
        {
            using var conn = await AiService.ConnectAsync(_cts.Token);
            var model = _modelCombo.SelectedItem as string ?? conn.PlanModel;
            if (string.IsNullOrWhiteSpace(model))
                throw new InvalidOperationException(AiService.NoModelsMessage);
            var orchestrator = new LayoutStudyOrchestrator(conn.Client, _archLang, model);
            var progress = new Progress<string>(m => SetStatus(m, StatusKind.Info, busy: true));

            await orchestrator.RefineVariantByChatAsync(variant, msg, null, "presentation", progress, _cts.Token);
            _chatInput.Clear();
            RefreshFocusPanel();
            RenderVariantCards();
            SetStatus(variant.IsValid
                    ? "Alteração aplicada e validada no ArchLang."
                    : (variant.ErrorMessage ?? "A alteração não compilou.") + "\nVolte para a revisão anterior na lista \"Revisão\" se preferir.",
                variant.IsValid ? StatusKind.Ok : StatusKind.Warn);
        }
        catch (OperationCanceledException)
        {
            SetStatus("Alteração cancelada.", StatusKind.Warn);
        }
        catch (Exception ex)
        {
            SetStatus(ex.Message, StatusKind.Error);
        }
        finally
        {
            SetBusy(false);
            _cts?.Dispose();
            _cts = null;
        }
    }

    private async Task RecompileEditedArchAsync()
    {
        if (_busy) return;
        var variant = _activeVariant;
        if (variant is null) return;
        var source = _archEditor.Text;
        if (string.IsNullOrWhiteSpace(source))
        {
            SetStatus("O código .arch está vazio.", StatusKind.Warn);
            return;
        }

        SetBusy(true);
        SetStatus("Recompilando o código ArchLang editado…", StatusKind.Info, busy: true);
        try
        {
            var res = await _archLang.CompileAsync(source, "presentation");
            variant.ArchSource = res.ArchSource;
            variant.SvgContent = res.SvgContent;
            variant.PreviewPngBytes = res.PreviewPngBytes;
            variant.Plan = res.Plan;
            variant.Diagnostics = res.Diagnostics.ToList();
            variant.TasteScore = res.TasteScore;
            variant.TasteAdvice = res.TasteAdvice.ToList();
            variant.ErrorMessage = res.Ok ? null : LayoutStudyOrchestrator.DescribeCompileFailure(res);
            variant.Revisions.Add(new VariantRevision(
                variant.Revisions.Count + 1, "Edição manual .arch", res.ArchSource, res.SvgContent, res.PreviewPngBytes, res.Plan, res.Diagnostics, res.TasteScore, DateTime.UtcNow));
            RefreshFocusPanel();
            RenderVariantCards();
            SetStatus(res.Ok ? "Código recompilado com sucesso." : $"O .arch não compilou:\n{variant.ErrorMessage}", res.Ok ? StatusKind.Ok : StatusKind.Error);
        }
        catch (Exception ex)
        {
            SetStatus(ex.Message, StatusKind.Error);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void OpenSvgInBrowser(LayoutVariant? variant)
    {
        if (variant is null || string.IsNullOrWhiteSpace(variant.SvgContent))
        {
            SetStatus("Esta opção ainda não possui um SVG compilado.", StatusKind.Warn);
            return;
        }
        try
        {
            var path = Path.Combine(Path.GetTempPath(), $"gblayout_opcao_{variant.Index}.svg");
            File.WriteAllText(path, variant.SvgContent, new System.Text.UTF8Encoding(false));
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            // Sem programa associado a .svg (ou arquivo em uso) nao pode derrubar a janela.
            SetStatus($"Não foi possível abrir o SVG: {ex.Message}", StatusKind.Error);
        }
    }

    private void ApplyVariantToRevit(LayoutVariant? variant)
    {
        if (_applying || _busy) return;
        if (variant?.Plan is null)
        {
            SetStatus("Escolha uma opção que compilou antes de executar no Revit.", StatusKind.Warn);
            return;
        }

        var mode = _applyModeCombo.SelectedIndex == 1 ? LayoutApplyMode.NewDesignOption : LayoutApplyMode.ActiveViewDirect;
        var modeDesc = mode == LayoutApplyMode.NewDesignOption
            ? "na Opção de Projeto ativa (os móveis existentes ficam no lugar)"
            : "diretamente na planta ativa (1 Ctrl+Z desfaz tudo)";
        var errNote = variant.ErrorCount > 0 ? $"\n\nAtenção: esta opção tem {variant.ErrorCount} erro(s) de validação do ArchLang." : "";
        if (ReferenceEquals(variant, _activeVariant) && HasUncompiledArchEdits(variant))
            errNote += "\n\nO código .arch foi editado e não foi recompilado: o Revit vai receber a última versão compilada. " +
                       "Para usar a edição, cancele e clique em \"Recompilar código .arch\".";

        if (!Dialogs.Alert($"Executar \"{variant.Title}\" no Revit {modeDesc}?{errNote}", LayoutFlow.Title, ask: true))
            return;

        _applying = true;
        UpdateActionStates();
        RenderVariantCards();
        SetStatus("Executando planta aprovada no Revit…", StatusKind.Info, busy: true);
        var plan = variant.Plan;
        var snap = _studySnapshot;
        var title = variant.Title;

        try
        {
            RevitDispatcher.Post(app =>
            {
                try
                {
                    var report = LayoutExecutor.Execute(app, plan, snap, mode, title);
                    Dispatcher.Invoke(() =>
                    {
                        FinishApplying();
                        var optNote = report.DesignOptionName is not null ? $"\nOpção de Projeto: {report.DesignOptionName}" : "";
                        var keptNote = report.ExistingElementsKept > 0 ? $"\n• Já existentes no projeto (não duplicados): {report.ExistingElementsKept}" : "";
                        var warnNote = report.Warnings.Count > 0
                            ? $"\n\nAvisos ({report.Warnings.Count}):\n- {string.Join("\n- ", report.Warnings.Take(5))}{(report.Warnings.Count > 5 ? "\n…" : "")}"
                            : "";
                        var msg = $"Planta executada no Revit.{optNote}\n" +
                                  $"• Paredes criadas: {report.WallsCreated}{(report.ExistingWallsDemolished > 0 ? $" · Existentes marcadas como demolidas: {report.ExistingWallsDemolished}" : "")}\n" +
                                  $"• Portas: {report.DoorsCreated} · Janelas: {report.WindowsCreated} · Ambientes: {report.RoomsCreated}\n" +
                                  $"• Móveis existentes movidos: {report.ExistingFurnitureMoved} · Blocos de móveis novos: {report.NewFurnitureBlocksCreated}{keptNote}{warnNote}";
                        SetStatus(msg, report.Warnings.Count == 0 ? StatusKind.Ok : StatusKind.Warn);
                        Dialogs.Alert(msg, LayoutFlow.Title);
                    });
                }
                catch (Exception ex)
                {
                    Dispatcher.Invoke(() =>
                    {
                        FinishApplying();
                        SetStatus($"Erro ao executar no Revit: {ex.Message}", StatusKind.Error);
                    });
                }
            });
        }
        catch (Exception ex)
        {
            FinishApplying();
            SetStatus($"Erro ao executar no Revit: {ex.Message}", StatusKind.Error);
        }
    }

    /// <summary>O texto do editor .arch difere do codigo que gerou a planta atual (ignora so quebras de linha e espacos nas pontas).</summary>
    private bool HasUncompiledArchEdits(LayoutVariant v)
    {
        static string Norm(string? t) => (t ?? "").Replace("\r\n", "\n").Trim();
        return !string.Equals(Norm(_archEditor.Text), Norm(v.ArchSource), StringComparison.Ordinal);
    }

    private void FinishApplying()
    {
        _applying = false;
        UpdateActionStates();
        RenderVariantCards();
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        _cancelBtn.IsEnabled = busy;
        UpdateActionStates();
        if (_variants.Count > 0) RenderVariantCards();
    }

    /// <summary>Liga/desliga os botoes conforme ha opcao ativa, planta compilada e trabalho em andamento.</summary>
    private void UpdateActionStates()
    {
        var idle = !_busy && !_applying;
        var v = _activeVariant;
        _generateBtn.IsEnabled = idle;
        _sendChatBtn.IsEnabled = idle && v is not null;
        _chatInput.IsEnabled = v is not null;
        _recompileBtn.IsEnabled = idle && v is not null;
        _applyRevitBtn.IsEnabled = idle && v?.Plan is not null;
        _openSvgBtn.IsEnabled = !string.IsNullOrWhiteSpace(v?.SvgContent);
        _revisionCombo.IsEnabled = idle && v is { Revisions.Count: > 1 };
    }

    private static BitmapImage? BytesToBitmap(byte[]? pngBytes)
    {
        if (pngBytes is null || pngBytes.Length == 0) return null;
        try
        {
            using var ms = new MemoryStream(pngBytes);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private void SetStatus(string message, StatusKind kind, bool busy = false) =>
        AiUi.SetStatus(_statusBox, _statusText, _statusBar, message, kind, busy);
}
