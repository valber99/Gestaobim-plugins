using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using Autodesk.Revit.DB;
using Gestaobim.MaterialStudio.Core;
using Gestaobim.MaterialStudio.Revit;
using Microsoft.Win32;

namespace Gestaobim.MaterialStudio.UI;

/// <summary>
/// O organizador aberto ao lado do Revit. A varredura roda em passos pelo RevitDispatcher (Revit so aceita API na
/// thread dele), com barra de progresso e cancelar, entao o Revit continua respondendo enquanto a janela trabalha.
/// </summary>
public partial class OrganizeWindow : Window
{
    private const string WindowTitle = "Gestão BIM | Organizar materiais";
    private static OrganizeWindow? _current;

    private readonly Document _doc;
    private readonly HashSet<long> _preferred = [];
    private List<MaterialRow> _rows = [];
    private List<MaterialRow> _visible = [];
    private List<DuplicateGroup> _groups = [];
    private List<ElementId> _orphans = [];
    private List<string> _warnings = [];
    private List<FamilyReport> _families = [];
    private OrganizerScan? _scan;
    private FamilyScanJob? _familyJob;
    private string _afterScan = "";
    private bool _busy;
    private bool _closed;
    private bool _ready;

    public OrganizeWindow(Document doc)
    {
        _doc = doc;
        InitializeComponent();
        Search.TextChanged += (_, _) => ApplyFilter();
        CmbFilter.SelectionChanged += (_, _) => { if (_ready) ApplyFilter(); };
        CmbBasis.SelectionChanged += (_, _) => { if (_ready) Regroup(); };
        Rows.SelectionChanged += (_, _) => UpdateDetail();
        BtnRefresh.Click += (_, _) => BeginScan();
        BtnSelectUnused.Click += (_, _) => SelectWhere(row => row.Unused);
        BtnSelectDuplicates.Click += (_, _) => SelectWhere(row => row.DuplicateOf.Length > 0);
        BtnPrimary.Click += (_, _) => OnMakePrimary();
        BtnConsolidate.Click += (_, _) => OnConsolidate();
        BtnDelete.Click += (_, _) => OnDelete();
        BtnCsv.Click += (_, _) => OnExport();
        BtnFamilies.Click += (_, _) => BeginFamilies();
        BtnPreview.Click += (_, _) => OnPreview();
        BtnApplyRename.Click += (_, _) => OnApplyRename();
        BtnCancel.Click += (_, _) => Cancel();
        BtnClose.Click += (_, _) => Close();
        Dialogs.ClearOnEscape(Search);
        // Enter in the rename boxes previews, like the Pré-visualizar button (only while it is enabled).
        Dialogs.OnEnter(() => { if (BtnPreview.IsEnabled) OnPreview(); }, TxtFind, TxtReplace, TxtPrefix, TxtSuffix);
        _ready = true;
        Dialogs.Attach(this);
        BeginScan();
    }

    /// <summary>Mostra o organizador sem bloquear o Revit; se ja esta aberto, so traz para a frente.</summary>
    public static void Show(Document doc)
    {
        if (_current is { IsLoaded: true } open)
        {
            if (open.ShowsDocument(doc))
            {
                if (open.WindowState == WindowState.Minimized) open.WindowState = WindowState.Normal;
                open.Activate();
                return;
            }
            // Aberto para outro projeto (ou um que ja foi fechado): a lista velha nao vale para este documento.
            if (open._busy)
            {
                Dialogs.Alert($"O organizador ainda está trabalhando em \"{open.DocumentTitle}\". Espere terminar ou cancele, e tente de novo.", WindowTitle);
                open.Activate();
                return;
            }
            open.Close();
        }

        var window = new OrganizeWindow(doc);
        _current = window;
        window.Closed += (_, _) =>
        {
            window._closed = true;
            if (ReferenceEquals(_current, window)) _current = null;
        };
        window.Show();
    }

    // ------------------------------------------------------------------ estado da janela

    private bool ShowsDocument(Document doc)
    {
        try { return _doc.IsValidObject && _doc.Equals(doc); }
        catch (Exception) { return false; }
    }

    private string DocumentTitle
    {
        get
        {
            try { return _doc.IsValidObject ? _doc.Title : "projeto fechado"; }
            catch (Exception) { return "projeto fechado"; }
        }
    }

    private DuplicateBasis Basis => CmbBasis.SelectedIndex == 1 ? DuplicateBasis.Full : DuplicateBasis.Appearance;

    private void Say(string text) => TxtStatus.Text = text;

