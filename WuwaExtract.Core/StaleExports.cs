using System.Text;
using System.Text.RegularExpressions;
using CUE4Parse.FileProvider;
using CUE4Parse.FileProvider.Vfs;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace WuwaExtract;

/// <summary>Exports from older game versions: files under Client/Content/Aki written from a
/// game package that no longer exists at that path. A dry run lists them; Apply moves them (never deletes) into
/// &lt;export root&gt;/WW_Stale/&lt;date&gt;/ with their relative paths and drops their entries from the indexes the fork writes
/// (every WW_Notifies.json, WW_Blueprints.json, WW_Exports.json, the thumbnails index), keeping a copy of each index it
/// changes in the same folder. With an archive the run could not open, nothing is decided stale (a package may sit in it).
/// Report: WW_Logs/stale_&lt;date&gt;.json and .md.</summary>
public static class StaleExports
{
    // the fork's own outputs and folders: never checked, never moved
    static bool Ours(string rel, string name) =>
        name.StartsWith("WW_", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".ww_attachments.json", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith(".ww_cues.json", StringComparison.OrdinalIgnoreCase) || name.Contains("_atlas.", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) ||
        rel.StartsWith("Client/Content/Aki/UI/Thumbnails/", StringComparison.OrdinalIgnoreCase) ||
        rel.Contains("/WW_Cues/", StringComparison.OrdinalIgnoreCase);

    // (.fbx / .glb / .gltf are not written by FModel or the fork: such files are someone's own work and are never checked)
    // a file written from a package: the package name is its name up to the first dot (sidecars add endings:
    // .niagara_transforms.json, .DA_X.niagara_transforms.json, .exr.json, .mip1.exr ...), with these last extensions
    static readonly Regex Ending = new(@"^(?<stem>[^.]+)(?<mid>\..*)?(?<ext>\.json|\.ueanim|\.uemodel|\.png|\.exr|\.hdr|\.tga|\.dds|\.psk|\.pskx|\.psa)$",
                                       RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    // name variants of one package: capped / mip / array-layer textures, all-LOD meshes, montage segments
    static readonly Regex Variant = new(@"(?:_max\d+|_MIP\d+|_LAYER\d+|_lods|_SEQ\d+)$", RegexOptions.CultureInvariant);
    static readonly Regex AssetPath = new("\"WuwaAssetPath\"\\s*:\\s*\"([^\"]+)\"", RegexOptions.CultureInvariant);

    /// <summary>The package a texture file stands for when it is a copy written beside a model (FModel's model export writes
    /// the textures a mesh uses into the mesh's folder): the WuwaAssetPath of its texture JSON, else null.</summary>
    static string CopyOf(string exportRoot, string rel, string stem)
    {
        string dir = Path.GetDirectoryName(Path.Combine(exportRoot, rel.Replace('/', Path.DirectorySeparatorChar)))!;
        string bare = stem;
        for (string t; (t = Variant.Replace(bare, "")) != bare && t.Length > 0; ) bare = t;
        foreach (var j in new[] { Path.Combine(dir, stem + ".json"), Path.Combine(dir, bare + ".json") }.Distinct())
        {
            if (!File.Exists(j)) continue;
            try
            {
                var m = AssetPath.Match(File.ReadAllText(j));
                if (!m.Success) continue;
                string v = m.Groups[1].Value;   // "Aki/..." under Client/Content, or an engine path "Engine/EngineMaterials/..."
                return v.StartsWith("Engine/", StringComparison.OrdinalIgnoreCase)
                    ? (v.StartsWith("Engine/Content/", StringComparison.OrdinalIgnoreCase) ? v : "Engine/Content/" + v.Substring("Engine/".Length))
                    : "Client/Content/" + v;
            }
            catch (IOException) { }
        }
        return null;
    }

    static string Kind(string ext) => ext.ToLowerInvariant() switch
    {
        ".ueanim" => "ueanim",
        ".uemodel" => "uemodel",
        ".png" or ".exr" or ".hdr" or ".tga" or ".dds" => "texture",
        ".json" => "json",
        _ => "other",
    };

    public static JObject Run(IFileProvider prov, string exportRoot, bool apply, Action<string> log, CancellationToken cancel = default)
    {
        string date = DateTime.Now.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        string aki = Path.Combine(exportRoot, "Client", "Content", "Aki");
        int locked = (prov as IVfsFileProvider)?.UnloadedVfs.Count ?? 0;

        // every package path in the mounted archives (without extension)
        var exists = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var k in prov.Files.Keys)
        {
            int dot = k.LastIndexOf('.'), slash = k.LastIndexOf('/');
            exists.Add(dot > slash ? k.Substring(0, dot) : k);
        }
        log?.Invoke($"stale exports: {exists.Count:N0} packages in the game files, {(locked == 0 ? "every archive open" : $"{locked} archive(s) could not be opened")}");

        bool Present(string pkg)
        {   // the package itself, a variant of its name, or a package it sits inside (landscape files, component meshes)
            for (string s = pkg; ; )
            {
                if (exists.Contains(s)) return true;
                string t = Variant.Replace(s, "");
                if (t == s || t.Length == 0) break;
                s = t;
            }
            for (string d = pkg; (d = d.Contains('/') ? d.Substring(0, d.LastIndexOf('/')) : null) != null && d.Length > "Client/Content/Aki".Length; )
                if (exists.Contains(d)) return true;
            return false;
        }

        var stale = new List<(string rel, string pkg, string kind)>();
        var undecided = new List<(string rel, string pkg, string kind, string why)>();
        var notChecked = new SortedDictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        int checkedFiles = 0, copies = 0;
        if (Directory.Exists(aki))
        {
            // (outcome, relative path, package, kind or extension) of a file; reading the texture JSONs beside the copies is most of the work
            (char what, string rel, string pkg, string kind) Decide(string f)
            {
                string rel = Path.GetRelativePath(exportRoot, f).Replace(Path.DirectorySeparatorChar, '/');
                string name = Path.GetFileName(f);
                if (Ours(rel, name)) return default;
                var m = Ending.Match(name);
                if (!m.Success) { string e = Path.GetExtension(name); return ('x', rel, null, e.Length > 0 ? e : "(none)"); }
                string dir = rel.Substring(0, rel.LastIndexOf('/'));
                string stem = m.Groups["stem"].Value;
                string pkg = dir + "/" + stem;
                if (Present(pkg)) return ('p', rel, pkg, null);
                for (string t; (t = Variant.Replace(pkg, "")) != pkg && t.Length > 0; ) pkg = t;
                string kind = Kind(m.Groups["ext"].Value);
                if (kind is "texture" or "json")
                {   // a texture copy beside a model: its own package decides; without a recorded one it cannot be told
                    // from a texture that moved, so it is not decided
                    string real = CopyOf(exportRoot, rel, stem);
                    if (real != null) { if (Present(real)) return ('c', rel, pkg, kind); }
                    else if (kind == "texture" || IsTextureJson(f))
                        return ('u', rel, pkg, "texture");
                }
                return ('s', rel, pkg, kind);
            }
            foreach (var (what, rel, pkg, kind) in Directory.EnumerateFiles(aki, "*", SearchOption.AllDirectories)
                         .AsParallel().AsOrdered().WithDegreeOfParallelism(Math.Clamp(Environment.ProcessorCount / 2, 1, 8)).WithCancellation(cancel).Select(Decide))
            {
                if (what == default) continue;
                if (what == 'x') { notChecked[kind] = notChecked.GetValueOrDefault(kind) + 1; continue; }
                checkedFiles++;
                if (what == 'c') copies++;
                else if (what == 'u') undecided.Add((rel, pkg, kind, "a texture copy beside a model without WuwaAssetPath: it may stand for a texture elsewhere"));
                else if (what == 's') stale.Add((rel, pkg, kind));
            }
        }
        var stalePkgs = new HashSet<string>(stale.Select(s => s.pkg), StringComparer.OrdinalIgnoreCase);

        // the same name elsewhere in the game (BaseAnim -> BaseAnim3)
        var leaves = new HashSet<string>(stalePkgs.Concat(undecided.Select(u => u.pkg)).Select(p => p.Substring(p.LastIndexOf('/') + 1)), StringComparer.OrdinalIgnoreCase);
        var elsewhere = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var k in prov.Files.Keys)
        {
            if (!(k.EndsWith(".uasset", StringComparison.OrdinalIgnoreCase) || k.EndsWith(".umap", StringComparison.OrdinalIgnoreCase))) continue;
            string p = k.Substring(0, k.LastIndexOf('.')), leaf = p.Substring(p.LastIndexOf('/') + 1);
            if (leaves.Contains(leaf)) (elsewhere.TryGetValue(leaf, out var l) ? l : elsewhere[leaf] = new List<string>()).Add(p);
        }
        string NewPath(string pkg)
        {
            string leaf = pkg.Substring(pkg.LastIndexOf('/') + 1);
            if (!elsewhere.TryGetValue(leaf, out var l)) return null;
            // the candidate sharing the longest folder prefix with the old path
            return l.OrderByDescending(c => CommonPrefix(c, pkg)).ThenBy(c => c, StringComparer.Ordinal).First();
        }

        bool decide = locked == 0;
        string staleRoot = Path.Combine(exportRoot, "WW_Stale", date);

        // index entries of the stale packages
        var indexChanges = new JArray();
        var indexes = new List<(string path, string listKey, bool lower)>();
        if (Directory.Exists(aki))
            foreach (var n in Directory.EnumerateFiles(aki, "WW_Notifies.json", SearchOption.AllDirectories)) indexes.Add((n, "animations", false));
        indexes.Add((Path.Combine(aki, "WW_Blueprints.json"), "blueprints", false));
        indexes.Add((Path.Combine(aki, "WW_Exports.json"), "exports", false));
        indexes.Add((Path.Combine(aki, "UI", "Thumbnails", "WW_Thumbnails.json"), "entries", true));
        foreach (var (path, listKey, lower) in indexes)
        {
            if (!File.Exists(path) || stalePkgs.Count == 0) continue;
            JObject doc;
            try { doc = JObject.Parse(File.ReadAllText(path, Encoding.UTF8)); }
            catch (JsonException e) { log?.Invoke($"stale exports: {path}: not read ({e.Message})"); continue; }
            if (doc[listKey] is not JObject list) continue;
            var gone = list.Properties().Where(p => stalePkgs.Contains(p.Name)).Select(p => p.Name).ToList();
            if (gone.Count == 0) continue;
            string rel = Path.GetRelativePath(exportRoot, path).Replace(Path.DirectorySeparatorChar, '/');
            indexChanges.Add(new JObject { ["index"] = rel, ["entries_removed"] = new JArray(gone) });
            if (!apply || !decide) continue;
            string copy = Path.Combine(staleRoot, rel.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
            if (!File.Exists(copy)) File.Copy(path, copy);   // the index as it was before this run's first change
            foreach (var g in gone) list.Remove(g);
            AtomicFile.WriteAllText(path, doc.ToString(Formatting.Indented));
        }

        // the files
        int moved = 0;
        var files = new JArray();
        foreach (var (rel, pkg, kind) in stale)
        {
            var e = new JObject { ["file"] = rel, ["kind"] = kind, ["package"] = pkg, ["now_in_game"] = NewPath(pkg) };
            if (apply && decide)
            {
                string src = Path.Combine(exportRoot, rel.Replace('/', Path.DirectorySeparatorChar));
                string dst = Path.Combine(staleRoot, rel.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
                if (File.Exists(dst)) dst = Path.Combine(Path.GetDirectoryName(dst)!, Path.GetFileNameWithoutExtension(dst) + "." + DateTime.Now.Ticks + Path.GetExtension(dst));
                File.Move(src, dst);
                e["moved_to"] = Path.GetRelativePath(exportRoot, dst).Replace(Path.DirectorySeparatorChar, '/');
                moved++;
            }
            files.Add(e);
        }

        static string Top(string rel) { var p = rel.Split('/'); return p.Length > 5 ? p[3] + "/" + p[4] : p.Length > 4 ? p[3] : rel; }
        var report = new JObject
        {
            ["format"] = "wuwa.stale_exports", ["version"] = 1, ["generated"] = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss", System.Globalization.CultureInfo.InvariantCulture),
            ["export_root"] = exportRoot, ["applied"] = apply && decide,
            ["archives_not_opened"] = locked,
            ["rule"] = "a file under Client/Content/Aki written from a game package (by its name, its _max<N> / _MIP / _LAYER / _lods variants, or a package folder it sits in) whose package is not in the game files; the fork's own WW_*, attachments, cues, atlases, thumbnails and WW_Cues are never checked",
            ["files_checked"] = checkedFiles,
            ["not_checked_by_extension"] = JObject.FromObject(notChecked),
            ["counts"] = new JObject
            {
                ["files"] = stale.Count, ["packages"] = stalePkgs.Count, ["moved"] = moved,
                ["by_kind"] = JObject.FromObject(stale.GroupBy(s => s.kind).OrderBy(g => g.Key).ToDictionary(g => g.Key, g => g.Count())),
                ["by_folder"] = JObject.FromObject(stale.GroupBy(s => Top(s.rel)).OrderByDescending(g => g.Count()).ToDictionary(g => g.Key, g => g.Count())),
                ["packages_found_elsewhere"] = stalePkgs.Count(p => NewPath(p) != null),
            },
            ["moved_to"] = apply && decide ? Path.GetRelativePath(exportRoot, staleRoot).Replace(Path.DirectorySeparatorChar, '/') : null,
            [decide ? "files" : "could_not_decide"] = files,
            ["texture_copies_kept"] = copies,
            ["undecided_texture_copies"] = new JArray(undecided.Select(u => new JObject { ["file"] = u.rel, ["package"] = u.pkg, ["why"] = u.why, ["found_in_game"] = NewPath(u.pkg) })),
            ["index_entries"] = indexChanges,
        };
        if (!decide) report["could_not_decide_note"] = $"{locked} archive(s) could not be opened, so a package missing from the opened ones may be in them; nothing is stale until a run opens every archive (FModel's WuWa > Clean Up Old Exports, or --keys-from-fmodel)";

        string logs = Path.Combine(exportRoot, "WW_Logs");
        Directory.CreateDirectory(logs);
        string rp = Path.Combine(logs, $"stale_{date}.json");
        AtomicFile.WriteAllText(rp, report.ToString(Formatting.Indented));
        AtomicFile.WriteAllText(Path.ChangeExtension(rp, ".md"), Markdown(report, stale.Count));
        log?.Invoke($"stale exports: {stale.Count:N0} files of {stalePkgs.Count:N0} packages {(decide ? (apply ? $"moved to {staleRoot}" : "found (dry run, nothing moved)") : "could not be decided (archives not opened)")}; " +
                    $"{indexChanges.Sum(x => ((JArray)x["entries_removed"]).Count)} index entries in {indexChanges.Count} indexes; report {rp}");
        return report;
    }

    static bool IsTextureJson(string f)
    {
        try
        {
            using var sr = new StreamReader(f);
            var buf = new char[4096]; int n = sr.Read(buf, 0, buf.Length);
            return new string(buf, 0, n).Contains("\"Type\": \"Texture", StringComparison.Ordinal);
        }
        catch (IOException) { return false; }
    }

    static int CommonPrefix(string a, string b)
    {
        int n = Math.Min(a.Length, b.Length), i = 0;
        while (i < n && char.ToLowerInvariant(a[i]) == char.ToLowerInvariant(b[i])) i++;
        return i;
    }

    static string Markdown(JObject r, int total)
    {
        var sb = new StringBuilder();
        bool applied = (bool)r["applied"];
        sb.AppendLine($"# Exports from older game versions ({r["generated"]})").AppendLine();
        sb.AppendLine($"- **Export root:** `{r["export_root"]}`");
        sb.AppendLine($"- **Run:** {(applied ? $"applied: the files were moved to `{r["moved_to"]}`" : (int)r["archives_not_opened"] > 0 ? $"not decided: {r["archives_not_opened"]} archive(s) could not be opened" : "dry run: nothing moved")}");
        sb.AppendLine($"- **Files checked:** {r["files_checked"]}; stale: {total} files of {r["counts"]["packages"]} packages ({r["counts"]["packages_found_elsewhere"]} found elsewhere in the game)");
        sb.AppendLine().AppendLine("| Kind | Files |").AppendLine("|---|---|");
        foreach (var p in ((JObject)r["counts"]["by_kind"]).Properties()) sb.AppendLine($"| {p.Name} | {p.Value} |");
        sb.AppendLine().AppendLine("| Folder | Files |").AppendLine("|---|---|");
        foreach (var p in ((JObject)r["counts"]["by_folder"]).Properties()) sb.AppendLine($"| {p.Name} | {p.Value} |");
        var idx = (JArray)r["index_entries"];
        sb.AppendLine().AppendLine($"**Index entries{(applied ? " removed" : " to remove")}:** {idx.Sum(x => ((JArray)x["entries_removed"]).Count)} in {idx.Count} indexes.");
        foreach (var x in idx.Take(30)) sb.AppendLine($"- `{x["index"]}`: {((JArray)x["entries_removed"]).Count}");
        sb.AppendLine().AppendLine("Every file, with its package's new path in the game when one was found, is in the .json beside this file.");
        if (applied) sb.AppendLine().AppendLine($"To undo: move the contents of `{r["moved_to"]}` back into the export root (the changed indexes are there as they were).");
        return sb.ToString();
    }
}
