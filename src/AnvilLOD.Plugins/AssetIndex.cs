using System.Collections.Concurrent;
using System.Diagnostics;
using AnvilLOD.Core.Pipeline;
using AnvilLOD.Core.World;
using Mutagen.Bethesda;
using Mutagen.Bethesda.Archives;

namespace AnvilLOD.Plugins;

/// <summary>
/// Loose files + BSAs resolved once, with load-order priority (loose beats any archive,
/// later archives beat earlier ones).
/// <para>
/// Mutagen's built-in <c>ArchiveAssetProvider</c> re-opens every BSA on every lookup, which is
/// far too slow for LOD work (tens of thousands of lookups). This builds the archive index
/// once up front and checks loose files lazily, so it also works through MO2's VFS without
/// enumerating the whole Data folder.
/// </para>
/// </summary>
public sealed class AssetIndex : IAssetSource
{
    private readonly Func<string, FileInfo?> _looseResolver;
    private readonly Func<string, IEnumerable<string>> _looseEnumerator;
    private readonly Dictionary<string, ArchiveEntry> _archived;
    private readonly ConcurrentDictionary<string, FileInfo?> _looseCache = new(StringComparer.Ordinal);

    /// <summary>Archives that were read.</summary>
    public int ArchiveCount { get; }
    public int ArchivedFileCount => _archived.Count;

    /// <summary>Archives that could not be read (a corrupt file, or names Mutagen cannot decode), each as "name: reason". They are left out.</summary>
    public IReadOnlyList<string> SkippedArchives { get; }
    public TimeSpan IndexTime { get; }

    private sealed record ArchiveEntry(string ArchiveName, IArchiveFile File);

    private AssetIndex(Func<string, FileInfo?> looseResolver, Func<string, IEnumerable<string>> looseEnumerator,
        Dictionary<string, ArchiveEntry> archived, int archiveCount, TimeSpan time, IReadOnlyList<string> skipped)
    {
        SkippedArchives = skipped;
        _looseResolver = looseResolver;
        _looseEnumerator = looseEnumerator;
        _archived = archived;
        ArchiveCount = archiveCount;
        IndexTime = time;
    }

    /// <summary>Plain Data folder (or MO2 VFS): Mutagen decides which BSAs load; loose files are checked on demand.</summary>
    /// <param name="pathFilter">Optional filter on normalized paths (e.g. "meshes\\") to keep the index small.</param>
    /// <param name="pluginOrder">Plugin file names in load order; only used to order the archives if Mutagen can't.</param>
    public static AssetIndex Build(GameRelease release, string dataFolder, Func<string, bool>? pathFilter = null,
        IReadOnlyList<string>? pluginOrder = null)
    {
        List<string> archives;
        try
        {
            archives = Archive.GetApplicableArchivePaths(release, dataFolder).Select(p => p.Path).ToList();
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotImplementedException)
        {
            // Mutagen's archive ordering throws for some archive names (seen on a 3,600-plugin Steam install).
            // Order them ourselves: base game first, then each plugin's archives in load order.
            archives = ArchiveOrder.LowToHigh(Directory.EnumerateFiles(dataFolder, "*.bsa"), pluginOrder ?? []);
        }
        IEnumerable<string> EnumerateLoose(string prefix)
        {
            var dir = Path.Combine(dataFolder, prefix.TrimEnd('\\').Replace('\\', Path.DirectorySeparatorChar));
            if (!Directory.Exists(dir)) yield break;
            var opts = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true };
            foreach (var f in Directory.EnumerateFiles(dir, "*", opts))
                yield return GamePath.Normalize(Path.GetRelativePath(dataFolder, f));
        }

