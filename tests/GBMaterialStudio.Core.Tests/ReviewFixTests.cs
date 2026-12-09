using Gestaobim.MaterialStudio.Core;
using Xunit;

namespace GBMaterialStudio.Core.Tests;

/// <summary>Casos de borda achados na revisao: cada teste trava um bug corrigido.</summary>
public class RenamePlanEdgeTests
{
    /// <summary>Each old name goes to the given new name.</summary>
    private static List<RenameStep> PlanMap(string[] all, params (string Old, string New)[] moves) =>
        Renamer.PlanTargets(moves.Select((m, i) => ((long)i + 1, m.Old, m.New)).ToList(), all);

    private static RenameStatus StatusOf(List<RenameStep> steps, string old) => steps.Single(s => s.Old == old).Status;

    [Fact]
    public void Name_of_an_item_that_ends_empty_is_not_freed()
    {
        // "X" fica vazio (nao e renomeado) e continua com o nome; "Y" nao pode passar a se chamar "X".
        var steps = PlanMap(["X", "Y"], ("X", ""), ("Y", "X"));
        Assert.Equal(RenameStatus.Empty, StatusOf(steps, "X"));
        Assert.Equal(RenameStatus.Conflict, StatusOf(steps, "Y"));
    }

    [Fact]
    public void Name_of_an_item_in_conflict_is_not_freed()
    {
        // A -> B conflita com B (fora do lote), entao A continua "A"; C -> A precisa conflitar tambem.
        var steps = PlanMap(["A", "B", "C"], ("A", "B"), ("C", "A"));
        Assert.Equal(RenameStatus.Conflict, StatusOf(steps, "A"));
        Assert.Equal(RenameStatus.Conflict, StatusOf(steps, "C"));
    }

    [Fact]
    public void Chain_and_swap_through_names_freed_by_real_renames_still_work()
    {
        Assert.All(PlanMap(["A", "B"], ("A", "B"), ("B", "C")), step => Assert.Equal(RenameStatus.Ok, step.Status));
        Assert.All(PlanMap(["A", "B"], ("A", "B"), ("B", "A")), step => Assert.Equal(RenameStatus.Ok, step.Status));
    }

    [Fact]
    public void Conflicts_cascade_until_stable()
    {
        // B -> Z conflita (Z existe); A -> B entao conflita; C -> A entao conflita tambem.
        var steps = PlanMap(["A", "B", "C", "Z"], ("A", "B"), ("B", "Z"), ("C", "A"));
        Assert.All(steps, step => Assert.Equal(RenameStatus.Conflict, step.Status));
    }

    [Fact]
    public void Plan_with_rules_reports_the_stuck_name_as_conflict()
    {
        // Regra real: "Tinta" vira "" (vazio, fica) e "Tinta 2" perde o " 2" e cairia em "Tinta".
        var rules = new RenameRules { Find = @"^Tinta$| 2$", Replace = "", UseRegex = true };
        var plan = Renamer.Plan([(1, "Tinta"), (2, "Tinta 2")], rules, ["Tinta", "Tinta 2"]);
        Assert.Equal([RenameStatus.Empty, RenameStatus.Conflict], plan.Select(s => s.Status));
    }

    [Fact]
    public void Describe_counts_each_status()
    {
        var steps = new List<RenameStep>
        {
            new(1, "a", "b", RenameStatus.Ok),
            new(2, "c", "d", RenameStatus.Ok),
            new(3, "e", "f", RenameStatus.Conflict),
            new(4, "g", "", RenameStatus.Empty),
            new(5, "h", "h", RenameStatus.Unchanged),
        };
        Assert.Equal("2 para renomear, 1 em conflito (o nome já existe), 1 ficariam sem nome, 1 sem mudança.", Renamer.Describe(steps));
        Assert.Equal("Nenhum material para renomear.", Renamer.Describe([]));
        Assert.Equal("1 para renomear.", Renamer.Describe([new RenameStep(1, "a", "b", RenameStatus.Ok)]));
    }

    [Fact]
    public void Invalid_regex_message_is_in_portuguese()
    {
        var error = Assert.Throws<ArgumentException>(() => Renamer.Apply("x", new RenameRules { Find = "(", UseRegex = true }));
        Assert.StartsWith("Expressão regular inválida", error.Message);
    }
}

public class DuplicateEdgeTests
{
    [Fact]
    public void Materials_without_a_signature_are_never_grouped()
    {
        // A varredura grava assinatura vazia quando nao consegue ler o material: isso nao pode virar um grupo.
        Candidate[] unreadable =
        [
            new(1, "Concreto", "", 0, "", ""),
            new(2, "Vidro", "", 3, "", ""),
            new(3, "Madeira", "", 1, "", ""),
        ];
        Assert.Empty(DuplicateFinder.Group(unreadable, DuplicateBasis.Appearance));
        Assert.Empty(DuplicateFinder.Group(unreadable, DuplicateBasis.Full));
    }

    [Fact]
    public void Readable_duplicates_still_group_beside_unreadable_ones()
    {
        Candidate[] mixed =
        [
            new(1, "A", "", 0, "", ""),
            new(2, "B", "", 0, "", ""),
            new(3, "Grama", "", 2, "verde", "verde"),
            new(4, "Grama 2", "", 0, "verde", "verde"),
        ];
        var group = Assert.Single(DuplicateFinder.Group(mixed));
        Assert.Equal("Grama", group.Primary.Name);
    }
}

