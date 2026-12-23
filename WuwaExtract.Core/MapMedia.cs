using System.Text;
using System.Text.RegularExpressions;
using CUE4Parse.FileProvider;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace WuwaExtract;

/// <summary>Two sidecars of an exported map or interior, read from its manifest without changing it:
/// &lt;stem&gt;_Media.json, per video-screen actor the clip it plays (the placement's media data asset, its media source,
/// the movie file under the export root), and &lt;stem&gt;_Animated.json, a list of everything in the export that animates
/// from a media file, a frame parameter or a sequence, so an import can find each kind.</summary>
public static class MapMedia
{
    public const string MediaFormat = "wuwa.map_media", AnimatedFormat = "wuwa.map_animated";
    public const int Version = 1;

    public sealed class Result
    {
        public string MediaPath, AnimatedPath;
        public int Screens, Resolved, FilesPresent;
        public readonly List<string> Errors = new();
    }

    // actor classes that play a media file on a mesh (class name prefixes) and what player they use
    static readonly (string prefix, string player)[] Players =
    {
        ("MediaPlayForModel_Extra", "extra"), ("MediaPlayForModel_Special", "special"), ("MediaPlayForModel", "shared"),
        ("BP_MeshMediaPlayer_Extra", "mesh_extra"), ("BP_MeshMediaPlayer", "mesh"), ("BP_MeshTexturePlayer", "texture"),
    };
    static readonly Regex MediaType = new(@"^(MediaPlayer|MediaTexture|FileMediaSource|StreamMediaSource|ImgMediaSource|PlatformMediaSource|MediaSource|MediaPlaylist)'", RegexOptions.Compiled);
    static readonly Regex FrameParam = new(@"VertexAnim|\bVAT|VAT_|VATDecode|SubUV|SubUv|Flipbook|Framerate|FrameRate|Playback FPS|AnimFPS|^Frames$|PlayingChunk|NumberOfChunks|Movation|FlowSpeed", RegexOptions.Compiled);
    static readonly Regex SequenceClass = new(@"LevelSequence|SequenceActor|Timeline|MaterialParameterCollection", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static string MediaPathFor(string manifestPath) => Sidecar(manifestPath, "_Media.json");
    public static string AnimatedPathFor(string manifestPath) => Sidecar(manifestPath, "_Animated.json");
    static string Sidecar(string m, string suffix) => Path.Combine(Path.GetDirectoryName(m) ?? "", Path.GetFileNameWithoutExtension(m) + suffix);

    public static Result Run(IFileProvider prov, string exportRoot, string manifestPath, Action<string> log, CancellationToken cancel = default)
    {
        var manifest = JObject.Parse(File.ReadAllText(manifestPath, Encoding.UTF8));
        return Run(prov, exportRoot, manifestPath, manifest, log, cancel);
    }

    public static Result Run(IFileProvider prov, string exportRoot, string manifestPath, JObject manifest, Action<string> log, CancellationToken cancel = default)
    {
        var res = new Result();
        exportRoot = Path.GetFullPath(exportRoot);
        var P = new MapManifest.Packages(prov);
        var actors = (manifest["actors"] as JArray ?? new JArray()).OfType<JObject>().ToList();
        var components = (manifest["components"] as JArray ?? new JArray()).OfType<JObject>().ToList();

        // ---------------------------------------------------------------- 1. video screens
        var screens = new JArray();
        var playerCache = new Dictionary<string, JObject>(StringComparer.OrdinalIgnoreCase);
        foreach (var a in actors)
        {
            cancel.ThrowIfCancellationRequested();
            string cls = (string)a["class"] ?? "";
            string player = Players.FirstOrDefault(p => cls.StartsWith(p.prefix, StringComparison.OrdinalIgnoreCase)).player;
            if (player == null) continue;
            res.Screens++;
            var row = new JObject { ["actor"] = a["id"], ["class"] = cls, ["bp_class"] = a["bp_class"], ["player"] = player, ["world"] = a["world"]?.DeepClone(), ["in_box"] = a["in_box"] };
            try { Screen(P, exportRoot, a, row, playerCache, res); }
            catch (OperationCanceledException) { throw; }
            catch (Exception e) { row["unresolved"] = "error: " + e.Message; res.Errors.Add($"{a["id"]}: {e.Message}"); }
            if ((string)row["source"] != null) res.Resolved++;
            if ((bool?)row["file_present"] == true) res.FilesPresent++;
            screens.Add(row);
        }
        var media = new JObject
        {
            ["format"] = MediaFormat, ["version"] = Version,
            ["manifest"] = Rel(exportRoot, manifestPath),
            ["notes"] = new JObject
            {
                ["source"] = "the movie file the screen plays, a path under the export root (the media source's own path, separators normalised); file_present says whether it is there",
                ["data_asset_source"] = "level = the placement sets the data asset; class_default = the blueprint's default (a test asset in the game)",
                ["material_index"] = "the mesh slot the video replaces (the other slots keep the mesh's own materials)",
                ["fields"] = "every field of the media data asset, references as package paths; sources lists every media source among them resolved to its file (some data assets carry more than one clip)",
                ["params"] = "the values the placement itself sets on the actor (the game stores only values that differ from the blueprint)",
                ["loop"] = "the Loop flag of the media player asset the blueprint uses (null when it has none); a blueprint can still switch looping on when it opens the clip",
            },
            ["counts"] = new JObject { ["screens"] = res.Screens, ["resolved"] = res.Resolved, ["files_present"] = res.FilesPresent },
            ["screens"] = screens,
            ["errors"] = new JArray(res.Errors),
        };
        res.MediaPath = MediaPathFor(manifestPath);
        Write(res.MediaPath, media);
        log?.Invoke($"map media: {res.Screens} screens, {res.Resolved} with a clip, {res.FilesPresent} clip files present -> {res.MediaPath}");

        // ---------------------------------------------------------------- 2. what animates
        // a. actor classes whose blueprint or placement names a media object
        var classes = new JArray();
        foreach (var g in actors.Where(a => (string)a["bp_class"] != null).GroupBy(a => (string)a["bp_class"], StringComparer.OrdinalIgnoreCase))
        {
            cancel.ThrowIfCancellationRequested();
            var found = new SortedSet<string>(StringComparer.Ordinal);
            var bp = P.Load(g.Key);
            if (bp != null) foreach (var s in ObjectNames(bp)) if (MediaType.Match(s) is { Success: true } m) found.Add(m.Groups[1].Value + " " + Inner(s));
            if (found.Count == 0) continue;
            classes.Add(new JObject
            {
                ["bp_class"] = g.Key, ["class"] = g.First()["class"], ["actors"] = g.Count(), ["media_objects"] = new JArray(found),
                ["in_media_sidecar"] = Players.Any(p => ((string)g.First()["class"] ?? "").StartsWith(p.prefix, StringComparison.OrdinalIgnoreCase)),
            });
        }

        // b + c. materials: a MediaTexture parameter, or frame / flow parameters, along the parent chain
        var mediaMats = new JArray(); var frameMats = new JArray();
        var meshesByMat = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var me in (manifest["meshes"] as JArray ?? new JArray()).OfType<JObject>())
            foreach (var s in (me["slots"] as JArray ?? new JArray()).OfType<JObject>())
                if ((string)s["material"] is { } mp)
                {
                    var k = MapManifest.StripIndex(mp);
                    if (!meshesByMat.TryGetValue(k, out var l)) meshesByMat[k] = l = new List<string>();
                    if (l.Count < 50 && (string)me["package"] is { } pk && !l.Contains(pk)) l.Add(pk);
                }
        var mediaOf = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);   // package -> the media textures it names
        foreach (var mat in (manifest["materials"] as JArray ?? new JArray()).OfType<JObject>())
        {
            cancel.ThrowIfCancellationRequested();
            string pkg = (string)mat["package"]; if (pkg == null) continue;
            var chain = new List<string>(); var scalars = new JObject(); var mediaParams = new JArray();
            string cur = pkg;
            for (int i = 0; cur != null && i < 10; i++)
            {
                chain.Add(cur);
                var arr = P.Load(cur);
                var o = arr?.OfType<JObject>().FirstOrDefault(x => x["Properties"] is JObject);
                var props = o?["Properties"] as JObject;
                if (props == null) break;
                foreach (var sp in (props["ScalarParameterValues"] as JArray ?? new JArray()).OfType<JObject>())
                {
                    string n = (string)(sp["ParameterInfo"] as JObject)?["Name"];
                    if (n != null && FrameParam.IsMatch(n) && scalars[n] == null) scalars[n] = sp["ParameterValue"]?.DeepClone();
                }
                foreach (var tp in (props["TextureParameterValues"] as JArray ?? new JArray()).OfType<JObject>())
                {
                    string on = (string)(tp["ParameterValue"] as JObject)?["ObjectName"];
                    if (on != null && on.StartsWith("MediaTexture'", StringComparison.Ordinal))
                        mediaParams.Add(new JObject { ["parameter"] = (tp["ParameterInfo"] as JObject)?["Name"], ["texture"] = Inner(on), ["set_in"] = cur });
                }
                cur = PackageOf(props["Parent"]);
            }
            if (mediaParams.Count == 0 && chain.Count > 0 && P.Load(chain[^1]) is { } master)
            {
                if (!mediaOf.TryGetValue(chain[^1], out var named))
                    mediaOf[chain[^1]] = named = ObjectNames(master).Where(s => s.StartsWith("MediaTexture'", StringComparison.Ordinal)).ToList();
                foreach (var s in named) mediaParams.Add(new JObject { ["texture"] = Inner(s), ["set_in"] = chain[^1] });
            }
            mediaParams = new JArray(mediaParams.OfType<JObject>().GroupBy(x => x.ToString(Formatting.None)).Select(g => g.First()));
            var used = meshesByMat.TryGetValue(pkg, out var ml) ? new JArray(ml) : new JArray();
            if (mediaParams.Count > 0) mediaMats.Add(new JObject { ["material"] = pkg, ["master"] = chain[^1], ["media_textures"] = mediaParams, ["meshes"] = used });
            if (scalars.Count > 0) frameMats.Add(new JObject { ["material"] = pkg, ["master"] = chain[^1], ["parameters"] = scalars, ["meshes"] = used });
        }
        // placements whose per-placement material override is a media material
        var overrides = new JArray(components.Where(c => c["override_materials"] is JToken t && t.ToString(Formatting.None).Contains("MediaTexture", StringComparison.Ordinal))
                                             .Select(c => new JObject { ["component"] = c["id"], ["actor"] = c["actor"], ["actor_class"] = c["actor_class"] }));

