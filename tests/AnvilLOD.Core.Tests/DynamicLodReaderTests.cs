using System.Numerics;
using AnvilLOD.Core.Lod;
using AnvilLOD.Core.Pipeline;
using AnvilLOD.Core.World;
using AnvilLOD.Plugins;

namespace AnvilLOD.Core.Tests;

public class DynamicLodReaderTests
{
    private static LodReference Ref(string id, string mesh, Vector3 position, float scale) =>
        new($"0:{id}", id, "", "Tamriel", "x.esp", position, Vector3.Zero, scale,
            new LodMeshSet(mesh, null, null, null), LodReferenceFlags.None);

    [Fact]
    public void Reads_back_what_the_writer_wrote()
    {
        var dir = Directory.CreateTempSubdirectory("anvil-dyn-read-").FullName;
        try
        {
            var refs = new[]
            {
                new DynamicLodReference(Ref("a", @"meshes\dyndolod\lod\water\water1024_dyndolod_lod.nif", new Vector3(4096, 8192, -14000f), 0.41f),
                    "Skyrim.esm", 1, "Skyrim.esm", 0x3C, Grid: DynamicGrid.Near),
                new DynamicLodReference(Ref("b", @"meshes\effects\fxrapids.nif", new Vector3(10, 20, 30), 1f),
                    "Skyrim.esm", 2, "Skyrim.esm", 0x3B),
            };
            Assert.Equal(2, DynamicLodWriter.Write(dir, refs));

            var entries = DynamicLodReader.Read(Path.Combine(dir, "SKSE", "Plugins", "AnvilLOD", "AnvilLOD.dyn"));
            Assert.Equal(2, entries.Count);
            var grid = Assert.Single(entries, e => e.IsGridObject);
            Assert.Equal("Skyrim.esm", grid.WorldspacePlugin);
            Assert.Equal(0x3Cu, grid.WorldspaceLocalId);
            Assert.Equal(@"dyndolod\lod\water\water1024_dyndolod_lod.nif", grid.Mesh, ignoreCase: true);
            Assert.Equal(4096f, grid.Position.X);
            Assert.Equal(-14000f, grid.Position.Z);
            Assert.Equal(0.41f, grid.Scale, 3);
            Assert.True((grid.Flags & 8u) != 0);                     // near grid
            Assert.False(Assert.Single(entries, e => !e.IsGridObject).IsGridObject);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void A_foreign_file_is_refused()
    {
        var dir = Directory.CreateTempSubdirectory("anvil-dyn-bad-").FullName;
        try
        {
            var path = Path.Combine(dir, "AnvilLOD.dyn");
            File.WriteAllBytes(path, "NOPEnothing here"u8.ToArray());
            Assert.Throws<InvalidDataException>(() => DynamicLodReader.Read(path));
        }
        finally { Directory.Delete(dir, true); }
    }
}
