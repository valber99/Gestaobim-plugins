using System.IO.Compression;
using Gestaobim.DwgExport.Core;
using Xunit;

namespace GBDwgExport.Core.Tests;

/// <summary>Cases found in the review: Windows device names, project titles, destination folder, odd tool output.</summary>
public class ReviewFixesTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "gbdwg-review-" + Guid.NewGuid().ToString("N"));

    public ReviewFixesTests() => Directory.CreateDirectory(_folder);

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Theory]
    [InlineData("CON", "CON_")]
    [InlineData("nul", "nul_")]
    [InlineData("COM1", "COM1_")]
    [InlineData("lpt9", "lpt9_")]
    [InlineData("AUX.planta", "AUX_.planta")]
    [InlineData("CON - Planta", "CON - Planta")]
    [InlineData("CONSOLE", "CONSOLE")]
    [InlineData("COM10", "COM10")]
    public void WindowsDeviceNamesGetASuffix(string input, string expected) =>
        Assert.Equal(expected, FileNamer.Sanitize(input));

    [Fact]
    public void SheetNumberedLikeADeviceStillGetsAFile() =>
        Assert.Equal("PRN_", FileNamer.ForSheet("PRN", "Planta", NamePattern.NumberOnly));

    [Theory]
    [InlineData("Casa.rvt", "Casa")]
    [InlineData("Casa.RVT", "Casa")]
    [InlineData("Casa v1.2", "Casa v1.2")]
    [InlineData("Casa v1.2.rvt", "Casa v1.2")]
    [InlineData("Modelo.rte", "Modelo")]
    [InlineData("  ", "Projeto")]
    [InlineData(null, "Projeto")]
    [InlineData(".rvt", "Projeto")]
    public void ProjectNameOnlyDropsARevitExtension(string? title, string expected) =>
        Assert.Equal(expected, FileNamer.ProjectName(title));

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    [InlineData("dwg")]
    [InlineData("pasta\\saida")]
    [InlineData("C:\\a|b")]
    [InlineData("C:\\a?b")]
    public void BadFoldersAreRefused(string? folder) => Assert.NotNull(FileNamer.FolderProblem(folder));

    [Fact]
    public void FullFoldersAreAccepted()
    {
        Assert.Null(FileNamer.FolderProblem(_folder));
        Assert.Null(FileNamer.FolderProblem(Path.Combine(_folder, "ainda-nao-existe")));
        if (OperatingSystem.IsWindows())
        {
            Assert.Null(FileNamer.FolderProblem(@"\\servidor\projetos\dwg"));
            Assert.NotNull(FileNamer.FolderProblem(@"C:pasta"));
            Assert.NotNull(FileNamer.FolderProblem(@"\pasta"));
        }
    }

    [Fact]
    public void AFileIsNotADestinationFolder()
    {
        var file = Path.Combine(_folder, "x.txt");
        File.WriteAllText(file, "x");
        Assert.Contains("arquivo", FileNamer.FolderProblem(file));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("{\"extents\":[[\"a\",0],[1,1]]}")]
    [InlineData("[1,2]")]
    public void UnexpectedToolOutputGivesNoExtentsInsteadOfThrowing(string output) =>
        Assert.Null(CadcraftOutput.ParseExtents(output));

    [Fact]
    public void ExtentsAreFoundAfterANoteLine()
    {
        var extents = CadcraftOutput.ParseExtents("aviso: fonte substituida\n{\"extents\":[[0,0],[10,5]]}\n");
        Assert.Equal((0.0, 0.0, 10.0, 5.0), extents);
    }

    [Fact]
    public void SummaryToleratesOddTypes()
    {
        Assert.Null(CadcraftOutput.ParseSummary("nada"));
        var summary = CadcraftOutput.ParseSummary("{\"entityCount\":12.0,\"layers\":[],\"layouts\":[\"A\",3,null]}");
        Assert.NotNull(summary);
        Assert.Equal(12, summary!.Entities);
        Assert.Equal(["A", "", ""], summary.Layouts);
    }

    [Fact]
    public void LayoutAndViewportsTolerateOddTypes()
    {
        Assert.Null(CadcraftOutput.ParseSheetLayout("[{\"name\":5,\"viewports\":[{}]}]"));
        var (overall, views) = CadcraftOutput.ParseViewports(
            "{\"entities\":[{\"type\":\"Viewport\",\"handle\":7,\"geometry\":{\"viewCenter\":{\"x\":1,\"y\":2}}}," +
            "{\"type\":\"Viewport\",\"handle\":\"A1\",\"geometry\":{\"viewCenter\":{\"x\":\"1\",\"y\":2}}}," +
            "{\"type\":\"Viewport\",\"handle\":\"B2\",\"geometry\":{\"viewCenter\":{\"x\":3,\"y\":4}}}]}");
        Assert.Null(overall);
        Assert.Equal([new ViewportCenter("B2", 3, 4)], views);
    }

    [Fact]
    public void AClockSetBackStillChecksForUpdates()
    {
        var state = new UpdateState { LastCheckUtc = new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc) };
        Assert.True(state.Due(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)));
    }

    [Fact]
    public void SettingsWithNullsAndUnknownNumbersAreRepaired()
    {
        var file = Path.Combine(_folder, "settings.json");
        File.WriteAllText(file, "{\"Folder\":null,\"RevitSetup\":null,\"Mode\":42,\"Pattern\":-1,\"Dxf\":true}");
        var settings = ExportSettings.Load(file);
        Assert.Equal("", settings.Folder);
        Assert.Equal("", settings.RevitSetup);
        Assert.Equal(OutputMode.MultipleLayouts, settings.Mode);
        Assert.Equal(NamePattern.NumberAndName, settings.Pattern);
        Assert.True(settings.Dxf);
    }

    [Fact]
    public void ImportedPackageIsRepairedToo()
    {
        var zip = Path.Combine(_folder, "p.zip");
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
        {
            using (var writer = new StreamWriter(archive.CreateEntry("manifest.json").Open()))
                writer.Write("{\"product\":\"GBDwgExport\"}");
            using (var writer = new StreamWriter(archive.CreateEntry("settings.json").Open()))
                writer.Write("{\"Folder\":null,\"Mode\":\"SingleLayout\"}");
        }
        var imported = SettingsTransfer.Import(zip);
        Assert.Equal("", imported.Folder);
        Assert.Equal(OutputMode.SingleLayout, imported.Mode);
    }

    [Fact]
    public void ImportOfAMissingFileIsATransferError() =>
        Assert.Throws<TransferException>(() => SettingsTransfer.Import(Path.Combine(_folder, "nao-existe.zip")));

    [Fact]
    public void ExportToAnUnwritablePlaceIsATransferErrorAndKeepsNothingHalfWritten()
    {
        // A folder in place of the file: writing fails the same way a locked or read-only file does.
        var blocked = Path.Combine(_folder, "bloqueado.zip");
        Directory.CreateDirectory(blocked);
        var error = Assert.Throws<TransferException>(() => SettingsTransfer.Export(new ExportSettings(), blocked, "1.0.0"));
        Assert.Contains("Não foi possível salvar", error.Message);
        Assert.True(Directory.Exists(blocked));
    }

    [Fact]
    public void ExportOverwritesAnOlderPackage()
    {
        var zip = Path.Combine(_folder, "p.zip");
        SettingsTransfer.Export(new ExportSettings { Folder = "A" }, zip, "1.0.0");
        SettingsTransfer.Export(new ExportSettings { Folder = "B" }, zip, "1.0.0");
        Assert.Equal("B", SettingsTransfer.Import(zip).Folder);
    }

    [Fact]
    public void LongLayoutNamesStayWithinTheLimitWhenMadeUnique()
    {
        var name = new string('x', 300);
        var sheets = new[]
        {
            new SheetExtent(name, "a.dwg", 0, 0, 10, 10),
            new SheetExtent(name, "b.dwg", 0, 0, 10, 10),
        };
        var args = MergePlanner.Plan(sheets, new MergeOptions(OutputMode.MultipleLayouts), "o.dwg");
        var layouts = args.Where(arg => arg.StartsWith("layout.new ", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, layouts.Count);
        Assert.Contains("\"name\":\"" + new string('x', 255) + "\"", layouts[0]);
        Assert.Contains("\"name\":\"" + new string('x', 253) + "_2\"", layouts[1]);
    }
}

