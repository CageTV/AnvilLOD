using System.Collections.Concurrent;

namespace AnvilLOD.Core.Occlusion;

/// <summary>How the occlusion is worked out.</summary>
/// <param name="RadiusCells">Blocks farther than this from the cell are never visible (the engine draws about 100 cells).</param>
/// <param name="Clearance">Units of margin added to the line of sight, on top of a ray walked through the interpolated height field (see Sees).
/// It covers only what a 128-unit grid cannot show - a crest between samples, a wall a little taller than the sample that stands for it - and no
/// discretisation error: with the interpolated ray a few hundred units do what 3072 did for the nearest-sample march, which is why 3072 was hiding
/// far less than the geometry allows. Checked against xLODGen's own result on Tamriel (all points of a block and of the observer's cell tried, cells
/// with no height data never hidden): of the blocks xLODGen shows, about 0.01% of the 4-cell blocks and 0.2% of the 8-cell quads were hidden at 3072.
/// Lower values hide more and are likelier to hide something that should be seen. Measured on a 619-plugin list (57,608 cells, mean visible 4-cell blocks
/// per cell): 3072 gave 1,315, 512 gave 1,184 and 256 gave 1,161 - and 256 was the faster run of the two, so the margin is no longer where the distance
/// to DynDOLOD's 500 lies.</param>
/// <param name="SamplesPerCellSide">Sample points per cell side, for the observer and the target (2 = 4 points per cell, xLODGen's quality 2).</param>
/// <param name="EyeHeight">Height of the observer above the ground it stands on (a person's eye is about 120 units up; 0 = the ground itself).
/// Until 0.2.86 the eye sat on the highest thing in the sample instead - a tree crown, a roof, a tower - so in any cell holding one, the camera was above
/// every wall in the cell and looked over it. That is why the map hid so little behind walls and ridges: on the 619-plugin list it left 1,184 of 4,096
/// blocks per cell visible where DynDOLOD leaves 500, and the hiding that did happen moved with the cell rather than with the geometry.</param>
/// <param name="BlockTargetPoints">How many target points a 4-cell block gets (0 or 1 = a single point, the block's highest). They are spread over the block, one per sector:
/// a block is drawn as a whole, so a set of only its highest points clusters on one feature (a long wall, a peak) and then that feature's own bulk
/// hides the block, because the ray to the far end of a flat top runs along that same top.</param>
/// <param name="EyePoints">How many of the observer cell's sample points are tried (0 = all of them, the highest first).</param>
/// <param name="ObjectsBlock">Whether the object LOD (buildings, rocks, trees) standing on the landscape blocks the view, not only the bare landscape.
/// DynDOLOD's occlusion works from a height map that holds object LOD (<c>LODGenHeightMap=1</c>), and landscape-only blocking left far more of the map
/// visible than it does. Off by default since 0.2.87: measured on the 619-plugin list, letting objects block took the cells that cull the block they
/// stand on from 30.3% to 40.3%, and the 8-cell patches hidden as a whole from 540 to 584 of 1,024 per cell; in the game (2026-11-30) that is what put
/// region-sized holes in the landscape LOD, because a rock, a tree card or a building raised over its whole footprint is a wall to an eye 128 units off
/// the ground. Opt in on the command line with <c>--occlusion-objects-block</c>.</param>
/// <param name="MeshCover">Whether the object LOD blocks as its own rasterized geometry (<see cref="OcclusionGrid.Cover"/>) rather than as the
/// rectangle of its footprint. P3: a footprint column stands for the mesh, so a 60 m tower blocks a 120 m wide wall from the ground to its tip and
/// an arch or a windmill becomes a slab, which over-hides what is visible beside it and was the reason <c>ObjectsBlock</c> had to be turned off after
/// the 2026-11-30 report. The cover layer is the same height field with each mesh's triangles drawn into it, so a blocker stands where its geometry
/// is; <see cref="Top"/> still gives the eye and the targets their heights. Off by default - opt in with <c>--occlusion-mesh-cover</c> - so it can be
/// measured against the landscape-only and footprint modes on the same scan. Implies object blocking; <c>ObjectsBlock</c> is ignored when it is on.</param>
public sealed record OcclusionSettings(int RadiusCells = 100, float Clearance = 512f, int SamplesPerCellSide = 2, float EyeHeight = 128f,
    int BlockTargetPoints = 32, int EyePoints = 0, bool ObjectsBlock = false, bool MeshCover = false)
{
    public string Fingerprint => $"occ:r{RadiusCells}:c{Clearance:0}:s{SamplesPerCellSide}:e{EyeHeight:0}:{BlockTargetPoints}:{EyePoints}:o{(ObjectsBlock ? 1 : 0)}:m{(MeshCover ? 1 : 0)}";
}

