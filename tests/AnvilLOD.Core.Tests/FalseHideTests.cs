namespace AnvilLOD.Core.Tests;

using AnvilLOD.Core.Occlusion;
using AnvilLOD.Core.World;

/// <summary>
/// The false-hide half: a ray from a cell to a block proves the block is visible, so a side that hides it is over-culling. The rays
/// are seeded by the cell (a second run samples the same ones), both sides are judged on the same rays and ground, and a cell only
/// one plugin writes is never tested because there is nothing to compare.
/// </summary>
public class FalseHideTests
{
    private static MaxHeightData Flat(float height) => new(height, new byte[MaxHeightData.ByteCount]);

    private static TvdtData ShowAll()
    {
        var d = new TvdtData();
        for (int y = 0; y < TvdtData.LeavesPerSide; y++)
            for (int x = 0; x < TvdtData.LeavesPerSide; x++) d.SetLeaf(x, y, true);
        return d;
    }

    private static OccludedCell At(string world, int x, int y, TvdtData data, MaxHeightData? height) => new(world, x, y, data, height);

    private static readonly Dictionary<string, LodSettings> Lod = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Tamriel"] = new LodSettings(0, 0, 256, 4, 32),
    };

    private static readonly Dictionary<string, float> Sea = new(StringComparer.OrdinalIgnoreCase) { ["Tamriel"] = -14000f };

    [Fact]
    public void A_cell_with_a_short_max_height_data_is_skipped()
    {
        var broken = new MaxHeightData(0f, new byte[16]);
        var r = FalseHideTest.Compute([At("Tamriel", 0, 0, ShowAll(), broken)], [At("Tamriel", 0, 0, ShowAll(), broken)], Lod, Sea);
        Assert.Equal(0, r.Cells);
        Assert.Equal(1, r.Skipped);
    }

    [Fact]
    public void An_MHDT_step_is_read_in_world_units()
    {
        var steps = new byte[MaxHeightData.ByteCount];
        steps[3 * 32 + 5] = 2;
        var d = new MaxHeightData(-200f, steps);
        Assert.True(d.IsValid);
        Assert.Equal(56f, d.HeightAt(3, 5));
        Assert.Equal(-200f, d.HeightAt(1, 1));
    }

    [Fact]
    public void A_clear_ray_to_a_block_a_cell_hides_is_a_false_hide()
    {
        var eye = ShowAll();
        eye.SetLeaf(2, 2, false);   // the cell hides its own 4-cell block; on flat ground every ray reaches it
        var theirs = ShowAll();
        var ours = new List<OccludedCell>();
        var others = new List<OccludedCell>();
        for (int x = 8; x <= 11; x++)
            for (int y = 8; y <= 11; y++)
            {
                bool at = x == 10 && y == 10;
                ours.Add(At("Tamriel", x, y, at ? eye : ShowAll(), Flat(0)));
                others.Add(At("Tamriel", x, y, theirs, Flat(0)));
            }
        var r = FalseHideTest.Compute(ours, others, Lod, Sea, new FalseHideSettings(RaysPerCell: 64, RadiusCells: 1));
        Assert.Equal(16, r.Cells);
        Assert.Equal(64, r.Rays);
        Assert.Equal(64, r.Reached);
        Assert.Equal(64, r.Ours);
        Assert.Equal(0, r.Theirs);
    }

    [Fact]
    public void A_ridge_blocks_the_ray_so_that_hide_is_not_a_false_hide()
    {
        var theirs = ShowAll();
        var ours = new List<OccludedCell>();
        var others = new List<OccludedCell>();
        for (int x = 8; x <= 11; x++)
            for (int y = 8; y <= 11; y++)
            {
                bool at = x == 10 && y == 10;
                ours.Add(At("Tamriel", x, y, at ? new TvdtData() : ShowAll(), Flat(at ? 0f : 5000f)));
                others.Add(At("Tamriel", x, y, theirs, Flat(at ? 0f : 5000f)));
            }
        var r = FalseHideTest.Compute(ours, others, Lod, Sea, new FalseHideSettings(RaysPerCell: 64, RadiusCells: 1));
        Assert.Equal(16, r.Cells);
        Assert.Equal(64, r.Rays);
        Assert.True(r.Reached is > 0 and < 16, $"reached {r.Reached} of {r.Rays} rays through a 5,000-high block");
        Assert.Equal(r.Reached, r.Ours);
    }

    [Fact]
    public void A_cell_only_one_plugin_writes_is_not_tested()
    {
        var d = ShowAll();
        var r = FalseHideTest.Compute(
            [At("Tamriel", 0, 0, d, Flat(0)), At("Tamriel", 1, 0, d, Flat(0))],
            [At("Tamriel", 0, 0, d, Flat(0))], Lod, Sea);
        Assert.Equal(1, r.Cells);
        Assert.Equal(0, r.Skipped);
        Assert.Equal(0, r.Rays);   // both sides show every block, so no ray is worth walking
    }

    [Fact]
    public void A_cell_without_max_height_data_is_skipped()
    {
        var r = FalseHideTest.Compute([At("Tamriel", 0, 0, ShowAll(), null)], [At("Tamriel", 0, 0, ShowAll(), null)], Lod, Sea);
        Assert.Equal(0, r.Cells);
        Assert.Equal(1, r.Skipped);
        Assert.Equal(0, r.Reached);
    }

    [Fact]
    public void A_worldspace_without_lod_settings_is_reported_and_skipped()
    {
        var r = FalseHideTest.Compute([At("Tamriel", 10, 10, ShowAll(), Flat(0))], [At("Tamriel", 10, 10, ShowAll(), Flat(0))],
            new Dictionary<string, LodSettings>(), Sea);
        Assert.Equal(0, r.Cells);
        Assert.Equal(1, r.Skipped);
        Assert.Single(r.SkippedWorlds);
        Assert.Equal("Tamriel", r.SkippedWorlds[0]);
    }

    [Fact]
    public void The_rays_are_seeded_by_the_cell_so_two_runs_sample_the_same_ones()
    {
        var ours = ShowAll();
        ours.SetLeaf(3, 2, false);
        var a = FalseHideTest.Compute([At("Tamriel", 10, 10, ours, Flat(0))], [At("Tamriel", 10, 10, ShowAll(), Flat(0))], Lod, Sea);
        var b = FalseHideTest.Compute([At("Tamriel", 10, 10, ours, Flat(0))], [At("Tamriel", 10, 10, ShowAll(), Flat(0))], Lod, Sea);
        Assert.Equal(a.Rays, b.Rays);
        Assert.Equal(a.Reached, b.Reached);
        Assert.Equal(a.Ours, b.Ours);
        Assert.Single(a.Rows);
        Assert.Equal(a.Rows[0], b.Rows[0]);
    }

    [Fact]
    public void A_flat_cell_the_generator_shows_has_nothing_to_call_a_false_hide()
    {
        var grid = new OcclusionGrid(10, 10, 1, 1);
        grid.SetTerrain(10, 10, new float[33 * 33]);
        var cell = new OcclusionCalculator(grid, 0, 0).Compute(10, 10);   // the .lod origin, as Lod says
        Assert.True(cell.VisibleLeaves() > 0);   // the generator shows every block inside its radius; beyond it a hide is correct
        var r = FalseHideTest.Compute([At("Tamriel", 10, 10, cell, Flat(0))], [At("Tamriel", 10, 10, cell, Flat(0))], Lod, Sea);
        Assert.Equal(1, r.Cells);
        Assert.Equal(0, r.Rays);
        Assert.Equal(0, r.Reached);
    }
}
