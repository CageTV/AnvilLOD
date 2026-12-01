using AnvilLOD.Core.Lod;
using AnvilLOD.Plugins;

namespace AnvilLOD.Core.Tests;

public class AnimatedShipsTests
{
    private static LodRules Load(bool animatedShips) =>
        LodRules.Load(null, new Dictionary<string, Func<string>>(), [], LodPreset.High, "SSE", new LodRuleOptions(AnimatedShips: animatedShips));

    [Fact]
    public void With_the_option_the_sailing_ships_are_far_grid_objects()
    {
        var rule = Load(true).Match(null, null, "meshes\\clutter\\vicn\\animatedship\\distant\\shiplongboat01.nif");
        Assert.True(rule.IsGridObject);
        Assert.Equal(DynamicGrid.Far, rule.Grid);
    }

    [Fact]
    public void The_checkbox_beats_a_custom_file_that_inlines_DynDOLODs_ship_rules()
    {
        // Tabula's custom rules file is DynDOLOD's aggregated default preset, which carries the mod's own rule: every animatedship model
        // with no LOD at all (Grid=None). It used to be read first, so AnvilLOD's ship rule never matched and the run found no ships.
        var dir = Directory.CreateTempSubdirectory("anvillod-ships-").FullName;
        try
        {
            var custom = Path.Combine(dir, "DynDOLOD_SSE_Default.ini");
            File.WriteAllText(custom, "[Skyrim LODGen]\r\n"
                + "LODGen117=vicn\\animatedship,None,None,None,None,None,Unchanged,0\r\n"
                + "LODGen118=vicn\\animatedship\\,None,None,None,None,None,Unchanged,1\r\n");
            const string model = "meshes\\clutter\\vicn\\animatedship\\distant\\shiplongboat01.nif";

            // checkbox on: AnvilLOD's rule is read before the user's file, so the ships are drawn
            var on = LodRules.Load(null, new Dictionary<string, Func<string>>(), [], LodPreset.High, "SSE",
                new LodRuleOptions(CustomFile: custom, AnimatedShips: true));
            Assert.Equal("AnvilLOD: Animated Ships", on.Files[0]);
            var ship = on.Match(null, null, model);
            Assert.Equal("AnvilLOD: Animated Ships", ship.SourceFile);
            Assert.True(ship.IsGridObject);
            Assert.Equal(DynamicGrid.Far, ship.Grid);

            // checkbox off: the custom file decides again, and it leaves them out (no static LOD, no grid LOD)
            var off = LodRules.Load(null, new Dictionary<string, Func<string>>(), [], LodPreset.High, "SSE", new LodRuleOptions(CustomFile: custom));
            var customRule = off.Match(null, null, model);
            Assert.Equal("custom: DynDOLOD_SSE_Default.ini", customRule.SourceFile);
            Assert.Equal(DynamicGrid.None, customRule.Grid);
            Assert.False(customRule.IsGridObject);
            Assert.Equal(LodChoiceKind.None, customRule.Lod4.Kind);
        }
        finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
    }

    [Theory]
    [InlineData("meshes\\clutter\\vicn\\animatedship\\distant\\lod\\shiplongboatlod01.nif")]   // the mod's own LOD stand-ins stay out
    [InlineData("meshes\\clutter\\vicn\\animatedship\\narrowpath\\shiplongboat01.nif")]        // the near-the-docks route is not a distant ship
    public void Other_models_of_the_mod_are_not_grid_objects(string model)
        => Assert.False(Load(true).Match(null, null, model).IsGridObject);

    [Fact]
    public void Without_the_option_the_rules_are_untouched()
        => Assert.False(Load(false).Match(null, null, "meshes\\clutter\\vicn\\animatedship\\distant\\shiplongboat01.nif").IsGridObject);

    [Theory]
    [InlineData("clutter\\vicn\\animatedship\\distant\\shiplongboat01.nif", true)]
    [InlineData("Clutter\\Vicn\\AnimatedShip\\Distant\\ShipLargeDaintySload01.nif", true)]
    [InlineData("clutter\\vicn\\animatedship\\narrowpath\\shiplongboat01.nif", false)]
    [InlineData("dungeons\\ship\\shiplongboat01.nif", false)]
    public void Only_the_distant_models_are_sailing_ships(string model, bool expected)
        => Assert.Equal(expected, NativeGridObjects.IsAnimatedShip(model.ToLowerInvariant()));
}