/// <summary>
/// Works out which LOD blocks can be seen from each cell, from a height grid, and packs it as TVDT data (see <see cref="TvdtData"/>).
/// A block is visible when some sample point of the observer cell has a clear straight line to some sample point of some cell of the
/// block. Eye, target and the ground in between all use the highest thing in their sample (landscape, or the object LOD standing on it - see
/// <see cref="OcclusionSettings.ObjectsBlock"/>). Fitted to,
/// and compared against, xLODGen's own output: see <see cref="OcclusionSettings"/>.
/// </summary>
public sealed class OcclusionCalculator
{
    private readonly OcclusionGrid _grid;
    private readonly int _originX, _originY;       // south-west cell of the worldspace's .lod file
    private readonly OcclusionSettings _settings;
    private readonly int _sub;                       // samples per sub-area side
    private readonly Block?[] _blocks = new Block?[TvdtData.LeavesPerSide * TvdtData.LeavesPerSide];
    private float[]? _meshCover;                    // terrain and cover combined, built on first use (see OccluderField)

    private sealed record Block(float[] X, float[] Y, float[] H, bool Complete);

    public OcclusionCalculator(OcclusionGrid grid, int lodOriginCellX, int lodOriginCellY, OcclusionSettings? settings = null)
    {
        _grid = grid;
        _originX = lodOriginCellX;
        _originY = lodOriginCellY;
        _settings = settings ?? new OcclusionSettings();
        int n = Math.Clamp(_settings.SamplesPerCellSide, 1, 4);
        _sub = OcclusionGrid.SamplesPerCell / n;
        for (int by = 0; by < TvdtData.LeavesPerSide; by++)
            for (int bx = 0; bx < TvdtData.LeavesPerSide; bx++)
                _blocks[by * TvdtData.LeavesPerSide + bx] = BuildBlock(bx, by);
    }

    private Block BuildBlock(int bx, int by)
    {
        var pts = new List<(float x, float y, float h)>();
        int cells = 0, withData = 0;
        for (int cj = 0; cj < 4; cj++)
            for (int ci = 0; ci < 4; ci++)
            {
                int cx = _originX + bx * 4 + ci, cy = _originY + by * 4 + cj;
                cells++; if (_grid.HasData(cx, cy)) withData++;
                pts.AddRange(SamplePoints(cx, cy));
            }
        int gx = (_originX + bx * 4 - _grid.CellX0) * OcclusionGrid.SamplesPerCell, gy = (_originY + by * 4 - _grid.CellY0) * OcclusionGrid.SamplesPerCell;
        int size = 4 * OcclusionGrid.SamplesPerCell;
        var (x, y, h) = SpreadTargets(pts, gx, gy, gx + size, gy + size, SectorsPerSide(_settings.BlockTargetPoints));
        return new Block(x, y, h, withData == cells);
    }

