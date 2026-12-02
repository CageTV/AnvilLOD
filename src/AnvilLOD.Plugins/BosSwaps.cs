using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using AnvilLOD.Core.Lod;
using AnvilLOD.Core.Pipeline;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Skyrim;

namespace AnvilLOD.Plugins;

/// <summary>A <c>[References]</c> or <c>[Transforms]</c> entry: a new base for one reference and/or a transform to apply to it.</summary>
public sealed record BosRefEdit(FormKey? Target, BosTransform Transform);

/// <summary>
/// The Base Object Swapper configs this load order actually loads, resolved against the winning records.
///
/// DynDOLOD reads every <c>*_SWAP.ini</c> in the data folder before it generates LOD, so "Base Object Swapper ... applies the base record
/// swapping for each affected reference before generating LOD" and a reference a swap moved gets LOD where it was moved to
/// (dyndolod.info/Mods/Base-Object-Swapper). AnvilLOD generated LOD from the plugin records alone, so a swapped farmhouse kept its vanilla
/// LOD mesh and a tree a swap lowered kept its old height: the far view showed what the near view had replaced. This class is that read.
///
/// Deliberately not modelled, and logged: <c>chanceR</c> (a different pick every load, so no single LOD answer exists - DynDOLOD keeps the
/// original base too, its <c>SwapsChance=0</c>), and <c>chanceS</c>/<c>chanceL</c> (fixed by a seed this reader does not reproduce, so the
/// original base is kept rather than a guess). A line with several targets is skipped for the same reason.
/// </summary>
public sealed class BosSwaps
{
    private readonly Dictionary<FormKey, FormKey> _global = [];
    private readonly Dictionary<FormKey, List<(FormKey Target, HashSet<FormKey> Scope)>> _scoped = [];
    private readonly Dictionary<FormKey, BosRefEdit> _edits = [];
    private readonly Func<FormKey, IReadOnlyList<FormKey>> _scopeOfCell;

    private BosSwaps() => _scopeOfCell = _ => [];

    private BosSwaps(Func<FormKey, IReadOnlyList<FormKey>> scopeOfCell) => _scopeOfCell = scopeOfCell;

    /// <summary>No config found (or none loaded): every lookup answers "nothing".</summary>
    public static BosSwaps None { get; } = new();

    public IReadOnlyList<string> Files { get; private init; } = [];

    public int BaseSwaps { get; private init; }
    public int ScopedSwaps { get; private init; }
    public int RefEdits { get; private init; }
    public int ChanceSkipped { get; private init; }
    public int MultiTargetSkipped { get; private init; }
    public int RandomTransforms { get; private init; }
    public IReadOnlyList<string> Unresolved { get; private init; } = [];

    /// <summary>The form a token names (<c>0x1A2B3~Plugin.esp</c>), or null when it is not a form token.</summary>
    private static FormKey? FormOf(BosTarget target)
    {
        if (!target.IsForm) return null;
        var token = target.Token;
        int tilde = token.IndexOf('~');
        var plugin = token[(tilde + 1)..].Trim();
        return plugin.Length > 0 && uint.TryParse(token[2..tilde], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var id)
            ? new FormKey(ModKey.FromFileName(plugin), id)
            : null;
    }

