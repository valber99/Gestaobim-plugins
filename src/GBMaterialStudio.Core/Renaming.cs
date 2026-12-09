using System.Text.RegularExpressions;

namespace Gestaobim.MaterialStudio.Core;

public enum CaseMode { Keep, Title, Upper, Lower, Sentence }

public enum RenameStatus { Ok, Unchanged, Empty, Conflict }

/// <summary>How the names of a batch are transformed.</summary>
public sealed class RenameRules
{
    public string Find { get; init; } = "";
    public string Replace { get; init; } = "";
    public bool UseRegex { get; init; }
    public bool IgnoreCase { get; init; } = true;
    public string Prefix { get; init; } = "";
    public string Suffix { get; init; } = "";
    public CaseMode Case { get; init; } = CaseMode.Keep;
    public bool CollapseSpaces { get; init; } = true;
}

public sealed record RenameStep(long Key, string Old, string New, RenameStatus Status);

public static class Renamer
{
    private static readonly HashSet<string> LowerWords = new(StringComparer.Ordinal)
    {
        "de", "da", "do", "das", "dos", "e", "em", "com", "para", "a", "o",
    };

    /// <summary>Applies the rules to one name. Throws <see cref="ArgumentException"/> for an invalid regular expression.</summary>
    public static string Apply(string? name, RenameRules rules)
    {
        var text = name ?? "";
        if (rules.Find.Length > 0)
        {
            var options = rules.IgnoreCase ? RegexOptions.IgnoreCase | RegexOptions.CultureInvariant : RegexOptions.CultureInvariant;
            try
            {
                if (rules.UseRegex)
                {
                    // Python-style \1 references are what users type; .NET wants ${1}.
                    var replacement = Regex.Replace(rules.Replace, @"\\(\d+)", "$${$1}");
                    text = Regex.Replace(text, rules.Find, replacement, options);
                }
                else
                {
                    var literal = rules.Replace;
                    text = Regex.Replace(text, Regex.Escape(rules.Find), _ => literal, options);
                }
            }
            catch (RegexParseException error)
            {
                throw new ArgumentException($"Expressão regular inválida: {error.Message}", nameof(rules), error);
            }
        }
        if (rules.CollapseSpaces)
            text = Regex.Replace(text, @"\s+", " ");
        text = ApplyCase(text.Trim(), rules.Case);
        return rules.Prefix + text + rules.Suffix;
    }

