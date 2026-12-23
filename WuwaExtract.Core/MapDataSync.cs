using System.Text;
using System.Text.RegularExpressions;
using CUE4Parse.FileProvider;

namespace WuwaExtract;

/// <summary>After a map export: brings the shared map data beside it up to date. The lists a map window reads (every
/// WW_MapLocations / WW_MapIndex / WW_MapTiles file) and the world map's pictures are built once into the map data folder; an
/// export folder that holds none, or those of an older game version, gets them from there. The pictures go first and the lists
/// last, each under a temporary name until complete, so a stopped copy is taken up again by the next export. Also writes the
/// weather list again when the export folder's is from an older game version.</summary>
public static class MapDataSync
{
    const string Pictures = "Client/Content/Aki/UI/UIResources/UiWorldMap/Image";
    static readonly Regex Version = new("\"game_version\"\\s*:\\s*\"([^\"]*)\"", RegexOptions.CultureInvariant);

    public sealed record Result(int Lists, int Files, long Bytes, int Failed, bool DataOlder);

    /// <summary>The game version in a list's header; null when the file is missing or names none.</summary>
    static string VersionOf(string path)
    {
        if (!File.Exists(path)) return null;
        using var r = new StreamReader(path, Encoding.UTF8);
        var head = new char[4096];
        int n = r.ReadBlock(head, 0, head.Length);
        return Version.Match(new string(head, 0, n)) is { Success: true } m ? m.Groups[1].Value : null;
    }

    /// <summary>Whether version a is older than b: by the build number, else by the text (a date sorts as text).</summary>
    static bool Older(string a, string b)
    {
        if (string.IsNullOrEmpty(b) || a == b) return false;
        if (string.IsNullOrEmpty(a)) return true;
        const string build = "steam build ";
        if (a.StartsWith(build, StringComparison.Ordinal) && b.StartsWith(build, StringComparison.Ordinal)
            && long.TryParse(a.AsSpan(build.Length), out var x) && long.TryParse(b.AsSpan(build.Length), out var y)) return x < y;
        return a.StartsWith(build, StringComparison.Ordinal) != b.StartsWith(build, StringComparison.Ordinal) || string.CompareOrdinal(a, b) < 0;
    }

