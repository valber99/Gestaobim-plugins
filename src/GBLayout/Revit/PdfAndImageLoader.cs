using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Text;
using Gestaobim.Layout.Core;

namespace Gestaobim.Layout.Revit;

/// <summary>
/// Carrega imagens (PNG/JPG/BMP) e rasteriza paginas de PDF (via Windows.Data.Pdf nativo do Windows 10/11
/// ou pdftoppm se disponivel) para enviar como base ou referencia visual ao sistema de IA multimodal.
/// </summary>
public static class PdfAndImageLoader
{
    public static async Task<IReadOnlyList<ReferenceAsset>> LoadFileAsync(
        string filePath,
        ReferenceRole role,
        int maxPdfPages = 3,
        CancellationToken cancel = default)
    {
        if (!File.Exists(filePath))
            throw new FileNotFoundException("Arquivo de referência não encontrado.", filePath);

        var ext = Path.GetExtension(filePath).ToLowerInvariant();
        if (ext == ".pdf")
            return await RenderPdfPagesAsync(filePath, role, maxPdfPages, cancel).ConfigureAwait(false);

        if (ext is ".png" or ".jpg" or ".jpeg" or ".bmp" or ".gif" or ".tif" or ".tiff")
        {
            var pngBytes = NormalizeImageToPng(filePath, maxDimension: 1600);
            var label = Path.GetFileName(filePath);
            return [new ReferenceAsset(filePath, label, role, "image/png", pngBytes)];
        }

        throw new InvalidOperationException($"Formato não suportado para referência visual: {ext}. Use PNG, JPG ou PDF.");
    }

    private static byte[] NormalizeImageToPng(string filePath, int maxDimension)
    {
        using var src = Image.FromFile(filePath);
        int w = src.Width, h = src.Height;
        if (w <= maxDimension && h <= maxDimension && Path.GetExtension(filePath).Equals(".png", StringComparison.OrdinalIgnoreCase))
            return File.ReadAllBytes(filePath);

        var scale = Math.Min(1.0, (double)maxDimension / Math.Max(w, h));
        var nw = Math.Max(1, (int)Math.Round(w * scale));
        var nh = Math.Max(1, (int)Math.Round(h * scale));
        using var bmp = new Bitmap(nw, nh, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.SmoothingMode = SmoothingMode.HighQuality;
            g.Clear(Color.White);
            g.DrawImage(src, 0, 0, nw, nh);
        }
        using var ms = new MemoryStream();
        bmp.Save(ms, ImageFormat.Png);
        return ms.ToArray();
    }

    private static async Task<IReadOnlyList<ReferenceAsset>> RenderPdfPagesAsync(
        string pdfPath, ReferenceRole role, int maxPages, CancellationToken cancel)
    {
        var outDir = Path.Combine(Path.GetTempPath(), "gblayout_pdf_" + Guid.NewGuid().ToString("N")[..10]);
        Directory.CreateDirectory(outDir);
        try
        {
            var rendered = await TryRenderWithWinRtPowerShellAsync(pdfPath, outDir, maxPages, cancel).ConfigureAwait(false);
            if (rendered.Count == 0)
                rendered = await TryRenderWithPdftoppmAsync(pdfPath, outDir, maxPages, cancel).ConfigureAwait(false);

            if (rendered.Count == 0)
                throw new InvalidOperationException(
                    "Não foi possível converter o PDF em imagem automaticamente. Exporte a página como PNG/JPG ou verifique se o Windows PDF Runtime está disponível.");

            var baseName = Path.GetFileNameWithoutExtension(pdfPath);
            var assets = new List<ReferenceAsset>();
            for (var i = 0; i < rendered.Count; i++)
            {
                var pngBytes = NormalizeImageToPng(rendered[i], maxDimension: 1600);
                assets.Add(new ReferenceAsset(pdfPath, $"{baseName} (pág. {i + 1})", role, "image/png", pngBytes));
            }
            return assets;
        }
        finally
        {
            try { Directory.Delete(outDir, recursive: true); } catch (Exception) { }
        }
    }

    /// <summary>
    /// Usa Windows.Data.Pdf.PdfDocument (nativo do Windows 10/11) via PowerShell para rasterizar paginas de PDF sem dependencias externas.
    /// </summary>
    private static async Task<List<string>> TryRenderWithWinRtPowerShellAsync(string pdfPath, string outDir, int maxPages, CancellationToken cancel)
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
            $file = AwaitOp ([Windows.Storage.StorageFile]::GetFileFromPathAsync('{{pdfPath.Replace("'", "''")}}')) ([Windows.Storage.StorageFile])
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
                $outFile = Join-Path '{{outDir.Replace("'", "''")}}' ("page_{0:D2}.png" -f ($i + 1))
                $fs = [System.IO.File]::Create($outFile)
                $reader.CopyTo($fs)
                $fs.Close(); $reader.Close(); $stream.Dispose(); $page.Dispose()
            }
            """;

        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        var psi = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand {encoded}",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        try
        {
            using var proc = Process.Start(psi);
            if (proc is null) return [];
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            cts.CancelAfter(30_000);
            await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            return Directory.GetFiles(outDir, "page_*.png").OrderBy(f => f).ToList();
        }
        catch (Exception)
        {
            return [];
        }
    }

    private static async Task<List<string>> TryRenderWithPdftoppmAsync(string pdfPath, string outDir, int maxPages, CancellationToken cancel)
    {
        var prefix = Path.Combine(outDir, "ppm");
        var psi = new ProcessStartInfo
        {
            FileName = "pdftoppm",
            Arguments = $"-png -r 150 -f 1 -l {maxPages} \"{pdfPath}\" \"{prefix}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        try
        {
            using var proc = Process.Start(psi);
            if (proc is null) return [];
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            cts.CancelAfter(30_000);
            await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            return Directory.GetFiles(outDir, "ppm*.png").OrderBy(f => f).ToList();
        }
        catch (Exception)
        {
            return [];
        }
    }
}
