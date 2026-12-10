using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Gestaobim.Layout.Core;

public sealed record ArchLangStatus(
    bool NodeAvailable,
    string? NodeVersion,
    bool InstalledLocally,
    string? InstalledVersion,
    string InstallDir,
    string? NodePath,
    string? CliScriptPath,
    bool Bundled = false);

/// <summary>
/// Executa o compilador @chanmeng666/archlang. Ele vem no instalador do Gestao BIM, numa versao fixa e com um Node portatil,
/// em %APPDATA%\GestaoBIM\Toolsrchlang: o usuario nao instala Node nem atualiza nada (a versao sobe junto com o plugin).
/// Uma instalacao antiga feita pelo botao "Atualizar ArchLang" (%APPDATA%\GestaoBIM\Layoutrchlang) so e usada se o
/// pacote nao estiver la.
/// </summary>
public sealed class ArchLangRunner
{
    public const string PackageName = "@chanmeng666/archlang";

    /// <summary>Versao do ArchLang que vai no instalador (o build/package-ia.ps1 le esta linha).</summary>
    public const string BundledVersion = "1.72.1";

    public const string MissingMessage =
        @"O ArchLang do GB Layout não foi encontrado em %APPDATA%\GestaoBIM\Tools\archlang. Feche o Revit e rode de novo o instalador do Gestão BIM.";

    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    private readonly string _homeDir;
    private readonly string _toolsDir;
    private string? _cachedSpecVersion;
    private string? _cachedSpecText;

    public ArchLangRunner(string? homeDir = null, string? toolsDir = null)
    {
        var envHome = Environment.GetEnvironmentVariable("GB_LAYOUT_HOME");
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        _homeDir = !string.IsNullOrWhiteSpace(homeDir)
            ? homeDir
            : !string.IsNullOrWhiteSpace(envHome)
                ? envHome
                : Path.Combine(appData, "GestaoBIM", "Layout");
        var envTools = Environment.GetEnvironmentVariable("GB_ARCHLANG_DIR");
        _toolsDir = !string.IsNullOrWhiteSpace(toolsDir)
            ? toolsDir
            : !string.IsNullOrWhiteSpace(envTools)
                ? envTools
                : Path.Combine(appData, "GestaoBIM", "Tools", "archlang");
    }

    public string HomeDir => _homeDir;
    public string BundledDir => _toolsDir;
    public string ArchLangDir => File.Exists(BundledCli) ? _toolsDir : LegacyDir;
    public string CliScriptPath => Path.Combine(ArchLangDir, "node_modules", "@chanmeng666", "archlang", "dist", "cli.js");
    public string PackageJsonPath => Path.Combine(ArchLangDir, "node_modules", "@chanmeng666", "archlang", "package.json");
    private string LegacyDir => Path.Combine(_homeDir, "archlang");
    private string BundledCli => Path.Combine(_toolsDir, "node_modules", "@chanmeng666", "archlang", "dist", "cli.js");
    private string BundledNode => Path.Combine(_toolsDir, "node.exe");

    /// <summary>Node que roda o ArchLang: o do pacote, se houver; senao o do sistema (instalacoes antigas e desenvolvimento).</summary>
    public string? NodePath => File.Exists(BundledNode) && File.Exists(BundledCli) ? BundledNode : FindExecutable("node.exe", "node");

    public ArchLangStatus GetStatus()
    {
        var nodePath = NodePath;
        string? nodeVer = null;
        if (nodePath is not null)
        {
            try
            {
                var (code, stdout, _) = RunProcessSync(nodePath, "-v", Path.GetTempPath(), 5000);
                if (code == 0) nodeVer = stdout.Trim();
            }
            catch (Exception) { }
        }

        var installed = File.Exists(CliScriptPath);
        string? installedVer = null;
        if (File.Exists(PackageJsonPath))
        {
            try
            {
                var node = JsonNode.Parse(File.ReadAllText(PackageJsonPath, Encoding.UTF8));
                installedVer = node?["version"]?.GetValue<string>();
            }
            catch (Exception) { }
        }

        return new ArchLangStatus(
            NodeAvailable: nodePath is not null,
            NodeVersion: nodeVer,
            InstalledLocally: installed,
            InstalledVersion: installedVer,
            InstallDir: ArchLangDir,
            NodePath: nodePath,
            CliScriptPath: installed ? CliScriptPath : null,
            Bundled: File.Exists(BundledCli));
    }

