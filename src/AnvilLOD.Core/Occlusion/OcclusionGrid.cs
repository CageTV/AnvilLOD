using System.Numerics;

namespace AnvilLOD.Core.Occlusion;

/// <summary>
/// Heights of a worldspace sampled every 128 units (32 x 32 samples per cell), the resolution xLODGen's occlusion works at. Three layers:
/// <see cref="Terrain"/> is the bare landscape and is what blocks the view; <see cref="Top"/> is the highest thing in the sample (landscape or
/// object LOD, trees included) and is what is looked from and looked at; <see cref="Cover"/> is the object LOD's own geometry rasterized into
/// the same samples, so a blocker stands where its mesh is instead of over the whole rectangle of its footprint.
/// Samples outside the known area hold <see cref="Unknown"/>.
/// </summary>
public sealed class OcclusionGrid
{
    public const int SamplesPerCell = 32;
    public const float SampleSize = 128f;
    public const float Unknown = -19000f;

    public int CellX0 { get; }
    public int CellY0 { get; }
    public int CellsX { get; }
    public int CellsY { get; }
    public int Width => CellsX * SamplesPerCell;
    public int Height => CellsY * SamplesPerCell;

    /// <summary>Row = sample Y counted from the south edge, column = sample X from the west edge.</summary>
    public float[] Terrain { get; }
    public float[] Top { get; }

    /// <summary>
    /// The highest point of the object LOD geometry itself in each sample (<see cref="RasterizeTriangle"/>), or <see cref="Unknown"/> where no
    /// mesh stands. Unlike <see cref="Top"/> it is not raised over an object's bounding rectangle, so a tower, an arch or a windmill blocks only
    /// where its triangles are: that is the P3 fix for a footprint column standing in for a mesh.
    /// </summary>
    public float[] Cover { get; }

    /// <summary>The height of everything the grid has no data for (open sea beyond the landscape): flat, at the worldspace's default water level.</summary>
    public float DefaultHeight { get; }

    public OcclusionGrid(int cellX0, int cellY0, int cellsX, int cellsY, float defaultHeight = -14000f)
    {
        DefaultHeight = defaultHeight;
        CellX0 = cellX0; CellY0 = cellY0; CellsX = cellsX; CellsY = cellsY;
        Terrain = new float[Width * Height];
        Top = new float[Width * Height];
        Cover = new float[Width * Height];
        Array.Fill(Terrain, Unknown);
        Array.Fill(Top, Unknown);
        Array.Fill(Cover, Unknown);
    }

    public bool Contains(int cellX, int cellY) => cellX >= CellX0 && cellY >= CellY0 && cellX < CellX0 + CellsX && cellY < CellY0 + CellsY;

    /// <summary>True when the cell's samples have been filled in.</summary>
    public bool HasData(int cellX, int cellY) =>
        Contains(cellX, cellY) && Terrain[((cellY - CellY0) * SamplesPerCell + SamplesPerCell / 2) * Width + (cellX - CellX0) * SamplesPerCell + SamplesPerCell / 2] > Unknown;

    /// <summary>Fills a cell from its 33 x 33 terrain vertices (row-major, row = Y): each sample is the highest of the four vertices around it.</summary>
    public void SetTerrain(int cellX, int cellY, ReadOnlySpan<float> vertices33)
    {
        if (vertices33.Length != 33 * 33) throw new ArgumentException("A cell has 33 x 33 height vertices.", nameof(vertices33));
        if (!Contains(cellX, cellY)) return;
        int gx = (cellX - CellX0) * SamplesPerCell, gy = (cellY - CellY0) * SamplesPerCell;
        for (int j = 0; j < SamplesPerCell; j++)
            for (int i = 0; i < SamplesPerCell; i++)
            {
                float a = vertices33[j * 33 + i], b = vertices33[j * 33 + i + 1], c = vertices33[(j + 1) * 33 + i], d = vertices33[(j + 1) * 33 + i + 1];
                float h = MathF.Max(MathF.Max(a, b), MathF.Max(c, d));
                int at = (gy + j) * Width + gx + i;
                Terrain[at] = h;
                if (Top[at] < h) Top[at] = h;
            }
    }

    /// <summary>The terrain height at a sample (grid coordinates), the default height where there is no data.</summary>
    public float TerrainAt(int x, int y)
    {
        if (x < 0 || y < 0 || x >= Width || y >= Height) return DefaultHeight;
        float h = Terrain[y * Width + x];
        return h > Unknown ? h : DefaultHeight;
    }

    public float TopAt(int x, int y)
    {
        if (x < 0 || y < 0 || x >= Width || y >= Height) return DefaultHeight;
        float h = Top[y * Width + x];
        return h > Unknown ? h : DefaultHeight;
    }

    /// <summary>The height of the object LOD geometry at a sample, or <see cref="Unknown"/> when no mesh stands there.</summary>
    public float CoverAt(int x, int y)
    {
        if (x < 0 || y < 0 || x >= Width || y >= Height) return Unknown;
        return Cover[y * Width + x];
    }

