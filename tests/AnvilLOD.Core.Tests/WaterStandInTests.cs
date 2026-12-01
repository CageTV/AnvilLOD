using System.Numerics;
using System.Text;
using AnvilLOD.Core.Lod;
using AnvilLOD.Core.World;
using AnvilLOD.Core.Pipeline;
using AnvilLOD.Meshes;
using AnvilLOD.Meshes.Authoring;
using AnvilLOD.Meshes.Nif;
using AnvilLOD.Plugins;

namespace AnvilLOD.Core.Tests;

public class WaterStandInTests
{
    [Theory]
    [InlineData(@"dyndolod\lod\water\tundrastreamstraight01watera_dyndolod_lod.nif", true)]
    [InlineData(@"water\tundrapond01.nif", true)]
    [InlineData(@"effects\fxcreekflatlarge.nif", false)]                        // an effect mesh with no "water" in its name
    [InlineData(@"dyndolod\lod\water\mineralpoolbigwater01_dyndolod_lod.nif", true)]
    [InlineData(@"dyndolod\lod\water\water1024_dyndolod_lod.nif", true)]      // the Water1024Creek / River plane family
    [InlineData(@"dyndolod\lod\water\water2048x1024_dyndolod_lod.nif", true)]
    [InlineData(@"effects\fxrapids.nif", false)]                                // not a water-named mesh
    [InlineData(@"dyndolod\lod\effects\fxwaterfallbodytall_dyndolod_lod.nif", false)]
    [InlineData(@"clutter\waterwheel01.nif", false)]
    public void Filter_picks_the_water_planes(string mesh, bool expected)
        => Assert.Equal(expected, WaterStandIns.DefaultFilter(mesh));

    [Theory]
    [InlineData(@"dyndolod\lod\water\water1024_dyndolod_lod.nif", true)]
    [InlineData(@"dyndolod\lod\water\water2048_dyndolod_lod.nif", true)]
    [InlineData(@"dyndolod\lod\water\water2048x1024_dyndolod_lod.nif", true)]
    [InlineData(@"dyndolod\lod\water\2fmwater1024_dyndolod_lod.nif", true)]
    [InlineData(@"dyndolod\lod\water\tundrastreamstraight01watera_dyndolod_lod.nif", false)]
    [InlineData(@"dyndolod\lod\water\tundrastreambend01waterb_dyndolod_lod.nif", false)]
    [InlineData(@"dyndolod\lod\water\apocontrolring01water.nif", false)]
    public void Only_the_square_sheet_family_is_a_flat_pond(string mesh, bool expected)
        => Assert.Equal(expected, WaterStandIns.IsFlatPond(mesh));

    /// <summary>One cell whose own water is at -11376 (the Solitude coast cells' height) and one at the default -14000.</summary>
    private static TerrainHeights Water()
    {
        var t = new TerrainHeights();
        t.SetWater("Tamriel", -29, 16, -11376f);
        t.SetWater("Tamriel", 0, 0, -14000f);
        return t;
    }

    private static Vector3 InCell(int cellX, int cellY, float z) =>
        new(cellX * 4096f + 2048f, cellY * 4096f + 2048f, z);

    /// <summary>
    /// The rule the 0.2.91 output asked for: a flat pond sheet that sits on (or a lip above) the water its own cell draws is not drawn again.
    /// Heights here are the real ones measured in the Solitude cells and the pool that must stay.
    /// </summary>
    [Theory]
    [InlineData(@"dyndolod\lod\water\water1024_dyndolod_lod.nif", -11376f, 1f, true)]    // exactly the cell's water: hidden under it anyway
    [InlineData(@"dyndolod\lod\water\water1024_dyndolod_lod.nif", -10832f, 1f, true)]    // 544 above it: the Solitude shelf
    [InlineData(@"dyndolod\lod\water\water1024_dyndolod_lod.nif", -10676f, 1f, true)]    // 700 above it: the last lip
    [InlineData(@"dyndolod\lod\water\water1024_dyndolod_lod.nif", -10638f, 1f, false)]   // 738 above it: the nearest real pool on a shelf
    [InlineData(@"dyndolod\lod\water\water1024_dyndolod_lod.nif", -11440f, 1f, true)]    // 64 below it: the same surface
    [InlineData(@"dyndolod\lod\water\water1024_dyndolod_lod.nif", -11480f, 1f, false)]   // 104 below it: a deeper pool, kept
    [InlineData(@"dyndolod\lod\water\water2048_dyndolod_lod.nif", -10832f, 1f, true)]    // same rule for the 2048 sheet
    [InlineData(@"dyndolod\lod\water\tundrastreamstraight01watera_dyndolod_lod.nif", -10832f, 1f, false)]   // a stream above the lake stays
    [InlineData(@"dyndolod\lod\water\water1024_dyndolod_lod.nif", -11376f, 10f, false)]  // 10,240 units: it spans its neighbours too
    [InlineData(@"dyndolod\lod\water\water2048_dyndolod_lod.nif", -11376f, 3f, false)]   // 6,144 units: same
    [InlineData(@"dyndolod\lod\water\water2048_dyndolod_lod.nif", -11376f, 2f, true)]    // 4,096 units: exactly one cell, still judged
    public void A_flat_pond_sheet_on_the_cells_own_water_is_not_drawn_again(string mesh, float z, float scale, bool expected)
        => Assert.Equal(expected, WaterStandIns.TerrainLodWaterCovers(mesh, "Tamriel", InCell(-29, 16, z), scale, Water()));