        return Create(release, archives, EnumerateLoose, key =>
        {
            var fi = new FileInfo(Path.Combine(dataFolder, key.Replace('\\', Path.DirectorySeparatorChar)));
            return fi.Exists ? fi : null;
        }, pathFilter);
    }

    /// <summary>
    /// Explicit archive list (lowest priority first) and loose-file resolver — used for MO2 instances
    /// read straight from disk.
    /// </summary>
    public static AssetIndex Create(GameRelease release, IReadOnlyList<string> archivesLowToHigh,
        Func<string, IEnumerable<string>> looseEnumerator,
        Func<string, FileInfo?> looseResolver, Func<string, bool>? pathFilter = null)
    {
        var sw = Stopwatch.StartNew();
        var map = new Dictionary<string, ArchiveEntry>(StringComparer.Ordinal);
        var skipped = new List<string>();

        foreach (var archivePath in archivesLowToHigh)
        {
            var name = Path.GetFileName(archivePath);
            // The name table is read lazily, so a bad archive (e.g. "Strings section was not able to be read: did not end all
            // of its strings in null bytes", seen with a mod whose BSA holds non-ASCII file names) throws while the files are
            // listed. Collect them first so a half-read archive adds nothing, and skip the archive rather than the whole run.
            List<(string Key, IArchiveFile File)> entries = [];
            try
            {
                var reader = Archive.CreateReader(release, archivePath);
                foreach (var f in reader.Files)
                {
                    var key = GamePath.Normalize(f.Path);
                    if (pathFilter is not null && !pathFilter(key)) continue;
                    entries.Add((key, f));
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                skipped.Add($"{name}: {ex.GetBaseException().Message}");
                continue;
            }
            foreach (var (key, f) in entries) map[key] = new ArchiveEntry(name, f); // later archive wins
        }

        return new AssetIndex(looseResolver, looseEnumerator, map, archivesLowToHigh.Count - skipped.Count, sw.Elapsed, skipped);
    }

    /// <summary>All data-relative paths (normalized) under a prefix such as "meshes\\", from loose files and BSAs.</summary>
    public IEnumerable<string> EnumeratePaths(string prefix)
    {
        prefix = GamePath.Normalize(prefix);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var k in _looseEnumerator(prefix))
            if (k.StartsWith(prefix, StringComparison.Ordinal) && seen.Add(k)) yield return k;
        foreach (var k in _archived.Keys)
            if (k.StartsWith(prefix, StringComparison.Ordinal) && seen.Add(k)) yield return k;
    }

    private FileInfo? Loose(string key) => _looseCache.GetOrAdd(key, _looseResolver);

    /// <summary>
    /// A folder read as the lowest-priority layer (below every mod and archive): files AnvilLOD made itself, such as tree billboards rendered
    /// without TexGen. Not cached, because those files appear while a run is going on.
    /// </summary>
    public string? FallbackRoot { get; set; }

    private FileInfo? Fallback(string key)
    {
        if (FallbackRoot is not { } root) return null;
        var fi = new FileInfo(Path.Combine(root, key.Replace('\\', Path.DirectorySeparatorChar)));
        return fi.Exists ? fi : null;
    }

    /// <summary>
    /// True when the file exists only in the fallback folder (a tree billboard AnvilLOD drew into its own cache): not loose and not in an archive,
    /// so the game cannot see it unless it is written into the output.
    /// </summary>
    public bool IsFallbackOnly(string dataRelativePath)
    {
        var key = GamePath.Normalize(dataRelativePath);
        return Loose(key) is null && !_archived.ContainsKey(key) && Fallback(key) is not null;
    }

    /// <summary>Copies a fallback-only file to <c>outputFolder\path</c>. False when the file is not fallback-only.</summary>
    public bool CopyFallbackTo(string dataRelativePath, string outputFolder)
    {
        var key = GamePath.Normalize(dataRelativePath);
        if (!IsFallbackOnly(key) || Fallback(key) is not { } fi) return false;
        var target = Path.Combine(outputFolder, key.Replace('\\', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        fi.CopyTo(target, overwrite: true);
        return true;
    }

    public bool Exists(string dataRelativePath)
    {
        var key = GamePath.Normalize(dataRelativePath);
        return Loose(key) is not null || _archived.ContainsKey(key) || Fallback(key) is not null;
    }

    public bool TryOpen(string dataRelativePath, out Stream stream)
    {
        var key = GamePath.Normalize(dataRelativePath);
        if (Loose(key) is { Exists: true } fi)
        {
            stream = fi.OpenRead();
            return true;
        }
        if (_archived.TryGetValue(key, out var e))
        {
            stream = new MemoryStream(e.File.GetBytes(), writable: false);
            return true;
        }
        if (Fallback(key) is { } fb)
        {
            stream = fb.OpenRead();
            return true;
        }
        stream = Stream.Null;
        return false;
    }

    /// <summary>
    /// When set, a loose file is fingerprinted by what is IN it, not by its last-write time, so a support app that rewrites a file with the same
    /// content does not change the fingerprint. Archived files are still identified by archive name and size.
    /// </summary>
    public HashCache? ContentHashes { get; set; }

    public string? Fingerprint(string dataRelativePath)
    {
        var key = GamePath.Normalize(dataRelativePath);
        // Exists, not just present: a mod manager reinstalling a mod removes files while the run is going, and the loose resolver caches the
        // FileInfo it saw. Reading Length of a file that is gone threw FileNotFoundException and took the whole run down with it.
        if (Loose(key) is { Exists: true } fi) return ContentHashes is null ? $"L:{fi.Length}:{fi.LastWriteTimeUtc.Ticks}" : $"C:{fi.Length}:{ContentHashes.HashOf(fi)}";
        if (_archived.TryGetValue(key, out var e)) return $"A:{e.ArchiveName}:{e.File.Size}";
        if (Fallback(key) is { } fb) return ContentHashes is null ? $"F:{fb.Length}:{fb.LastWriteTimeUtc.Ticks}" : $"C:{fb.Length}:{ContentHashes.HashOf(fb)}";
        return null;
    }

    /// <summary>Where the winning copy comes from — handy for reports ("loose" or the BSA name).</summary>
    public string? SourceOf(string dataRelativePath)
    {
        var key = GamePath.Normalize(dataRelativePath);
        if (Loose(key) is not null) return "loose";
        if (_archived.TryGetValue(key, out var e)) return e.ArchiveName;
        return Fallback(key) is not null ? "AnvilLOD cache" : null;
    }
}
