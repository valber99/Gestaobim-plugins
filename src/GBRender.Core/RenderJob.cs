using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Gestaobim.Ai;

namespace Gestaobim.Render.Core;

/// <summary>As quatro camadas, o manifesto e a resolucao de um render, prontos para gravar ou enviar.</summary>
public sealed record RenderPasses(RasterResult Raster, RenderLayers Layers, ManifestResult Manifest, Camera Camera, int Width, int Height);

public sealed record GeneratedRender(string ImagePath, string ReportPath, byte[] Bytes, string Mime, RenderReport Report);

public sealed record EditedRender(GeneratedRender Render, EditCheckResult? Check);

/// <summary>Os passos de um render, sem Revit: montar as camadas, gravar o pacote, chamar o modelo de imagem, editar um objeto.</summary>
public static class RenderJob
{
    /// <summary>O clay com contornos, a imagem que o modo fiel manda para a IA (fica solto na pasta, fora do pacote).</summary>
    public const string GuideName = "clay_guide.png";

    public static (int Width, int Height) Resolution(RenderQuality quality, double aspect)
    {
        var longSide = quality.PassLongSide();
        return aspect >= 1
            ? (longSide, Math.Max(8, (int)Math.Round(longSide / aspect)))
            : (Math.Max(8, (int)Math.Round(longSide * aspect)), longSide);
    }

