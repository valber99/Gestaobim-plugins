using Gestaobim.Ai;
using Gestaobim.Render.Core;
using Xunit;

namespace GBRender.Core.Tests;

/// <summary>Fake que guarda as opcoes do Nano Banana 3 (fundo, tarefa) e o papel de cada imagem.</summary>
internal sealed class OptionsImageAi(Func<IReadOnlyList<ImagePart>, ImageOptions, ImageResult> responder) : IAiGateway
{
    public List<(string Prompt, IReadOnlyList<ImagePart> Images, string? Aspect, string? Size, ImageOptions Options)> Calls { get; } = [];
    public Task<IReadOnlyList<string>> ListModelsAsync(CancellationToken cancel = default) => Task.FromResult<IReadOnlyList<string>>(["gemini-nano-banana-3"]);
    public Task<string> ChatAsync(string model, string system, string user, CancellationToken cancel = default) => throw new NotSupportedException();

    public Task<ImageResult> GenerateImageAsync(string model, string prompt, IReadOnlyList<ImagePart> images, string? aspectRatio, string? imageSize, CancellationToken cancel = default)
        => GenerateImageAsync(model, prompt, images, aspectRatio, imageSize, ImageOptions.None, cancel);

    public Task<ImageResult> GenerateImageAsync(string model, string prompt, IReadOnlyList<ImagePart> images, string? aspectRatio, string? imageSize, ImageOptions options, CancellationToken cancel = default)
    {
        Calls.Add((prompt, images, aspectRatio, imageSize, options));
        return Task.FromResult(responder(images, options));
    }
}

