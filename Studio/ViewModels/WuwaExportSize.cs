// Resonance Toolkit: Studio - about how much an export will write, and the room on the drive. From the sizes in the game files; what the
// export folder already holds is not counted.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using CUE4Parse.FileProvider;
using CUE4Parse.UE4.Assets;
using ResonanceStudio.Base;
using WuwaExtract;

namespace ResonanceStudio.ViewModels;

public static class WuwaExportSize
{
    // written bytes for one byte in the game files, measured over all kinds of entries
    private const double Picture = 0.52, Mesh = 0.55, Clip = 7.5, Talk = 8.5, EffectsAll = 8.5;
    private const long EffectsOfStates = 20_000_000;   // a playable character's states and skills, whatever the size of its folder
    private const double Scene = 1.4;   // scene textures shrink less than a character's
    private const int Most = 400;   // more than these are not read one by one

    /// <summary>What to export, as the page's ticks say.</summary>
    public readonly record struct Wanted(bool Body, bool Effects, bool Animations, bool Dialogue);

    /// <summary>Bytes an export adds, and what it would write into an empty folder.</summary>
    public readonly record struct Size(long New, long All);

    private sealed record Piece(string File, long Bytes);

    private static readonly ConcurrentDictionary<string, Piece[]> Known = new(StringComparer.OrdinalIgnoreCase);   // per package: the files it leads to
    private static readonly ConcurrentDictionary<string, Piece[]> Clips = new(StringComparer.OrdinalIgnoreCase);
    private static Lazy<Dictionary<string, long>> _effects = NewEffects();
    private static readonly Regex ModelName = new(@"/([A-Za-z0-9_]*Md\d{5})(?=/|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static Lazy<Dictionary<string, long>> NewEffects() => new(ReadEffects, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>Forgets what it read, for another game folder.</summary>
    public static void Clear() { Known.Clear(); Clips.Clear(); _effects = NewEffects(); }

    /// <summary>Bytes the export of these entries adds to the folder; null when the entries do not say what they consist of.
    /// Reads files: not for the window's thread.</summary>
    public static Size? Characters(IReadOnlyList<RoleEntry> entries, Wanted want, string root, CancellationToken token)
    {
        var files = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var effects = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var read = Some(entries, out double times);
        bool known = false;
        long states = 0;
        foreach (var x in read)
        {
            token.ThrowIfCancellationRequested();
            var meshes = (x.Meshes ?? Array.Empty<string>()).Concat(x.Components?.Select(c => c.Mesh) ?? Array.Empty<string>()).Where(m => !string.IsNullOrEmpty(m)).ToList();
            known |= meshes.Count > 0 || !want.Body;
            if (want.Body) Add(files, meshes.SelectMany(m => Of(m, token)));
            if (want.Animations) Add(files, ClipsOf(x, false));
            if (want.Dialogue) Add(files, ClipsOf(x, true));
            // a model's effects lie in a folder of its name; a monster's export brings nearly all of them, a character's only with every animation
            bool character = x.Group == Roles.Characters && x.Type == EntryType.Blueprint;
            if (character && want.Effects && !want.Animations && x.Id != null && !WasWritten(x, root)) states += EffectsOfStates;
            double share = character ? want.Animations ? EffectsAll : 0
                : x.Group == Roles.Monsters && x.Type == EntryType.Blueprint || x.Type == EntryType.Skin ? want.Effects || want.Animations ? EffectsAll : 0 : 0;
            if (share > 0)
                foreach (var name in meshes.Append(x.Folder).Append(x.Blueprint ?? "").SelectMany(m => ModelName.Matches(m).Select(n => n.Groups[1].Value)).Distinct(StringComparer.OrdinalIgnoreCase))
                    effects[name] = Math.Max(share, effects.GetValueOrDefault(name));
        }
        if (!known) return null;
        double sum = states + New(files, root, token), all = states + files.Values.Sum();
        foreach (var (name, share) in effects)
            if (_effects.Value.TryGetValue(name, out long bytes))
            {
                all += bytes * share;
                sum += Math.Max(0, bytes * share - OnDisk(Path.Combine(root, "Client", "Content", "Aki", "Effect", "Niagara", "NI_" + name)));
            }
        return new Size((long)(sum * times), (long)(all * times));
    }

    /// <summary>The same for scene meshes, by their packages.</summary>
    public static Size Meshes(IReadOnlyList<string> packages, bool allLods, string root, CancellationToken token)
    {
        var files = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var read = Some(packages, out double times);
        foreach (var m in read) { token.ThrowIfCancellationRequested(); Add(files, Of(m, token)); if (allLods) files[m + "_lods.uemodel"] = files.GetValueOrDefault(m + ".uemodel"); }
        return new Size((long)(New(files, root, token) * Scene * times), (long)(files.Values.Sum() * Scene * times));
    }

    /// <summary>Evenly spread ones of a long list, and how many each stands for.</summary>
    private static List<T> Some<T>(IReadOnlyList<T> all, out double times)
    {
        times = Math.Max(1, all.Count / (double)Most);
        if (all.Count <= Most) return all.ToList();
        double step = times;
        return Enumerable.Range(0, Most).Select(i => all[(int)(i * step)]).ToList();
    }

    private static void Add(Dictionary<string, long> files, IEnumerable<Piece> pieces) { foreach (var p in pieces) files[p.File] = p.Bytes; }

    private static double New(Dictionary<string, long> files, string root, CancellationToken token)
    {
        double sum = 0;
        foreach (var (file, bytes) in files)
        {
            token.ThrowIfCancellationRequested();
            if (!File.Exists(Path.Combine(root, file)) && !(file.EndsWith(".png", StringComparison.Ordinal) && File.Exists(Path.Combine(root, file[..^4] + ".exr")))) sum += bytes;
        }
        return sum;
    }

    /// <summary>The character's own list of effects is there: they were written before.</summary>
    private static bool WasWritten(RoleEntry x, string root) => x.Blueprint != null && File.Exists(Path.Combine(root, x.Blueprint + ".ww_attachments.json"));

    private static long OnDisk(string folder)
    {
        try { return Directory.Exists(folder) ? new DirectoryInfo(folder).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length) : 0; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return 0; }
    }

