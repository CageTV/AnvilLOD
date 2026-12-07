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
/// What a scoped rule can see of a cell: the cell's own key, its worldspace, the regions whose list the cell is in, and its
/// location chain (a city's child locations included) with the keywords those locations carry.
/// </summary>
public readonly record struct CellScope(IReadOnlyList<FormKey> Keys, IReadOnlyList<FormKey> Keywords, IReadOnlyList<string>? KeywordNames = null);

/// <summary>One entry of a scope: <c>X</c>, <c>-X</c>, <c>*X</c> or <c>-*X</c>. A <c>*</c> entry matches part of a keyword's EditorID.</summary>
public readonly record struct BosRule(bool Exclude, FormKey? Key, bool IsKeyword, string? Partial)
{
    public bool Hit(CellScope cell)
    {
        if (Partial is { } part) return cell.KeywordNames?.Any(n => n.Contains(part, StringComparison.OrdinalIgnoreCase)) == true;
        if (Key is not { } key) return false;
        return IsKeyword ? cell.Keywords.Contains(key) : cell.Keys.Contains(key);
    }
}

/// <summary>
/// The scope of a <c>[Forms|...]</c> line, as Base Object Swapper matches it: the cell, its worldspace, one of its regions or one
/// of its locations must be a named key, a location there must have a named keyword, and none of the <c>-name</c> exclusions may
/// match (dyndolod.info/Mods/Base-Object-Swapper lists location, cell, keyword and region, exclusions with a leading <c>-</c>).
/// </summary>
public sealed record BosScope(IReadOnlySet<FormKey> Keys, IReadOnlySet<FormKey> Excluded,
    IReadOnlySet<FormKey> Keywords, IReadOnlySet<FormKey> ExcludedKeywords)
{
    public static readonly BosScope Everywhere = new(new HashSet<FormKey>(), new HashSet<FormKey>(), new HashSet<FormKey>(), new HashSet<FormKey>());

    /// <summary><c>*X</c> and <c>-*X</c> entries.</summary>
    public IReadOnlyList<BosRule> Partials { get; init; } = [];

    /// <summary>The <c>A+B</c> groups: when there are any, every entry of at least one group must hold.</summary>
    public IReadOnlyList<IReadOnlyList<BosRule>> Groups { get; init; } = [];

    /// <summary>An exact name that did not resolve: it can never match, but it still counts as a condition.</summary>
    public bool HasUnknownInclude { get; init; }

    public bool IsEverywhere => Keys.Count == 0 && Excluded.Count == 0 && Keywords.Count == 0 && ExcludedKeywords.Count == 0
        && Partials.Count == 0 && Groups.Count == 0 && !HasUnknownInclude;

    public bool Matches(CellScope cell)
    {
        if (cell.Keys.Any(Excluded.Contains) || cell.Keywords.Any(ExcludedKeywords.Contains)) return false;
        if (Partials.Any(p => p.Exclude && p.Hit(cell))) return false;
        if (Groups.Count > 0 && !Groups.Any(g => g.All(r => r.Hit(cell) != r.Exclude))) return false;
        // Base Object Swapper: any one exact entry is enough, and separately any one * entry.
        if ((Keys.Count > 0 || Keywords.Count > 0 || HasUnknownInclude) && !cell.Keys.Any(Keys.Contains) && !cell.Keywords.Any(Keywords.Contains)) return false;
        return !Partials.Any(p => !p.Exclude) || Partials.Any(p => !p.Exclude && p.Hit(cell));
    }
}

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
    private readonly Dictionary<FormKey, List<(FormKey Target, BosScope Scope)>> _scoped = [];
    private readonly Dictionary<FormKey, BosRefEdit> _edits = [];
    private readonly Func<FormKey, FormKey, CellScope> _scopeOfCell;

    private Func<FormKey, (FormKey[] Keys, string[] Names)> _keywordsOfBase { get; init; } = _ => ([], []);

    private BosSwaps() => _scopeOfCell = (_, _) => new CellScope([], []);

    private BosSwaps(Func<FormKey, FormKey, CellScope> scopeOfCell) => _scopeOfCell = scopeOfCell;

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

    /// <summary>
    /// The form a token names (<c>0x1A2B3~Plugin.esp</c>), or null when it is not a form token or names no plugin file. The plugin half
    /// is text out of a config, so it is read with <c>TryFromFileName</c>: a line writing the plugin without its extension
    /// (<c>0x1A2B3~JK's Dragonsreach</c>) made <c>ModKey.FromFileName</c> throw an <c>ArgumentException</c> out of the whole run. The game
    /// looks a plugin up by its file name, so the same line names nothing there either: the swap stays unresolved, which the run counts
    /// and <c>AnvilLOD bos</c> lists. <c>SeasonalLod.PluginForm</c> has guarded the identical read of a season INI all along.
    /// </summary>
    private static FormKey? FormOf(BosTarget target)
    {
        if (!target.IsForm) return null;
        var token = target.Token;
        int tilde = token.IndexOf('~');
        var plugin = token[(tilde + 1)..].Trim();
        return uint.TryParse(token[2..tilde], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var id)
            && ModKey.TryFromFileName(plugin, out var key)
            ? new FormKey(key, id)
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
        ChooseFolder(sources, BosMajorVersion(game.SksePlugin("po3_BaseObjectSwapper.dll")), progress);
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
                // A rule this reader skips needs no names: a chance swap has no fixed base and a line with several targets no
                // single answer, so a typo in one of those is not an unresolved name either.
                if (r.Chance != BosChance.None || r.Targets.Count != 1) continue;
                Want(r.Source);
                Want(r.Targets[0]);
                foreach (var s in r.Scope.SelectMany(Entries))
                    if (s.Partial is null) Want(s.Name);
            }
            foreach (var e in f.References) { Want(e.Reference); Want(e.Target); }
        }

        var byName = new Dictionary<string, FormKey>(StringComparer.OrdinalIgnoreCase);
        var order = game.LoadOrder.PriorityOrder;
        bool Open() => needed.Any(n => !byName.ContainsKey(n));
        // Static first, because most swaps land on a static; every later type is read only while a name is still open, so a
        // list whose names all resolve in the first pass never walks the rest of the load order.
        void Scan(IEnumerable<(string? EditorId, FormKey Key)> records)
        {
            if (Open()) AddNames(byName, needed, ct, records);
        }
        Scan(order.Static().WinningOverrides().Select(s => (s.EditorID, s.FormKey)));
        Scan(order.MoveableStatic().WinningOverrides().Select(s => (s.EditorID, s.FormKey)));
        Scan(order.Activator().WinningOverrides().Select(s => (s.EditorID, s.FormKey)));
        Scan(order.Furniture().WinningOverrides().Select(s => (s.EditorID, s.FormKey)));
        Scan(order.Door().WinningOverrides().Select(s => (s.EditorID, s.FormKey)));
        Scan(order.Container().WinningOverrides().Select(s => (s.EditorID, s.FormKey)));
        Scan(order.Tree().WinningOverrides().Select(s => (s.EditorID, s.FormKey)));
        // Clutter, plants and lights are placed in the world too: a [Forms] swap of a goblet or a lantern changes the LOD.
        Scan(order.MiscItem().WinningOverrides().Select(s => (s.EditorID, s.FormKey)));
        Scan(order.Flora().WinningOverrides().Select(s => (s.EditorID, s.FormKey)));
        Scan(order.Light().WinningOverrides().Select(s => (s.EditorID, s.FormKey)));
        Scan(order.Location().WinningOverrides().Select(s => (s.EditorID, s.FormKey)));
        // A region scope is a REGN name (the Fall Forest around Falkreath, for one); a cell carries its regions, so no polygon maths.
        Scan(order.Region().WinningOverrides().Select(s => (s.EditorID, s.FormKey)));
        // A keyword scope is matched by the locations' keywords, not by a key, so this pass remembers which names are keywords.
        var keywordKeys = new HashSet<FormKey>();
        if (files.Any(f => f.BaseSwaps.Any(r => r.Scope.Count > 0)))
            AddNames(byName, needed, ct, order.Keyword().WinningOverrides().Select(s => (s.EditorID, s.FormKey)), keywordKeys);
        // A cell scope is an EditorID too; these are the expensive passes, so each only runs when a name is still open.
        Scan(order.Cell().WinningOverrides().Select(s => (s.EditorID, s.FormKey)));
        Scan(order.Worldspace().WinningOverrides().Select(s => (s.EditorID, s.FormKey)));

        FormKey? Resolve(BosTarget t) => FormOf(t) ?? (t.IsForm || t.IsEmpty ? null : byName.TryGetValue(t.Token, out var k) ? k : null);

        var global = new Dictionary<FormKey, FormKey>();
        var scoped = new Dictionary<FormKey, List<(FormKey Target, BosScope Scope)>>();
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
                var keys = new HashSet<FormKey>();
                var excluded = new HashSet<FormKey>();
                var keywords = new HashSet<FormKey>();
                var excludedKeywords = new HashSet<FormKey>();
                var partials = new List<BosRule>();
                var groups = new List<IReadOnlyList<BosRule>>();
                bool unknownInclude = false;

                BosRule Rule((bool Exclude, string? Partial, BosTarget Name) e)
                {
                    if (e.Partial is not null) return new BosRule(e.Exclude, null, true, e.Partial);
                    var k = Resolve(e.Name);
                    if (k is null) unresolved.Add(e.Name.Token);
                    // A keyword is matched against the locations' and the base's keywords, never against a key of its own.
                    return new BosRule(e.Exclude, k, k is { } found && keywordKeys.Contains(found), null);
                }

                foreach (var token in rule.Scope)
                {
                    if (token.Token.Contains('+'))
                    {
                        groups.Add(Entries(token).Select(Rule).ToList());
                        continue;
                    }
                    foreach (var entry in Entries(token))
                    {
                        var r = Rule(entry);
                        if (r.Partial is not null) partials.Add(r);
                        else if (r.Key is not { } k) unknownInclude |= !r.Exclude;
                        else (r.IsKeyword ? (r.Exclude ? excludedKeywords : keywords) : (r.Exclude ? excluded : keys)).Add(k);
                    }
                }
                var scope = new BosScope(keys, excluded, keywords, excludedKeywords) { Partials = partials, Groups = groups, HasUnknownInclude = unknownInclude };
                if (scope.IsEverywhere) { global[source] = target; baseSwaps++; }
                else
                {
                    if (!scoped.TryGetValue(source, out var list)) scoped[source] = list = [];
                    list.Add((target, scope));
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
            + $"{scopedSwaps:N0} by location, cell, region or keyword, {refEdits:N0} reference edit(s)"
            + (chance > 0 ? $"; {chance} chance swap(s) keep the original base (no fixed answer)" : "")
            + (multi > 0 ? $", {multi} multi-target swap(s) left alone" : "")
            + (unresolved.Count > 0 ? $"; {unresolved.Count} name(s) did not resolve (run 'AnvilLOD bos' to see them)" : ""));

        var cellScopes = new ConcurrentDictionary<FormKey, CellScope>();
        CellScope ScopeOfCell(FormKey cellKey, FormKey worldKey) => cellScopes.GetOrAdd(cellKey, ck =>
        {
            var keys = new List<FormKey> { ck, worldKey };
            var keywords = new List<FormKey>();
            if (!game.LinkCache.TryResolve<ICellGetter>(ck, out var top)) return new CellScope(keys, keywords, []);
            var cell = PartialForms.Whole(game.LinkCache, top);
            // A region lists the cells it covers, which is how the game knows a reference is in it (no polygon maths needed).
            // A cell with no region subrecord (interiors, child-world copies) has no Regions list at all,
            // and Location is a nullable link, so neither can be read without a guard.
            foreach (var region in cell.Regions ?? []) keys.Add(region.FormKey);
            var location = cell.Location?.FormKeyNullable;
            var seen = new HashSet<FormKey>();
            while (location is { } lk && seen.Add(lk) && game.LinkCache.TryResolve<ILocationGetter>(lk, out var record))
            {
                keys.Add(lk);
                foreach (var keyword in record.Keywords ?? []) keywords.Add(keyword.FormKey);
                location = record.ParentLocation?.FormKeyNullable;
            }
            var names = keywords.Select(KeywordName).OfType<string>().ToList();
            return new CellScope(keys, keywords, names);
        });

        string? KeywordName(FormKey key) => game.LinkCache.TryResolve<IKeywordGetter>(key, out var kw) ? kw.EditorID : null;

        var baseKeywords = new ConcurrentDictionary<FormKey, (FormKey[] Keys, string[] Names)>();
        (FormKey[] Keys, string[] Names) KeywordsOfBase(FormKey baseKey) => baseKeywords.GetOrAdd(baseKey, bk =>
        {
            if (!game.LinkCache.TryResolve<ISkyrimMajorRecordGetter>(bk, out var record) || record is not Mutagen.Bethesda.Plugins.Aspects.IKeywordedGetter<IKeywordGetter> keyworded) return ([], []);
            var found = (keyworded.Keywords ?? []).Select(k => k.FormKey).ToArray();
            return (found, found.Select(KeywordName).OfType<string>().ToArray());
        });

        var result = new BosSwaps(ScopeOfCell)
        {
            _keywordsOfBase = KeywordsOfBase,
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

    /// <summary>The entries of one scope token: <c>-*Name</c> is one, <c>A+-B</c> is two.</summary>
    private static IEnumerable<(bool Exclude, string? Partial, BosTarget Name)> Entries(BosTarget token)
    {
        foreach (var raw in token.Token.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            bool exclude = raw.StartsWith('-');
            var text = exclude ? raw[1..] : raw;
            if (text.StartsWith('*')) yield return (exclude, text[1..], default);
            else yield return (exclude, null, BosTarget.Parse(text));
        }
    }

    /// <summary>The major version of the installed BaseObjectSwapper.dll, read from its version resource; null when it is not there.</summary>
    internal static int? BosMajorVersion(string? dllPath)
    {
        if (dllPath is null) return null;
        var data = File.ReadAllBytes(dllPath).AsSpan();
        int at = data.LastIndexOf<byte>([0xBD, 0x04, 0xEF, 0xFE]);   // VS_FIXEDFILEINFO signature
        return at < 0 || at + 12 > data.Length ? null : data[at + 10] | (data[at + 11] << 8);
    }

    /// <summary>
    /// Base Object Swapper 4 reads configs only from Data\BaseObjectSwapper, older versions only from the Data root. The LOD has to
    /// follow whichever one the game will run. With no DLL to ask, both are read.
    /// </summary>
    internal static void ChooseFolder<T>(List<(string Name, T Open)> sources, int? major, IProgress<string>? progress)
    {
        if (major is not { } version) return;
        progress?.Report($"Base Object Swapper {version} is installed.");
        const string Folder = "baseobjectswapper\\";
        bool Loads((string Name, T Open) s) => version >= 4
            ? s.Name.StartsWith(Folder, StringComparison.OrdinalIgnoreCase) && !s.Name[Folder.Length..].Contains('\\')
            : !s.Name.Contains('\\');
        int ignored = sources.RemoveAll(s => !Loads(s));
        if (ignored > 0)
            progress?.Report($"WARNING: {ignored} _SWAP.ini file(s) are not where Base Object Swapper {version} reads them "
                + $"({(version >= 4 ? "Data\\BaseObjectSwapper" : "the Data folder itself")}), so the game does not apply them and neither does the LOD.");
    }

    private static void AddNames(Dictionary<string, FormKey> map, HashSet<string> needed, CancellationToken ct,
        IEnumerable<(string? EditorId, FormKey Key)> records, HashSet<FormKey>? keywords = null)
    {
        foreach (var (editorId, key) in records)
        {
            ct.ThrowIfCancellationRequested();
            if (editorId is not { Length: > 0 } || !needed.Contains(editorId)) continue;
            map.TryAdd(editorId, key);
            keywords?.Add(key);
        }
    }

    /// <summary>The reference's own edit from a <c>[References]</c> or <c>[Transforms]</c> line, or null.</summary>
    public BosRefEdit? Edit(FormKey reference) => _edits.TryGetValue(reference, out var e) ? e : null;

    /// <summary>
    /// The base a reference of <paramref name="baseKey"/> standing in <paramref name="cell"/> actually has at load time: the last scoped
    /// rule that matches wins, then the plain <c>[Forms]</c> rule, else null (the reference keeps the base the plugin gave it).
    /// </summary>
    public FormKey? Swapped(FormKey baseKey, FormKey cell, FormKey worldspace)
    {
        if (_scoped.Count == 0 && _global.Count == 0) return null;
        if (_scoped.TryGetValue(baseKey, out var list))
        {
            var scope = _scopeOfCell(cell, worldspace);
            var own = _keywordsOfBase(baseKey);
            if (own.Keys.Length > 0)
                scope = new CellScope(scope.Keys, [.. scope.Keywords, .. own.Keys], [.. scope.KeywordNames ?? [], .. own.Names]);
            for (int i = list.Count - 1; i >= 0; i--)
                if (list[i].Scope.Matches(scope)) return list[i].Target;
        }
        return _global.TryGetValue(baseKey, out var target) ? target : null;
    }
}
