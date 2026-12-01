using System.Numerics;
using AnvilLOD.Core.Occlusion;

namespace AnvilLOD.Core.Tests;

public sealed class OcclusionCalculatorTests
{
    private const int Origin = -24;   // south-west cell of the pretend .lod file: blocks of 4 cells start there

    /// <summary>41 x 41 cells (-20..20) of flat ground at <paramref name="ground"/>, plus an optional north-south ridge one cell wide at x = 0.</summary>
    private static OcclusionGrid World(float ground = 0f, float? ridge = null)
    {
        var g = new OcclusionGrid(-20, -20, 41, 41);
        for (int cx = -20; cx <= 20; cx++)
            for (int cy = -20; cy <= 20; cy++)
            {
                var v = new float[33 * 33];
                Array.Fill(v, cx == 0 && ridge is { } r ? r : ground);
                g.SetTerrain(cx, cy, v);
            }
        return g;
    }

    private static (int X, int Y) Block(int cellX, int cellY) => ((cellX - Origin) / 4, (cellY - Origin) / 4);

    [Fact]
    public void Open_ground_is_visible_everywhere_within_the_radius_and_hidden_beyond_it()
    {
        var calc = new OcclusionCalculator(World(), Origin, Origin, new OcclusionSettings(RadiusCells: 12));
        var t = calc.Compute(-10, 0);
        var near = Block(-6, 0); var far = Block(18, 0);
        Assert.True(t.GetLeaf(near.X, near.Y));
        Assert.False(t.GetLeaf(far.X, far.Y));                     // 28 cells away, radius 12
        var own = Block(-10, 0);
        Assert.True(t.GetLeaf(own.X, own.Y));
    }

    [Fact]
    public void A_tall_ridge_hides_what_is_behind_it_but_not_what_is_in_front()
    {
        var calc = new OcclusionCalculator(World(0f, 30000f), Origin, Origin, new OcclusionSettings(Clearance: 1536f));
        var t = calc.Compute(-12, 0);
        var front = Block(-8, 0); var behind = Block(10, 0);
        Assert.True(t.GetLeaf(front.X, front.Y));
        Assert.False(t.GetLeaf(behind.X, behind.Y));
        var ridge = Block(0, 0);
        Assert.True(t.GetLeaf(ridge.X, ridge.Y));                   // the ridge itself stands in the open
    }

    [Fact]
    public void A_low_ridge_hides_nothing_when_it_is_within_the_clearance_and_something_without_it()
    {
        var world = World(0f, 1000f);
        var safe = new OcclusionCalculator(world, Origin, Origin, new OcclusionSettings(Clearance: 1536f)).Compute(-12, 0);
        var strict = new OcclusionCalculator(world, Origin, Origin, new OcclusionSettings(Clearance: 0f)).Compute(-12, 0);
        var behind = Block(10, 0);
        Assert.True(safe.GetLeaf(behind.X, behind.Y));
        Assert.False(strict.GetLeaf(behind.X, behind.Y));
        Assert.True(strict.VisibleLeaves() < safe.VisibleLeaves());
    }

    [Fact]
    public void A_block_over_cells_with_no_height_data_is_never_hidden()
    {
        // The ridge hides everything east of it, but cells 21..24 have no landscape at all (open sea, land that is only LOD): nothing is known about
        // what stands there, so the block must stay visible. Treating them as sea level hid LOD-only mountains behind the map edge.
        var calc = new OcclusionCalculator(World(0f, 30000f), Origin, Origin, new OcclusionSettings(Clearance: 1536f));
        var t = calc.Compute(-12, 0);
        var known = Block(10, 0); var unknown = Block(22, 0);
        Assert.False(t.GetLeaf(known.X, known.Y));
        Assert.True(t.GetLeaf(unknown.X, unknown.Y));
    }

    [Fact]
    public void A_block_is_visible_when_a_big_object_it_owns_reaches_into_view()
    {
        // A mountain stands in the block of cells 4..7, behind the ridge, but its footprint reaches out to the west of the ridge. The block is
        // drawn or hidden as a whole, mesh included, so seeing the part of the mountain that is in the open must keep the block.
        var calc = new OcclusionCalculator(World(0f, 30000f), Origin, Origin, new OcclusionSettings(Clearance: 1536f));
        var b = Block(5, 0);
        Assert.False(calc.Compute(-12, 0).GetLeaf(b.X, b.Y));
        calc.AddOwnedTargets([(6.5f * 4096f, 0.5f * 4096f, 10f * 4096f, 90000f)]);
        Assert.True(calc.Compute(-12, 0).GetLeaf(b.X, b.Y));
    }

    [Fact]
    public void An_object_that_stays_inside_its_own_block_adds_nothing()
    {
        var calc = new OcclusionCalculator(World(0f, 30000f), Origin, Origin, new OcclusionSettings(Clearance: 1536f));
        var b = Block(5, 0);
        calc.AddOwnedTargets([(5.5f * 4096f, 0.5f * 4096f, 500f, 90000f)]);
        Assert.False(calc.Compute(-12, 0).GetLeaf(b.X, b.Y));
    }