    private static string ApplyCase(string text, CaseMode mode) => mode switch
    {
        CaseMode.Upper => text.ToUpperInvariant(),
        CaseMode.Lower => text.ToLowerInvariant(),
        CaseMode.Title => Title(text),
        CaseMode.Sentence => text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..].ToLowerInvariant(),
        _ => text,
    };

    private static string Title(string text)
    {
        var words = text.Split(' ');
        for (var i = 0; i < words.Length; i++)
        {
            var lowered = words[i].ToLowerInvariant();
            words[i] = i > 0 && LowerWords.Contains(lowered)
                ? lowered
                : lowered.Length == 0 ? lowered : char.ToUpperInvariant(lowered[0]) + lowered[1..];
        }
        return string.Join(' ', words);
    }

    /// <summary>
    /// Plans a batch rename. A name is a conflict when another material outside the batch already
    /// uses it, or when two renamed items would end up with the same name. Comparison ignores case.
    /// Names freed by the batch can be reused, so swaps and chains are valid; apply them in two phases.
    /// An item that is not renamed (empty result or conflict) keeps its old name, so that name is not freed:
    /// the plan is repeated until no other item counts on it.
    /// </summary>
    public static List<RenameStep> Plan(IReadOnlyList<(long Key, string Old)> items, RenameRules rules, IEnumerable<string> allNames) =>
        PlanTargets(items.Select(i => (i.Key, i.Old, Apply(i.Old, rules))).ToList(), allNames);

    /// <summary>Same as <see cref="Plan"/>, for names already computed (each item says its own new name).</summary>
    public static List<RenameStep> PlanTargets(IReadOnlyList<(long Key, string Old, string New)> proposed, IEnumerable<string> allNames)
    {
        var moving = new HashSet<string>(proposed.Select(i => i.Old), StringComparer.OrdinalIgnoreCase);
        var occupied = new HashSet<string>(allNames, StringComparer.OrdinalIgnoreCase);
        occupied.ExceptWith(moving);

        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in proposed)
            counts[p.New] = counts.GetValueOrDefault(p.New) + 1;

        while (true)
        {
            var steps = new List<RenameStep>(proposed.Count);
            var stuck = false;
            foreach (var (key, old, next) in proposed)
            {
                RenameStatus status;
                if (string.IsNullOrWhiteSpace(next)) status = RenameStatus.Empty;
                else if (next == old) status = RenameStatus.Unchanged;
                else if (occupied.Contains(next) || counts[next] > 1) status = RenameStatus.Conflict;
                else status = RenameStatus.Ok;
                steps.Add(new RenameStep(key, old, next, status));
                // The item stays with its old name: nobody else may take it.
                if (status is RenameStatus.Empty or RenameStatus.Conflict && occupied.Add(old))
                    stuck = true;
            }
            if (!stuck) return steps;
        }
    }

    /// <summary>
    /// Plans renaming a single material (the Editor's name field). The requested name is trimmed and compared
    /// ignoring case, as Revit does: "Concreto" → "concreto" is a valid rename of the material itself, while a
    /// name that another material already uses with any capitalization is a <see cref="RenameStatus.Conflict"/>.
    /// </summary>
    public static RenameStep PlanOne(string? current, string? requested, IEnumerable<string> allNames)
    {
        var old = current ?? "";
        return PlanTargets([(0L, old, (requested ?? "").Trim())], allNames.Append(old))[0];
    }

    /// <summary>
    /// True when the two names differ only in capitalization. Revit refuses such a rename directly (it sees the
    /// name as taken by the material itself), so it must go through a temporary name first, like <c>Hygiene.Rename</c>.
    /// </summary>
    public static bool OnlyCaseChanges(string? old, string? next) =>
        old is not null && next is not null && old != next && string.Equals(old, next, StringComparison.OrdinalIgnoreCase);

    /// <summary>One line for the status bar: how many will be renamed, conflict, come out empty or stay the same.</summary>
    public static string Describe(IReadOnlyCollection<RenameStep> steps)
    {
        if (steps.Count == 0) return "Nenhum material para renomear.";
        int Count(RenameStatus status) => steps.Count(s => s.Status == status);
        var parts = new List<string> { $"{Count(RenameStatus.Ok)} para renomear" };
        if (Count(RenameStatus.Conflict) is var conflicts and > 0) parts.Add($"{conflicts} em conflito (o nome já existe)");
        if (Count(RenameStatus.Empty) is var empty and > 0) parts.Add($"{empty} ficariam sem nome");
        if (Count(RenameStatus.Unchanged) is var same and > 0) parts.Add($"{same} sem mudança");
        return string.Join(", ", parts) + ".";
    }
}

/// <summary>Como dois materiais sao comparados: so a aparencia (mais duplicados) ou aparencia + classe e categoria.</summary>
public enum DuplicateBasis { Appearance, Full }

/// <summary>
/// Um material candidato a duplicado, com as duas assinaturas. A comparacao usa uma delas (o criterio escolhido);
/// a outra fica disponivel para a janela mostrar por que um material entrou ou nao no grupo.
/// </summary>
public sealed record Candidate(long Key, string Name, string Class, int Usage, string Appearance, string Full)
{
    public string SignatureFor(DuplicateBasis basis) => basis == DuplicateBasis.Appearance ? Appearance : Full;
}

public sealed record DuplicateGroup(Candidate Primary, IReadOnlyList<Candidate> Duplicates);

public static class DuplicateFinder
{
    /// <summary>
    /// Groups candidates that share the chosen signature. The primary is the material the user marked as
    /// primary, else the most used one; ties go to the shortest name, then alphabetical order, so the result is
    /// stable run to run.
    /// </summary>
    public static List<DuplicateGroup> Group(IEnumerable<Candidate> candidates, DuplicateBasis basis = DuplicateBasis.Full, IReadOnlySet<long>? preferred = null)
    {
        var groups = new List<DuplicateGroup>();
        // A material whose signature could not be read has an empty one: it is never a duplicate of anything.
        foreach (var bucket in candidates.Where(c => !string.IsNullOrEmpty(c.SignatureFor(basis))).GroupBy(c => c.SignatureFor(basis)))
        {
            var members = bucket.ToList();
            if (members.Count < 2) continue;
            var ordered = members
                .OrderByDescending(c => preferred is not null && preferred.Contains(c.Key))
                .ThenByDescending(c => c.Usage)
                .ThenBy(c => c.Name.Length)
                .ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
            groups.Add(new DuplicateGroup(ordered[0], ordered.Skip(1).ToList()));
        }
        groups.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Primary.Name, b.Primary.Name));
        return groups;
    }
}