    /// <summary>Texto curto para o cabecalho da janela ("ArchLang 1.72.1" ou o motivo de nao estar pronto).</summary>
    public static string Describe(ArchLangStatus status) =>
        !status.InstalledLocally ? "ArchLang não encontrado — reinstale o Gestão BIM"
        : !status.NodeAvailable ? "ArchLang sem o Node — reinstale o Gestão BIM"
        : $"ArchLang {status.InstalledVersion ?? "?"}";

    /// <summary>
    /// Retorna a especificacao LLM da versao instalada do ArchLang (`archlang spec`),
    /// garantindo que atualizacoes do pacote reflitam imediatamente nos prompts da IA.
    /// </summary>
    public async Task<string> GetSpecAsync(CancellationToken cancel = default)
    {
        var status = GetStatus();
        if (_cachedSpecText is not null && _cachedSpecVersion == status.InstalledVersion)
            return _cachedSpecText;

        var specFile = Path.Combine(Path.GetDirectoryName(PackageJsonPath)!, "spec.llm.md");
        if (File.Exists(specFile))
        {
            _cachedSpecText = await File.ReadAllTextAsync(specFile, Encoding.UTF8, cancel).ConfigureAwait(false);
            _cachedSpecVersion = status.InstalledVersion;
            return _cachedSpecText;
        }

        var (code, stdout, _) = await RunArchLangAsync("spec", _homeDir, 20_000, cancel).ConfigureAwait(false);
        if (code == 0 && !string.IsNullOrWhiteSpace(stdout))
        {
            _cachedSpecText = stdout;
            _cachedSpecVersion = status.InstalledVersion;
            return _cachedSpecText;
        }

        return FallbackSpec;
    }

