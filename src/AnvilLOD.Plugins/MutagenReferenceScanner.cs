using System.Collections.Concurrent;
using System.Diagnostics;
using System.Numerics;
using AnvilLOD.Core.Lod;
using AnvilLOD.Core.Pipeline;
using AnvilLOD.Core.World;
using Mutagen.Bethesda;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Plugins.Assets;
using Mutagen.Bethesda.Skyrim;
using Mutagen.Bethesda.Skyrim.Assets;

namespace AnvilLOD.Plugins;

/// <summary>
/// Finds every exterior REFR (winning override) whose base object gets object LOD: STAT, MSTT, ACTI,
/// FURN, DOOR and CONT bases, with LOD meshes chosen by the DynDOLOD-style rules and found by file name
/// (<c>name_lod_N.nif</c>) or through the base record's MNAM. Trees come with tree LOD.
/// </summary>
public sealed class MutagenReferenceScanner : IReferenceScanner
{
    // REFR record header flags
    private const int FlagPersistent = 0x0000_0400;
    private const int FlagInitiallyDisabled = 0x0000_0800;
    private const int FlagIsFullLod = 0x0001_0000;

    private readonly GameContext _game;
    private readonly IAssetSource _assets;
    private readonly LodMeshResolver? _resolver;
    private readonly ChildWorldCopies _childCopies;

    /// <summary>"snow" anywhere in the Material's EditorID (any case) is snow, "Ash" (capital A, so not "Splash") is ash. Snow wins.</summary>
    internal static LodShaderKind ShaderKindOf(string? materialEditorId)
    {
        if (string.IsNullOrEmpty(materialEditorId)) return LodShaderKind.None;
        if (materialEditorId.Contains("snow", StringComparison.OrdinalIgnoreCase)) return LodShaderKind.Snow;
        if (materialEditorId.Contains("Ash", StringComparison.Ordinal)) return LodShaderKind.Ash;
        return LodShaderKind.None;
    }

    private readonly ConcurrentDictionary<FormKey, bool> _persistentScenery = new();
    private bool PersistentScenery(FormKey baseKey) => _persistentScenery.GetOrAdd(baseKey, k =>
        _game.LinkCache.TryResolve<IStaticGetter>(k, out var st) && (st.MajorRecordFlagsRaw & 0x8000) != 0);

    private const float FlatModelHeight = 24f, FlatModelMinSpan = 128f;   // game units: a ground piece is at most this tall and at least this wide

    private sealed record ParentCopyTarget(ParentCopyWorld Config, FormKey WorldKey, HashSet<(int X, int Y)> Cells, HashSet<(int X, int Y)> NavmeshCells, HashSet<(int X, int Y)> LandCells);

    private sealed record BaseInfo(string ModelPath, string?[]? Mnam, bool DistantFlag, string? EditorId, string FormIdKey, TextureVariant? Variant = null, LodShaderKind Shader = LodShaderKind.None,
        (Vector3 Min, Vector3 Max)? LargeBounds = null);   // set when the base type can be a large reference

    /// <param name="resolver">Rules + named-LOD index. Null = MNAM only with the default level mapping.</param>
    /// <param name="childCopies">Child worldspaces (walled cities) whose references also go into the parent's LOD.</param>
    public MutagenReferenceScanner(GameContext game, IAssetSource assets, LodMeshResolver? resolver = null, ChildWorldCopies? childCopies = null)
    {
        _game = game;
        _assets = assets;
        _resolver = resolver;
        _childCopies = childCopies ?? ChildWorldCopies.None;
    }

    /// <summary>References copied from child worldspaces into their parent's LOD by the last scan.</summary>
    public int ChildCopies { get; private set; }

    /// <summary>
    /// 3D tree LOD, last scan: tree types whose only 3D model is stored under the plain tree name (it doesn't match the
    /// mesh's CRC32) while the accept-by-name option is off. Zero when the option is on.
    /// </summary>
    public int Tree3DNameOnlyAvailable { get; private set; }

    /// <summary>3D tree LOD, last scan: meshes in PGPatcher's ParallaxGen_Diff.json (0 when there is no such file).</summary>
    public int Tree3DPatchedMeshes { get; private set; }

    /// <summary>3D tree LOD, last scan: tree types whose model was found under the checksum from before PGPatcher changed the mesh.</summary>
    public int Tree3DMatchedByOriginalCrc { get; private set; }

