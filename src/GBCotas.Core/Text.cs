using System;
using System.Globalization;
using System.Text;

namespace Gestaobim.Cotas.Core;

/// <summary>Comparacao de texto que nao depende de acento, maiuscula ou espaco extra (nomes de ambiente e pedido do arquiteto).</summary>
public static class Text
{
    public static string Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        var decomposed = value.Normalize(NormalizationForm.FormD);
        var builder = new StringBuilder(decomposed.Length);
        foreach (var ch in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark) continue;
            var lower = char.ToLowerInvariant(ch);
            builder.Append(char.IsLetterOrDigit(lower) ? lower : ' ');
        }
        return string.Join(' ', builder.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }
}