using AnvilLOD.Plugins;
using Mutagen.Bethesda;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Skyrim;
using Xunit;

namespace AnvilLOD.Core.Tests;

public class PartialFormsTests
{
    [Fact]
    public void A_partial_worldspace_override_reads_its_parent_from_the_whole_override_below()
    {
        var master = new SkyrimMod(ModKey.FromNameAndExtension("Master.esm"), SkyrimRelease.SkyrimSE);
        var tamriel = master.Worldspaces.AddNew("Tamriel");
        var child = master.Worldspaces.AddNew("WhiterunWorld");
        child.Parent = new WorldspaceParent { Worldspace = tamriel.ToLink() };
        var patch = new SkyrimMod(ModKey.FromNameAndExtension("Patch.esp"), SkyrimRelease.SkyrimSE);
        var wrapper = patch.Worldspaces.GetOrAddAsOverride(child);
        wrapper.Parent = null;
        wrapper.MajorRecordFlagsRaw |= (int)PartialForms.Flag;
        var cache = new ISkyrimModGetter[] { master, patch }.ToImmutableLinkCache();

        Assert.True(cache.TryResolve<IWorldspaceGetter>(child.FormKey, out var winner));
        Assert.True(PartialForms.IsPartial(winner));
        Assert.Null(winner.Parent);
        Assert.Equal(tamriel.FormKey, PartialForms.Whole(cache, winner).Parent?.Worldspace.FormKey);
        Assert.Same(tamriel, PartialForms.Whole(cache, (IWorldspaceGetter)tamriel));
    }
}