    private void Ui(Action action)
    {
        if (_closed) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, action);
    }

    /// <summary>Trava os botoes enquanto o Revit trabalha. So varreduras podem ser canceladas no meio.</summary>
    private void Begin(string text, bool cancellable = false)
    {
        _busy = true;
        Cursor = Cursors.Wait;
        BtnRefresh.IsEnabled = false;
        BtnSelectUnused.IsEnabled = false;
        BtnSelectDuplicates.IsEnabled = false;
        BtnPrimary.IsEnabled = false;
        BtnConsolidate.IsEnabled = false;
        BtnDelete.IsEnabled = false;
        BtnCsv.IsEnabled = false;
        BtnFamilies.IsEnabled = false;
        BtnPreview.IsEnabled = false;
        BtnApplyRename.IsEnabled = false;
        BtnCancel.IsEnabled = cancellable;
        Progress.Visibility = System.Windows.Visibility.Visible;
        Progress.IsIndeterminate = true;
        Say(text);
    }

    private void End(string text)
    {
        _busy = false;
        Cursor = null;
        BtnRefresh.IsEnabled = true;
        BtnSelectUnused.IsEnabled = true;
        BtnSelectDuplicates.IsEnabled = true;
        BtnPrimary.IsEnabled = true;
        BtnConsolidate.IsEnabled = true;
        BtnDelete.IsEnabled = true;
        BtnCsv.IsEnabled = true;
        BtnFamilies.IsEnabled = true;
        BtnPreview.IsEnabled = true;
        BtnApplyRename.IsEnabled = true;
        BtnCancel.IsEnabled = false;
        Progress.Visibility = System.Windows.Visibility.Collapsed;
        Progress.IsIndeterminate = false;
        UpdateEmptyState();
        Say(text);
        if (_afterScan.Length == 0) return;
        Say(_afterScan);
        _afterScan = "";
    }

    private void ShowProgress(int done, int total, string phase)
    {
        Progress.Visibility = System.Windows.Visibility.Visible;
        Progress.IsIndeterminate = total <= 0;
        Progress.Maximum = Math.Max(1, total);
        Progress.Value = Math.Min(done, Progress.Maximum);
        Say($"{phase}: {done} de {total}");
    }

    private void Fail(Exception error) => Ui(() =>
    {
        _afterScan = "";
        End("A operação falhou.");
        Dialogs.Alert($"A operação não terminou.\n\n{error.Message}", WindowTitle);
    });

    private void Cancel()
    {
        if (_scan is not null) _scan.Canceled = true;
        if (_familyJob is not null) _familyJob.Canceled = true;
        BtnCancel.IsEnabled = false;
        Say("Cancelando...");
    }

    // ------------------------------------------------------------------ varredura

    private void BeginScan()
    {
        if (_busy) return;
        _preferred.Clear();
        _scan = null;
        _rows = [];
        _groups = [];
        _orphans = [];
        _warnings = [];
        _visible = [];
        Rows.ItemsSource = _visible;
        TxtUses.Text = "";
        Summary();
        Begin("Lendo materiais...", cancellable: true);
        UpdateEmptyState();
        RevitDispatcher.Post(() =>
        {
            OrganizerScan scan;
            try { scan = new OrganizerScan(_doc); }
            catch (Exception error) { Fail(error); return; }
            _scan = scan;
            PumpScan(scan);
        });
    }

    private void PumpScan(OrganizerScan scan)
    {
        if (_closed) return;
        bool more;
        try { more = scan.Step(); }
        catch (Exception error) { Fail(error); return; }
        var done = scan.Done;
        var total = scan.Total;
        var phase = scan.PhaseText;
        var canceled = scan.Canceled;
        Ui(() =>
        {
            if (canceled)
            {
                End("Varredura cancelada. Clique em Atualizar para ler a lista de novo.");
                return;
            }
            ShowProgress(done, total, phase);
            if (more) RevitDispatcher.Post(() => PumpScan(scan));
            else FinishScan();
        });
    }

    private void FinishScan()
    {
        var result = _scan?.Result;
        _rows = result?.Rows.ToList() ?? [];
        _orphans = result?.OrphanAssets.ToList() ?? [];
        _warnings = result?.Warnings.ToList() ?? [];
        Regroup();
        var text = $"{_rows.Count} material(is) lido(s)";
        if (_orphans.Count > 0) text += $"  |  {_orphans.Count} aparência(s) sem material";
        if (_warnings.Count > 0) text += $"  |  {_warnings.Count} aviso(s): {_warnings[0]}";
        End(text);
    }

    private void Regroup()
    {
        _groups = Hygiene.AssignDuplicates(_rows, Basis, _preferred);
        Summary();
        ApplyFilter();
    }

    private void Summary()
    {
        TxtSummary.Text =
            $"{_rows.Count} materiais  |  {_rows.Count(r => r.Unused)} não usados  |  " +
            $"{_rows.Count(r => r.DuplicateOf.Length > 0)} duplicados em {_groups.Count} grupo(s)";
    }

    private void ApplyFilter()
    {
        if (!_ready) return;
        var selected = Selected().Select(row => row.Key).ToHashSet();
        var text = Search.Text.Trim();
        var mode = CmbFilter.SelectedIndex;
        _visible = _rows.Where(row =>
        {
            if (mode == 1 && !row.Unused) return false;
            if (mode == 2 && row.DuplicateOf.Length == 0) return false;
            return text.Length == 0 ||
                   $"{row.Name} {row.MaterialClass} {row.DuplicateOf}".Contains(text, StringComparison.OrdinalIgnoreCase);
        }).ToList();
        Rows.ItemsSource = _visible;
        UpdateEmptyState();
        if (selected.Count > 0)
            foreach (var row in _visible.Where(row => selected.Contains(row.Key)))
                Rows.SelectedItems.Add(row);
        UpdateDetail();
    }

    /// <summary>Lista vazia diz por que: ainda lendo, projeto sem material ou filtro sem resultado.</summary>
    private void UpdateEmptyState()
    {
        if (_visible.Count > 0)
        {
            EmptyState.Visibility = System.Windows.Visibility.Collapsed;
            return;
        }
        EmptyState.Text = _busy && _rows.Count == 0 ? "Lendo os materiais do projeto..."
            : _rows.Count == 0 ? "Nenhum material encontrado. Clique em Atualizar para ler o projeto de novo."
            : "Nenhum material corresponde à busca ou ao filtro escolhido.";
        EmptyState.Visibility = System.Windows.Visibility.Visible;
    }

    private List<MaterialRow> Selected() => Rows.SelectedItems.Cast<MaterialRow>().ToList();

    private void SelectWhere(Func<MaterialRow, bool> predicate)
    {
        Rows.SelectedItems.Clear();
        var count = 0;
        foreach (var row in _visible.Where(predicate))
        {
            Rows.SelectedItems.Add(row);
            count++;
        }
        Say($"{count} selecionado(s).");
    }

    private void UpdateDetail()
    {
        var chosen = Selected();
        if (chosen.Count == 0)
        {
            TxtUses.Text = _rows.Count == 0 ? "" : "Selecione um material para ver onde ele é usado.";
            return;
        }
        if (chosen.Count > 1)
        {
            TxtUses.Text = $"{chosen.Count} materiais selecionados.";
            return;
        }

        var row = chosen[0];
        var text = new StringBuilder();
        text.AppendLine(row.Name);
        if (row.MaterialClass.Length > 0) text.AppendLine(row.MaterialClass);
        text.AppendLine(row.Protected ? "em uso (protegido pelo Revit)" : $"{row.Usage} uso(s)");
        var group = _groups.FirstOrDefault(g => g.Primary.Key == row.Key || g.Duplicates.Any(d => d.Key == row.Key));
        if (group is not null) text.AppendLine($"grupo com {group.Duplicates.Count + 1}: principal {group.Primary.Name}");
        if (row.ColorHex.Length > 0) text.AppendLine($"cor: {row.ColorHex}");
        if (row.Texture.Length > 0) text.AppendLine($"textura: {Path.GetFileName(row.Texture)}");
        if (row.PaintedIn.Count > 0) text.AppendLine($"{row.PaintedIn.Count} elemento(s) com face pintada");
        text.AppendLine();
        foreach (var use in row.Uses) text.AppendLine(use.Label);
        if (row.Uses.Count == 0)
            text.AppendLine(row.Protected ? "(o Revit mantém, mas a varredura não achou referência)" : "(nenhuma referência)");
        TxtUses.Text = text.ToString();
    }

    // ------------------------------------------------------------------ duplicados

    private void OnMakePrimary()
    {
        var chosen = Selected();
        if (chosen.Count != 1)
        {
            Say("Selecione um único material para ser o principal do grupo.");
            return;
        }

        var row = chosen[0];
        var group = _groups.FirstOrDefault(g => g.Primary.Key == row.Key || g.Duplicates.Any(d => d.Key == row.Key));
        if (group is null)
        {
            Say("Este material não está em um grupo de duplicados no critério atual.");
            return;
        }

        var signature = Basis == DuplicateBasis.Full ? row.Full : row.Appearance;
        var sameGroup = _rows.Where(other => (Basis == DuplicateBasis.Full ? other.Full : other.Appearance) == signature)
            .Select(other => other.Key)
            .ToHashSet();
        _preferred.RemoveWhere(sameGroup.Contains);
        _preferred.Add(row.Key);
        Regroup();
        Say($"{row.Name} será o principal: os outros passam a apontar para ele ao consolidar.");
    }

    private void OnConsolidate()
    {
        if (_busy) return;
        var duplicates = _groups.Sum(group => group.Duplicates.Count);
        if (duplicates == 0)
        {
            Say("Nenhum duplicado no critério atual. Tente \"só aparência\" para comparar mais materiais.");
            return;
        }

        var painted = _rows.Where(row => row.DuplicateOf.Length > 0).Sum(row => row.PaintedIn.Count);
        var question =
            $"Consolidar {duplicates} duplicado(s) em {_groups.Count} material(is) principal(is)?\n\n" +
            "As camadas dos tipos, os parâmetros de material, as categorias e as faces pintadas passam a apontar para o principal.\n" +
            (painted > 0 ? $"{painted} elemento(s) com face pintada serão repintados.\n" : "") +
            "Depois da troca, o Revit diz o que ficou sem uso e só isso é excluído.\n\nCtrl+Z desfaz tudo.";
        if (!Dialogs.Alert(question, WindowTitle, ask: true)) return;

        var groups = _groups.ToList();
        var rows = _rows.ToDictionary(row => row.Key);
        Begin("Trocando referências...");
        RevitDispatcher.Post(() =>
        {
            ConsolidateResult result;
            try { result = OrganizeActions.Consolidate(_doc, groups, rows); }
            catch (Exception error) { Fail(error); return; }
            var message = result.Summary;
            if (result.Failures.Count > 0) message += $"\n{result.Failures.Count} aviso(s): {result.Failures[0]}";
            _afterScan = message;
            if (result.Kept.Count > 0) Dialogs.Alert(message, WindowTitle);
            Ui(BeginScan);
        });
    }

    // ------------------------------------------------------------------ excluir e exportar

    private void OnDelete()
    {
        if (_busy) return;
        var chosen = Selected().Where(row => row.Unused).ToList();
        if (chosen.Count == 0)
        {
            Say("Selecione materiais \"não usados\". Os em uso nunca são excluídos.");
            return;
        }

        var assets = _orphans.Count;
        var question = $"Excluir {chosen.Count} material(is) não usado(s)" +
                       (assets > 0 ? $" e {assets} aparência(s) sem material" : "") +
                       "?\n\nCtrl+Z desfaz.";
        if (!Dialogs.Alert(question, WindowTitle, ask: true)) return;

        var orphans = _orphans.ToList();
        Begin("Excluindo...");
        RevitDispatcher.Post(() =>
        {
            DeleteResult result;
            try { result = OrganizeActions.DeleteUnused(_doc, chosen, orphans); }
            catch (Exception error) { Fail(error); return; }
            var message = $"{result.Deleted.Count} material(is) e {result.AssetsDeleted} aparência(s) excluídos.";
            if (result.Failures.Count > 0) message += $" {result.Failures.Count} mantido(s): {result.Failures[0]}";
            _afterScan = message;
            Ui(BeginScan);
        });
    }

    private void OnExport()
    {
        if (_rows.Count == 0)
        {
            Say("Nada para exportar ainda.");
            return;
        }

        var text = new StringBuilder(Report.Csv(_rows.Select(row => new ReportLine(
            row.Name, row.MaterialClass, row.Usage, row.Protected, row.DuplicateOf,
            row.Uses.Select(use => use.Label).ToList()))));

        if (_families.Count > 0)
        {
            text.Append("\n\n");
            text.Append(Report.FamiliesCsv(_families.Select(family =>
                new FamilyLine(family.Name, family.Materials, family.Unused, family.UnusedNames))));
        }

        var dialog = new SaveFileDialog
        {
            Filter = "CSV (*.csv)|*.csv",
            FileName = CsvFileName(),
            Title = "Salvar relatório",
        };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            File.WriteAllText(dialog.FileName, text.ToString(), new UTF8Encoding(true));
            Say($"Relatório salvo em {dialog.FileName}");
        }
        catch (Exception error)
        {
            Dialogs.Alert($"Não foi possível gravar o CSV.\n\n{error.Message}", WindowTitle);
        }
    }

    /// <summary>"materiais - Projeto.csv", sem caracteres que o Windows recusa em nome de arquivo.</summary>
    private string CsvFileName()
    {
        var title = DocumentTitle;
        var safe = new string(title.Select(ch => Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch).ToArray()).Trim();
        return safe.Length == 0 ? "materiais.csv" : $"materiais - {safe}.csv";
    }

    // ------------------------------------------------------------------ familias

    private void BeginFamilies()
    {
        if (_busy) return;
        _families = [];
        TxtFamilies.Text = "";
        FamilyPanel.IsExpanded = true;
        Begin("Abrindo famílias...", cancellable: true);
        RevitDispatcher.Post(() =>
        {
            FamilyScanJob job;
            try { job = new FamilyScanJob(_doc); }
            catch (Exception error) { Fail(error); return; }
            _familyJob = job;
            PumpFamilies(job);
        });
    }

    private void PumpFamilies(FamilyScanJob job)
    {
        if (_closed) return;
        bool more;
        try { more = job.Step(); }
        catch (Exception error) { Fail(error); return; }
        var done = job.Done;
        var total = job.Total;
        var phase = job.Phase;
        var canceled = job.Canceled;
        Ui(() =>
        {
            if (canceled)
            {
                End("Análise de famílias cancelada.");
                return;
            }
            ShowProgress(done, total, phase);
            if (more) RevitDispatcher.Post(() => PumpFamilies(job));
            else FinishFamilies();
        });
    }

    private void FinishFamilies()
    {
        _families = _familyJob?.Reports.ToList() ?? [];
        var lines = new List<string>();
        foreach (var family in _families.OrderByDescending(family => family.Unused).ThenBy(family => family.Name))
            lines.Add(family.Summary);
        var warnings = _familyJob?.Warnings ?? [];
        if (warnings.Count > 0)
        {
            lines.Add("");
            lines.AddRange(warnings);
        }
        TxtFamilies.Text = lines.Count == 0 ? "Nenhuma família carregada no projeto." : string.Join(Environment.NewLine, lines);
        var withUnused = _families.Count(family => family.Unused > 0);
        End($"{_families.Count} família(s) analisada(s), {withUnused} com material sem uso");
    }

    // ------------------------------------------------------------------ renomear

    private RenameRules BuildRules() => new()
    {
        Find = TxtFind.Text,
        Replace = TxtReplace.Text,
        UseRegex = ChkRegex.IsChecked == true,
        Prefix = TxtPrefix.Text,
        Suffix = TxtSuffix.Text,
        Case = (CaseMode)Math.Max(0, CmbCase.SelectedIndex),
    };

    private static string StateText(RenameStatus status) => status switch
    {
        RenameStatus.Ok => "ok",
        RenameStatus.Unchanged => "igual",
        RenameStatus.Empty => "vazio",
        _ => "conflito",
    };

    private List<RenameStep> Plan()
    {
        var targets = Selected();
        if (targets.Count == 0) targets = _visible.ToList();
        if (targets.Count == 0) return [];
        var steps = Renamer.Plan(targets.Select(target => (target.Key, target.Name)).ToList(), BuildRules(), _rows.Select(row => row.Name));
        var byKey = targets.ToDictionary(target => target.Key);
        foreach (var step in steps)
        {
            var row = byKey[step.Key];
            row.NewName = step.Status == RenameStatus.Unchanged ? "" : step.New;
            row.State = StateText(step.Status);
        }
        return steps;
    }

    private void OnPreview()
    {
        List<RenameStep> steps;
        try { steps = Plan(); }
        catch (ArgumentException error) { Dialogs.Alert(error.Message, WindowTitle); return; }
        Say(Renamer.Describe(steps));
    }

    private void OnApplyRename()
    {
        if (_busy) return;
        List<RenameStep> steps;
        try { steps = Plan(); }
        catch (ArgumentException error) { Dialogs.Alert(error.Message, WindowTitle); return; }
        var ready = steps.Where(step => step.Status == RenameStatus.Ok).ToList();
        if (ready.Count == 0)
        {
            Say("Nada para renomear. Confira a pré-visualização.");
            return;
        }
        var skipped = steps.Count(step => step.Status is RenameStatus.Conflict or RenameStatus.Empty);
        var question = $"Renomear {ready.Count} material(is)?";
        if (skipped > 0) question += $"\n{skipped} em conflito ou sem nome ficam como estão.";
        question += "\n\nVocê pode desfazer com Ctrl+Z.";
        if (!Dialogs.Alert(question, WindowTitle, ask: true)) return;

        var rows = _rows;
        Begin("Renomeando...");
        RevitDispatcher.Post(() =>
        {
            int renamed;
            try { renamed = Hygiene.Rename(_doc, ready, rows); }
            catch (Exception error) { Fail(error); return; }
            _afterScan = $"{renamed} material(is) renomeado(s).";
            Ui(BeginScan);
        });
    }
}