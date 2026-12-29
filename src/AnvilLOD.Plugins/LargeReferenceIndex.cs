using System.Numerics;
using System.Text;
using AnvilLOD.Core.Pipeline;
using AnvilLOD.Core.World;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Plugins.Cache;
using Mutagen.Bethesda.Skyrim;

namespace AnvilLOD.Plugins;

/// <summary>
/// Tells which references the game shows with their full model in the large reference grid, so their object LOD can be marked for it.
/// A reference counts when an ESM-flagged plugin lists it for the cell it stands in, it passes the game's base and size check
/// (<see cref="LargeReferenceRules"/>), and no plugin outside the ESMs overrides it: the game drops those from its lists. LOD Refresh Bug Fix
/// 1.0.4 (SkyrimLODFixes.dll) keeps the overridden ones, so with it they count too.
/// </summary>
public sealed class LargeReferenceIndex
{
    private const string FixDll = "skse\\plugins\\skyrimlodfixes.dll", FixIni = "skse\\plugins\\skyrimlodfixes.ini", FixKey = "bEnableLargeRefFix";

    private readonly HashSet<(FormKey Ws, FormKey Ref, CellCoord Cell)> _listed = [];
    private readonly HashSet<ModKey> _masters;
    private readonly float _minSize;
    private readonly bool _willList;

    /// <summary>LOD Refresh Bug Fix keeps references that a plugin outside the ESMs overrides.</summary>
    public bool KeepsOverridden { get; }

    /// <param name="willList">AnvilLOD.esm is written in this run and lists every qualifying reference of the ESMs.</param>
    public LargeReferenceIndex(GameContext game, IAssetSource assets, bool willList)
    {
        _willList = willList;
        _masters = MasterPlugins(game);
        _minSize = MinSize(game);
        KeepsOverridden = FixKeepsOverridden(assets);
        foreach (var listing in game.LoadOrder.ListedOrder)
        {
            if (listing.Mod is not { } mod || !_masters.Contains(listing.ModKey)) continue;
            foreach (var ws in mod.Worldspaces)
                foreach (var cell in ws.LargeReferences ?? [])
                    foreach (var r in cell.References)
                        // A reference is listed for every cell it reaches into; the game loads it with its own cell only.
                        if (r.Position == cell.GridPosition) _listed.Add((ws.FormKey, r.Reference.FormKey, LargeReferenceStage.FromStored(r.Position)));
        }
    }

    public bool IsLarge(FormKey ws, string wsId, FormKey reference, ModKey winner, CellCoord cell, Vector3 boundsMin, Vector3 boundsMax, float scale)
    {
        if (!LargeReferenceRules.IsLargeEnough(boundsMin, boundsMax, scale, _minSize)) return false;
        bool esmOnly = _masters.Contains(winner);
        if (!esmOnly && !KeepsOverridden) return false;
        return _listed.Contains((ws, reference, cell))
            || (_willList && esmOnly && _masters.Contains(reference.ModKey) && !UndersideStage.IgnoredWorlds.Contains(wsId));
    }

    public static HashSet<ModKey> MasterPlugins(GameContext game) => game.LoadOrder.ListedOrder
        .Where(l => l.Mod is { } m && m.ModHeader.Flags.HasFlag(SkyrimModHeader.HeaderFlag.Master))
        .Select(l => l.ModKey).ToHashSet();

    public static float MinSize(GameContext game)
    {
        foreach (var g in game.LoadOrder.PriorityOrder.GameSetting().WinningOverrides())
            if (g.EditorID == "fLargeRefMinSize" && g is IGameSettingFloatGetter f) return f.Data ?? LargeReferenceRules.DefaultMinSize;
        return LargeReferenceRules.DefaultMinSize;
    }

    /// <summary>The DLL knows the setting (1.0.4 or newer) and the ini, if there is one, doesn't turn it off.</summary>
    internal static bool FixKeepsOverridden(IAssetSource assets)
    {
        if (Text(assets, FixDll) is not { } dll || !dll.Contains(FixKey, StringComparison.Ordinal)) return false;
        foreach (var line in (Text(assets, FixIni) ?? "").Split('\n'))
            if (line.Split('=', 2) is [var key, var value] && key.Trim().Equals(FixKey, StringComparison.OrdinalIgnoreCase))
                return value.Trim() is not ['0' or 'f' or 'F' or 'n' or 'N', ..];
        return true;
    }

    private static string? Text(IAssetSource assets, string path)
    {
        if (!assets.TryOpen(path, out var s)) return null;
        using (s)
        using (var copy = new MemoryStream())
        {
            s.CopyTo(copy);
            return Encoding.Latin1.GetString(copy.ToArray());
        }
    }
}