    /// <summary>
    /// One target per sector of a perSide x perSide grid over the block, the highest sample in each, ordered highest first so the search for a visible
    /// point ends sooner. Covering the block matters more than taking its highest points: a block whose targets all sit on one wall or peak hides itself,
    /// because the ray to the far end of a flat top runs along that top and reads its own bulk as an obstruction. With one point per sector the near
    /// edge of the feature is always among the targets, and the block stays visible for the reason it is drawn at all.
    /// </summary>
    private static (float[] X, float[] Y, float[] H) SpreadTargets(List<(float x, float y, float h)> pts, float x0, float y0, float x1, float y1, int perSide)
    {
        var best = new (float x, float y, float h)[perSide * perSide];
        var seen = new bool[perSide * perSide];
        float w = MathF.Max(1f, x1 - x0), d = MathF.Max(1f, y1 - y0);
        foreach (var p in pts)
        {
            int sx = Math.Clamp((int)((p.x - x0) / w * perSide), 0, perSide - 1);
            int sy = Math.Clamp((int)((p.y - y0) / d * perSide), 0, perSide - 1);
            int at = sy * perSide + sx;
            if (!seen[at] || p.h > best[at].h) { best[at] = p; seen[at] = true; }
        }
        var chosen = new List<(float x, float y, float h)>();
        for (int i = 0; i < best.Length; i++) if (seen[i]) chosen.Add(best[i]);
        chosen.Sort((a, b) => b.h.CompareTo(a.h));
        return (chosen.Select(p => p.x).ToArray(), chosen.Select(p => p.y).ToArray(), chosen.Select(p => p.h).ToArray());
    }

    private static int SectorsPerSide(int count) => Math.Clamp((int)MathF.Ceiling(MathF.Sqrt(Math.Max(1, count))), 1, 16);

    /// <summary>
    /// An object belongs to the LOD block its origin is in, and the block is drawn or hidden as a whole, mesh and all. A big object (a mountain)
    /// reaches into the blocks around it, so the block that owns it must count as visible when any part of it can be seen, not only when its own
    /// cells can. This adds, for every object whose footprint leaves the 4-cell block that owns it, the part of the footprint outside that block
    /// (corners and edge middles, at the object's top) to the targets of the block. Call it before computing any cell.
    /// </summary>
    public void AddOwnedTargets(IEnumerable<(float X, float Y, float Radius, float Top)> objects)
    {
        var extra = new List<(float x, float y, float h)>?[_blocks.Length];
        foreach (var (wx, wy, radius, top) in objects)
        {
            int cellX = (int)MathF.Floor(wx / 4096f) - _originX, cellY = (int)MathF.Floor(wy / 4096f) - _originY;
            if (cellX < 0 || cellY < 0) continue;
            const int span = 4;
            int qx = cellX / span, qy = cellY / span;
            if (qx >= TvdtData.LeavesPerSide || qy >= TvdtData.LeavesPerSide) continue;
            float minX = (_originX + qx * span) * 4096f, minY = (_originY + qy * span) * 4096f, maxX = minX + span * 4096f, maxY = minY + span * 4096f;
            if (wx - radius >= minX && wx + radius < maxX && wy - radius >= minY && wy + radius < maxY) continue;   // inside its own block: its cells already show it
            var list = extra[qy * TvdtData.LeavesPerSide + qx] ??= new List<(float, float, float)>();
            foreach (var (dx, dy) in SpillOffsets)
            {
                float px = wx + dx * radius, py = wy + dy * radius;
                if (px >= minX && px < maxX && py >= minY && py < maxY) continue;
                list.Add((px / OcclusionGrid.SampleSize - _grid.CellX0 * OcclusionGrid.SamplesPerCell, py / OcclusionGrid.SampleSize - _grid.CellY0 * OcclusionGrid.SamplesPerCell, top));
            }
        }
        for (int i = 0; i < _blocks.Length; i++)
        {
            if (extra[i] is not { Count: > 0 } add || _blocks[i] is not { } b) continue;
            _blocks[i] = new Block(b.X.Concat(add.Select(a => a.x)).ToArray(), b.Y.Concat(add.Select(a => a.y)).ToArray(), b.H.Concat(add.Select(a => a.h)).ToArray(), b.Complete);
        }
    }