public class ExportSummaryTests
{
    private static readonly IReadOnlyList<string> None = [];

    [Fact]
    public void MergedDrawingIsNamed()
    {
        var text = ExportSummary.Text(3, @"C:\saida\Casa.dwg", new CadcraftOutput.Summary(1, 1, 0, ["A101"]), TimeSpan.FromSeconds(2), None, None);
        Assert.StartsWith("Desenho criado: Casa.dwg", text);
        Assert.Contains("1 layout, 1 camada, 1 entidade.", text);
    }

    [Fact]
    public void CountsUseSingularAndPlural()
    {
        Assert.StartsWith("1 arquivo exportado.", ExportSummary.Text(1, null, null, TimeSpan.Zero, None, None));
        Assert.StartsWith("4 arquivos exportados.", ExportSummary.Text(4, null, null, TimeSpan.Zero, None, None));
        Assert.Contains("2 layouts, 3 camadas, 0 entidades.",
            ExportSummary.Text(1, "x.dwg", new CadcraftOutput.Summary(0, 3, 0, ["A", "B"]), TimeSpan.Zero, None, None));
    }

    [Fact]
    public void NothingWrittenIsSaidPlainly()
    {
        var text = ExportSummary.Text(0, null, null, TimeSpan.Zero, None, ["A101: o Revit recusou a exportação"]);
        Assert.StartsWith("Nenhum arquivo foi exportado.", text);
        Assert.Contains("1 problema:", text);
        Assert.Contains("A101: o Revit recusou", text);
    }

    [Fact]
    public void LongListsAreCutWithACount()
    {
        var failures = Enumerable.Range(1, 11).Select(i => $"folha {i}").ToList();
        var text = ExportSummary.Text(0, null, null, TimeSpan.Zero, None, failures);
        Assert.Contains("11 problemas:", text);
        Assert.Contains("folha 8", text);
        Assert.DoesNotContain("folha 9", text);
        Assert.Contains("e mais 3.", text);
    }

    [Fact]
    public void LossesPointToTheSeparateFilesOption()
    {
        var text = ExportSummary.Text(1, "x.dwg", null, TimeSpan.Zero, ["Not saved: 2 ARC_DIMENSION"], None);
        Assert.Contains("não conseguiu manter", text);
        Assert.Contains("Um arquivo por folha ou vista", text);
    }
}