    [Fact]
    public void Coarse_levels_are_written_visible_so_only_single_blocks_are_culled()
    {
        // 2026-11-30, in game: a zero at a coarse level switched off a whole patch of LOD at once (region-sized holes in the landscape, distant peaks
        // appearing late). The leaves carry all the culling now and every level above them is written visible, so the game can skip single 4-cell blocks
        // and never a whole patch.
        var t = new OcclusionCalculator(World(0f, 30000f), Origin, Origin, new OcclusionSettings(Clearance: 1536f)).Compute(-12, 3);
        for (int level = 1; level <= 6; level++)
        {
            int n = 64 >> level;
            for (int y = 0; y < n; y++)
                for (int x = 0; x < n; x++)
                    Assert.True(t.GetNode(level, x, y), $"level {level} node ({x},{y}) must be visible");
        }
        Assert.True(t.VisibleLeaves() < 4096);   // the leaves still cull
        Assert.Equal(3, t.Lead);
    }

    [Fact]
    public void A_run_of_tall_object_lod_hides_what_stands_behind_it_unless_objects_are_switched_off()
    {
        // A town wall, a rock arch or a dense stand of trees across the line of sight: the object LOD blocks the view, as it does in DynDOLOD's height
        // map. With ObjectsBlock off (the old, landscape-only rule) the same block is drawn.
        var world = World();
        for (int cy = -20; cy <= 20; cy++)
            for (int cx = -1; cx <= 1; cx++)
                world.RaiseTop(cx * 4096f, cy * 4096f, (cx + 1) * 4096f, (cy + 1) * 4096f, 4000f);
        var behind = Block(10, 0); var inFront = Block(-8, 0);
        var withObjects = new OcclusionCalculator(world, Origin, Origin, new OcclusionSettings(Clearance: 1536f, ObjectsBlock: true)).Compute(-12, 0);
        var landscapeOnly = new OcclusionCalculator(world, Origin, Origin, new OcclusionSettings(Clearance: 1536f, ObjectsBlock: false)).Compute(-12, 0);
        Assert.True(landscapeOnly.GetLeaf(behind.X, behind.Y));
        Assert.False(withObjects.GetLeaf(behind.X, behind.Y));
        Assert.True(withObjects.GetLeaf(inFront.X, inFront.Y));      // what stands in front is still drawn
        Assert.True(withObjects.VisibleLeaves() < landscapeOnly.VisibleLeaves());
    }

    [Fact]
    public void A_wall_hides_what_is_behind_it_on_a_diagonal_line_of_sight_with_no_safety_margin_at_all()
    {
        // The ray is interpolated and walked through the field, so the clearance is a margin for what a 128-unit grid cannot show and nothing else: with
        // no margin at all a 3000-unit wall still hides the block behind it, and in a flat world the same cell still sees that block.
        var world = World(0f, 3000f);
        var t = new OcclusionCalculator(world, Origin, Origin, new OcclusionSettings(Clearance: 0f)).Compute(-12, -2);
        var behind = Block(10, 2);
        Assert.False(t.GetLeaf(behind.X, behind.Y));
        var flat = new OcclusionCalculator(World(), Origin, Origin, new OcclusionSettings(Clearance: 0f)).Compute(-12, -2);
        Assert.True(flat.GetLeaf(behind.X, behind.Y));            // the same cell of a flat world sees it: the wall is what hides it
    }

    [Fact]
    public void A_wall_still_hides_when_the_observer_stands_next_to_something_tall()
    {
        // The observer's own cell holds something 4000 units tall (a roof, a tree crown, a tower) and a 3000-unit wall stands four cells east of it. With the
        // eye on top of the tall thing it looked over the wall and the block beyond stayed drawn - which is what left so few blocks hidden in the real map.
        // On the ground the wall is between them, as it is for the player.
        var world = World();
        world.RaiseTop(-12 * 4096f, -20 * 4096f, -11 * 4096f, 21 * 4096f, 4000f);    // the tall thing over the observer's own cell
        world.RaiseTop(-8 * 4096f, -20 * 4096f, -7 * 4096f, 21 * 4096f, 3000f);      // the wall, four cells east of it
        var behind = Block(10, 0);
        var t = new OcclusionCalculator(world, Origin, Origin, new OcclusionSettings(Clearance: 0f, ObjectsBlock: true)).Compute(-12, 0);
        Assert.False(t.GetLeaf(behind.X, behind.Y));
        var groundEye = new OcclusionCalculator(world, Origin, Origin, new OcclusionSettings(Clearance: 0f, EyeHeight: 0f, ObjectsBlock: true)).Compute(-12, 0);
        Assert.False(groundEye.GetLeaf(behind.X, behind.Y));
        var openGround = new OcclusionCalculator(World(), Origin, Origin, new OcclusionSettings(Clearance: 0f)).Compute(-12, 0);
        Assert.True(openGround.GetLeaf(behind.X, behind.Y));
    }

