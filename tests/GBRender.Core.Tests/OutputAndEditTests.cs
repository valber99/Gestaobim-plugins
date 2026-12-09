using System.Text.Json.Nodes;
using Gestaobim.Ai;
using Gestaobim.Render.Core;
using Xunit;

namespace GBRender.Core.Tests;

/// <summary>Pasta de saida, proporcao da edicao e conferencias da edicao de um objeto.</summary>
public class OutputAndEditTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "gbrender-edit-" + Guid.NewGuid().ToString("N"));
    private static readonly DateTime When = new(2026, 12, 9, 14, 30, 0);

    public void Dispose()
    {
        try { Directory.Delete(_folder, true); } catch (Exception) { }
    }

    private static RenderPasses Passes()
    {
        var (scene, cam) = Fixtures.House();
        return RenderJob.BuildPasses(scene, cam, RenderQuality.OneK, new CameraMeta(1.55, 132), new ManifestOptions());
    }

    [Fact]
    public void FolderNameDropsBracesAndCharactersWindowsRejects()
    {
        var name = RenderJob.OutputFolderName("Casa: \"A\"", "{3D}", When);
        Assert.Equal("Casa_ _A_-3D-20261209-1430", name);
        Assert.Equal(-1, name.IndexOfAny(Path.GetInvalidFileNameChars()));
    }

    [Fact]
    public void LongFolderNamesAreCutButKeepTheTimestamp()
    {
        var name = RenderJob.OutputFolderName(new string('P', 200), "Vista 3D", When);
        Assert.True(name.Length <= 80, name);
        Assert.EndsWith("-20261209-1430", name);
        Assert.StartsWith("PPPP", name);
    }

    [Fact]
    public void FolderNameNeverEndsWithADotOrSpace()
    {
        var name = RenderJob.OutputFolderName("Projeto", "Vista. ", When);
        Assert.False(name.EndsWith('.') || name.EndsWith(' '));
        Assert.NotEmpty(RenderJob.OutputFolderName("", "", When));
    }

    [Fact]
    public void EmptyOrRelativeOutputFoldersAreRefusedWithAReason()
    {
        Assert.Null(RenderJob.ResolveOutputFolder("   ", out var empty));
        Assert.Contains("pasta de saída", empty);
        Assert.Null(RenderJob.ResolveOutputFolder("renders", out var relative));
        Assert.Contains("caminho completo", relative);
        Assert.Null(RenderJob.ResolveOutputFolder(null, out _));
    }

    [Fact]
    public void FullOutputFoldersAreAcceptedEvenWithQuotes()
    {
        var full = Path.Combine(Path.GetTempPath(), "GB Render", "Casa-3D");
        Assert.Equal(Path.GetFullPath(full), RenderJob.ResolveOutputFolder("  \"" + full + "\" ", out var problem));
        Assert.Null(problem);
    }

    [Fact]
    public void OutputFoldersWithWildcardsAreRefused()
    {
        Assert.Null(RenderJob.ResolveOutputFolder(Path.Combine(Path.GetTempPath(), "a*b"), out var problem));
        Assert.Contains("caracteres", problem);
    }

    [Fact]
    public async Task EditWithAModelOfAnotherAspectIsRefusedBeforeCallingIt()
    {
        var passes = Passes();   // 16:9 (modelo Gemini)
        Assert.Null(RenderJob.EditAspectProblem(passes, "gemini-2.5-flash-image"));
        Assert.Contains("3:2", RenderJob.EditAspectProblem(passes, "gpt-image-2"));

        var ai = new ScriptedImageAi((_, _) => throw new InvalidOperationException("nao deve chamar"));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            RenderJob.EditAsync(ai, "gpt-image-2", passes, Png.Encode(passes.Layers.Clay), [482910], "tecido azul", "a poltrona", RenderQuality.OneK, _folder));
        Assert.Contains("proporcao", error.Message);
        Assert.Empty(ai.Calls);
    }

    [Fact]
    public async Task EditWithoutInstructionOrPreviousRenderFailsBeforeCallingTheModel()
    {
        var passes = Passes();
        var ai = new ScriptedImageAi((_, _) => throw new InvalidOperationException("nao deve chamar"));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            RenderJob.EditAsync(ai, "img", passes, Png.Encode(passes.Layers.Clay), [482910], "  ", "a poltrona", RenderQuality.OneK, _folder));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            RenderJob.EditAsync(ai, "img", passes, [], [482910], "tecido azul", "a poltrona", RenderQuality.OneK, _folder));
        await Assert.ThrowsAsync<AiException>(() =>
            RenderJob.EditAsync(ai, " ", passes, Png.Encode(passes.Layers.Clay), [482910], "tecido azul", "a poltrona", RenderQuality.OneK, _folder));
        Assert.Empty(ai.Calls);
        Assert.False(Directory.Exists(_folder));
    }

    [Fact]
    public async Task EditScoresTheGeometryOfTheEditedImage()
    {
        var passes = Passes();
        var guide = Png.Encode(passes.Layers.Guide!);
        // A "IA" devolve o proprio guia: a geometria fica no lugar, mas o objeto nao mudou (a conferencia da edicao reclama).
        var ai = new ScriptedImageAi((_, _) => new ImageResult(guide, "image/png", null));
        var edited = await RenderJob.EditAsync(ai, "img", passes, guide, [482910], "tecido azul", "a poltrona", RenderQuality.OneK, _folder);
        Assert.True(edited.Render.Report.GeometryScore >= GeometryCheck.GoodScore, $"nota {edited.Render.Report.GeometryScore}");
        Assert.False(edited.Check!.Ok);
        Assert.Contains("quase nao mudou", edited.Render.Report.Note);
        Assert.Equal("16:9", Assert.Single(ai.Calls).Aspect);
    }

    [Fact]
    public async Task EditOfAWholeTypeMasksEveryElementOfIt()
    {
        var passes = Passes();
        var previous = Png.Encode(passes.Layers.Clay);
        var ids = passes.Raster.Elements.Select(e => e.Id).Take(2).ToArray();
        RawImage? sentMask = null;
        var ai = new ScriptedImageAi((images, _) =>
        {
            sentMask = Png.Decode(images[1].Bytes);
            return new ImageResult(previous, "image/png", null);
        });
        await RenderJob.EditAsync(ai, "img", passes, previous, ids, "trocar", "dois objetos", RenderQuality.OneK, _folder);
        var single = Layers.ObjectMask(passes.Raster, [0]);
        Assert.NotNull(sentMask);
        Assert.True(sentMask!.Data.Count(v => v > 127) >= single.Data.Count(v => v > 127));
    }

    [Fact]
    public void EditTargetsAcceptIntegerCoverageAndIgnoreBadIds()
    {
        var manifest = new JsonObject
        {
            ["scene_objects"] = new JsonArray(
                new JsonObject { ["id"] = "elem_5", ["category"] = "Pisos", ["family_type"] = "Piso", ["coverage"] = 1 },
                new JsonObject { ["id"] = "cat_X", ["category"] = "X", ["family_type"] = "X", ["coverage"] = 0.2, ["element_ids"] = new JsonArray("abc", 7L) },
                new JsonObject { ["id"] = "elem_abc", ["category"] = "Y", ["family_type"] = "Y", ["coverage"] = "muito" })
        };
        var targets = EditTargets.Build(manifest);
        Assert.Equal(["Piso", "X"], targets.Select(t => t.Name));
        Assert.Equal([7L], targets[1].ElementIds);
    }
}
