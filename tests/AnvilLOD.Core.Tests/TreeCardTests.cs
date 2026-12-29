using AnvilLOD.Plugins;
using Mutagen.Bethesda;

namespace AnvilLOD.Core.Tests;

public class TreeCardTests
{
    private const string Stem = "textures\\terrain\\lodgen\\trees.esp\\spruce01_00272e9d";
    private const string Txt = "[LOD]\nWidth=500\nHeight=900\nShiftZ=-30\nWidth_1=400\nHeight_1=880\n";

    private static void WithFiles(string[] pictures, Action<TreeCardSource> check)
    {
        var dir = Path.Combine(Path.GetTempPath(), "anvil-cards-" + Guid.NewGuid().ToString("N"));
        try
        {
            foreach (var f in pictures.Append(Stem + ".txt"))
            {
                var p = Path.Combine(dir, f);
                Directory.CreateDirectory(Path.GetDirectoryName(p)!);
                File.WriteAllText(p, f.EndsWith(".txt") ? Txt : "dds");
            }
            check(new TreeCardSource(AssetIndex.Create(GameRelease.SkyrimSE, [], _ => [], k =>
                new FileInfo(Path.Combine(dir, k)) is { Exists: true } fi ? fi : null)));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void A_tree_with_only_the_plain_picture_gets_a_card() => WithFiles([Stem + ".dds"], cards =>
    {
        var part = Assert.Single(cards.Build(TreeCardSource.Prefix + Stem + ".dds")!.Parts);
        Assert.Equal(Stem + ".dds", part.Material.Textures[0]);
        Assert.Equal("", part.Material.Textures[1]);
        Assert.Equal(250f, part.Positions.Max(p => p.X));   // Width, not Width_1
        Assert.Equal(-30f, part.Positions.Min(p => p.Z));
        Assert.Equal(870f, part.Positions.Max(p => p.Z));
    });

    [Theory]
    [InlineData(".dds")]
    [InlineData("_1.dds")]
    public void The_front_view_is_used_when_there_is_one(string asked) => WithFiles([Stem + ".dds", Stem + "_1.dds", Stem + "_1_n.dds"], cards =>
    {
        var part = Assert.Single(cards.Build(TreeCardSource.Prefix + Stem + asked)!.Parts);
        Assert.Equal(Stem + "_1.dds", part.Material.Textures[0]);
        Assert.Equal(Stem + "_1_n.dds", part.Material.Textures[1]);
        Assert.Equal(200f, part.Positions.Max(p => p.X));
    });

    [Fact]
    public void Without_any_picture_there_is_no_card()
        => WithFiles([], cards => Assert.Null(cards.Build(TreeCardSource.Prefix + Stem + ".dds")));
}