    public ScanResult Scan(ScanOptions options, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        ChildCopies = 0;
        Tree3DNameOnlyAvailable = 0;
        Tree3DPatchedMeshes = 0;
        Tree3DMatchedByOriginalCrc = 0;
        var sw = Stopwatch.StartNew();
        var priority = _game.LoadOrder.PriorityOrder;

        // 1) Worldspaces + their LOD grids
        var wanted = options.Worldspaces is { Count: > 0 }
            ? new HashSet<string>(options.Worldspaces, StringComparer.OrdinalIgnoreCase)
            : null;

        var grids = new Dictionary<string, LodGrid>(StringComparer.OrdinalIgnoreCase);
        foreach (var ws in priority.Worldspace().WinningOverrides())
        {
            var edid = ws.EditorID;
            if (string.IsNullOrEmpty(edid)) continue;
            if (wanted is not null && !wanted.Contains(edid)) continue;

            var lodPath = LodSettings.RelativePathFor(edid);
            if (!_assets.TryOpen(lodPath, out var s)) continue; // no .lod file = engine won't load LOD here
            using (s)
            {
                var buf = new byte[LodSettings.SizeInBytes];
                s.ReadExactly(buf);
                grids[edid] = new LodGrid(edid, LodSettings.Parse(buf));
            }
        }
        progress?.Report($"Worldspaces with LOD settings: {grids.Count}");

        // 2) Base objects -> model + MNAM (cached), then rules + named-LOD index -> mesh per level
        var linkCache = _game.LinkCache;
        var baseCache = new ConcurrentDictionary<FormKey, BaseInfo?>();
        var variants = new ConcurrentDictionary<string, TextureVariant>(StringComparer.Ordinal);
        var resolved = new ConcurrentDictionary<FormKey, LodMeshResolver.Resolution>();
        var missing = new ConcurrentDictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var meshExists = new ConcurrentDictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        bool Exists(string path) => meshExists.GetOrAdd(path, p => _assets.Exists(p));
        var resolver = _resolver ?? new LodMeshResolver(LodMeshIndex.Build([]), new LodRules(), Exists);
        var pbrModels = new ConcurrentDictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        // A PBR-patched model names its textures under textures\pbr\ (Community Shaders' PBR). The paths are plain ASCII strings in the file.
        bool IsPbrModel(string path) => pbrModels.GetOrAdd(path, p =>
        {
            if (!_assets.TryOpen(p, out var s)) return false;
            using (s)
            {
                using var ms = new MemoryStream();
                s.CopyTo(ms);
                return System.Text.Encoding.ASCII.GetString(ms.GetBuffer(), 0, (int)ms.Length).Contains("textures\\pbr\\", StringComparison.OrdinalIgnoreCase);
            }
        });

        string? Mnam(AssetLinkGetter<SkyrimModelAssetType> link)
        {
            if (link.IsNull) return null;
            var path = link.DataRelativePath.Path;
            if (!Exists(path)) missing.AddOrUpdate(path, 1, (_, n) => n + 1);
            return path;
        }

        BaseInfo? ReadBase(FormKey fk)
        {
            if (!linkCache.TryResolve(fk, out var rec)) return null;
            // Object types that can have static object LOD. Trees (TREE) come with tree LOD (milestone 3).
            if (rec is not (IStaticGetter or IMoveableStaticGetter or IActivatorGetter or IFurnitureGetter or IDoorGetter or IContainerGetter))
                return null;
            var model = (rec as IModeledGetter)?.Model?.File;
            if (model is null || model.IsNull) return null;

            string?[]? mnam = null;
            bool distant = false;
            var shaderKind = LodShaderKind.None;
            if (rec is IStaticGetter stat)
            {
                distant = stat.MajorFlags.HasFlag(Static.MajorFlag.HasDistantLOD);
                // The Material (MNAM) of a snowy mountain is "SnowMaterial...", of a Solstheim one "AshMaterial...": the game
                // draws such objects' LOD with its snow/ash LOD shader when the shape is named for it (see BtoBuilder).
                if (!stat.Material.IsNull && linkCache.TryResolve<IMaterialObjectGetter>(stat.Material.FormKey, out var mato))
                    shaderKind = ShaderKindOf(mato.EditorID);
                if (stat.Lod is { } lod)
                    mnam = [Mnam(lod.Level0), Mnam(lod.Level1), Mnam(lod.Level2), Mnam(lod.Level3)];
            }
            // The object looks like its full model with its alternate textures (snow, ice, dirt variants share one model);
            // the LOD mesh's textures are made to follow that (see LodGenerator).
            TextureVariant? variant = null;
            if (options.MatchTextures)
            {
                var alts = new List<AltTexture>();
                foreach (var alt in (rec as IModeledGetter)?.Model?.AlternateTextures ?? [])
                {
                    if (string.IsNullOrEmpty(alt.Name) || !linkCache.TryResolve<ITextureSetGetter>(alt.NewTexture.FormKey, out var set)) continue;
                    var diffuse = set.Diffuse is { IsNull: false } d ? d.DataRelativePath.Path : null;
                    var normal = set.NormalOrGloss is { IsNull: false } n ? n.DataRelativePath.Path : null;
                    if (diffuse is not null || normal is not null) alts.Add(new AltTexture(alt.Name, diffuse, normal));
                }
                variant = TextureVariant.Create(model.DataRelativePath.Path, alts);
                variants.TryAdd(variant.Id, variant);
            }
            var bounds = rec switch
            {
                IStaticGetter s => s.ObjectBounds,
                IMoveableStaticGetter ms when LargeReferenceRules.MoveableStaticQualifies(ms.MajorRecordFlagsRaw) => ms.ObjectBounds,
                _ => null,
            };
            return new BaseInfo(model.DataRelativePath.Path, mnam, distant, rec.EditorID,
                LodRules.FormIdKey(fk.ModKey.ToString(), fk.ID), variant, shaderKind,
                bounds is null ? null : (LargeReferenceStage.ToVector(bounds.First), LargeReferenceStage.ToVector(bounds.Second)));
        }

        var largeRefs = new LargeReferenceIndex(_game, _assets, options.LargeReferences);
        long largeMarked = 0;

        // 2b) Trees: billboard per TREE base (TexGen/LODGen naming), runtime FormIDs from the load order.
        var treeCache = new ConcurrentDictionary<FormKey, TreeBillboard?>();
        var missingBillboards = new ConcurrentDictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var missingByWorld = new ConcurrentDictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var missingByWorldType = new ConcurrentDictionary<string, long>(StringComparer.OrdinalIgnoreCase);   // "worldspace|plugin\model_formid"
        var runtimeIds = RuntimeFormIds.FromLoadOrder(_game.LoadOrder);
        // Base Object Swapper: the game applies these configs at load time, so the LOD has to as well.
        var bos = BosSwaps.Load(_game, _assets, progress, ct);
        // Tree billboards without TexGen (opt-in): rendered from the model into AnvilLOD's cache, which the asset index reads last.
        var treeSynth = options.TreeLod && options.RenderTreeBillboards ? new TreeBillboardSynth(_assets) : null;
        var texGenListed = new Lazy<HashSet<string>>(() => _assets is AssetIndex ai ? TexGenLists.Read(ai) : []);
        int renderedTrees = 0;
        var tooSmallTrees = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);

        TreeBillboard? ReadTree(FormKey fk)
        {
            if (!linkCache.TryResolve<ITreeGetter>(fk, out var tree)) return null;
            var model = tree.Model?.File;
            if (model is null || model.IsNull) return null;
            var stem = Path.GetFileNameWithoutExtension(model.DataRelativePath.Path.Replace('\\', '/')).ToLowerInvariant();
            var name = $"{stem}_{fk.ID:x8}";
            // TexGen puts a billboard in the folder of the plugin that wins the record (a tree mod that overrides a vanilla tree gets its billboards
            // under its own name), and a billboard pack may be made for any plugin in the chain: the winner first, the original plugin last.
            var folders = new List<string>();
            foreach (var ctx in linkCache.ResolveAllContexts<ITree, ITreeGetter>(fk))
            {
                var f = GamePath.Join("textures", "terrain", "lodgen", ctx.ModKey.FileName.String.ToLowerInvariant());
                if (!folders.Contains(f)) folders.Add(f);
            }
            var origin = GamePath.Join("textures", "terrain", "lodgen", fk.ModKey.FileName.String.ToLowerInvariant());
            if (!folders.Contains(origin)) folders.Add(origin);
            TreeBillboard? Find()
            {
                foreach (var folder in folders)
                    foreach (var (dds, firstView) in new[] { (name + ".dds", false), (name + "_1.dds", true) })
                    {
                        var ddsPath = GamePath.Join(folder, dds);
                        if (!_assets.Exists(ddsPath) || !_assets.TryOpen(GamePath.Join(folder, name + ".txt"), out var st)) continue;
                        using var reader = new StreamReader(st);
                        var bb = TreeBillboard.Parse(ddsPath, reader.ReadToEnd(), firstView);
                        if (bb is not null) return bb;
                    }
                return null;
            }
            var found = Find();
            string? why = null;
            // No TexGen billboard: draw one from the tree's own model, unless TexGen listed the tree and left it out on purpose (too small).
            if (found is null && treeSynth is not null
                && !texGenListed.Value.Contains(TexGenLists.Key($"{fk.ModKey.FileName}\\{name}"))
                && treeSynth.TryRender(model.DataRelativePath.Path, fk.ModKey.FileName.String.ToLowerInvariant(), name, out why))
            {
                Interlocked.Increment(ref renderedTrees);
                found = Find();
            }
            else if (found is null && treeSynth is not null && why == TreeBillboardSynth.TooSmall)
                tooSmallTrees[TexGenLists.Key($"{fk.ModKey.FileName}\\{name}")] = 0;   // a small plant: no LOD on purpose, not a gap
            return found;
        }
        bool IsTree(FormKey fk) => linkCache.TryResolve<ITreeGetter>(fk, out _);
        var isTreeCache = new ConcurrentDictionary<FormKey, bool>();

