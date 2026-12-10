using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Gestaobim.Ai;
using Gestaobim.Ai.Revit;
using Gestaobim.Familias.Core.Ai;
using Gestaobim.Familias.Revit;

namespace Gestaobim.Familias.UI;

/// <summary>O que o usuario aprovou na janela: a familia, onde salvar e se carrega no projeto.</summary>
public sealed class FamilyAiChoice
{
    public required FamilySpec Spec { get; init; }
    public required string SaveFolder { get; init; }
    public required bool LoadIntoProject { get; init; }
    public string? TemplateFolder { get; init; }
}

/// <summary>Desenha a previa (as mesmas vistas do SVG) ajustada ao espaco disponivel.</summary>
public sealed class FamilyPreviewCanvas : FrameworkElement
{
    private static readonly Typeface Face = new("Segoe UI");
    private static readonly Typeface Bold = new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
    private static readonly Dictionary<string, Brush> Known = new(StringComparer.OrdinalIgnoreCase);
    private PreviewScene? _scene;

    public PreviewScene? Scene
    {
        get => _scene;
        set { _scene = value; InvalidateVisual(); }
    }

    private static Brush BrushOf(string color)
    {
        if (Known.TryGetValue(color, out var known)) return known;
        Brush brush;
        try { brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color)); }
        catch (FormatException) { brush = Brushes.Gray; }
        if (brush.CanFreeze) brush.Freeze();
        Known[color] = brush;
        return brush;
    }

    protected override void OnRender(DrawingContext dc)
    {
        dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, ActualWidth, ActualHeight));
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        if (_scene is null)
        {
            var hint = new FormattedText("A prévia aparece aqui depois de \"Gerar família\".", CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, Face, 13, AiUi.MutedFg, dpi)
            { MaxTextWidth = Math.Max(60, ActualWidth - 40), TextAlignment = TextAlignment.Center };
            dc.DrawText(hint, new Point(20, Math.Max(10, ActualHeight / 2 - hint.Height / 2)));
            return;
        }
        if (ActualWidth < 20 || ActualHeight < 20) return;
        var scale = Math.Min(ActualWidth / _scene.Width, ActualHeight / _scene.Height);
        dc.PushTransform(new TranslateTransform((ActualWidth - _scene.Width * scale) / 2, (ActualHeight - _scene.Height * scale) / 2));
        dc.PushTransform(new ScaleTransform(scale, scale));
        foreach (var panel in _scene.Panels)
        {
            dc.PushTransform(new TranslateTransform(panel.X, panel.Y));
            dc.DrawRectangle(BrushOf("#F8FAFC"), new Pen(BrushOf("#E2E8F0"), 1), new Rect(0, 0, panel.Width, panel.Height));
            dc.DrawText(new FormattedText(panel.Title, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, Bold, 12, BrushOf("#0F172A"), dpi), new Point(10, 5));
            foreach (var poly in panel.Polys)
            {
                if (poly.Points.Count < 2) continue;
                var geometry = new StreamGeometry();
                using (var g = geometry.Open())
                {
                    g.BeginFigure(new Point(poly.Points[0].U, poly.Points[0].V), poly.Fill is not null, poly.Closed);
                    g.PolyLineTo(poly.Points.Skip(1).Select(p => new Point(p.U, p.V)).ToList(), true, true);
                }
                geometry.Freeze();
                var pen = new Pen(BrushOf(poly.Stroke), poly.Width) { LineJoin = PenLineJoin.Round };
                if (poly.Dashed) pen.DashStyle = new DashStyle([5, 3], 0);
                dc.DrawGeometry(poly.Fill is null ? null : BrushOf(poly.Fill), pen, geometry);
            }
            foreach (var text in panel.Texts)
            {
                var formatted = new FormattedText(text.Text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, Face, text.Size, BrushOf(text.Color), dpi);
                // No SVG o y do texto e a linha de base; aqui e o topo.
                dc.DrawText(formatted, new Point(text.At.U - (text.Center ? formatted.Width / 2 : 0), text.At.V - formatted.Baseline));
            }
            dc.Pop();
        }
        dc.Pop();
        dc.Pop();
    }

    /// <summary>A previa como PNG (serve de referencia de forma para a imagem ilustrativa).</summary>
    public byte[]? ToPng()
    {
        if (_scene is null || ActualWidth < 20 || ActualHeight < 20) return null;
        var bitmap = new RenderTargetBitmap((int)ActualWidth, (int)ActualHeight, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(this);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }
}