    [Fact]
    public void A_cell_that_draws_no_water_of_its_own_keeps_its_sheet()
        => Assert.False(WaterStandIns.TerrainLodWaterCovers(@"dyndolod\lod\water\water1024_dyndolod_lod.nif", "Tamriel",
            InCell(44, 44, -13184f), 1f, new TerrainHeights()));

    [Fact]
    public void A_sheet_far_above_the_worlds_default_sea_is_kept()
        // 816 above the -14000 default: the panels standing in for water the map never declares, above the sea, are not a lip.
        => Assert.False(WaterStandIns.TerrainLodWaterCovers(@"dyndolod\lod\water\water1024_dyndolod_lod.nif", "Tamriel",
            InCell(0, 0, -13184f), 1f, Water()));

    [Fact]
    public void Fake_water_matches_the_CS_Water_Mod_twin()
    {
        var m = NifGeometryReader.FakeWaterMaterial;
        Assert.Equal(0x8E400309u, m.ShaderFlags1);
        Assert.Equal(0x8020u, m.ShaderFlags2);
        Assert.True(m.HasAlpha);
        Assert.Equal((ushort)0x10ED, m.AlphaFlags);
        Assert.Equal(@"textures\anvillod\water\watertile_d.dds", m.Textures[0]);
        Assert.Equal(@"textures\anvillod\water\watertile_n.dds", m.Textures[1]);
        // 0x9E2E2F26 little-endian = R 26, G 2F, B 2E, A 9E: the stream twins' dark teal (2A3433, 69% opaque) made 10% darker and 10% more transparent
        Assert.Equal(0x9E, (int)(NifGeometryReader.FakeWaterColor >> 24));
    }

    [Fact]
    public void A_rivers_flow_direction_follows_the_channel_toward_the_lower_neighbouring_water()
    {
        var strip = new List<(float X0, float X1, float Y0, float Y1)>();
        for (int j = 0; j < 32; j++) strip.Add((1920f, 2176f, j * 128f, (j + 1) * 128f));   // a channel running north-south
        var cells = new Dictionary<(string Ws, int X, int Y), float> { [("Tamriel", 5, 5)] = -4000f, [("Tamriel", 5, 6)] = -4100f };
        var north = AnvilLOD.Plugins.WaterCopies.FlowDirection(null!, cells, "Tamriel", 5, 5, -4000f, strip);
        Assert.NotNull(north);
        Assert.True(north!.Value.Y > 0.95f && Math.Abs(north.Value.X) < 0.1f);          // the lower neighbour is to the north (+Y)
        var cells2 = new Dictionary<(string Ws, int X, int Y), float> { [("Tamriel", 5, 5)] = -4000f, [("Tamriel", 5, 4)] = -4100f };
        var south = AnvilLOD.Plugins.WaterCopies.FlowDirection(null!, cells2, "Tamriel", 5, 5, -4000f, strip);
        Assert.True(south!.Value.Y < -0.95f);                                           // ... or to the south
        var pond = new List<(float X0, float X1, float Y0, float Y1)> { (1000f, 3000f, 1000f, 1128f), (1000f, 3000f, 1128f, 1256f), (1000f, 3000f, 1256f, 1384f), (1000f, 3000f, 1384f, 3000f) };
        Assert.Null(AnvilLOD.Plugins.WaterCopies.FlowDirection(null!, cells, "Tamriel", 5, 5, -4000f, pond));   // roundish: no direction
    }

