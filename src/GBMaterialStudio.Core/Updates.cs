using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Gestaobim.MaterialStudio.Core;

/// <summary>A GitHub release that is newer than the running version.</summary>
public sealed record ReleaseInfo(Version Version, string Tag, string Url, string Notes);

/// <summary>Pure update rules: parsing the GitHub "latest release" answer and comparing versions.</summary>
public static class UpdateRules
{
    public const string LatestReleaseApi = "https://api.github.com/repos/valber99/Gestaobim-plugins/releases/latest";
    /// <summary>Pagina onde o usuario baixa o instalador. A versao vem do GitHub, mas o aviso leva para o site.</summary>
    public const string DownloadPage = "https://gestaobim.com/plugins";
    public static readonly TimeSpan CheckInterval = TimeSpan.FromHours(24);

    /// <summary>"v0.3.1" or "0.3.1-beta" become 0.3.1; anything unparseable becomes null.</summary>
    public static Version? ParseVersion(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag)) return null;
        var text = tag.Trim().TrimStart('v', 'V');
        var cut = text.IndexOfAny(new[] { '-', '+' });
        if (cut >= 0) text = text.Substring(0, cut);
        return Version.TryParse(text, out var version) ? Normalize(version) : null;
    }

    public static Version Normalize(Version version) =>
        new(version.Major, version.Minor, Math.Max(version.Build, 0), Math.Max(version.Revision, 0));

    /// <summary>Returns the release when it is a published, non-prerelease version newer than <paramref name="current"/>.</summary>
    public static ReleaseInfo? ParseNewer(string json, Version current)
    {
        try
        {
            if (JsonNode.Parse(json) is not JsonObject release) return null;
            if (release["draft"]?.GetValue<bool>() == true || release["prerelease"]?.GetValue<bool>() == true) return null;
            var tag = release["tag_name"]?.GetValue<string>();
            var version = ParseVersion(tag);
            var url = release["html_url"]?.GetValue<string>();
            if (version is null || string.IsNullOrEmpty(url) || !url.StartsWith("https://github.com/", StringComparison.Ordinal))
                return null;
            if (version <= Normalize(current)) return null;
            return new ReleaseInfo(version, tag!, DownloadPage, release["body"]?.GetValue<string>() ?? "");
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }
}

/// <summary>
/// When we last asked GitHub and what it found. Files written by older versions may still carry an
/// "ignored_tag" key (never used by the UI): it is simply not read, and the next save drops it.
/// </summary>
public sealed class UpdateState
{
    public DateTime LastCheckUtc { get; set; } = DateTime.MinValue;

    /// <summary>The newer release found by the last check, so the red dot survives a restart within the same day.</summary>
    public string LatestTag { get; set; } = "";
    public string LatestUrl { get; set; } = "";

    /// <summary>Remembers what the check found (or forgets it when nothing newer was found).</summary>
    public void Remember(ReleaseInfo? release)
    {
        LatestTag = release?.Tag ?? "";
        LatestUrl = release?.Url ?? "";
    }

    /// <summary>The release remembered from the last check, if it is still newer than <paramref name="current"/>.</summary>
    public ReleaseInfo? KnownNewer(Version current)
    {
        var version = UpdateRules.ParseVersion(LatestTag);
        if (version is null || version <= UpdateRules.Normalize(current)) return null;
        // Arquivos antigos guardaram o link do GitHub; os novos guardam a pagina do site. Os dois levam ao site.
        if (!LatestUrl.StartsWith("https://github.com/", StringComparison.Ordinal) && LatestUrl != UpdateRules.DownloadPage) return null;
        return new ReleaseInfo(version, LatestTag, UpdateRules.DownloadPage, "");
    }

    /// <summary>
    /// True once a day. A last check in the future (clock moved back, file copied from another PC) also counts as due,
    /// otherwise the check would stay silent until the clock caught up.
    /// </summary>
    public bool Due(DateTime nowUtc) => LastCheckUtc > nowUtc || nowUtc - LastCheckUtc >= UpdateRules.CheckInterval;

    private static string FilePath => Path.Combine(StoragePaths.Home, "update-check.json");

    public static UpdateState Load()
    {
        try
        {
            if (JsonNode.Parse(File.ReadAllText(FilePath, Encoding.UTF8)) is JsonObject data)
            {
                return new UpdateState
                {
                    LastCheckUtc = DateTime.TryParse(data["last_check_utc"]?.GetValue<string>(), CultureInfo.InvariantCulture,
                        DateTimeStyles.RoundtripKind, out var when) ? when : DateTime.MinValue,
                    LatestTag = data["latest_tag"]?.GetValue<string>() ?? "",
                    LatestUrl = data["latest_url"]?.GetValue<string>() ?? "",
                };
            }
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
            Directory.CreateDirectory(StoragePaths.Home);
            var data = new JsonObject
            {
                ["last_check_utc"] = LastCheckUtc.ToString("o", CultureInfo.InvariantCulture),
                ["latest_tag"] = LatestTag,
                ["latest_url"] = LatestUrl,
            };
            var temp = $"{FilePath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
            File.WriteAllText(temp, data.ToJsonString(), new UTF8Encoding(false));
            File.Move(temp, FilePath, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Without the file we just check again next time.
        }
    }
}