        // 3D tree LOD: the model DynDOLOD would use for this tree, found by the CRC32 of the tree's mesh file
        // (or, when asked, by the plain tree name).
        var tree3d = options.Tree3D is { Enabled: true } t3o ? t3o : null;
        var tree3dCache = new ConcurrentDictionary<FormKey, Tree3DModels.Match?>();
        int nameOnlyTypes = 0;
        // PGPatcher changes the CRC32 of the meshes it patches and records both checksums in ParallaxGen_Diff.json. DynDOLOD looks the
        // LOD model up by the checksum from BEFORE patching, so LOD packs made for the original tree mod keep working: so does this.
        Dictionary<string, ParallaxGenDiff.Entry>? pgDiff = null;
        if (tree3d is not null && _assets.TryOpen(ParallaxGenDiff.FileName, out var pgStream))
        {
            using (pgStream) pgDiff = ParallaxGenDiff.Parse(pgStream, out var pgProblem);
            if (pgDiff.Count == 0) pgDiff = null;
            Tree3DPatchedMeshes = pgDiff?.Count ?? 0;
        }
        var viaOriginalCrc = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        Tree3DModels.Match? Find3D(FormKey fk)
        {
            if (tree3d is null || !linkCache.TryResolve<ITreeGetter>(fk, out var tree)) return null;
            var model = tree.Model?.File;
            if (model is null || model.IsNull) return null;
            var modelPath = model.DataRelativePath.Path;
            if (!_assets.TryOpen(modelPath, out var ms0)) return null;
            byte[] bytes;
            using (ms0)
            {
                using var buf = new MemoryStream();
                ms0.CopyTo(buf);
                bytes = buf.ToArray();
            }
            // Asked for: the tree mod's own LOD model (<tree>_LOD_0.nif) wins over a DynDOLOD-style one.
            if (tree3d.PreferNamedLod && _resolver?.Index.Find(modelPath) is { } own
                && own.FirstOrDefault(p => !string.IsNullOrEmpty(p)) is { } ownPath)
                return new Tree3DModels.Match(ownPath, Tree3DModels.MatchKind.NamedLod);
            var actualCrc = Tree3DModels.Crc32(bytes);
            var crcs = ParallaxGenDiff.LodCrcs(pgDiff, modelPath, actualCrc);
            var match = Tree3DModels.Resolve(modelPath, crcs, tree3d.PlainNameFallback, Exists);
            if (match is { Kind: Tree3DModels.MatchKind.Crc32 } && crcs.Count > 1 && match.Path.Equals(Tree3DModels.CrcPath(modelPath, crcs[0]), StringComparison.OrdinalIgnoreCase))
                viaOriginalCrc.TryAdd(modelPath, 0);
            if (match is null && !tree3d.PlainNameFallback && Exists(Tree3DModels.PlainPath(modelPath)))
                Interlocked.Increment(ref nameOnlyTypes);
            // A tree mod's own LOD models, named like any object's LOD mesh (<tree>_LOD_0.nif next to the model: Skyrim 3D Trees and Plants
            // ships them), when there is no DynDOLOD-style one. Accepted by name, so under the same setting as the plain-name models.
            if (match is null && tree3d.PlainNameFallback && _resolver?.Index.Find(modelPath) is { } named
                && named.FirstOrDefault(p => !string.IsNullOrEmpty(p)) is { } namedPath)
                match = new Tree3DModels.Match(namedPath, Tree3DModels.MatchKind.NamedLod);
            return match;
        }

        // 3) Walk winning REFRs. Enable state is decided after the walk, because an enable parent can be any
        //    reference anywhere in the load order. Only disabled refs and refs with a parent are remembered.
        var refs = new List<LodReference>(capacity: 200_000);
        var parentOf = new Dictionary<LodReference, FormKey>(ReferenceEqualityComparer.Instance);
        var dynamicCandidates = new Dictionary<LodReference, DynamicLodReference>(ReferenceEqualityComparer.Instance);
        var gridObjects = new List<DynamicLodReference>();
        var glowWindows = new List<DynamicLodReference>();
        var gridMeshes = new ConcurrentDictionary<(FormKey, DynamicGrid), string?>();
        // Animated Ships models a rule keeps out of the grid objects, by winning rule: the pipeline logs them by name.
        var leftOutShips = new ConcurrentDictionary<(string Model, string File, string Mask, DynamicGrid Grid, bool StaticLod), long>();
        var initiallyDisabled = new HashSet<LodReference>(ReferenceEqualityComparer.Instance);
        var trees = new List<TreeReference>(capacity: 200_000);
        var treeParentOf = new Dictionary<TreeReference, FormKey>(ReferenceEqualityComparer.Instance);

        // 3b) Child worldspaces copied into their parent's LOD (only children whose record really has that parent).
        var copyByChild = new Dictionary<FormKey, ChildWorldCopy?>();
        ChildWorldCopy? CopyFor(IWorldspaceGetter ws)
        {
            if (copyByChild.TryGetValue(ws.FormKey, out var c)) return c;
            c = _childCopies.ForChild(ws.EditorID);
            if (c is not null)
            {
                // The winning worldspace record decides the parent (the context's copy may be an older override).
                var winning = linkCache.TryResolve<IWorldspaceGetter>(ws.FormKey, out var w) ? w : ws;
                var parentKey = winning.Parent?.Worldspace.FormKeyNullable;
                string? parentEdid = parentKey is { } pk && linkCache.TryResolve<IWorldspaceGetter>(pk, out var pw) ? pw.EditorID : null;
                if (!grids.ContainsKey(c.Parent))
                {
                    progress?.Report($"Child worldspace {ws.EditorID}: not copied, its parent {c.Parent} has no LOD settings in this run");
                    c = null;
                }
                else if (!string.Equals(parentEdid, c.Parent, StringComparison.OrdinalIgnoreCase))
                {
                    progress?.Report($"Child worldspace {ws.EditorID}: not copied, its parent is {parentEdid ?? "(none)"} but the DynDOLOD config says {c.Parent}");
                    c = null;
                }
            }
            return copyByChild[ws.FormKey] = c;
        }
        var navmeshCells = new HashSet<FormKey>();
        if (_childCopies.Worlds.Any(w => w.NoCellsWithNavmesh && grids.ContainsKey(w.Parent)))
        {
            foreach (var nctx in priority.NavigationMesh().WinningContextOverrides(linkCache))
                if (nctx.TryGetParentSimpleContext<ICellGetter>(out var cellCtx)
                    && cellCtx.TryGetParentSimpleContext<IWorldspaceGetter>(out var nws)
                    && _childCopies.ForChild(nws.Record.EditorID) is { NoCellsWithNavmesh: true })
                    navmeshCells.Add(cellCtx.Record.FormKey);
        }
        var copiedRefs = new HashSet<LodReference>(ReferenceEqualityComparer.Instance);
        var baseEdid = new ConcurrentDictionary<FormKey, string?>();
        var copiedTrees = new List<TreeReference>();
        long childCopyIgnored = 0;
        // ChildworldMatches: a child reference that a parent placeholder stands in for. It's copied only when that
        // placeholder isn't in the parent's LOD (the rules remove Dragonsreach's WRCastleMainBuilding01LOD, for example).
        var presentKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var copyMatches = new Dictionary<object, IReadOnlyCollection<string>>(ReferenceEqualityComparer.Instance);
        var childSeen = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        long ignoredByWorldRule = 0;
        var states = new EnableStates(linkCache);
        long visited = 0, skippedDisabled = 0, skippedMissing = 0;