    private static readonly (float, float)[] SpillOffsets = [(-1, -1), (0, -1), (1, -1), (-1, 0), (1, 0), (-1, 1), (0, 1), (1, 1)];

    /// <summary>The sample points of a cell: the sample grid position (in samples, relative to the grid) and the highest height in the sub-area.</summary>
    private IEnumerable<(float x, float y, float h)> SamplePoints(int cellX, int cellY)
    {
        int gx = (cellX - _grid.CellX0) * OcclusionGrid.SamplesPerCell, gy = (cellY - _grid.CellY0) * OcclusionGrid.SamplesPerCell;
        int n = OcclusionGrid.SamplesPerCell / _sub;
        for (int j = 0; j < n; j++)
            for (int i = 0; i < n; i++)
            {
                float best = float.MinValue;
                for (int y = 0; y < _sub; y++)
                    for (int x = 0; x < _sub; x++)
                    {
                        float h = _grid.TopAt(gx + i * _sub + x, gy + j * _sub + y);
                        if (h > best) best = h;
                    }
                yield return (gx + i * _sub + _sub / 2f, gy + j * _sub + _sub / 2f, best);
            }
    }

    /// <summary>
    /// The observer in each sub-area of a cell: the ground there plus <see cref="OcclusionSettings.EyeHeight"/>. The ground, not the highest thing standing
    /// on it. With the eye on the cell's tallest tree, roof or tower, nothing in that cell was ever behind anything - a wall only hides what is below the
    /// eye that looks past it.
    /// </summary>
    private IEnumerable<(float x, float y, float h)> EyePoints(int cellX, int cellY)
    {
        int gx = (cellX - _grid.CellX0) * OcclusionGrid.SamplesPerCell, gy = (cellY - _grid.CellY0) * OcclusionGrid.SamplesPerCell;
        int n = OcclusionGrid.SamplesPerCell / _sub;
        for (int j = 0; j < n; j++)
            for (int i = 0; i < n; i++)
            {
                float best = float.MinValue;
                for (int y = 0; y < _sub; y++)
                    for (int x = 0; x < _sub; x++)
                    {
                        float h = _grid.TerrainAt(gx + i * _sub + x, gy + j * _sub + y);
                        if (h > best) best = h;
                    }
                yield return (gx + i * _sub + _sub / 2f, gy + j * _sub + _sub / 2f, best + _settings.EyeHeight);
            }
    }

    /// <summary>The TVDT of one exterior cell. A cell without height data gets none: ask only for cells the grid knows.</summary>
    public TvdtData Compute(int cellX, int cellY)
    {
        var eyeList = EyePoints(cellX, cellY);
        var eyes = (_settings.EyePoints > 0 ? eyeList.OrderByDescending(e => e.h).Take(_settings.EyePoints) : eyeList).ToArray();
        var tvdt = new TvdtData { Lead = 3 };
        int side = TvdtData.LeavesPerSide;
        double cx = cellX + 0.5, cy = cellY + 0.5;
        int ownX = (cellX - _originX) / 4, ownY = (cellY - _originY) / 4;
        var leaf = new bool[side, side];
        for (int by = 0; by < side; by++)
            for (int bx = 0; bx < side; bx++)
            {
                double dx = _originX + bx * 4 + 2 - cx, dy = _originY + by * 4 + 2 - cy;
                if (Math.Max(Math.Abs(dx), Math.Abs(dy)) > _settings.RadiusCells) continue;   // a square, like xLODGen's: its corners are about 140 cells away
                var block = _blocks[by * side + bx]!;
                bool visible;
                if (bx == ownX && by == ownY) visible = true;
                else if (!block.Complete) visible = true;          // cells with no height data (open sea, LOD-only land): nothing is known about what stands there, so it is never hidden
                else visible = Sees(eyes, block, _settings.Clearance);
                leaf[bx, by] = visible;
            }
        if (ownX is >= 0 and < TvdtData.LeavesPerSide && ownY is >= 0 and < TvdtData.LeavesPerSide) leaf[ownX, ownY] = true;

        for (int by = 0; by < side; by++)
            for (int bx = 0; bx < side; bx++)
                if (leaf[bx, by]) tvdt.SetLeaf(bx, by, true);

        // The verdict of the game (2026-11-30): a zero at a coarse level switches off a whole patch of LOD at once, which is what put region-sized holes
        // in the landscape and made distant peaks appear late. So the quads are written visible and only the leaves cull, which is the structure of every
        // file before 0.2.81. Nothing is computed for them any more: the union loop that used to fill them in (2026-11-30) was dead, as was the quad ray
        // test before it, because this call overwrote both.
        tvdt.ShowAllCoarse();

        return tvdt;
    }

