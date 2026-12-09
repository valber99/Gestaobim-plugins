using Gestaobim.Layout.Core;
using Xunit;

namespace GBLayout.Core.Tests;

public class ArchPlanParserTests
{
    [Fact]
    public void ParsesRoomsDerivesExteriorAndPartitionWallsAndPreservesRevitFurnitureId()
    {
        const string planJson = """
        {
          "version": 1,
          "plan": "Estudo 1",
          "units": "mm",
          "total_area": 28,
          "rooms": [
            {
              "id": "living",
              "label": "Sala",
              "room_type": "LivingRoom",
              "x": 0, "y": 0, "width": 4000, "height": 4000, "area": 16,
              "floor_polygon": [
                {"x": 0, "y": 0}, {"x": 4000, "y": 0}, {"x": 4000, "y": 4000}, {"x": 0, "y": 4000}
              ]
            },
            {
              "id": "bedroom",
              "label": "Quarto",
              "room_type": "MasterRoom",
              "x": 4000, "y": 0, "width": 3000, "height": 4000, "area": 12,
              "floor_polygon": [
                {"x": 4000, "y": 0}, {"x": 7000, "y": 0}, {"x": 7000, "y": 4000}, {"x": 4000, "y": 4000}
              ]
            }
          ],
          "walls": [],
          "walls_from_rooms": { "exterior": 200, "partition": 100 },
          "openings": [
            { "kind": "door", "id": "d1", "x": 2000, "y": 4000, "width": 900 },
            { "kind": "window", "id": "w1", "x": 0, "y": 2000, "width": 1500 }
          ],
          "furniture": [
            { "category": "double_bed", "id": "rvt_551234", "x": 5400, "y": 1900, "width": 1600, "height": 2000, "rotate": 180, "room": "bedroom", "label": "Cama Casal" },
            { "category": "sofa", "id": "f_new_1", "x": 500, "y": 500, "width": 2200, "height": 900, "rotate": 0, "room": "living", "label": "Sofá Novo" }
          ]
        }
        """;

        var plan = ArchPlanParser.Parse(planJson);

        Assert.Equal("Estudo 1", plan.PlanName);
        Assert.Equal(2, plan.Rooms.Count);
        Assert.Equal(28, plan.TotalAreaM2);
        // 4 paredes externas mescladas (topo 7000, base 7000, esq 4000, dir 4000) + 1 divisoria (4000) = 5 paredes
        Assert.Equal(5, plan.Walls.Count);
        Assert.Equal(4, plan.Walls.Count(w => w.Category == "exterior"));
        Assert.Single(plan.Walls, w => w.Category == "partition");
        Assert.Equal(2, plan.Openings.Count);
        Assert.Equal(2, plan.Furniture.Count);
        Assert.Equal(551234L, plan.Furniture[0].ExistingRevitElementId);
        Assert.Null(plan.Furniture[1].ExistingRevitElementId);
    }

    [Fact]
    public void ConvertsArchCoordinatesToRevitFeetWithInvertedY()
    {
        var (xFt, yFt) = ArchPlanParser.ArchToRevitFeet(new Point2D(3048, 0), originXFt: 10, originYFt: 20, boundsHeightMm: 6096);
        Assert.Equal(20.0, xFt, 4);
        Assert.Equal(40.0, yFt, 4);
    }

    [Fact]
    public void SerializesRevitSnapshotWithExactFurnitureRectangles()
    {
        var snap = new RevitProjectSnapshot(
            "Apt 101", "Térreo", 0, 0, 0, 7000, 4000,
            [new ExistingWall(101, "Ext 20", new Point2D(0, 0), new Point2D(7000, 0), 200, 3000, true, false)],
            [new ExistingOpening(201, "door", "P80", new Point2D(2000, 0), 800, 2100, 0, 101)],
            [new ExistingRoom(301, "sala", "Sala", 16, [new Point2D(0, 0), new Point2D(4000, 0), new Point2D(4000, 4000), new Point2D(0, 4000)])],
            [new ExistingFurniture(401, "rvt_401", "Mobiliário", "sofa", "Sofá 3 Lugares", "SofaFam", "220cm", 500, 600, 2200, 950, 800, 90, "sala")]);

        var arch = RevitToArchSerializer.Serialize(snap);
        Assert.Contains("id=rvt_401", arch);
        Assert.Contains("size 2200x950", arch);
        Assert.Contains("rotate 90", arch);
        Assert.Contains("Sofá 3 Lugares", arch);
    }

    [Fact]
    public void ExtractsArchCodeBlockFromLlmResponse()
    {
        const string reply = "Aqui está o estudo:\n```arch\nplan \"A\" {\n  units mm\n}\n```\nPronto!";
        var extracted = LayoutStudyOrchestrator.ExtractArchBlock(reply);
        Assert.StartsWith("plan \"A\"", extracted);
        Assert.EndsWith("}", extracted);
    }
}
