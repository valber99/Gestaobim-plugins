using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Gestaobim.Ai;
using Gestaobim.Familias.Core;
using Gestaobim.Familias.Core.Ai;

namespace Gestaobim.Familias.Revit;

/// <summary>O que a janela "Criar com IA" lembra entre uma vez e outra (pasta de saida, pasta de templates, modelo).</summary>
public sealed class FamilyAiSettings
{
    public string? SaveFolder { get; set; }
    public string? TemplateFolder { get; set; }
    public string? Model { get; set; }
    public bool LoadIntoProject { get; set; } = true;

    private static string FilePath => Path.Combine(FamiliasPaths.Home, "criar-ia.json");

    public static string DefaultSaveFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Gestão BIM", "Famílias IA");

    public static FamilyAiSettings Load()
    {
        try
        {
            if (File.Exists(FilePath)) return JsonSerializer.Deserialize<FamilyAiSettings>(File.ReadAllText(FilePath)) ?? new FamilyAiSettings();
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException)
        {
            // Arquivo ilegivel: volta ao padrao.
        }
        return new FamilyAiSettings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Sem lembrar das escolhas a janela funciona do mesmo jeito.
        }
    }
}

/// <summary>Acha o template de familia (.rft) da categoria nas pastas de conteudo do Revit.</summary>
public static class TemplateLocator
{
    public static IEnumerable<string?> Roots(Autodesk.Revit.ApplicationServices.Application app, string? extra)
    {
        yield return extra;
        string? configured = null;
        try { configured = app.FamilyTemplatePath; } catch (Exception) { /* sem pasta configurada */ }
        yield return configured;
        // A pasta configurada costuma ser a de um idioma; as dos outros idiomas ficam ao lado.
        if (!string.IsNullOrWhiteSpace(configured)) yield return Path.GetDirectoryName(configured.TrimEnd('\\', '/'));
        var year = app.VersionNumber;
        var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        yield return Path.Combine(programData, "Autodesk", $"RVT {year}", "Family Templates");
        yield return Path.Combine(programData, "Autodesk", $"RVT {year}", "Templates");
    }

    public static string? Find(Autodesk.Revit.ApplicationServices.Application app, FamilyKind kind, string? extra) =>
        FamilyTemplates.Find(kind.Key, Roots(app, extra));

    public static string MissingMessage(FamilyKind kind) =>
        $"Não encontrei o template de família para \"{kind.Label}\" ({FamilyTemplates.Candidates(kind.Key)[0]}).\n\n" +
        "Os templates (.rft) vêm com o conteúdo do Revit. Instale o conteúdo pelo instalador da Autodesk ou indique a pasta em " +
        "\"Pasta de templates…\" na janela Criar com IA.";
}

/// <summary>Resume a selecao do modelo em caixas envolventes, para a IA reproduzir como familia.</summary>
public static class SelectionReader
{
    private const double MmPerFoot = 304.8;
    private const int MaxBoxes = 48;

    public static (string? Summary, int Count) Summarize(UIDocument? uiDoc)
    {
        if (uiDoc is null) return (null, 0);
        var doc = uiDoc.Document;
        var elements = uiDoc.Selection.GetElementIds().Select(doc.GetElement).Where(e => e is not null && e.Category is not null).ToList();
        if (elements.Count == 0) return (null, 0);

        var boxes = new List<(string Label, XYZ Min, XYZ Max)>();
        var options = new Options { DetailLevel = ViewDetailLevel.Fine };
        foreach (var element in elements)
        {
            var label = $"{element.Category!.Name}: {element.Name}";
            var solids = new List<Autodesk.Revit.DB.Solid>();
            try { Collect(element.get_Geometry(options), Transform.Identity, solids); }
            catch (Exception) { /* sem geometria legivel: usa a caixa do elemento */ }
            if (solids.Count is > 0 and <= 16)
            {
                foreach (var solid in solids)
                {
                    var (min, max) = Bounds(solid);
                    boxes.Add((label, min, max));
                }
            }
            else if (element.get_BoundingBox(null) is { } box)
            {
                boxes.Add((label, box.Min, box.Max));
            }
        }
        if (boxes.Count == 0) return (null, 0);
        if (boxes.Count > MaxBoxes)
            boxes = boxes.OrderByDescending(b => (b.Max.X - b.Min.X) * (b.Max.Y - b.Min.Y) * (b.Max.Z - b.Min.Z)).Take(MaxBoxes).ToList();

        var cx = (boxes.Min(b => b.Min.X) + boxes.Max(b => b.Max.X)) / 2;
        var cy = (boxes.Min(b => b.Min.Y) + boxes.Max(b => b.Max.Y)) / 2;
        var z0 = boxes.Min(b => b.Min.Z);
        var sb = new StringBuilder();
        string N(double feet) => Math.Round(feet * MmPerFoot).ToString("0", System.Globalization.CultureInfo.InvariantCulture);
        sb.AppendLine($"Tamanho total: {N(boxes.Max(b => b.Max.X) - boxes.Min(b => b.Min.X))} x {N(boxes.Max(b => b.Max.Y) - boxes.Min(b => b.Min.Y))} x {N(boxes.Max(b => b.Max.Z) - z0)} mm (x, y, z).");
        foreach (var (label, min, max) in boxes)
            sb.AppendLine($"- {label}: x[{N(min.X - cx)}, {N(max.X - cx)}] y[{N(min.Y - cy)}, {N(max.Y - cy)}] z[{N(min.Z - z0)}, {N(max.Z - z0)}]");
        return (sb.ToString(), elements.Count);
    }

