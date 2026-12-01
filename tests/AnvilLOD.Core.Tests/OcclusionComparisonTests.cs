namespace AnvilLOD.Core.Tests;

using AnvilLOD.Core.Occlusion;

/// <summary>
/// The comparison is what the DynDOLOD leaf diff is read from, so its counts are pinned: a cell only one side writes is never compared,
/// and a mean is over the cells both plugins write (a cell only one of them covers says nothing about the other).
/// </summary>
public class OcclusionComparisonTests
{
    private static TvdtData Leaves(params (int X, int Y)[] leaves)
    {
        var d = new TvdtData();
        foreach (var (x, y) in leaves) d.SetLeaf(x, y, true);
        return d;
    }

    private static OccludedCell At(string world, int x, int y, TvdtData data) => new(world, x, y, data);

    [Fact]
    public void A_TVDT_has_4096_leaves_and_one_root()
    {
        Assert.Equal(4096, OcclusionComparison.Nodes(0));
        Assert.Equal(1, OcclusionComparison.Nodes(6));
        Assert.Equal(7, OcclusionComparison.Levels);
    }

    [Fact]
    public void The_visible_nodes_are_counted_at_every_level()
    {
        var d = Leaves((0, 0), (1, 2));
        d.SetNode(1, 0, 0, true);
        var counts = OcclusionComparison.Counts(d);
        Assert.Equal(2, counts[0]);
        Assert.Equal(1, counts[1]);
        Assert.Equal(0, counts[6]);
    }

    [Fact]
    public void A_cell_only_one_plugin_writes_is_counted_on_that_side_and_not_compared()
    {
        var r = OcclusionComparison.Compute(
            [At("Tamriel", 1, 1, Leaves((0, 0))), At("Tamriel", 2, 2, Leaves((0, 0)))],
            [At("Tamriel", 1, 1, Leaves((0, 0))), At("Tamriel", 3, 3, Leaves((0, 0)))]);
        Assert.Equal(2, r.OursCells);
        Assert.Equal(2, r.TheirsCells);
        Assert.Equal(1, r.Shared);
        Assert.Equal(1, r.OursOnly);
        Assert.Equal(1, r.TheirsOnly);
        Assert.Single(r.OursOnlyCells);
        Assert.Equal("only ours", r.OursOnlyCells[0].Verdict);
        Assert.Equal("only theirs", r.TheirsOnlyCells[0].Verdict);
    }

    [Fact]
    public void The_same_grid_position_in_another_worldspace_is_another_cell()
    {
        var r = OcclusionComparison.Compute([At("Tamriel", 1, 1, Leaves((0, 0)))], [At("Solstheim", 1, 1, Leaves((0, 0)))]);
        Assert.Equal(0, r.Shared);
        Assert.Equal(1, r.OursOnly);
        Assert.Equal(1, r.TheirsOnly);
        Assert.Equal(2, r.Worlds.Count);
    }

    [Fact]
    public void The_mean_visible_leaves_are_over_the_cells_both_plugins_write()
    {
        var r = OcclusionComparison.Compute(
            [At("Tamriel", 0, 0, Leaves((0, 0), (0, 1))), At("Tamriel", 1, 0, Leaves((0, 0), (0, 1), (0, 2))), At("Tamriel", 2, 0, Leaves())],
            [At("Tamriel", 0, 0, Leaves((0, 0))), At("Tamriel", 1, 0, Leaves((0, 0)))]);
        Assert.Equal(2, r.Shared);
        Assert.Equal(2.5, r.OursLeavesPerCell);
        Assert.Equal(1.0, r.TheirsLeavesPerCell);
        Assert.Equal(0, r.OursHidesMore);
        Assert.Equal(2, r.TheirsHidesMore);
        Assert.Equal(0, r.SameLeaves);
        Assert.Equal(5, r.OursVisible);
        Assert.Equal(2, r.TheirsVisible);
    }

    [Fact]
    public void The_hidden_share_is_the_hidden_leaves_over_all_4096()
    {
        var d = new TvdtData();
        for (int x = 0; x < 64; x++) d.SetLeaf(x, 0, true);
        var r = OcclusionComparison.Compute([At("Tamriel", 0, 0, d)], [At("Tamriel", 0, 0, new TvdtData())]);
        Assert.Equal(1 - 64.0 / 4096, r.OursHidden, 6);
        Assert.Equal(1.0, r.TheirsHidden, 6);
    }

    [Fact]
    public void Each_level_is_averaged_over_the_cells_both_plugins_write()
    {
        var ours = Leaves((0, 0));
        ours.SetNode(1, 0, 0, true);
        var theirs = Leaves((0, 0));
        var r = OcclusionComparison.Compute(
            [At("Tamriel", 0, 0, ours), At("Tamriel", 1, 0, ours)],
            [At("Tamriel", 0, 0, theirs), At("Tamriel", 1, 0, theirs)]);
        var level0 = r.Levels[0];
        var level1 = r.Levels[1];
        Assert.Equal(4096, level0.Nodes);
        Assert.Equal(1.0, level0.Ours);
        Assert.Equal(1.0, level1.Ours);
        Assert.Equal(0.0, level1.Theirs);
        Assert.Equal(1024, level1.Nodes);
    }

    [Fact]
    public void The_lead_bits_are_counted_per_side_on_every_cell_it_writes()
    {
        TvdtData Lead(int value) => new() { Lead = value };
        var r = OcclusionComparison.Compute(
            [At("Tamriel", 0, 0, Lead(3)), At("Tamriel", 1, 0, Lead(3)), At("Tamriel", 2, 0, Lead(0b111111))],
            [At("Tamriel", 0, 0, Lead(3)), At("Tamriel", 3, 0, Lead(0b1111))]);
        Assert.Equal(2, r.Leads.Single(l => l.Lead == 3).Ours);
        Assert.Equal(1, r.Leads.Single(l => l.Lead == 3).Theirs);
        Assert.Equal(1, r.Leads.Single(l => l.Lead == 0b111111).Ours);
        Assert.Equal(1, r.Leads.Single(l => l.Lead == 0b1111).Theirs);
        Assert.Equal(3, r.Leads.Sum(l => l.Ours));
        Assert.Equal(2, r.Leads.Sum(l => l.Theirs));
    }

    [Fact]
    public void A_worldspace_reports_its_own_cells_and_means()
    {
        var r = OcclusionComparison.Compute(
            [At("Tamriel", 0, 0, Leaves((0, 0), (0, 1))), At("Tamriel", 1, 0, Leaves()), At("Solstheim", 0, 0, Leaves((0, 0)))],
            [At("Tamriel", 0, 0, Leaves((0, 0))), At("Solstheim", 0, 0, Leaves((0, 0)))]);
        var tamriel = r.Worlds.Single(w => w.Worldspace == "Tamriel");
        var solstheim = r.Worlds.Single(w => w.Worldspace == "Solstheim");
        Assert.Equal(1, tamriel.Shared);
        Assert.Equal(1, tamriel.OursOnly);
        Assert.Equal(2.0, tamriel.OursLeaves);
        Assert.Equal(1, solstheim.Shared);
        Assert.Equal(0, solstheim.OursOnly);
    }
}