    /// <summary>
    /// Reads every <c>*_SWAP.ini</c> the asset index can see (loose files and archives), in data-relative path order, which is the order
    /// DynDOLOD uses - a later file wins - and resolves the EditorIDs in them against the winning records of this load order.
    /// </summary>
    public static BosSwaps Load(GameContext game, IAssetSource assets, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        // A config sits either at the data folder root - where mods install them, and where Mod Organizer's index keeps root files -
        // or under an indexed folder. Both are merged and read in name order, which is the order the game reads them in.
        var sources = new List<(string Name, Func<Stream?> Open)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (assets is AssetIndex index)
            foreach (var path in index.EnumeratePaths(""))
                if (path.EndsWith("_swap.ini", StringComparison.OrdinalIgnoreCase) && seen.Add(path))
                    sources.Add((path, () => assets.TryOpen(path, out var s) ? s : null));
        foreach (var (name, fullPath) in game.RootFiles())
            if (name.EndsWith("_swap.ini", StringComparison.OrdinalIgnoreCase) && seen.Add(name))
                sources.Add((name, () => File.Exists(fullPath) ? File.OpenRead(fullPath) : null));
        if (sources.Count == 0) return None;
        sources.Sort((x, y) => string.CompareOrdinal(x.Name, y.Name));

        var files = new List<BosFile>();
        foreach (var (name, open) in sources)
        {
            ct.ThrowIfCancellationRequested();
            using var stream = open();
            if (stream is null) continue;
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            files.Add(BosFile.Parse(name, reader.ReadToEnd()));
        }

        var needed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Want(BosTarget t)
        {
            if (!t.IsForm && !t.IsEmpty) needed.Add(t.Token);
        }
        foreach (var f in files)
        {
            foreach (var r in f.BaseSwaps)
            {
                Want(r.Source);
                foreach (var t in r.Targets) Want(t);
                foreach (var s in r.Scope) Want(s);
            }
            foreach (var e in f.References) { Want(e.Reference); Want(e.Target); }
        }

        var byName = new Dictionary<string, FormKey>(StringComparer.OrdinalIgnoreCase);
        var order = game.LoadOrder.PriorityOrder;
        AddNames(byName, needed, ct, order.Static().WinningOverrides().Select(s => (s.EditorID, s.FormKey)));
        AddNames(byName, needed, ct, order.MoveableStatic().WinningOverrides().Select(s => (s.EditorID, s.FormKey)));
        AddNames(byName, needed, ct, order.Activator().WinningOverrides().Select(s => (s.EditorID, s.FormKey)));
        AddNames(byName, needed, ct, order.Furniture().WinningOverrides().Select(s => (s.EditorID, s.FormKey)));
        AddNames(byName, needed, ct, order.Door().WinningOverrides().Select(s => (s.EditorID, s.FormKey)));
        AddNames(byName, needed, ct, order.Container().WinningOverrides().Select(s => (s.EditorID, s.FormKey)));
        AddNames(byName, needed, ct, order.Tree().WinningOverrides().Select(s => (s.EditorID, s.FormKey)));
        AddNames(byName, needed, ct, order.Location().WinningOverrides().Select(s => (s.EditorID, s.FormKey)));
        // A cell scope is an EditorID too; the cell pass is the expensive one, so it only runs when a name is still open.
        if (needed.Any(n => !byName.ContainsKey(n)))
            AddNames(byName, needed, ct, order.Cell().WinningOverrides().Select(s => (s.EditorID, s.FormKey)));
        if (needed.Any(n => !byName.ContainsKey(n)))
            AddNames(byName, needed, ct, order.Worldspace().WinningOverrides().Select(s => (s.EditorID, s.FormKey)));

        FormKey? Resolve(BosTarget t) => FormOf(t) ?? (t.IsForm || t.IsEmpty ? null : byName.TryGetValue(t.Token, out var k) ? k : null);

        var global = new Dictionary<FormKey, FormKey>();
        var scoped = new Dictionary<FormKey, List<(FormKey Target, HashSet<FormKey> Scope)>>();
        var edits = new Dictionary<FormKey, BosRefEdit>();
        var unresolved = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        int baseSwaps = 0, scopedSwaps = 0, refEdits = 0, chance = 0, multi = 0, randomTransforms = 0;

        foreach (var file in files)   // alphabetical, later file wins
        {
            ct.ThrowIfCancellationRequested();
            foreach (var rule in file.BaseSwaps)
            {
                if (rule.Chance != BosChance.None) { chance++; continue; }
                if (rule.Targets.Count != 1) { multi++; continue; }
                if (Resolve(rule.Source) is not { } source) { unresolved.Add(rule.Source.Token); continue; }
                if (Resolve(rule.Targets[0]) is not { } target) { unresolved.Add(rule.Targets[0].Token); continue; }
                var scopeKeys = new HashSet<FormKey>();
                bool bad = false;
                foreach (var s in rule.Scope)
                {
                    if (Resolve(s) is { } k) scopeKeys.Add(k);
                    else { unresolved.Add(s.Token); bad = true; }
                }
                if (bad) continue;
                if (scopeKeys.Count == 0) { global[source] = target; baseSwaps++; }
                else
                {
                    if (!scoped.TryGetValue(source, out var list)) scoped[source] = list = [];
                    list.Add((target, scopeKeys));
                    scopedSwaps++;
                }
            }

            foreach (var rule in file.References)
            {
                if (Resolve(rule.Reference) is not { } reference)
                {
                    if (!rule.Reference.IsForm) unresolved.Add(rule.Reference.Token);
                    continue;
                }
                FormKey? target = null;
                if (!rule.Target.IsEmpty)
                {
                    if (Resolve(rule.Target) is { } t) target = t;
                    else if (!rule.Target.IsForm) unresolved.Add(rule.Target.Token);   // "AlphaTest" and friends: a shader op, not a base
                }
                if (target is null && rule.Transform.IsEmpty) continue;
                edits[reference] = new BosRefEdit(target, rule.Transform);
                refEdits++;
                if (rule.Transform.IgnoresLod) randomTransforms++;
            }
        }

        progress?.Report($"Base Object Swapper: {files.Count} config(s) in the data folder, {baseSwaps:N0} base swap(s) everywhere, "
            + $"{scopedSwaps:N0} by location or cell, {refEdits:N0} reference edit(s)"
            + (chance > 0 ? $"; {chance} chance swap(s) keep the original base (no fixed answer)" : "")
            + (multi > 0 ? $", {multi} multi-target swap(s) left alone" : "")
            + (unresolved.Count > 0 ? $"; {unresolved.Count} name(s) did not resolve (run 'AnvilLOD bos' to see them)" : ""));

        var cellScopes = new ConcurrentDictionary<FormKey, IReadOnlyList<FormKey>>();
        IReadOnlyList<FormKey> ScopeOfCell(FormKey cellKey) => cellScopes.GetOrAdd(cellKey, ck =>
        {
            var keys = new List<FormKey> { ck };
            if (!game.LinkCache.TryResolve<ICellGetter>(ck, out var cell)) return keys;
            var location = cell.Location.FormKeyNullable;
            var seen = new HashSet<FormKey>();
            while (location is { } lk && seen.Add(lk) && game.LinkCache.TryResolve<ILocationGetter>(lk, out var record))
            {
                keys.Add(lk);
                location = record.ParentLocation.FormKeyNullable;
            }
            return keys;
        });

        var result = new BosSwaps(ScopeOfCell)
        {
            Files = sources.Select(s => s.Name).ToList(),
            BaseSwaps = baseSwaps,
            ScopedSwaps = scopedSwaps,
            RefEdits = refEdits,
            ChanceSkipped = chance,
            MultiTargetSkipped = multi,
            RandomTransforms = randomTransforms,
            Unresolved = unresolved.ToList(),
        };
        foreach (var (k, v) in global) result._global[k] = v;
        foreach (var (k, v) in scoped) result._scoped[k] = v;
        foreach (var (k, v) in edits) result._edits[k] = v;
        return result;
    }

