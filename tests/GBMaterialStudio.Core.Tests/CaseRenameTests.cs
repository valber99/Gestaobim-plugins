using Gestaobim.MaterialStudio.Core;
using Xunit;

namespace GBMaterialStudio.Core.Tests;

/// <summary>O Revit compara nomes de material sem diferenciar maiusculas: o Editor precisa seguir a mesma regra.</summary>
public class CaseRenameTests
{
    [Fact]
    public void Changing_only_the_case_of_the_material_itself_is_ok()
    {
        var step = Renamer.PlanOne("Concreto", "concreto", ["Concreto", "Aço"]);
        Assert.Equal(RenameStatus.Ok, step.Status);
        Assert.Equal("concreto", step.New);
        Assert.True(Renamer.OnlyCaseChanges(step.Old, step.New));
    }

    [Fact]
    public void Case_change_works_even_when_the_list_does_not_include_the_material_itself()
    {
        // ApplyIdentityChanges passa so os outros materiais.
        Assert.Equal(RenameStatus.Ok, Renamer.PlanOne("Concreto", "CONCRETO", ["Aço"]).Status);
    }

    [Fact]
    public void Name_used_by_another_material_with_other_case_is_a_conflict()
    {
        var step = Renamer.PlanOne("Concreto 2", "aço", ["Concreto 2", "Aço"]);
        Assert.Equal(RenameStatus.Conflict, step.Status);
        Assert.False(Renamer.OnlyCaseChanges(step.Old, step.New));
    }

    [Fact]
    public void Accented_letters_are_compared_without_case()
    {
        Assert.Equal(RenameStatus.Conflict, Renamer.PlanOne("Piso", "ÁGUA", ["Água"]).Status);
        Assert.True(Renamer.OnlyCaseChanges("Água", "ÁGUA"));
    }

    [Theory]
    [InlineData("Concreto", RenameStatus.Unchanged)]
    [InlineData("  Concreto  ", RenameStatus.Unchanged)]
    [InlineData("", RenameStatus.Empty)]
    [InlineData("   ", RenameStatus.Empty)]
    [InlineData(null, RenameStatus.Empty)]
    [InlineData(" Concreto Novo ", RenameStatus.Ok)]
    public void Requested_name_is_trimmed(string? requested, RenameStatus expected)
    {
        var step = Renamer.PlanOne("Concreto", requested, ["Aço"]);
        Assert.Equal(expected, step.Status);
        if (expected == RenameStatus.Ok) Assert.Equal("Concreto Novo", step.New);
    }

    [Theory]
    [InlineData("A", "A", false)]
    [InlineData("A", "B", false)]
    [InlineData("A", "a", true)]
    [InlineData(null, "a", false)]
    public void Only_case_changes(string? old, string next, bool expected) =>
        Assert.Equal(expected, Renamer.OnlyCaseChanges(old, next));

    [Fact]
    public void Batch_rename_also_accepts_a_case_only_change_and_flags_case_conflicts()
    {
        var steps = Renamer.PlanTargets([(1, "Concreto", "concreto"), (2, "Vidro", "AÇO")], ["Concreto", "Vidro", "Aço"]);
        Assert.Equal(RenameStatus.Ok, steps[0].Status);
        Assert.Equal(RenameStatus.Conflict, steps[1].Status);
    }
}

[Collection("uses-environment")]
public class UpdateStateLegacyTests
{
    [Fact]
    public void Old_file_with_ignored_tag_still_loads_and_the_key_is_dropped_on_save()
    {
        using var home = new TempHome();
        var file = Path.Combine(StoragePaths.Home, "update-check.json");
        File.WriteAllText(file,
            "{\"last_check_utc\":\"2026-06-01T12:00:00.0000000Z\",\"ignored_tag\":\"v0.6.0\"," +
            "\"latest_tag\":\"v0.6.0\",\"latest_url\":\"https://github.com/valber99/Gestaobim-plugins/releases/tag/v0.6.0\"}");
        var loaded = UpdateState.Load();
        Assert.Equal("v0.6.0", loaded.LatestTag);
        Assert.Equal(new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc), loaded.LastCheckUtc.ToUniversalTime());
        loaded.Save();
        Assert.DoesNotContain("ignored_tag", File.ReadAllText(file));
        Assert.Equal("v0.6.0", UpdateState.Load().LatestTag);
    }
}
