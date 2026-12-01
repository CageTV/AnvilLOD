using System.Collections.Concurrent;
using System.Numerics;
using AnvilLOD.Core.Pipeline;
using AnvilLOD.Core.World;
using AnvilLOD.Meshes.Nif;

namespace AnvilLOD.Plugins;

/// <summary>
/// The water surface xLODGen already drew for a cell, read out of its own terrain LOD quads (<c>meshes\terrain\&lt;worldspace&gt;
/// \&lt;worldspace&gt;.&lt;level&gt;.x.y.btr</c>). Reading the LOD is the only sure answer to "is there water at that distance once the
/// stand-in is gone": on the 2026-12-01 list the 18 cells the pond rule drops in all carry water at the cell's own height at every level
/// but one (Tamriel -13,-17, three Water1024 sheets 438 above a cell water of -1,400), and that cell is dry at all four levels even though
/// its landscape reaches 212 units above that water - a gap in the LOD output that the pond sheets were covering up.
/// <para>
/// Every level xLODGen wrote is read, not just LOD4: a panel removed from LOD4 but still drawn at LOD8/LOD16 would pop back in at mid
/// distance, so the rule only lets a sheet go when each level draws that cell's water too. The water is the shape xLODGen writes with no
/// shader at all (a shaderless <c>BSSubIndexTriShape</c> at LOD4, a shaderless <c>BSTriShape</c> at the coarser levels); a quad with no
/// such shape, or a quad that cannot be opened, proves nothing, so the panel stays and the unreadable quad is named for the log.
/// </para>
/// <para>
/// Coarser quads merge every water cell of a wide area into one shape whose vertices sit at several heights, so a bounding box says
/// nothing. Coverage is sampled instead: five by five points across the cell, each of which has to land on a water triangle at the
/// cell's own water height.
/// </para>
/// </summary>
public sealed class TerrainLodWater
{
    /// <summary>The levels xLODGen writes: one quad spans this many cells each way (<c>tamriel.4</c> ... <c>tamriel.32</c>).</summary>
    private static readonly int[] Levels = [4, 8, 16, 32];

    /// <summary>
    /// How far a sampled LOD water height may sit from the cell's own water and still be that surface. Measured on the 2026-12-01 list:
    /// LOD4, 8, 16 and 32 all put their vertices on the cell's XCLW exactly, so this only absorbs vertex rounding.
    /// </summary>
    private const float Tolerance = 64f;

    private readonly IAssetSource _assets;
    private readonly ConcurrentDictionary<(string Ws, int Level, int X, int Y), IReadOnlyList<Chunk>?> _quads = new();

    public TerrainLodWater(IAssetSource assets) => _assets = assets;

    /// <summary>
    /// Whether a cell's water is drawn at every level, and - when that could not be read at all - which quad was missing. A missing
    /// quad is not proof of water, so the caller keeps the panel and can report that the rule has gone quiet there.
    /// </summary>
    public readonly record struct Coverage(bool Covered, string? MissingQuad);

    /// <summary>The quad index whose cells a coordinate falls in: at level 4 quad -4 holds cells -16..-13, so this floors, never truncates.</summary>
    private static int FloorTo(int cell, int level) => (int)MathF.Floor(cell / (float)level);

    /// <summary>One water chunk of a quad, in the quad's own coordinates (0 at its corner, one cell = 4,096 units).</summary>
    private sealed class Chunk(Vector3[] verts, int[] tris)
    {
        public Vector3[] Verts { get; } = verts;
        public int[] Tris { get; } = tris;
    }

    /// <summary>Whether the terrain LOD draws this cell's water over the whole cell at the cell's own height, at every level.</summary>
    public Coverage Covers(string worldspace, CellCoord cell, float water)
    {
        var ws = worldspace.ToLowerInvariant();
        foreach (var level in Levels)
        {
            var quad = new CellCoord(FloorTo(cell.X, level) * level, FloorTo(cell.Y, level) * level);
            var path = QuadPath(ws, level, quad);
            if (_quads.GetOrAdd((ws, level, quad.X, quad.Y), _ => Read(path)) is not { } chunks)
                return new(false, path);   // no proof: the caller keeps the panel and reports this quad
            float x0 = (cell.X - quad.X) * CellCoord.CellSize, y0 = (cell.Y - quad.Y) * CellCoord.CellSize;
            if (!Drawn(chunks, x0, x0 + CellCoord.CellSize, y0, y0 + CellCoord.CellSize, water))
                return new(false, null);   // this level draws no water over the cell
        }
        return new(true, null);
    }

