using System.Diagnostics;
using System.Text;
using CUE4Parse.FileProvider;
using CUE4Parse.UE4.Assets;
using CUE4Parse.UE4.Assets.Exports;
using CUE4Parse.UE4.Assets.Exports.Animation;
using CUE4Parse.UE4.Assets.Exports.SkeletalMesh;
using CUE4Parse.UE4.Assets.Exports.StaticMesh;
using CUE4Parse.UE4.Assets.Exports.Texture;
using CUE4Parse.UE4.Objects.Engine.VectorField;
using CUE4Parse_Conversion;
using CUE4Parse_Conversion.Options;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace WuwaExtract;

public record ExportedItem(string Package, string Type, List<string> Files, int Depth, string From);
public record RefIssue(string Reference, string From, string Reason);
public record ErrorItem(string Package, string From, string Error);
/// <summary>Raised after every package; Done = packages exported so far, Queued = packages still waiting in the current root's
/// walk (a run walks its roots one after another, each to the end). Step / Steps: the current root of a run that set
/// ChainExtractor.Steps (the picker's export: blueprint, each mesh, cues, each animation ...), 0 / 0 otherwise.</summary>
/// <summary>Stage: what a step after the walk is doing (null while the walk reads files); Queued is then what that step has left,
/// Finished how far the steps after the walk are (0 to 1).</summary>
public record ExtractProgress(string Package, string Type, int Done, int Queued, int Step = 0, int Steps = 0, string Stage = null, double Finished = 0);

public class ChainOptions
{
    public string OutDir;                       // root that receives Client\Content\Aki\...
    public int MaxDepth = 16;
    public int MaxPackages = 5000;
    public ExportSession Session;               // reuse the host's session (FModel keeps one); null = create one
    public ExportOptions ExportOptions = new(exportMaterials: false); // false: materials are written as raw package JSON by the walker
    public Action<ExtractProgress> Progress;    // optional
    public Action<string> Log;                  // optional, replaces console output
    public CancellationToken Cancel;
    public bool IncludeBody;                    // RunBlueprint: also walk the body mesh (CharacterMesh0) and its materials
    public bool WriteNiagaraTransforms = true;  // write <NS>.niagara_transforms.json next to every NiagaraSystem JSON (NiagaraTransforms.cs)
    public bool FollowMontageSegments = true;   // RunAnimation: also walk the sequences a montage's slots play (their notifies hold the effects)
    public bool FollowBullets = true;           // RunAnimation: also walk the effect groups of the bullets the notifies spawn (Bullets.cs)
    public bool FollowAnimBlueprints = true;    // RunBlueprint: read each component ABP's follow map (ExtraRibbonAnims) and walk its prop sequences as animations
    public bool RewriteForMissingMips;          // a texture whose .png exists but whose _MIP0.png does not is exported again (ShaderAssets)
    public bool AutoCues;                       // RunBlueprint: look the character's role ids up (Cues.RoleIdsForBlueprint) and run its buff cues
    public int TableAges = Niagara.AgeEval.TableAges;   // <NS>.niagara_tables.json sample count (0 = none)
    public bool OverwriteTransforms = true;     // rewrite an existing <NS>.niagara_transforms.json (default: yes, the reader improves; false = keep it)
    public bool WeaponMeshes;
    public bool WeaponPoses = true;             // a weapon model: also its anim blueprint and the loops that hold it drawn / put away (WeaponPose)
    public bool ChainPhysics = true;            // a model that is no playable character: also the blueprints with its hair and cloth physics (ChainPhysics.cs)
    public bool AllLods;                        // meshes: every LOD, in <mesh>_lods.uemodel (UEFormat keeps all LODs in one file); default: LOD0 only, in <mesh>.uemodel
    public ImportCache Packages;                // keeps opened packages for the objects inside them (RunInner); null = each object opens its package
    public int BinaryBatch;                     // > 0: mesh and texture files are written in batches of this many, several at once (Flush() before reading Exported); 0 = one by one
    public int ReadAhead;                       // > 0: this many of the next packages are read (and their clips written to staging) at once while the walk goes on; the walk takes them in its own order, so the result is the same
    public bool Dds;                            // map exports: beside a capped DXT1 / DXT5 texture's _max<N>.png also <texture>.dds (the stored blocks and mips, DX9 header, full size)
    public int MaxTexture;                      // textures: 0 = as stored; N = downscaled so the larger side is at most N, written as <texture>_max<N>.png                   // RunCues: also derive and walk the weapon + scabbard meshes of the WeaponCase cues (RunWeaponMeshes)
}

/// <summary>One permanent effect of a Kpose actor (Character/Kpose/&lt;BOSS|Elite|Ordinary&gt;/&lt;model&gt;, the game's display pose of a
/// monster): BP_KposeBase.PermanentEffects[] = effect group, attach flag, socket (bone of the model's body), optional skeletal tag,
/// and a transform relative to the socket (UE cm; rotation as a quaternion x, y, z, w; scale).</summary>
public record KposeEffect(string Kpose, string Group, bool Attach, string Socket, string SkeletalTag, double[] Location, double[] Rotation, double[] Scale);

/// <summary>A weapon found in the WeaponCase cues: its folder name, the derived mesh package paths (and whether they exist in the paks),
/// the bones the cues use per component (WeaponCase0 = the weapon, WeaponCase1 = the scabbard), and the cue ids.</summary>
public record WeaponInfo(string Folder, string Family, string Mesh, bool MeshFound, string ScabbardMesh, bool ScabbardFound,
                         SortedDictionary<string, List<string>> Bones, List<long> Cues);

/// <summary>Walks the effect chain starting at one package. No console I/O: all output goes through ChainOptions callbacks and the result lists.</summary>
public class ChainExtractor
{
    readonly IFileProvider prov;
    public IFileProvider Provider => prov;
    readonly string outDir;
    readonly int maxDepth, maxPackages;
    readonly ChainOptions opt;
    readonly ExportSession session;
    readonly Dictionary<string, string> seen = new(StringComparer.OrdinalIgnoreCase); // pkg -> primary type ("" = not wanted/missing)
    readonly Queue<(string pkg, int depth, Want want, string from)> queue = new();
    public readonly List<ExportedItem> Exported = new();
    public readonly List<RefIssue> Missing = new(), Skipped = new();
    public readonly List<ErrorItem> Errors = new();
    /// <summary>Problems that do not make the run a failure: a texture the exporter cannot write as .png.</summary>
    public readonly List<ErrorItem> Warnings = new();
    public readonly SortedDictionary<string, int> NotFollowed = new();
    readonly HashSet<string> done = new(StringComparer.OrdinalIgnoreCase);
    int count;

    public ChainExtractor(IFileProvider provider, ChainOptions options)
    {
        prov = provider; opt = options; outDir = Path.GetFullPath(options.OutDir);
        maxDepth = options.MaxDepth; maxPackages = options.MaxPackages;
        session = options.Session ?? (options.BinaryBatch > 0 ? new ExportSession { MaxDegreeOfParallelism = BatchThreads } : new ExportSession());
    }

    /// <summary>How many mesh / texture files a batch writes at once (memory: a large texture is decoded in full).</summary>
    public static int BatchThreads => int.TryParse(Environment.GetEnvironmentVariable("WUWA_EXPORT_THREADS"), out var n) && n > 0 ? n : Math.Clamp(Environment.ProcessorCount / 2, 2, 8);

    string JsonPath(string pkg) => Path.Combine(outDir, pkg.Replace('/', Path.DirectorySeparatorChar) + ".json");
    string Sib(string pkg, string ext) => Path.Combine(outDir, pkg.Replace('/', Path.DirectorySeparatorChar) + "." + ext);

    /// <summary>Runs one step of an export. When it fails, the failure is listed in Errors under `what` and the export goes on with the
    /// next step, so one unusual file never costs the whole character.</summary>
    public void Try(string what, Action step)
    {
        try { step(); }
        catch (OperationCanceledException) { throw; }
        catch (Exception e)
        {
            Errors.Add(new ErrorItem(what, "<step>", e.GetType().Name + ": " + e.Message));
            opt.Log?.Invoke($"error: {what}: {e}");
        }
    }

    public ChainExtractor Run(string root, string rootFrom = "<root>")
    {
        var rootPkg = Rules.Normalize(root, out var why) ?? root.Trim('/');
        queue.Enqueue((rootPkg, 0, Want.Effect, rootFrom));
        while (queue.Count > 0)
        {
            var (pkg, depth, want, from) = queue.Dequeue();
            if (seen.TryGetValue(pkg, out var prevType) && !(prevType != "" && !done.Contains(pkg) && Rules.TypeMatches(want, prevType)))
            {
                // already handled; a different consumer may demand another type, check silently
                if (prevType != "" && !Rules.TypeMatches(want, prevType) && from != "<root>")
                    Skipped.Add(new RefIssue(pkg, from, $"type {prevType} not wanted here ({want})"));
                continue;
            }
            opt.Cancel.ThrowIfCancellationRequested();
            if (count >= maxPackages) { Skipped.Add(new RefIssue(pkg, from, $"package cap {maxPackages} reached")); seen[pkg] = ""; continue; }
            StartAhead(pkg);
            try { Visit(pkg, depth, want, from); }
            catch (OperationCanceledException) { throw; }
            catch (Exception e) { Errors.Add(new ErrorItem(pkg, from, e.GetType().Name + ": " + e.Message)); seen[pkg] = ""; }
        }
        if (modelPhysics.Count > 0)
        {
            Try(rootPkg + " (physics list)", () => ChainPhysics.Record(opt.OutDir, modelPhysics));
            modelPhysics.Clear();
        }
        return this;
    }

    /// <summary>A package read from the paks: its exports as JSON, and for a clip its .ueanim in staging. Why: why there is none.</summary>
    sealed class Loaded
    {
        public string Why;
        public IPackage Package;
        public string Text;        // the JSON as serialised; null when it was changed after
        public JArray Exports;
        public string ClipDir;     // staging folder of the clip's file, and what the exporter returned
        public IReadOnlyList<ExportResult> Clip;
    }

    Loaded Load(string pkg)
    {
        var r = new Loaded();
        if (!prov.TryGetGameFile(pkg, out var gf)) { r.Why = "not found in paks"; return r; }
        try { r.Package = prov.LoadPackage(gf); }
        catch (Exception e) { r.Why = "found but failed to load: " + e.GetType().Name + ": " + e.Message; return r; }
        var objs = r.Package.GetExports();
        bool trimmed = LeaveOutMicroMaps(objs);
        r.Text = Serialize(objs);
        r.Exports = JArray.Parse(r.Text);
        if (trimmed)
        {
            foreach (var o in r.Exports.OfType<JObject>().Where(o => (string)o["Type"] == "OpacityMicroMapData" && o["Properties"] is JObject))
                o["Properties"]["ArrayData"] = MicroMapNote;
            r.Text = null;
        }
        return r;
    }

    /// <summary>The exports as JSON, a clip's without its curve keys: they are up to 43 MB of text per clip, the .ueanim holds them, and
    /// nothing reads them from the JSON.</summary>
    static string Serialize(IEnumerable<CUE4Parse.UE4.Assets.Exports.UObject> objs)
    {
        var clips = objs.OfType<CUE4Parse.UE4.Assets.Exports.Animation.UAnimSequence>().Where(s => s.CompressedCurveData != null)
            .Select(s => (clip: s, curves: s.CompressedCurveData)).ToList();
        foreach (var (clip, _) in clips) clip.CompressedCurveData = null;
        try { return JsonConvert.SerializeObject(objs, Formatting.Indented); }
        finally { foreach (var (clip, curves) in clips) clip.CompressedCurveData = curves; }
    }

    readonly Dictionary<string, Task<Loaded>> ahead = new(StringComparer.OrdinalIgnoreCase);
    readonly Queue<string> upcoming = new();                  // roots the caller runs later, in order
    TaskFactory aheadTasks;

    /// <summary>The roots the caller is going to run, in order: read ahead once the walk's own list runs short.</summary>
    public void Upcoming(IEnumerable<string> roots)
    {
        if (opt.ReadAhead > 0) foreach (var r in roots) upcoming.Enqueue(Rules.Normalize(r, out _) ?? r.Trim('/'));
    }

    /// <summary>Starts reading the packages the walk needs next, `current` first (ChainOptions.ReadAhead at once).</summary>
    void StartAhead(string current)
    {
        if (opt.ReadAhead <= 0) return;
        if (ahead.Count == 0 && queue.Count == 0 && upcoming.Count == 0) return;     // one package: read by the walk itself
        aheadTasks ??= new TaskFactory(new ConcurrentExclusiveSchedulerPair(TaskScheduler.Default, opt.ReadAhead).ConcurrentScheduler);
        staging ??= AtomicFile.StagingRoot(outDir);
        int most = opt.ReadAhead + 2;                          // read and not yet taken: each holds a package and its JSON
        void Start(string pkg)
        {
            if (ahead.ContainsKey(pkg) || seen.ContainsKey(pkg) || File.Exists(JsonPath(pkg))) return;
            ahead[pkg] = aheadTasks.StartNew(() => { opt.Cancel.ThrowIfCancellationRequested(); var r = Load(pkg); StageClip(pkg, r); return r; });
        }
        if (!seen.ContainsKey(current)) Start(current);
        int looked = 0;
        foreach (var (pkg, _, _, _) in queue)
        {
            if (ahead.Count >= most || ++looked > 4 * most) break;
            Start(pkg);
        }
        while (ahead.Count < most && upcoming.Count > 0) Start(upcoming.Dequeue());
    }

