using AnvilLOD.Plugins;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Plugins.Binary.Parameters;
using Mutagen.Bethesda.Skyrim;
using Noggog;

namespace AnvilLOD.Core.Tests;

public class MapWorldspacesTests
{
    private static SkyrimMod Mod(string name) => new(ModKey.FromNameAndExtension(name), SkyrimRelease.SkyrimSE);

    private static void Save(SkyrimMod mod, string folder) =>
        mod.WriteToBinary(Path.Combine(folder, mod.ModKey.FileName), new BinaryWriteParameters { ModKey = ModKeyOption.CorrectToPath });

    [Fact]
    public void A_worldspace_copied_from_an_older_plugin_gets_the_flat_map_back_even_when_a_later_plugin_reverted_it()
    {
        var folder = Path.Combine(Path.GetTempPath(), "AnvilLOD_map_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var master = Mod("Skyrim.esm");
            var world = new Worldspace(master) { EditorID = "Tamriel" };
            master.Worldspaces.Add(world);
            world.WorldMapOffsetScale = 1f;
            var vanilla = world.DeepCopy();
            Save(master, folder);

            var map = Mod("Map.esp");
            var flat = vanilla.DeepCopy();
            flat.WorldMapOffsetScale = 0f;
            flat.WorldMapCellOffset = new P3Float(0, 0, 184073f);
            map.Worldspaces.Set(flat);
            Save(map, folder);

            var later = Mod("Later.esp");
            var reverted = vanilla.DeepCopy();
            reverted.DistantLodMultiplier = 2f;
            later.Worldspaces.Set(reverted);
            Save(later, folder);

            var plugins = Path.Combine(folder, "plugins.txt");
            File.WriteAllLines(plugins, ["*Map.esp", "*Later.esp"]);
            using var game = GameContext.Open(new GameContextOptions(DataFolder: folder, PluginsTxt: plugins));

            var output = Mod("AnvilLOD.esp");
            output.Worldspaces.Set(vanilla.DeepCopy());
            Assert.Equal(1, MapWorldspaces.Apply(game, output));

            var result = output.Worldspaces.Single();
            Assert.Equal(0f, result.WorldMapOffsetScale);
            Assert.Equal(184073f, result.WorldMapCellOffset.Z);
            Assert.Equal(2f, result.DistantLodMultiplier);   // everything else is the load order winner's
        }
        finally { try { Directory.Delete(folder, true); } catch (IOException) { } }
    }
}