/// <summary>
/// Janela "Criar com IA": o pedido (texto, imagem, PDF, selecao) vira uma familia descrita em pecas; a previa mostra o que
/// o Revit vai construir, as medidas podem ser editadas e a IA refina por conversa. Nada e criado antes de "Criar família".
/// </summary>
public static class FamilyAiWindow
{
    public const string Title = "GB Famílias — Criar com IA";

    public static FamilyAiChoice? Show(string? selectionSummary, int selectionCount, bool hasProject)
    {
        var settings = FamilyAiSettings.Load();
        using var windowCts = new CancellationTokenSource();
        var closed = false;
        FamilySpec? spec = null;
        FamilyAiChoice? result = null;
        var attachments = new List<(string Path, IReadOnlyList<ImagePart> Parts)>();
        ImageResult? illustration = null;
        var saveFolder = string.IsNullOrWhiteSpace(settings.SaveFolder) ? FamilyAiSettings.DefaultSaveFolder : settings.SaveFolder!;
        var templateFolder = settings.TemplateFolder;

        // ---------- coluna esquerda: pedido ----------
        var left = new StackPanel { Margin = new Thickness(16, 14, 8, 14) };

        var ask = new StackPanel();
        var requestLabel = new Label { Content = "_Descreva a família (ou anexe foto, croqui ou ficha técnica):", Padding = new Thickness(0, 0, 0, 4), Foreground = AiUi.TitleFg };
        var request = new TextBox
        {
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            Height = 74,
            Padding = new Thickness(6),
            BorderBrush = AiUi.SecondaryBorder,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        requestLabel.Target = request;
        AutomationProperties.SetName(request, "Descrição da família");
        ask.Children.Add(requestLabel);
        ask.Children.Add(request);
        ask.Children.Add(AiUi.Note("Exemplo: mesa de jantar retangular de madeira com 4 pés de aço, 160 x 90 cm, com um tipo de 200 x 100."));

        var attach = AiUi.SecondaryButton("Anexar imagem ou PDF…");
        attach.Margin = new Thickness(0, 8, 0, 0);
        attach.HorizontalAlignment = HorizontalAlignment.Left;
        ask.Children.Add(attach);
        var attachList = new StackPanel { Margin = new Thickness(0, 4, 0, 0) };
        ask.Children.Add(attachList);

        var useSelection = new CheckBox
        {
            Content = selectionCount > 0 ? $"Usar a seleção do modelo como base ({selectionCount} elemento(s))" : "Usar a seleção do modelo (nada selecionado ao abrir)",
            IsChecked = selectionCount > 0,
            IsEnabled = selectionCount > 0,
            Margin = new Thickness(0, 8, 0, 0),
            Foreground = AiUi.TitleFg,
        };
        ask.Children.Add(useSelection);

        var options = new Grid { Margin = new Thickness(0, 10, 0, 0) };
        options.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        options.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (var i = 0; i < 3; i++) options.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        ComboBox Row(int row, string label, string name)
        {
            var caption = new Label { Content = label, Padding = new Thickness(0, 5, 8, 0), Foreground = AiUi.TitleFg };
            var combo = new ComboBox { Margin = new Thickness(0, 2, 0, 2) };
            caption.Target = combo;
            AutomationProperties.SetName(combo, name);
            Grid.SetRow(caption, row);
            Grid.SetRow(combo, row);
            Grid.SetColumn(combo, 1);
            options.Children.Add(caption);
            options.Children.Add(combo);
            return combo;
        }
        var kindCombo = Row(0, "_Categoria:", "Categoria");
        foreach (var kind in FamilyKind.All) kindCombo.Items.Add(kind.Label);
        kindCombo.SelectedIndex = 0;
        var modeCombo = Row(1, "_Tipo de família:", "Tipo de família");
        modeCombo.Items.Add("Paramétrica (as medidas movem as peças)");
        modeCombo.Items.Add("Forma fiel (aparência primeiro)");
        modeCombo.SelectedIndex = 0;
        var modelCombo = Row(2, "_Modelo da IA:", "Modelo da IA");
        modelCombo.Items.Add("(conectando…)");
        modelCombo.SelectedIndex = 0;
        modelCombo.IsEnabled = false;
        ask.Children.Add(options);

        var generate = AiUi.PrimaryButton("Gerar família");
        generate.Margin = new Thickness(0, 0, 8, 0);
        var configBtn = AiUi.SecondaryButton("Configurar IA…");
        var generateRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 0) };
        generateRow.Children.Add(generate);
        generateRow.Children.Add(configBtn);
        ask.Children.Add(generateRow);
        var (statusBox, statusText, statusBar) = AiUi.StatusBanner();
        ask.Children.Add(statusBox);
        left.Children.Add(AiUi.Card("O que criar", ask));