    /// <summary>A clip's .ueanim written to a staging folder of its own; BinaryExport puts it in place.</summary>
    void StageClip(string pkg, Loaded r)
    {
        if (r.Package == null || File.Exists(Sib(pkg, "ueanim"))) return;
        string leaf = pkg.Substring(pkg.LastIndexOf('/') + 1);
        if (Primary(r.Exports, leaf) is not { } primary || !Notifies.IsAnimation((string)primary["Type"] ?? "")) return;
        string dir = r.ClipDir = NewStaging();
        var clip = new ExportSession { MaxDegreeOfParallelism = 1 };
        clip.Add(r.Package.GetExportOrNull(leaf, StringComparison.OrdinalIgnoreCase) ?? r.Package.GetExports().First());
        try { r.Clip = clip.RunAsync(dir, Options(false), null, opt.Cancel).GetAwaiter().GetResult(); }
        catch { DropStaging(dir); throw; }
    }

    static JObject Primary(JArray exports, string leaf) =>
        exports.OfType<JObject>().FirstOrDefault(o => string.Equals((string)o["Name"], leaf, StringComparison.OrdinalIgnoreCase)) ?? exports.OfType<JObject>().FirstOrDefault();

    /// <summary>Waits for what is still being read ahead and drops it (an export that ends early).</summary>
    void DropAhead()
    {
        foreach (var t in ahead.Values)
            try { if (t.GetAwaiter().GetResult() is { ClipDir: { } dir } && Directory.Exists(dir)) Directory.Delete(dir, true); } catch (Exception) { }
        ahead.Clear(); upcoming.Clear();
    }

    void Visit(string pkg, int depth, Want want, string from)
    {
        string jpath = JsonPath(pkg);
        Loaded loaded = null;
        JArray exports = null; IPackage package = null;
        bool fresh = false;
        string freshText = null;   // the package JSON as serialised (written as is unless the walk changes it)
        long tv = MapTiming.Now();
        // a very large package JSON on disk is a mesh written before the micromaps were left out (up to hundreds of MB):
        // read again from the paks and written without them (faster than parsing it, and the next run reads the small file)
        if (File.Exists(jpath) && new FileInfo(jpath).Length <= RereadAboveBytes)
        {   // FModel's mesh exporter leaves a {Textures, Parameters} summary object under a material's path: not a package export.
            // Treat it as absent and write the real package JSON over it (otherwise the material chain stops there).
            if (IsPackageJson(jpath)) exports = NotifiesStore.PakLoader.ReadExport(jpath);
        }
        if (exports == null)
        {
            loaded = ahead.Remove(pkg, out var reading) ? reading.GetAwaiter().GetResult() : Load(pkg);
            if (loaded.Why != null) { Missing.Add(new RefIssue(pkg, from, loaded.Why)); seen[pkg] = ""; return; }
            (package, exports, freshText) = (loaded.Package, loaded.Exports, loaded.Text);
            fresh = true;
        }
        string leaf = pkg.Substring(pkg.LastIndexOf('/') + 1);
        var primary = Primary(exports, leaf);   // ignoring case: T_X_FX_D holds Texture2D T_X_Fx_D
        string type = (string)primary?["Type"] ?? "";
        if (!Rules.TypeMatches(want, type))
        {
            Skipped.Add(new RefIssue(pkg, from, $"type {type} not wanted here ({want})"));
            seen[pkg] = type == "" ? "" : type; // remember type so we don't reload it
            return;
        }
        seen[pkg] = type; done.Add(pkg); count++;
        var files = new List<string>();
        if (fresh)
        {
            if (type.StartsWith("Texture", StringComparison.Ordinal)) { TextureJsons.Tag(exports, pkg); freshText = null; }   // WuwaAssetPath
            AtomicFile.WriteAllText(jpath, freshText ?? exports.ToString(Formatting.Indented));
            freshText = null;
            files.Add(Rel(jpath));
        }
        else files.Add(Rel(jpath) + " (already present)");
        string tk = type.StartsWith("Material") ? "Material*" : type.StartsWith("Texture") ? "Texture*" : type;
        MapTiming.Add($"chain json {(fresh ? "fresh" : "present")} {tk}", tv);

        int errBefore = Errors.Count; bool animFailed = false;
        long tb = MapTiming.Now();
        BinaryExport(pkg, type, leaf, package, files, loaded);
        MapTiming.Add($"chain binary {tk}", tb);
        if (type == "NiagaraSystem" && opt.WriteNiagaraTransforms) TransformsExport(pkg, exports, jpath, files);
        if (type == "AnimSequence" && Errors.Count > errBefore && fresh)
        {   // JSON without decoded track data is useless and would be skipped as 'already written' next time
            File.Delete(jpath); done.Remove(pkg); count--; animFailed = true;
        }
        if (!animFailed) Exported.Add(new ExportedItem(pkg, type, files, depth, from));
        if (!animFailed && Notifies.IsAnimation(type)) Animations.Add((pkg, type, from)); // read-only: notifies.json is built from the JSON later
        opt.Progress?.Invoke(new ExtractProgress(pkg, type, Exported.Count, queue.Count, Step, Steps));

        if (type == "SkeletalMesh" && opt.WeaponPoses && depth < maxDepth && pkg.Contains("/Character/Weapon/", StringComparison.OrdinalIgnoreCase)) WeaponPose(pkg, depth);
        if (type == "SkeletalMesh" && opt.ChainPhysics && depth < maxDepth && ChainPhysics.IsFor(pkg)) ModelPhysics(pkg, (string)primary["Properties"]?["Skeleton"]?["ObjectPath"], depth);
        if (poseClips.Contains(pkg)) return;   // the clip itself holds the pose: the sequences it plays are not needed

        // follow
        foreach (var o in exports.OfType<JObject>())
        {
            string et = (string)o["Type"] ?? "";
            var props = o["Properties"];
            var refs = new List<(string key, string raw)>();
            if (props != null) Rules.CollectRefs(props, "", refs);
            // mesh material slots are serialised next to Properties, not inside it
            foreach (var slot in new[] { "SkeletalMaterials", "StaticMaterials" })
                if (o[slot] != null) Rules.CollectRefs(o[slot], slot, refs);
            if (props == null && refs.Count == 0) continue;
            foreach (var (key, raw) in refs)
            {
                var w = Rules.Classify(et, pkg, key);
                var target = Rules.Normalize(raw, out var reason);
                if (target == null && w == Want.Texture) target = Rules.NormalizeEngine(raw);   // engine textures a material binds (DefaultTextureCube_Low ...)
                if (target == null) { if (w != null) Skipped.Add(new RefIssue(raw, pkg, reason)); continue; }
                if (w == null) { var k = $"{et}:{key.Split('.')[0]}"; NotFollowed[k] = NotFollowed.GetValueOrDefault(k) + 1; continue; }
                if (string.Equals(target, pkg, StringComparison.OrdinalIgnoreCase)) continue;
                if (depth + 1 > maxDepth) { Skipped.Add(new RefIssue(target, pkg, $"depth cap {maxDepth}")); continue; }
                queue.Enqueue((target, depth + 1, w.Value, pkg));
            }
        }
    }