    private static string QuadPath(string ws, int level, CellCoord quad) =>
        $"meshes\\terrain\\{ws}\\{ws}.{level}.{quad.X}.{quad.Y}.btr";

    private IReadOnlyList<Chunk>? Read(string path)
    {
        if (!_assets.TryOpen(path, out var stream)) return null;
        byte[] bytes;
        using (stream)
        {
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            bytes = buffer.ToArray();
        }

        NifFile nif;
        try { nif = NifFile.Read(bytes); }
        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or ArgumentException) { return null; }

        var chunks = new List<Chunk>();
        try
        {
            foreach (var block in nif.Blocks)
            {
                if (block.Type is not ("BSTriShape" or "BSSubIndexTriShape")) continue;
                var r = nif.ReaderFor(block);
                if (TryReadShape(ref r, out var chunk)) chunks.Add(chunk);
            }
        }
        catch (Exception ex) when (ex is IndexOutOfRangeException or ArgumentOutOfRangeException or InvalidDataException) { }
        return chunks;
    }

    /// <summary>Reads one shape far enough to know whether it is an unshaded (water) chunk, and its triangles.</summary>
    private static bool TryReadShape(ref NifSpanReader r, out Chunk chunk)
    {
        chunk = null!;
        r.I32();                                         // name
        r.Skip((int)r.U32() * 4);                        // extra data refs
        r.I32();                                         // controller
        r.U32();                                         // flags
        float tx = r.F32(), ty = r.F32(), tz = r.F32();  // translation
        r.Skip(36);                                      // rotation (LOD quads only ever use identity)
        float scale = r.F32();
        r.I32();                                         // collision
        r.Skip(16);                                      // bounding sphere
        int skin = r.I32();
        int shader = r.I32();
        r.I32();                                         // alpha property
        ulong desc = r.U64();
        int tris = r.U16();
        int verts = r.U16();
        r.U32();                                         // vertex data size
        int stride = (int)(desc & 0xF) * 4;
        if (skin >= 0 || shader >= 0 || tris == 0 || verts == 0 || stride < 12) return false;
        if (scale <= 0f) scale = 1f;

        var positions = new Vector3[verts];
        for (int i = 0; i < verts; i++)
        {
            positions[i] = new Vector3(r.F32() * scale + tx, r.F32() * scale + ty, r.F32() * scale + tz);
            r.Skip(stride - 12);
        }
        var indices = new int[tris * 3];
        for (int i = 0; i < indices.Length; i++) indices[i] = r.U16();
        if (indices.Any(i => i >= verts)) return false;
        chunk = new Chunk(positions, indices);
        return true;
    }

    /// <summary>
    /// Whether water at <paramref name="water"/> covers the whole cell: five by five points spread across it, each landing on a water
    /// triangle at that height. Sampling rather than the chunk's box, because a coarser quad's water chunk merges cells at many heights.
    /// </summary>
    private static bool Drawn(IReadOnlyList<Chunk> chunks, float x0, float x1, float y0, float y1, float water)
    {
        const int Samples = 5;
        float dx = (x1 - x0) / Samples, dy = (y1 - y0) / Samples;
        for (int j = 0; j < Samples; j++)
            for (int i = 0; i < Samples; i++)
                if (!TryHeight(chunks, x0 + (i + 0.5f) * dx, y0 + (j + 0.5f) * dy, out float z)
                    || MathF.Abs(z - water) > Tolerance)
                    return false;
        return true;
    }

    /// <summary>The height of the water triangle under a quad-local point, if there is one.</summary>
    private static bool TryHeight(IReadOnlyList<Chunk> chunks, float px, float py, out float z)
    {
        foreach (var chunk in chunks)
        {
            var v = chunk.Verts;
            var t = chunk.Tris;
            for (int i = 0; i < t.Length; i += 3)
            {
                var a = v[t[i]];
                var b = v[t[i + 1]];
                var c = v[t[i + 2]];
                float det = (b.X - a.X) * (c.Y - a.Y) - (c.X - a.X) * (b.Y - a.Y);
                if (MathF.Abs(det) < 1e-3f) continue;
                float u = ((px - a.X) * (c.Y - a.Y) - (c.X - a.X) * (py - a.Y)) / det;
                float w = ((b.X - a.X) * (py - a.Y) - (px - a.X) * (b.Y - a.Y)) / det;
                if (u < -1e-4f || w < -1e-4f || u + w > 1.0001f) continue;
                z = a.Z + u * (b.Z - a.Z) + w * (c.Z - a.Z);
                return true;
            }
        }
        z = 0f;
        return false;
    }
}
