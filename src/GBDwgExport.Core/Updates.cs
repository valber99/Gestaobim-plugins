using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Gestaobim.DwgExport.Core;

public sealed record ReleaseInfo(Version Version, string Tag, string Url);

/// <summary>
/// Update rules for this plugin. The repository publishes several plugins, so each plugin's releases carry its own
/// tag prefix "v" (the single Gestao BIM installer; the old "dwg-v" tags are ignored) and the latest one counts.
/// </summary>
public static class UpdateRules
{
    public const string TagPrefix = "v";
    public const string ReleasesApi = "https://api.github.com/repos/valber99/Gestaobim-plugins/releases?per_page=30";
    /// <summary>Pagina onde o usuario baixa o instalador. A versao vem do GitHub, mas o aviso leva para o site.</summary>
    public const string DownloadPage = "https://gestaobim.com/plugins";
    public static readonly TimeSpan CheckInterval = TimeSpan.FromHours(24);

    public static Version Normalize(Version version) =>
        new(version.Major, version.Minor, Math.Max(version.Build, 0), Math.Max(version.Revision, 0));

    /// <summary>"v0.4.1" becomes 0.4.1. A tag without the prefix, or not a version, becomes null.</summary>
    public static Version? ParseVersion(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag) || !tag.StartsWith(TagPrefix, StringComparison.OrdinalIgnoreCase)) return null;
        var text = tag[TagPrefix.Length..];
        var cut = text.IndexOfAny(['-', '+']);
        if (cut >= 0) text = text[..cut];
        return Version.TryParse(text, out var version) ? Normalize(version) : null;
    }

    /// <summary>The newest published, non-prerelease release of this plugin when it is newer than <paramref name="current"/>.</summary>
    public static ReleaseInfo? ParseNewer(string json, Version current)
    {
        try
        {
            if (JsonNode.Parse(json) is not JsonArray releases) return null;
            ReleaseInfo? best = null;
            foreach (var node in releases.OfType<JsonObject>())
            {
                if (node["draft"]?.GetValue<bool>() == true || node["prerelease"]?.GetValue<bool>() == true) continue;
                var tag = node["tag_name"]?.GetValue<string>();
                var url = node["html_url"]?.GetValue<string>();
                var version = ParseVersion(tag);
                if (version is null || string.IsNullOrEmpty(url) || !url.StartsWith("https://github.com/", StringComparison.Ordinal)) continue;
                if (best is null || version > best.Version) best = new ReleaseInfo(version, tag!, DownloadPage);
            }
            return best is not null && best.Version > Normalize(current) ? best : null;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }
}

/// <summary>When the last check happened and which version the user chose to ignore.</summary>
public sealed class UpdateState
{
    public DateTime LastCheckUtc { get; set; } = DateTime.MinValue;

    /// <summary>
    /// A day has passed since the last check. A last check in the future (the clock was set back, or the file came from
    /// another machine) also counts as due, otherwise the plugin would stop checking until that date.
    /// </summary>
    public bool Due(DateTime nowUtc)
    {
        var elapsed = nowUtc - LastCheckUtc;
        return elapsed >= UpdateRules.CheckInterval || elapsed < TimeSpan.Zero;
    }

    private static string FilePath => Path.Combine(DwgPaths.Home, "update-check.json");

    public static UpdateState Load()
    {
        try
        {
            if (JsonNode.Parse(File.ReadAllText(FilePath, Encoding.UTF8)) is JsonObject data
                && DateTime.TryParse(data["last_check_utc"]?.GetValue<string>(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var when))
                return new UpdateState { LastCheckUtc = when };
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
        }
        return new UpdateState();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(DwgPaths.Home);
            var data = new JsonObject { ["last_check_utc"] = LastCheckUtc.ToString("o", CultureInfo.InvariantCulture) };
            var temp = $"{FilePath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
            File.WriteAllText(temp, data.ToJsonString(), new UTF8Encoding(false));
            File.Move(temp, FilePath, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }
    }
}
