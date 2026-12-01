using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Skyrim;

namespace AnvilLOD.Plugins;

/// <summary>
/// One line per worldspace saying which water the distance is drawn with, and which water the loaded cells use.
/// <para>
/// Why it exists: the terrain LOD's water quads only say <i>where</i> water is; <b>how</b> it looks beyond the loaded cells is the
/// worldspace's single LOD water type (<c>WRLD</c> NAM3), applied by the game. Loaded cells may each name their own water
/// (<c>CELL</c> XCWT) or fall back to the worldspace's water (NAM2). When a cell names a different water, the boundary between
/// the loaded cells and the LOD is a boundary between two water records, and no LOD tool can close it - this line says whether
/// that is what a seam at that shore is, instead of leaving it to a screenshot.
/// </para>
/// <para>
/// Measured on the 2026-12-01 list: Tamriel's NAM2 and NAM3 are both <c>DefaultWater</c> (00000018), but the cells at the mouth
/// of Solitude name <c>RiverWaterFlow</c> (01001232), which is the pale sheet against dark water seen there. The rule only
/// reports; it changes nothing.
/// </para>
/// </summary>
public static class LodWaterReport
{
    /// <summary>One water record and how many of the worldspace's exterior cells name it.</summary>
    public sealed record CellWater(string Water, int Cells);

    /// <summary>
    /// What the report needs for one worldspace. The counts are already resolved, so
    /// <see cref="Line"/> is pure and testable without a load order.
    /// </summary>
    public sealed record Counts(string? WorldWater, string? LodWater, IReadOnlyList<CellWater> CellWaters,
        int CellsWithoutOwnWater, int CellsTotal, int CellsUsingAnotherWater);

    /// <summary>How many cell water types the line names before it says "and N more".</summary>
    private const int NamesShown = 3;

    /// <summary>The single log line for one worldspace.</summary>
    public static string Line(string worldspace, Counts c)
    {
        var effective = c.LodWater ?? c.WorldWater;
        var world = c.WorldWater ?? "none";
        var lod = c.LodWater ?? $"no LOD water type of its own, so the worldspace's water ({world})";
        var text = $"Water: {worldspace} draws LOD water with {lod}; the worldspace's water is {world}";
        if (c.CellsTotal > 0)
        {
            var named = string.Join(", ", c.CellWaters.Take(NamesShown).Select(t => $"{t.Water} {t.Cells:N0}"));
            if (c.CellWaters.Count > NamesShown) named += $", and {c.CellWaters.Count - NamesShown:N0} more";
            text += $"; {c.CellsTotal:N0} exterior cells: {c.CellsWithoutOwnWater:N0} with no water type of their own" + (named.Length == 0 ? "" : $", {named}");
        }
        text += c.CellsUsingAnotherWater > 0
            ? $" - {c.CellsUsingAnotherWater:N0} of them use a water the LOD cannot show, so a seam where they meet is the engine's single LOD water type, not the LOD."
            : effective is null
                ? " - no water anywhere, so there is no seam to see."
                : " - every cell uses that water too, so the distance matches the loaded cells.";
        return text;
    }

    /// <summary>The lines for <paramref name="worldspaces"/>, in name order. Reads the load order; writes nothing.</summary>
    public static IReadOnlyList<string> Run(GameContext game, IEnumerable<string> worldspaces, CancellationToken ct = default)
    {
        var wanted = new HashSet<string>(worldspaces, StringComparer.OrdinalIgnoreCase);
        if (wanted.Count == 0) return [];

        // The worldspace records that decide the water: the winning version of each, like every other stage reads them.
        var records = new Dictionary<string, IWorldspaceGetter>(StringComparer.OrdinalIgnoreCase);
        foreach (var w in game.LoadOrder.PriorityOrder.Worldspace().WinningOverrides())
            if (w.EditorID is { } id && wanted.Contains(id)) records[id] = w;

        // One pass over the exterior cells: the report is for the worldspaces that were generated, not the whole load order.
        // One cell per grid: two plugins can each carry their own CELL for the same coordinates, and both are "winning" records,
        // so counting them all would inflate the totals (and double the cells that name no water). The one from the plugin that
        // loads last is the one the game uses, the same rule the worldspace merge above follows.
        var loadIndex = game.LoadOrder.ListedOrder.Select((m, n) => (m.ModKey, n)).ToDictionary(x => x.ModKey, x => x.n);
        var perGrid = new Dictionary<(string Ws, int X, int Y), (int Rank, FormKey? Water)>();
        foreach (var ctx in game.LoadOrder.PriorityOrder.Cell().WinningContextOverrides(game.LinkCache))
        {
            ct.ThrowIfCancellationRequested();
            if (ctx.Record.Grid is not { } g) continue;                 // an interior has no water of the LOD's kind
            if (!ctx.TryGetParentSimpleContext<IWorldspaceGetter>(out var ws)) continue;
            if (ws.Record.EditorID is not { } id || !records.ContainsKey(id)) continue;
            int rank = loadIndex.TryGetValue(ctx.Record.FormKey.ModKey, out var n) ? n : -1;
            var link = ctx.Record.Water;            // CELL XCWT; null means "use the worldspace's water" (NAM2)
            var key = (id, g.Point.X, g.Point.Y);
            if (perGrid.TryGetValue(key, out var have) && have.Rank > rank) continue;
            perGrid[key] = (rank, link is { IsNull: false } ? link.FormKey : null);
        }

        var types = new Dictionary<string, Dictionary<FormKey, int>>(StringComparer.OrdinalIgnoreCase);
        var none = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var total = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var ((id, _, _), (_, water)) in perGrid)
        {
            total[id] = total.GetValueOrDefault(id) + 1;
            if (water is not { } fk) { none[id] = none.GetValueOrDefault(id) + 1; continue; }
            if (!types.TryGetValue(id, out var byWater)) types[id] = byWater = [];
            byWater[fk] = byWater.GetValueOrDefault(fk) + 1;
        }

        var lines = new List<string>(records.Count);
        foreach (var (id, w) in records.OrderBy(r => r.Key, StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            var worldKey = w.Water.IsNull ? (FormKey?)null : w.Water.FormKey;
            var lodKey = w.LodWater.IsNull ? null : (FormKey?)w.LodWater.FormKey;
            var effective = lodKey ?? worldKey;
            var byWater = types.GetValueOrDefault(id) ?? [];
            int withoutOwn = none.GetValueOrDefault(id);
            int totalCells = total.GetValueOrDefault(id);

            var cells = byWater
                .Select(kv => new CellWater(Describe(game, kv.Key), kv.Value))
                .OrderByDescending(t => t.Cells).ThenBy(t => t.Water, StringComparer.OrdinalIgnoreCase).ToList();

            int different = byWater.Where(kv => kv.Key != effective).Sum(kv => kv.Value)
                            + (worldKey != effective ? withoutOwn : 0);

            lines.Add(Line(id, new Counts(Describe(game, worldKey), Describe(game, lodKey), cells, withoutOwn, totalCells, different)));
        }
        return lines;
    }

    /// <summary>A water record's editor ID and FormID, or "none" when there is no link at all.</summary>
    private static string Describe(GameContext game, FormKey? key)
    {
        if (key is not { } fk) return "none";
        string? name = null;
        try { if (game.LinkCache.TryResolve<IWaterGetter>(fk, out var watr)) name = watr.EditorID; }
        catch (Exception ex) when (ex is not OperationCanceledException) { }   // a master that is not there: show the FormID alone
        return name is null ? $"{fk.ID:X8}" : $"{name} ({fk.ID:X8})";
    }
}