    /// <summary>
    /// Compila um fonte .arch com o pipeline oficial de qualidade do ArchLang:
    /// fix automatico -> compile SVG + PNG (via resvg) + Plan JSON -> describe -> validate/lint -> suggest -> score.
    /// Sempre grava em UTF-8 sem BOM (o parser do ArchLang rejeita BOM).
    /// </summary>
    public async Task<ArchCompileResult> CompileAsync(
        string archSource,
        string theme = "presentation",
        bool autoFix = true,
        bool runFinish = false,
        CancellationToken cancel = default)
    {
        var workDir = Path.Combine(Path.GetTempPath(), "gblayout_" + Guid.NewGuid().ToString("N")[..10]);
        Directory.CreateDirectory(workDir);
        try
        {
            var cleanSource = StripBom(archSource).Trim();
            var archPath = Path.Combine(workDir, "plan.arch");
            var svgPath = Path.Combine(workDir, "plan.svg");
            var pngPath = Path.Combine(workDir, "plan.png");
            var jsonPath = Path.Combine(workDir, "plan.json");

            await File.WriteAllTextAsync(archPath, cleanSource, Utf8NoBom, cancel).ConfigureAwait(false);

            // 1) Correcoes mecanicas do proprio ArchLang antes de compilar: `fix` (as sugestoes "machine-applicable" dos
            //    diagnosticos) e `repair` (tira moveis de dentro das paredes e vira loucas/eletros de costas para a parede).
            //    O repair grava em outro arquivo: com -o igual a entrada ele nao muda nada.
            if (autoFix)
            {
                await RunArchLangAsync($"fix \"{archPath}\" --json", workDir, 15_000, cancel).ConfigureAwait(false);
                var repairedPath = Path.Combine(workDir, "plan.repaired.arch");
                var repair = await RunArchLangAsync($"repair \"{archPath}\" -o \"{repairedPath}\" --json", workDir, 15_000, cancel).ConfigureAwait(false);
                if (repair.ExitCode == 0 && File.Exists(repairedPath) && new FileInfo(repairedPath).Length > 0)
                    File.Copy(repairedPath, archPath, overwrite: true);
                cleanSource = StripBom(await File.ReadAllTextAsync(archPath, Encoding.UTF8, cancel).ConfigureAwait(false)).Trim();
            }

            // 2) Opcionalmente roda `finish` para completar prancha/mobiliario de ambientes vazios
            if (runFinish)
            {
                await RunArchLangAsync($"finish \"{archPath}\" --json", workDir, 15_000, cancel).ConfigureAwait(false);
                cleanSource = StripBom(await File.ReadAllTextAsync(archPath, Encoding.UTF8, cancel).ConfigureAwait(false)).Trim();
            }

            var themeArg = string.IsNullOrWhiteSpace(theme) ? "" : $" --theme {theme}";
            var svgRun = await RunArchLangAsync($"compile \"{archPath}\" -o \"{svgPath}\"{themeArg} --json", workDir, 30_000, cancel).ConfigureAwait(false);
            var diagnostics = new List<ArchDiagnostic>();
            ParseDiagnostics(svgRun.Stdout, diagnostics);

            string? svgContent = File.Exists(svgPath) ? await File.ReadAllTextAsync(svgPath, Encoding.UTF8, cancel).ConfigureAwait(false) : null;
            byte[]? pngBytes = null;
            string? planJson = null;
            string? describeJson = null;
            CompiledPlan? compiled = null;
            var suggestions = new List<string>();
            double? tasteScore = null;
            var tasteAdvice = new List<string>();

            if (svgRun.ExitCode == 0)
            {
                // 3) As outras saidas leem o mesmo .arch e gravam arquivos diferentes: rodam juntas (antes eram 7 em fila).
                //    `validate --strict` ja inclui o lint.
                var pngTask = RunArchLangAsync($"compile \"{archPath}\" -f png -o \"{pngPath}\" -w 1600{themeArg} --json", workDir, 45_000, cancel);
                var jsonTask = RunArchLangAsync($"compile \"{archPath}\" -f json -o \"{jsonPath}\" --json", workDir, 30_000, cancel);
                var descTask = RunArchLangAsync($"describe \"{archPath}\" --json", workDir, 30_000, cancel);
                var valTask = RunArchLangAsync($"validate \"{archPath}\" --strict --json", workDir, 30_000, cancel);
                var sugTask = RunArchLangAsync($"suggest \"{archPath}\" --json", workDir, 15_000, cancel);
                var scoreTask = RunArchLangAsync($"score \"{archPath}\" --taste generic --json", workDir, 15_000, cancel);
                await Task.WhenAll(pngTask, jsonTask, descTask, valTask, sugTask, scoreTask).ConfigureAwait(false);

                if (pngTask.Result.ExitCode == 0 && File.Exists(pngPath))
                    pngBytes = await File.ReadAllBytesAsync(pngPath, cancel).ConfigureAwait(false);
                if (File.Exists(jsonPath))
                    planJson = await File.ReadAllTextAsync(jsonPath, Encoding.UTF8, cancel).ConfigureAwait(false);
                if (descTask.Result.ExitCode == 0 && !string.IsNullOrWhiteSpace(descTask.Result.Stdout))
                    describeJson = descTask.Result.Stdout;
                ParseDiagnostics(valTask.Result.Stdout, diagnostics);
                ParseSuggestions(sugTask.Result.Stdout, suggestions);
                ParseScore(scoreTask.Result.Stdout, out tasteScore, tasteAdvice);

                if (!string.IsNullOrWhiteSpace(planJson))
                {
                    try
                    {
                        compiled = ArchPlanParser.Parse(planJson, describeJson);
                    }
                    catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
                    {
                        // Um JSON inesperado de uma versao nova do ArchLang nao pode derrubar os 4 estudos.
                        diagnostics.Add(new ArchDiagnostic("E_PLAN_JSON", "error", $"Não foi possível ler a geometria compilada pelo ArchLang: {ex.Message}", 0, 0, null));
                    }
                }
            }

            var deduped = diagnostics
                .GroupBy(d => $"{d.Code}|{d.Line}|{d.Col}|{d.Message}")
                .Select(g => g.First())
                .ToList();

            var hasError = deduped.Any(d => string.Equals(d.Severity, "error", StringComparison.OrdinalIgnoreCase));
            var ok = svgRun.ExitCode == 0 && !hasError && compiled is not null && !string.IsNullOrWhiteSpace(svgContent);
            return new ArchCompileResult(ok, cleanSource, svgContent, pngBytes, planJson, describeJson, compiled, deduped, suggestions, tasteScore, tasteAdvice, svgRun.Stderr);
        }
        finally
        {
            try { Directory.Delete(workDir, recursive: true); } catch (Exception) { }
        }
    }

