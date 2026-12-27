using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Plugins.Cache;
using Mutagen.Bethesda.Skyrim;

namespace AnvilLOD.Plugins;

/// <summary>
/// Keeps world maps intact in the plugins AnvilLOD writes. A plugin that overrides a cell or a reference brings its worldspace record
/// with it, copied from the plugin that supplied that cell, not from the load order winner: loaded after a flat map mod (Flat World Map
/// Framework and its paper maps) it put the vanilla map camera back, and the map drew as a blank purple texture.
/// </summary>
public static class MapWorldspaces
{
    /// <summary>
    /// A flat paper map's worldspace: the map lifted far above the terrain (FWMF and its paper maps write 180,000 to 195,000; vanilla
    /// offsets stay under 20,000). The scale is no sign: the city paper maps set 6 on the walled cities.
    /// </summary>
    public static bool IsFlatMap(IWorldspaceGetter w) => w.WorldMapCellOffset.Z > 100_000f;

    /// <summary>Plugins an earlier run wrote. They only repeat what they copied, so a map mod removed since must not live on in them.</summary>
    private static bool IsOutput(ModKey key) =>
        key.Name.StartsWith("AnvilLOD", StringComparison.OrdinalIgnoreCase) || key.Name.StartsWith("Occlusion", StringComparison.OrdinalIgnoreCase);

    /// <summary>The flat map version of every worldspace that has one: the last plugin that sets it, even if a later plugin reverts it.</summary>
    public static IReadOnlyDictionary<FormKey, IModContext<ISkyrimMod, ISkyrimModGetter, IWorldspace, IWorldspaceGetter>> FlatMaps(GameContext game)
    {
        var found = new Dictionary<FormKey, IModContext<ISkyrimMod, ISkyrimModGetter, IWorldspace, IWorldspaceGetter>>();
        foreach (var winner in game.LoadOrder.PriorityOrder.Worldspace().WinningContextOverrides())
        {
            var key = winner.Record.FormKey;
            var flat = game.LinkCache.ResolveAllContexts<IWorldspace, IWorldspaceGetter>(key)   // winner first
                .FirstOrDefault(c => !IsOutput(c.ModKey) && IsFlatMap(c.Record));
            if (flat is not null) found[key] = flat;
        }
        return found;
    }

    /// <summary>
    /// Sets the worldspace records of a plugin about to be written to what the load order shows: the winner's values
    /// (<paramref name="fromWinner"/>), then the flat map's camera and map offset where a map mod has one. Cells, large references,
    /// max heights and offset data stay as the stage that wrote the plugin left them.
    /// </summary>
    /// <returns>How many worldspaces got a flat map's values.</returns>
    public static int Apply(GameContext game, ISkyrimMod mod, bool fromWinner = true)
    {
        var flat = FlatMaps(game);
        int maps = 0;
        foreach (var written in mod.Worldspaces.ToList())
        {
            var ws = written;
            if (fromWinner && game.LinkCache.ResolveAllContexts<IWorldspace, IWorldspaceGetter>(ws.FormKey)
                    .FirstOrDefault(c => !IsOutput(c.ModKey)) is { } winner)
            {
                var copy = winner.Record.DeepCopy();
                copy.TopCell = written.TopCell;
                copy.SubCells.Clear();
                copy.SubCells.AddRange(written.SubCells);
                copy.LargeReferences.Clear();
                copy.LargeReferences.AddRange(written.LargeReferences);
                copy.MaxHeight = written.MaxHeight;
                copy.OffsetData = written.OffsetData;
                mod.Worldspaces.Set(copy);
                ws = copy;
            }
            if (!flat.TryGetValue(ws.FormKey, out var map)) continue;
            ws.MapData = map.Record.MapData?.DeepCopy();
            ws.WorldMapCellOffset = map.Record.WorldMapCellOffset;
            ws.WorldMapOffsetScale = map.Record.WorldMapOffsetScale;
            maps++;
        }
        return maps;
    }
}