        // refino
        var refinePanel = new StackPanel();
        var refine = new TextBox
        {
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            Height = 48,
            Padding = new Thickness(6),
            BorderBrush = AiUi.SecondaryBorder,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        AutomationProperties.SetName(refine, "Pedido de ajuste");
        refinePanel.Children.Add(refine);
        refinePanel.Children.Add(AiUi.Note("Exemplo: deixe os pés quadrados de 5 cm e acrescente uma prateleira a 20 cm do chão."));
        var applyRefine = AiUi.SecondaryButton("Aplicar ajuste com a IA");
        applyRefine.Margin = new Thickness(0, 8, 0, 0);
        applyRefine.HorizontalAlignment = HorizontalAlignment.Left;
        refinePanel.Children.Add(applyRefine);
        var refineCard = AiUi.Card("Ajustar por conversa", refinePanel);
        refineCard.Visibility = Visibility.Collapsed;
        left.Children.Add(refineCard);

        // medidas
        var fieldsPanel = new StackPanel();
        var fieldsGrid = new Grid();
        fieldsPanel.Children.Add(fieldsGrid);
        var typesNote = AiUi.Note("");
        fieldsPanel.Children.Add(typesNote);
        var applyValues = AiUi.SecondaryButton("Atualizar prévia");
        applyValues.Margin = new Thickness(0, 8, 0, 0);
        applyValues.HorizontalAlignment = HorizontalAlignment.Left;
        fieldsPanel.Children.Add(applyValues);
        var fieldsCard = AiUi.Card("Medidas e opções", fieldsPanel);
        fieldsCard.Visibility = Visibility.Collapsed;
        left.Children.Add(fieldsCard);

        var notesPanel = new StackPanel();
        var notesCard = AiUi.Card("Observações", notesPanel, new Thickness(0));
        notesCard.Visibility = Visibility.Collapsed;
        left.Children.Add(notesCard);

        // ---------- coluna direita: previa ----------
        var right = new StackPanel { Margin = new Thickness(8, 14, 16, 14) };
        var preview = new FamilyPreviewCanvas { Height = 440 };
        AutomationProperties.SetName(preview, "Prévia da família");
        var previewPanel = new StackPanel();
        previewPanel.Children.Add(new Border { Child = preview, BorderBrush = AiUi.CardBorder, BorderThickness = new Thickness(1) });
        var caption = AiUi.Note("Vistas calculadas das mesmas peças que o Revit vai criar. Tracejado vermelho = vazio (recorte).");
        previewPanel.Children.Add(caption);
        right.Children.Add(AiUi.Card("Prévia", previewPanel));

        var picturePanel = new StackPanel();
        var pictureRow = new StackPanel { Orientation = Orientation.Horizontal };
        var makePicture = AiUi.SecondaryButton("Gerar imagem ilustrativa");
        pictureRow.Children.Add(makePicture);
        var usePicture = new CheckBox { Content = "Usar a imagem como referência ao gerar a família", IsChecked = true, Margin = new Thickness(10, 6, 0, 0), Foreground = AiUi.TitleFg, Visibility = Visibility.Collapsed };
        pictureRow.Children.Add(usePicture);
        picturePanel.Children.Add(pictureRow);
        picturePanel.Children.Add(AiUi.Note("Opcional: a IA desenha o objeto a partir da descrição, para você conferir o estilo antes de modelar. A família criada no Revit é sempre a da prévia acima."));
        var picture = new Image { MaxHeight = 230, Margin = new Thickness(0, 8, 0, 0), Stretch = Stretch.Uniform, Visibility = Visibility.Collapsed, HorizontalAlignment = HorizontalAlignment.Left };
        AutomationProperties.SetName(picture, "Imagem ilustrativa");
        picturePanel.Children.Add(picture);
        right.Children.Add(AiUi.Card("Imagem ilustrativa (IA)", picturePanel, new Thickness(0)));

        // ---------- rodape ----------
        var folderText = new TextBlock { Text = saveFolder, Foreground = AiUi.MutedFg, FontSize = 11.5, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 8, 0), MaxWidth = 330, ToolTip = saveFolder };
        var pickFolder = AiUi.SecondaryButton("Escolher…");
        pickFolder.Padding = new Thickness(8, 3, 8, 3);
        var pickTemplates = AiUi.SecondaryButton("Pasta de templates…");
        pickTemplates.Padding = new Thickness(8, 3, 8, 3);
        pickTemplates.Margin = new Thickness(6, 0, 0, 0);
        pickTemplates.ToolTip = "Só é preciso se os templates de família (.rft) do Revit não estiverem na pasta padrão.";
        var loadCheck = new CheckBox
        {
            Content = hasProject ? "Carregar no projeto aberto" : "Carregar no projeto (abra um projeto antes)",
            IsChecked = hasProject && settings.LoadIntoProject,
            IsEnabled = hasProject,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 14, 0),
            Foreground = AiUi.TitleFg,
        };
        var create = AiUi.PrimaryButton("Criar família");
        create.IsEnabled = false;
        create.MinWidth = 120;
        create.Margin = new Thickness(0, 0, 8, 0);
        var cancel = AiUi.SecondaryButton("Fechar", isCancel: true);
        cancel.Width = 92;

        var footerLeft = new StackPanel { Orientation = Orientation.Horizontal };
        footerLeft.Children.Add(new TextBlock { Text = "Salvar .rfa em:", VerticalAlignment = VerticalAlignment.Center, Foreground = AiUi.TitleFg });
        footerLeft.Children.Add(folderText);
        footerLeft.Children.Add(pickFolder);
        footerLeft.Children.Add(pickTemplates);
        var footerRight = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        footerRight.Children.Add(loadCheck);
        footerRight.Children.Add(create);
        footerRight.Children.Add(cancel);
        var footerDock = new DockPanel { Margin = new Thickness(16, 10, 16, 10) };
        DockPanel.SetDock(footerRight, Dock.Right);
        footerDock.Children.Add(footerRight);
        footerDock.Children.Add(footerLeft);
        var footer = new Border { Background = Brushes.White, BorderBrush = AiUi.CardBorder, BorderThickness = new Thickness(0, 1, 0, 0), Child = footerDock };

        var columns = new Grid();
        columns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(430) });
        columns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var leftScroll = new ScrollViewer { Content = left, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var rightScroll = new ScrollViewer { Content = right, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        Grid.SetColumn(rightScroll, 1);
        columns.Children.Add(leftScroll);
        columns.Children.Add(rightScroll);

        var header = AiUi.Header(Title, "Descreva, confira a prévia, ajuste as medidas e só então crie a família nativa do Revit (.rfa).");
        var dock = new DockPanel { Background = AiUi.WindowBg };
        DockPanel.SetDock(header, Dock.Top);
        DockPanel.SetDock(footer, Dock.Bottom);
        dock.Children.Add(header);
        dock.Children.Add(footer);
        dock.Children.Add(columns);

        var window = new Window
        {
            Title = Title,
            Content = dock,
            Width = 1140,
            Height = 800,
            MinWidth = 940,
            MinHeight = 600,
            ResizeMode = ResizeMode.CanResizeWithGrip,
            ShowInTaskbar = true,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            FontFamily = new FontFamily("Segoe UI"),
            FontSize = 13,
            Background = AiUi.WindowBg,
        };
        Gestaobim.Ai.Revit.Dialogs.Attach(window);
        window.Closing += (_, _) =>
        {
            closed = true;
            try { windowCts.Cancel(); } catch (ObjectDisposedException) { }
        };

        // ---------- comportamento ----------
        void Status(string message, StatusKind kind, bool busy = false) => AiUi.SetStatus(statusBox, statusText, statusBar, message, kind, busy);
        FamilyKind Kind() => FamilyKind.All[Math.Max(0, kindCombo.SelectedIndex)];
        FamilyMode Mode() => modeCombo.SelectedIndex == 1 ? FamilyMode.Faithful : FamilyMode.Parametric;
        string? ChosenModel() => modelCombo.IsEnabled ? modelCombo.SelectedItem as string : null;
        var fields = new List<(FamilyParam Param, Func<double?> Read)>();

        void SetBusy(bool busy)
        {
            generate.IsEnabled = !busy;
            applyRefine.IsEnabled = !busy;
            applyValues.IsEnabled = !busy;
            makePicture.IsEnabled = !busy;
            configBtn.IsEnabled = !busy;
            attach.IsEnabled = !busy;
            create.IsEnabled = !busy && spec is not null;
        }

        void RefreshAttachments()
        {
            attachList.Children.Clear();
            foreach (var item in attachments.ToList())
            {
                var row = new DockPanel { Margin = new Thickness(0, 2, 0, 0) };
                var remove = new Button { Content = "✕", Padding = new Thickness(5, 0, 5, 1), Background = Brushes.Transparent, BorderThickness = new Thickness(0), Foreground = AiUi.MutedFg, Cursor = System.Windows.Input.Cursors.Hand, ToolTip = "Remover anexo" };
                AutomationProperties.SetName(remove, "Remover " + Path.GetFileName(item.Path));
                remove.Click += (_, _) => { attachments.Remove(item); RefreshAttachments(); };
                DockPanel.SetDock(remove, Dock.Right);
                row.Children.Add(remove);
                row.Children.Add(new TextBlock { Text = "Anexo: " + Path.GetFileName(item.Path) + (item.Parts.Count > 1 ? $" ({item.Parts.Count} páginas)" : ""), Foreground = AiUi.TitleFg, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis });
                attachList.Children.Add(row);
            }
        }

        void ApplyValues()
        {
            if (spec is null) return;
            var numbers = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            foreach (var (param, read) in fields)
            {
                var value = read();
                if (value is null) { Status($"\"{param.Name}\" precisa ser um número.", StatusKind.Warn); return; }
                if (param.Kind == ParamKind.Length && value <= 0) { Status($"\"{param.Name}\" precisa ser maior que zero.", StatusKind.Warn); return; }
                numbers[param.Name] = value.Value;
            }
            var updated = spec.WithValues(numbers);
            if (updated.Spec is null)
            {
                Status("Com essas medidas a família não fecha: " + string.Join(" ", updated.Errors.Take(2).Select(e => e.Message)), StatusKind.Warn);
                return;
            }
            var lost = spec.Solids.Count - updated.Spec.Solids.Count;
            spec = updated.Spec;
            ShowSpec(updated.Fixes, lost > 0 ? $"Prévia atualizada, mas {lost} peça(s) deixaram de fechar com essas medidas e saíram." : "Prévia atualizada com as novas medidas.");
        }

        void ShowSpec(IReadOnlyList<SpecIssue> fixes, string? headline)
        {
            if (spec is null) return;
            var values = spec.Values();
            var scene = FamilyPreview.Build(spec, values);
            preview.Scene = scene;
            caption.Text = $"{spec.Name} · {scene.Caption}. Tracejado vermelho = vazio (recorte).";

            fields.Clear();
            fieldsGrid.Children.Clear();
            fieldsGrid.RowDefinitions.Clear();
            fieldsGrid.ColumnDefinitions.Clear();
            fieldsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            fieldsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(130) });
            foreach (var param in spec.Params)
            {
                var row = fieldsGrid.RowDefinitions.Count;
                fieldsGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                var unit = param.Kind switch { ParamKind.Length => " (mm)", ParamKind.Angle => " (graus)", _ => "" };
                var label = new TextBlock { Text = param.Name + unit, Foreground = AiUi.TitleFg, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 3, 8, 3), TextTrimming = TextTrimming.CharacterEllipsis };
                Grid.SetRow(label, row);
                fieldsGrid.Children.Add(label);
                FrameworkElement editor;
                if (param.Kind == ParamKind.YesNo)
                {
                    var check = new CheckBox { IsChecked = param.Number != 0, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 3, 0, 3) };
                    AutomationProperties.SetName(check, param.Name);
                    fields.Add((param, () => check.IsChecked == true ? 1 : 0));
                    editor = check;
                }
                else if (param.IsNumeric && param.Formula is null)
                {
                    var box = new TextBox { Text = values[param.Name].ToString("0.##", CultureInfo.CurrentCulture), Padding = new Thickness(4, 2, 4, 2), Margin = new Thickness(0, 2, 0, 2), BorderBrush = AiUi.SecondaryBorder, HorizontalContentAlignment = HorizontalAlignment.Right };
                    AutomationProperties.SetName(box, param.Name);
                    box.KeyDown += (_, e) =>
                    {
                        if (e.Key != System.Windows.Input.Key.Enter) return;
                        e.Handled = true;
                        ApplyValues();
                    };
                    fields.Add((param, () => ParseNumber(box.Text)));
                    editor = box;
                }
                else
                {
                    var text = param.IsNumeric ? values[param.Name].ToString("0.##", CultureInfo.CurrentCulture) + " (fórmula)" : param.Text;
                    editor = new TextBlock { Text = text, Foreground = AiUi.MutedFg, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 3, 0, 3), TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = text, TextAlignment = TextAlignment.Right };
                }
                Grid.SetRow(editor, row);
                Grid.SetColumn(editor, 1);
                fieldsGrid.Children.Add(editor);
            }
            typesNote.Text = spec.Types.Count > 0 ? "Tipos: " + string.Join(", ", spec.Types.Select(t => t.Name)) + "." : "Um tipo só, com as medidas acima.";
            applyValues.Visibility = fields.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            fieldsCard.Visibility = spec.Params.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            refineCard.Visibility = Visibility.Visible;

            notesPanel.Children.Clear();
            if (!string.IsNullOrWhiteSpace(spec.Notes))
                notesPanel.Children.Add(new TextBlock { Text = "A IA supôs: " + spec.Notes, Foreground = AiUi.TitleFg, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 4) });
            if (spec.Mode == FamilyMode.Parametric && !spec.Kind.Flat)
            {
                var loose = spec.Solids.Count(s => s is RevolveSolid or SweepSolid or BlendSolid or SphereSolid);
                if (loose > 0)
                    notesPanel.Children.Add(new TextBlock { Text = $"{loose} peça(s) de forma livre (revolução, tubo, transição, esfera) ficam com a forma fixa: o Revit não as liga aos parâmetros pela API.", Foreground = AiUi.WarnFg, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 4) });
            }
            if (spec.Kind.Flat)
                notesPanel.Children.Add(new TextBlock { Text = "Família 2D: o desenho é fixo, sem parâmetros de medida.", Foreground = AiUi.MutedFg, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 4) });
            foreach (var fix in fixes.Take(12))
                notesPanel.Children.Add(new TextBlock { Text = $"• {fix.Where}: {fix.Message}", Foreground = AiUi.MutedFg, FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 1, 0, 1) });
            notesCard.Visibility = notesPanel.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

            create.IsEnabled = true;
            if (headline is not null) Status(headline, fixes.Count > 0 ? StatusKind.Warn : StatusKind.Ok);
        }

        async Task LoadModelsAsync()
        {
            try
            {
                using var connection = await AiService.ConnectAsync(windowCts.Token);
                if (closed) return;
                var models = connection.Models.Where(m => !AiUi.LooksLikeImageModel(m)).ToList();
                modelCombo.Items.Clear();
                foreach (var m in models) modelCombo.Items.Add(m);
                var wanted = settings.Model is not null && models.Contains(settings.Model) ? settings.Model : connection.PlanModel;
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

        async Task PlanAsync(bool refining)
        {
            if (closed) return;
            var text = refining ? refine.Text.Trim() : request.Text.Trim();
            var images = attachments.SelectMany(a => a.Parts).ToList();
            if (illustration is not null && usePicture.IsChecked == true)
                images.Add(new ImagePart("imagem ilustrativa", illustration.MimeType, illustration.Bytes));
            var selection = useSelection.IsChecked == true ? selectionSummary : null;
            if (refining && text.Length == 0) { Status("Escreva o que mudar na família.", StatusKind.Warn); return; }
            if (!refining && text.Length == 0 && images.Count == 0 && selection is null)
            {
                Status("Descreva a família, anexe uma imagem ou PDF, ou selecione elementos no modelo antes de abrir a janela.", StatusKind.Warn);
                return;
            }

            SetBusy(true);
            var chosen = ChosenModel();
            var started = DateTime.Now;
            var waiting = refining ? "Ajustando a família com a IA" : "Modelando a família com a IA";
            Status($"{waiting} ({chosen ?? "modelo padrão"})…", StatusKind.Info, busy: true);
            var clock = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            clock.Tick += (_, _) => Status($"{waiting} ({chosen ?? "modelo padrão"})… {(DateTime.Now - started):m\\:ss}", StatusKind.Info, busy: true);
            clock.Start();
            try
            {
                using var connection = await AiService.ConnectAsync(windowCts.Token);
                if (closed) return;
                var model = chosen ?? connection.PlanModel;
                if (string.IsNullOrWhiteSpace(model)) { clock.Stop(); Status(AiService.NoModelsMessage, StatusKind.Error); return; }
                settings.Model = model;
                var kind = refining && spec is not null ? spec.Kind : Kind();
                var mode = refining && spec is not null ? spec.Mode : Mode();
                var outcome = await FamilyPlanner.PlanAsync(connection.Client, model,
                    new FamilyRequest(text, kind, mode, images.Count > 0 ? images : null, selection, refining ? spec : null), windowCts.Token);
                clock.Stop();
                if (closed) return;
                if (outcome.Spec is null)
                {
                    var why = outcome.Failure ?? "A IA não devolveu uma família válida.";
                    var detail = outcome.Errors.Count > 0 ? " " + string.Join(" ", outcome.Errors.Take(2).Select(e => e.Message)) : "";
                    Status(why + detail + (refining ? " A família anterior foi mantida." : ""), StatusKind.Error);
                    return;
                }
                spec = outcome.Spec;
                if (refining) refine.Clear();
                var pieces = spec.Kind.Flat ? $"{spec.Strokes.Count} traço(s)" : $"{spec.Solids.Count} peça(s)";
                ShowSpec(outcome.Fixes, $"\"{spec.Name}\": {pieces}, {spec.Params.Count} parâmetro(s), {Math.Max(1, spec.Types.Count)} tipo(s), em {outcome.Elapsed.TotalSeconds:0} s"
                                        + (outcome.Retried ? " (corrigida numa 2ª tentativa)" : "")
                                        + (outcome.Fixes.Count > 0 ? $". {outcome.Fixes.Count} ajuste(s) automático(s): veja as observações." : "."));
            }
            catch (OperationCanceledException) { }
            catch (Exception error) when (error is GatewayException or AiException or InvalidOperationException or ExprException)
            {
                clock.Stop();
                if (!closed) Status(error.Message, StatusKind.Error);
            }
            finally
            {
                clock.Stop();
                if (!closed) SetBusy(false);
            }
        }

        async Task PictureAsync()
        {
            var text = request.Text.Trim();
            if (text.Length == 0 && spec is null) { Status("Descreva a família antes de pedir a imagem ilustrativa.", StatusKind.Warn); return; }
            SetBusy(true);
            Status("Gerando a imagem ilustrativa…", StatusKind.Info, busy: true);
            try
            {
                using var connection = await AiService.ConnectAsync(windowCts.Token);
                if (closed) return;
                var model = connection.ImageModel;
                if (string.IsNullOrWhiteSpace(model)) { Status("Nenhum modelo de imagem disponível. Abra \"Configurar IA\" e conecte uma conta com geração de imagem.", StatusKind.Error); return; }
                var references = new List<ImagePart>();
                // Com a familia ja modelada, a previa vai junto para a imagem respeitar a forma.
                if (spec is not null && preview.ToPng() is { } png) references.Add(new ImagePart("vistas da família", "image/png", png));
                var subject = text.Length > 0 ? text : spec!.Name;
                var prompt = FamilyPlanner.IllustrationPrompt(subject, spec?.Kind ?? Kind())
                             + (references.Count > 0 ? " Respeite a forma e as proporções das vistas técnicas anexas (perspectiva, planta, frente e lateral)." : "");
                var image = await connection.Client.GenerateImageAsync(model, prompt, references, "4:3", null, windowCts.Token);
                if (closed) return;
                var bitmap = new BitmapImage();
                using (var stream = new MemoryStream(image.Bytes))
                {
                    bitmap.BeginInit();
                    bitmap.CacheOption = BitmapCacheOption.OnLoad;
                    bitmap.StreamSource = stream;
                    bitmap.EndInit();
                }
                bitmap.Freeze();
                illustration = image;
                picture.Source = bitmap;
                picture.Visibility = Visibility.Visible;
                usePicture.Visibility = Visibility.Visible;
                Status($"Imagem ilustrativa pronta ({model}).", StatusKind.Ok);
            }
            catch (OperationCanceledException) { }
            catch (Exception error) when (error is GatewayException or AiException or InvalidOperationException or NotSupportedException)
            {
                if (!closed) Status("A imagem ilustrativa não saiu: " + error.Message, StatusKind.Error);
            }
            finally
            {
                if (!closed) SetBusy(false);
            }
        }

        attach.Click += async (_, _) =>
        {
            var path = Dialogs.PickFile(ReferenceLoader.Filter, "Anexar imagem ou PDF de referência");
            if (path is null) return;
            if (attachments.Any(a => string.Equals(a.Path, path, StringComparison.OrdinalIgnoreCase))) return;
            if (attachments.Sum(a => a.Parts.Count) >= 6) { Status("No máximo 6 imagens de referência.", StatusKind.Warn); return; }
            attach.IsEnabled = false;
            Status("Lendo o anexo…", StatusKind.Info, busy: true);
            try
            {
                var parts = await ReferenceLoader.LoadAsync(path, 3, windowCts.Token);
                if (closed) return;
                attachments.Add((path, parts));
                RefreshAttachments();
                Status("", StatusKind.Info);
            }
            catch (OperationCanceledException) { }
            catch (Exception error) when (error is InvalidOperationException or IOException or UnauthorizedAccessException)
            {
                if (!closed) Status(error.Message, StatusKind.Error);
            }
            finally
            {
                if (!closed) attach.IsEnabled = true;
            }
        };

        configBtn.Click += async (_, _) =>
        {
            AiSettingsWindow.ShowDialog();
            await LoadModelsAsync();
        };
        generate.Click += async (_, _) => await PlanAsync(false);
        applyRefine.Click += async (_, _) => await PlanAsync(true);
        applyValues.Click += (_, _) => ApplyValues();
        makePicture.Click += async (_, _) => await PictureAsync();
        pickFolder.Click += (_, _) =>
        {
            var chosen = Dialogs.PickFolder(Directory.Exists(saveFolder) ? saveFolder : null, "Pasta onde salvar as famílias criadas");
            if (chosen is null) return;
            saveFolder = chosen;
            folderText.Text = chosen;
            folderText.ToolTip = chosen;
        };
        pickTemplates.Click += (_, _) =>
        {
            var chosen = Dialogs.PickFolder(templateFolder, "Pasta com os templates de família do Revit (.rft)");
            if (chosen is null) return;
            templateFolder = chosen;
            Status("Pasta de templates: " + chosen, StatusKind.Info);
        };
        create.Click += (_, _) =>
        {
            if (spec is null) return;
            settings.SaveFolder = saveFolder;
            settings.TemplateFolder = templateFolder;
            if (hasProject) settings.LoadIntoProject = loadCheck.IsChecked == true;
            settings.Save();
            result = new FamilyAiChoice { Spec = spec, SaveFolder = saveFolder, LoadIntoProject = loadCheck.IsChecked == true, TemplateFolder = templateFolder };
            window.DialogResult = true;
        };
        window.Loaded += async (_, _) =>
        {
            request.Focus();
            await LoadModelsAsync();
        };

        window.ShowDialog();
        if (result is null) settings.Save();
        return result;
    }

    private static double? ParseNumber(string text)
    {
        text = text.Trim().Replace("mm", "", StringComparison.OrdinalIgnoreCase).Trim();
        if (double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out var local)) return local;
        if (double.TryParse(text.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var invariant)) return invariant;
        return null;
    }
}