    /// <summary>Proporcao largura/altura de um rotulo "4:3", "16:9" ou "4:1".</summary>
    public static double AspectOf(string label)
    {
        var parts = (label ?? "").Split(':');
        if (parts.Length == 2
            && double.TryParse(parts[0], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var w)
            && double.TryParse(parts[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var h)
            && w > 0 && h > 0)
            return w / h;
        return 16.0 / 9.0;
    }

    public static RenderPasses BuildPasses(Scene scene, Camera camera, RenderQuality quality, CameraMeta meta, ManifestOptions options, string? targetModel = null)
    {
        // O modelo de imagem so devolve as proporcoes que a API aceita (Gemini: 1:1, 4:3, 16:9, 21:9...; OpenAI: 1:1, 3:2, 2:3).
        // Alargar a camera ate a mais proxima antes de rasterizar mantem camadas, manifesto, destaque e mascara de edicao
        // alinhados pixel a pixel com o render devolvido pelo modelo.
        camera = camera.AdjustToAspect(AspectOf(SupportedAspectRatio(camera.Aspect, targetModel)));
        var (w, h) = Resolution(quality, camera.Aspect);
        var raster = Rasterizer.Render(scene, camera, w, h);
        if (raster.Coverage().Count == 0) throw new InvalidOperationException("Nenhum elemento aparece no enquadramento desta vista.");
        var layers = Layers.Build(raster);
        var manifest = ManifestBuilder.Build(raster, layers, camera, meta, options);
        return new RenderPasses(raster, layers, manifest, camera, w, h);
    }

    /// <summary>Grava as quatro imagens, o manifesto e o render_bundle.zip na pasta. Devolve o caminho do zip.</summary>
    public static string WritePasses(RenderPasses passes, string folder)
    {
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(Path.Combine(folder, RenderBundle.ClayName), Png.Encode(passes.Layers.Clay));
        File.WriteAllBytes(Path.Combine(folder, RenderBundle.ColorIdName), Png.Encode(passes.Layers.ColorId));
        File.WriteAllBytes(Path.Combine(folder, RenderBundle.DepthName), Png.Encode(passes.Layers.Depth));
        File.WriteAllBytes(Path.Combine(folder, RenderBundle.BackgroundName), Png.Encode(passes.Layers.Background));
        if (passes.Layers.Guide is { } guide) File.WriteAllBytes(Path.Combine(folder, GuideName), Png.Encode(guide));
        File.WriteAllText(Path.Combine(folder, RenderBundle.ManifestName), passes.Manifest.Manifest.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
        var zipPath = Path.Combine(folder, "render_bundle.zip");
        using (var stream = File.Create(zipPath)) RenderBundle.Write(stream, passes.Layers, passes.Manifest);
        using var check = File.OpenRead(zipPath);
        var verification = RenderBundle.Verify(check);
        if (!verification.Ok) throw new InvalidDataException("O pacote de camadas não passou na conferência: " + string.Join("; ", verification.Problems.Take(3)));
        return zipPath;
    }

    /// <summary>
    /// Gera o render. <paramref name="decoder"/> converte a resposta (PNG, JPEG ou WebP) em pixels para conferir se a geometria ficou no
    /// lugar; sem ele so PNG e conferido. A nota da conferencia vai para o relatorio e para <see cref="RenderReport.GeometryScore"/>.
    /// </summary>
    public static async Task<GeneratedRender> GenerateAsync(IAiGateway ai, string model, RenderPasses passes, RenderQuality quality, string folder, string? token = null,
        CancellationToken cancel = default, RenderFidelity fidelity = RenderFidelity.Strict, Func<byte[], RawImage?>? decoder = null)
    {
        if (string.IsNullOrWhiteSpace(model)) throw new AiException("Nenhum modelo de imagem foi escolhido. Abra \"Configurar IA\".");
        Directory.CreateDirectory(folder);
        var request = RenderPrompt.Build(passes.Layers, passes.Manifest, quality, fidelity);
        var report = new RenderReport
        {
            Kind = "render", Model = model, Width = passes.Width, Height = passes.Height, ObjectCount = passes.Manifest.ObjectCount,
            Fidelity = fidelity == RenderFidelity.Strict ? "strict" : "all_layers",
        };
        AddInputHashes(report, request);
        var timer = Stopwatch.StartNew();
        var aspect = SupportedAspectRatio((double)passes.Width / Math.Max(1, passes.Height), model);
        var image = await ai.GenerateImageAsync(model, request.Prompt, request.Images, aspect, quality.ToImageSize(), cancel).ConfigureAwait(false);
        report.DurationSeconds = Math.Round(timer.Elapsed.TotalSeconds, 2);
        CheckGeometry(passes, image.Bytes, decoder, report);
        return Save(image, report, folder, "render", token);
    }

    /// <summary>Compara as bordas do render com os contornos do guia. Falha na decodificacao so deixa a nota de fora.</summary>
    public static GeometryCheckResult? CheckGeometry(RenderPasses passes, byte[] renderBytes, Func<byte[], RawImage?>? decoder, RenderReport? report = null)
    {
        if (passes.Layers.Edges is not { } edges) return null;
        try
        {
            decoder ??= bytes => { try { return Png.Decode(bytes); } catch (Exception) { return null; } };
            var decoded = decoder(renderBytes);
            if (decoded is not { Kind: PngKind.Rgb8 }) return null;
            var resized = EditCheck.ResizeNearest(decoded, passes.Width, passes.Height);
            var result = GeometryCheck.Evaluate(edges, passes.Width, passes.Height, resized);
            if (result is not null && report is not null)
            {
                report.GeometryScore = result.Score;
                var ratioOut = (double)decoded.Width / Math.Max(1, decoded.Height);
                var ratioIn = (double)passes.Width / Math.Max(1, passes.Height);
                if (Math.Abs(Math.Log(ratioOut / ratioIn)) > 0.03)
                    report.Note = (report.Note is null ? "" : report.Note + " ") + $"O modelo devolveu {decoded.Width}x{decoded.Height}, outra proporcao: o enquadramento mudou.";
                if (result.Verdict == GeometryVerdict.Poor)
                    report.Note = (report.Note is null ? "" : report.Note + " ") + "Conferencia: o render nao segue os contornos do modelo (camera ou geometria mudaram).";
            }
            return result;
        }
        catch (Exception error) when (error is ArgumentException or InvalidDataException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>
    /// Troca so o(s) objeto(s) da mascara. <paramref name="decoder"/> converte o render (PNG ou JPEG) em pixels para a conferencia de que so a
    /// regiao da mascara mudou; sem ele so PNG e conferido.
    /// </summary>
    public static async Task<EditedRender> EditAsync(IAiGateway ai, string model, RenderPasses passes, byte[] previousRender, IEnumerable<long> elementIds, string instruction,
        string description, RenderQuality quality, string folder, Func<byte[], RawImage?>? decoder = null, string? token = null, CancellationToken cancel = default,
        string previousRenderMime = "image/png")
    {
        if (string.IsNullOrWhiteSpace(model)) throw new AiException("Nenhum modelo de imagem foi escolhido. Abra \"Configurar IA\".");
        if (string.IsNullOrWhiteSpace(instruction)) throw new InvalidOperationException("Diga o que mudar no objeto selecionado.");
        if (previousRender is null || previousRender.Length == 0) throw new InvalidOperationException("Gere um render antes de editar um objeto.");
        if (EditAspectProblem(passes, model) is { } aspectProblem) throw new InvalidOperationException(aspectProblem);
        var ids = elementIds.ToHashSet();
        var indexes = Enumerable.Range(0, passes.Raster.Elements.Count).Where(i => ids.Contains(passes.Raster.Elements[i].Id)).ToList();
        if (indexes.Count == 0) throw new InvalidOperationException("O objeto escolhido não aparece no render atual (está escondido ou fora do enquadramento).");
        var mask = Layers.ObjectMask(passes.Raster, indexes);
        if (!mask.Data.Any(v => v != 0)) throw new InvalidOperationException("O objeto escolhido não tem pixels visíveis no render atual.");

        Directory.CreateDirectory(folder);
        var request = RenderPrompt.BuildEdit(previousRender, mask, instruction, description, previousRenderMime, passes.Layers.Guide);
        var report = new RenderReport { Kind = "edit", Model = model, Width = passes.Width, Height = passes.Height, EditedObject = description, ObjectCount = indexes.Count };
        AddInputHashes(report, request);
        var timer = Stopwatch.StartNew();
        var aspect = SupportedAspectRatio((double)passes.Width / Math.Max(1, passes.Height), model);
        var image = await ai.GenerateImageAsync(model, request.Prompt, request.Images, aspect, quality.ToImageSize(), cancel).ConfigureAwait(false);
        report.DurationSeconds = Math.Round(timer.Elapsed.TotalSeconds, 2);

        EditCheckResult? check = null;
        try
        {
            decoder ??= bytes => { try { return Png.Decode(bytes); } catch (Exception) { return null; } };
            var before = decoder(previousRender);
            var after = decoder(image.Bytes);
            if (before is { Kind: PngKind.Rgb8 } && after is { Kind: PngKind.Rgb8 })
            {
                // O modelo redesenha o quadro inteiro: fora da mascara volta o render anterior, dentro fica a edicao (borda suave).
                var composed = EditComposite.Compose(before, after, mask);
                var small = EditCheck.ResizeNearest(before, passes.Width, passes.Height);
                var modelCheck = EditCheck.Evaluate(small, EditCheck.ResizeNearest(after, passes.Width, passes.Height), mask);
                // Dentro: quanto do objeto mudou. Fora: so o que fica alem da borda suave da composicao (ali a imagem e a anterior).
                var composedSmall = EditCheck.ResizeNearest(composed, passes.Width, passes.Height);
                var inside = EditCheck.Evaluate(small, composedSmall, mask);
                var outside = EditCheck.Evaluate(small, composedSmall, EditComposite.Footprint(mask, passes.Width, passes.Height, Math.Max(1, (int)Math.Ceiling(EditCompositeRadius(before, passes)))));
                check = new EditCheckResult(inside.ChangedInside, outside.ChangedOutside, inside.ChangedInside >= 0.15 && outside.ChangedOutside <= 0.02);
                image = new ImageResult(Png.Encode(composed), "image/png", image.Text);
                report.Composited = true;
                report.ChangedInsideMask = Math.Round(check.ChangedInside, 4);
                report.ChangedOutsideMask = Math.Round(check.ChangedOutside, 4);
                report.ModelChangedOutsideMask = Math.Round(modelCheck.ChangedOutside, 4);
                if (check.ChangedInside < 0.15)
                    report.Note = "Conferencia: o modelo quase nao mudou o objeto. Tente descrever a mudanca de outro jeito.";
                else if (modelCheck.ChangedOutside > 0.02)
                    report.Note = $"O modelo redesenhou {modelCheck.ChangedOutside:P0} da imagem fora do objeto; essa parte voltou a ser a do render anterior.";
            }
        }
        catch (Exception error) when (error is ArgumentException or InvalidDataException or NotSupportedException)
        {
            report.Note = "Nao foi possivel conferir a edicao: " + error.Message;
        }
        // A edicao tambem pode deslocar a camera: a mesma nota de geometria do render vale para a imagem editada.
        CheckGeometry(passes, image.Bytes, decoder, report);
        return new EditedRender(Save(image, report, folder, "edicao", token), check);
    }

    /// <summary>Raio da borda suave da composicao, convertido para os pixels dos passes.</summary>
    private static double EditCompositeRadius(RawImage before, RenderPasses passes)
        => Math.Max(2, Math.Round(Math.Max(before.Width, before.Height) * 0.003)) * passes.Width / (double)Math.Max(1, before.Width);

    /// <summary>
    /// A mascara de edicao tem a proporcao dos passes do render. Se o modelo da edicao so devolve outra proporcao (ex.: render no Gemini em
    /// 16:9 e edicao no gpt-image, que so faz 3:2), a imagem volta esticada e a mascara nao cai no objeto. Devolve o motivo, ou null.
    /// </summary>
    public static string? EditAspectProblem(RenderPasses passes, string model)
    {
        var ratio = (double)passes.Width / Math.Max(1, passes.Height);
        var label = SupportedAspectRatio(ratio, model);
        if (Math.Abs(Math.Log(AspectOf(label) / ratio)) <= 0.03) return null;
        return $"O render atual tem proporcao {SupportedAspectRatio(ratio)} e o modelo {model} so devolve {label}: a mascara nao ficaria sobre o objeto. "
               + "Gere um render novo com este modelo antes de editar, ou volte ao modelo usado no render.";
    }

    /// <summary>Nome da pasta de saida padrao: "Projeto-Vista-aaaammdd-hhmm", sem chaves, caracteres invalidos nem nome longo demais.</summary>
    public static string OutputFolderName(string projectName, string viewName, DateTime when)
    {
        var raw = $"{projectName}-{viewName}-{when:yyyyMMdd-HHmm}";
        var invalid = Path.GetInvalidFileNameChars();
        var clean = new string(raw.Replace("{", "").Replace("}", "").Select(c => invalid.Contains(c) || c is '<' or '>' or ':' or '"' or '/' or '\\' or '|' or '?' or '*' ? '_' : c).ToArray()).Trim();
        // O Windows ignora ponto e espaco no fim do nome da pasta; caminhos longos estouram o limite de 260 caracteres.
        var stamp = $"-{when:yyyyMMdd-HHmm}";
        if (clean.Length > 80) clean = clean[..(80 - stamp.Length)].TrimEnd(' ', '.', '-', '_') + stamp;
        clean = clean.TrimEnd(' ', '.');
        return clean.Length == 0 ? "render" + stamp : clean;
    }

    /// <summary>Confere a pasta de saida digitada. Devolve o caminho completo ou o motivo (em <paramref name="problem"/>) de nao servir.</summary>
    public static string? ResolveOutputFolder(string? text, out string? problem)
    {
        problem = null;
        var value = (text ?? "").Trim().Trim('"').Trim();
        if (value.Length == 0) { problem = "Escolha a pasta de saída (em \"Mais opções\")."; return null; }
        if (!Path.IsPathFullyQualified(value)) { problem = $"A pasta de saída precisa ser um caminho completo, como C:\\Renders (está \"{value}\")."; return null; }
        if (value.IndexOfAny(Path.GetInvalidPathChars()) >= 0 || value.IndexOfAny(['<', '>', '"', '|', '?', '*']) >= 0 || value.LastIndexOf(':') > 1)
        {
            problem = $"A pasta de saída tem caracteres que o Windows não aceita: \"{value}\".";
            return null;
        }
        try { return Path.GetFullPath(value); }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            problem = $"A pasta de saída não é válida: \"{value}\".";
            return null;
        }
    }

    private static readonly (string Label, double Ratio)[] GeminiAspectRatios =
    [
        ("1:1", 1.0),
        ("1:4", 1.0 / 4.0),
        ("1:8", 1.0 / 8.0),
        ("2:3", 2.0 / 3.0),
        ("3:2", 3.0 / 2.0),
        ("3:4", 3.0 / 4.0),
        ("4:1", 4.0),
        ("4:3", 4.0 / 3.0),
        ("4:5", 4.0 / 5.0),
        ("5:4", 5.0 / 4.0),
        ("8:1", 8.0),
        ("9:16", 9.0 / 16.0),
        ("16:9", 16.0 / 9.0),
        ("21:9", 21.0 / 9.0),
    ];

    private static readonly (string Label, double Ratio)[] OpenAiAspectRatios =
    [
        ("1:1", 1.0),
        ("2:3", 2.0 / 3.0),
        ("3:2", 3.0 / 2.0),
    ];

    /// <summary>Mapeia qualquer proporcao da vista 3D para o aspect_ratio suportado mais proximo pelo modelo escolhido.</summary>
    public static string SupportedAspectRatio(double aspect, string? model = null)
    {
        var isOpenAi = !string.IsNullOrWhiteSpace(model) && AiClient.IsOpenAiImageModel(model);
        if (double.IsNaN(aspect) || double.IsInfinity(aspect) || aspect <= 0) return isOpenAi ? "3:2" : "16:9";
        var candidates = isOpenAi ? OpenAiAspectRatios : GeminiAspectRatios;
        var best = candidates[0];
        var bestDist = double.PositiveInfinity;
        foreach (var item in candidates)
        {
            var dist = Math.Abs(Math.Log(aspect / item.Ratio));
            if (dist < bestDist) { bestDist = dist; best = item; }
        }
        return best.Label;
    }

    private static void AddInputHashes(RenderReport report, RenderRequest request)
    {
        foreach (var image in request.Images) report.InputSha256[image.Label] = RenderBundle.Sha256(image.Bytes);
        report.InputSha256["prompt"] = RenderBundle.Sha256(Encoding.UTF8.GetBytes(request.Prompt));
    }

    private static GeneratedRender Save(ImageResult image, RenderReport report, string folder, string prefix, string? token)
    {
        var extension = image.MimeType.Contains("jpeg", StringComparison.OrdinalIgnoreCase) ? ".jpg" : image.MimeType.Contains("webp", StringComparison.OrdinalIgnoreCase) ? ".webp" : ".png";
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        var imagePath = UniquePath(folder, $"{prefix}_{stamp}", extension);
        File.WriteAllBytes(imagePath, image.Bytes);
        report.OutputSha256 = RenderBundle.Sha256(image.Bytes);
        report.OutputBytes = image.Bytes.Length;
        report.OutputMime = image.MimeType;
        if (!string.IsNullOrWhiteSpace(image.Text)) report.Note = (report.Note is null ? "" : report.Note + " ") + "Resposta do modelo: " + Redactor.Shorten(Redactor.Scrub(image.Text, token), 300);
        var reportPath = Path.ChangeExtension(imagePath, ".report.json");
        File.WriteAllText(reportPath, report.ToJson(token), new UTF8Encoding(false));
        return new GeneratedRender(imagePath, reportPath, image.Bytes, image.MimeType, report);
    }

    private static string UniquePath(string folder, string name, string extension)
    {
        var path = Path.Combine(folder, name + extension);
        for (var i = 2; File.Exists(path); i++) path = Path.Combine(folder, $"{name}-{i}{extension}");
        return path;
    }
}
