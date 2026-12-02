namespace AnvilLOD.Core.Occlusion;

/// <summary>A cell's decoded TVDT and, when the plugin carries it, its MHDT: the ground the false-hide rays walk.</summary>
public readonly record struct OccludedCell(string Worldspace, int X, int Y, TvdtData Data, MaxHeightData? MaxHeight = null);

/// <summary>One cell as the comparison reports it. A null side is a cell only the other plugin writes.</summary>
public sealed record CellRow(string Worldspace, int X, int Y, IReadOnlyList<int>? Ours, IReadOnlyList<int>? Theirs, int? OursLead, int? TheirsLead)
{
    public int OursLeaves => Ours is null ? 0 : Ours[0];
    public int TheirsLeaves => Theirs is null ? 0 : Theirs[0];

    /// <summary>Which side hides more in this cell: "ours hides more", "they hide more", "same", "only ours" or "only theirs".</summary>
    public string Verdict => Ours is null ? "only theirs" : Theirs is null ? "only ours"
        : OursLeaves < TheirsLeaves ? "ours hides more" : OursLeaves > TheirsLeaves ? "they hide more" : "same";
}

/// <summary>Mean visible nodes per cell at one level, over the cells both plugins write.</summary>
public sealed record LevelRow(int Level, int Nodes, int Cells, double Ours, double Theirs)
{
    public double OursShare => Cells == 0 ? 0 : Ours / Nodes;
    public double TheirsShare => Cells == 0 ? 0 : Theirs / Nodes;
}

/// <summary>How many cells carry each of the 6 lead bits.</summary>
public sealed record LeadRow(int Lead, int Ours, int Theirs);

/// <summary>One worldspace: the cells both write, the cells only one writes, and the mean visible LOD4 blocks of each side.</summary>
public sealed record WorldRow(string Worldspace, int Shared, int OursOnly, int TheirsOnly, double OursLeaves, double TheirsLeaves)
{
    public double OursHidden => Shared == 0 ? 0 : 1 - OursLeaves / (TvdtData.LeavesPerSide * TvdtData.LeavesPerSide);
    public double TheirsHidden => Shared == 0 ? 0 : 1 - TheirsLeaves / (TvdtData.LeavesPerSide * TvdtData.LeavesPerSide);
}

/// <summary>
/// Two plugins' occlusion data compared cell by cell: what each side shows (the visible LOD4 blocks and the nodes at every level),
/// the cells only one of them writes, the cells where each hides more, the 6 lead bits and the worldspaces. The means are over the
/// cells both plugins write, because a cell only one of them covers says nothing about the other.
/// </summary>
public sealed record OcclusionReport(
    int OursCells, int TheirsCells, int Shared, int OursOnly, int TheirsOnly,
    int OursVisible, int TheirsVisible,
    double OursLeavesPerCell, double TheirsLeavesPerCell,
    double OursHidden, double TheirsHidden,
    int OursHidesMore, int TheirsHidesMore, int SameLeaves,
    IReadOnlyList<LevelRow> Levels, IReadOnlyList<WorldRow> Worlds, IReadOnlyList<LeadRow> Leads,
    IReadOnlyList<CellRow> OursOnlyCells, IReadOnlyList<CellRow> TheirsOnlyCells, IReadOnlyList<CellRow> SharedCells);

/// <summary>
/// Compares two tools' occlusion data cell by cell: AnvilLOD's <c>Occlusion.esp</c> against DynDOLOD's, which is the measurement
/// the plan's leaf comparison needs. Read-only: the caller decodes both TVDTs and names each cell's worldspace, so this model has no
/// file or load order access and can be tested on constructed data.
/// </summary>
public static class OcclusionComparison
{
    /// <summary>Levels in a TVDT: 0 = the 4,096 LOD4 blocks, 6 = the root.</summary>
    public const int Levels = TvdtData.TopLevel + 1;

    /// <summary>Nodes at one level of a TVDT: 4,096 for the LOD4 blocks, 1 at the root.</summary>
    public static int Nodes(int level)
    {
        int side = TvdtData.LeavesPerSide >> level;
        return side * side;
    }

    /// <summary>Nodes visible at one level (level 0 = the visible LOD4 blocks).</summary>
    public static int Visible(TvdtData data, int level)
    {
        int side = TvdtData.LeavesPerSide >> level, n = 0;
        for (int y = 0; y < side; y++)
            for (int x = 0; x < side; x++)
                if (data.GetNode(level, x, y)) n++;
        return n;
    }

    /// <summary>Visible nodes at every level of one cell (index = level).</summary>
    public static int[] Counts(TvdtData data)
    {
        var counts = new int[Levels];
        for (int level = 0; level < Levels; level++) counts[level] = Visible(data, level);
        return counts;
    }