    [Fact]
    public void Only_cells_with_data_are_computed()
    {
        var calc = new OcclusionCalculator(World(), Origin, Origin);
        var all = calc.ComputeMany([(0, 0), (5, 5), (100, 100), (-30, 0)]);
        Assert.Equal(2, all.Count);
        Assert.True(all.ContainsKey((0, 0)));
    }

    [Fact]
    public void Max_height_data_is_a_base_and_steps_of_128_rounded_up()
    {
        var g = World(5000f);
        g.RaiseTop(0, 0, 100, 100, 6000f);                          // an object on the first sample of cell (0, 0)
        var (offset, steps) = OcclusionCalculator.BuildMaxHeight(g, 0, 0);
        Assert.Equal(4992f, offset);                                // 39 * 128, the multiple of 128 at or below 5000
        Assert.Equal(1, steps[31 * 32 + 31]);                       // ground at 5000: (5000 - 4992) / 128 rounds up to 1
        Assert.Equal(1, steps[0]);                                  // the object is NOT in the MHDT (landscape only, like vanilla and xLODGen)
        Assert.Equal(1024, steps.Length);
    }

    [Fact]
    public void The_height_grid_checks_its_input()
    {
        var g = new OcclusionGrid(0, 0, 2, 2);
        Assert.Throws<ArgumentException>(() => g.SetTerrain(0, 0, new float[10]));
        Assert.False(g.HasData(0, 0));
        g.SetTerrain(0, 0, new float[33 * 33]);
        Assert.True(g.HasData(0, 0));
        Assert.False(g.HasData(1, 1));
    }

    /// <summary>A mesh standing at <paramref name="x"/>, <paramref name="y"/> as two triangles at <paramref name="top"/>, spanning half-width/half-depth.</summary>
    private static void MeshTop(OcclusionGrid g, float x, float y, float halfX, float halfY, float top)
    {
        g.RasterizeTriangle(new Vector3(x - halfX, y - halfY, top), new Vector3(x + halfX, y - halfY, top), new Vector3(x + halfX, y + halfY, top));
        g.RasterizeTriangle(new Vector3(x - halfX, y - halfY, top), new Vector3(x + halfX, y + halfY, top), new Vector3(x - halfX, y + halfY, top));
    }

    [Fact]
    public void A_vertical_face_is_covered_although_its_projection_has_no_area()
    {
        // A wall's projection onto the ground is a line: with a strict rasterizer it would cover nothing, and with the footprint rule it would cover the
        // object's whole bounding box. Half a sample of reach gives it the samples it passes through and no more.
        var g = new OcclusionGrid(0, 0, 2, 2);
        g.RasterizeTriangle(new Vector3(100f, -1000f, 0f), new Vector3(100f, 1000f, 0f), new Vector3(100f, 1000f, 3000f));
        Assert.Equal(3000f, g.CoverAt(0, 4));          // sample centre 64 units from the wall: covered, at the wall's top
        Assert.Equal(OcclusionGrid.Unknown, g.CoverAt(1, 4));   // one sample east (centre 192): not covered
        Assert.Equal(OcclusionGrid.Unknown, g.CoverAt(0, 20));  // north of the wall's end
    }

    [Fact]
    public void Mesh_cover_hides_only_under_the_mesh_where_the_footprint_hides_under_the_bounding_box()
    {
        // The P3 difference, in one scan: a tall thin tower stands at the origin. Its own geometry (a 512-unit top) is not on the line of sight from
        // this cell to the block to the south-east, but the 5-cell radius that stands for it as a footprint is - and that rectangle is what put
        // region-sized holes in the landscape on 2026-11-30.
        var byMesh = World();
        MeshTop(byMesh, 0f, 0f, 512f, 4096f, 6000f);                          // the mesh itself: half a cell wide, one cell deep
        var byFootprint = World();
        byFootprint.RaiseTop(-12 * 4096f, -12 * 4096f, 12 * 4096f, 12 * 4096f, 6000f);   // the bounding radius that stood for it
        var behind = Block(10, 8);                                             // the line of sight passes 8 cells north of the tower
        var mesh = new OcclusionCalculator(byMesh, Origin, Origin, new OcclusionSettings(Clearance: 0f, MeshCover: true)).Compute(-12, 8);
        var footprint = new OcclusionCalculator(byFootprint, Origin, Origin, new OcclusionSettings(Clearance: 0f, ObjectsBlock: true)).Compute(-12, 8);
        Assert.True(mesh.GetLeaf(behind.X, behind.Y));
        Assert.False(footprint.GetLeaf(behind.X, behind.Y));
    }

    [Fact]
    public void Mesh_cover_never_reaches_the_max_height_map()
    {
        // MHDT stays bare landscape (2026-11-16: object tops made real buildings vanish in loaded cells). Cover is an occluder only.
        var g = World(5000f);
        MeshTop(g, 0f, 0f, 64f, 64f, 9000f);
        var (offset, steps) = OcclusionCalculator.BuildMaxHeight(g, 0, 0);
        Assert.Equal(4992f, offset);
        Assert.Equal(1, steps[0]);
    }
}
