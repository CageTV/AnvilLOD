using System.Globalization;
using System.Numerics;

namespace AnvilLOD.Core.Lod;

/// <summary>
/// One side of a Base Object Swapper line, kept as the text the INI wrote: <c>0x1A2B3~Plugin.esp</c> (a form) or an EditorID.
/// Core has no load order, so the text stays text; <c>BosSwaps</c> in AnvilLOD.Plugins resolves it against the winning records.
/// </summary>
public readonly record struct BosTarget(string Token)
{
    public bool IsEmpty => string.IsNullOrWhiteSpace(Token);

    /// <summary>True for a form token (<c>0x1A2B3~Plugin.esp</c> or <c>0001A2B3~Plugin.esp</c>), false for an EditorID.</summary>
    public bool IsForm => LocalFormId is not null;

    public uint? LocalFormId
    {
        get
        {
            int tilde = IsEmpty ? -1 : Token.IndexOf('~');
            if (tilde <= 0 || tilde == Token.Length - 1) return null;
            var hex = Token[..tilde].Trim();
            if (hex.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) hex = hex[2..];
            if (hex.Length is 0 or > 8 || !uint.TryParse(hex, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var id))
                return null;
            return id >> 24 == 0xFE ? id & 0xFFF : id & 0xFFFFFF;
        }
    }

    public string? FormPlugin => IsForm ? Token[(Token.IndexOf('~') + 1)..].Trim() : null;

    public static BosTarget Parse(string? token) => new(token?.Trim() ?? "");

    /// <summary>A scope exclusion: <c>[Forms|-RiverwoodLocation]</c> is every location except Riverwood.</summary>
    public bool IsExclusion => Token.StartsWith('-');

    /// <summary>The token without its <c>-</c>, so a name is looked up whichever side of the scope it is on.</summary>
    public BosTarget Include => IsExclusion ? Parse(Token[1..]) : this;

    public override string ToString() => Token;
}

/// <summary>How the swap is picked at load time. Only <see cref="None"/> is fully static.</summary>
public enum BosChance
{
    None,
    FixedReference,   // chanceS: seeded by the reference's form ID - the same every load
    FixedBase,        // chanceL: seeded by the base record and its location or cell - the same every load
    Random,           // chanceR: a different pick every load, so no single LOD answer exists
}