    private static void Collect(GeometryElement? geometry, Transform transform, List<Autodesk.Revit.DB.Solid> into)
    {
        if (geometry is null) return;
        foreach (var item in geometry)
        {
            if (item is Autodesk.Revit.DB.Solid { Volume: > 1e-6 } solid)
                into.Add(transform.IsIdentity ? solid : SolidUtils.CreateTransformed(solid, transform));
            else if (item is GeometryInstance instance)
                Collect(instance.GetInstanceGeometry(), transform, into);
        }
    }

    private static (XYZ Min, XYZ Max) Bounds(Autodesk.Revit.DB.Solid solid)
    {
        var box = solid.GetBoundingBox();
        var t = box.Transform;
        var corners = new List<XYZ>();
        foreach (var x in new[] { box.Min.X, box.Max.X })
            foreach (var y in new[] { box.Min.Y, box.Max.Y })
                foreach (var z in new[] { box.Min.Z, box.Max.Z })
                    corners.Add(t.OfPoint(new XYZ(x, y, z)));
        return (new XYZ(corners.Min(c => c.X), corners.Min(c => c.Y), corners.Min(c => c.Z)),
                new XYZ(corners.Max(c => c.X), corners.Max(c => c.Y), corners.Max(c => c.Z)));
    }
}

/// <summary>Le as referencias anexadas (foto, croqui, ficha tecnica em PDF) como imagens PNG para a IA.</summary>
public static class ReferenceLoader
{
    public const string Filter = "Imagens e PDF|*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.tif;*.tiff;*.webp;*.pdf|Todos os arquivos|*.*";
    private const int MaxSide = 1600;

    public static async Task<IReadOnlyList<ImagePart>> LoadAsync(string path, int maxPdfPages = 3, CancellationToken cancel = default)
    {
        if (!File.Exists(path)) throw new FileNotFoundException("Arquivo não encontrado.", path);
        var name = Path.GetFileName(path);
        if (Path.GetExtension(path).Equals(".pdf", StringComparison.OrdinalIgnoreCase))
        {
            var folder = Path.Combine(Path.GetTempPath(), "gbfam_pdf_" + Guid.NewGuid().ToString("N")[..10]);
            Directory.CreateDirectory(folder);
            try
            {
                var pages = await RenderPdfAsync(path, folder, maxPdfPages, cancel).ConfigureAwait(false);
                if (pages.Count == 0)
                    throw new InvalidOperationException("Não foi possível converter o PDF em imagem. Exporte a página como PNG ou JPG e anexe a imagem.");
                return pages.Select((file, i) => new ImagePart($"{name} (pág. {i + 1})", "image/png", ToPng(file))).ToList();
            }
            finally
            {
                try { Directory.Delete(folder, true); } catch (Exception) { /* pasta temporaria: o Windows limpa depois */ }
            }
        }
        try
        {
            return [new ImagePart(name, "image/png", ToPng(path))];
        }
        catch (Exception error) when (error is NotSupportedException or IOException or ArgumentException or System.Runtime.InteropServices.COMException)
        {
            throw new InvalidOperationException($"\"{name}\" não é uma imagem que eu consiga ler. Use PNG, JPG ou PDF.");
        }
    }

