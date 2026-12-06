using Mutagen.Bethesda.Plugins.Cache;
using Mutagen.Bethesda.Plugins.Records;

namespace AnvilLOD.Plugins;

public static class PartialForms
{
    public const uint Flag = 0x4000;

    public static bool IsPartial(IMajorRecordGetter record) => (record.MajorRecordFlagsRaw & Flag) != 0;

    public static T Whole<T>(ILinkCache cache, T winner) where T : class, IMajorRecordGetter
        => !IsPartial(winner) ? winner : cache.ResolveAll<T>(winner.FormKey).FirstOrDefault(r => !IsPartial(r)) ?? winner;
}
