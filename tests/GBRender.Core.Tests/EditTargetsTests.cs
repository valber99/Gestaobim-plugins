using System.Globalization;
using System.Text.Json.Nodes;
using Gestaobim.Render.Core;
using Xunit;

namespace GBRender.Core.Tests;

public class EditTargetsTests
{
    private static JsonObject Obj(string id, string category, string type, double coverage, string? material = null, long[]? many = null)
    {
        var o = new JsonObject { ["id"] = id, ["category"] = category, ["family_type"] = type, ["coverage"] = coverage };
        if (material is not null) o["material"] = material;
        if (many is not null) o["element_ids"] = new JsonArray(many.Select(n => (JsonNode?)n).ToArray());
        return o;
    }

    [Fact]
    public void SameTypeIsOneItemAndInvisibleObjectsAreDropped()
    {
        var manifest = new JsonObject
        {
            ["scene_objects"] = new JsonArray(
                Obj("elem_10", "Paredes", "Paredes — Genérico - 150mm", 0.013, "Concreto"),
                Obj("elem_11", "Paredes", "Paredes — Genérico - 150mm", 0.012, "Concreto"),
                Obj("elem_12", "Paredes", "Paredes — Genérico - 150mm", 0.0002, "Concreto"),
                Obj("elem_20", "Topografia", "Superfície", 0.046),
                Obj("cat_Mobiliario", "Mobiliário", "Geladeira", 0.0001, many: [30, 31]),
                Obj("elem_40", "Vínculos", "ALPHAVILLE.dwg", 0.0))
        };

        var targets = EditTargets.Build(manifest);

        Assert.Equal(2, targets.Count);
        Assert.Equal("Superfície", targets[0].Name);
        var walls = targets[1];
        Assert.Equal([10L, 11L, 12L], walls.ElementIds);
        Assert.Equal(0.0252, walls.Coverage, 4);
        Assert.Equal("Paredes — Genérico - 150mm · 3 objetos  (2,5% da imagem)", walls.Label(new CultureInfo("pt-BR")));
    }

    [Fact]
    public void SameTypeWithDifferentMaterialsKeepsTwoNamedItems()
    {
        var manifest = new JsonObject
        {
            ["scene_objects"] = new JsonArray(
                Obj("elem_1", "Pisos", "Pisos — Genérico 150mm", 0.02, "Cerâmica"),
                Obj("elem_2", "Pisos", "Pisos — Genérico 150mm", 0.01, "Madeira"))
        };

        var targets = EditTargets.Build(manifest);

        Assert.Equal(["Pisos — Genérico 150mm (Cerâmica)", "Pisos — Genérico 150mm (Madeira)"], targets.Select(t => t.Name));
        Assert.All(targets, t => Assert.Single(t.ElementIds));
    }
}
