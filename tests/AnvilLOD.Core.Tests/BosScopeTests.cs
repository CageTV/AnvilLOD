using AnvilLOD.Plugins;
using Mutagen.Bethesda.Plugins;

namespace AnvilLOD.Core.Tests;

/// <summary>The scope of a [Forms|...] line, matched the way Base Object Swapper matches it.</summary>
public sealed class BosScopeTests
{
    private static readonly ModKey Skyrim = ModKey.FromNameAndExtension("Skyrim.esm");
    private static readonly FormKey Riverwood = new(Skyrim, 0x1A2B3);
    private static readonly FormKey Falkreath = new(Skyrim, 0x1A2B4);
    private static readonly FormKey WhiterunWorld = new(Skyrim, 0x1A2B5);
    private static readonly FormKey DanFallForest = new(Skyrim, 0x1A2B6);
    private static readonly FormKey Cell = new(Skyrim, 0x1A2B7);
    private static readonly FormKey LocTypeInn = new(Skyrim, 0x1A2B8);
    private static readonly FormKey LocTypeDwelling = new(Skyrim, 0x1A2B9);

    private static readonly CellScope RiverwoodInn = new([Cell, WhiterunWorld, DanFallForest, Riverwood], [LocTypeInn, LocTypeDwelling]);
    private static readonly CellScope Elsewhere = new([Cell, WhiterunWorld], []);

    [Fact]
    public void A_location_scope_matches_the_cell_its_worldspace_and_its_regions()
    {
        var scope = new BosScope(new HashSet<FormKey> { Riverwood }, new HashSet<FormKey>(), new HashSet<FormKey>(), new HashSet<FormKey>());
        Assert.True(scope.Matches(RiverwoodInn));
        Assert.False(scope.Matches(Elsewhere));

        // A region is a scope name too (the Fall Forest around Falkreath), and a worldspace scopes a whole world.
        Assert.True(Scope(DanFallForest).Matches(RiverwoodInn));
        Assert.True(Scope(WhiterunWorld).Matches(RiverwoodInn));
        Assert.False(Scope(Falkreath).Matches(RiverwoodInn));
    }

    [Fact]
    public void An_exclusion_scope_applies_everywhere_but_that_location()
    {
        var scope = new BosScope(new HashSet<FormKey>(), new HashSet<FormKey> { Riverwood }, new HashSet<FormKey>(), new HashSet<FormKey>());
        Assert.False(scope.Matches(RiverwoodInn));
        Assert.True(scope.Matches(Elsewhere));
        Assert.False(scope.IsEverywhere);
    }

    [Fact]
    public void A_keyword_scope_matches_a_location_that_has_the_keyword()
    {
        var inns = KeywordScope(LocTypeInn);
        Assert.True(inns.Matches(RiverwoodInn));
        Assert.False(inns.Matches(Elsewhere));

        var withoutInns = new BosScope(new HashSet<FormKey>(), new HashSet<FormKey>(), new HashSet<FormKey>(), new HashSet<FormKey> { LocTypeInn });
        Assert.False(withoutInns.Matches(RiverwoodInn));
        Assert.True(withoutInns.Matches(Elsewhere));
    }

    [Fact]
    public void A_rule_with_no_scope_applies_everywhere()
    {
        var anywhere = new BosScope(new HashSet<FormKey>(), new HashSet<FormKey>(), new HashSet<FormKey>(), new HashSet<FormKey>());
        Assert.True(anywhere.IsEverywhere);
        Assert.True(anywhere.Matches(RiverwoodInn));
        Assert.True(BosScope.Everywhere.IsEverywhere);
    }

    [Fact]
    public void A_scope_entry_strips_its_exclusion_marker_before_the_name_is_looked_up()
    {
        var excluded = AnvilLOD.Core.Lod.BosTarget.Parse("-RiverwoodLocation");
        Assert.True(excluded.IsExclusion);
        Assert.Equal("RiverwoodLocation", excluded.Include.Token);
        Assert.False(AnvilLOD.Core.Lod.BosTarget.Parse("RiverwoodLocation").IsExclusion);
    }

    private static BosScope KeywordScope(FormKey keyword) =>
        new(new HashSet<FormKey>(), new HashSet<FormKey>(), new HashSet<FormKey> { keyword }, new HashSet<FormKey>());

    private static BosScope Scope(FormKey key) =>
        new(new HashSet<FormKey> { key }, new HashSet<FormKey>(), new HashSet<FormKey>(), new HashSet<FormKey>());
}