    /// <summary>How far apart the ray is sampled, in grid samples: one step per sample (128 units), the finest thing the field knows.</summary>
    private const float RayStep = 1f;

    /// <summary>The height of the field at a fractional sample position, interpolated from its four neighbours.</summary>
    private float GroundAt(float[] field, int w, int h, float x, float y)
    {
        int x0 = (int)MathF.Floor(x), y0 = (int)MathF.Floor(y);
        float fx = x - x0, fy = y - y0;
        float a = Sample(field, w, h, x0, y0), b = Sample(field, w, h, x0 + 1, y0);
        float c = Sample(field, w, h, x0, y0 + 1), d = Sample(field, w, h, x0 + 1, y0 + 1);
        float top = a + (b - a) * fx, bottom = c + (d - c) * fx;
        return top + (bottom - top) * fy;
    }

    private float Sample(float[] field, int w, int h, int x, int y)
    {
        if ((uint)x >= (uint)w || (uint)y >= (uint)h) return _grid.DefaultHeight;
        float v = field[y * w + x];
        return v > OcclusionGrid.Unknown ? v : _grid.DefaultHeight;
    }

    /// <summary>
    /// What blocks the view: the rasterized object LOD over the landscape when <see cref="OcclusionSettings.MeshCover"/> is on, the footprint tops
    /// when <see cref="OcclusionSettings.ObjectsBlock"/> is, the bare landscape otherwise. The combined field is built once and cached: it is a
    /// <c>max</c> per sample, so the ray walk is the same walk over one more array.
    /// </summary>
    private float[] OccluderField()
    {
        if (!_settings.MeshCover) return _settings.ObjectsBlock ? _grid.Top : _grid.Terrain;
        if (_meshCover is not null) return _meshCover;
        var f = new float[_grid.Terrain.Length];
        for (int i = 0; i < f.Length; i++) f[i] = MathF.Max(_grid.Terrain[i], _grid.Cover[i]);
        return _meshCover = f;
    }

