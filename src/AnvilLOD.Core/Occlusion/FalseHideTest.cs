using System.Collections.Concurrent;
using AnvilLOD.Core.World;

namespace AnvilLOD.Core.Occlusion;

/// <summary>How the false-hide ray test is run.</summary>
/// <param name="RaysPerCell">Rays cast from each shared cell, each from a jittered standable point in the cell at eye height to a jittered point of a random block within the radius.</param>
/// <param name="EyeHeight">Height of the eye above the ground it stands on (the generator's default is 128).</param>
/// <param name="Clearance">How far a line must clear the ground to count (the generator's default is 512), so a grazing line is not called a false hide.</param>
/// <param name="RadiusCells">Blocks farther than this from the cell are never visible, as in the generator.</param>
public sealed record FalseHideSettings(int RaysPerCell = 64, float EyeHeight = 128f, float Clearance = 512f, int RadiusCells = 100);

/// <summary>One shared cell: the rays whose block at least one side hides, how many reached its ground, and how many of those each side hides.</summary>
public sealed record FalseHideRow(string Worldspace, int X, int Y, int Rays, int Reached, int Ours, int Theirs);

/// <summary>
/// The false-hide test's totals. <see cref="Ours"/> and <see cref="Theirs"/> are the blocks each side hides although a ray reaches
/// their ground: a visible block that is hidden is over-culling, which hidden-leaf counts alone cannot tell apart from hiding better.
/// </summary>
public sealed record FalseHideReport(int Cells, int Skipped, int Rays, int Reached, int Ours, int Theirs,
    IReadOnlyList<FalseHideRow> Rows, IReadOnlyList<string> SkippedWorlds)
{
    /// <summary>Share of the sampled visible blocks that ours hides.</summary>
    public double OursShare => Reached == 0 ? 0 : (double)Ours / Reached;
    public double TheirsShare => Reached == 0 ? 0 : (double)Theirs / Reached;
}

/// <summary>
/// The false-hide half of the comparison: a cell's TVDT can say a block is hidden when a line of sight from that cell to the
/// block's ground is clear, which is over-culling, and "ours hides more" alone cannot tell that apart from hiding better. Every
/// shared cell casts <see cref="FalseHideSettings.RaysPerCell"/> jittered rays - each from a random standable point in the cell, at
/// eye height, to a random point of a random block within the radius - walked through the ground with the same 128-unit
/// bilinear march <see cref="OcclusionCalculator"/> uses for a line of sight (the eye and target points are sampled afresh, not
/// the walk). A ray that reaches a block a plugin hides is a false hide. Both
/// plugins are judged against the same rays and the same ground (the cells' MHDT, which an Occlusion.esp already carries), so the
/// two counts are directly comparable and no load order scan is needed; the rays are seeded by the cell, so every run of the rig
/// samples the same ones and a before/after difference is not sampling noise.
/// </summary>
public static class FalseHideTest
{
    public static FalseHideReport Compute(
        IReadOnlyList<OccludedCell> ours, IReadOnlyList<OccludedCell> theirs,
        IReadOnlyDictionary<string, LodSettings> lod, IReadOnlyDictionary<string, float> defaultHeights,
        FalseHideSettings? settings = null, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        var s = settings ?? new FalseHideSettings();
        var o = Index(ours);
        var t = Index(theirs);
        var shared = new List<OccludedCell>();
        foreach (var (key, cell) in o)
            if (t.TryGetValue(key, out var other))
                shared.Add(cell with { MaxHeight = cell.MaxHeight ?? other.MaxHeight });

        var rows = new List<FalseHideRow>();
        var skippedWorlds = new List<string>();
        int cells = 0, skipped = 0, rays = 0, reached = 0, oursHidden = 0, theirsHidden = 0;
        foreach (var group in shared.GroupBy(c => c.Worldspace, StringComparer.OrdinalIgnoreCase)
                     .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            if (!lod.TryGetValue(group.Key, out var ls))
            {
                skippedWorlds.Add(group.Key);
                skipped += group.Count();
                continue;
            }
            var usable = group.Where(c => c.MaxHeight is { IsValid: true }).ToList();
            skipped += group.Count() - usable.Count;
            if (usable.Count == 0) continue;
            float unknown = defaultHeights.TryGetValue(group.Key, out var height) ? height : -14000f;
            var work = usable.Select(c => (Cell: c, Other: t[Key(c)].Data, Heights: c.MaxHeight!)).ToList();
            var field = new GroundField(work.Select(w => (w.Cell.X, w.Cell.Y, w.Heights)).ToList(), unknown);
            progress?.Report($"False hides {group.Key}: {work.Count:N0} cells, ground {field.Width} x {field.Height} samples");
            var bag = new ConcurrentBag<FalseHideRow>();
            int done = 0;
            Parallel.ForEach(work, new ParallelOptions { CancellationToken = ct }, w =>
            {
                bag.Add(Cast(w.Cell, w.Heights, w.Other, field, ls, s));
                int n = Interlocked.Increment(ref done);
                if (n % 1000 == 0) progress?.Report($"False hides {group.Key}: {n:N0} of {work.Count:N0} cells");
            });
            foreach (var row in bag)
            {
                rows.Add(row);
                rays += row.Rays;
                reached += row.Reached;
                oursHidden += row.Ours;
                theirsHidden += row.Theirs;
            }
            cells += work.Count;
        }

        rows.Sort((a, b) =>
        {
            int c = b.Ours.CompareTo(a.Ours);
            if (c != 0) return c;
            c = string.Compare(a.Worldspace, b.Worldspace, StringComparison.OrdinalIgnoreCase);
            if (c != 0) return c;
            c = a.X.CompareTo(b.X);
            return c != 0 ? c : a.Y.CompareTo(b.Y);
        });
        return new FalseHideReport(cells, skipped, rays, reached, oursHidden, theirsHidden, rows, skippedWorlds);
    }

