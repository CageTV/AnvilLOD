using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using AnvilLOD.Core.Pipeline;
using AnvilLOD.Core.World;
using AnvilLOD.Meshes;
using AnvilLOD.Meshes.Authoring;
using AnvilLOD.Meshes.Nif;

namespace AnvilLOD.Plugins;

/// <summary>
/// Stream, creek and pond water planes are grid objects the SKSE plugin draws beyond the loaded cells. Their LOD
/// twins (DynDOLOD Resources' <c>tundrastreamstraight01watera_dyndolod_lod.nif</c> and friends) are a single flat plane
/// with a <c>BSWaterShaderProperty</c>; drawn outside the engine's water system that shader comes out black. This writes,
/// for each such mesh, a stand-in into the output (<c>meshes\anvillod\water\...</c>) whose water planes use a lit,
/// alpha-blended "fake water" material (the one CS Water Mod's own stream twins use), and tells the plugin to draw
/// the stand-in. Every other shape of the mesh is carried over unchanged; the original mesh is never touched.
/// <para>
/// One exception, since 0.2.92: a flat pond sheet (Water1024 / Water2048) that fits inside its own cell and sits on the water that cell
/// already draws - at its height or a lip above it - is left out altogether, because a second flat surface there is the shelf seen near
/// Solitude. <see cref="TerrainLodWaterCovers"/> decides; streams, creeks, pools on a real shelf and sheets wider than a cell keep their
/// stand-in.
/// </para>
/// </summary>
public static class WaterStandIns
{
    public const string Folder = "anvillod\\water";

    /// <summary>Old mesh path (relative to Data\meshes, normalized) to the stand-in's path.</summary>
    public sealed record Result(IReadOnlyDictionary<string, string> Map, int Converted, int NoWaterShader, int Unreadable, IReadOnlyList<string> Names);

    /// <summary>
    /// Every mesh the SKSE plugin treats as a water plane (same rule as its <c>IsWaterMesh</c>: "water" in the path, but not a
    /// waterfall or water wheel). That is the whole Water1024 / Water2048 family of creek, river and pond planes plus the tundra
    /// stream pieces; the sea and big lakes are not placed objects at all (xLODGen's terrain LOD draws those). A mesh is only
    /// converted if it really has a water-shader shape, so lit meshes with "water" in the name are left alone.
    /// </summary>
    public static bool DefaultFilter(string meshPath)
    {
        var p = GamePath.Normalize(meshPath).ToLowerInvariant();
        return p.Contains("water") && !p.Contains("waterfall") && !p.Contains("waterwheel");
    }

    /// <summary>How close to the cell's own water surface (game units) a flat pond panel has to sit to be that same surface.</summary>
    public const float SameSurface = 64f;

    /// <summary>
    /// How far above the cell's own water surface a flat pond panel may sit and still be a lip over that water rather than a pool on its
    /// own shelf. Sized on the 0.2.91 list (2026-12-01): panels that coincide with their cell's water sit at 0 above it, the next group up is
    /// 143-681 above it, and the nearest genuine upper pool is 738 above (then 1,357, 2,094, 2,612), so the gap between the two classes is
    /// 681..738 and this sits inside it.
    /// </summary>
    public const float LipAbove = 700f;

    /// <summary>
    /// A single square sheet: the Water1024 / Water2048 family. A stream, a creek or a waterfall run is never one of these, which is what
    /// keeps this rule off the water that really does sit above a lake.
    /// </summary>
    public static bool IsFlatPond(string meshPath) =>
        meshPath.Contains("water1024", StringComparison.OrdinalIgnoreCase) || meshPath.Contains("water2048", StringComparison.OrdinalIgnoreCase);

    /// <summary>The mesh's own edge length in units: the Water2048 family is twice the Water1024 sheet.</summary>
    public static int PondSize(string meshPath) => meshPath.Contains("water2048", StringComparison.OrdinalIgnoreCase) ? 2048 : 1024;

    /// <summary>
    /// Whether the terrain LOD's own water already stands for this panel, so that drawing it as well puts a second flat surface there. The
    /// cell's water (its XCLW, else the worldspace's default - <c>TerrainReader</c> records it) is the surface the engine draws beyond the
    /// loaded cells: a pond sheet at that height is invisible under it anyway, and one a few samples above it is the shelf reported near
    /// Solitude (0.2.91 output: two 1,024-unit panels 544 above a cell water of -11,376). Panels below the water and pools on a real shelf are
    /// left alone.
    /// <para>
    /// The cell's terrain LOD has to really carry that surface at every level it wrote, which <paramref name="lodWater"/> reads out of
    /// xLODGen's own quads: on the 2026-12-01 list 17 of the 18 cells pass and Tamriel -13,-17 does not (no water chunk at any level),
    /// so the three sheets there stay. Passing no <paramref name="lodWater"/> keeps the older answer.
    /// </para>
    /// <para>
    /// Only a sheet that fits inside the cell it is placed in is judged at all. A bigger one (the 10,240-unit sheet at BSHeartland 19,54,
    /// the 7,000-8,200-unit ones in RigmorCyrodiil) reaches into neighbours whose own water may be at another height or absent, so "its cell
    /// draws water here" says nothing about most of its area and it is left as it is.
    /// </para>
    /// </summary>
    public static bool TerrainLodWaterCovers(string meshPath, string worldspace, Vector3 position, float scale, TerrainHeights terrain,
        TerrainLodWater? lodWater = null) =>
        TerrainLodWaterCoverage(meshPath, worldspace, position, scale, terrain, lodWater).Covered;