public class NanoBanana3ToolsTests : IDisposable
{
    private const string Nb3 = "gemini-nano-banana-3";
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "gbrender-nb3-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_folder, true); } catch (Exception) { }
    }

    private static RenderPasses Passes()
    {
        var (scene, cam) = Fixtures.House();
        return RenderJob.BuildPasses(scene, cam, RenderQuality.OneK, new CameraMeta(1.55, 132), new ManifestOptions());
    }

    private static byte[] Rgb(int w, int h) => Png.Encode(new RawImage(w, h, PngKind.Rgb8, new byte[w * h * 3]));

    /// <summary>So o cabecalho de um PNG RGBA (tipo de cor 6): basta para HasAlpha e ImageSize.</summary>
    private static byte[] RgbaHeader(int w, int h)
    {
        var bytes = Rgb(w, h);
        bytes[25] = 6;
        return bytes;
    }

    [Theory]
    [InlineData("#c8a27a", "#C8A27A")]
    [InlineData("C8A27A", "#C8A27A")]
    [InlineData(" #abc ", "#AABBCC")]
    [InlineData("vermelho", null)]
    [InlineData("#12345", null)]
    [InlineData("", null)]
    public void HexColorsAreNormalized(string text, string? expected) => Assert.Equal(expected, RenderPrompt.NormalizeHex(text));

    [Fact]
    public void AlphaAndSizeAreReadFromTheHeader()
    {
        Assert.False(RenderJob.HasAlpha(Rgb(40, 30)));
        Assert.True(RenderJob.HasAlpha(RgbaHeader(40, 30)));
        Assert.False(RenderJob.HasAlpha([0xFF, 0xD8, 0xFF]));
        Assert.Equal((40, 30), RenderJob.ImageSize(Rgb(40, 30)));
    }

    [Fact]
    public void UpscaleRulesFollowTheGoogleLimits()
    {
        Assert.Null(RenderJob.UpscaleProblem(1024, 576, "4K"));
        Assert.Contains("2K", RenderJob.UpscaleProblem(1024, 576, "8K"));        // 8K so de uma imagem 2K
        Assert.Null(RenderJob.UpscaleProblem(2048, 1152, "8K"));
        Assert.NotNull(RenderJob.UpscaleProblem(4096, 2304, "4K"));               // ja e 4K
        Assert.NotNull(RenderJob.UpscaleProblem(900, 100, "4K"));                 // mais estreita que 8:1
        Assert.NotNull(RenderJob.UpscaleProblem(1024, 576, "16K"));
    }

    [Fact]
    public async Task UpscaleSendsOnlyTheImageWithTheUpscaleTask()
    {
        var big = Rgb(64, 36);
        var ai = new OptionsImageAi((_, _) => new ImageResult(big, "image/png", "texto que nao deve ir para o relatorio"));
        var result = await RenderJob.UpscaleAsync(ai, Nb3, Rgb(1024, 576), "image/png", "4K", _folder);

        var call = Assert.Single(ai.Calls);
        Assert.Equal(ImageOptions.Upscale, call.Options.Task);
        Assert.Equal("4K", call.Size);
        Assert.Null(call.Aspect);
        Assert.Single(call.Images);
        Assert.Equal("ampliacao", result.Report.Kind);
        Assert.StartsWith("ampliado_", Path.GetFileName(result.ImagePath));
        Assert.True(File.Exists(result.ImagePath));
    }

    [Fact]
    public async Task UpscaleIsRefusedForOtherModelsAndTooSmallFor8K()
    {
        var ai = new OptionsImageAi((_, _) => throw new InvalidOperationException("nao deve chamar"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => RenderJob.UpscaleAsync(ai, "gemini-3.1-flash-image", Rgb(1024, 576), "image/png", "4K", _folder));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => RenderJob.UpscaleAsync(ai, Nb3, Rgb(1024, 576), "image/png", "8K", _folder));
        Assert.Contains("4K", error.Message);
        Assert.Empty(ai.Calls);
    }

    [Fact]
    public async Task AGatewayWithoutTheOptionsRefusesUpscaleButRendersNormally()
    {
        IAiGateway ai = new ScriptedImageAi((_, _) => new ImageResult([1], "image/png", null));
        await Assert.ThrowsAsync<AiException>(() => ai.GenerateImageAsync(Nb3, "", [], null, "4K", new ImageOptions(Task: ImageOptions.Upscale)));
        var ok = await ai.GenerateImageAsync(Nb3, "p", [], "16:9", "2K", new ImageOptions(TransparentBackground: true));
        Assert.Single(ok.Bytes);
    }

    [Fact]
    public async Task TransparentRenderAsksForATransparentBackgroundAndChecksAlpha()
    {
        var passes = Passes();
        var ai = new OptionsImageAi((_, _) => new ImageResult(RgbaHeader(passes.Width, passes.Height), "image/png", null));
        var render = await RenderJob.GenerateAsync(ai, Nb3, passes, RenderQuality.OneK, _folder, transparentBackground: true);

        var call = Assert.Single(ai.Calls);
        Assert.True(call.Options.TransparentBackground);
        Assert.Contains(RenderPrompt.TransparentBackgroundRule, call.Prompt);
        Assert.True(render.Report.TransparentBackground);
    }

    [Fact]
    public async Task AnOpaqueAnswerToATransparentRequestIsReported()
    {
        var passes = Passes();
        var ai = new OptionsImageAi((_, _) => new ImageResult(Rgb(passes.Width, passes.Height), "image/png", null));
        var render = await RenderJob.GenerateAsync(ai, Nb3, passes, RenderQuality.OneK, _folder, transparentBackground: true);
        Assert.False(render.Report.TransparentBackground);
        Assert.Contains("opaco", render.Report.Note);
    }

    [Fact]
    public async Task TransparentBackgroundNeedsNanoBanana3()
    {
        var ai = new OptionsImageAi((_, _) => throw new InvalidOperationException("nao deve chamar"));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            RenderJob.GenerateAsync(ai, "gemini-3.1-flash-image", Passes(), RenderQuality.OneK, _folder, transparentBackground: true));
    }

    [Fact]
    public void NativeMaskMarksTheBaseAndScalesTheMaskToIt()
    {
        var mask = new RawImage(100, 50, PngKind.Gray8, Enumerable.Range(0, 5000).Select(i => i % 100 < 50 ? (byte)200 : (byte)0).ToArray());
        IReadOnlyList<ImagePart> images = [new("0 previous_render", "image/png", Rgb(1024, 512)), new("1 edit_mask", "image/png", Png.Encode(mask))];

        var marked = RenderJob.NativeMaskImages(images, images[0].Bytes, mask)!;
        Assert.Equal(ImagePart.BaseImage, marked[0].Reference);
        Assert.Equal(ImagePart.Mask, marked[1].Reference);
        var scaled = Png.Decode(marked[1].Bytes);
        Assert.Equal((1024, 512), (scaled.Width, scaled.Height));
        Assert.All(scaled.Data, v => Assert.True(v is 0 or 255));                // binaria
        Assert.Equal(255, scaled.Data[10]);
        Assert.Equal(0, scaled.Data[1000]);
    }

    [Fact]
    public void NativeMaskIsSkippedOutsideTheGoogleLimits()
    {
        var mask = new RawImage(10, 10, PngKind.Gray8, new byte[100]);
        IReadOnlyList<ImagePart> images = [new("0", "image/png", [1]), new("1", "image/png", [1])];
        Assert.Null(RenderJob.NativeMaskImages(images, Rgb(400, 300), mask));      // menor que 512
        Assert.Null(RenderJob.NativeMaskImages(images, Rgb(4096, 2304), mask));    // acima do orcamento 2K
        Assert.Null(RenderJob.NativeMaskImages(images, RgbaHeader(1024, 576), mask)); // base com alfa
    }

    [Fact]
    public async Task EditWithNanoBanana3UsesTheNativeMaskAndTheExactColor()
    {
        var passes = Passes();
        var previous = Png.Encode(passes.Layers.Guide!);
        var ai = new OptionsImageAi((_, _) => new ImageResult(previous, "image/png", null));
        var edited = await RenderJob.EditAsync(ai, Nb3, passes, previous, [passes.Raster.Elements[0].Id], "pintar", "parede", RenderQuality.OneK, _folder,
            exactColor: "c8a27a");

        var call = Assert.Single(ai.Calls);
        Assert.Equal(ImagePart.BaseImage, call.Images[0].Reference);
        Assert.Equal(ImagePart.Mask, call.Images[1].Reference);
        Assert.Contains("#C8A27A", call.Prompt);
        Assert.True(edited.Render.Report.NativeMask);
    }

    [Fact]
    public async Task EditWithOtherModelsKeepsTheOldRequest()
    {
        var passes = Passes();
        var previous = Png.Encode(passes.Layers.Guide!);
        var ai = new OptionsImageAi((_, _) => new ImageResult(previous, "image/png", null));
        var edited = await RenderJob.EditAsync(ai, "gemini-3.1-flash-image", passes, previous, [passes.Raster.Elements[0].Id], "pintar", "parede", RenderQuality.OneK, _folder);
        Assert.All(Assert.Single(ai.Calls).Images, i => Assert.Null(i.Reference));
        Assert.False(edited.Render.Report.NativeMask);
    }
}