    /// <summary>
    /// Whether any ray from one of the cell's eyes to one of the block's target points clears the field. The cost is the product of what has to be
    /// tried and how far it walks: up to 36 targets x 4 eyes = ~144 rays per block, one block per 4-cell leaf inside the +/-100-cell square, and a
    /// hidden block - most of them, and on a full-size grid all of them, because an entire 128 x 128 map then sits inside the radius with no
    /// incomplete leaf to skip - walks every one of those rays end to end, one 128-unit step at a time. A cell in the middle of a full grid therefore
    /// reads on the order of 1,000 blocks x 144 rays x ~1,700 steps, some hundreds of millions of field samples; that product, not any single slow
    /// line, is why such a cell costs CPU-seconds where a cell of a small grid (most of its radius out of the grid, so skipped for free) costs
    /// milliseconds. Anything that makes this cheaper has to cut the product - fewer rays (early exit already does that for visible blocks) or fewer
    /// steps per ray (a max-mip walk instead of one sample at a time).
    /// </summary>
    private bool Sees((float x, float y, float h)[] eyes, Block block, float clearance)
    {
        // Why the object LOD blocks too: DynDOLOD's occlusion is worked out from a height map that includes it (DynDOLOD_SSE.ini, LODGenHeightMap=1), so
        // landscape alone hid far less than DynDOLOD does (1,372 visible 4-cell blocks per cell against its 500). The MHDT is NOT built this way - see
        // BuildMaxHeight, where object tops made loaded buildings disappear.
        var terrain = OccluderField();
        int w = _grid.Width, h = _grid.Height;
        for (int t = 0; t < block.H.Length; t++)
        {
            float tx = block.X[t], ty = block.Y[t], th = block.H[t];
            foreach (var (ex, ey, eh) in eyes)
            {
                float dx = tx - ex, dy = ty - ey;
                float len = MathF.Max(MathF.Abs(dx), MathF.Abs(dy));
                if (len < 1f) return true;
                float sx = dx / len, sy = dy / len, rise = th - eh;
                // The line of sight is walked through the field instead of being compared with the samples nearest to it: a nearest-sample read puts the
                // surface up to half a sample off along its slope, and the margin had to cover that everywhere, not only where a crest is. Interpolated,
                // the ray meets the surface where the surface is, so the clearance left to find is the grid's own blind spot, not a discretisation error.
                int steps = (int)(len / RayStep);
                bool clear = true;
                for (int s = 1; s < steps; s++)
                {
                    float d = s * RayStep;
                    if (GroundAt(terrain, w, h, ex + sx * d, ey + sy * d) > eh + rise * (d / len) + clearance) { clear = false; break; }
                }
                if (clear) return true;
            }
        }
        return false;
    }

    /// <summary>Computes every listed cell, using all cores. Cells outside the grid's data are skipped.</summary>
    public IReadOnlyDictionary<(int X, int Y), TvdtData> ComputeMany(IEnumerable<(int X, int Y)> cells, IProgress<int>? progress = null, CancellationToken ct = default)
    {
        var list = cells.Where(c => _grid.HasData(c.X, c.Y)).ToList();
        var result = new ConcurrentDictionary<(int X, int Y), TvdtData>();
        int done = 0;
        Parallel.ForEach(list, new ParallelOptions { CancellationToken = ct }, c =>
        {
            result[c] = Compute(c.X, c.Y);
            progress?.Report(Interlocked.Increment(ref done));
        });
        return result;
    }

    /// <summary>
    /// The cell's MHDT: a base height (a multiple of 128 at or below the lowest point) and a 32 x 32 grid of steps of 128 above it, stored
    /// with X as the major index (<c>bytes[x * 32 + y]</c>). Built from the bare landscape only, like the vanilla MHDT
    /// and xLODGen's (objects and trees are NOT added): with them added, the cell's "highest point" sat 1.7 km above the ground on average
    /// and real buildings in loaded cells vanished (BOS-swapped farmhouses at Falkreath and Pinewatch, 2026-11-16). Rounded up to a step.
    /// </summary>
    public static (float Offset, byte[] Steps) BuildMaxHeight(OcclusionGrid grid, int cellX, int cellY)
    {
        int gx = (cellX - grid.CellX0) * OcclusionGrid.SamplesPerCell, gy = (cellY - grid.CellY0) * OcclusionGrid.SamplesPerCell;
        float min = float.MaxValue;
        for (int j = 0; j < 32; j++)
            for (int i = 0; i < 32; i++)
            {
                float h = grid.Terrain[(gy + j) * grid.Width + gx + i];
                if (h > OcclusionGrid.Unknown && h < min) min = h;
            }
        if (min == float.MaxValue) return (0f, new byte[1024]);
        float offset = MathF.Floor(min / OcclusionGrid.SampleSize) * OcclusionGrid.SampleSize;
        var steps = new byte[1024];
        for (int i = 0; i < 32; i++)
            for (int j = 0; j < 32; j++)
            {
                float h = grid.Terrain[(gy + j) * grid.Width + gx + i];
                float s =h > OcclusionGrid.Unknown ? MathF.Ceiling((h - offset) / OcclusionGrid.SampleSize) : 0f;
                steps[i * 32 + j] = (byte)Math.Clamp(s, 0f, 255f);
            }
        return (offset, steps);
    }
}