    private static (string, int, int) Key(OccludedCell c) => (c.Worldspace.ToLowerInvariant(), c.X, c.Y);

    private static Dictionary<(string, int, int), OccludedCell> Index(IReadOnlyList<OccludedCell> cells)
    {
        var map = new Dictionary<(string, int, int), OccludedCell>(cells.Count);
        foreach (var c in cells) map[Key(c)] = c;
        return map;
    }

    /// <summary>A cell's rays: each from a jittered standable point in the cell to a jittered point of a random block within the radius.</summary>
    private static FalseHideRow Cast(OccludedCell cell, MaxHeightData heights, TvdtData other, GroundField field, LodSettings lod, FalseHideSettings s)
    {
        var rng = new SplitMix(Seed(cell.Worldspace, cell.X, cell.Y));
        int rays = 0, reached = 0, ours = 0, theirs = 0;
        for (int i = 0; i < s.RaysPerCell; i++)
        {
            float ex = cell.X * MaxHeightData.Sides + (float)(rng.Unit() * MaxHeightData.Sides);
            float ey = cell.Y * MaxHeightData.Sides + (float)(rng.Unit() * MaxHeightData.Sides);
            int cellX = cell.X + rng.Range(-s.RadiusCells, s.RadiusCells + 1);
            int cellY = cell.Y + rng.Range(-s.RadiusCells, s.RadiusCells + 1);
            int leafX = FloorDiv(cellX - lod.SwCellX, 4), leafY = FloorDiv(cellY - lod.SwCellY, 4);
            float tx = (lod.SwCellX + leafX * 4) * MaxHeightData.Sides + (float)(rng.Unit() * 4 * MaxHeightData.Sides);
            float ty = (lod.SwCellY + leafY * 4) * MaxHeightData.Sides + (float)(rng.Unit() * 4 * MaxHeightData.Sides);
            if ((uint)leafX >= TvdtData.LeavesPerSide || (uint)leafY >= TvdtData.LeavesPerSide) continue;
            // The block's centre, measured like the generator does: a block farther than the radius is never visible, so hiding it is right.
            float dx = lod.SwCellX + leafX * 4 + 2 - (cell.X + 0.5f), dy = lod.SwCellY + leafY * 4 + 2 - (cell.Y + 0.5f);
            if (Math.Max(Math.Abs(dx), Math.Abs(dy)) > s.RadiusCells) continue;   // from the cell's centre, exactly like OcclusionCalculator.Compute
            bool oursHides = !cell.Data.GetLeaf(leafX, leafY), theirsHides = !other.GetLeaf(leafX, leafY);
            if (!oursHides && !theirsHides) continue;   // a block both sides show cannot be a false hide
            rays++;
            float ez = field.At(ex, ey) + s.EyeHeight, tz = field.At(tx, ty);
            float rx = tx - ex, ry = ty - ey;
            float len = MathF.Max(MathF.Abs(rx), MathF.Abs(ry));
            bool clear = true;
            if (len >= 1f)
            {
                float ux = rx / len, uy = ry / len, rise = tz - ez;
                int steps = (int)len;
                for (int k = 1; k < steps; k++)
                {
                    float d = k;
                    if (field.At(ex + ux * d, ey + uy * d) > ez + rise * (d / len) + s.Clearance) { clear = false; break; }
                }
            }
            if (!clear) continue;
            reached++;
            if (oursHides) ours++;
            if (theirsHides) theirs++;
        }
        return new FalseHideRow(cell.Worldspace, cell.X, cell.Y, rays, reached, ours, theirs);
    }