    public static void ParseSuggestions(string jsonText, List<string> target)
    {
        if (string.IsNullOrWhiteSpace(jsonText)) return;
        try
        {
            var root = JsonNode.Parse(jsonText);
            var arr = root?["suggestions"] as JsonArray ?? root?["candidates"] as JsonArray;
            if (arr is null) return;
            foreach (var item in arr.OfType<JsonObject>())
            {
                var stmt = Text(item["statement"]) ?? Text(item["code"]);
                var reason = Text(item["reason"]) ?? Text(item["message"]);
                if (!string.IsNullOrWhiteSpace(stmt))
                    target.Add(string.IsNullOrWhiteSpace(reason) ? stmt : $"{stmt}  # {reason}");
            }
        }
        catch (Exception) { }
    }

    public static void ParseScore(string jsonText, out double? scorePct, List<string> adviceTarget)
    {
        scorePct = null;
        if (string.IsNullOrWhiteSpace(jsonText)) return;
        try
        {
            var root = JsonNode.Parse(jsonText);
            if (root?["score"] is JsonValue sv && sv.TryGetValue<double>(out var raw))
                scorePct = Math.Round(raw <= 1.0 ? raw * 100.0 : raw, 0);

            if (root?["criteria"] is JsonArray criteria)
            {
                foreach (var c in criteria.OfType<JsonObject>())
                {
                    var adv = Text(c["advice"]);
                    var msg = Text(c["message"]);
                    if (!string.IsNullOrWhiteSpace(adv) && !string.IsNullOrWhiteSpace(msg))
                        adviceTarget.Add($"{adv}: {msg}");
                }
            }
        }
        catch (Exception) { }
    }

    private async Task<(int ExitCode, string Stdout, string Stderr)> RunArchLangAsync(string arguments, string workingDir, int timeoutMs, CancellationToken cancel)
    {
        var cli = CliScriptPath;
        var nodePath = NodePath;
        if (!File.Exists(cli) || nodePath is null) throw new InvalidOperationException(MissingMessage);
        return await RunProcessAsync(nodePath, $"\"{cli}\" {arguments}", workingDir, timeoutMs, cancel).ConfigureAwait(false);
    }

    /// <summary>
    /// Le os diagnosticos de <c>compile/validate/lint --json</c>. Um item malformado e ignorado sozinho,
    /// sem perder os demais (antes uma linha "line": "3" descartava a lista inteira).
    /// </summary>
    public static void ParseDiagnostics(string jsonText, List<ArchDiagnostic> target)
    {
        if (string.IsNullOrWhiteSpace(jsonText)) return;
        try
        {
            var root = JsonNode.Parse(jsonText);
            var arr = root?["diagnostics"] as JsonArray ?? root?["findings"] as JsonArray;
            if (arr is null) return;
            foreach (var item in arr.OfType<JsonObject>())
            {
                var code = Text(item["code"]) ?? "DIAG";
                var severity = Text(item["severity"]) ?? "warning";
                var msg = Text(item["message"]) ?? "";
                var line = Int(item["line"]);
                var col = Int(item["col"]) is var c and > 0 ? c : Int(item["column"]);
                var fix = Text(item["fix"]);
                if (!string.IsNullOrWhiteSpace(msg))
                    target.Add(new ArchDiagnostic(code, severity, msg, line, col, fix));
            }
        }
        catch (Exception) { }
    }

