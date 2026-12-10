using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using Gestaobim.Ai;
using Gestaobim.Ai.Revit;
using Gestaobim.Cotas.Core;
using Gestaobim.Cotas.Revit;

namespace Gestaobim.Cotas.UI;

/// <summary>O que o usuario aprovou: o plano, o resultado do solver e as cadeias marcadas.</summary>
public sealed class CotasChoice
{
    public required PlanOutcome Plan { get; init; }
    public required SolverResult Result { get; init; }
    public required IReadOnlyList<PlacedChain> Selected { get; init; }
    public required RuleProfile Rules { get; init; }
}

/// <summary>
/// Janela do GB Cotas: visual moderno em cards, cancelamento seguro ao fechar, selecao rapida de cadeias
/// e preview antes de gravar cotas nativas no Revit.
/// </summary>
public static class CotasWindow
{
    /// <summary>O modelo escolhido na ultima cotagem desta sessao do Revit (a lista volta nele).</summary>
    private static string? _lastModel;

    public static CotasChoice? Show(Extraction extraction, RuleProfile rules, string viewName)
    {
        var summary = extraction.Summary;
        using var windowCts = new CancellationTokenSource();
        var closed = false;

        var content = new StackPanel { Margin = new Thickness(16, 14, 16, 14) };

        foreach (var warning in extraction.Warnings)
        {
            content.Children.Add(new Border
            {
                Background = AiUi.WarnBg,
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(10, 6, 10, 6),
                Margin = new Thickness(0, 0, 0, 8),
                Child = new TextBlock { Text = warning, FontSize = 11.5, Foreground = AiUi.WarnFg, TextWrapping = TextWrapping.Wrap },
            });
        }

        if (rules.UseWallCore)
        {
            content.Children.Add(new Border
            {
                Background = AiUi.WarnBg,
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(10, 6, 10, 6),
                Margin = new Thickness(0, 0, 0, 8),
                Child = new TextBlock
                {
                    Text = "Núcleo de parede está ligado no perfil. A API do Revit não expõe as faces do núcleo: onde o eixo não puder ser lido, a cota usa a face do acabamento.",
                    FontSize = 11.5,
                    Foreground = AiUi.WarnFg,
                    TextWrapping = TextWrapping.Wrap,
                },
            });
        }

        // Card 1: Pedido e planejamento
        var reqPanel = new StackPanel();
        var requestLabel = new Label
        {
            Content = "_Pedido (a IA lê o texto; as regras usam só os nomes de ambientes citados):",
            Padding = new Thickness(0, 0, 0, 4),
            Foreground = AiUi.TitleFg,
        };
        reqPanel.Children.Add(requestLabel);
        var request = new TextBox
        {
            Text = "Cotar as fachadas em três linhas (vãos, eixos e total) no padrão do escritório.",
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            Height = 56,
            Padding = new Thickness(6),
            BorderBrush = AiUi.SecondaryBorder,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        requestLabel.Target = request;
        AutomationProperties.SetName(request, "Pedido de cotagem");
        reqPanel.Children.Add(request);

        reqPanel.Children.Add(AiUi.Note("Escolha quem planeja: as regras do escritório (offline e determinísticas) ou a IA. A IA só escolhe quais referências formam cada cadeia; posições, afastamentos e colisões continuam sendo do programa."));

        var planRules = AiUi.PrimaryButton("Cotar com regras");
        planRules.Margin = new Thickness(0, 0, 8, 0);
        planRules.ToolTip = "Planeja com o perfil do escritório, sem chamar a IA. Cote os ambientes citados no pedido pelo nome.";
        var planAi = AiUi.PrimaryButton("Planejar com IA");
        planAi.Margin = new Thickness(0, 0, 8, 0);
        planAi.ToolTip = "A IA escolhe as cadeias (inclusive de ambientes) e as regras completam o que faltar.";
        var configBtn = AiUi.SecondaryButton("Configurar IA…");
        var planRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 0) };
        planRow.Children.Add(planRules);
        planRow.Children.Add(planAi);
        planRow.Children.Add(configBtn);
        reqPanel.Children.Add(planRow);