    [Fact]
    public void The_water_edge_follows_the_terrain_contour_instead_of_whole_squares()
    {
        // Terrain rising to the north-east: height (x + y - 20) * 8 at grid point (x, y); the water (height 0) fills x + y < 20.
        var terrain = new AnvilLOD.Core.World.TerrainHeights();
        var heights = new float[AnvilLOD.Core.World.TerrainHeights.Grid * AnvilLOD.Core.World.TerrainHeights.Grid];
        for (int y = 0; y < AnvilLOD.Core.World.TerrainHeights.Grid; y++)
            for (int x = 0; x < AnvilLOD.Core.World.TerrainHeights.Grid; x++)
                heights[y * AnvilLOD.Core.World.TerrainHeights.Grid + x] = (x + y - 20) * 8f;
        terrain.Set("Tamriel", 0, 0, heights);
        var template = new AnvilLOD.Meshes.LodMeshPart
        {
            Material = NifGeometryReader.FakeWaterMaterial, Positions = [], UVs = [], Normals = [], Tangents = [], Bitangents = [], Triangles = [],
        };
        var part = AnvilLOD.Plugins.WaterCopies.BuildCell(terrain, "Tamriel", 0, 0, 0f, template, 1f / 2048f, true, 0x80473A22u, 3f,
            new Dictionary<(string Ws, int X, int Y), float>(), out _, out _, out _, out _, out _);
        Assert.NotNull(part);
        float s = AnvilLOD.Core.World.TerrainHeights.Spacing;
        // no vertex sticks out past the contour x + y = 20 grid steps (whole squares would reach x + y = 21), and the contour is reached
        Assert.All(part!.Positions, p => Assert.True((p.X + p.Y) / s <= 20.001f));
        Assert.Contains(part.Positions, p => (p.X + p.Y) / s > 19.99f);
    }

    /// <summary>A minimal xLODGen-shaped terrain quad: one unshaded (water) chunk over the given quad-local rectangle.</summary>
    private static byte[] TerrainQuad(float x0, float x1, float y0, float y1, float z)
    {
        var body = new List<byte>();
        void U32(uint v) => body.AddRange(BitConverter.GetBytes(v));
        void I32(int v) => body.AddRange(BitConverter.GetBytes(v));
        void F32(float v) => body.AddRange(BitConverter.GetBytes(v));
        void U16(ushort v) => body.AddRange(BitConverter.GetBytes(v));
        U32(0); U32(0); I32(-1); U32(0);                                          // name, extra data refs, controller, flags
        F32(0); F32(0); F32(0);                                                   // translation
        F32(1); F32(0); F32(0); F32(0); F32(1); F32(0); F32(0); F32(0); F32(1);   // rotation
        F32(1);                                                                   // scale
        I32(-1);                                                                  // collision
        F32(0); F32(0); F32(0); F32(0);                                           // bounding sphere
        I32(-1); I32(-1); I32(-1);                                                // skin, shader (none = water), alpha
        body.AddRange(BitConverter.GetBytes(5ul));                                // 20-byte vertices: position + uv
        U16(2); U16(4);                                                           // 2 triangles, 4 vertices
        U32(4 * 20 + 2 * 3 * 2);
        foreach (var (x, y) in new[] { (x0, y0), (x1, y0), (x1, y1), (x0, y1) }) { F32(x); F32(y); F32(z); F32(0); F32(0); }
        foreach (var i in new ushort[] { 0, 1, 2, 0, 2, 3 }) U16(i);

        var f = new List<byte>();
        void B32(uint v) => f.AddRange(BitConverter.GetBytes(v));
        f.AddRange(System.Text.Encoding.ASCII.GetBytes("Gamebryo File Format, Version 20.2.0.7\n"));
        B32(0x14020007); f.Add(1); B32(12); B32(1); B32(100);                     // version, endian, user 12, 1 block, BS 100
        for (int i = 0; i < 3; i++) { f.Add((byte)1); f.Add((byte)0); }            // author, process script, export script
        var type = System.Text.Encoding.ASCII.GetBytes("BSTriShape");
        f.AddRange(BitConverter.GetBytes((ushort)1));
        B32((uint)type.Length); f.AddRange(type);
        f.AddRange(BitConverter.GetBytes((ushort)0));                             // block 0 is the shape
        B32((uint)body.Count);                                                    // its size
        B32(1); B32(1); B32(0);                                                   // one string, max length 1, empty
        B32(0);                                                                   // no groups
        f.AddRange(body);
        B32(1); f.AddRange(BitConverter.GetBytes(0));                             // one root
        return f.ToArray();
    }

