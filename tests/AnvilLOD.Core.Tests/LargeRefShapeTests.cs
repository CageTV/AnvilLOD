using System.Numerics;
using System.Text;
using AnvilLOD.Core.Pipeline;
using AnvilLOD.Core.World;
using AnvilLOD.Meshes;
using AnvilLOD.Meshes.Nif;
using AnvilLOD.Plugins;

namespace AnvilLOD.Core.Tests;

public class LargeRefShapeTests
{
    private static readonly LodMesh Mesh = new()
    {
        Path = "m",
        Parts =
        [
            new LodMeshPart
            {
                Material = new LodMaterial(["textures\\a.dds", "", "", "", "", "", "", "", ""], 0x80000300, 0x5, 3, false, 0, 0, Vector3.Zero, 1f),
                Positions = [Vector3.Zero, new(100, 0, 0), new(0, 100, 0)],
                UVs = [Vector2.Zero, Vector2.UnitX, Vector2.UnitY],
                Normals = [Vector3.UnitZ, Vector3.UnitZ, Vector3.UnitZ],
                Tangents = [Vector3.UnitX, Vector3.UnitX, Vector3.UnitX],
                Bitangents = [Vector3.UnitY, Vector3.UnitY, Vector3.UnitY],
                Triangles = [0, 1, 2],
            },
        ],
    };

    private static LodReference R(string key, LodReferenceFlags flags) => new(key + ":A.esm", "2:A.esm", null, "T", "A.esm",
        new Vector3(10, 10, 0), Vector3.Zero, 1f, new LodMeshSet("m", "m", null, null), flags);

    private static BtoBuilder.Result Build(LodLevel level, params LodReferenceFlags[] flags) =>
        BtoBuilder.Build(new QuadKey("T", level, 0, 0), flags.Select((f, i) => R(i.ToString(), f)).ToList(), _ => Mesh);

    [Fact]
    public void A_large_reference_gets_its_own_marked_shape_at_LOD4()
    {
        var res = Build(LodLevel.Lod4, LodReferenceFlags.None, LodReferenceFlags.LargeReference);
        var text = Encoding.Latin1.GetString(res.Bytes);
        Assert.Equal(2, res.Shapes);
        Assert.Contains("obj-LargeRef", text);
        Assert.Contains("DOLRED", text);
        Assert.Contains("BSDistantObjectLargeRefExtraData", text);
        Assert.Equal(2, NifGeometryReader.Read("out", res.Bytes).Parts.Count);
    }

    [Theory]
    [InlineData(LodLevel.Lod4, LodReferenceFlags.None)]
    [InlineData(LodLevel.Lod8, LodReferenceFlags.LargeReference)]   // the large reference grid only ever covers LOD4 blocks
    public void Everything_else_stays_unmarked(LodLevel level, LodReferenceFlags flags)
    {
        var res = Build(level, LodReferenceFlags.None, flags);
        Assert.Equal(1, res.Shapes);
        Assert.DoesNotContain("LargeRef", Encoding.Latin1.GetString(res.Bytes));
    }

    [Theory]
    [InlineData(null, null, false)]
    [InlineData("old dll", null, false)]
    [InlineData("..bEnableLargeRefFix..", null, true)]
    [InlineData("..bEnableLargeRefFix..", "[General]\r\n; bEnableLargeRefFix\r\nbEnableLargeRefFix = 1\r\n", true)]
    [InlineData("..bEnableLargeRefFix..", "[General]\r\nbEnableLargeRefFix = 0\r\n", false)]
    public void Overridden_references_count_only_with_the_fix_on(string? dll, string? ini, bool expected) =>
        Assert.Equal(expected, LargeReferenceIndex.FixKeepsOverridden(new Files(dll, ini)));

    private sealed class Files(string? dll, string? ini) : IAssetSource
    {
        private string? Of(string p) => p.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ? dll : ini;
        public bool Exists(string p) => Of(p) is not null;
        public string? Fingerprint(string p) => Of(p);
        public bool TryOpen(string p, out Stream s)
        {
            s = new MemoryStream(Encoding.Latin1.GetBytes(Of(p) ?? ""));
            return Of(p) is not null;
        }
    }
}