        // Modelo da IA: sem esta lista, a cotagem usava sempre o modelo padrao, e uma cota estourada so caia nas regras.
        var modelRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
        var modelLabel = new Label { Content = "_Modelo da IA:", Padding = new Thickness(0, 3, 6, 0), Foreground = AiUi.TitleFg };
        var modelCombo = new ComboBox { MinWidth = 260, IsEnabled = false };
        modelLabel.Target = modelCombo;
        AutomationProperties.SetName(modelCombo, "Modelo da IA");
        modelCombo.Items.Add("(conectando…)");
        modelCombo.SelectedIndex = 0;
        modelRow.Children.Add(modelLabel);
        modelRow.Children.Add(modelCombo);
        reqPanel.Children.Add(modelRow);

        var (statusBox, statusText, statusBar) = AiUi.StatusBanner();
        reqPanel.Children.Add(statusBox);
        content.Children.Add(AiUi.Card("O que cotar", reqPanel));

        // Card 2: Cadeias planejadas
        var listPanel = new StackPanel();
        var selectAll = AiUi.SecondaryButton("Marcar todas");
        selectAll.Padding = new Thickness(8, 3, 8, 3);
        selectAll.FontSize = 11.5;
        selectAll.Margin = new Thickness(0, 0, 6, 0);
        var selectNone = AiUi.SecondaryButton("Desmarcar todas");
        selectNone.Padding = new Thickness(8, 3, 8, 3);
        selectNone.FontSize = 11.5;
        var selRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 6), Visibility = Visibility.Collapsed };
        selRow.Children.Add(selectAll);
        selRow.Children.Add(selectNone);
        listPanel.Children.Add(selRow);

        var preview = new PlanPreview(new ExtractionView(extraction.Segments, summary.AllRooms))
        {
            Height = 230,
            Background = AiUi.WindowBg,
        };
        AutomationProperties.SetName(preview, "Prévia desenhada das cadeias de cotas");
        listPanel.Children.Add(new Border
        {
            Child = preview,
            BorderBrush = AiUi.CardBorder,
            BorderThickness = new Thickness(1),
            Margin = new Thickness(0, 0, 0, 4),
        });
        listPanel.Children.Add(AiUi.Note("Prévia: azul = interna (vãos), laranja = intermediária (eixos e paredes), preto = externa (total); tracejado cinza = desmarcada.", new Thickness(0, 0, 0, 8)));

        var list = new StackPanel { Margin = new Thickness(4) };
        var listScroll = new ScrollViewer
        {
            Content = list,
            Height = 250,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            BorderBrush = AiUi.CardBorder,
            BorderThickness = new Thickness(1),
            Background = AiUi.WindowBg,
        };
        listPanel.Children.Add(listScroll);
        string RoomPrefix(Chain chain) => chain.Room is { } roomId ? $"{summary.FindRoom(roomId)?.Name ?? roomId} · " : "";
        TextBlock EmptyText(string text) => new()
        {
            Text = text,
            Foreground = AiUi.MutedFg,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(6, 6, 6, 2),
        };
        list.Children.Add(EmptyText("Nenhuma cadeia ainda. Clique em \"Cotar com regras\" ou \"Planejar com IA\" para ver as cadeias aqui e na prévia."));
        content.Children.Add(AiUi.Card("Cadeias planejadas (prévia desenhada)", listPanel, new Thickness(0)));

        // Rodape
        var rulesButton = AiUi.SecondaryButton("Abrir regras…");
        rulesButton.ToolTip = "Abre o perfil de regras (afastamentos, lados e padrão do escritório).";
        var create = AiUi.PrimaryButton("Criar cotas", isDefault: true);
        create.IsEnabled = false;
        create.MinWidth = 116;
        create.Margin = new Thickness(0, 0, 8, 0);
        var cancel = AiUi.SecondaryButton("Cancelar", isCancel: true);
        cancel.Width = 92;

        var footerDock = new DockPanel { Margin = new Thickness(16, 10, 16, 10) };
        DockPanel.SetDock(rulesButton, Dock.Left);
        var rightBtns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        rightBtns.Children.Add(create);
        rightBtns.Children.Add(cancel);
        DockPanel.SetDock(rightBtns, Dock.Right);
        footerDock.Children.Add(rulesButton);
        footerDock.Children.Add(rightBtns);

        var footer = new Border
        {
            Background = Brushes.White,
            BorderBrush = AiUi.CardBorder,
            BorderThickness = new Thickness(0, 1, 0, 0),
            Child = footerDock,
        };

        var subtitle = $"Vista: {viewName} (1:{summary.Scale:0})  ·  {summary.Refs.Count} referências (" +
                       $"{summary.Refs.Count(r => r.Kind is RefKind.ExteriorFace or RefKind.InteriorFace)} faces, " +
                       $"{summary.Refs.Count(r => r.Kind == RefKind.Opening)} aberturas, {summary.Refs.Count(r => r.Kind == RefKind.Axis)} eixos, " +
                       $"{summary.Refs.Count(r => r.Kind == RefKind.Column)} faces de pilar)" +
                       (summary.AllRooms.Count > 0 ? $"  ·  {summary.AllRooms.Count} ambientes" : "");
        var header = AiUi.Header("GB Cotas — Cotar vista", subtitle);

        var mainDock = new DockPanel { Background = AiUi.WindowBg };
        DockPanel.SetDock(header, Dock.Top);
        DockPanel.SetDock(footer, Dock.Bottom);
        mainDock.Children.Add(header);
        mainDock.Children.Add(footer);
        mainDock.Children.Add(new ScrollViewer { Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });

        var window = new Window
        {
            Title = "GB Cotas — Cotar vista",
            Content = mainDock,
            Width = 720,
            Height = 720,
            MinWidth = 600,
            MinHeight = 560,
            ResizeMode = ResizeMode.CanResizeWithGrip,
            // Com botao proprio na barra de tarefas, minimizar esta janela nao minimiza o Revit junto.
            ShowInTaskbar = true,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            FontFamily = new FontFamily("Segoe UI"),
            FontSize = 13,
            Background = AiUi.WindowBg,
        };
        Dialogs.Attach(window);

        window.Closing += (_, _) =>
        {
            closed = true;
            try { windowCts.Cancel(); } catch { }
        };

        PlanOutcome? outcome = null;
        SolverResult? solved = null;
        var activeRules = rules;
        var boxes = new List<(CheckBox Box, PlacedChain Chain)>();
        CotasChoice? result = null;

        // O botao mostra quantas cadeias serao criadas e fica desligado quando nenhuma esta marcada.
        void UpdateCreate()
        {
            var count = boxes.Count(b => b.Box.IsChecked == true);
            create.IsEnabled = count > 0;
            create.Content = count > 0 ? $"Criar cotas ({count})" : "Criar cotas";
            preview.InvalidateVisual();
        }

        selectAll.Click += (_, _) => { foreach (var b in boxes) b.Box.IsChecked = true; };
        selectNone.Click += (_, _) => { foreach (var b in boxes) b.Box.IsChecked = false; };
        string? ChosenModel() => modelCombo.IsEnabled ? modelCombo.SelectedItem as string : null;

        async Task LoadModelsAsync()
        {
            try
            {
                using var connection = await AiService.ConnectAsync(windowCts.Token);
                if (closed) return;
                var models = connection.Models.Where(m => !AiUi.LooksLikeImageModel(m)).ToList();
                modelCombo.Items.Clear();
                foreach (var m in models) modelCombo.Items.Add(m);
                var wanted = _lastModel is not null && models.Contains(_lastModel) ? _lastModel : connection.PlanModel;
                modelCombo.SelectedItem = models.Contains(wanted) ? wanted : models.FirstOrDefault();
                modelCombo.IsEnabled = models.Count > 0;
                if (models.Count == 0) { modelCombo.Items.Add("(nenhum modelo de texto)"); modelCombo.SelectedIndex = 0; }
            }
            catch (OperationCanceledException) { }
            catch (Exception error) when (error is GatewayException or AiException or InvalidOperationException)
            {
                if (closed) return;
                modelCombo.Items.Clear();
                modelCombo.Items.Add("(IA não conectada — use Configurar IA)");
                modelCombo.SelectedIndex = 0;
                modelCombo.IsEnabled = false;
            }
        }

        configBtn.Click += async (_, _) =>
        {
            AiSettingsWindow.ShowDialog();
            await LoadModelsAsync();
        };

        rulesButton.Click += (_, _) =>
        {
            try { CotasFlow.OpenProfile(); }
            catch (Exception error) { MessageBox.Show(window, error.Message, CotasFlow.Title, MessageBoxButton.OK, MessageBoxImage.Warning); }
        };

        async Task PlanAsync(bool withAi)
        {
            if (closed) return;
            planRules.IsEnabled = false;
            planAi.IsEnabled = false;
            configBtn.IsEnabled = false;
            create.IsEnabled = false;
            create.Content = "Criar cotas";
            selRow.Visibility = Visibility.Collapsed;
            list.Children.Clear();
            boxes.Clear();
            preview.SetChains([], _ => true);
            var chosenModel = ChosenModel();
            var started = DateTime.Now;
            var waiting = withAi ? $"Planejando com a IA ({chosenModel ?? "modelo padrão"})" : "Planejando pelas regras do escritório";
            AiUi.SetStatus(statusBox, statusText, statusBar, waiting + "…", StatusKind.Info, busy: true);
            // A IA leva de 30 s a alguns minutos: o relogio mostra que nao travou.
            var clock = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            clock.Tick += (_, _) => AiUi.SetStatus(statusBox, statusText, statusBar, $"{waiting}… {(DateTime.Now - started):m\\:ss}", StatusKind.Info, busy: true);
            if (withAi) clock.Start();
            try
            {
                activeRules = CotasPaths.LoadProfile();
                if (withAi)
                {
                    AiConnection? connection = null;
                    var connectionNote = (string?)null;
                    try { connection = await AiService.ConnectAsync(windowCts.Token); }
                    catch (OperationCanceledException) { return; }
                    catch (Exception error) when (error is GatewayException or AiException)
                    {
                        connectionNote = "Sem IA (" + error.Message + "). Usei as regras do escritório.";
                    }
                    if (closed) { connection?.Dispose(); return; }
                    var model = connection is null ? "" : chosenModel ?? connection.PlanModel;
                    if (chosenModel is not null) _lastModel = chosenModel;
                    if (connection is not null && model.Length == 0) connectionNote = AiService.NoModelsMessage + " Usei as regras do escritório.";
                    try { outcome = await AiPlanner.PlanAsync(connection?.Client, model, summary, activeRules, request.Text, windowCts.Token); }
                    finally { connection?.Dispose(); clock.Stop(); }
                    if (closed) return;
                    if (connectionNote is not null) outcome = outcome with { Note = connectionNote };
                }
                else
                {
                    outcome = new PlanOutcome(RulePlanner.Plan(summary, activeRules), [], PlanSource.Rules, false, null);
                }

                // Ambientes citados no pedido ou selecionados no Revit antes de abrir a janela: entram como cadeias internas, uma em cada
                // direcao, desde que o plano ainda nao tenha cotado aquele ambiente.
                var missingRooms = RulePlanner.MatchRooms(summary, request.Text)
                    .Concat(summary.AllRooms.Where(r => r.Selected))
                    .DistinctBy(r => r.Id)
                    .Where(r => !outcome.Chains.Any(c => c.Room == r.Id))
                    .ToList();
                if (missingRooms.Count > 0)
                {
                    var roomNote = $"Ambientes cotados por dentro: {string.Join(", ", missingRooms.Select(r => r.Name))}.";
                    outcome = outcome with
                    {
                        Chains = outcome.Chains.Concat(RulePlanner.PlanRooms(summary, activeRules, missingRooms)).ToList(),
                        Note = outcome.Note is null ? roomNote : outcome.Note + " " + roomNote,
                    };
                }

                solved = DimSolver.Solve(outcome.Chains, summary, activeRules);
                foreach (var placed in solved.Placed.OrderBy(p => p.Chain.Side).ThenBy(p => p.Chain.Level))
                {
                    var length = placed.Refs[^1].Pos - placed.Refs[0].Pos;
                    var box = new CheckBox
                    {
                        IsChecked = true,
                        Margin = new Thickness(6, 4, 6, 2),
                        Foreground = AiUi.TitleFg,
                        Content = RoomPrefix(placed.Chain)
                                  + $"{SideName(placed.Chain.Side)} · {LevelName(placed.Chain.Level)} · {placed.Refs.Count} refs · {placed.SegmentLengths.Count} vão(s) · {length:#,0} mm"
                                  + (placed.ShiftedSegments.Count > 0 ? $" · {placed.ShiftedSegments.Count} texto(s) deslocado(s)" : "")
                                  + (placed.Attempts > 1 ? " · afastada p/ evitar colisão" : ""),
                    };
                    box.Checked += (_, _) => UpdateCreate();
                    box.Unchecked += (_, _) => UpdateCreate();
                    list.Children.Add(box);
                    boxes.Add((box, placed));
                }
                foreach (var un in solved.Unplaced)
                    list.Children.Add(new TextBlock { Text = $"✗ Não posicionada — {RoomPrefix(un.Chain)}{SideName(un.Chain.Side)} · {LevelName(un.Chain.Level)}: {un.Reason}", Foreground = AiUi.ErrFg, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(6, 4, 6, 2) });
                foreach (var rej in outcome.Rejected)
                    list.Children.Add(new TextBlock { Text = $"✗ Plano da IA, cadeia \"{rej.ChainId}\": {rej.Message}", Foreground = AiUi.WarnFg, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(6, 4, 6, 2) });
                foreach (var fix in outcome.AllFixed)
                    list.Children.Add(new TextBlock { Text = $"• Plano da IA, cadeia \"{fix.ChainId}\": {fix.Message}", Foreground = AiUi.MutedFg, FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(6, 2, 6, 2) });

                var source = outcome.Source switch
                {
                    PlanSource.Ai => (outcome.Retried ? "plano da IA (corrigido numa 2ª tentativa)" : "plano da IA") + AiTime(outcome),
                    PlanSource.AiWithRules => "plano da IA, completado pelas regras onde faltou" + AiTime(outcome),
                    PlanSource.AiThenRules => "regras do escritório (a IA não deu um plano válido)",
                    _ => "regras do escritório",
                };
                if (list.Children.Count == 0)
                    list.Children.Add(EmptyText("Nenhuma cadeia planejada: a vista não tem referências suficientes (paredes nas duas direções) nos lados do perfil de regras."));
                var kind = solved.Placed.Count == 0 ? StatusKind.Error : solved.Unplaced.Count > 0 ? StatusKind.Warn : StatusKind.Ok;
                var headline = solved.Placed.Count == 0
                    ? $"Nenhuma cadeia pôde ser posicionada ({source})."
                    : $"{solved.Placed.Count} cadeia(s) posicionada(s) sem colisão com {source}."
                      + (solved.Unplaced.Count > 0 ? $" {solved.Unplaced.Count} não foi(ram) posicionada(s): veja o motivo na lista." : "");
                AiUi.SetStatus(statusBox, statusText, statusBar, headline + (outcome.Note is null ? "" : " " + outcome.Note), kind);
                UpdateCreate();
                selRow.Visibility = boxes.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
                preview.SetChains(solved.Placed, chain => boxes.Any(b => ReferenceEquals(b.Chain, chain) && b.Box.IsChecked == true));
            }
            catch (OperationCanceledException) { }
            catch (Exception error)
            {
                if (!closed) AiUi.SetStatus(statusBox, statusText, statusBar, error.Message, StatusKind.Error);
            }
            finally
            {
                clock.Stop();
                if (!closed) { planRules.IsEnabled = true; planAi.IsEnabled = true; configBtn.IsEnabled = true; }
            }
        }

        window.Loaded += async (_, _) => await LoadModelsAsync();

        planRules.Click += async (_, _) => await PlanAsync(false);
        planAi.Click += async (_, _) => await PlanAsync(true);

        create.Click += (_, _) =>
        {
            var selected = boxes.Where(b => b.Box.IsChecked == true).Select(b => b.Chain).ToList();
            if (selected.Count == 0 || outcome is null || solved is null)
            {
                AiUi.SetStatus(statusBox, statusText, statusBar, "Marque pelo menos uma cadeia para criar.", StatusKind.Warn);
                return;
            }
            result = new CotasChoice { Plan = outcome, Result = solved, Selected = selected, Rules = activeRules };
            window.DialogResult = true;
        };

        window.ShowDialog();
        return result;
    }

    private static string AiTime(PlanOutcome outcome) =>
        outcome.AiTime is { } t ? $" em {t.TotalSeconds:0} s" : "";

    private static string SideName(Side side) => side switch { Side.Top => "Em cima", Side.Bottom => "Embaixo", Side.Left => "À esquerda", _ => "À direita" };

    private static string LevelName(Level level) => level switch { Level.Internal => "interna (vãos)", Level.Intermediate => "intermediária (eixos e paredes)", _ => "externa (total)" };
}