    [Fact]
    public void A_quad_that_draws_water_over_the_cell_lets_the_sheet_go()
        => Assert.True(WaterStandIns.TerrainLodWaterCovers(@"dyndolod\lod\water\water1024_dyndolod_lod.nif", "Tamriel",
            InCell(0, 0, -13562f), 1f, Water(), new TerrainLodWater(Quads((4, -14000f), (8, -14000f), (16, -14000f), (32, -14000f)))));

    [Fact]
    public void A_quad_with_no_water_chunk_keeps_the_sheet()
        // Tamriel -13,-17 on the 2026-12-01 list: an XCLW its quad never draws, so the sheets there are the only water at distance.
        => Assert.False(WaterStandIns.TerrainLodWaterCovers(@"dyndolod\lod\water\water1024_dyndolod_lod.nif", "Tamriel",
            InCell(0, 0, -13562f), 1f, Water(), new TerrainLodWater(new MemoryAssets(new()))));

    [Fact]
    public void A_water_chunk_at_another_height_keeps_the_sheet()
        => Assert.False(WaterStandIns.TerrainLodWaterCovers(@"dyndolod\lod\water\water1024_dyndolod_lod.nif", "Tamriel",
            InCell(0, 0, -13562f), 1f, Water(), new TerrainLodWater(Quads((4, -13000f), (8, -13000f), (16, -13000f), (32, -13000f)))));

    [Fact]
    public void A_water_chunk_that_misses_part_of_the_cell_keeps_the_sheet()
        => Assert.False(WaterStandIns.TerrainLodWaterCovers(@"dyndolod\lod\water\water1024_dyndolod_lod.nif", "Tamriel",
            InCell(0, 0, -13562f), 1f, Water(), new TerrainLodWater(new MemoryAssets(new()
            {
                [@"meshes\terrain\tamriel\tamriel.4.0.0.btr"] = TerrainQuad(0, 4096, 0, 2048, -14000f),
                [@"meshes\terrain\tamriel\tamriel.8.0.0.btr"] = TerrainQuad(0, 32768, 0, 32768, -14000f),
                [@"meshes\terrain\tamriel\tamriel.16.0.0.btr"] = TerrainQuad(0, 65536, 0, 65536, -14000f),
                [@"meshes\terrain\tamriel\tamriel.32.0.0.btr"] = TerrainQuad(0, 131072, 0, 131072, -14000f),
            }))));

    [Fact]
    public void A_coarse_level_that_draws_another_height_keeps_the_sheet()
        // LOD4 draws the pond, but LOD8 - the level a dropped panel would pop back in at mid distance - draws water elsewhere.
        => Assert.False(WaterStandIns.TerrainLodWaterCovers(@"dyndolod\lod\water\water1024_dyndolod_lod.nif", "Tamriel",
            InCell(0, 0, -13562f), 1f, Water(), new TerrainLodWater(Quads((4, -14000f), (8, -13000f), (16, -14000f), (32, -14000f)))));

    [Fact]
    public void A_coarse_quad_that_draws_the_water_only_beside_the_cell_keeps_the_sheet()
        // LOD8 merges many cells into one water chunk; here the chunk starts at this cell's edge, so the cell itself has none.
        => Assert.False(WaterStandIns.TerrainLodWaterCovers(@"dyndolod\lod\water\water1024_dyndolod_lod.nif", "Tamriel",
            InCell(0, 0, -13562f), 1f, Water(), new TerrainLodWater(new MemoryAssets(new()
            {
                [@"meshes\terrain\tamriel\tamriel.4.0.0.btr"] = TerrainQuad(0, 16384, 0, 16384, -14000f),
                [@"meshes\terrain\tamriel\tamriel.8.0.0.btr"] = TerrainQuad(4096, 32768, 0, 32768, -14000f),
                [@"meshes\terrain\tamriel\tamriel.16.0.0.btr"] = TerrainQuad(0, 65536, 0, 65536, -14000f),
                [@"meshes\terrain\tamriel\tamriel.32.0.0.btr"] = TerrainQuad(0, 131072, 0, 131072, -14000f),
            }))));

    [Fact]
    public void A_missing_quad_is_reported_so_the_log_can_say_the_rule_went_quiet()
    {
        var cover = WaterStandIns.TerrainLodWaterCoverage(@"dyndolod\lod\water\water1024_dyndolod_lod.nif", "Tamriel",
            InCell(0, 0, -13562f), 1f, Water(), new TerrainLodWater(new MemoryAssets(new())));
        Assert.False(cover.Covered);
        Assert.Equal(@"meshes\terrain\tamriel\tamriel.4.0.0.btr", cover.MissingQuad);
    }

