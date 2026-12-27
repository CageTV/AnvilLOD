using AnvilLOD.Plugins;
using Mutagen.Bethesda.Plugins;
using Xunit;

namespace AnvilLOD.Core.Tests;

public class BosFourTests
{
    private static readonly FormKey A = FormKey.Factory("000001:A.esp"), B = FormKey.Factory("000002:A.esp");

    private static BosScope Empty => new(new HashSet<FormKey>(), new HashSet<FormKey>(), new HashSet<FormKey>(), new HashSet<FormKey>());

    [Fact]
    public void GroupNeedsEveryEntry()
    {
        var scope = Empty with { Groups = [[new BosRule(false, A, false, null), new BosRule(true, null, true, "Whiterun")]] };
        Assert.True(scope.Matches(new CellScope([A], [], [])));
        Assert.False(scope.Matches(new CellScope([B], [], [])));
        Assert.False(scope.Matches(new CellScope([A], [], ["LocWhiterunHold"])));
    }

    [Fact]
    public void PartialMatchesPartOfAKeywordName()
    {
        var scope = Empty with { Partials = [new BosRule(false, null, true, "inn")] };
        Assert.True(scope.Matches(new CellScope([], [], ["LocTypeInn"])));
        Assert.False(scope.Matches(new CellScope([], [], ["LocTypeFarm"])));
    }

    [Theory]
    [InlineData(4, "baseobjectswapper\\a_swap.ini")]
    [InlineData(3, "b_swap.ini")]
    public void OnlyTheFolderTheGameReadsIsKept(int version, string kept)
    {
        var sources = new List<(string Name, int Open)> { ("baseobjectswapper\\a_swap.ini", 0), ("b_swap.ini", 0) };
        BosSwaps.ChooseFolder(sources, version, null);
        Assert.Equal([kept], sources.Select(s => s.Name));
    }
}