    /// <summary>Raises <see cref="Top"/> to at least <paramref name="height"/> over a world-space rectangle (an object's footprint).</summary>
    public void RaiseTop(float minX, float minY, float maxX, float maxY, float height)
    {
        int x0 = Math.Max(0, (int)MathF.Floor(minX / SampleSize) - CellX0 * SamplesPerCell);
        int x1 = Math.Min(Width - 1, (int)MathF.Floor(maxX / SampleSize) - CellX0 * SamplesPerCell);
        int y0 = Math.Max(0, (int)MathF.Floor(minY / SampleSize) - CellY0 * SamplesPerCell);
        int y1 = Math.Min(Height - 1, (int)MathF.Floor(maxY / SampleSize) - CellY0 * SamplesPerCell);
        for (int y = y0; y <= y1; y++)
            for (int x = x0; x <= x1; x++)
            {
                int at = y * Width + x;
                if (Terrain[at] > Unknown && Top[at] < height) Top[at] = height;
            }
    }

    /// <summary>Half a sample in grid units: how far a sample centre may be from a triangle and still carry it.</summary>
    private const float CoverReach = 0.5f;

    /// <summary>
    /// Rasterizes one triangle, in world units, into <see cref="Cover"/>: every sample whose centre is within half a sample of the triangle's
    /// projection gets the triangle's highest point, kept if it is the highest so far. Half a sample of reach is what lets a vertical face
    /// through - a wall's projection is a line with no area, and one sample is one number - without turning it back into a rectangle: the
    /// samples it covers are the ones it passes through, not the object's bounding box.
    /// Call it after the grid's terrain is filled (before the calculator is constructed).
    /// </summary>
    public void RasterizeTriangle(Vector3 a, Vector3 b, Vector3 c)
    {
        float ax = a.X / SampleSize - CellX0 * SamplesPerCell, ay = a.Y / SampleSize - CellY0 * SamplesPerCell;
        float bx = b.X / SampleSize - CellX0 * SamplesPerCell, by = b.Y / SampleSize - CellY0 * SamplesPerCell;
        float cx = c.X / SampleSize - CellX0 * SamplesPerCell, cy = c.Y / SampleSize - CellY0 * SamplesPerCell;
        float height = MathF.Max(a.Z, MathF.Max(b.Z, c.Z));
        if (!float.IsFinite(ax) || !float.IsFinite(ay) || !float.IsFinite(bx) || !float.IsFinite(by) || !float.IsFinite(cx) || !float.IsFinite(cy) || !float.IsFinite(height)) return;

        int x0 = Math.Max(0, (int)MathF.Floor(MathF.Min(ax, MathF.Min(bx, cx)) - CoverReach));
        int x1 = Math.Min(Width - 1, (int)MathF.Floor(MathF.Max(ax, MathF.Max(bx, cx)) + CoverReach));
        int y0 = Math.Max(0, (int)MathF.Floor(MathF.Min(ay, MathF.Min(by, cy)) - CoverReach));
        int y1 = Math.Min(Height - 1, (int)MathF.Floor(MathF.Max(ay, MathF.Max(by, cy)) + CoverReach));
        for (int y = y0; y <= y1; y++)
            for (int x = x0; x <= x1; x++)
            {
                float px = x + 0.5f, py = y + 0.5f;
                if (DistanceToTriangle(px, py, ax, ay, bx, by, cx, cy) > CoverReach) continue;
                int at = y * Width + x;
                if (Cover[at] < height) Cover[at] = height;
            }
    }

    /// <summary>Distance from a point to a triangle's projection: zero inside it, else the nearest of its three edges (a line still has a distance).</summary>
    private static float DistanceToTriangle(float px, float py, float ax, float ay, float bx, float by, float cx, float cy)
    {
        float d1x = bx - ax, d1y = by - ay, d2x = cx - ax, d2y = cy - ay;
        float det = d1x * d2y - d2x * d1y;
        if (MathF.Abs(det) > 1e-6f)
        {
            float wx = px - ax, wy = py - ay;
            float u = (wx * d2y - wy * d2x) / det, v = (d1x * wy - d1y * wx) / det;
            if (u >= 0f && v >= 0f && u + v <= 1f) return 0f;
        }
        return MathF.Min(DistanceToSegment(px, py, ax, ay, bx, by),
            MathF.Min(DistanceToSegment(px, py, bx, by, cx, cy), DistanceToSegment(px, py, cx, cy, ax, ay)));
    }

    private static float DistanceToSegment(float px, float py, float ax, float ay, float bx, float by)
    {
        float dx = bx - ax, dy = by - ay, len2 = dx * dx + dy * dy;
        float t = len2 <= 1e-12f ? 0f : Math.Clamp(((px - ax) * dx + (py - ay) * dy) / len2, 0f, 1f);
        float qx = ax + dx * t - px, qy = ay + dy * t - py;
        return MathF.Sqrt(qx * qx + qy * qy);
    }
}