        // d. sequences, timelines, other moving actors
        var seq = new JArray(actors.Where(a => SequenceClass.IsMatch((string)a["class"] ?? ""))
                                   .Select(a => new JObject { ["actor"] = a["id"], ["class"] = a["class"], ["bp_class"] = a["bp_class"] }));
        foreach (var c in components.Where(c => SequenceClass.IsMatch((string)c["type"] ?? "")))
            seq.Add(new JObject { ["component"] = c["id"], ["type"] = c["type"], ["actor"] = c["actor"], ["actor_class"] = c["actor_class"] });
        var moving = new JObject();
        foreach (var g in (manifest["animated"] as JArray ?? new JArray()).OfType<JObject>().GroupBy(x => (string)x["kind"] ?? "?"))
            moving[g.Key] = new JObject { ["count"] = g.Count(), ["classes"] = new JArray(g.Select(x => (string)x["class"]).Where(x => x != null).Distinct().OrderBy(x => x)) };

        var anim = new JObject
        {
            ["format"] = AnimatedFormat, ["version"] = Version,
            ["manifest"] = Rel(exportRoot, manifestPath),
            ["notes"] = new JObject
            {
                ["media_classes"] = "actor classes whose blueprint names a media player, media texture or media source; in_media_sidecar = their placements are rows of the _Media.json file",
                ["media_materials"] = "placed materials with a MediaTexture parameter (the picture comes from a media player at play time)",
                ["media_overrides"] = "placements whose per-placement material override uses a MediaTexture",
                ["frame_materials"] = "placed materials whose instance chain sets a frame, flipbook, vertex-animation or flow parameter (name and value as set; a parameter left at the master's default is not listed)",
                ["sequences"] = "actors and components that are level sequences, timelines or material parameter collections",
                ["moving"] = "the manifest's own moving-actor list (animated[]), counted per kind",
            },
            ["counts"] = new JObject
            {
                ["media_classes"] = classes.Count, ["media_materials"] = mediaMats.Count, ["media_overrides"] = overrides.Count,
                ["frame_materials"] = frameMats.Count, ["sequences"] = seq.Count, ["screens"] = res.Screens,
            },
            ["media_classes"] = classes, ["media_materials"] = mediaMats, ["media_overrides"] = overrides,
            ["frame_materials"] = frameMats, ["sequences"] = seq, ["moving"] = moving,
        };
        res.AnimatedPath = AnimatedPathFor(manifestPath);
        Write(res.AnimatedPath, anim);
        log?.Invoke($"map animated: {classes.Count} media classes, {mediaMats.Count} media materials, {frameMats.Count} frame materials, {seq.Count} sequences -> {res.AnimatedPath}");
        return res;
    }

    static void Screen(MapManifest.Packages P, string root, JObject a, JObject row, Dictionary<string, JObject> playerCache, Result res)
    {
        string id = (string)a["id"] ?? ""; string objName = id.Contains(':') ? id[(id.IndexOf(':') + 1)..] : id;
        string level = (string)a["level"];
        var lv = P.Load(level);
        var inst = lv?.OfType<JObject>().FirstOrDefault(o => string.Equals((string)o["Name"], objName, StringComparison.Ordinal));
        var ip = inst?["Properties"] as JObject;
        if (inst == null) row["note"] = "the actor was not found in its level package";

        // placement values (scalars only; the game stores what differs from the blueprint)
        var pars = new JObject();
        if (ip != null) foreach (var p in ip.Properties()) if (p.Value.Type is JTokenType.Float or JTokenType.Integer or JTokenType.Boolean or JTokenType.String) pars[p.Name] = p.Value.DeepClone();
        row["params"] = pars;

        // the blueprint default object, and its media player
        string bp = (string)a["bp_class"]; string cls = (string)a["class"] ?? "";
        var bpArr = bp != null ? P.Load(bp) : null;
        var cdo = bpArr?.OfType<JObject>().FirstOrDefault(o => ((string)o["Name"] ?? "").StartsWith("Default__", StringComparison.Ordinal));
        if (bp != null && !playerCache.TryGetValue(bp, out var pl))
        {
            pl = new JObject();
            var mpRef = bpArr == null ? null : AllRefs(bpArr).FirstOrDefault(r => (string)r["ObjectName"] is { } on && on.StartsWith("MediaPlayer'", StringComparison.Ordinal));
            string mpPkg = PackageOf(mpRef);
            // a shared player: the blueprint names only its media texture, whose MediaPlayer is the player
            var mtRef = bpArr == null ? null : AllRefs(bpArr).FirstOrDefault(r => (string)r["ObjectName"] is { } on && on.StartsWith("MediaTexture'", StringComparison.Ordinal));
            string mtPkg = PackageOf(mtRef);
            if (mtPkg != null) pl["media_texture"] = mtPkg;
            if (mpPkg == null && mtPkg != null)
                mpPkg = PackageOf(P.Load(mtPkg)?.OfType<JObject>().FirstOrDefault(o => (string)o["Type"] == "MediaTexture")?["Properties"]?["MediaPlayer"]);
            if (mpPkg != null && P.Load(mpPkg)?.OfType<JObject>().FirstOrDefault(o => (string)o["Type"] == "MediaPlayer") is { } mpo)
            {
                pl["media_player"] = mpPkg;
                pl["loop"] = (bool?)mpo["Properties"]?["Loop"] ?? false;
            }
            playerCache[bp] = pl;
        }
        if (bp != null) { row["media_player"] = playerCache[bp]["media_player"]?.DeepClone(); row["media_texture"] = playerCache[bp]["media_texture"]?.DeepClone(); row["loop"] = playerCache[bp]["loop"]?.DeepClone(); }

        // the media data asset: the placement's, else the class default
        JToken daRef = ip?["MediaPlayDataAsset"]; string daFrom = "level";
        if (daRef == null || daRef.Type == JTokenType.Null) { daRef = cdo?["Properties"]?["MediaPlayDataAsset"]; daFrom = "class_default"; }
        string da = PackageOf(daRef);
        if (da == null)
        {
            row["unresolved"] = cls.StartsWith("BP_MeshTexturePlayer", StringComparison.OrdinalIgnoreCase) ? "a still-picture player (no media data asset); see params" : "no media data asset on the placement or the class";
            return;
        }
        row["data_asset"] = da; row["data_asset_source"] = daFrom;
        var daObj = P.Load(da)?.OfType<JObject>().FirstOrDefault(o => o["Properties"] is JObject);
        var dp = daObj?["Properties"] as JObject;
        if (dp == null) { row["unresolved"] = "the media data asset did not load"; return; }
        var fields = new JObject(); var sources = new JObject();
        foreach (var p in dp.Properties())
        {
            string pk = PackageOf(p.Value);
            fields[p.Name] = pk != null ? pk : p.Value.DeepClone();
            if (pk != null && FilePath(P, pk) is { } fp) sources[p.Name] = fp;
        }
        row["fields"] = fields;
        row["sources"] = sources;
        row["mesh"] = PackageOf(dp["StaticMesh"]);
        row["material_index"] = dp["MaterialIndex"]?.DeepClone() ?? 0;
        row["audio_event"] = PackageOf(dp["AkEvent"]) ?? (string)dp["AkEvent"];
        string ms = PackageOf(dp["MediaSource"]);
        string src = ms != null ? FilePath(P, ms) : sources.Properties().Select(x => (string)x.Value).FirstOrDefault();
        row["media_source"] = ms;
        row["source"] = src;
        row["file_present"] = src != null && File.Exists(Path.Combine(root, src.Replace('/', Path.DirectorySeparatorChar)));
        if (src == null) row["unresolved"] = "the media source names no file";
    }

    /// <summary>A FileMediaSource's movie as a path under the export root (null when pkg is not a file media source).</summary>
    static string FilePath(MapManifest.Packages P, string pkg)
    {
        var o = P.Load(pkg)?.OfType<JObject>().FirstOrDefault(x => ((string)x["Type"] ?? "").EndsWith("MediaSource", StringComparison.Ordinal));
        string fp = (string)o?["Properties"]?["FilePath"];
        if (string.IsNullOrWhiteSpace(fp)) return null;
        fp = fp.Replace('\\', '/').Trim();
        while (fp.StartsWith("./", StringComparison.Ordinal)) fp = fp[2..];
        fp = fp.TrimStart('/');
        if (fp.StartsWith("Content/", StringComparison.OrdinalIgnoreCase)) fp = "Client/" + fp;
        else if (fp.StartsWith("Aki/", StringComparison.OrdinalIgnoreCase)) fp = "Client/Content/" + fp;
        else if (fp.StartsWith("Movies/", StringComparison.OrdinalIgnoreCase)) fp = "Client/Content/" + fp;
        return fp;
    }

    static string PackageOf(JToken t)
    {
        if (t is not JObject o) return null;
        if ((string)o["ObjectPath"] is { Length: > 0 } op) return MapManifest.StripIndex(op);
        if ((string)o["AssetPathName"] is { Length: > 0 } ap && ap != "None") return Rules.Normalize(ap, out _) ?? MapManifest.StripIndex(ap);
        if (o["AssetPath"] is JObject apo && (string)apo["PackageName"] is { Length: > 0 } pn && pn != "None") return Rules.Normalize(pn, out _) ?? pn;
        return null;
    }

    static IEnumerable<JObject> AllRefs(JToken t)
    {
        if (t is JObject o)
        {
            if (o["ObjectName"] != null && o["ObjectPath"] != null) yield return o;
            foreach (var p in o.Properties()) foreach (var r in AllRefs(p.Value)) yield return r;
        }
        else if (t is JArray a) foreach (var x in a) foreach (var r in AllRefs(x)) yield return r;
    }

    static IEnumerable<string> ObjectNames(JToken t) => AllRefs(t).Select(r => (string)r["ObjectName"]).Where(s => s != null);

    static string Inner(string objectName)
    {
        int q = objectName.IndexOf('\''); int q2 = objectName.LastIndexOf('\'');
        return q >= 0 && q2 > q ? objectName.Substring(q + 1, q2 - q - 1) : objectName;
    }

    static string Rel(string root, string path) => Path.GetRelativePath(root, Path.GetFullPath(path)).Replace('\\', '/');

    static void Write(string path, JObject doc)
    {
        string tmp = path + ".tmp";
        AtomicFile.Making(tmp); AtomicFile.Making(path);
        File.WriteAllText(tmp, doc.ToString(Formatting.Indented), new UTF8Encoding(false));
        File.Move(tmp, path, true);
    }
}
