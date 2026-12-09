using Gestaobim.Ai;
using Gestaobim.Render.Core;
using Xunit;

namespace GBRender.Core.Tests;

/// <summary>A edicao so pode mudar o objeto: fora da mascara volta o render anterior.</summary>
public class EditCompositeTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "gbrender-composite-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_folder, true); } catch (Exception) { }
    }

    private static RawImage Solid(int w, int h, byte r, byte g, byte b)
    {
        var data = new byte[w * h * 3];
        for (var i = 0; i < w * h; i++) { data[i * 3] = r; data[i * 3 + 1] = g; data[i * 3 + 2] = b; }
        return new RawImage(w, h, PngKind.Rgb8, data);
    }

    private static RawImage Box(int w, int h, int x0, int y0, int x1, int y1)
    {
        var data = new byte[w * h];
        for (var y = y0; y < y1; y++) for (var x = x0; x < x1; x++) data[y * w + x] = 255;
        return new RawImage(w, h, PngKind.Gray8, data);
    }

    [Fact]
    public void OutsideTheMaskTheOldRenderComesBackAndInsideTheEditStays()
    {
        var before = Solid(200, 100, 10, 20, 30);
        var edited = Solid(200, 100, 200, 100, 50);
        var result = EditComposite.Compose(before, edited, Box(200, 100, 80, 30, 120, 70), growPixels: 2);

        Assert.Equal((10, 20, 30), Pixel(result, 5, 5));          // longe do objeto: render anterior
        Assert.Equal((10, 20, 30), Pixel(result, 150, 50));
        Assert.Equal((200, 100, 50), Pixel(result, 100, 50));     // dentro do objeto: a edicao
        var edge = Pixel(result, 78, 50);                          // na borda: mistura (sem costura dura)
        Assert.InRange(edge.R, 11, 199);
    }

    [Fact]
    public void AnEditInAnotherResolutionIsScaledToThePreviousRender()
    {
        var before = Solid(300, 200, 0, 0, 0);
        var edited = Solid(150, 100, 255, 255, 255);
        var result = EditComposite.Compose(before, edited, Box(60, 40, 20, 10, 40, 30));
        Assert.Equal(300, result.Width);
        Assert.Equal(200, result.Height);
        Assert.Equal((255, 255, 255), Pixel(result, 150, 100));
        Assert.Equal((0, 0, 0), Pixel(result, 10, 10));
    }

    [Fact]
    public async Task EditAsyncKeepsEverythingOutsideTheObjectIdentical()
    {
        var (scene, cam) = Fixtures.House();
        var passes = RenderJob.BuildPasses(scene, cam, RenderQuality.OneK, new CameraMeta(1.55, 132), new ManifestOptions());
        var previous = Png.Encode(passes.Layers.Guide!);
        var id = passes.Raster.Elements[0].Id;
        // A "IA" redesenha o quadro inteiro de outra cor.
        var repainted = Png.Encode(Solid(passes.Width, passes.Height, 250, 10, 10));
        var ai = new ScriptedImageAi((_, _) => new ImageResult(repainted, "image/jpeg", null));

        var edited = await RenderJob.EditAsync(ai, "img", passes, previous, [id], "vermelho", "objeto", RenderQuality.OneK, _folder);

        var report = edited.Render.Report;
        Assert.True(report.Composited);
        Assert.True(report.ModelChangedOutsideMask > 0.5);
        Assert.True(edited.Check!.ChangedInside > 0.9);
        Assert.True(edited.Check.ChangedOutside < 0.02, $"fora mudou {edited.Check.ChangedOutside:P2}");
        Assert.Equal("image/png", edited.Render.Mime);
        Assert.EndsWith(".png", edited.Render.ImagePath);
        Assert.Contains("voltou a ser a do render anterior", report.Note);

        // Pixel longe do objeto: identico ao render anterior.
        var mask = Layers.ObjectMask(passes.Raster, [0]);
        var result = Png.Decode(edited.Render.Bytes);
        var clay = passes.Layers.Guide!;
        var far = Enumerable.Range(0, passes.Width * passes.Height).First(i => !Near(mask, i % passes.Width, i / passes.Width, 12));
        Assert.Equal(clay.Rgb(far % passes.Width, far / passes.Width), result.Rgb(far % passes.Width, far / passes.Width));
    }

    [Fact]
    public async Task EditSendsTheGeometryGuideSoTheShapeStays()
    {
        var (scene, cam) = Fixtures.House();
        var passes = RenderJob.BuildPasses(scene, cam, RenderQuality.OneK, new CameraMeta(1.55, 132), new ManifestOptions());
        var previous = Png.Encode(passes.Layers.Guide!);
        string? prompt = null;
        var names = new List<string>();
        var ai = new ScriptedImageAi((images, p) =>
        {
            names.AddRange(images.Select(i => i.Label));
            prompt = p;
            return new ImageResult(previous, "image/png", null);
        });
        await RenderJob.EditAsync(ai, "img", passes, previous, [passes.Raster.Elements[0].Id], "tijolo", "parede", RenderQuality.OneK, _folder);
        Assert.Equal(["0 previous_render", "1 edit_mask", "2 geometry_guide"], names);
        Assert.Contains("never the shape", prompt);
    }

    private static bool Near(RawImage mask, int x, int y, int r)
    {
        for (var dy = -r; dy <= r; dy++)
        for (var dx = -r; dx <= r; dx++)
        {
            int xx = x + dx, yy = y + dy;
            if (xx >= 0 && yy >= 0 && xx < mask.Width && yy < mask.Height && mask.Data[yy * mask.Width + xx] > 127) return true;
        }
        return false;
    }

    private static (int R, int G, int B) Pixel(RawImage image, int x, int y)
    {
        var (r, g, b) = image.Rgb(x, y);
        return (r, g, b);
    }
}
