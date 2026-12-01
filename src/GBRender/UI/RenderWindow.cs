using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Gestaobim.Ai;
using Gestaobim.Ai.Revit;
using Gestaobim.Render.Core;
using Gestaobim.Render.Revit;

namespace Gestaobim.Render.UI;

/// <summary>
/// Janela do GB Render: controles a esquerda, preview da imagem a direita, cancelamento seguro ao fechar,
/// geracao de camadas (sem IA), render com IA e edicao localizada de objeto.
/// </summary>
public static class RenderWindow
{
    public const string Title = "GB Render";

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

        // ---- Coluna esquerda: controles em cards
        var leftStack = new StackPanel { Margin = new Thickness(16, 14, 10, 14) };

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
        var topRow = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        var qualLbl = new TextBlock { Text = "Qualidade:", VerticalAlignment = VerticalAlignment.Center, Foreground = AiUi.TitleFg, Margin = new Thickness(0, 0, 8, 0) };
        var quality = new ComboBox { SelectedIndex = 1, Width = 170, Padding = new Thickness(6, 4, 6, 4) };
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
            Height = 58,
            Padding = new Thickness(6),
            BorderBrush = AiUi.SecondaryBorder,
        };
        cfgPanel.Children.Add(prompt);

        cfgPanel.Children.Add(new TextBlock { Text = "Fundo (céu e entorno)", Foreground = AiUi.TitleFg, FontSize = 12.5, Margin = new Thickness(0, 8, 0, 3) });
        var environment = new TextBox
        {
            Text = "",
            Padding = new Thickness(6, 4, 6, 4),
            BorderBrush = AiUi.SecondaryBorder,
            ToolTip = "Ex.: fim de tarde tropical, vegetação costeira difusa, luz quente 3800K",
        };
        cfgPanel.Children.Add(environment);

        // Texto em TextBlock com quebra: o rotulo e longo e a coluna e estreita (antes ele era cortado no meio).
        var replaceBackground = new CheckBox
        {
            Content = new TextBlock { Text = "Trocar o céu e o entorno visto pelas janelas (o resto da cena não muda)", TextWrapping = TextWrapping.Wrap },
            IsChecked = true,
            Margin = new Thickness(0, 7, 0, 0),
            Foreground = AiUi.TitleFg,
        };
        var strip = new CheckBox { Content = "Não enviar fabricante e modelo das famílias", IsChecked = settings.StripManufacturers, Margin = new Thickness(0, 4, 0, 0), Foreground = AiUi.TitleFg };
        cfgPanel.Children.Add(replaceBackground);
        cfgPanel.Children.Add(strip);

        cfgPanel.Children.Add(new TextBlock { Text = "Pasta de saída", Foreground = AiUi.TitleFg, FontSize = 12.5, Margin = new Thickness(0, 10, 0, 3) });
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
        renderButton.Margin = new Thickness(0, 0, 8, 0);
        var layersButton = AiUi.SecondaryButton("Só as camadas (sem IA)");
        layersButton.ToolTip = "Grava clay, color-ID, profundidade, fundo e o manifesto BIM na pasta, sem chamar a IA. Serve para conferir o enquadramento e para retocar em outro programa.";
        layersButton.Margin = new Thickness(0, 0, 8, 0);
        var configButton = AiUi.SecondaryButton("Configurar IA…");
        var actions = new WrapPanel { Margin = new Thickness(0, 12, 0, 0) };
        actions.Children.Add(renderButton);
        actions.Children.Add(layersButton);
        actions.Children.Add(configButton);
        cfgPanel.Children.Add(actions);

        var (statusBox, statusText, statusBar) = AiUi.StatusBanner();
        cfgPanel.Children.Add(statusBox);

        leftStack.Children.Add(AiUi.Card("Configuração do render", cfgPanel));

        // Card 2: Edicao localizada
        var editPanel = new StackPanel();
        var objects = new ComboBox { IsEnabled = false, Padding = new Thickness(6, 4, 6, 4) };
        var instruction = new TextBox
        {
            Padding = new Thickness(6, 4, 6, 4),
            BorderBrush = AiUi.SecondaryBorder,
            IsEnabled = false,
            Margin = new Thickness(0, 6, 0, 0),
            Text = "Ex.: trocar o revestimento por madeira ripada clara",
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
        string InstructionText() => placeholderOn ? "" : instruction.Text.Trim();
        var editButton = AiUi.SecondaryButton("Editar objeto selecionado");
        editButton.IsEnabled = false;
        editButton.HorizontalAlignment = HorizontalAlignment.Left;
        editButton.Margin = new Thickness(0, 8, 0, 0);
        editPanel.Children.Add(objects);
        var showButton = AiUi.SecondaryButton("Mostrar no 3D");
        showButton.IsEnabled = false;
        showButton.Margin = new Thickness(0, 6, 0, 0);
        showButton.HorizontalAlignment = HorizontalAlignment.Left;
        showButton.ToolTip = "Seleciona e enquadra estes elementos na vista 3D do Revit, sem sair do GB Render.";
        editPanel.Children.Add(showButton);
        editPanel.Children.Add(instruction);
        editPanel.Children.Add(editButton);
        editPanel.Children.Add(AiUi.Note("Disponível após o primeiro render. Só a região do objeto (máscara Color-ID) pode mudar; o plugin confere isso."));
        leftStack.Children.Add(AiUi.Card("Editar um objeto do render", editPanel, new Thickness(0)));

        // ---- Coluna direita: Preview
        var previewImage = new Image { Stretch = Stretch.Uniform };
        var previewPlaceholder = new TextBlock
        {
            Text = "A pré-visualização do render\n(ou da camada clay)\naparecerá aqui.",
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
        var previewBtns = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 0) };
        previewBtns.Children.Add(openImage);
        previewBtns.Children.Add(openFolder);

        var previewStack = new DockPanel();
        DockPanel.SetDock(previewBtns, Dock.Bottom);
        previewStack.Children.Add(previewBtns);
        previewStack.Children.Add(new Border
        {
            BorderBrush = AiUi.CardBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Child = previewHost,
        });
        var rightCard = AiUi.Card("Pré-visualização", previewStack, new Thickness(6, 14, 16, 14));

        // Grid 2 colunas
        var bodyGrid = new Grid();
        // A esquerda tem largura fixa: a previa fica com todo o espaco que sobra, em vez de sobrar area vazia.
        bodyGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(478), MinWidth = 440 });
        bodyGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 320 });
        var leftScroll = new ScrollViewer { Content = leftStack, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        Grid.SetColumn(leftScroll, 0);
        Grid.SetColumn(rightCard, 1);
        bodyGrid.Children.Add(leftScroll);
        bodyGrid.Children.Add(rightCard);

        // Rodape
        var cancelButton = AiUi.SecondaryButton("Cancelar");
        cancelButton.Width = 100;
        cancelButton.IsEnabled = false;
        cancelButton.Margin = new Thickness(0, 0, 8, 0);
        cancelButton.ToolTip = "Interrompe o render em andamento e mantem a janela aberta.";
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
            Width = 1180,
            Height = 800,
            MinWidth = 900,
            MinHeight = 580,
            ResizeMode = ResizeMode.CanResizeWithGrip,
            // Com botao proprio na barra de tarefas, minimizar minimiza SO esta janela. Sem isso, o Windows trata o minimizar
            // como sendo do grupo da barra de tarefas do dono (o Revit) e minimiza o Revit inteiro.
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

        configButton.Click += (_, _) =>
        {
            AiSettingsWindow.ShowDialog();
            settings = AiSettings.Load();
        };

        RenderPasses? passes = null;
        RenderQuality? passesQuality = null;
        GeneratedRender? lastRender = null;
        string? lastModel = null;
        string? previewPath = null;
        byte[]? previewBytes = null;
        var busy = false;

        CancellationTokenSource? runCts = null;
        var userCancelled = false;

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
            layersButton.IsEnabled = renderButton.IsEnabled = configButton.IsEnabled = !value;
            cancelButton.IsEnabled = value;
            editButton.IsEnabled = !value && lastRender is not null && objects.Items.Count > 0;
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

        void ShowPreviewBytes(byte[] bytes, string? filePath)
        {
            previewBytes = bytes;
            previewPath = filePath;
            openImage.IsEnabled = !string.IsNullOrEmpty(filePath) && File.Exists(filePath);
            ShowRaw(bytes);
            ApplyHighlight();
        }

        List<long> SelectedIds(JsonObject obj) =>
            obj["element_ids"] is JsonArray many
                ? many.Select(n => n!.GetValue<long>()).ToList()
                : [long.Parse(obj["id"]!.ToString().Replace("elem_", ""))];

        /// <summary>Pinta na previa a regiao do objeto escolhido, com a mesma mascara que a IA vai receber na edicao.</summary>
        void ApplyHighlight()
        {
            if (passes is null || previewBytes is null || closed) return;
            if (objects.SelectedItem is not ComboBoxItem { Tag: JsonObject obj }) { ShowRaw(previewBytes); return; }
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
            // Elemento de vinculo vem com deslocamento de 10^10: nao existe como id no documento hospedeiro.
            var host = ids.Where(id => id < LinkOffset).Distinct().ToList();
            if (host.Count == 0)
            {
                AiUi.SetStatus(statusBox, statusText, statusBar, $"\"{description}\" vem de um modelo vinculado; o Revit nao deixa selecionar esse elemento no projeto.", StatusKind.Warn);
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
                        PostStatus($"\"{description}\" nao existe mais no projeto (foi apagado ou a vista mudou).", StatusKind.Warn);
                        return;
                    }
                    live.Selection.SetElementIds(elements);
                    live.ShowElements(elements);
                    PostStatus($"Selecionado no 3D: {description}.", StatusKind.Info);
                });
            }
            catch (Exception error)
            {
                AiUi.SetStatus(statusBox, statusText, statusBar, "Nao consegui mostrar no Revit: " + error.Message, StatusKind.Error);
            }
        }

        void ShowSelectedInRevit()
        {
            if (objects.SelectedItem is not ComboBoxItem { Tag: JsonObject obj }) return;
            ShowInRevit(SelectedIds(obj), obj["family_type"]?.ToString() ?? obj["category"]?.ToString() ?? "objeto");
        }

        static string Digest(string? text)
        {
            var clean = (text ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
            return clean.Length <= 280 ? clean : clean[..280] + "...";
        }

        /// <summary>Traduz o erro cru do gateway (ex.: 429 com o JSON do provedor) em uma frase util.</summary>
        static string Friendly(Exception error)
        {
            var text = error.Message ?? "";
            if (text.Contains("429") || text.Contains("quota", StringComparison.OrdinalIgnoreCase)
                || text.Contains("cooling down", StringComparison.OrdinalIgnoreCase)
                || text.Contains("RESOURCE_EXHAUSTED", StringComparison.OrdinalIgnoreCase))
                return "O provedor recusou por limite de uso (cota esgotada para este modelo). Escolha outro modelo em \"Configurar IA…\" ou tente de novo quando a cota voltar."
                     + Environment.NewLine + Environment.NewLine + "Detalhe do provedor: " + Digest(text);
            if (text.Contains("401") || text.Contains("403") || text.Contains("Unauthorized", StringComparison.OrdinalIgnoreCase))
                return "O gateway recusou a chave de acesso. Abra \"Configurar IA…\" e reconecte a conta ou a chave." + Environment.NewLine + Environment.NewLine + "Detalhe: " + Digest(text);
            return Digest(text);
        }

        async Task<RenderPasses> EnsurePasses(CancellationToken token)
        {
            var q = SelectedQuality();
            var options = Options();
            AiUi.SetStatus(statusBox, statusText, statusBar, "Calculando camadas alinhadas (clay, color-ID, profundidade e fundo)…", StatusKind.Info, busy: true);
            var built = await Task.Run(() => RenderJob.BuildPasses(scene.Scene, scene.Camera, q, scene.Meta, options), token);
            passes = built;
            passesQuality = q;

            // Refaz a lista sem perder a escolha do usuario (antes voltava sempre para o primeiro item).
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

        objects.SelectionChanged += (_, _) => { ApplyHighlight(); showButton.IsEnabled = !busy && objects.Items.Count > 0; };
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
                ShowPreviewBytes(Png.Encode(built.Layers.Clay), Path.Combine(outDir, RenderBundle.ClayName));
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
                if (!closed) AiUi.SetStatus(statusBox, statusText, statusBar, Friendly(error), StatusKind.Error);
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
            SetBusy(true);
            var token = StartRun();
            try
            {
                var built = await EnsurePasses(token);
                if (closed) return;
                ShowPreviewBytes(Png.Encode(built.Layers.Clay), null);
                AiUi.SetStatus(statusBox, statusText, statusBar, "Conectando ao gateway de IA…", StatusKind.Info, busy: true);
                using var connection = await AiService.ConnectAsync(token);
                if (closed) return;
                var model = connection.ImageModel;
                if (model.Length == 0) throw new AiException("Nenhum modelo de imagem disponível. Clique em \"Configurar IA…\" e conecte uma conta ou chave de API.");
                AiUi.SetStatus(statusBox, statusText, statusBar, $"Gerando render com {model} ({RenderJob.SupportedAspectRatio((double)built.Width / built.Height)})… pode levar alguns minutos.", StatusKind.Info, busy: true);
                var render = await RenderJob.GenerateAsync(connection.Client, model, built, SelectedQuality(), folder.Text.Trim(), token: connection.ClientToken, cancel: token);
                if (closed) return;
                lastRender = render;
                lastModel = model;
                ShowPreviewBytes(render.Bytes, render.ImagePath);
                AiUi.SetStatus(statusBox, statusText, statusBar, $"Render pronto em {render.Report.DurationSeconds:0} s: {render.ImagePath}", StatusKind.Ok);
                objects.IsEnabled = instruction.IsEnabled = true;
                showButton.IsEnabled = !busy && objects.Items.Count > 0;
            }
            catch (OperationCanceledException)
            {
                if (!closed) AiUi.SetStatus(statusBox, statusText, statusBar, userCancelled ? "Render cancelado. A janela segue aberta." : "O modelo de imagem demorou demais para responder. Tente de novo ou use uma qualidade menor.", StatusKind.Warn);
            }
            catch (Exception error)
            {
                if (!closed) AiUi.SetStatus(statusBox, statusText, statusBar, Friendly(error), StatusKind.Error);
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
            // Antes de editar, mostra o objeto no 3D: o usuario confere que escolheu o elemento certo.
            ShowSelectedInRevit();
            SetBusy(true);
            var token = StartRun();
            try
            {
                var ids = SelectedIds(chosen);
                var description = chosen["family_type"]?.ToString() ?? chosen["category"]!.ToString();
                AiUi.SetStatus(statusBox, statusText, statusBar, $"Editando {description}…", StatusKind.Info, busy: true);
                using var connection = await AiService.ConnectAsync(token);
                if (closed) return;
                RawImage? DecodeOnUi(byte[] bytes)
                {
                    if (closed) return null;
                    try { return window.Dispatcher.Invoke(() => WpfDecoder.Decode(bytes)); }
                    catch (Exception) { return null; }
                }
                var edited = await RenderJob.EditAsync(connection.Client, lastModel ?? connection.ImageModel, passes, lastRender.Bytes, ids, instructionText, description,
                    passesQuality ?? RenderQuality.TwoK, folder.Text.Trim(), DecodeOnUi, token: connection.ClientToken, cancel: token, previousRenderMime: lastRender.Mime);
                if (closed) return;
                lastRender = edited.Render;
                ShowPreviewBytes(edited.Render.Bytes, edited.Render.ImagePath);
                var kind = edited.Check is { Ok: true } ? StatusKind.Ok : StatusKind.Warn;
                AiUi.SetStatus(statusBox, statusText, statusBar,
                    $"Edição pronta: {edited.Render.ImagePath}" + (edited.Check is { } c ? $" · mudou {c.ChangedInside:P0} do objeto e {c.ChangedOutside:P1} do resto." : ""),
                    kind);
            }
            catch (OperationCanceledException)
            {
                if (!closed) AiUi.SetStatus(statusBox, statusText, statusBar, userCancelled ? "Edição cancelada." : "O modelo de imagem demorou demais para responder. Tente de novo.", StatusKind.Warn);
            }
            catch (Exception error)
            {
                if (!closed) AiUi.SetStatus(statusBox, statusText, statusBar, Friendly(error), StatusKind.Error);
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
        // Modeless: o Revit continua utilizavel durante o render (antes ShowDialog travava o programa inteiro ate terminar).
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