    private static void AddNames(Dictionary<string, FormKey> map, HashSet<string> needed, CancellationToken ct,
        IEnumerable<(string? EditorId, FormKey Key)> records)
    {
        foreach (var (editorId, key) in records)
        {
            ct.ThrowIfCancellationRequested();
            if (editorId is { Length: > 0 } && needed.Contains(editorId)) map.TryAdd(editorId, key);
        }
    }

    /// <summary>The reference's own edit from a <c>[References]</c> or <c>[Transforms]</c> line, or null.</summary>
    public BosRefEdit? Edit(FormKey reference) => _edits.TryGetValue(reference, out var e) ? e : null;

    /// <summary>
    /// The base a reference of <paramref name="baseKey"/> standing in <paramref name="cell"/> actually has at load time: the last matching
    /// location/cell rule wins, then the plain <c>[Forms]</c> rule, else null (the reference keeps the base the plugin gave it).
    /// </summary>
    public FormKey? Swapped(FormKey baseKey, FormKey cell)
    {
        if (_scoped.Count == 0 && _global.Count == 0) return null;
        if (_scoped.TryGetValue(baseKey, out var list))
        {
            var keys = _scopeOfCell(cell);
            for (int i = list.Count - 1; i >= 0; i--)
                foreach (var key in keys)
                    if (list[i].Scope.Contains(key)) return list[i].Target;
        }
        return _global.TryGetValue(baseKey, out var target) ? target : null;
    }
}