public class FamiliesReportTests
{
    [Fact]
    public void Families_section_has_title_header_and_one_line_each()
    {
        var csv = Report.FamiliesCsv([
            new FamilyLine("Porta", 3, 0, []),
            new FamilyLine("Janela; dupla", 4, 2, ["Vidro", "Alumínio \"anodizado\""]),
        ]);
        var lines = csv.Split('\n');
        Assert.Equal(Report.FamiliesTitle, lines[0]);
        Assert.Equal(Report.FamiliesHeader, lines[1]);
        Assert.Equal("Porta;3;0;", lines[2]);
        Assert.Equal("\"Janela; dupla\";4;2;\"Vidro | Alumínio \"\"anodizado\"\"\"", lines[3]);
        Assert.Equal(4, lines.Length);
    }

    [Fact]
    public void Carriage_return_in_a_name_is_quoted()
    {
        var csv = Report.FamiliesCsv([new FamilyLine("Linha\r1", 1, 0, [])]);
        Assert.Contains("\"Linha\r1\"", csv);
    }
}

[Collection("uses-environment")]
public class UpdateStateEdgeTests
{
    [Fact]
    public void Last_check_in_the_future_is_due()
    {
        var now = new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
        var state = new UpdateState { LastCheckUtc = now.AddDays(30) };
        Assert.True(state.Due(now));
    }

    [Fact]
    public void Remembered_release_is_offered_while_still_newer()
    {
        var state = new UpdateState();
        state.Remember(new ReleaseInfo(new Version(0, 6, 0, 0), "v0.6.0", "https://github.com/valber99/Gestaobim-plugins/releases/tag/v0.6.0", ""));
        Assert.Equal("v0.6.0", state.KnownNewer(new Version(0, 5, 9, 0))?.Tag);
        Assert.Equal("https://gestaobim.com/plugins", state.KnownNewer(new Version(0, 5, 9, 0))?.Url);
        Assert.Null(state.KnownNewer(new Version(0, 6, 0, 0)));
        Assert.Null(state.KnownNewer(new Version(1, 0, 0, 0)));
    }

    [Fact]
    public void Forgetting_and_foreign_urls_give_nothing()
    {
        var state = new UpdateState { LatestTag = "v9.0.0", LatestUrl = "https://evil.example/x" };
        Assert.Null(state.KnownNewer(new Version(0, 1, 0, 0)));
        state.Remember(null);
        Assert.Equal("", state.LatestTag);
        Assert.Null(state.KnownNewer(new Version(0, 1, 0, 0)));
    }

    [Fact]
    public void Remembered_release_survives_save_and_load()
    {
        using var home = new TempHome();
        var state = new UpdateState { LastCheckUtc = new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc) };
        state.Remember(new ReleaseInfo(new Version(0, 6, 0, 0), "v0.6.0", "https://github.com/valber99/Gestaobim-plugins/releases/tag/v0.6.0", ""));
        state.Save();
        var loaded = UpdateState.Load();
        Assert.Equal("v0.6.0", loaded.LatestTag);
        Assert.Equal(state.LastCheckUtc, loaded.LastCheckUtc);
        Assert.NotNull(loaded.KnownNewer(new Version(0, 5, 9, 0)));
    }
}

[Collection("uses-environment")]
public class SettingsSaveTests
{
    [Fact]
    public void Saving_keeps_other_keys()
    {
        using var home = new TempHome();
        File.WriteAllText(StoragePaths.SettingsFile, "{\"library_dir\":\"X\",\"other\":1}");
        Settings.SaveLibraryDirectory(@"D:\Biblioteca");
        var text = File.ReadAllText(StoragePaths.SettingsFile);
        Assert.Contains("\"other\": 1", text);
        Assert.Equal(@"D:\Biblioteca", Settings.LibraryDirectory);
    }

    [Fact]
    public void Corrupt_file_is_not_overwritten_by_save()
    {
        using var home = new TempHome();
        File.WriteAllText(StoragePaths.SettingsFile, "{not json");
        Assert.Throws<StoreException>(() => Settings.SaveLibraryDirectory(@"D:\Biblioteca"));
        Assert.Equal("{not json", File.ReadAllText(StoragePaths.SettingsFile));
        Assert.DoesNotContain(Directory.GetFiles(home.Path), f => f.EndsWith(".tmp"));
    }

    [Fact]
    public void Non_object_file_is_not_overwritten_by_save()
    {
        using var home = new TempHome();
        File.WriteAllText(StoragePaths.SettingsFile, "[1,2]");
        Assert.Throws<StoreException>(() => Settings.SaveLibraryDirectory(@"D:\Biblioteca"));
        Assert.Equal("[1,2]", File.ReadAllText(StoragePaths.SettingsFile));
    }

    [Fact]
    public void Saved_folder_is_trimmed_and_blank_means_default()
    {
        using var home = new TempHome();
        Settings.SaveLibraryDirectory("   ");
        Assert.Equal(home.Path, Settings.LibraryDirectory);
        Settings.SaveLibraryDirectory(@"  D:\Lib  ");
        Assert.Equal(@"D:\Lib", Settings.ConfiguredLibraryDirectory);
    }
}