    readonly HashSet<string> poseClips = new(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<string> poseBlueprints = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>How the game holds a weapon: the anim blueprint the model table names for it and the ones that links, as JSON, and from
    /// those the clips named ...Open_Loop (drawn) and ...Close_Loop (put away). The add-on poses an attached weapon with them; without
    /// them it keeps the pose it was modelled in.</summary>
    void WeaponPose(string mesh, int depth)
    {
        var todo = new Queue<(string abp, string from)>(global::WuwaExtract.Weapons.TableAnimBlueprints(prov, mesh).Select(b => (b, mesh)));
        while (todo.Count > 0)
        {
            var (abp, from) = todo.Dequeue();
            if (!poseBlueprints.Add(abp)) continue;
            JArray exports;
            try { exports = ExportsOf(abp, from); }
            catch (OperationCanceledException) { throw; }
            catch (Exception e) { Errors.Add(new ErrorItem(abp, from, e.GetType().Name + ": " + e.Message)); continue; }
            foreach (var raw in (exports ?? new JArray()).Descendants().OfType<JValue>().Where(v => v.Type == JTokenType.String).Select(v => (string)v).Distinct())
            {
                if (!raw.StartsWith("Client/Content/", StringComparison.OrdinalIgnoreCase) && !raw.StartsWith("/Game/", StringComparison.OrdinalIgnoreCase)) continue;
                if (Rules.Normalize(raw, out _) is not { } p) continue;
                string leaf = p.Substring(p.LastIndexOf('/') + 1);
                if (leaf.StartsWith("ABP_", StringComparison.OrdinalIgnoreCase)) todo.Enqueue((p, abp));
                else if ((leaf.EndsWith("Open_Loop", StringComparison.OrdinalIgnoreCase) || leaf.EndsWith("Close_Loop", StringComparison.OrdinalIgnoreCase)) && !seen.ContainsKey(p) && poseClips.Add(p))
                    queue.Enqueue((p, depth + 1, Want.Anim, abp));
            }
        }
    }

    /// <summary>Whether a JSON on disk is a package's list of exports (it starts with a bracket).</summary>
    static bool IsPackageJson(string path)
    {
        using var r = new StreamReader(path, Encoding.UTF8);
        int c;
        while ((c = r.Read()) >= 0) if (!char.IsWhiteSpace((char)c) && c != 0xFEFF) return c == '[';
        return false;
    }

    const long RereadAboveBytes = 32L << 20;

    const string MicroMapNote = "left out by the exporter: ray-tracing opacity micromap bytes (not used outside the engine; up to hundreds of MB per mesh as JSON)";

    /// <summary>Removes the byte array of every OpacityMicroMapData export (a mesh's ray-tracing opacity micromaps) before the
    /// package is written as JSON: it is the bulk of a foliage mesh's JSON (465 MB for one tree) and nothing reads it.</summary>
    static bool LeaveOutMicroMaps(IEnumerable<CUE4Parse.UE4.Assets.Exports.UObject> objs)
    {
        bool any = false;
        foreach (var o in objs)
            if (o?.ExportType == "OpacityMicroMapData" && o.Properties.RemoveAll(t => t.Name.Text == "ArrayData") > 0) any = true;
        return any;
    }

    /// <summary>Every animation the walk exported (AnimSequence / AnimMontage / AnimComposite), in visit order; input of NotifiesDocument.</summary>
    public readonly List<(string Package, string Type, string From)> Animations = new();
    readonly HashSet<string> segmentRoots = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>An animation root: the normal walk, then (montage / composite, ChainOptions.FollowMontageSegments) the
    /// sequences its slots play, each walked like a root. A montage keeps gameplay notifies; the effect notifies sit on
    /// those sequences (Lupa AM_Burst01 -> Burst01). The walk itself (Rules.cs) is unchanged: montages are not followed there.
    /// Then (ChainOptions.FollowBullets) the effect groups of the bullets their notifies spawn (RunBullets).</summary>
    public ChainExtractor RunAnimation(string anim)
    {
        RunAnimationAndSegments(anim);
        if (opt.FollowBullets) RunBullets();
        return this;
    }

    void RunAnimationAndSegments(string anim)
    {
        var pkg = Rules.Normalize(anim, out _) ?? anim.Trim('/');
        Run(pkg);
        if (!opt.FollowMontageSegments) return;
        string jpath = JsonPath(pkg);
        if (!File.Exists(jpath)) return;
        var exports = JArray.Parse(File.ReadAllText(jpath, Encoding.UTF8));
        var o = exports.OfType<JObject>().FirstOrDefault(x => (string)x["Type"] is "AnimMontage" or "AnimComposite");
        if (o == null) return;
        var refs = new List<(string key, string raw)>();
        Rules.CollectRefs(o["Properties"]?["SlotAnimTracks"] ?? o["Properties"]?["AnimationTrack"] ?? new JObject(), "", refs);
        foreach (var (key, raw) in refs.Where(r => r.key.EndsWith("AnimReference")))
        {
            var seq = Rules.Normalize(raw, out _);
            if (seq == null || seq.Equals(pkg, StringComparison.OrdinalIgnoreCase)) continue;
            segmentRoots.Add(seq);
            Run(seq);
        }
    }

    /// <summary>Every bullet the exported animations' notifies spawn, with the bullets their rows spawn (子子弹设置), in order.</summary>
    public readonly List<BulletItem> BulletList = new();
    readonly HashSet<string> bulletAnims = new(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<string> bulletsDone = new(StringComparer.OrdinalIgnoreCase);   // "<character folder>|<id>"
    readonly Dictionary<string, Dictionary<string, (JObject Row, string Table)>> bulletTables = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>For each animation exported so far (not yet scanned): the bullets its skill-event / skill-behavior notifies spawn,
    /// looked up in the character's Data/DT_ReBulletDataMain* tables (written as JSON when not on disk), and the effect groups
    /// each row brings (子弹特效DA, every 命中特效DA) walked like a notify's group. Child bullets the same way. Results in BulletList;
    /// a bullet without a row is listed there with a note (and in Missing).</summary>
    public ChainExtractor RunBullets()
    {
        for (int i = 0; i < Animations.Count; i++)   // a group may bring animations of its own: the list can grow
        {
            var anim = Animations[i].Package;
            if (!bulletAnims.Add(anim) || !File.Exists(JsonPath(anim))) continue;
            var ids = Bullets.Ids(JArray.Parse(File.ReadAllText(JsonPath(anim), Encoding.UTF8)));
            if (ids.Count == 0) continue;
            string character = Bullets.CharacterFolder(anim, Bullets.Tables(prov).ContainsKey);
            foreach (var (notify, id) in ids) Bullet(anim, notify, id, null, character, 0);
        }
        return this;
    }

    void Bullet(string anim, string notify, string id, string parent, string character, int level)
    {
        if (character == null || !bulletsDone.Add(character + "|" + id)) return;
        string from = $"bullet {id} ({anim.Substring(anim.LastIndexOf('/') + 1)} {notify})";
        var rows = BulletRows(character, from);
        if (!rows.TryGetValue(id, out var hit) && !RowElsewhere(id, from, out hit))
        {
            string note = rows.Count == 0 ? $"no {Bullets.Table}* table for {character}" : $"no row in any {Bullets.Table}* of the game's characters";
            BulletList.Add(new BulletItem(anim, notify, id, parent, null, new(), note));
            Missing.Add(new RefIssue($"{character}/Data/{Bullets.Table}* row {id}", anim, note));
            return;
        }
        var groups = Bullets.Groups(hit.Row);
        BulletList.Add(new BulletItem(anim, notify, id, parent, hit.Table, groups, groups.Count == 0 ? "no effect" : null));
        foreach (var g in groups) Run(g, from);
        if (level >= 8) return;   // child chains are short; bulletsDone already stops a cycle
        foreach (var child in Bullets.ChildIds(hit.Row)) Bullet(anim, notify, child, id, character, level + 1);
    }

    /// <summary>{bullet id: (row, table package)} of a character folder; the first table (by path) holding an id wins.</summary>
    Dictionary<string, (JObject Row, string Table)> BulletRows(string character, string from)
    {
        if (bulletTables.TryGetValue(character, out var rows)) return rows;
        rows = new Dictionary<string, (JObject, string)>();
        bulletTables[character] = rows;
        foreach (var table in Bullets.Tables(prov).TryGetValue(character, out var tables) ? tables : new List<string>())
        {
            var found = TableExports(table, from)?.OfType<JObject>().FirstOrDefault(o => (string)o["Type"] == "DataTable")?["Rows"] as JObject;
            if (found == null) continue;
            foreach (var p in found.Properties())
                if (p.Value is JObject row && !rows.ContainsKey(p.Name)) rows[p.Name] = (row, table);
        }
        return rows;
    }

    /// <summary>A row of another character's tables (Bullets.TableWith).</summary>
    bool RowElsewhere(string id, string from, out (JObject Row, string Table) hit)
    {
        hit = default;
        if (Bullets.TableWith(prov, id) is not { } table) return false;
        if (!bulletTables.TryGetValue(table, out var rows))
        {
            bulletTables[table] = rows = new Dictionary<string, (JObject, string)>();
            if (TableExports(table, from)?.OfType<JObject>().FirstOrDefault(o => (string)o["Type"] == "DataTable")?["Rows"] is JObject found)
                foreach (var p in found.Properties()) if (p.Value is JObject row) rows[p.Name] = (row, table);
        }
        return rows.TryGetValue(id, out hit);
    }

    /// <summary>A table's package JSON: from disk, else loaded from the paks and written (listed in Exported, not walked).</summary>
    JArray TableExports(string table, string from)
    {
        string jpath = JsonPath(table);
        if (File.Exists(jpath)) return JArray.Parse(File.ReadAllText(jpath, Encoding.UTF8));
        try
        {
            if (!prov.TryGetGameFile(table, out var gf)) { Missing.Add(new RefIssue(table, from, "not found in paks")); return null; }
            var exports = JArray.Parse(JsonConvert.SerializeObject(prov.LoadPackage(gf).GetExports(), Formatting.Indented));
            AtomicFile.WriteAllText(jpath, exports.ToString(Formatting.Indented));
            Exported.Add(new ExportedItem(table, "DataTable", new List<string> { Rel(jpath) }, 0, from));
            return exports;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception e) { Errors.Add(new ErrorItem(table, from, e.GetType().Name + ": " + e.Message)); return null; }
    }

    /// <summary>The notifies.json document (Notifies.cs) for every animation exported so far, keyed by package.</summary>
    public JObject NotifiesDocument(Action<int> left = null)
    {
        var roles = Animations.Select(a => (a.Package, a.Type, a.From,
            followRoots.Contains(a.Package) ? "follow"
            : a.From == "<root>" ? (segmentRoots.Contains(a.Package) ? "montageSegment" : "root") : "referenced"));
        // the JSON this walk wrote, else the package from the paks in memory (an effect group the walk did not reach)
        var pak = new NotifiesStore.PakLoader(prov);
        // effect files, which many clips use, are kept; the clips are read about once each
        var animations = new HashSet<string>(Animations.Select(a => a.Package), StringComparer.OrdinalIgnoreCase);
        var kept = new System.Collections.Concurrent.ConcurrentDictionary<string, Lazy<JArray>>(StringComparer.OrdinalIgnoreCase);
        JArray Read(string p) => File.Exists(JsonPath(p)) ? NotifiesStore.PakLoader.ReadExport(JsonPath(p)) : pak.Load(p);
        return Notifies.Build(roles, p => animations.Contains(p) ? Read(p) : kept.GetOrAdd(p, k => new Lazy<JArray>(() => Read(k))).Value,
                              Math.Min(BatchThreads, 4), left);
    }

    public readonly List<Attachment> Attachments = new();
    /// <summary>Per component with an anim blueprint that has a follow map: character sequence name -> prop sequence.</summary>
    public readonly List<FollowMap> Follows = new();
    readonly HashSet<string> followRoots = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Packages read for what they name (anim blueprints of props), not walked: true when this run wrote their JSON.</summary>
    public readonly Dictionary<string, bool> ReadOnly = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>A package's export array: the JSON on disk when it is a package export, else loaded from the paks and
    /// written there. Null (and listed in Missing) when it is not in the paks.</summary>
    JArray ExportsOf(string pkg, string from)
    {
        string jpath = JsonPath(pkg);
        if (File.Exists(jpath))
        {
            var text = File.ReadAllText(jpath, Encoding.UTF8);
            if (text.TrimStart().TrimStart((char)0xFEFF).StartsWith("[")) { ReadOnly.TryAdd(pkg, false); return JArray.Parse(text); }
        }
        if (!prov.TryGetGameFile(pkg, out var gf)) { Missing.Add(new RefIssue(pkg, from, "not found in paks")); return null; }
        var exports = JArray.Parse(JsonConvert.SerializeObject(prov.LoadPackage(gf).GetExports(), Formatting.Indented));
        AtomicFile.WriteAllText(jpath, exports.ToString(Formatting.Indented));
        ReadOnly[pkg] = true;
        return exports;
    }

    /// <summary>For each attachment with an anim blueprint: its `ExtraRibbonAnims` follow map (Follows), and every prop
    /// sequence of the map walked as an animation (its notifies land in notifies.json with role "follow"; from = the ABP).
    /// The ABP's JSON is written to the export so the add-on can read the map too. Without such a map, the one clip the
    /// blueprint plays by itself.</summary>
    public ChainExtractor RunFollowMaps(IEnumerable<Attachment> attachments)
    {
        foreach (var a in attachments.Where(a => a.AnimClass != null))
        {
            JArray exports;
            try { exports = ExportsOf(a.AnimClass, a.Mesh); }
            catch (OperationCanceledException) { throw; }
            catch (Exception e) { Errors.Add(new ErrorItem(a.AnimClass, a.Mesh, e.GetType().Name + ": " + e.Message)); continue; }
            if (exports == null) continue;
            var map = new SortedDictionary<string, string>();
            Try(a.AnimClass, () => map = Blueprint.ReadFollowMap(exports));
            if (map.Count == 0)
            {
                string own = null;
                Try(a.AnimClass, () => own = Blueprint.ReadOwnClip(exports));
                if (own != null) Run(own, a.AnimClass);
                continue;
            }
            Follows.Add(new FollowMap(a.Component, a.AnimClass, map));
            foreach (var seq in map.Values.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                followRoots.Add(seq);
                Run(seq, a.AnimClass);
            }
            opt.Log?.Invoke($"follow map {a.Component} ({a.AnimClass}): {map.Count} clips");
        }
        if (opt.FollowBullets) RunBullets();
        return this;
    }

    public Attachment CharacterMesh;   // the BP's body (CharacterMesh0); its mesh is walked only with ChainOptions.IncludeBody

    readonly HashSet<string> physicsFolders = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The chain physics (hair, skirt, ribbons) of a playable character's model: the gameplay anim blueprints beside its Model
    /// folder (ABP_*_PC; not the role screen's ABP_Team_ or a cutscene's ABP_Performance_) and the curves their KawaiiPhysics nodes
    /// name, as JSON. The add-on's Physics panel needs them. Nothing else of the blueprint is followed.</summary>
    public ChainExtractor RunPhysics(string mesh)
    {
        int model = mesh?.IndexOf("/Model/", StringComparison.OrdinalIgnoreCase) ?? -1;
        if (model < 0 || !mesh.Contains("/Character/Role/", StringComparison.OrdinalIgnoreCase)) return this;
        string folder = mesh.Substring(0, model + 1);
        if (!physicsFolders.Add(folder)) return this;
        foreach (var abp in Roles.GameplayAnimBlueprints(prov, folder).ToList())
        {
            JArray exports;
            Run(abp, mesh);
            try { exports = ExportsOf(abp, mesh); }
            catch (OperationCanceledException) { throw; }
            catch (Exception e) { Errors.Add(new ErrorItem(abp, mesh, e.GetType().Name + ": " + e.Message)); continue; }
            if (exports == null) continue;
            var curves = ChainPhysics.Curves(exports);
            foreach (var c in curves) Run(c, abp);
            opt.Log?.Invoke($"chain physics {abp}: {curves.Count} curves");
        }
        return this;
    }

    readonly Dictionary<string, List<string>> modelPhysics = new(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<string> physicsBlueprints = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The same for any other model (monster, NPC, weapon, prop), found by its skeleton; which blueprints it uses goes to
    /// WW_Physics.json.</summary>
    void ModelPhysics(string mesh, string skeleton, int depth)
    {
        var abps = ChainPhysics.Blueprints(prov, mesh, skeleton == null ? null : Rules.Normalize(skeleton, out _), opt.Cancel);
        modelPhysics[mesh] = abps;
        foreach (var abp in abps.Where(physicsBlueprints.Add))
        {
            JArray exports;
            try { exports = ExportsOf(abp, mesh); }
            catch (OperationCanceledException) { throw; }
            catch (Exception e) { Errors.Add(new ErrorItem(abp, mesh, e.GetType().Name + ": " + e.Message)); continue; }
            if (exports == null) continue;
            var curves = ChainPhysics.Curves(exports);
            foreach (var c in curves) queue.Enqueue((c, depth + 1, Want.Effect, abp));
            opt.Log?.Invoke($"chain physics {abp}: {curves.Count} curves");
        }
    }

    /// <summary>Character/monster BP: export it, read the mesh components it attaches by default, then walk each mesh
    /// (materials, parent chain, textures) like any other root. Results land in Attachments.</summary>
    public ChainExtractor RunBlueprint(string bp)
    {
        var bpPkg = Rules.Normalize(bp, out _) ?? bp.Trim('/');
        Run(bpPkg);
        string jpath = JsonPath(bpPkg);
        if (!File.Exists(jpath)) return this; // reported in Missing/Errors by Run
        var found = Blueprint.ReadAttachments(JArray.Parse(File.ReadAllText(jpath, Encoding.UTF8)));
        Attachments.AddRange(found);
        CharacterMesh = Blueprint.ReadCharacterMesh(JArray.Parse(File.ReadAllText(jpath, Encoding.UTF8)));
        if (CharacterMesh == null)
        {   // inherited: the parent blueprints up to the one that sets the mesh are written too, they hold what this one leaves out
            var parents = new List<string>();
            CharacterMesh = Roles.Body(prov, bpPkg, parents);
            if (CharacterMesh != null) foreach (var parent in parents) Run(parent);
        }
        if (CharacterMesh != null && opt.IncludeBody)
        {
            Run(CharacterMesh.Mesh);
            // a playable character whose model ships whole and in pieces (_Body, _Up1 to _Up3, _Hair1 ...): the complete model, which is
            // what the add-on lists and imports, and every piece, also those the blueprint does not name
            if (CharacterMesh.Mesh.Contains("/Character/Role/", StringComparison.OrdinalIgnoreCase))
            {
                var (whole, pieces) = Roles.ModelParts(prov, CharacterMesh.Mesh);
                foreach (var m in pieces.Select(x => x.Package).Prepend(whole))
                    if (m != null && !m.Equals(CharacterMesh.Mesh, StringComparison.OrdinalIgnoreCase)) Run(m);
            }
            Try(CharacterMesh.Mesh + " (physics)", () => RunPhysics(CharacterMesh.Mesh));
        }
        foreach (var mesh in found.Select(a => a.Mesh).Distinct(StringComparer.OrdinalIgnoreCase))
            Run(mesh);
        if (opt.FollowAnimBlueprints) Try(bpPkg + " (prop animations)", () => RunFollowMaps(found));
        if (opt.AutoCues)
        {   // state effects (Daniya's black hole ...): the role ids come from the game's tables, no input needed
            var ids = Cues.RoleIdsForBlueprint(prov, bpPkg);
            string idKind = "role ids";
            if (ids.Count == 0)
            {   // not a playable character: a monster / boss is keyed by its AI id (db_ai aibase row naming the blueprint)
                ids = Cues.AiIdsForBlueprint(prov, bpPkg);
                idKind = "AI ids";
            }
            RoleIds.AddRange(ids.Where(id => !RoleIds.Contains(id)));
            opt.Log?.Invoke(ids.Count > 0 ? $"{idKind} for {bpPkg}: {string.Join(", ", ids)}" : $"no role id or AI id for {bpPkg}: no cues (pass --cues / --cue-folder by hand)");
            if (ids.Count > 0) Try(bpPkg + " (buff effects)", () => RunCues(ids.Select(i => i.ToString()), Array.Empty<string>()));
            if (idKind == "AI ids")
            {   // monster / boss: its skill effects sit in Effect/EffectGroup/<model name> (not reachable from cues)
                string leaf = bpPkg.Substring(bpPkg.LastIndexOf('/') + 1);
                if (leaf.StartsWith("BP_", StringComparison.OrdinalIgnoreCase)) { RunGroupFolder(leaf.Substring(3)); RunKpose(leaf.Substring(3)); }
            }
        }
        return this;
    }

    /// <summary>Every EffectGroup of a folder under Effect/EffectGroup (e.g. MB1MingShiHuaShenMd00601), walked like roots. A boss's
    /// skills (MBs01..06 attacks, decals, cameras) are played by its abilities / animation notifies, not by buff cues, so they are
    /// not reached from the blueprint or the cues; the folder holds them all. Returns the number of groups found.</summary>
    public int RunGroupFolder(string folder)
    {
        string prefix = "Client/Content/Aki/Effect/EffectGroup/" + folder.Trim('/') + "/";
        var groups = prov.Files.Keys.Where(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && k.EndsWith(".uasset", StringComparison.OrdinalIgnoreCase))
                                    .Select(k => k.Substring(0, k.Length - ".uasset".Length)).OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList();
        opt.Log?.Invoke($"effect group folder {folder}: {groups.Count} groups");
        foreach (var g in groups) { opt.Cancel.ThrowIfCancellationRequested(); Run(g); }
        // DataAssets of the same folder (Effect/DataAsset/<kind>/<folder>/..., subfolders included) that no group lists: effects the
        // game spawns from code or sequences (the boss's Kpose black holes); walked like roots, already visited ones are skipped
        string daRoot = "Client/Content/Aki/Effect/DataAsset/";
        string seg = "/" + folder.Trim('/') + "/";
        var das = prov.Files.Keys.Where(k => k.StartsWith(daRoot, StringComparison.OrdinalIgnoreCase) && k.Contains(seg, StringComparison.OrdinalIgnoreCase)
                                             && k.EndsWith(".uasset", StringComparison.OrdinalIgnoreCase))
                                 .Select(k => k.Substring(0, k.Length - ".uasset".Length)).OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList();
        int before = Exported.Count;
        foreach (var d in das) { opt.Cancel.ThrowIfCancellationRequested(); Run(d); }
        opt.Log?.Invoke($"effect DataAsset folder {folder}: {das.Count} DataAssets ({Exported.Count - before} new packages)");
        GroupFolders.Add(folder);
        return groups.Count;
    }
    public readonly List<string> GroupFolders = new();

    public readonly List<KposeEffect> KposeEffects = new();

    /// <summary>The Kpose actors of a model (Character/Kpose/*/&lt;name&gt; and &lt;name&gt;_N): exports them, reads their PermanentEffects
    /// (effects the display pose always shows, e.g. the boss's chest black holes) into KposeEffects and walks each group.</summary>
    public int RunKpose(string name)
    {
        var rx = new System.Text.RegularExpressions.Regex("^Client/Content/Aki/Character/Kpose/[^/]+/" + System.Text.RegularExpressions.Regex.Escape(name) + @"(_\d+)?\.uasset$",
                                                          System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        var kposes = prov.Files.Keys.Where(k => rx.IsMatch(k)).Select(k => k.Substring(0, k.Length - ".uasset".Length)).OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var kp in kposes)
        {
            Run(kp);
            string j = JsonPath(kp);
            if (!File.Exists(j)) continue;
            var cdo = JArray.Parse(File.ReadAllText(j, Encoding.UTF8)).OfType<JObject>().FirstOrDefault(o => ((string)o["Name"] ?? "").StartsWith("Default__"));
            foreach (var pe in cdo?["Properties"]?["PermanentEffects"] as JArray ?? new JArray())
            {
                // Blueprint struct members carry a _N_GUID suffix: match by the name before it
                JToken F(string field) => (pe as JObject)?.Properties().FirstOrDefault(p => p.Name.Split('_')[0] == field)?.Value;
                string group = Rules.Normalize((string)F("EffectData")?["AssetPathName"] ?? "", out _);
                var t = F("Transform");
                double[] V(JToken o, params string[] ks) => o == null ? null : ks.Select(k => o[k] != null ? (double)o[k] : 0.0).ToArray();
                KposeEffects.Add(new KposeEffect(kp, group, F("Attach")?.Type == JTokenType.Boolean && (bool)F("Attach"), (string)F("AttachSocketName"),
                    (string)F("SkeletalTagOptional"), V(t?["Translation"], "X", "Y", "Z"), V(t?["Rotation"], "X", "Y", "Z", "W"), V(t?["Scale3D"], "X", "Y", "Z")));
                if (group != null) Run(group);
            }
        }
        if (kposes.Count > 0) opt.Log?.Invoke($"kpose {name}: {kposes.Count} actor(s), {KposeEffects.Count(k => kposes.Contains(k.Kpose))} permanent effects");
        return kposes.Count;
    }

    /// <summary>Role ids found by RunBlueprint with ChainOptions.AutoCues (the cue id prefixes used).</summary>
    public readonly List<long> RoleIds = new();

    public readonly List<Cue> CueList = new();
    /// <summary>The buffs (character states) that play the cues of CueList, recomputed by every RunCues (Cues.States).</summary>
    public List<BuffState> States { get; private set; } = new();
    readonly List<string> cuePrefixes = new();

    /// <summary>Buff-cue effects (ConfigDB gameplaycue rows): walk each cue's EffectGroup like any other root.
    /// Also groups the cues by the buff (state) that plays them: States, and each cue's Buffs.</summary>
    public ChainExtractor RunCues(IEnumerable<string> idPrefixes, IEnumerable<string> groupFolders, IEnumerable<string> weaponNames = null)
    {
        var prefixList = idPrefixes.ToList();
        var weapons = weaponNames?.ToList() ?? new List<string>();
        var found = Cues.Read(prov, prefixList, groupFolders, Path.Combine(outDir, Cues.BuffEffectDb.Replace('/', Path.DirectorySeparatorChar)), weapons);
        if (weapons.Count > 0)
            opt.Log?.Invoke($"weapon cues for {string.Join(", ", weapons)}: {found.Count}" + (found.Count > 0 ? $" (ids {found.Min(c => c.Id)}..{found.Max(c => c.Id)}, common prefix {CommonPrefix(found.Select(c => c.Id.ToString()))})" : ""));
        var known = CueList.Select(c => c.Id).ToHashSet();
        CueList.AddRange(found.Where(c => known.Add(c.Id)));
        cuePrefixes.AddRange(prefixList.Where(p => !cuePrefixes.Contains(p)));
        foreach (var g in found.Select(c => Rules.Normalize(c.Group, out _)).Where(g => g != null).Distinct(StringComparer.OrdinalIgnoreCase))
            Run(g);
        // what each cue places, from the JSONs the walk just wrote (CueContents); then which buff plays which cue
        var cache = new Dictionary<string, JArray>(StringComparer.OrdinalIgnoreCase);
        JArray Load(string pkg)
        {
            if (cache.TryGetValue(pkg, out var a)) return a;
            string j = JsonPath(pkg);
            try { a = File.Exists(j) ? JArray.Parse(File.ReadAllText(j, Encoding.UTF8)) : null; } catch (Newtonsoft.Json.JsonException) { a = null; }
            return cache[pkg] = a;
        }
        var words = CueContents.CharacterWords(CueList.Select(c => c.Group));
        foreach (var c in CueList)
        {
            c.ShortName = CueContents.ShortName(c.Group, words);
            try { c.Contents = CueContents.Classify(c.Group, Load); }
            catch (Exception e) { c.Contents = null; Errors.Add(new ErrorItem(c.Group, null, $"cue {c.Id} contents: " + e.Message)); }
        }
        try
        {
            foreach (var c in CueList) c.Buffs.Clear();
            States = Cues.States(prov, cuePrefixes, CueList);
            opt.Log?.Invoke($"states: {States.Count} buffs play {CueList.Count(c => c.Buffs.Count > 0)} of {CueList.Count} cues; {States.Count(s => s.Places.Count > 0)} states place something");
        }
        catch (Exception e) { States = new(); Errors.Add(new ErrorItem(Cues.BuffDb, null, "buff states: " + e.Message)); }
        if (opt.WeaponMeshes || weapons.Count > 0) RunWeaponMeshes();
        return this;
    }

    static string CommonPrefix(IEnumerable<string> ids)
    {
        var l = ids.ToList(); if (l.Count == 0) return "";
        string p = l[0];
        foreach (var s in l) { int k = 0; while (k < p.Length && k < s.Length && p[k] == s[k]) k++; p = p.Substring(0, k); }
        return p;
    }

    public readonly List<WeaponInfo> Weapons = new();

    // R5Sword505 / R5Device507 ...: R + quality digit, kind word, 3-digit number; the model suffix (Md20001) is in the DataAsset folder name only.
    static readonly System.Text.RegularExpressions.Regex WeaponToken = new(
        @"(?<![A-Za-z0-9])R(?<n>\d)(?<kind>[A-Za-z]+?)(?<num>\d{3})(?<md>Md\d{5})?(?![0-9])", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>The weapons of the WeaponCase0 / WeaponCase1 cues (CueList): the weapon folder name is read from the cue group's
    /// folder (Effect/DataAsset/Niagara/Weapon/Sword/R5Sword507Md20001/...), and the meshes are derived from it by the game's
    /// naming (checked on R5Sword505 and R5Sword507):
    ///   Character/Weapon/KIND/R5KINDNNN/R5KINDNNNMd20001/Model/R5KINDNNNMd20001
    ///   Character/Weapon/KIND/R5KINDNNN/R5ScabbardNNNMd20001/Model/R5ScabbardNNNMd20001
    /// Only packages that exist in the paks are walked (like any root); Weapons records them either way, with the bones the cues use.</summary>
    public ChainExtractor RunWeaponMeshes()
    {
        var groups = new Dictionary<string, (string n, string kind, string num, HashSet<string> mds, SortedDictionary<string, List<string>> bones, List<long> ids)>(StringComparer.Ordinal);
        foreach (var c in CueList.Where(c => c.Component != null && c.Component.StartsWith("WeaponCase", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(c.Group)))
        {
            var g = Rules.Normalize(c.Group, out _) ?? c.Group;
            string dir = g.Contains('/') ? g.Substring(0, g.LastIndexOf('/')) : "";
            foreach (System.Text.RegularExpressions.Match m in WeaponToken.Matches(dir))
            {
                string key = $"R{m.Groups["n"].Value}{m.Groups["kind"].Value}{m.Groups["num"].Value}";
                if (!groups.TryGetValue(key, out var w))
                    groups[key] = w = (m.Groups["n"].Value, m.Groups["kind"].Value, m.Groups["num"].Value, new HashSet<string>(), new(StringComparer.Ordinal), new());
                if (m.Groups["md"].Success) w.mds.Add(m.Groups["md"].Value);
                if (!w.bones.TryGetValue(c.Component, out var bl)) w.bones[c.Component] = bl = new List<string>();
                if (!string.IsNullOrEmpty(c.Bone) && c.Bone != "None" && !bl.Contains(c.Bone)) bl.Add(c.Bone);
                if (!w.ids.Contains(c.Id)) w.ids.Add(c.Id);
            }
        }
        Weapons.Clear();
        foreach (var (folder, w) in groups.OrderBy(k => k.Key, StringComparer.Ordinal))
        {
            var mds = w.mds.Count > 0 ? w.mds.OrderBy(x => x, StringComparer.Ordinal).ToList() : new List<string> { "Md20001" };
            foreach (var md in mds)
            {
                string fam = $"Client/Content/Aki/Character/Weapon/{w.kind}/{folder}";
                string mesh = $"{fam}/{folder}{md}/Model/{folder}{md}";
                string scab = $"{fam}/R{w.n}Scabbard{w.num}{md}/Model/R{w.n}Scabbard{w.num}{md}";
                bool mf = prov.TryGetGameFile(mesh, out _), sf = prov.TryGetGameFile(scab, out _);
                if (mf) Run(mesh);
                if (sf) Run(scab);
                Weapons.Add(new WeaponInfo(folder + md, w.kind, mesh, mf, scab, sf, w.bones, w.ids.OrderBy(i => i).ToList()));
                opt.Log?.Invoke($"weapon {folder}{md}: mesh {(mf ? "found" : "NOT FOUND")}, scabbard {(sf ? "found" : "not found")}, bones {string.Join("; ", w.bones.Select(b => b.Key + "=" + string.Join(",", b.Value)))}");
            }
        }
        return this;
    }

    /// <summary>Progress steps (roots) of a multi-root run: the caller sets Steps and raises Step before each root.</summary>
    public int Step, Steps;

    string Rel(string p) => Path.GetRelativePath(outDir, p).Replace(Path.DirectorySeparatorChar, '/');

    /// <summary>Particle transforms of a Niagara system (scale, orientation, position per mesh renderer), read from its
    /// bytecode by the VectorVM reader. Written next to the system JSON; the Blender placer reads it.</summary>
    void TransformsExport(string pkg, JArray exports, string jpath, List<string> files)
    {
        string target = Niagara.NiagaraTransforms.PathFor(jpath);
        // always rewritten (derived from the package JSON, cheap): an older file may lack fields added since (ChainOptions.OverwriteTransforms = false keeps it)
        if (File.Exists(target) && !opt.OverwriteTransforms) { files.Add(Rel(target) + " (already present)"); return; }
        if (opt.BinaryBatch > 0)
        {   // evaluated beside the walk, several systems at once (Flush waits for them): a large system takes many seconds
            var job = new EvalJob(pkg, files);
            job.Task = evalTasks.StartNew(() => Evaluate(job, () =>
            {
                Niagara.NiagaraTransforms.Write(JArray.Parse(File.ReadAllText(jpath, Encoding.UTF8)), jpath, true, job.Field(this), opt.TableAges);
                return target;
            }));
            evals.Add(job);
            return;
        }
        try { Niagara.NiagaraTransforms.Write(exports, jpath, true, asset => Field(asset, files), opt.TableAges); files.Add(Rel(target));
              if (File.Exists(Niagara.NiagaraTransforms.TablesPathFor(target))) files.Add(Rel(Niagara.NiagaraTransforms.TablesPathFor(target))); }
        catch (Exception e) { Errors.Add(new ErrorItem(pkg, null, "niagara transforms: " + e.Message)); }
    }

    /// <summary>One effect evaluation done on another thread; what it wrote and found is taken over on the walk's thread, in the
    /// order of the walk, so the lists come out the same as when done one by one.</summary>
    sealed class EvalJob(string pkg, List<string> files)
    {
        public readonly string Package = pkg;
        public readonly List<string> Files = files, FieldAssets = new(), Written = new();
        public Exception Error;
        public Task Task;
        public Func<string, Niagara.VectorFieldData> Field(ChainExtractor ex) => asset => { FieldAssets.Add(asset); return ex.Field(asset, null); };
    }

    static int EvalThreads => Math.Min(BatchThreads, 6);   // more than six only compete for memory
    readonly List<EvalJob> evals = new();
    readonly TaskFactory evalTasks = new(new ConcurrentExclusiveSchedulerPair(TaskScheduler.Default, EvalThreads).ConcurrentScheduler);

    /// <summary>Runs one evaluation (write returns the transforms file, or null when it wrote none); keeps its error for TakeOver.</summary>
    void Evaluate(EvalJob job, Func<string> write)
    {
        if (opt.Cancel.IsCancellationRequested) return;
        try
        {
            if (write() is not { } target) return;
            job.Written.Add(Rel(target));
            if (Niagara.NiagaraTransforms.TablesPathFor(target) is var tables && File.Exists(tables)) job.Written.Add(Rel(tables));
        }
        catch (Exception e) { job.Error = e; }
    }

    void TakeOver(EvalJob job, string what)
    {
        lock (fields)
        {
            foreach (var asset in job.FieldAssets) if (fieldFiles.Remove(asset, out var made)) job.Files.AddRange(made);
            Warnings.AddRange(fieldWarnings); fieldWarnings.Clear();
        }
        job.Files.AddRange(job.Written);
        if (job.Error != null) Errors.Add(new ErrorItem(job.Package, null, what + ": " + job.Error.Message));
    }

    /// <summary>Tells how far a step after the walk is.</summary>
    public void Report(string stage, int left, double finished) =>
        opt.Progress?.Invoke(new ExtractProgress(null, null, Exported.Count, left, Step, Steps, stage, finished));

    /// <summary>Waits for the effect evaluations started during the walk.</summary>
    void WaitEvals()
    {
        for (int i = 0; i < evals.Count; i++)
        {
            while (!evals[i].Task.Wait(500))
            {
                int left = evals.Count(e => !e.Task.IsCompleted);
                Report("Calculating effects", left, 0.1 + 0.4 * (evals.Count - left) / evals.Count);
            }
            TakeOver(evals[i], "niagara transforms");
        }
        evals.Clear();
        opt.Cancel.ThrowIfCancellationRequested();
    }

    /// <summary>Per exported EffectModelNiagara DataAsset that sets User.* parameters of its system:
    /// &lt;NS&gt;.&lt;DA&gt;.niagara_transforms.json / .niagara_tables.json beside the system JSON, the system evaluated with the
    /// DataAsset's values (NiagaraUserParams.cs). Run after the walk, when both JSONs are
    /// on disk. Files are added to the DataAsset's item. Returns how many DataAssets got files.</summary>
    public int WriteUserOverrides()
    {
        if (!opt.WriteNiagaraTransforms) return 0;
        var jobs = Exported.Where(i => i.Type == "EffectModelNiagara_C").Select(it => new EvalJob(it.Package, it.Files)).ToList();
        int todo = jobs.Count;
        // the files are named after the DataAsset: those of the same name one after the other, the others several at once
        var groups = jobs.GroupBy(j => j.Package.Substring(j.Package.LastIndexOf('/') + 1), StringComparer.OrdinalIgnoreCase).Select(g => g.ToList()).ToList();
        Parallel.ForEach(groups, new ParallelOptions { MaxDegreeOfParallelism = EvalThreads, CancellationToken = opt.Cancel }, g =>
        {
            foreach (var job in g)
            {
                Evaluate(job, () => UserOverride(job));
                int left = Interlocked.Decrement(ref todo);
                lock (groups) Report("Calculating effect variants", left, 0.5 + 0.3 * (jobs.Count - left) / jobs.Count);
            }
        });
        foreach (var job in jobs) TakeOver(job, "niagara user overrides");
        return jobs.Count(j => j.Written.Count > 0);
    }

    string UserOverride(EvalJob job)
    {
        string jpath = Path.Combine(outDir, job.Package.Replace('/', Path.DirectorySeparatorChar) + ".json");
        if (!File.Exists(jpath)) return null;
        var exports = JArray.Parse(File.ReadAllText(jpath, Encoding.UTF8));
        var props = Niagara.UserParams.DaNiagara(exports)?["Properties"];
        if (props == null || !new[] { "FloatParameters", "ColorParameters", "VectorParameters" }.Any(k => (props[k] as JArray)?.Count > 0)) return null;
        string ns = Niagara.UserParams.SystemPath(jpath, Niagara.UserParams.DaNiagara(exports));
        if (ns == null || !File.Exists(ns)) return null;     // the system was not exported (outside the walk): nothing to evaluate
        return Niagara.NiagaraTransforms.WriteForDataAsset(jpath, exports, null, job.Field(this), opt.TableAges);
    }

    readonly Dictionary<string, Niagara.VectorFieldData> fields = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, List<string>> fieldFiles = new(StringComparer.OrdinalIgnoreCase);   // the files of a field read on another thread, until its first user takes them over
    readonly List<ErrorItem> fieldWarnings = new();

    /// <summary>A vector field the transforms writer samples (NiagaraDataInterfaceVectorField.Field, e.g. the engine's TilingCurl32):
    /// read from the paks once and written as &lt;asset&gt;.vectorfield.json (plus the package JSON) beside its package path, so
    /// niagara_vm.py and --niagara-json read the same voxels later. An existing file is reused. Null when it cannot be had.</summary>
    Niagara.VectorFieldData Field(string asset, List<string> files)
    {
        lock (fields)
        {
            if (fields.TryGetValue(asset, out var f)) return f;
            fields[asset] = null;
            var warnings = files == null ? fieldWarnings : Warnings;
            files ??= fieldFiles[asset] = new List<string>();
            string side = Sib(asset, "vectorfield.json");
            try
            {
                if (File.Exists(side))
                {
                    f = Niagara.VectorFieldData.FromJson(JObject.Parse(File.ReadAllText(side, Encoding.UTF8)));
                    files.Add(Rel(side) + " (already present)");
                }
                else
                {
                    if (!prov.TryGetGameFile(asset, out var gf)) { warnings.Add(new ErrorItem(asset, null, "vector field: not found in paks")); return null; }
                    var package = prov.LoadPackage(gf);
                    var vf = package.GetExports().OfType<UVectorFieldStatic>().FirstOrDefault();
                    if (vf == null) { warnings.Add(new ErrorItem(asset, null, "vector field: no VectorFieldStatic export")); return null; }
                    f = Niagara.VectorFieldData.FromAsset(vf, asset, out var why);
                    if (f == null) { warnings.Add(new ErrorItem(asset, null, "vector field: " + why)); return null; }
                    Directory.CreateDirectory(Path.GetDirectoryName(side));
                    AtomicFile.WriteAllText(side, f.ToJson());
                    files.Add(Rel(side));
                    string jp = JsonPath(asset);
                    if (!File.Exists(jp))
                    {
                        AtomicFile.WriteAllText(jp, JArray.Parse(JsonConvert.SerializeObject(package.GetExports(), Formatting.Indented)).ToString(Formatting.Indented));
                        files.Add(Rel(jp));
                    }
                }
                fields[asset] = f;
            }
            catch (Exception e) { warnings.Add(new ErrorItem(asset, null, $"vector field: {e.GetType().Name}: {e.Message}")); }
            return f;
        }
    }

    /// <summary>A float texture (PF_FloatRGBA ...) also gets &lt;texture&gt;.exr + &lt;texture&gt;.exr.json: the stored values, lossless
    /// (the .hdr / .png CUE4Parse writes cannot hold negative values). Returns the loaded package.</summary>
    IPackage FloatTextureExport(string pkg, string leaf, IPackage package, List<string> files)
    {
        try
        {
            package ??= prov.LoadPackage(pkg);
            if ((package.GetExportOrNull(leaf, StringComparison.OrdinalIgnoreCase) ?? package.GetExports().First()) is not CUE4Parse.UE4.Assets.Exports.Texture.UTexture tex)
                return package;
            if (tex is CUE4Parse.UE4.Assets.Exports.Texture.UTextureCube)
            {   // a cube: one equirectangular float .exr per mip (<pkg>.exr, <pkg>.mip<N>.exr) + <pkg>.exr.json
                var cube = FloatExr.EncodeCube(tex, leaf, out var cwhy);
                if (cube == null) { Warnings.Add(new ErrorItem(pkg, null, $"TextureCube {tex.Format}: no .exr ({cwhy})")); return package; }
                string baseTarget = Sib(pkg, "exr");
                Directory.CreateDirectory(Path.GetDirectoryName(baseTarget));
                foreach (var (suffix, bytes) in cube.Value.files)
                {
                    string t = Sib(pkg + suffix, "exr");
                    AtomicFile.WriteAllBytes(t, bytes);
                    files.Add(Rel(t));
                }
                AtomicFile.WriteAllText(baseTarget + ".json", cube.Value.json);
                files.Add(Rel(baseTarget + ".json"));
                return package;
            }
            if (!FloatExr.IsFloat(tex.Format)) return package;
            var r = FloatExr.Encode(tex, out var why);
            if (r == null) { Warnings.Add(new ErrorItem(pkg, null, $"float texture {tex.Format}: no .exr ({why})")); return package; }
            string target = Sib(pkg, "exr");
            Directory.CreateDirectory(Path.GetDirectoryName(target));
            AtomicFile.WriteAllBytes(target, r.Value.exr);
            AtomicFile.WriteAllText(target + ".json", r.Value.json);
            files.Add(Rel(target));
            files.Add(Rel(target + ".json"));
        }
        catch (Exception e) { Errors.Add(new ErrorItem(pkg, null, $"exr export: {e.GetType().Name}: {e.Message}")); }
        return package;
    }

    /// <summary>True for an uncompressed .ueanim on disk whose TRACKS attribute holds 0 tracks (such files are 180-220 bytes;
    /// only files under 4 KB are read).</summary>
    public static bool IsEmptyUeAnim(string path)
    {
        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists || fi.Length >= 4096) return false;
            var b = File.ReadAllBytes(path);
            var tag = Encoding.ASCII.GetBytes("TRACKS");
            int i = b.AsSpan().IndexOf(tag);
            return i >= 0 && i + tag.Length + 8 <= b.Length && BitConverter.ToInt32(b, i + tag.Length + 4) == 0;   // after the tag: attribute size, then the count
        }
        catch (IOException) { return false; }
    }

    /// <summary>Export one object through the walk's session (e.g. a LandscapeComponent as a mesh); the files written.</summary>
    public List<string> ExportObject(CUE4Parse.UE4.Assets.Exports.UObject obj, string label)
    {
        var files = new List<string>();
        session.Add(obj);
        foreach (var (ok, err, paths, _) in Staged(Options(false)))
        {
            if (!ok) Errors.Add(new ErrorItem(label, null, "export failed: " + err));
            else files.AddRange(paths.Select(Rel));
        }
        return files;
    }

    readonly Dictionary<string, (string Package, string Object)> inner = new(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<string> innerDone = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>For an Exported entry written by RunInner ("&lt;package&gt;/&lt;object&gt;"): its package and object; null otherwise.</summary>
    public (string Package, string Object)? InnerOf(string stem) => stem != null && inner.TryGetValue(stem, out var v) ? v : null;

    /// <summary>An object stored inside another package without being its main asset (an HLOD cell's baked mesh, its material
    /// instance and texture). Its files go to a folder named after the package: &lt;package&gt;/&lt;object&gt;.uemodel (all LODs:
    /// _lods.uemodel), &lt;package&gt;/&lt;object&gt;.png (capped: _max&lt;N&gt;.png with its .json). The package JSON is written as
    /// for any package. A material instance's parent and textures are followed: textures in the same package this way, others by
    /// the walk. Exported lists the object as "&lt;package&gt;/&lt;object&gt;".</summary>
    public void RunInner(string pkg, string objectName, string from = "<root>")
    {
        string stem = pkg + "/" + objectName;
        if (!innerDone.Add(stem)) return;
        opt.Cancel.ThrowIfCancellationRequested();
        UObject obj;
        long ti = MapTiming.Now();
        try { obj = opt.Packages?.Object(prov, pkg, objectName) ?? prov.LoadPackageObject(pkg + "." + objectName); }
        catch (Exception e) { Missing.Add(new RefIssue(stem, from, "found but failed to load: " + e.GetType().Name + ": " + e.Message)); return; }
        inner[stem] = (pkg, objectName);
        MapTiming.Add("chain inner object load", ti);
        var files = new List<string>();
        string jpath = JsonPath(pkg);
        if (File.Exists(jpath)) files.Add(Rel(jpath) + " (already present)");
        else
        {
            try
            {
                var objs = prov.LoadPackage(pkg).GetExports();
                LeaveOutMicroMaps(objs);
                AtomicFile.WriteAllText(jpath, JsonConvert.SerializeObject(objs, Formatting.Indented));
                files.Add(Rel(jpath));
            }
            catch (Exception e) { Errors.Add(new ErrorItem(pkg, from, "package json: " + e.GetType().Name + ": " + e.Message)); }
        }
        string type = obj.ExportType;
        if (obj is CUE4Parse.UE4.Assets.Exports.Material.UMaterialInstance mi)
        {
            Exported.Add(new ExportedItem(stem, type, files, 0, from));
            string Target(CUE4Parse.UE4.Objects.UObject.FPackageIndex r) => r?.ResolvedObject is { } ro ? Rules.PackageOfObjectPath(ro.GetPathName()) : null;
            if (Target(mi.Parent) is { } parent)
            {   // a parent inside the same package (a landscape component's instance chain): this way too
                if (!parent.Equals(pkg, StringComparison.OrdinalIgnoreCase)) Run(parent, stem);
                else if (mi.Parent.ResolvedObject.Name.Text is { } pn && !pn.Equals(pkg.Substring(pkg.LastIndexOf('/') + 1), StringComparison.OrdinalIgnoreCase)) RunInner(pkg, pn, stem);
            }
            foreach (var tp in mi.GetOrDefault<CUE4Parse.UE4.Assets.Exports.Material.FTextureParameterValue[]>("TextureParameterValues") ?? Array.Empty<CUE4Parse.UE4.Assets.Exports.Material.FTextureParameterValue>())
            {
                var ro = tp.ParameterValue?.ResolvedObject;
                string t = Target(tp.ParameterValue);
                if (ro == null || t == null) continue;
                if (t.Equals(pkg, StringComparison.OrdinalIgnoreCase)) RunInner(pkg, ro.Name.Text, stem);
                else Run(t, stem);
            }
            return;
        }
        bool mesh = obj is UStaticMesh or USkeletalMesh;
        bool tex = obj is UTexture2D;
        if (!mesh && !tex) { Skipped.Add(new RefIssue(stem, from, $"type {type} inside a package: not exported")); return; }
        if (tex && obj is UTexture t2 && FloatExr.IsFloat(t2.Format)) { Warnings.Add(new ErrorItem(stem, from, "float texture inside a package: not exported")); return; }
        string ext = mesh ? "uemodel" : "png";
        int cap = tex ? opt.MaxTexture : 0;
        bool lods = mesh && opt.AllLods;
        string target = cap > 0 ? Sib(stem + $"_max{cap}", ext) : lods ? Sib(stem + "_lods", ext) : Sib(stem, ext);
        if (File.Exists(target)) files.Add(Rel(target) + " (already present)");
        else
        {
            var one = new ExportSession();
            one.Add(obj);
            var res = Staged(Options(mesh), (staged, final) =>
            {
                if (!final.EndsWith("." + ext, StringComparison.OrdinalIgnoreCase) || final.Contains("_MIP", StringComparison.Ordinal)) return null;   // only the object's own file
                if (cap > 0) return CapTexture(staged, Sib(stem, ext), stem, cap, obj) ?? Sib(stem, ext);
                return target;
            }, on: one);
            foreach (var r in res.Where(r => !r.ok)) Errors.Add(new ErrorItem(stem, from, "export failed: " + r.err));
            if (File.Exists(target)) files.Add(Rel(target));
            else if (cap > 0 && File.Exists(Sib(stem, ext))) files.Add(Rel(Sib(stem, ext)));
            else Errors.Add(new ErrorItem(stem, from, $"export produced no .{ext}"));
        }
        if (tex && cap > 0 && opt.Dds && obj is UTexture2D td && InnerDds(td, stem, cap) is { } dds) files.Add(Rel(dds));
        Exported.Add(new ExportedItem(stem, type, files, 0, from));
    }

    /// <summary>The .dds of a texture inside a cell package (&lt;package&gt;/&lt;object&gt;.dds), written when missing. Its
    /// _max&lt;N&gt;.json, when there is one, gets dds / dds_skipped as for other textures. Returns the .dds path when written.</summary>
    string InnerDds(UTexture2D t, string stem, int cap)
    {
        string side = Sib(stem + $"_max{cap}", "json"), dds = Sib(stem, "dds");
        JObject info = null;
        try { if (File.Exists(side)) info = JObject.Parse(File.ReadAllText(side)); } catch (Exception) { info = null; }
        if (info != null ? info["dds"] != null && File.Exists(dds) || info["dds_skipped"] != null : File.Exists(dds)) return null;
        var into = info ?? new JObject();
        WriteDds(t, stem, cap, into);
        if (info != null) AtomicFile.WriteAllText(side, info.ToString(Formatting.Indented));
        return into["dds"] != null ? dds : null;
    }

    string staging;
    ExportOptions allLods;
    ExportOptions Options(bool mesh) => mesh && opt.AllLods
        ? allLods ??= new ExportOptions(meshQuality: CUE4Parse_Conversion.Options.EMeshQuality.All, exportMaterials: false)
        : opt.ExportOptions;

    /// <summary>Runs the session into this process's staging folder and moves every finished file to its final place under the
    /// export root (a cancelled run leaves no partial file under a final name). rename: final path -> other final path (variants).
    /// Returns per export: success, error, final paths.</summary>
    List<(bool ok, string err, List<string> paths, string objectPath)> Staged(ExportOptions options, Func<string, string, string> place = null, bool parallel = false, ExportSession on = null)
    {
        staging ??= AtomicFile.StagingRoot(outDir);
        string dir = NewStaging();
        IReadOnlyList<ExportResult> results = null;
        try { results = (on ?? session).RunAsync(dir, options, null, opt.Cancel).GetAwaiter().GetResult(); }
        finally { if (results == null) DropStaging(dir); }
        return PlaceAll(results, dir, place, parallel);
    }

    static readonly object StagingLock = new();

    /// <summary>A staging folder of its own for one export. It is there before anything is written, so the shared folder above it is
    /// not empty and another thread that finishes cannot remove it.</summary>
    string NewStaging()
    {
        string dir = Path.Combine(staging, Guid.NewGuid().ToString("N"));
        lock (StagingLock) Directory.CreateDirectory(dir);
        return dir;
    }

    void DropStaging(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch (IOException) { }
        lock (StagingLock)
            try { Directory.Delete(staging, false); } catch (IOException) { } catch (UnauthorizedAccessException) { }   // only when empty
    }

    /// <summary>Moves what an export run left in its staging folder into place.</summary>
    List<(bool ok, string err, List<string> paths, string objectPath)> PlaceAll(IReadOnlyList<ExportResult> results, string dir, Func<string, string, string> place = null, bool parallel = false)
    {
        var list = new List<(bool, string, List<string>, string)>();
        try
        {
            (bool, string, List<string>, string) Place(ExportResult r)
            {
                var paths = new List<string>();
                foreach (var f in r.DiskFilePaths ?? Enumerable.Empty<string>())
                {
                    if (!File.Exists(f)) continue;
                    string final = Path.Combine(outDir, Path.GetRelativePath(dir, f));
                    final = place?.Invoke(f, final) ?? final;
                    if (final == null) continue;
                    if (File.Exists(f)) AtomicFile.MoveInto(f, final);
                    paths.Add(final);
                }
                return (r.Success, r.Error?.Message, paths, r.ObjectPath);
            }
            if (!parallel) foreach (var r in results) list.Add(Place(r));
            else
            {   // the moves and texture downscales of a batch, several at once
                var done = new (bool, string, List<string>, string)[results.Count];
                Parallel.For(0, results.Count, new ParallelOptions { MaxDegreeOfParallelism = BatchThreads, CancellationToken = opt.Cancel }, i => done[i] = Place(results[i]));
                list.AddRange(done);
            }
        }
        finally { DropStaging(dir); }
        return list;
    }

    /// <summary>A texture variant: the staged .png downscaled so its larger side is at most max, written (atomically) as
    /// &lt;texture&gt;_max&lt;N&gt;.png, with &lt;texture&gt;_max&lt;N&gt;.json recording the cap and both sizes. Returns the
    /// variant path, or null when the texture is not larger than the cap (then the full file is used, as written).</summary>
    string CapTexture(string staged, string final, string pkg, int max, CUE4Parse.UE4.Assets.Exports.UObject tex = null)
    {
        // from the bytes: Skia opens a path with the Win32 limit of 260 characters, and a staged HLOD baked texture sits deeper than that
        // (only a picture over the cap is decoded: the size stands in the file's header)
        long tt = MapTiming.Now();
        var size = PngSize(staged);
        using var bmp = size is { } s && Math.Max(s.w, s.h) <= max ? null : SkiaSharp.SKBitmap.Decode(File.ReadAllBytes(staged));
        if (bmp == null && size == null) return null;
        string variant = Path.Combine(Path.GetDirectoryName(final)!, Path.GetFileNameWithoutExtension(final) + $"_max{max}" + Path.GetExtension(final));
        int w = bmp?.Width ?? size.Value.w, h = bmp?.Height ?? size.Value.h;
        var info = new JObject { ["variant_of"] = pkg, ["max_texture"] = max, ["source_size"] = new JArray(w, h) };
        if (bmp == null || Math.Max(w, h) <= max)
        {   // not larger than the cap: the variant is the texture as stored
            AtomicFile.MoveInto(staged, variant);
            info["size"] = new JArray(w, h); info["downscaled"] = false;
        }
        else
        {
            double k = (double)max / Math.Max(w, h);
            int nw = Math.Max(1, (int)Math.Round(w * k)), nh = Math.Max(1, (int)Math.Round(h * k));
            using var small = bmp.Resize(new SkiaSharp.SKImageInfo(nw, nh, bmp.ColorType, bmp.AlphaType), SkiaSharp.SKFilterQuality.High);
            using var data = small.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
            AtomicFile.WriteAllBytes(variant, data.ToArray());
            File.Delete(staged);
            info["size"] = new JArray(nw, nh); info["downscaled"] = true;
        }
        TextureFacts(info, tex);
        AtomicFile.WriteAllText(Path.ChangeExtension(variant, ".json"), info.ToString(Formatting.Indented));
        MapTiming.Add("texture: cap a written file", tt);
        return variant;
    }

    /// <summary>Width and height from a PNG file's header; null when the file is not a PNG.</summary>
    static (int w, int h)? PngSize(string file)
    {
        Span<byte> b = stackalloc byte[24];
        using var f = File.OpenRead(file);
        if (f.ReadAtLeast(b, 24, false) < 24 || !b[..8].SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })) return null;
        return (System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(b[16..]), System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(b[20..]));
    }

    /// <summary>A texture's sRGB flag, compression setting and pixel format, written out (the package JSON lists SRGB and
    /// CompressionSettings only when they differ from their defaults, true and TC_Default).</summary>
    internal static void TextureFacts(JObject info, CUE4Parse.UE4.Assets.Exports.UObject tex)
    {
        if (tex is not UTexture t) return;
        info["srgb"] = EffectiveSrgb(t);
        info["srgb_property"] = t.SRGB;
        info["compression"] = t.CompressionSettings.ToString();
        info["pixel_format"] = t.Format.ToString();
    }

    /// <summary>Whether the game samples the texture as sRGB: its SRGB property (true when the package does not list it), off
    /// for the compression settings the engine always builds linear (normal maps, masks, displacement, HDR, alpha, distance
    /// field fonts, reflection captures, float formats) and for pixel formats that have no sRGB form (BC4, BC5, BC6H, float).</summary>
    public static bool EffectiveSrgb(UTexture t)
    {
        if (!t.SRGB) return false;
        if (t.CompressionSettings is TextureCompressionSettings.TC_Normalmap or TextureCompressionSettings.TC_Masks
            or TextureCompressionSettings.TC_Displacementmap or TextureCompressionSettings.TC_VectorDisplacementmap
            or TextureCompressionSettings.TC_HDR or TextureCompressionSettings.TC_HDR_Compressed or TextureCompressionSettings.TC_HDR_F32
            or TextureCompressionSettings.TC_HalfFloat or TextureCompressionSettings.TC_SingleFloat or TextureCompressionSettings.TC_Alpha
            or TextureCompressionSettings.TC_DistanceFieldFont or TextureCompressionSettings.TC_EncodedReflectionCapture) return false;
        string f = t.Format.ToString();
        return !(f is "PF_BC4" or "PF_BC5" or "PF_BC6H" || f.StartsWith("PF_Float") || f is "PF_R16F" or "PF_R32_FLOAT" or "PF_A32B32G32R32F" or "PF_G16R16F" or "PF_G32R32F");
    }

    /// <summary>All-LOD runs: a mesh whose &lt;mesh&gt;.uemodel exists but whose &lt;mesh&gt;_LOD1.uemodel does not (written by an
    /// LOD0-only run) is exported again.</summary>
    bool LodsMissing(string pkg, string leaf, IPackage package, string target)
    {
        if (!File.Exists(target)) return false;
        if (File.Exists(Sib(pkg + "_LOD1", "uemodel"))) return false;
        try
        {
            package ??= prov.LoadPackage(pkg);
            var obj = package.GetExportOrNull(leaf, StringComparison.OrdinalIgnoreCase) ?? package.GetExports().First();
            return obj is CUE4Parse.UE4.Assets.Exports.StaticMesh.UStaticMesh { RenderData.LODs.Length: > 1 }
                || obj is CUE4Parse.UE4.Assets.Exports.SkeletalMesh.USkeletalMesh { LODModels.Length: > 1 };
        }
        catch (Exception) { return false; }
    }

    /// <summary>The first value of a key in a texture's JSON on disk; null when there is none.</summary>
    string OfTextureJson(string pkg, string key)
    {
        try
        {
            string f = JsonPath(pkg);
            if (!File.Exists(f) || new FileInfo(f).Length > 8 << 20) return null;
            var m = System.Text.RegularExpressions.Regex.Match(File.ReadAllText(f, Encoding.UTF8), "\"" + key + "\":\\s*\"?([A-Za-z0-9_]+)");
            return m.Success ? m.Groups[1].Value : null;
        }
        catch (IOException) { return null; }
    }

    /// <summary>True when an exported texture needs no float file: its .exr is there (then listed), or its stored format is no float one
    /// (a cube always has one).</summary>
    bool FloatDone(string pkg, bool cube, List<string> files)
    {
        string exr = Sib(pkg, "exr");
        if (File.Exists(exr) && File.Exists(exr + ".json"))
        {
            files.Add(Rel(exr) + " (already present)"); files.Add(Rel(exr + ".json") + " (already present)");
            return true;
        }
        return !cube && OfTextureJson(pkg, "PixelFormat") is { } pf && Enum.TryParse<CUE4Parse.UE4.Assets.Exports.Texture.EPixelFormat>(pf, out var format) && !FloatExr.IsFloat(format);
    }

    /// <summary>The layer pictures of a texture array when every one of them is on disk, else null.</summary>
    List<string> LayersDone(string pkg, int cap)
    {
        if (!File.Exists(Sib(pkg + "_LAYER0" + (cap > 0 ? $"_max{cap}" : ""), "png"))) return null;
        if (!int.TryParse(OfTextureJson(pkg, "SizeZ"), out int n) || n < 1) return null;
        var list = Enumerable.Range(0, n).Select(i => Sib(pkg + $"_LAYER{i}" + (cap > 0 ? $"_max{cap}" : ""), "png")).ToList();
        return list.All(File.Exists) ? list : null;
    }

    void BinaryExport(string pkg, string type, string leaf, IPackage package, List<string> files, Loaded loaded = null)
    {
        string ext = type switch
        {
            "StaticMesh" or "SkeletalMesh" => "uemodel",
            "AnimSequence" or "AnimMontage" or "AnimComposite" => "ueanim",
            _ when type.StartsWith("Texture2D") => "png",
            _ => null
        };
        // a texture exported before (its JSON was on disk): opened again only for what is not there yet
        bool floatDone = package == null && FloatDone(pkg, type == "TextureCube", files);
        if (type == "TextureCube") { if (!floatDone) FloatTextureExport(pkg, leaf, package, files); return; }   // cubes: only the equirect .exr files
        if (ext == null) return;
        if (ext == "png" && !floatDone) package = FloatTextureExport(pkg, leaf, package, files);
        int cap = ext == "png" ? opt.MaxTexture : 0;
        bool lods = ext == "uemodel" && opt.AllLods;
        string target = cap > 0 ? Sib(pkg + $"_max{cap}", ext) : lods ? Sib(pkg + "_lods", ext) : Sib(pkg, ext);
        bool lodsMissing = false;
        bool mipsMissing = opt.RewriteForMissingMips && ext == "png" && !File.Exists(Sib(pkg + "_MIP0", "png"));
        // a .ueanim with no track was written without its bone codec (an FModel build that did not load virtual paths:
        // /ACLPlugin/ settings unresolved): written again instead of kept
        bool emptyAnim = ext == "ueanim" && IsEmptyUeAnim(target);
        // a clip whose own name differs from its package's is written into a folder named like the package: put where the clip is looked for
        string ClipFile(string staged, string final) => string.Equals(Path.GetDirectoryName(final), Path.ChangeExtension(target, null), StringComparison.OrdinalIgnoreCase) ? target : final;
        if (type == "Texture2DArray" && !mipsMissing && LayersDone(pkg, cap) is { } layers)
        {
            foreach (var l in layers) files.Add(Rel(l) + " (already present)");
            return;
        }
        if (File.Exists(target) && !mipsMissing && !emptyAnim && !lodsMissing)
        {
            if (opt.Dds && cap > 0 && ext == "png" && DdsPending(target)) DdsOnly(pkg, leaf, package, cap, target, files);
            files.Add(Rel(target) + " (already present)");
            return;
        }
        try
        {
            package ??= prov.LoadPackage(pkg);
            var obj = package.GetExportOrNull(leaf, StringComparison.OrdinalIgnoreCase) ?? package.GetExports().First();
            if (obj is CUE4Parse.UE4.Assets.Exports.Animation.UAnimSequence seq && seq.CompressedDataStructure == null
                && seq.RawAnimationData is not { Length: > 0 } && seq.CompressedRawDataSize > 0)
                Errors.Add(new ErrorItem(pkg, null, $"animation not decoded: bone compression codec '{seq.BoneCodecDDCHandle}' not resolved " +
                    "(its settings asset did not load; in FModel the plugin virtual paths, /ACLPlugin/, must be loaded); the .ueanim has no tracks"));
            if (ext == "ueanim" && WithoutMotion(obj) is { } empty)
            {   // the game's file holds no motion at all: nothing to write, and nothing went wrong
                Skipped.Add(new RefIssue(pkg, null, empty));
                if (loaded?.ClipDir != null) DropStaging(loaded.ClipDir);
                return;
            }
            if (opt.BinaryBatch > 0 && ext is "uemodel" or "png")
            {   // written later with others of its kind (Flush)
                var list = ext == "uemodel" ? pendingMeshes : pendingTextures;
                list.Add(new Pending(pkg, ext, leaf, target, files, obj));
                if (list.Count >= opt.BinaryBatch) FlushList(list, ext == "uemodel");
                return;
            }
            if (loaded?.Clip != null)
            {   // a clip written to staging while the walk was busy with the packages before it
                foreach (var r in PlaceAll(loaded.Clip, loaded.ClipDir, ClipFile)) if (!r.ok) Errors.Add(new ErrorItem(pkg, null, "export failed: " + r.err));
                Landed(pkg, ext, leaf, target, files);
                return;
            }
            session.Add(obj);
            // staged; a capped texture's .png becomes its _max<N> variant (the full .png is never written by a capped run)
            var res = Staged(Options(ext == "uemodel"), cap > 0 ? (staged, final) =>
                final.EndsWith(".png", StringComparison.OrdinalIgnoreCase) && !final.Contains("_MIP", StringComparison.Ordinal) ? CapTexture(staged, final, pkg, cap, obj) ?? final : final
                : lods ? (staged, final) => final.EndsWith(".uemodel", StringComparison.OrdinalIgnoreCase)   // every LOD in one UEFormat file: its own name
                    ? Path.Combine(Path.GetDirectoryName(final)!, Path.GetFileNameWithoutExtension(final) + "_lods.uemodel") : final
                : ext == "ueanim" ? ClipFile : null);
            foreach (var r in res)
            {
                if (!r.ok) { Errors.Add(new ErrorItem(pkg, null, "export failed: " + r.err)); }
            }
            Landed(pkg, ext, leaf, target, files);
        }
        catch (Exception e) { Errors.Add(new ErrorItem(pkg, null, $"{ext} export: {e.GetType().Name}: {e.Message}")); }
    }

    /// <summary>Why a clip has nothing to write: a montage or composite that plays no clip or only still ones, or a sequence stored without tracks
    /// and without curves; null when there is something to write.</summary>
    static string WithoutMotion(CUE4Parse.UE4.Assets.Exports.UObject clip)
    {
        switch (clip)
        {
            case CUE4Parse.UE4.Assets.Exports.Animation.UAnimSequence s:
                return s.CompressedDataStructure == null && s.RawAnimationData is not { Length: > 0 } && s.CompressedRawDataSize == 0
                    && s.CompressedCurveData is not { FloatCurves.Length: > 0 } && !s.GetOrDefault<bool>("bForceRootLock")
                    ? "the clip holds no motion in the game" : null;
            case CUE4Parse.UE4.Assets.Exports.Animation.UAnimMontage m:
                return AllStill(m.SlotAnimTracks.SelectMany(t => t.AnimTrack?.AnimSegments ?? []).ToList());
            case CUE4Parse.UE4.Assets.Exports.Animation.UAnimComposite k:
                return AllStill(k.AnimationTrack?.AnimSegments ?? []);
            default: return null;
        }

        static string AllStill(IReadOnlyCollection<CUE4Parse.UE4.Assets.Exports.Animation.FAnimSegment> segments) =>
            segments.Count == 0 ? "it plays no clip in the game"
            : segments.All(g => g.AnimReference != null && g.AnimReference.TryLoad(out CUE4Parse.UE4.Assets.Exports.Animation.UAnimSequence q)
                && WithoutMotion(q) != null) ? "the clips it plays hold no motion in the game" : null;
    }

    /// <summary>The files an export left for a package (listed in files); a missing file is a warning (texture) or an error.</summary>
    void Landed(string pkg, string ext, string leaf, string target, List<string> files, List<ErrorItem> errors = null, List<ErrorItem> warnings = null)
    {
        errors ??= Errors; warnings ??= Warnings;
        if (File.Exists(target)) { files.Add(Rel(target)); return; }
        // exporters may suffix (e.g. _LOD0); report whatever landed next to the json
        var d = Path.GetDirectoryName(target);
        if (Directory.Exists(d))
        {
            foreach (var f in Directory.GetFiles(d, leaf + "*." + ext)) files.Add(Rel(f));
            if (ext == "png")   // float textures come out as .hdr (CUE4Parse) beside the lossless .exr
                foreach (var f in Directory.GetFiles(d, leaf + "*.hdr")) files.Add(Rel(f));
        }
        if (!files.Any(x => x.EndsWith("." + ext) || (ext == "png" && (x.EndsWith(".hdr") || x.EndsWith(".exr")))))
        {   // a texture the exporter cannot write (e.g. vertex-animation float textures) is a warning; a mesh or animation is an error
            var item = new ErrorItem(pkg, null, $"export produced no .{ext}");
            if (ext == "png") warnings.Add(item); else errors.Add(item);
        }
    }

    sealed record Pending(string Pkg, string Ext, string Leaf, string Target, List<string> Files, CUE4Parse.UE4.Assets.Exports.UObject Obj);
    readonly List<Pending> pendingMeshes = new(), pendingTextures = new();

    /// <summary>Writes the mesh and texture files still waiting (ChainOptions.BinaryBatch) and waits for every batch; call before
    /// reading Exported.</summary>
    public void Flush()
    {
        DropAhead();
        int files = pendingMeshes.Count + pendingTextures.Count;
        if (files > 0) Report("Writing models and textures", files, 0);
        FlushList(pendingMeshes, true);
        FlushList(pendingTextures, false);
        WaitFlush();
        WaitEvals();
    }

    Task flushing;                                       // the batch being written while the walk goes on (at most one)
    readonly List<ErrorItem> flushErrors = new(), flushWarnings = new();

    /// <summary>Waits for the batch being written, then takes over its errors and warnings (on the walk's thread).</summary>
    void WaitFlush()
    {
        if (flushing == null) return;
        try { flushing.GetAwaiter().GetResult(); }
        finally
        {
            flushing = null;
            Errors.AddRange(flushErrors); Warnings.AddRange(flushWarnings);
            flushErrors.Clear(); flushWarnings.Clear();
        }
    }

    /// <summary>Hands a full list to a background batch (after the previous batch has finished), so the walk reads the next
    /// packages while these files are written.</summary>
    void FlushList(List<Pending> list, bool mesh)
    {
        if (list.Count == 0) return;
        var all = list.ToList(); list.Clear();
        WaitFlush();
        staging ??= AtomicFile.StagingRoot(outDir);
        flushing = Task.Run(() => WriteBatch(all, mesh));
    }

    void WriteBatch(List<Pending> all, bool mesh)
    {
        var batch = all;
        long tflush = MapTiming.Now();
        if (MapTiming.On) MapTiming.Mem($"batch of {all.Count} {(mesh ? "meshes" : "textures")} starts ({string.Join(", ", all.Take(3).Select(x => x.Leaf))} ...)", opt.Log ?? Console.WriteLine);
        if (!mesh && opt.MaxTexture > 0)
        {   // plain 2D textures: the stored mip that fits the cap, decoded and written directly (no full-size decode and re-read)
            var direct = new System.Collections.Concurrent.ConcurrentDictionary<Pending, bool>();
            var own = batch.Where(p => p.Obj is UTexture2D t && t.PlatformData is { } pd && !(pd.VTData is { } vt && vt.IsInitialized()) && !FloatExr.IsFloat(t.Format)).ToList();
            Parallel.ForEach(own, new ParallelOptions { MaxDegreeOfParallelism = BatchThreads, CancellationToken = opt.Cancel }, p => { if (CapFromMip(p, opt.MaxTexture)) direct[p] = true; });
            batch = batch.Where(p => !direct.ContainsKey(p)).ToList();
        }
        MapTiming.Add("batch: read directly", tflush);
        var bs = new ExportSession { MaxDegreeOfParallelism = BatchThreads };   // its own session: the walk's session stays free
        foreach (var p in batch) bs.Add(p.Obj);
        int cap = mesh ? 0 : opt.MaxTexture;
        bool lods = mesh && opt.AllLods;
        // the package a staged file belongs to (a texture array writes <texture>_LAYER<n>.png): the longest matching target name
        Pending ItemOf(string final) => batch.Select(b => (b, stem: Path.Combine(outDir, b.Pkg.Replace('/', Path.DirectorySeparatorChar))))
            .Where(x => final.StartsWith(x.stem, StringComparison.OrdinalIgnoreCase)).OrderByDescending(x => x.stem.Length).Select(x => x.b).FirstOrDefault();
        string PkgOf(string final) => ItemOf(final)?.Pkg ?? Path.ChangeExtension(Path.GetRelativePath(outDir, final), null).Replace(Path.DirectorySeparatorChar, '/');
        var res = batch.Count == 0 ? new() : Staged(Options(mesh), cap > 0 ? (staged, final) =>
            final.EndsWith(".png", StringComparison.OrdinalIgnoreCase) && !final.Contains("_MIP", StringComparison.Ordinal) ? CapTexture(staged, final, PkgOf(final), cap, ItemOf(final)?.Obj) ?? final : final
            : lods ? (staged, final) => final.EndsWith(".uemodel", StringComparison.OrdinalIgnoreCase)
                ? Path.Combine(Path.GetDirectoryName(final)!, Path.GetFileNameWithoutExtension(final) + "_lods.uemodel") : final
            : null, parallel: true, bs);
        foreach (var r in res.Where(r => !r.ok))
        {
            var p = batch.FirstOrDefault(b => r.objectPath != null && r.objectPath.EndsWith("/" + b.Leaf + "." + b.Obj.Name, StringComparison.OrdinalIgnoreCase));
            flushErrors.Add(new ErrorItem(p?.Pkg ?? r.objectPath, null, "export failed: " + r.err));
        }
        foreach (var p in all) Landed(p.Pkg, p.Ext, p.Leaf, p.Target, p.Files, flushErrors, flushWarnings);
        all.Clear(); batch.Clear();
        MapTiming.Add($"batch {(mesh ? "meshes" : "textures")}", tflush);
        // decoded meshes and textures are large short-lived arrays: give them back before the next batch when memory is high
        if (Process.GetCurrentProcess().PrivateMemorySize64 > CollectAboveBytes)
        {
            System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(2, GCCollectionMode.Forced, true, true);
        }
    }

    static readonly long CollectAboveBytes = (long)((double.TryParse(Environment.GetEnvironmentVariable("WUWA_COLLECT_ABOVE_GB"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var g) ? g : 6.0) * 1e9);

    /// <summary>WuwaTextureJson.Build(UTexture, string) of the FModel fork's CUE4Parse-Conversion, when this build has it.</summary>
    static readonly System.Reflection.MethodInfo ForkTextureJson =
        typeof(CUE4Parse_Conversion.Textures.TextureEncoder).Assembly.GetType("CUE4Parse_Conversion.Textures.WuwaTextureJson")
            ?.GetMethod("Build", new[] { typeof(CUE4Parse.UE4.Assets.Exports.Texture.UTexture), typeof(string) });

    /// <summary>A capped texture from its stored mips: the smallest mip at least as large as the capped size (the size CapTexture
    /// gives), resized only when that mip is not exactly that size. Writes &lt;texture&gt;_max&lt;N&gt;.png and .json as CapTexture does.
    /// False (nothing written) when the texture does not decode to a .png this way; then the normal export runs.</summary>
    bool CapFromMip(Pending p, int max)
    {
        try
        {
            var t = (UTexture2D)p.Obj;
            var mips = t.PlatformData.Mips;
            int first = t.GetFirstMipIndex();
            if (first < 0 || first >= mips.Length) return false;
            int w = mips[first].SizeX, h = mips[first].SizeY;
            int nw = w, nh = h, pick = first;
            bool down = Math.Max(w, h) > max;
            if (down)
            {
                double k = (double)max / Math.Max(w, h);
                nw = Math.Max(1, (int)Math.Round(w * k)); nh = Math.Max(1, (int)Math.Round(h * k));
                for (int i = first + 1; i < mips.Length && mips[i].SizeX >= nw && mips[i].SizeY >= nh; i++) pick = i;
            }
            long tt = MapTiming.Now();
            var img = CUE4Parse_Conversion.Textures.TextureDecoder.DecodeMip(t, pick, opt.ExportOptions.TexturePlatform);
            if (img == null && pick != first) { pick = first; img = CUE4Parse_Conversion.Textures.TextureDecoder.DecodeMip(t, pick, opt.ExportOptions.TexturePlatform); }
            if (img == null) return false;
            MapTiming.Add("texture: decode", tt); tt = MapTiming.Now();
            byte[] png = CUE4Parse_Conversion.Textures.TextureEncoder.Encode(img, opt.ExportOptions, out var ext);
            if (!string.Equals(ext, "png", StringComparison.OrdinalIgnoreCase)) return false;
            if (img.Width != nw || img.Height != nh)
            {
                using var bmp = SkiaSharp.SKBitmap.Decode(png);
                if (bmp == null) return false;
                using var small = bmp.Resize(new SkiaSharp.SKImageInfo(nw, nh, bmp.ColorType, bmp.AlphaType), SkiaSharp.SKFilterQuality.High);
                using var data = small.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
                png = data.ToArray();
                MapTiming.Add("texture: resized", tt);
            }
            MapTiming.Add("texture: encode png", tt); tt = MapTiming.Now();
            // the fork's texture exporter also writes the texture's JSON beside the image after decoding (its mips then show
            // their data sizes); the same JSON here, so both paths leave the same files
            if (ForkTextureJson is { } build && build.Invoke(null, new object[] { t, null }) is byte[] tj)
                AtomicFile.WriteAllBytes(Sib(p.Pkg, "json"), tj);
            MapTiming.Add("texture: json", tt); tt = MapTiming.Now();
            string variant = Sib(p.Pkg + $"_max{max}", "png");
            Directory.CreateDirectory(Path.GetDirectoryName(variant)!);
            AtomicFile.WriteAllBytes(variant, png);
            MapTiming.Add("texture: write png", tt); tt = MapTiming.Now();
            var info = new JObject { ["variant_of"] = p.Pkg, ["max_texture"] = max, ["source_size"] = new JArray(w, h),
                                     ["size"] = new JArray(nw, nh), ["downscaled"] = down };
            if (down) info["from_mip"] = pick - first;
            TextureFacts(info, t);
            MapTiming.Add("texture: facts", tt); tt = MapTiming.Now();
            if (opt.Dds) WriteDds(t, p.Pkg, max, info);
            MapTiming.Add("texture: dds", tt);
            AtomicFile.WriteAllText(Path.ChangeExtension(variant, ".json"), info.ToString(Formatting.Indented));
            return true;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception) { return false; }
    }

    // ------------------------------------------------------------------ DDS beside the capped PNG (map exports)

    /// <summary>A capped texture whose sidecar says DXT1 / DXT5 but has no dds / dds_skipped entry yet (exported before the
    /// .dds existed, or by the decode path).</summary>
    static bool DdsPending(string png)
    {
        try
        {
            string json = Path.ChangeExtension(png, ".json");
            if (!File.Exists(json)) return false;
            var o = JObject.Parse(File.ReadAllText(json));
            return (string)o["pixel_format"] is "PF_DXT1" or "PF_DXT5" && o["dds"] == null && o["dds_skipped"] == null;
        }
        catch (Exception) { return false; }
    }

    /// <summary>Writes only the .dds of a texture whose capped .png is already there, and adds dds / dds_skipped to its sidecar.</summary>
    void DdsOnly(string pkg, string leaf, IPackage package, int cap, string png, List<string> files)
    {
        try
        {
            package ??= prov.LoadPackage(pkg);
            if ((package.GetExportOrNull(leaf, StringComparison.OrdinalIgnoreCase) ?? package.GetExports().First()) is not UTexture2D t) return;
            string json = Path.ChangeExtension(png, ".json");
            var info = JObject.Parse(File.ReadAllText(json));
            WriteDds(t, pkg, cap, info);
            AtomicFile.WriteAllText(json, info.ToString(Formatting.Indented));
            if ((string)info["dds"] is { } d) files.Add(Rel(Path.Combine(Path.GetDirectoryName(png)!, d)));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception e) { Warnings.Add(new ErrorItem(pkg, null, $"dds: {e.GetType().Name}: {e.Message}")); }
    }

    /// <summary>For a DXT1 / DXT5 texture: &lt;texture&gt;.dds with the game's own blocks, DX9 header (FourCC), full size (not capped:
    /// from the first stored mip whose data loads) down to the last mip with data; info gets "dds" (file name, beside the
    /// sidecar), "dds_size", "dds_mips", "dds_from_mip" (0 = the game's top mip). Otherwise info gets "dds_skipped" with the
    /// reason. Never throws for a texture it cannot use.</summary>
    void WriteDds(UTexture2D t, string pkg, int max, JObject info)
    {
        try
        {
            if (t.Format is not (EPixelFormat.PF_DXT1 or EPixelFormat.PF_DXT5)) { info["dds_skipped"] = $"{t.Format}: only DXT1 / DXT5"; return; }
            if (t.PlatformData is not { } pd || pd.VTData is { } vt && vt.IsInitialized()) { info["dds_skipped"] = "virtual texture"; return; }
            var mips = pd.Mips;
            // full size: the first stored mip whose data loads (a streamed top mip that cannot be read is left out)
            int first = Math.Max(0, t.GetFirstMipIndex()), start = -1;
            for (int i = first; i < mips.Length; i++) if (mips[i].EnsureValidBulkData(t.MipDataProvider, i) && mips[i].BulkData?.Data != null) { start = i; break; }
            if (start < 0) { info["dds_skipped"] = "no mip has data"; return; }
            int w = mips[start].SizeX, h = mips[start].SizeY;
            if ((w & (w - 1)) != 0 || (h & (h - 1)) != 0) { info["dds_skipped"] = $"{w} x {h}: not a power of two"; return; }
            int block = t.Format == EPixelFormat.PF_DXT1 ? 8 : 16;
            var body = new MemoryStream();
            int count = 0, topBytes = 0;
            for (int i = start; i < mips.Length; i++)
            {
                if (!mips[i].EnsureValidBulkData(t.MipDataProvider, i) || mips[i].BulkData?.Data is not { } d) break;
                int mw = Math.Max(1, w >> (i - start)), mh = Math.Max(1, h >> (i - start));
                if (mips[i].SizeX != mw || mips[i].SizeY != mh) break;
                int need = Math.Max(1, (mw + 3) / 4) * Math.Max(1, (mh + 3) / 4) * block;
                if (d.Length < need) break;
                body.Write(d, 0, need);
                if (count == 0) topBytes = need;
                count++;
            }
            if (count == 0) { info["dds_skipped"] = $"mip {start} has no data"; return; }
            var head = new byte[128];
            void U32(int at, uint v) => BitConverter.GetBytes(v).CopyTo(head, at);
            U32(0, 0x20534444);                                   // "DDS "
            U32(4, 124);                                          // header size
            U32(8, 0x1 | 0x2 | 0x4 | 0x1000 | 0x80000 | (count > 1 ? 0x20000u : 0));   // caps, height, width, pixel format, linear size, mip count
            U32(12, (uint)h); U32(16, (uint)w); U32(20, (uint)topBytes);
            U32(28, (uint)count);
            U32(76, 32); U32(80, 0x4);                            // pixel format: size, FOURCC
            head[84] = (byte)'D'; head[85] = (byte)'X'; head[86] = (byte)'T'; head[87] = (byte)(t.Format == EPixelFormat.PF_DXT1 ? '1' : '5');
            U32(108, 0x1000 | (count > 1 ? 0x400008u : 0));      // texture (+ complex, mipmap)
            string file = Sib(pkg, "dds");
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            var all = new byte[128 + body.Length];
            head.CopyTo(all, 0); body.ToArray().CopyTo(all, 128);
            AtomicFile.WriteAllBytes(file, all);
            info.Remove("dds_skipped");
            info["dds"] = Path.GetFileName(file);
            info["dds_size"] = new JArray(w, h);
            info["dds_mips"] = count;
            info["dds_from_mip"] = start - first;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception e) { info["dds_skipped"] = $"{e.GetType().Name}: {e.Message}"; }
    }
}
