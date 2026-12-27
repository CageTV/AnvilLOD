using System.Numerics;
using System.Text;
using AnvilLOD.Core.Lod;
using AnvilLOD.Core.World;
using AnvilLOD.Meshes;
using Xunit;

namespace AnvilLOD.Core.Tests;

public class Tree3DGlowTests
{
    private static string BuildAs(string layer)
    {
        var mat = new LodMaterial(["textures\\t.dds", "textures\\t_n.dds", "textures\\t_g.dds"], 0x80000300, 0x41, 3, false, 0, 0, Vector3.One, 2f);
        var part = new LodMeshPart
        {
            Material = mat,
            Positions = [Vector3.Zero, new Vector3(10, 0, 0), new Vector3(0, 10, 0)],
            UVs = [Vector2.Zero, Vector2.UnitX, Vector2.UnitY],
            Normals = [Vector3.UnitZ, Vector3.UnitZ, Vector3.UnitZ],
            Tangents = [Vector3.UnitX, Vector3.UnitX, Vector3.UnitX],
            Bitangents = [Vector3.UnitY, Vector3.UnitY, Vector3.UnitY],
            Triangles = [0, 1, 2],
        };
        var mesh = new LodMesh { Path = "a", Parts = [part] };
        var r = new LodReference("1:A.esp", "2:A.esp", null, "T", "A.esp", new Vector3(100, 100, 0), Vector3.Zero, 1f,
            new LodMeshSet("a", null, null, null), LodReferenceFlags.None);
        return Encoding.ASCII.GetString(BtoBuilder.Build(new QuadKey("T", LodLevel.Lod4, 0, 0), [r], _ => mesh, categorize: _ => layer).Bytes);
    }

    [Fact]
    public void Tree3DShapesDropTheGlowMap() => Assert.DoesNotContain("t_g.dds", BuildAs(LodLayers.Tree3D));

    [Fact]
    public void ObjectShapesKeepTheGlowMap() => Assert.Contains("t_g.dds", BuildAs(LodLayers.Objects));
}