    private static int FloorDiv(int a, int b)
    {
        int q = a / b;
        if (a % b != 0 && (a < 0) != (b < 0)) q--;
        return q;
    }

    /// <summary>Stable seed of a cell's rays: the world name (case folded), then the grid position.</summary>
    private static ulong Seed(string world, int x, int y)
    {
        ulong h = 14695981039346656037ul;
        foreach (char c in world.ToLowerInvariant()) { h ^= c; h *= 1099511628211ul; }
        h ^= (uint)x;
        h *= 1099511628211ul;
        h ^= (uint)y;
        return h;
    }

    /// <summary>A fixed generator: the same seed gives the same rays on every run, which is what makes the false-hide count a before/after measurement instead of sampling noise.</summary>
    private sealed class SplitMix(ulong seed)
    {
        private ulong _state = seed;

        public ulong Next()
        {
            ulong z = _state += 0x9E3779B97F4A7C15ul;
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9ul;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EBul;
            return z ^ (z >> 31);
        }

        /// <summary>Uniform in [0, 1).</summary>
        public double Unit() => (Next() >> 11) * (1.0 / 9007199254740992.0);

        /// <summary>Uniform in [min, max).</summary>
        public int Range(int min, int max) => min + (int)(Unit() * (max - min));
    }

    /// <summary>The ground the rays walk: every cell's MHDT in the worldspace, one value per 128 units, interpolated as OcclusionCalculator.GroundAt does.</summary>
    private sealed class GroundField
    {
        private readonly float[] _heights;
        private readonly int _x0, _y0, _width, _height;
        private readonly float _unknown;

        public GroundField(IReadOnlyList<(int X, int Y, MaxHeightData Data)> cells, float unknown)
        {
            _unknown = unknown;
            int minX = cells.Min(c => c.X), maxX = cells.Max(c => c.X);
            int minY = cells.Min(c => c.Y), maxY = cells.Max(c => c.Y);
            _x0 = minX * MaxHeightData.Sides;
            _y0 = minY * MaxHeightData.Sides;
            _width = (maxX - minX + 1) * MaxHeightData.Sides;
            _height = (maxY - minY + 1) * MaxHeightData.Sides;
            _heights = new float[_width * _height];
            Array.Fill(_heights, OcclusionGrid.Unknown);
            foreach (var (x, y, data) in cells)
                for (int j = 0; j < MaxHeightData.Sides; j++)
                    for (int i = 0; i < MaxHeightData.Sides; i++)
                        _heights[((y - minY) * MaxHeightData.Sides + j) * _width + (x - minX) * MaxHeightData.Sides + i] = data.HeightAt(i, j);
        }

        public int Width => _width;
        public int Height => _height;

        /// <summary>The ground at a whole sample of the world, or the worldspace's default height outside the cells that have MHDT.</summary>
        private float Sample(int x, int y)
        {
            int gx = x - _x0, gy = y - _y0;
            if ((uint)gx >= (uint)_width || (uint)gy >= (uint)_height) return _unknown;
            float h = _heights[gy * _width + gx];
            return h > OcclusionGrid.Unknown ? h : _unknown;
        }

        /// <summary>The ground at a fractional sample position, interpolated from its four neighbours.</summary>
        public float At(float x, float y)
        {
            int x0 = (int)MathF.Floor(x), y0 = (int)MathF.Floor(y);
            float fx = x - x0, fy = y - y0;
            float a = Sample(x0, y0), b = Sample(x0 + 1, y0), c = Sample(x0, y0 + 1), d = Sample(x0 + 1, y0 + 1);
            float top = a + (b - a) * fx, bottom = c + (d - c) * fx;
            return top + (bottom - top) * fy;
        }
    }
}