        // 3a) Parent > Child copies (DynDOLOD's ScanParent): which parent references around a walled city get copied into the child.
        var parentCopyTargets = new Dictionary<string, List<ParentCopyTarget>>(StringComparer.OrdinalIgnoreCase);
        var parentCopies = new List<ParentCopy>();
        var parentCopiesByChild = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var parentCopyRegions = new List<ParentCopyRegion>();
        var parentCellWater = new Dictionary<(string Ws, int X, int Y), float>();
        long pcInRegion = 0, pcNoLod = 0, pcSwitchable = 0, pcIgnored = 0, pcNavmesh = 0, pcStandIn = 0, pcFlat = 0;
        var flatModels = new ConcurrentDictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        // Road chunks, mud patches and other flat ground pieces lie within a few units of the terrain. As a drawn copy (not a real
        // reference) they z-fight with it and with the parent's LOD, which shows as blurry patches on the ground, so they stay out.
        bool IsFlatModel(string modelPath) => flatModels.GetOrAdd(modelPath, mp =>
        {
            try
            {
                if (!_assets.TryOpen(mp, out var s)) return false;
                byte[] bytes;
                using (s) { using var ms = new MemoryStream(); s.CopyTo(ms); bytes = ms.ToArray(); }
                var mesh = AnvilLOD.Meshes.Nif.NifGeometryReader.Read(mp, bytes);
                float minZ = float.MaxValue, maxZ = float.MinValue, minX = float.MaxValue, maxX = float.MinValue, minY = float.MaxValue, maxY = float.MinValue;
                foreach (var part in mesh.Parts)
                    foreach (var v in part.Positions)
                    {
                        minZ = MathF.Min(minZ, v.Z); maxZ = MathF.Max(maxZ, v.Z);
                        minX = MathF.Min(minX, v.X); maxX = MathF.Max(maxX, v.X);
                        minY = MathF.Min(minY, v.Y); maxY = MathF.Max(maxY, v.Y);
                    }
                if (minZ > maxZ) return false;
                return maxZ - minZ <= FlatModelHeight && MathF.Max(maxX - minX, maxY - minY) >= FlatModelMinSpan;
            }
            catch { return false; }
        });
        if (options.ParentCopies && _childCopies.ParentCopyWorlds.Count > 0)
        {
            var configs = _childCopies.ParentCopyWorlds.ToDictionary(c => c.Child, StringComparer.OrdinalIgnoreCase);
            var worldKeys = new Dictionary<string, FormKey>(StringComparer.OrdinalIgnoreCase);
            foreach (var ws in priority.Worldspace().WinningOverrides())
                if (ws.EditorID is { } id && configs.ContainsKey(id)) worldKeys[id] = ws.FormKey;
            var targetsByChild = new Dictionary<string, ParentCopyTarget>(StringComparer.OrdinalIgnoreCase);
            foreach (var (child, cfg) in configs)
            {
                if (!worldKeys.TryGetValue(child, out var key)) continue;
                var target = new ParentCopyTarget(cfg, key, [], [], []);
                targetsByChild[child] = target;
                if (!parentCopyTargets.TryGetValue(cfg.Parent, out var list)) parentCopyTargets[cfg.Parent] = list = [];
                list.Add(target);
            }
            var parentNames = configs.Values.Select(c => c.Parent).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var cctx in priority.Cell().WinningContextOverrides(linkCache))
                if (cctx.Record.Grid is { } grid
                    && cctx.TryGetParentSimpleContext<IWorldspaceGetter>(out var cws)
                    && cws.Record.EditorID is { } cid)
                {
                    if (targetsByChild.TryGetValue(cid, out var tgt)) tgt.Cells.Add((grid.Point.X, grid.Point.Y));
                    else if (parentNames.Contains(cid) && cctx.Record.WaterHeight is { } wh && float.IsFinite(wh) && MathF.Abs(wh) < 1_000_000f
                             && cctx.Record.Flags.HasFlag(Cell.Flag.HasWater)
                             && configs.Values.Any(c => c.Bounds is not null && c.Parent.Equals(cid, StringComparison.OrdinalIgnoreCase) && c.Covers(grid.Point.X, grid.Point.Y)))
                        parentCellWater[(cid, grid.Point.X, grid.Point.Y)] = wh;   // the cell's own water (rivers, ponds): the terrain LOD water the child hides
                }
            // The child's own terrain (cobbled streets, its own grass rules): the parent's grass LOD copied into those cells would put
            // the plains' grass on the city's paving, so GrassCopies leaves them out.
            foreach (var lctx in priority.Landscape().WinningContextOverrides(linkCache))
                if (lctx.TryGetParentSimpleContext<ICellGetter>(out var lcell) && lcell.Record.Grid is { } lgrid
                    && lctx.TryGetParentSimpleContext<IWorldspaceGetter>(out var lws)
                    && lws.Record.EditorID is { } lid && targetsByChild.TryGetValue(lid, out var ltgt))
                    ltgt.LandCells.Add((lgrid.Point.X, lgrid.Point.Y));
            if (configs.Values.Any(c => c.NoCellsWithNavmesh))
                foreach (var nctx in priority.NavigationMesh().WinningContextOverrides(linkCache))
                    if (nctx.TryGetParentSimpleContext<ICellGetter>(out var ncell) && ncell.Record.Grid is { } ngrid
                        && nctx.TryGetParentSimpleContext<IWorldspaceGetter>(out var nws)
                        && nws.Record.EditorID is { } nid && targetsByChild.TryGetValue(nid, out var ntgt))
                        ntgt.NavmeshCells.Add((ngrid.Point.X, ngrid.Point.Y));
            // A child without a Bounds line (Dragonsreach, which sits on top of Whiterun) gets the copy region of the configured child
            // whose Bounds (grown by the margin) hold most of its cells; DynDOLOD's output for it matches Whiterun's region exactly.
            foreach (var t in targetsByChild.Values.Where(t => t.Config.Bounds is null).ToList())
            {
                var best = targetsByChild.Values.Where(o => o.Config.Bounds is not null)
                    .Select(o => (o, n: t.Cells.Count(c => o.Config.Bounds!.Value.Expand(ParentCopyWorld.BoundsMargin).Contains(c.X, c.Y))))
                    .OrderByDescending(x => x.n).FirstOrDefault();
                if (best.o is null || best.n == 0) continue;
                var fixedTarget = t with { Config = t.Config with { Bounds = best.o.Config.Bounds } };
                targetsByChild[t.Config.Child] = fixedTarget;
                var list = parentCopyTargets[t.Config.Parent];
                list[list.IndexOf(t)] = fixedTarget;
            }
            foreach (var t in targetsByChild.Values)
                {
                // A child that uses its parent's water data has no real water of its own, so the water copies never overlap any (Whiterun,
                // Windhelm, Solitude); one with its own water record (Riften) does, and the copies must sit under it.
                bool usesParentWater = linkCache.TryResolve<IWorldspaceGetter>(t.WorldKey, out var childWs)
                    && childWs.Parent is { } cp && cp.Flags.HasFlag(WorldspaceParent.Flag.UseWaterData);
                parentCopyRegions.Add(new ParentCopyRegion(t.Config.Child, t.Config.Parent, t.WorldKey.ModKey.FileName.String, t.WorldKey.ID, t.Config, t.Cells, usesParentWater, t.LandCells));
            }
            progress?.Report("Parent > Child copies: " + string.Join(", ", targetsByChild.Values.Select(t =>
                $"{t.Config.Child} ({t.Cells.Count} cells, from {t.Config.Parent})")));
        }

        void CollectParentCopy(Mutagen.Bethesda.Plugins.Cache.IModContext<ISkyrimMod, ISkyrimModGetter, IPlacedObject, IPlacedObjectGetter> pctx, List<ParentCopyTarget> targets)
        {
            var r = pctx.Record;
            if (r.IsDeleted || r.Placement is not { } p) return;
            if (!pctx.TryGetParentSimpleContext<ICellGetter>(out var cellCtx) || cellCtx.Record.Grid is not { } g) return;   // persistent cell: no coordinates
            int cx = g.Point.X, cy = g.Point.Y;
            var baseKey = r.Base.FormKeyNullable;
            if (baseKey is null || baseKey.Value.IsNull) return;
            // Base Object Swapper reaches a city's objects too: swap the base and move the reference before it is copied out.
            var pcEdit = bos.Edit(r.FormKey);
            if (pcEdit?.Target is { } pcBase) baseKey = pcBase;
            else if (pctx.TryGetParentSimpleContext<ICellGetter>(out var pcCell) && bos.Swapped(baseKey.Value, pcCell.Record.FormKey, targets[0].WorldKey) is { } pcSwapped) baseKey = pcSwapped;
            var pcOps = pcEdit?.Transform ?? BosTransform.None;
            if (pcOps.Hides) { pcSwitchable++; return; }   // deleted by the INI: nothing to copy out

            foreach (var t in targets)
            {
                if (!t.Config.Covers(cx, cy)) continue;
                pcInRegion++;
                bool childCell = t.Cells.Contains((cx, cy));
                if (t.Config.NoCellsWithNavmesh && t.NavmeshCells.Contains((cx, cy))) { pcNavmesh++; continue; }
                var raw = r.MajorRecordFlagsRaw;
                // Whatever a quest can switch off would stay visible: same rule as the child-to-parent copies.
                // A persistent reference of a base that is visible when distant is scenery (the three Whiterun windmill towers): copy it.
                if ((raw & FlagInitiallyDisabled) != 0 || ((raw & FlagPersistent) != 0 && !PersistentScenery(baseKey.Value)) || (r.EnableParent is { } pep && !pep.Reference.IsNull)) { pcSwitchable++; continue; }
                var edid = baseEdid.GetOrAdd(baseKey.Value, k => linkCache.TryResolve(k, out var b) ? b.EditorID : null);
                if (t.Config.IgnoresEditorId(edid)) { pcIgnored++; continue; }
                if (_childCopies.IsParentStandIn(LodRules.FormIdKey(r.FormKey.ModKey.ToString(), r.FormKey.ID))) { pcStandIn++; continue; }

                string? model = null;
                bool alt = false;
                if (isTreeCache.GetOrAdd(baseKey.Value, IsTree))
                {
                    if (treeCache.GetOrAdd(baseKey.Value, ReadTree) is null) { pcNoLod++; continue; }   // no billboard = DynDOLOD has no LOD for it either
                    if (linkCache.TryResolve<ITreeGetter>(baseKey.Value, out var tree) && tree.Model?.File is { IsNull: false } tf) model = tf.DataRelativePath.Path;
                    // A tree's own LOD model (3D tree LOD) is a plain, light mesh; the full tree model carries leaf animation nodes and wind shaders that the
                    // plugin's copies were never meant to draw by the thousand (around Riften's wall: crash in the render thread). Use the LOD model when there is one.
                    if (tree3d is not null && model is not null && tree3dCache.GetOrAdd(baseKey.Value, Find3D) is { } lodModel)
                        model = lodModel.Path;
                }
                else
                {
                    var info = baseCache.GetOrAdd(baseKey.Value, ReadBase);
                    if (info is null) { pcNoLod++; continue; }
                    var refKey = LodRules.FormIdKey(r.FormKey.ModKey.ToString(), r.FormKey.ID);
                    var res = resolver.HasFormIdRule(refKey)
                        ? resolver.Resolve(refKey, info.FormIdKey, info.ModelPath, info.Mnam)
                        : resolved.GetOrAdd(baseKey.Value, _ => resolver.Resolve(null, info.FormIdKey, info.ModelPath, info.Mnam));
                    if (!res.Meshes.HasAny) { pcNoLod++; continue; }
                    model = info.ModelPath;
                    alt = info.Variant is { Alternates.Count: > 0 };
                }
                if (model is null) { pcNoLod++; continue; }
                if (IsFlatModel(model)) { pcFlat++; continue; }

                parentCopies.Add(new ParentCopy(t.Config.Child, t.WorldKey.ModKey.FileName.String, t.WorldKey.ID,
                    r.FormKey.ModKey.FileName.String, r.FormKey.ID, edid, model,
                    pcOps.ApplyPosition(new Vector3(p.Position.X, p.Position.Y, p.Position.Z)),
                    pcOps.ApplyRotation(new Vector3(p.Rotation.X, p.Rotation.Y, p.Rotation.Z)),
                    pcOps.ApplyScale(r.Scale ?? 1f), cx, cy, childCell, alt));
                parentCopiesByChild[t.Config.Child] = parentCopiesByChild.GetValueOrDefault(t.Config.Child) + 1;
            }
        }

        foreach (var ctx in priority.PlacedObject().WinningContextOverrides(linkCache))
        {
            ct.ThrowIfCancellationRequested();
            visited++;
            if ((visited & 0x3FFFF) == 0) progress?.Report($"Visited {visited:N0} references, {refs.Count:N0} LOD refs so far");

            var r = ctx.Record;
            if (r.IsDeleted) continue; // deleted references never load, so they'd leave LOD that never hides
            states.Record(r.FormKey, r.MajorRecordFlagsRaw, r.EnableParent);

            if (!ctx.TryGetParentSimpleContext<IWorldspaceGetter>(out var wsCtx)) continue; // interior
            var wsId = wsCtx.Record.EditorID;
            if (wsId is null) continue;
            if (resolver.Rules.IgnoresWorld(r.FormKey.ModKey.FileName.String, wsId)) { ignoredByWorldRule++; continue; }
            if (grids.ContainsKey(wsId)) Handle(wsId, null);
            if (parentCopyTargets.Count > 0 && parentCopyTargets.TryGetValue(wsId, out var pcTargets)) CollectParentCopy(ctx, pcTargets);
            // Walled cities: the child's references also go into the parent's LOD (DynDOLOD child world configs).
            if (CopyFor(wsCtx.Record) is { } copyCfg)
            {
                childSeen[copyCfg.Child] = childSeen.GetValueOrDefault(copyCfg.Child) + 1;
                if (copyCfg.NoCellsWithNavmesh && ctx.TryGetParentSimpleContext<ICellGetter>(out var cctx) && navmeshCells.Contains(cctx.Record.FormKey))
                    childCopyIgnored++;
                else
                    Handle(copyCfg.Parent, copyCfg);
            }

            void Handle(string wsId, ChildWorldCopy? copy)
            {
                var baseKey = r.Base.FormKeyNullable;
                if (baseKey is null || baseKey.Value.IsNull) return;
                // The game swaps this reference's base and moves it at load time: the LOD shows the swapped model where the swap puts it.
                var bosEdit = bos.Edit(r.FormKey);
                if (bosEdit?.Target is { } bosBase) baseKey = bosBase;
                else if (ctx.TryGetParentSimpleContext<ICellGetter>(out var bosCell) && bos.Swapped(baseKey.Value, bosCell.Record.FormKey, wsCtx.Record.FormKey) is { } swappedBase) baseKey = swappedBase;
                var bosOps = bosEdit?.Transform ?? BosTransform.None;
                if (copy is not null && copy.IgnoresEditorId(baseEdid.GetOrAdd(baseKey.Value, k => linkCache.TryResolve(k, out var b) ? b.EditorID : null)))
                { childCopyIgnored++; return; }

                if (options.TreeLod && isTreeCache.GetOrAdd(baseKey.Value, IsTree))
                {
                    int raw0 = r.MajorRecordFlagsRaw;
                    if (bosOps.Hides) raw0 |= FlagInitiallyDisabled;   // deleted by the INI: no LOD for it either
                    if ((raw0 & FlagInitiallyDisabled) != 0 && !options.IncludeInitiallyDisabled) { skippedDisabled++; return; }
                    bool parented = r.EnableParent is { } tep && !tep.Reference.IsNull;
                    // Child world copies are drawn over the city while you're inside it (the engine doesn't hide the
                    // parent's LOD under loaded child cells), so anything a quest can switch off must stay out:
                    // Legacy of the Dragonborn's museum trees hang off build-stage markers, for example.
                    if (copy is not null && (parented || (raw0 & FlagInitiallyDisabled) != 0)) { childCopyIgnored++; return; }
                    if (parented && !options.IncludeEnableParented) { skippedDisabled++; return; }
                    if (r.Placement is not { } tp) return;
                    var treePos = bosOps.ApplyPosition(new Vector3(tp.Position.X, tp.Position.Y, tp.Position.Z));
                    var treeRot = bosOps.ApplyRotation(new Vector3(tp.Rotation.X, tp.Rotation.Y, tp.Rotation.Z));
                    var treeScale = bosOps.ApplyScale(r.Scale ?? 1f);

                    var bb = treeCache.GetOrAdd(baseKey.Value, ReadTree);
                    if (bb is null)
                    {
                        var key = linkCache.TryResolve<ITreeGetter>(baseKey.Value, out var tg) && tg.Model?.File is { IsNull: false } mf
                            ? $"{baseKey.Value.ModKey.FileName}\\{Path.GetFileNameWithoutExtension(mf.DataRelativePath.Path)}_{baseKey.Value.ID:x8}"
                            : baseKey.Value.ToString();
                        missingBillboards.AddOrUpdate(key, 1, (_, n) => n + 1);
                        missingByWorld.AddOrUpdate(wsId, 1, (_, n) => n + 1);
                        missingByWorldType.AddOrUpdate(wsId + "|" + key, 1, (_, n) => n + 1);
                        return;
                    }
                    var m3 = tree3d is null ? null : tree3dCache.GetOrAdd(baseKey.Value, Find3D);
                    var tr = new TreeReference(r.FormKey.ToString(), wsId,
                        treePos, treeRot.Z, treeScale,
                        runtimeIds.Resolve(r.FormKey), bb, ObjectLod: copy is not null,
                        Model3D: m3?.Path, Model3DByName: m3?.Kind is Tree3DModels.MatchKind.PlainName or Tree3DModels.MatchKind.NamedLod);
                    if (copy is not null)
                    {
                        copiedTrees.Add(tr);
                        if (_childCopies.MatchedParents(LodRules.FormIdKey(r.FormKey.ModKey.ToString(), r.FormKey.ID)) is { Count: > 0 } mp) copyMatches[tr] = mp;
                        if (parented) treeParentOf[tr] = r.FormKey;
                        return;
                    }
                    presentKeys.Add(LodRules.FormIdKey(r.FormKey.ModKey.ToString(), r.FormKey.ID));
                    trees.Add(tr);
                    if (parented) treeParentOf[tr] = r.FormKey;
                    return;
                }

                var info = baseCache.GetOrAdd(baseKey.Value, ReadBase);
                if (info is null) return;

                // Reference-specific rules are rare; everything else is resolved once per base object.
                var refKey = LodRules.FormIdKey(r.FormKey.ModKey.ToString(), r.FormKey.ID);
                var res = resolver.HasFormIdRule(refKey)
                    ? resolver.Resolve(refKey, info.FormIdKey, info.ModelPath, info.Mnam)
                    : resolved.GetOrAdd(baseKey.Value, _ => resolver.Resolve(null, info.FormIdKey, info.ModelPath, info.Mnam));
                // DynDOLOD grid objects (all LOD columns empty, a Grid set): water planes, waterfalls, fires, windmills,
                // ships. No static LOD; the SKSE plugin draws them beyond the loaded cells, with their animations.
                // Asked for Animated Ships, but the winning rule does not make this ship a grid object: remember which rule that was.
                // (A FormID rule is checked before every mesh mask, so one for a ship base still overrides AnvilLOD's ship rule.)
                if (options.AnimatedShips && copy is null && NativeGridObjects.IsAnimatedShip(info.ModelPath.ToLowerInvariant())
                    && !(options.GridObjects && res.Rule.IsGridObject))
                    leftOutShips.AddOrUpdate((info.ModelPath, res.Rule.SourceFile, res.Rule.Mask, res.Rule.Grid, res.Meshes.HasAny), 1, (_, n) => n + 1);

                string? gridMesh = null;
                if (!res.Meshes.HasAny)
                {
                    if (copy is null && options.GridObjects && res.Rule.IsGridObject)
                        gridMesh = gridMeshes.GetOrAdd((baseKey.Value, res.Rule.Grid), _ => LodMeshResolver.GridMesh(info.ModelPath, res.Rule.Grid, Exists, options.PbrWaterfalls ? IsPbrModel : null));
                    if (gridMesh is null)
                    {
                        if (info.Mnam is not null) skippedMissing++;
                        return;
                    }
                }

                int raw = r.MajorRecordFlagsRaw;
                if (bosOps.Hides) raw |= FlagInitiallyDisabled;   // deleted by the INI: no LOD for it either
                var flags = LodReferenceFlags.None;
                if ((raw & FlagPersistent) != 0) flags |= LodReferenceFlags.Persistent;
                if ((raw & FlagInitiallyDisabled) != 0) flags |= LodReferenceFlags.InitiallyDisabled;
                if ((raw & FlagIsFullLod) != 0) flags |= LodReferenceFlags.IsFullLod;
                if (r.EnableParent is not null) flags |= LodReferenceFlags.HasEnableParent;
                if (info.DistantFlag) flags |= LodReferenceFlags.BaseHasDistantLodFlag;

                var p = r.Placement;
                if (p is null) return;
                var pos = bosOps.ApplyPosition(new Vector3(p.Position.X, p.Position.Y, p.Position.Z));
                var rot = bosOps.ApplyRotation(new Vector3(p.Rotation.X, p.Rotation.Y, p.Rotation.Z));
                var scale = bosOps.ApplyScale(r.Scale ?? 1f);
                // Same for child world copies of objects: switchable ones would stay visible inside the city.
                if (copy is not null && (flags.HasFlag(LodReferenceFlags.HasEnableParent) || flags.HasFlag(LodReferenceFlags.InitiallyDisabled)))
                { childCopyIgnored++; return; }

                // Window glow: the model's <name>glow_lod_N.nif is drawn by the SKSE plugin beyond the loaded cells, lit at night.
                if (options.GlowWindows && copy is null && pos.Z > -29000f && _resolver?.GlowMeshFor(info.ModelPath) is { } glow)
                {
                    var glowGrid = glow.Level switch { 0 => DynamicGrid.Near, 1 => DynamicGrid.Far, _ => DynamicGrid.NeverFade };
                    var glowRef = new LodReference(r.FormKey.ToString(), baseKey.Value.ToString(), info.EditorId, wsId, ctx.ModKey.ToString(),
                        pos, rot,
                        scale, new LodMeshSet(glow.Path, null, null, null), flags);
                    var glowParent = r.EnableParent is { } gpe && !gpe.Reference.IsNull ? gpe.Reference.FormKey : (FormKey?)null;
                    glowWindows.Add(new DynamicLodReference(glowRef,
                        r.FormKey.ModKey.FileName.String, r.FormKey.ID,
                        wsCtx.Record.FormKey.ModKey.FileName.String, wsCtx.Record.FormKey.ID,
                        glowParent?.ModKey.FileName.String, glowParent?.ID ?? 0,
                        r.EnableParent?.Flags.HasFlag(EnableParent.Flag.SetEnableStateToOppositeOfParent) ?? false,
                        flags.HasFlag(LodReferenceFlags.InitiallyDisabled), glowGrid, Glow: true));
                }

                if (gridMesh is not null)
                {
                    if (pos.Z <= -29000f) return; // "undelete and disable" leftovers
                    var gref = new LodReference(r.FormKey.ToString(), baseKey.Value.ToString(), info.EditorId, wsId, ctx.ModKey.ToString(),
                        pos, rot,
                        scale, new LodMeshSet(gridMesh, null, null, null), flags);
                    var gParent = r.EnableParent is { } gep && !gep.Reference.IsNull ? gep.Reference.FormKey : (FormKey?)null;
                    gridObjects.Add(new DynamicLodReference(gref,
                        r.FormKey.ModKey.FileName.String, r.FormKey.ID,
                        wsCtx.Record.FormKey.ModKey.FileName.String, wsCtx.Record.FormKey.ID,
                        gParent?.ModKey.FileName.String, gParent?.ID ?? 0,
                        r.EnableParent?.Flags.HasFlag(EnableParent.Flag.SetEnableStateToOppositeOfParent) ?? false,
                        flags.HasFlag(LodReferenceFlags.InitiallyDisabled),
                        res.Rule.Grid));
                    return;
                }

                // Initially disabled refs may be enabled by a script later; with dynamic LOD they go to the controller.
                // ("Undelete and disable" leftovers sit far below the world and are never enabled, so they're skipped.)
                bool switchable = copy is null && options.DynamicLod && pos.Z > -29000f
                    && (flags.HasFlag(LodReferenceFlags.InitiallyDisabled) || flags.HasFlag(LodReferenceFlags.HasEnableParent));
                if (!switchable)
                {
                    if (flags.HasFlag(LodReferenceFlags.InitiallyDisabled) && !options.IncludeInitiallyDisabled) { skippedDisabled++; return; }
                    if (flags.HasFlag(LodReferenceFlags.HasEnableParent) && !options.IncludeEnableParented) { skippedDisabled++; return; }
                }

                if (copy is null && info.LargeBounds is { } lb && !flags.HasFlag(LodReferenceFlags.InitiallyDisabled)
                    && largeRefs.IsLarge(wsCtx.Record.FormKey, wsId, r.FormKey, ctx.ModKey, CellCoord.FromWorld(pos.X, pos.Y), lb.Min, lb.Max, scale))
                { flags |= LodReferenceFlags.LargeReference; largeMarked++; }

                var lodRef = new LodReference(
                    FormKey: r.FormKey.ToString(),
                    BaseFormKey: baseKey.Value.ToString(),
                    BaseEditorId: info.EditorId,
                    Worldspace: wsId,
                    WinningPlugin: ctx.ModKey.ToString(),
                    Position: pos,
                    RotationRadians: rot,
                    Scale: scale,
                    Meshes: res.Meshes,
                    Flags: flags,
                    TextureVariant: res.Meshes.HasAny ? info.Variant?.Id : null,
                    Shader: info.Shader);
                refs.Add(lodRef);
                if (copy is not null)
                {
                    copiedRefs.Add(lodRef);
                    if (_childCopies.MatchedParents(refKey) is { Count: > 0 } mp) copyMatches[lodRef] = mp;
                }
                else presentKeys.Add(refKey);
                if (r.EnableParent is { } ep && !ep.Reference.IsNull) parentOf[lodRef] = r.FormKey;
                if (switchable)
                {
                    var parentKey = r.EnableParent is { } dep && !dep.Reference.IsNull ? dep.Reference.FormKey : (FormKey?)null;
                    dynamicCandidates[lodRef] = new DynamicLodReference(lodRef,
                        r.FormKey.ModKey.FileName.String, r.FormKey.ID,
                        wsCtx.Record.FormKey.ModKey.FileName.String, wsCtx.Record.FormKey.ID,
                        parentKey?.ModKey.FileName.String, parentKey?.ID ?? 0,
                        r.EnableParent?.Flags.HasFlag(EnableParent.Flag.SetEnableStateToOppositeOfParent) ?? false,
                        flags.HasFlag(LodReferenceFlags.InitiallyDisabled));
                    if (flags.HasFlag(LodReferenceFlags.InitiallyDisabled)) initiallyDisabled.Add(lodRef);
                }
            }
        }

        progress?.Report($"Large references: LOD of {largeMarked:N0} references marked, so the game hides it where it shows their full models"
            + (largeRefs.KeepsOverridden ? " (including overridden ones, which LOD Refresh Bug Fix keeps)" : ""));

        // 3c) Child copies: drop the ones the parent already has (same base or same LOD mesh within 32 units), e.g.
        //     city walls that exist in both worldspaces. Placeholders with a different model (Dragonsreach's
        //     WRCastleMainBuilding01LOD) are handled by the rules, which take them out of LOD.
        if (_childCopies.BlockedBy.Count > 0)
            progress?.Report("Walled cities: " + string.Join("; ", _childCopies.BlockedBy.GroupBy(kv => kv.Value, StringComparer.OrdinalIgnoreCase).Select(g => $"{g.Key} is loaded, so {string.Join(", ", g.Select(kv => kv.Key))} get no child-worldspace copies (the mod makes the city part of the parent worldspace; its objects are the parent's own references and get object LOD there)")));
        if (_childCopies.Worlds.Count > 0)
            progress?.Report($"Child worldspaces: {(childSeen.Count == 0 ? "no references seen in any configured child worldspace" : string.Join(", ", childSeen.Select(kv => $"{kv.Key} {kv.Value:N0} refs")))}; "
                + $"{copiedRefs.Count:N0} LOD refs and {copiedTrees.Count:N0} trees kept before de-duplication");
        if (copiedRefs.Count > 0 || copiedTrees.Count > 0)
        {
            const float near = 32f;
            var parentIndex = new Dictionary<(string Ws, int X, int Y), List<LodReference>>();
            foreach (var lr in refs)
            {
                if (copiedRefs.Contains(lr)) continue;
                var k = (lr.Worldspace, (int)MathF.Floor(lr.Position.X / 256f), (int)MathF.Floor(lr.Position.Y / 256f));
                if (!parentIndex.TryGetValue(k, out var list)) parentIndex[k] = list = [];
                list.Add(lr);
            }
            bool Duplicate(LodReference c)
            {
                int bx = (int)MathF.Floor(c.Position.X / 256f), by = (int)MathF.Floor(c.Position.Y / 256f);
                for (int dx = -1; dx <= 1; dx++)
                    for (int dy = -1; dy <= 1; dy++)
                        if (parentIndex.TryGetValue((c.Worldspace, bx + dx, by + dy), out var list))
                            foreach (var o in list)
                                if (Vector3.Distance(o.Position, c.Position) < near
                                    && (o.BaseFormKey == c.BaseFormKey || (o.Meshes.Lod4 ?? o.Meshes.Lod8) == (c.Meshes.Lod4 ?? c.Meshes.Lod8)))
                                    return true;
                return false;
            }
            bool StandIn(object c) => copyMatches.TryGetValue(c, out var parents) && parents.Any(presentKeys.Contains);
            int standIns = copiedRefs.Count(c => StandIn(c)) + copiedTrees.Count(t => StandIn(t));
            var duplicates = copiedRefs.Where(c => StandIn(c) || Duplicate(c)).ToHashSet(ReferenceEqualityComparer.Instance);
            int dup = refs.RemoveAll(duplicates.Contains);
            copiedRefs.ExceptWith(duplicates.Cast<LodReference>());

            var parentTrees = trees.Select(t => (t.Worldspace, t.Billboard.TexturePath, t.Position)).ToList();
            int treeDup = 0;
            foreach (var t in copiedTrees)
            {
                if (StandIn(t) || parentTrees.Any(o => o.Worldspace == t.Worldspace && o.TexturePath == t.Billboard.TexturePath && Vector3.Distance(o.Position, t.Position) < near))
                { treeDup++; continue; }
                trees.Add(t);
            }
            ChildCopies = copiedRefs.Count + copiedTrees.Count - treeDup;
            progress?.Report($"Child worldspaces: {copiedRefs.Count:N0} references and {copiedTrees.Count - treeDup:N0} trees copied into the parent's LOD "
                + $"({string.Join(", ", _childCopies.Worlds.Select(w => w.Child))}); {dup + treeDup:N0} already in the parent ({standIns:N0} of them stand-ins listed in ChildworldMatches), {childCopyIgnored:N0} ignored by the DynDOLOD child world rules");
        }

        if (ignoredByWorldRule > 0)
            progress?.Report($"IgnoreWorlds rules: {ignoredByWorldRule:N0} references left out (plugins whose rule files ignore those worldspaces)");

        // 4a) Dynamic LOD: refs that are switched while playing go to the SKSE controller instead of static LOD:
        //     initially disabled refs, refs whose parent chain starts disabled, and "opposite of parent" pairs
        //     (the usual destroyed/rebuilt switch, e.g. Helgen Reborn). Parented refs that simply start enabled
        //     and follow their parent stay in static LOD.
        var dynamic = new List<DynamicLodReference>();
        if (options.DynamicLod && dynamicCandidates.Count > 0)
        {
            foreach (var (lr, dyn) in dynamicCandidates)
            {
                bool toggles = initiallyDisabled.Contains(lr)
                    || (parentOf.TryGetValue(lr, out var fk) && (!states.StartsEnabled(fk) || states.ChainHasOpposite(fk)));
                if (toggles) dynamic.Add(dyn);
            }
            var moved = dynamic.Select(d => d.Ref).ToHashSet(ReferenceEqualityComparer.Instance);
            refs.RemoveAll(moved.Contains);
            foreach (var lr in moved) parentOf.Remove((LodReference)lr!);
            // Parented refs that weren't switchable enough for dynamic LOD but were only kept for it: apply the old rules.
            refs.RemoveAll(lr => dynamicCandidates.ContainsKey(lr) && !moved.Contains(lr)
                && ((lr.Flags.HasFlag(LodReferenceFlags.InitiallyDisabled) && !options.IncludeInitiallyDisabled)
                    || (lr.Flags.HasFlag(LodReferenceFlags.HasEnableParent) && !options.IncludeEnableParented)));
            progress?.Report($"Dynamic LOD: {dynamic.Count:N0} switchable references go to the SKSE controller");
        }
        if (gridObjects.Count > 0)
        {
            dynamic.AddRange(gridObjects);
            var full = gridObjects.Count(g => !g.Ref.Meshes.Lod4!.Contains("\\dyndolod\\lod\\", StringComparison.OrdinalIgnoreCase));
            progress?.Report($"Grid objects: {gridObjects.Count:N0} water planes, waterfalls, fires, windmills and other animated objects go to the SKSE plugin "
                + $"({string.Join(", ", gridObjects.GroupBy(g => g.Grid).OrderBy(g => g.Key).Select(g => $"{g.Key} {g.Count():N0}"))}; "
                + $"{gridObjects.Count - full:N0} use _dyndolod_lod meshes, {full:N0} the full model)");
        }

        if (glowWindows.Count > 0)
        {
            dynamic.AddRange(glowWindows);
            progress?.Report($"Window glow: {glowWindows.Count:N0} references with a glow LOD mesh go to the SKSE plugin "
                + $"({string.Join(", ", glowWindows.GroupBy(g => g.Grid).OrderBy(g => g.Key).Select(g => $"{g.Key} {g.Count():N0}"))}; {glowWindows.Select(g => g.Ref.Meshes.Lod4).Distinct().Count():N0} meshes)");
        }

        // 4) Enable parents: keep a parented ref only if it starts out enabled (following the whole parent
        //    chain, including "opposite of parent"). Refs a quest enables later (Helgen Reborn's rebuilt
        //    town, for example) start disabled and stay out of static LOD; they belong to dynamic LOD.
        if (parentOf.Count > 0)
        {
            int before = refs.Count;
            refs.RemoveAll(lr => parentOf.TryGetValue(lr, out var fk) && !states.StartsEnabled(fk));
            skippedDisabled += before - refs.Count;
            progress?.Report($"Enable parents: {parentOf.Count:N0} parented LOD refs, {before - refs.Count:N0} start disabled and were left out");
        }
        if (treeParentOf.Count > 0)
        {
            int before = trees.Count;
            trees.RemoveAll(t => treeParentOf.TryGetValue(t, out var fk) && !states.StartsEnabled(fk));
            skippedDisabled += before - trees.Count;
        }
        Tree3DNameOnlyAvailable = nameOnlyTypes;
        Tree3DMatchedByOriginalCrc = viaOriginalCrc.Count;
        if (options.TreeLod)
            progress?.Report($"Trees: {trees.Count:N0} with billboards, {missingBillboards.Values.Sum():N0} without ({missingBillboards.Count:N0} tree types have no billboard)");

        sw.Stop();
        var stats = new ScanStats(
            PluginsInLoadOrder: _game.PluginsListed,
            PlacedObjectsVisited: visited,
            LodReferencesFound: refs.Count,
            SkippedDisabled: skippedDisabled,
            SkippedMissingMesh: skippedMissing,
            MissingMeshes: missing.ToDictionary(kv => kv.Key, kv => kv.Value),
            Elapsed: sw.Elapsed);

        // Tamriel's low-detail stand-ins for a city's real objects (ChildworldMatches): the SKSE plugin leaves them out while the player is in the city.
        int dynStandIns = 0;
        for (int i = 0; i < dynamic.Count; i++)
            if (_childCopies.IsParentStandIn(LodRules.FormIdKey(dynamic[i].RefPlugin, dynamic[i].RefLocalId)))
            {
                dynamic[i] = dynamic[i] with { StandIn = true };
                dynStandIns++;
            }
        if (dynStandIns > 0) progress?.Report($"Dynamic LOD: {dynStandIns:N0} of them are city stand-ins (ChildworldMatches), hidden inside the loaded cells while you are in the city");
        if (renderedTrees > 0)
            progress?.Report($"Tree billboards: {renderedTrees:N0} tree types had no TexGen billboard, so AnvilLOD drew them from their models (cache: {TreeBillboardSynth.CacheRoot}).");
        if (options.ParentCopies)
            progress?.Report($"Parent > Child copies: {parentCopies.Count:N0} references ({string.Join(", ", parentCopiesByChild.OrderBy(kv => kv.Key).Select(kv => $"{kv.Key} {kv.Value:N0}"))}); "
                + $"left out: {pcNoLod:N0} without LOD, {pcSwitchable:N0} switchable, {pcIgnored:N0} by the ignore list, {pcNavmesh:N0} in navmesh cells, {pcStandIn:N0} city stand-ins listed in ChildworldMatches, {pcFlat:N0} flat ground pieces (roads)");
        return new ScanResult(grids, refs, stats, trees, missingBillboards.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase), dynamic,
            options.MatchTextures ? variants.ToDictionary(kv => kv.Key, kv => kv.Value) : null,
            options.ParentCopies ? parentCopies : null,
            options.ParentCopies ? new ParentCopyStats(parentCopiesByChild, pcInRegion, pcNoLod, pcSwitchable, pcIgnored, pcNavmesh, parentCopyRegions, parentCellWater) : null,
            missingByWorld.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase),
            missingByWorldType.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase),
            tooSmallTrees.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase),
            leftOutShips.IsEmpty ? null : leftOutShips.Select(kv => new LeftOutShip(kv.Key.Model, kv.Key.File, kv.Key.Mask, kv.Key.Grid, kv.Key.StaticLod, kv.Value))
                .OrderByDescending(s => s.Placements).ThenBy(s => s.Model, StringComparer.OrdinalIgnoreCase).ToList());
    }

    /// <summary>Initial enable state of references, following enable-parent chains.</summary>
    private sealed class EnableStates(Mutagen.Bethesda.Plugins.Cache.ILinkCache linkCache)
    {
        private readonly HashSet<FormKey> _disabled = [];
        private readonly Dictionary<FormKey, (FormKey Parent, bool Opposite)> _parents = [];
        private readonly Dictionary<FormKey, bool> _memo = [];

        public void Record(FormKey key, int rawFlags, IEnableParentGetter? parent)
        {
            if ((rawFlags & FlagInitiallyDisabled) != 0) _disabled.Add(key);
            if (parent is not null && !parent.Reference.IsNull)
                _parents[key] = (parent.Reference.FormKey, parent.Flags.HasFlag(EnableParent.Flag.SetEnableStateToOppositeOfParent));
        }

        public bool StartsEnabled(FormKey key) => Evaluate(key, 0);

        /// <summary>True if any link in the enable-parent chain uses "set enable state to opposite of parent".</summary>
        public bool ChainHasOpposite(FormKey key)
        {
            for (int depth = 0; depth < 32 && _parents.TryGetValue(key, out var link); depth++)
            {
                if (link.Opposite) return true;
                key = link.Parent;
            }
            return false;
        }

        private bool Evaluate(FormKey key, int depth)
        {
            if (_memo.TryGetValue(key, out var known)) return known;
            if (depth > 32) return true; // a cycle: the engine would ignore it too

            bool enabled;
            if (_parents.TryGetValue(key, out var link))
            {
                bool parent = Evaluate(link.Parent, depth + 1);
                enabled = !_disabled.Contains(key) && (link.Opposite ? !parent : parent);
            }
            else if (_disabled.Contains(key))
                enabled = false;
            else
                enabled = ActorStartsEnabled(key, depth);

            _memo[key] = enabled;
            return enabled;
        }

        // Parents that aren't REFRs we walked (placed actors, mostly). Anything unresolvable counts as enabled.
        private bool ActorStartsEnabled(FormKey key, int depth)
        {
            if (!linkCache.TryResolve<IPlacedNpcGetter>(key, out var npc)) return true;
            if ((npc.MajorRecordFlagsRaw & FlagInitiallyDisabled) != 0) return false;
            if (npc.EnableParent is not { } ep || ep.Reference.IsNull) return true;
            bool parent = Evaluate(ep.Reference.FormKey, depth + 1);
            return ep.Flags.HasFlag(EnableParent.Flag.SetEnableStateToOppositeOfParent) ? !parent : parent;
        }
    }
}