    /// <summary>Qualquer imagem vira PNG com o lado maior limitado (os modelos cobram por tamanho e nao ganham nada acima disso).</summary>
    private static byte[] ToPng(string path)
    {
        var source = new System.Windows.Media.Imaging.BitmapImage();
        source.BeginInit();
        source.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
        source.UriSource = new Uri(path);
        source.EndInit();
        source.Freeze();
        System.Windows.Media.Imaging.BitmapSource image = source;
        var largest = Math.Max(source.PixelWidth, source.PixelHeight);
        if (largest > MaxSide)
        {
            var scale = (double)MaxSide / largest;
            image = new System.Windows.Media.Imaging.TransformedBitmap(source, new System.Windows.Media.ScaleTransform(scale, scale));
        }
        var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
        encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(image));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    /// <summary>O Windows ja sabe desenhar PDF (Windows.Data.Pdf); o PowerShell e a ponte que nao exige dependencia nova.</summary>
    private static async Task<List<string>> RenderPdfAsync(string pdf, string folder, int maxPages, CancellationToken cancel)
    {
        var script = $$"""
            $ErrorActionPreference = 'Stop'
            Add-Type -AssemblyName System.Runtime.WindowsRuntime
            $asTaskGeneric = ([System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object { $_.Name -eq 'AsTask' -and $_.GetParameters().Count -eq 1 -and $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperation`1' })[0]
            $asTaskAction = ([System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object { $_.Name -eq 'AsTask' -and $_.GetParameters().Count -eq 1 -and $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncAction' })[0]
            function AwaitOp($op, $type) { $m = $asTaskGeneric.MakeGenericMethod($type); $t = $m.Invoke($null, @($op)); $t.Wait(); return $t.Result }
            function AwaitAct($act) { $t = $asTaskAction.Invoke($null, @($act)); $t.Wait() }
            [Windows.Storage.StorageFile,Windows.Storage,ContentType=WindowsRuntime] | Out-Null
            [Windows.Data.Pdf.PdfDocument,Windows.Data.Pdf,ContentType=WindowsRuntime] | Out-Null
            [Windows.Storage.Streams.InMemoryRandomAccessStream,Windows.Storage.Streams,ContentType=WindowsRuntime] | Out-Null
            [Windows.Data.Pdf.PdfPageRenderOptions,Windows.Data.Pdf,ContentType=WindowsRuntime] | Out-Null
            $file = AwaitOp ([Windows.Storage.StorageFile]::GetFileFromPathAsync('{{pdf.Replace("'", "''")}}')) ([Windows.Storage.StorageFile])
            $doc = AwaitOp ([Windows.Data.Pdf.PdfDocument]::LoadFromFileAsync($file)) ([Windows.Data.Pdf.PdfDocument])
            $count = [Math]::Min([int]$doc.PageCount, {{maxPages}})
            for ($i = 0; $i -lt $count; $i++) {
                $page = $doc.GetPage([uint32]$i)
                $stream = New-Object Windows.Storage.Streams.InMemoryRandomAccessStream
                $opts = New-Object Windows.Data.Pdf.PdfPageRenderOptions
                $opts.DestinationWidth = 1600
                AwaitAct ($page.RenderToStreamAsync($stream, $opts))
                $stream.Seek(0)
                $reader = [System.IO.WindowsRuntimeStreamExtensions]::AsStreamForRead($stream)
                $outFile = Join-Path '{{folder.Replace("'", "''")}}' ("page_{0:D2}.png" -f ($i + 1))
                $fs = [System.IO.File]::Create($outFile)
                $reader.CopyTo($fs)
                $fs.Close(); $reader.Close(); $stream.Dispose(); $page.Dispose()
            }
            """;
        var pages = await RunAsync("powershell.exe", $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand {Convert.ToBase64String(Encoding.Unicode.GetBytes(script))}", folder, "page_*.png", cancel).ConfigureAwait(false);
        if (pages.Count > 0) return pages;
        return await RunAsync("pdftoppm", $"-png -r 150 -f 1 -l {maxPages} \"{pdf}\" \"{Path.Combine(folder, "ppm")}\"", folder, "ppm*.png", cancel).ConfigureAwait(false);
    }

    private static async Task<List<string>> RunAsync(string exe, string arguments, string folder, string pattern, CancellationToken cancel)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = exe,
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            });
            if (process is null) return [];
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            timeout.CancelAfter(40_000);
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            return Directory.GetFiles(folder, pattern).OrderBy(f => f).ToList();
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return []; // programa ausente ou travado: quem chamou tenta o proximo caminho
        }
    }
}
