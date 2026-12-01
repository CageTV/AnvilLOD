using System.Numerics;
using System.Text;

namespace AnvilLOD.Plugins;

/// <summary>
/// Reads <c>SKSE\Plugins\AnvilLOD\AnvilLOD.dyn</c> back (the format is documented on <see cref="DynamicLodWriter"/>), so a check can ask what the
/// installed SKSE plugin will draw without generating anything. Read-only: the file is never written, moved or reparsed into a plugin.
/// </summary>
public static class DynamicLodReader
{
    /// <summary>One entry of the file: the placement as the plugin draws it. The worldspace is a FormID, not a name - resolve it through the load order.</summary>
    public sealed record Entry(
        string RefPlugin, uint RefLocalId,
        string WorldspacePlugin, uint WorldspaceLocalId,
        string Mesh, Vector3 Position, float Scale, uint Flags)
    {
        /// <summary>Flag 4: water plane, waterfall, fire or windmill - a grid object.</summary>
        public bool IsGridObject => (Flags & 4u) != 0;
        /// <summary>Flag 32: a window glow mesh, lit by the hour.</summary>
        public bool Glow => (Flags & 32u) != 0;
        /// <summary>Flag 128: a real reference in AnvilLOD.esp draws it in its own worldspace.</summary>
        public bool NativeBacked => (Flags & 128u) != 0;
    }

    public static IReadOnlyList<Entry> Read(string path)
    {
        using var stream = File.OpenRead(path);
        using var r = new BinaryReader(stream, Encoding.UTF8);
        if (stream.Length < 12 || Encoding.ASCII.GetString(r.ReadBytes(4)) != "ALDY")
            throw new InvalidDataException($"{path} is not an AnvilLOD.dyn file: it does not start with ALDY.");
        uint version = r.ReadUInt32();
        if (version != DynamicLodWriter.Version)
            throw new InvalidDataException($"{path} was written by AnvilLOD version {version} of this format; this build reads version {DynamicLodWriter.Version}. Generate again.");

        uint stringCount = r.ReadUInt32();
        var strings = new string[stringCount];
        for (uint i = 0; i < stringCount; i++)
        {
            int length = r.ReadUInt16();
            var bytes = r.ReadBytes(length);
            if (bytes.Length != length) throw new InvalidDataException($"{path} ends inside its string table.");
            strings[i] = Encoding.UTF8.GetString(bytes);
        }

        uint count = r.ReadUInt32();
        var entries = new List<Entry>((int)Math.Min(count, 1_000_000u));
        for (uint i = 0; i < count; i++)
        {
            uint refPlugin = r.ReadUInt32(), refId = r.ReadUInt32(), wsPlugin = r.ReadUInt32(), wsId = r.ReadUInt32(), mesh = r.ReadUInt32();
            var position = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
            r.ReadSingle();
            r.ReadSingle();
            r.ReadSingle();                       // rotation (not needed here)
            float scale = r.ReadSingle();
            r.ReadUInt32();
            r.ReadUInt32();                       // parent plugin + local id
            uint flags = r.ReadUInt32();
            if (refPlugin >= stringCount || wsPlugin >= stringCount || mesh >= stringCount)
                throw new InvalidDataException($"{path} entry {i} names a string that is not in its table ({refPlugin}, {wsPlugin}, {mesh} of {stringCount}).");
            entries.Add(new Entry(strings[refPlugin], refId, strings[wsPlugin], wsId, strings[mesh], position, scale, flags));
        }
        return entries;
    }
}