    /// <summary>Copies what differs from the map data folder to the export folder. The log lines start with "map data:".</summary>
    public static Result Run(string dataRoot, string exportRoot, string gameVersion, Action<string> log, CancellationToken cancel = default)
    {
        var none = new Result(0, 0, 0, 0, false);
        if (string.IsNullOrEmpty(dataRoot)) return none;
        static string Full(string p) => Path.GetFullPath(p).TrimEnd('\\', '/');
        dataRoot = Full(dataRoot); exportRoot = Full(exportRoot);
        if (dataRoot.Equals(exportRoot, StringComparison.OrdinalIgnoreCase)) return none;

        string locations = MapPanelData.LocationsPath(dataRoot);
        string have = VersionOf(locations);
        if (have == null) { log?.Invoke("map data: none built yet, so the export folder's map lists stay as they are"); return none; }
        if (Older(have, gameVersion))
        {
            log?.Invoke($"map data: older than the game ({have}, the game is {gameVersion}). The export folder's map lists stay as they are; press Build map data, then export again");
            return none with { DataOlder = true };
        }

        // the lists that are missing or older in the export folder (one left from a world the game no longer has is not passed on)
        string To(string file) => Path.Combine(exportRoot, Path.GetRelativePath(dataRoot, file));
        var lists = new List<string>();
        string maps = Path.GetDirectoryName(locations)!, pictures = Path.Combine(dataRoot, Pictures.Replace('/', Path.DirectorySeparatorChar));
        lists.AddRange(Directory.EnumerateFiles(maps, "WW_MapIndex_*.json", SearchOption.AllDirectories));
        if (Directory.Exists(pictures)) lists.AddRange(Directory.EnumerateFiles(pictures, "WW_MapTiles_*.json", SearchOption.AllDirectories));
        lists.Add(locations);   // the last one: the list the others are found by
        lists = lists.Where(f => f.EndsWith(".json", StringComparison.OrdinalIgnoreCase) && VersionOf(f) is { } v && !Older(v, gameVersion) && Older(VersionOf(To(f)), v)).ToList();
        if (lists.Count == 0) { log?.Invoke("map data: the export folder is up to date"); return none; }

        int files = 0, failed = 0; long bytes = 0;
        bool Copy(string from)
        {
            cancel.ThrowIfCancellationRequested();
            string to = To(from), part = to + ".part" + Environment.ProcessId;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                File.Copy(from, part, true);
                File.Move(part, to, true);
                files++; bytes += new FileInfo(to).Length;
                return true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                failed++;
                if (failed <= 5) log?.Invoke($"map data: not copied: {to}: {e.Message}");
                try { File.Delete(part); } catch (Exception x) when (x is IOException or UnauthorizedAccessException) { }
                return false;
            }
        }
        // left by a copy that was stopped
        AtomicFile.CleanParts(Path.Combine(exportRoot, Pictures.Replace('/', Path.DirectorySeparatorChar)));
        // the world map's folders, and the pictures elsewhere that the location list names (banners, emblems), with their JSON
        var named = Regex.Matches(File.ReadAllText(locations, Encoding.UTF8), "\"(Client/Content/Aki/[^\"]+)\\.png\"", RegexOptions.CultureInvariant).Select(m => m.Groups[1].Value)
            .Where(p => !p.StartsWith(Pictures + "/", StringComparison.OrdinalIgnoreCase)).Distinct(StringComparer.OrdinalIgnoreCase)
            .SelectMany(p => new[] { p + ".png", p + ".json" }).Select(p => Path.Combine(dataRoot, p.Replace('/', Path.DirectorySeparatorChar))).Where(File.Exists);
        foreach (var f in (Directory.Exists(pictures) ? Directory.EnumerateFiles(pictures, "*", SearchOption.AllDirectories) : Enumerable.Empty<string>()).Concat(named).ToList())
            if (!Path.GetFileName(f).StartsWith("WW_", StringComparison.OrdinalIgnoreCase) && !f.Contains(".part", StringComparison.OrdinalIgnoreCase) && !Same(f, To(f))) Copy(f);
        if (failed > 0) { log?.Invoke($"map data: {failed} pictures could not be copied, so the lists wait for the next export"); return new Result(0, files, bytes, failed, false); }
        int done = lists.Count(Copy);
        log?.Invoke(FormattableString.Invariant($"map data: export folder brought up to {have}: {done} lists and {files - done} picture files copied ({bytes / 1048576.0:F0} MB)") + (failed > 0 ? $", {failed} failed" : ""));
        return new Result(done, files, bytes, failed, false);
    }

    static bool Same(string a, string b)
    {
        var x = new FileInfo(a); var y = new FileInfo(b);
        return y.Exists && x.Length == y.Length && File.ReadAllBytes(a).AsSpan().SequenceEqual(File.ReadAllBytes(b));
    }

    /// <summary>Writes the weather list and its data assets again when the export folder has one of an older game version.</summary>
    public static void Weathers(IFileProvider prov, string exportRoot, string gameVersion, Action<string> log, CancellationToken cancel = default)
    {
        string index = Path.Combine(exportRoot, WuwaExtract.Weathers.IndexFile.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(index) || !Older(VersionOf(index), gameVersion)) return;
        // into a folder of its own first: an export leaves files that are there already as they are, and these may have changed
        string staging = Path.Combine(AtomicFile.StagingRoot(exportRoot), "weathers");
        try
        {
            using var packages = new ImportCache();
            var ex = new ChainExtractor(prov, new ChainOptions
            {
                OutDir = staging, MaxDepth = 0, WriteNiagaraTransforms = false, FollowBullets = false, FollowMontageSegments = false, Cancel = cancel,
            });
            var r = WuwaExtract.Weathers.Run(prov, staging, p => { cancel.ThrowIfCancellationRequested(); ex.Run(p, "weather"); }, null, gameVersion);
            foreach (var f in Directory.EnumerateFiles(staging, "*", SearchOption.AllDirectories).OrderBy(f => f == r.Index).ToList())
            {
                string to = Path.Combine(exportRoot, Path.GetRelativePath(staging, f));
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                File.Move(f, to, true);
            }
            log?.Invoke($"map data: weather list written again for {gameVersion}: {r.Weathers} weathers, {r.Missing.Count} missing");
        }
        catch (Exception e) when (e is not OperationCanceledException) { log?.Invoke($"map data: weather list not written: {e.GetType().Name}: {e.Message}"); }
        finally
        {
            try { if (Directory.Exists(staging)) Directory.Delete(staging, true); Directory.Delete(Path.GetDirectoryName(staging)!, false); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }
}