/// <summary>The Pos/Rot/Scale/Flags part of a <c>[References]</c> or <c>[Transforms]</c> line, as Base Object Swapper applies it.</summary>
/// <param name="Position">Game units; absolute with <c>posA</c>, an offset otherwise (<c>pos</c>, <c>posR</c>).</param>
/// <param name="Rotation">Euler angles in DEGREES as the INI writes them; absolute with <c>rotA</c>, an offset otherwise.</param>
/// <param name="Scale">Absolute as a factor (<c>scaleA</c>, whose argument is a percentage) or a multiplier (<c>scale</c>).</param>
/// <param name="Flags">Record flags set on the reference, e.g. <c>0x00000800</c> (Initially Disabled).</param>
/// <param name="IgnoresLod">A value with a random range: DynDOLOD leaves such a reference out of LOD, because no fixed answer exists.</param>
public sealed record BosTransform(
    Vector3? Position = null, bool PositionAbsolute = false,
    Vector3? Rotation = null, bool RotationAbsolute = false,
    float? Scale = null, bool ScaleAbsolute = false,
    uint? Flags = null, bool IgnoresLod = false)
{
    public static readonly BosTransform None = new();

    public bool IsEmpty => Position is null && Rotation is null && Scale is null && Flags is null && !IgnoresLod;

    /// <summary>REF R flag 0x00000800: the reference is initially disabled, so it is never drawn (the usual way to remove an object with BOS).</summary>
    public bool Hides => (Flags.GetValueOrDefault() & 0x0000_0800u) != 0;

    public Vector3 ApplyPosition(Vector3 original) =>
        Position is not { } v ? original : PositionAbsolute ? v : original + v;

    public Vector3 ApplyRotation(Vector3 radians)
    {
        if (Rotation is not { } degrees) return radians;
        var asDegrees = radians * (180f / MathF.PI);
        var result = RotationAbsolute ? degrees : asDegrees + degrees;
        return result * (MathF.PI / 180f);
    }

    public float ApplyScale(float original) =>
        Scale is not { } s ? original : ScaleAbsolute ? s : original * s;

    /// <summary>Reads a run of ops ("posA(1,2,3)", "rot(0,0,35.44)", "scaleA(100)", "flags(0x800)", "AlphaTest").</summary>
    public static BosTransform Parse(IEnumerable<string> ops)
    {
        Vector3? pos = null, rot = null;
        float? scale = null;
        uint? flags = null;
        bool posAbs = false, rotAbs = false, scaleAbs = false, ignores = false;

        foreach (var raw in ops)
        {
            var token = raw.Trim().TrimEnd(',');
            if (token.Length == 0) continue;
            int open = token.IndexOf('(');
            var name = (open < 0 ? token : token[..open]).Trim();
            var args = open < 0 ? [] : token[(open + 1)..].TrimEnd(')').Split(',', StringSplitOptions.TrimEntries);
            switch (name.ToLowerInvariant())
            {
                case "posa":
                    if (Vec(args) is { } pa) { pos = pa; posAbs = true; } else ignores = true;
                    break;
                case "pos":
                case "posr":
                    if (Vec(args) is { } pr) { pos = pr; posAbs = false; } else ignores = true;
                    break;
                case "rota":
                    if (Vec(args) is { } ra) { rot = ra; rotAbs = true; } else ignores = true;
                    break;
                case "rot":
                case "rotr":
                    if (Vec(args) is { } rr) { rot = rr; rotAbs = false; } else ignores = true;
                    break;
                case "scalea":
                    if (Num(args) is { } sa) { scale = sa / 100f; scaleAbs = true; } else ignores = true;   // BOS writes a percentage
                    break;
                case "scale":
                case "scaler":
                    if (Num(args) is { } sc) { scale = sc; scaleAbs = false; } else ignores = true;
                    break;
                case "flags":
                    if (args.Length == 1 && TryHex(args[0], out var fl)) flags = fl;
                    break;
                case "alphatest":   // a shader flag: nothing LOD acts on
                case "isremoved":
                    break;
            }
        }
        return new BosTransform(pos, posAbs, rot, rotAbs, scale, scaleAbs, flags, ignores);

        static Vector3? Vec(string[] a)
        {
            if (a.Length != 3) return null;
            if (!TryFloat(a[0], out var x) || !TryFloat(a[1], out var y) || !TryFloat(a[2], out var z)) return null;
            return new Vector3(x, y, z);
        }
        static float? Num(string[] a) => a.Length == 1 && TryFloat(a[0], out var v) ? v : null;
    }

    private static bool TryFloat(string text, out float value) =>
        float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && float.IsFinite(value);

    private static bool TryHex(string text, out uint value)
    {
        value = 0;
        text = text.Trim();
        return text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? uint.TryParse(text[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value)
            : uint.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }
}

/// <summary>A <c>[Forms]</c> or <c>[Forms|location,cell,keyword,region,...]</c> line: every reference of <paramref name="Source"/> becomes one of <paramref name="Targets"/>.</summary>
public sealed record BosBaseSwapRule(BosTarget Source, IReadOnlyList<BosTarget> Targets, IReadOnlyList<BosTarget> Scope, BosChance Chance, int Line);

/// <summary>A <c>[References]</c> (ref + optional new base) or <c>[Transforms]</c> (ref only) line.</summary>
public sealed record BosRefRule(BosTarget Reference, BosTarget Target, BosTransform Transform, int Line);

/// <summary>One parsed <c>*_SWAP.ini</c>: names are still names, nothing is resolved here.</summary>
public sealed record BosFile(string Name, IReadOnlyList<BosBaseSwapRule> BaseSwaps, IReadOnlyList<BosRefRule> References)
{
    /// <summary>
    /// Reads one config, in the grammar Base Object Swapper uses: <c>[Forms]</c>, <c>[Forms|location,cell,...]</c>, <c>[References]</c>,
    /// <c>[Transforms]</c> and <c>[Properties]</c>; <c>|</c> between fields, <c>,</c> between targets and between ops; a line whose first
    /// character is <c>;</c> is a comment (a trailing one is not stripped, which BOS documents too).
    /// </summary>
    public static BosFile Parse(string name, string text)
    {
        var baseSwaps = new List<BosBaseSwapRule>();
        var refs = new List<BosRefRule>();
        var scope = new List<BosTarget>();
        string section = "";
        int lineNo = 0;

        foreach (var rawLine in text.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r').Trim();
            lineNo++;
            if (line.Length == 0 || line[0] == ';') continue;

            if (line[0] == '[')
            {
                int close = line.IndexOf(']');
                var header = close < 0 ? line[1..] : line[1..close];
                var bar = header.IndexOf('|');
                section = (bar < 0 ? header : header[..bar]).Trim().ToLowerInvariant();
                scope = bar < 0
                    ? []
                    : header[(bar + 1)..].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .Select(BosTarget.Parse).Where(t => !t.IsEmpty).ToList();
                continue;
            }

            var fields = line.Split('|');
            switch (section)
            {
                case "forms":
                {
                    if (fields.Length < 2) continue;
                    var source = BosTarget.Parse(fields[0]);
                    if (source.IsEmpty) continue;
                    var targets = fields[1].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .Select(BosTarget.Parse).Where(t => !t.IsEmpty).ToList();
                    if (targets.Count == 0) continue;
                    var chance = BosChance.None;
                    for (int i = 2; i < fields.Length; i++)
                    {
                        var f = fields[i].Trim();
                        if (f.StartsWith("chancer", StringComparison.OrdinalIgnoreCase)) chance = BosChance.Random;
                        else if (f.StartsWith("chances", StringComparison.OrdinalIgnoreCase)) chance = BosChance.FixedReference;
                        else if (f.StartsWith("chancel", StringComparison.OrdinalIgnoreCase)) chance = BosChance.FixedBase;
                    }
                    baseSwaps.Add(new BosBaseSwapRule(source, targets, scope, chance, lineNo));
                    break;
                }
                case "references":
                case "transforms":
                {
                    if (fields.Length < 2) continue;
                    var reference = BosTarget.Parse(fields[0]);
                    if (reference.IsEmpty) continue;
                    bool hasTargetField = section == "references" && fields.Length > 2;
                    var target = hasTargetField ? BosTarget.Parse(fields[1]) : default;
                    var transform = BosTransform.Parse(SplitOps(fields, hasTargetField ? 2 : 1));
                    refs.Add(new BosRefRule(reference, target, transform, lineNo));
                    break;
                }
            }
        }

        return new BosFile(name, baseSwaps, refs);
    }

    /// <summary>Fields after the first <paramref name="skip"/> are ops; several may sit in one field, separated by commas outside parentheses.</summary>
    private static IEnumerable<string> SplitOps(string[] fields, int skip)
    {
        for (int i = skip; i < fields.Length; i++)
        {
            var field = fields[i];
            int depth = 0, start = 0;
            for (int c = 0; c < field.Length; c++)
            {
                if (field[c] == '(') depth++;
                else if (field[c] == ')') depth--;
                else if (field[c] == ',' && depth == 0)
                {
                    yield return field[start..c];
                    start = c + 1;
                }
            }
            if (start < field.Length) yield return field[start..];
        }
    }
}