    /// <summary>
    /// The same answer as <see cref="TerrainLodWaterCovers"/>, plus which terrain LOD quads could not be read when that is what kept the
    /// panel, so the pipeline can say the rule went quiet instead of silently drawing every sheet again.
    /// </summary>
    public static TerrainLodWater.Coverage TerrainLodWaterCoverage(string meshPath, string worldspace, Vector3 position, float scale,
        TerrainHeights terrain, TerrainLodWater? lodWater = null)
    {
        if (!IsFlatPond(meshPath)) return new(false, null);
        if (PondSize(meshPath) * (scale > 0f ? scale : 1f) > CellCoord.CellSize) return new(false, null);   // it spans more than its own cell
        if (terrain.WaterAt(worldspace, position.X, position.Y) is not { } water) return new(false, null);   // that cell's LOD draws no water
        // The LOD has to really draw that surface at every level it wrote - at LOD4, where a kept panel would be the second surface, and at
        // LOD8/16/32, where dropping it would make the water pop back in at mid and far distance. One cell on the 2026-12-01 list has an XCLW
        // its quad never draws, and the three pond sheets there are the only water the distance shows. Without a quad to read nothing proves
        // it, so the panel stays - the stand-in is then the safe answer, not the duplicate - and the missing file is reported.
        if (lodWater is not null)
        {
            var covered = lodWater.Covers(worldspace, CellCoord.FromWorld(position.X, position.Y), water);
            if (!covered.Covered) return covered;
        }
        float above = position.Z - water;
        return new(above <= LipAbove && above >= -SameSurface, null);
    }

    /// <summary>The same test for a grid object, from its own LOD mesh, worldspace, position and scale.</summary>
    public static bool TerrainLodWaterCovers(DynamicLodReference gridObject, TerrainHeights terrain, TerrainLodWater? lodWater = null) =>
        TerrainLodWaterCoverage(gridObject, terrain, lodWater).Covered;

    /// <summary>The same answer for a grid object, with the missing-quad detail for the log.</summary>
    public static TerrainLodWater.Coverage TerrainLodWaterCoverage(DynamicLodReference gridObject, TerrainHeights terrain,
        TerrainLodWater? lodWater = null) =>
        !gridObject.NativeBacked && NativeGridObjects.ModelOf(gridObject) is { } model
            ? TerrainLodWaterCoverage(model, gridObject.Ref.Worldspace, gridObject.Ref.Position, gridObject.Ref.Scale, terrain, lodWater)
            : new(false, null);

    /// <param name="meshes">Grid object mesh paths, relative to Data\meshes.</param>
    public static Result Build(IEnumerable<string> meshes, IAssetSource assets, string outputFolder, Func<string, bool>? filter = null)
    {
        filter ??= DefaultFilter;
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var names = new List<string>();
        int converted = 0, noWater = 0, unreadable = 0;

        foreach (var raw in meshes.Select(GamePath.Normalize).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase))
        {
            var rel = raw.StartsWith("meshes\\", StringComparison.Ordinal) ? raw["meshes\\".Length..] : raw;
            if (!filter(rel)) continue;
            if (!assets.TryOpen("meshes\\" + rel, out var st)) { unreadable++; continue; }
            byte[] bytes;
            using (st) { using var ms = new MemoryStream(); st.CopyTo(ms); bytes = ms.ToArray(); }

            LodMesh mesh;
            try { mesh = NifGeometryReader.Read(rel, bytes, passthru: false, waterAsLit: true); }
            catch (Exception ex) when (ex is IndexOutOfRangeException or ArgumentException or InvalidDataException or NotSupportedException) { unreadable++; continue; }
            if (!mesh.Warnings.Any(w => w.StartsWith(NifGeometryReader.WaterPlaneWarning, StringComparison.Ordinal))) { noWater++; continue; }
            if (mesh.Parts.Count == 0) { unreadable++; continue; }

            var stem = Path.GetFileNameWithoutExtension(rel.Replace('/', '\\'));
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(rel.ToLowerInvariant())), 0, 3).ToLowerInvariant();
            var standIn = GamePath.Join(Folder, $"{stem}_{hash}.nif");
            var full = Path.Combine(outputFolder, "meshes", standIn.Replace('\\', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllBytes(full, LodNifWriter.Write(stem, mesh.Parts, "AnvilLOD water stand-in"));
            map[rel] = standIn;
            names.Add(rel);
            converted++;
        }
        if (converted > 0) WaterTextures.WriteTo(outputFolder);
        return new Result(map, converted, noWater, unreadable, names);
    }
}
