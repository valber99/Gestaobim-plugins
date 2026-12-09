using System.Globalization;
using System.Text;

namespace Gestaobim.DwgExport.Core;

public enum NamePattern
{
    /// <summary>"A101 - Planta baixa".</summary>
    NumberAndName,

    /// <summary>"A101".</summary>
    NumberOnly,
}

/// <summary>File names for exported sheets: safe on Windows, without accents, unique within one export.</summary>
public static class FileNamer
{
    /// <summary>Windows MAX_PATH minus the terminating character. Longer paths fail in many CAD programs.</summary>
    public const int MaxPath = 259;

    public const string EmptyName = "Export";

    private static readonly HashSet<char> InvalidChars = ['\\', '/', ':', '*', '?', '"', '<', '>', '|'];

    /// <summary>Removes accents, replaces characters Windows forbids with an underscore and never returns an empty name.</summary>
    public static string Sanitize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return EmptyName;

        var decomposed = text.Normalize(NormalizationForm.FormD);
        var builder = new StringBuilder(decomposed.Length);
        foreach (var ch in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark) continue;
            builder.Append(InvalidChars.Contains(ch) || char.IsControl(ch) ? '_' : ch);
        }

        var clean = builder.ToString().Normalize(NormalizationForm.FormC).Trim().TrimEnd('.', ' ');
        if (clean.Length == 0) return EmptyName;
        // CON, PRN, AUX, NUL, COM1-9 and LPT1-9 are devices on Windows, also with an extension ("NUL.dwg"): no file can have those names.
        if (!IsReservedDeviceName(clean)) return clean;
        var dot = clean.IndexOf('.');
        return dot < 0 ? clean + "_" : clean[..dot] + "_" + clean[dot..];
    }

    private static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    private static bool IsReservedDeviceName(string name)
    {
        var dot = name.IndexOf('.');
        return ReservedDeviceNames.Contains((dot < 0 ? name : name[..dot]).TrimEnd(' '));
    }

    /// <summary>
    /// The project's name from the Revit document title. Revit includes ".rvt" only when Windows shows file extensions,
    /// so only a Revit extension is removed: "Casa v1.2" keeps its ".2".
    /// </summary>
    public static string ProjectName(string? title)
    {
        var name = (title ?? "").Trim();
        foreach (var extension in new[] { ".rvt", ".rte", ".rfa", ".rft" })
            if (name.EndsWith(extension, StringComparison.OrdinalIgnoreCase)) name = name[..^extension.Length].TrimEnd();
        return name.Length == 0 ? "Projeto" : name;
    }

    /// <summary>
    /// Why <paramref name="folder"/> cannot be the export destination, or null when it can. A relative path would
    /// depend on Revit's working folder, so only a full path (drive or network share) is accepted.
    /// </summary>
    public static string? FolderProblem(string? folder)
    {
        var path = (folder ?? "").Trim();
        if (path.Length == 0) return "Escolha a pasta de destino.";
        if (path.IndexOfAny(Path.GetInvalidPathChars()) >= 0 || path.IndexOfAny(['*', '?', '"', '<', '>', '|']) >= 0)
            return "A pasta de destino tem caracteres que o Windows não aceita.";
        if (!Path.IsPathFullyQualified(path))
            return @"Informe o caminho completo da pasta, por exemplo C:\Projetos\DWG.";
        if (File.Exists(path)) return "O caminho de destino é um arquivo, não uma pasta.";
        return null;
    }

    public static string ForSheet(string? number, string? name, NamePattern pattern)
    {
        var numberPart = Sanitize(number);
        if (pattern == NamePattern.NumberOnly || string.IsNullOrWhiteSpace(name)) return numberPart;
        return $"{numberPart} - {Sanitize(name)}";
    }

    /// <summary>Returns <paramref name="name"/>, or "name_2", "name_3"... when it (ignoring case) is already used. Records the result.</summary>
    public static string Unique(string name, ISet<string> used)
    {
        var candidate = name;
        for (var counter = 2; used.Contains(candidate.ToLowerInvariant()); counter++)
            candidate = $"{name}_{counter}";
        used.Add(candidate.ToLowerInvariant());
        return candidate;
    }

    /// <summary>The names whose full path (folder + name + extension) would exceed <see cref="MaxPath"/>.</summary>
    public static IReadOnlyList<string> TooLong(string folder, IEnumerable<string> names, string extension)
    {
        var root = folder.TrimEnd('\\', '/');
        return names.Where(name => root.Length + 1 + name.Length + extension.Length > MaxPath).ToList();
    }
}

/// <summary>Orders "A2" before "A10": digit runs compare as numbers, everything else ignores case.</summary>
public sealed class NaturalComparer : IComparer<string?>
{
    public static readonly NaturalComparer Instance = new();

    public int Compare(string? x, string? y)
    {
        if (ReferenceEquals(x, y)) return 0;
        if (x is null) return -1;
        if (y is null) return 1;

        int i = 0, j = 0;
        while (i < x.Length && j < y.Length)
        {
            if (char.IsDigit(x[i]) && char.IsDigit(y[j]))
            {
                var startX = i;
                var startY = j;
                while (i < x.Length && char.IsDigit(x[i])) i++;
                while (j < y.Length && char.IsDigit(y[j])) j++;
                var runX = x.AsSpan(startX, i - startX).TrimStart('0');
                var runY = y.AsSpan(startY, j - startY).TrimStart('0');
                if (runX.Length != runY.Length) return runX.Length.CompareTo(runY.Length);
                var byDigits = runX.CompareTo(runY, StringComparison.Ordinal);
                if (byDigits != 0) return byDigits;
            }
            else
            {
                var byChar = char.ToUpperInvariant(x[i]).CompareTo(char.ToUpperInvariant(y[j]));
                if (byChar != 0) return byChar;
                i++;
                j++;
            }
        }
        return (x.Length - i).CompareTo(y.Length - j);
    }
}
