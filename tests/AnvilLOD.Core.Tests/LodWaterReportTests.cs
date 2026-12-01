using AnvilLOD.Plugins;

namespace AnvilLOD.Core.Tests;

public class LodWaterReportTests
{
    private static LodWaterReport.Counts Counts(string? world, string? lod, string[] waters, int[] cells, int withoutOwn, int total, int different)
        => new(world, lod, waters.Zip(cells, (w, c) => new LodWaterReport.CellWater(w, c)).ToList(), withoutOwn, total, different);

    [Fact]
    public void A_worldspace_whose_cells_all_use_its_water_needs_no_seam_warning()
    {
        var line = LodWaterReport.Line("Tamriel",
            Counts("DefaultWater (00000018)", "DefaultWater (00000018)", ["DefaultWater (00000018)"], [910], 5_236, 12_146, 0));

        Assert.Contains("draws LOD water with DefaultWater (00000018)", line);
        Assert.Contains("12,146 exterior cells", line);
        Assert.Contains("every cell uses that water too", line);
        Assert.DoesNotContain("seam", line);
    }

    [Fact]
    public void Cells_that_name_a_different_water_are_named_with_the_count_and_called_a_seam()
    {
        var line = LodWaterReport.Line("Tamriel",
            Counts("DefaultWater (00000018)", "DefaultWater (00000018)",
                   ["RiverWaterFlow (01001232)", "DefaultWater (00000018)"], [6_000, 910], 5_236, 12_146, 6_000));

        Assert.Contains("RiverWaterFlow (01001232) 6,000", line);
        Assert.Contains("6,000 of them use a water the LOD cannot show", line);
        Assert.Contains("the engine's single LOD water type, not the LOD", line);
        // The line names the water types in descending count order, so the river cells lead.
        Assert.True(line.IndexOf("RiverWaterFlow", StringComparison.Ordinal) < line.IndexOf("DefaultWater (00000018) 910", StringComparison.Ordinal));
    }

    [Fact]
    public void More_water_types_than_are_shown_are_counted_not_listed()
    {
        var line = LodWaterReport.Line("Tamriel",
            Counts("DefaultWater (00000018)", "DefaultWater (00000018)",
                   ["A (00000001)", "B (00000002)", "C (00000003)", "D (00000004)", "E (00000005)"], [50, 40, 30, 20, 10], 0, 150, 150));

        Assert.Contains("A (00000001) 50, B (00000002) 40, C (00000003) 30, and 2 more", line);
        Assert.DoesNotContain("D (00000004)", line);
    }

    [Fact]
    public void A_worldspace_without_a_LOD_water_type_says_so_and_falls_back_to_its_own_water()
    {
        var line = LodWaterReport.Line("Tamriel",
            Counts("DefaultWater (00000018)", null, ["DefaultWater (00000018)"], [12_146], 0, 12_146, 0));

        Assert.Contains("no LOD water type of its own, so the worldspace's water (DefaultWater (00000018))", line);
        Assert.Contains("every cell uses that water too", line);
    }

    [Fact]
    public void A_worldspace_with_no_water_at_all_says_there_is_nothing_to_see()
    {
        var line = LodWaterReport.Line("Sovngarde", Counts(null, null, [], [], 0, 0, 0));

        Assert.Contains("draws LOD water with no LOD water type of its own", line);
        Assert.Contains("no water anywhere, so there is no seam to see", line);
    }

    [Fact]
    public void A_LOD_water_type_that_differs_from_the_worldspaces_water_also_counts_the_cells_that_fall_back_to_it()
    {
        // No cell names a water of its own, so every cell uses the worldspace's water - and the LOD uses another one.
        var line = LodWaterReport.Line("Tamriel",
            Counts("DefaultWater (00000018)", "LakeWater (00000019)", [], [], 500, 500, 500));

        Assert.Contains("500 of them use a water the LOD cannot show", line);
    }

    [Fact]
    public void No_worldspaces_means_no_line()
    {
        Assert.Empty(LodWaterReport.Run(null!, []));
    }
}