    public static OcclusionReport Compute(IReadOnlyList<OccludedCell> ours, IReadOnlyList<OccludedCell> theirs)
    {
        var o = Index(ours);
        var t = Index(theirs);
        var sharedCells = new List<CellRow>();
        var oursOnlyCells = new List<CellRow>();
        var theirsOnlyCells = new List<CellRow>();
        var sum = new double[Levels, 2];
        var leads = new int[64, 2];
        var worlds = new Dictionary<string, (int Shared, int OursOnly, int TheirsOnly, double Ours, double Theirs)>(StringComparer.OrdinalIgnoreCase);
        int oursVisible = 0, theirsVisible = 0, oursHidesMore = 0, theirsHidesMore = 0, same = 0;

        void Note(string world, int both, int oursAlone, int theirsAlone, double oursLeaves, double theirsLeaves)
        {
            worlds.TryGetValue(world, out var w);
            worlds[world] = (w.Shared + both, w.OursOnly + oursAlone, w.TheirsOnly + theirsAlone, w.Ours + oursLeaves, w.Theirs + theirsLeaves);
        }

        foreach (var (cell, data) in o)
        {
            var counts = Counts(data);
            oursVisible += counts[0];
            leads[data.Lead, 0]++;
            if (!t.TryGetValue(cell, out var other))
            {
                oursOnlyCells.Add(new CellRow(cell.Worldspace, cell.X, cell.Y, counts, null, data.Lead, null));
                Note(cell.Worldspace, 0, 1, 0, 0, 0);
                continue;
            }
            var otherCounts = Counts(other);
            theirsVisible += otherCounts[0];
            leads[other.Lead, 1]++;
            sharedCells.Add(new CellRow(cell.Worldspace, cell.X, cell.Y, counts, otherCounts, data.Lead, other.Lead));
            for (int level = 0; level < Levels; level++)
            {
                sum[level, 0] += counts[level];
                sum[level, 1] += otherCounts[level];
            }
            if (counts[0] < otherCounts[0]) oursHidesMore++;
            else if (counts[0] > otherCounts[0]) theirsHidesMore++;
            else same++;
            Note(cell.Worldspace, 1, 0, 0, counts[0], otherCounts[0]);
        }

        foreach (var (cell, data) in t)
        {
            if (o.ContainsKey(cell)) continue;
            var counts = Counts(data);
            theirsVisible += counts[0];
            leads[data.Lead, 1]++;
            theirsOnlyCells.Add(new CellRow(cell.Worldspace, cell.X, cell.Y, null, counts, null, data.Lead));
            Note(cell.Worldspace, 0, 0, 1, 0, 0);
        }

        int shared = sharedCells.Count;
        double blocks = TvdtData.LeavesPerSide * TvdtData.LeavesPerSide;
        double oursPerCell = shared == 0 ? 0 : sum[0, 0] / shared;
        double theirsPerCell = shared == 0 ? 0 : sum[0, 1] / shared;

        var levels = new List<LevelRow>(Levels);
        for (int level = 0; level < Levels; level++)
            levels.Add(new LevelRow(level, Nodes(level), shared,
                shared == 0 ? 0 : sum[level, 0] / shared, shared == 0 ? 0 : sum[level, 1] / shared));

        var leadRows = new List<LeadRow>();
        for (int lead = 0; lead < 64; lead++)
            if (leads[lead, 0] > 0 || leads[lead, 1] > 0) leadRows.Add(new LeadRow(lead, leads[lead, 0], leads[lead, 1]));

        var worldRows = worlds
            .Select(kv => new WorldRow(kv.Key, kv.Value.Shared, kv.Value.OursOnly, kv.Value.TheirsOnly,
                kv.Value.Shared == 0 ? 0 : kv.Value.Ours / kv.Value.Shared,
                kv.Value.Shared == 0 ? 0 : kv.Value.Theirs / kv.Value.Shared))
            .OrderByDescending(w => w.Shared).ThenBy(w => w.Worldspace, StringComparer.OrdinalIgnoreCase).ToList();

        return new OcclusionReport(o.Count, t.Count, shared, oursOnlyCells.Count, theirsOnlyCells.Count,
            oursVisible, theirsVisible, oursPerCell, theirsPerCell,
            shared == 0 ? 0 : 1 - oursPerCell / blocks, shared == 0 ? 0 : 1 - theirsPerCell / blocks,
            oursHidesMore, theirsHidesMore, same, levels, worldRows, leadRows,
            Sorted(oursOnlyCells), Sorted(theirsOnlyCells), Sorted(sharedCells));
    }

    private static List<CellRow> Sorted(List<CellRow> rows) => rows
        .OrderBy(r => r.Worldspace, StringComparer.OrdinalIgnoreCase).ThenBy(r => r.X).ThenBy(r => r.Y).ToList();

    private static Dictionary<(string Worldspace, int X, int Y), TvdtData> Index(IReadOnlyList<OccludedCell> cells)
    {
        var map = new Dictionary<(string, int, int), TvdtData>(cells.Count);
        foreach (var c in cells) map[(c.Worldspace, c.X, c.Y)] = c.Data;
        return map;
    }
}