    /// <summary>The terrain LOD quads a cell at 0,0 is drawn from, each at one height.</summary>
    private static MemoryAssets Quads(params (int Level, float Z)[] levels)
    {
        var files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var (level, z) in levels)
            files[$@"meshes\terrain\tamriel\tamriel.{level}.0.0.btr"] = TerrainQuad(0, level * 4096, 0, level * 4096, z);
        return new MemoryAssets(files);
    }

    private sealed class MemoryAssets(Dictionary<string, byte[]> files) : IAssetSource
    {
        public bool Exists(string p) => files.ContainsKey(p);
        public bool TryOpen(string p, out Stream s)
        {
            if (files.TryGetValue(p, out var b)) { s = new MemoryStream(b); return true; }
            s = Stream.Null; return false;
        }
        public string? Fingerprint(string p) => files.TryGetValue(p, out var b) ? b.Length.ToString() : null;
    }

    private static LodMeshPart LitPart() => new()
    {
        Material = NifGeometryReader.FakeWaterMaterial,
        Positions = [new(0, 0, 0), new(100, 0, 0), new(0, 100, 0)],
        UVs = [new(0, 0), new(1, 0), new(0, 1)],
        Normals = [Vector3.UnitZ, Vector3.UnitZ, Vector3.UnitZ],
        Tangents = [Vector3.UnitX, Vector3.UnitX, Vector3.UnitX],
        Bitangents = [Vector3.UnitY, Vector3.UnitY, Vector3.UnitY],
        Colors = [0xFFFFFFFFu, 0xFFFFFFFFu, 0xFFFFFFFFu],
        Triangles = [0, 1, 2],
    };

    [Fact]
    public void A_mesh_without_a_water_shader_gets_no_stand_in()
    {
        var nif = LodNifWriter.Write("streamlit", [LitPart()]);
        var assets = new MemoryAssets(new(StringComparer.OrdinalIgnoreCase) { [@"meshes\water\streamlit.nif"] = nif });
        var dir = Directory.CreateTempSubdirectory("anvil-water-").FullName;
        try
        {
            var r = WaterStandIns.Build([@"water\streamlit.nif", @"water\missing_stream.nif", @"effects\fxwaterfalltall.nif"], assets, dir);
            Assert.Equal(0, r.Converted);
            Assert.Equal(1, r.NoWaterShader);      // the lit one is read fine and left alone
            Assert.Equal(1, r.Unreadable);         // the missing one; the waterfall is filtered out before it is looked at
            Assert.Empty(r.Map);
            Assert.False(Directory.Exists(Path.Combine(dir, "meshes", "anvillod")));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Mesh_map_replaces_paths_in_the_dyn_file()
    {
        LodReference Ref(string id, string mesh) => new($"0:{id}", id, "", "Tamriel", "x.esp", Vector3.Zero, Vector3.Zero, 1f,
            new LodMeshSet(mesh, null, null, null), LodReferenceFlags.None);
        var refs = new[]
        {
            new DynamicLodReference(Ref("a", @"meshes\dyndolod\lod\water\tundrastreamstraight01watera_dyndolod_lod.nif"), "Skyrim.esm", 1, "Skyrim.esm", 0x3C, Grid: DynamicGrid.Near),
            new DynamicLodReference(Ref("b", @"meshes\effects\fxrapids.nif"), "Skyrim.esm", 2, "Skyrim.esm", 0x3C, Grid: DynamicGrid.Near),
        };
        var dir = Directory.CreateTempSubdirectory("anvil-dyn-").FullName;
        try
        {
            var map = new Dictionary<string, string> { [@"dyndolod\lod\water\tundrastreamstraight01watera_dyndolod_lod.nif"] = @"anvillod\water\x_123456.nif" };
            Assert.Equal(2, DynamicLodWriter.Write(dir, refs, map));
            var text = Encoding.UTF8.GetString(File.ReadAllBytes(Path.Combine(dir, "SKSE", "Plugins", "AnvilLOD", "AnvilLOD.dyn")));
            Assert.Contains(@"anvillod\water\x_123456.nif", text);
            Assert.DoesNotContain("tundrastreamstraight01watera", text);
            Assert.Contains(@"effects\fxrapids.nif", text); // unmapped meshes are untouched
        }
        finally { Directory.Delete(dir, true); }
    }
}