    // ---------------------------------------------------------------- what a mesh leads to

    private static long Bytes(string package)
    {
        long sum = 0;
        foreach (var ext in new[] { ".uasset", ".uexp", ".ubulk" })
            if (Game.Provider.TryGetGameFile(package + ext, out var f)) sum += f.Size;
        return sum;
    }

    private static string Leaf(string package) => package.Substring(package.LastIndexOf('/') + 1);

    /// <summary>The files of a mesh, its materials' textures among them. Read once.</summary>
    private static Piece[] Of(string mesh, CancellationToken token)
    {
        if (Known.TryGetValue(mesh, out var known)) return known;
        var found = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var todo = new Queue<(string Package, int Depth)>();
        todo.Enqueue((mesh, 0));
        while (todo.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            var (p, depth) = todo.Dequeue();
            if (!seen.Add(p)) continue;
            string name = Leaf(p);
            if (name.StartsWith("T_", StringComparison.OrdinalIgnoreCase)) { found[p + ".png"] = (long)(Bytes(p) * Picture); continue; }
            if (depth > 0 && !name.StartsWith("M", StringComparison.OrdinalIgnoreCase)) continue;   // the mesh itself, then only materials and their parents
            if (depth == 0) found[p + ".uemodel"] = (long)(Bytes(p) * Mesh);
            if (depth < 4) foreach (var n in Named(p)) todo.Enqueue((n, depth + 1));
        }
        return Known[mesh] = found.Select(f => new Piece(f.Key, f.Value)).ToArray();
    }

    /// <summary>The packages a package names.</summary>
    private static IEnumerable<string> Named(string package)
    {
        IPackage p;
        try { p = Game.Provider.LoadPackage(package + ".uasset"); } catch (Exception) { yield break; }
        if (p is not Package u) yield break;
        foreach (var i in u.ImportMap)
            if (i.ClassName.Text == "Package" && i.ObjectName.Text is { } n && n.StartsWith("/Game/", StringComparison.OrdinalIgnoreCase)) yield return "Client/Content/" + n.Substring(6);
    }

    private static Piece[] ClipsOf(RoleEntry x, bool dialogue) =>
        Clips.GetOrAdd($"{dialogue}|{x.Type}|{x.Folder}|{x.Name}|{x.Blueprint}", _ =>
            (dialogue ? FaceAnims.Dialogue(Game.Provider, x) : Roles.AnimationPackages(Game.Provider, x).Concat(FaceAnims.Expressions(Game.Provider, x)))
            .Distinct(StringComparer.OrdinalIgnoreCase).Select(c => new Piece(c + ".ueanim", (long)(Bytes(c) * (dialogue ? Talk : Clip)))).ToArray());

    private static Dictionary<string, long> ReadEffects()
    {
        const string start = "/Effect/Niagara/NI_";
        var sums = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var (path, file) in Game.Provider.Files)
        {
            int i = path.IndexOf(start, StringComparison.OrdinalIgnoreCase);
            if (i < 0) continue;
            i += start.Length;
            int end = path.IndexOf('/', i);
            if (end < 0) continue;
            string name = path.Substring(i, end - i);
            sums[name] = sums.GetValueOrDefault(name) + file.Size;
        }
        return sums;
    }

    // ---------------------------------------------------------------- the line

    /// <summary>The line above Export: the size, when known, and the free space. Short is true when it will not fit.</summary>
    public static string Line(Size? size, string root, out bool tooMuch)
    {
        tooMuch = false;
        long? free = Free(root);
        string room = free is { } f ? Words(f, false) + " free" : null;
        if (size is not { } s) return room;
        // a few files never come out as they are named, so what is left of an exported model is not exactly nothing
        bool there = s.New < s.All * 0.2 && s.New < 60_000_000;
        string words = there ? "Almost all of it is there already" : "Writes about " + Words(s.New, true);
        if (free is { } left && s.New > left - 100_000_000 && !there) { tooMuch = true; return $"{words}, but only {Words(left, false)} is free"; }
        return room == null ? words : words + "  ·  " + room;
    }

    private static long? Free(string root)
    {
        try { return new DriveInfo(Path.GetPathRoot(Path.GetFullPath(root))!).AvailableFreeSpace; }
        catch (Exception) { return null; }   // a network folder has no drive to ask
    }

    private static string Words(long bytes, bool rough)
    {
        double mb = bytes / 1048576.0;   // as Windows shows them
        if (mb >= 999.5) return mb >= 99 * 1024 ? $"{mb / 1024:N0} GB" : $"{mb / 1024:N1} GB";
        if (!rough) return $"{mb:N0} MB";
        return mb < 5 ? "5 MB" : $"{(mb < 100 ? Math.Round(mb / 5) * 5 : Math.Round(mb / 10) * 10):N0} MB";
    }
}