    private static string? Text(JsonNode? node)
    {
        if (node is not JsonValue v) return null;
        if (v.TryGetValue<string>(out var s)) return s;
        if (v.TryGetValue<double>(out var d)) return d.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return null;
    }

    private static int Int(JsonNode? node)
    {
        if (node is not JsonValue v) return 0;
        if (v.TryGetValue<double>(out var d)) return (int)d;
        if (v.TryGetValue<string>(out var s) && int.TryParse(s, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var i)) return i;
        return 0;
    }

    private string? FindExecutable(params string[] names)
    {
        // 1) Node portatil em %APPDATA%\GestaoBIM\Layout\node
        var localNodeDir = Path.Combine(_homeDir, "node");
        foreach (var n in names)
        {
            var candidate = Path.Combine(localNodeDir, n);
            if (File.Exists(candidate)) return candidate;
        }

        // 2) PATH do sistema
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var n in names)
            {
                try
                {
                    var full = Path.Combine(dir.Trim(), n);
                    if (File.Exists(full)) return full;
                }
                catch (Exception) { }
            }
        }

        // 3) Caminhos padrao do Windows para Node.js
        foreach (var stdDir in new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "nodejs"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "nodejs"),
        })
        {
            foreach (var n in names)
            {
                var full = Path.Combine(stdDir, n);
                if (File.Exists(full)) return full;
            }
        }
        return null;
    }

    private static (int ExitCode, string Stdout, string Stderr) RunProcessSync(string exe, string args, string workingDir, int timeoutMs) =>
        RunProcessAsync(exe, args, workingDir, timeoutMs, CancellationToken.None).GetAwaiter().GetResult();

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunProcessAsync(
        string exe, string args, string workingDir, int timeoutMs, CancellationToken cancel)
    {
        Directory.CreateDirectory(workingDir);
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            Arguments = args,
            WorkingDirectory = workingDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException($"Não foi possível iniciar {exe}.");
        var outTask = proc.StandardOutput.ReadToEndAsync(cancel);
        var errTask = proc.StandardError.ReadToEndAsync(cancel);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        cts.CancelAfter(timeoutMs);
        try
        {
            await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch (Exception) { }
            if (cancel.IsCancellationRequested) throw;
            throw new TimeoutException($"O ArchLang demorou mais de {timeoutMs / 1000}s para responder.");
        }

        return (proc.ExitCode, await outTask.ConfigureAwait(false), await errTask.ConfigureAwait(false));
    }

    private static string StripBom(string text) =>
        text.Length > 0 && text[0] == '\uFEFF' ? text[1..] : text;

    private const string FallbackSpec = """
        # ArchLang Quick Spec
        - Units: millimetres (mm). Origin top-left (+x right, +y down).
        - Structure:
          plan "Title" {
            units mm
            grid 100
            dims auto all
            room id=living at (0,0) size 4000x4000 label "Sala" uses living
            room id=bedroom right-of living size 3000x4000 label "Quarto" uses bedroom
            walls from rooms exterior 200 partition 100 { open between living and kitchen }
            door on living.bottom at center width 900 swing into living
            door between living and bedroom at 1000 from start width 800 swing into bedroom
            window on living.left width 1500
            furniture bed id=f_bed1 in bedroom anchor bottom-right flush size 1500x2000 label "Cama"
          }
        - Every door/window must be hosted on a wall or between two adjacent rooms.
        - Furniture supports `at (x,y) size WxH rotate 0|90|180|270 label "..."` or `in <roomId> anchor <pos> [flush] size WxH label "..."`.
        """;
}
