using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace WuwaExtract;

/// <summary>Builds notifies.json: for every animation the walk visited (AnimSequence, AnimMontage, AnimComposite), its
/// length / frame data and every notify on it, with what the effect notifies need for placement (time, duration, socket,
/// attached, offset, effect group) and the MaterialController notifies. The format is the contract with the Blender
/// add-on (..\ADDON_Notifies.md); change it only together with Version.
///
/// It reads the package JSON the walker wrote (the same JArray), not CUE4Parse objects, so effect_resolver.py's
/// montage() can be compared with it on the same file. No console I/O.
///
/// How the game uses these values was read from the game's own scripts (JavaScript in the paks, not shipped):
/// AnimNotifyEffect.SetupTransform / AnimNotifyStateEffect.SetupTransform. Summary in ADDON_Notifies.md, section 2.</summary>
public static class Notifies
{
    public const string Format = "wuwa.notifies";
    public const int Version = 1;
    public const string FileName = "notifies.json";
    public const string Units = "time / length / duration: seconds; frame: key index in the .ueanim (frame = time x frameRate, " +
                                "frameRate = (numFrames - 1) / length); location cm, rotation Pitch/Yaw/Roll degrees (UE FRotator), scale; UE axes";

    /// <summary>The package types that carry notifies.</summary>
    public static bool IsAnimation(string type) => type is "AnimSequence" or "AnimMontage" or "AnimComposite";

    // Notify class -> kind. "effect" and "materialController" are the supported kinds; the rest is listed raw.
    static string KindOf(string cls) => cls switch
    {
        "AnimNotifyEffect_C" or "AnimNotifyStateEffect_C" => "effect",
        "AnimNotifyAddMaterialControllerData_C" or "AnimNotifyStateAddMaterialControllerData_C"
            or "AnimNotifyStateAddMaterialControllerDataGroup_C" => "materialController",
        "AnimNotifyStateGhost_C" => "ghost",                       // after-image of the character mesh
        "AnimNotifyStateScreenEffect_C" => "screenEffect",          // full-screen effect
        "TsAnimNotifyStateHideMesh_C" or "TsAnimNotifyStateSubMeshControl_C" or "TsAnimNotifyWeaponHide_C"
            or "TsAnimNotifyStateHideBone_C" or "TsAnimNotifyStateHideActor_C" or "TsAnimNotifyBonesShowControl_C" => "visibility",
        null => "named",                                            // a notify with no object: only NotifyName
        _ => "other",                                               // gameplay, audio, camera, ...
    };

    // Properties this file interprets (everything is also kept raw under "properties").
    static readonly string[] EffectKeys = { "EffectDataAssetRef", "SocketName", "Attached", "Location", "Rotation", "Scale",
        "LocationType", "NotRealAttach", "AttachLocationOnly", "PlayOnEnd", "FasterStop", "SyncEventTimeToEffectTime",
        "AttachTimeLength", "PlayNeedTags", "WithOutTag", "EffectSlotName", "IsWeaponEffect", "CurrentTimeLength" };
    static readonly string[] MaterialKeys = { "MaterialAssetData", "CurrentTimeLength" };

    // ------------------------------------------------------------------ document

    /// <summary>The whole file: one entry per animation package, keyed by package path.</summary>
    /// <param name="animations">the animations the walk visited, in visit order: package, type, the package that referenced it
    /// ("&lt;root&gt;" for a root) and its role ("root", "montageSegment" = a sequence a montage root plays, "referenced" = found
    /// through a reference, e.g. an effect skeletal mesh's AnimationRef).</param>
    /// <param name="load">package -> its JSON export array, or null when not on disk.</param>
    public static JObject Build(IEnumerable<(string pkg, string type, string from, string role)> animations, Func<string, JArray> load,
                                int threads = 1, Action<int> left = null)
    {   // threads > 1: load is called from several threads
        var list = animations.DistinctBy(a => a.pkg).ToList();
        var read = new JObject[list.Count];
        int todo = list.Count;
        void Read(int i)
        {
            if (load(list[i].pkg) is { } exports) read[i] = ReadAnimation(list[i].pkg, exports, load);
            left?.Invoke(Interlocked.Decrement(ref todo));
        }
        if (threads <= 1) for (int i = 0; i < list.Count; i++) Read(i);
        else
            try { Parallel.For(0, list.Count, new ParallelOptions { MaxDegreeOfParallelism = threads }, Read); }
            catch (AggregateException e) { System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(e.InnerException); }
        var anims = new JObject();
        for (int i = 0; i < list.Count; i++)
        {
            var (pkg, _, from, role) = list[i];
            var entry = read[i];
            if (entry == null) continue;
            entry.AddFirst(new JProperty("role", role));
            entry.AddFirst(new JProperty("from", from));
            anims[pkg] = entry;
        }
        return new JObject
        {
            ["format"] = Format, ["version"] = Version, ["tool"] = "wuwa_extract",
            ["units"] = Units,
            ["animations"] = anims,
        };
    }

    public static void Write(JObject doc, string path) =>
        File.WriteAllText(path, doc.ToString(Formatting.Indented), new UTF8Encoding(false));

    // ------------------------------------------------------------------ one animation

    /// <summary>One animation package -> its entry. A montage also gets the notifies of the sequences its slots play,
    /// mapped to montage time, when those sequences' JSONs can be loaded.</summary>
    public static JObject ReadAnimation(string pkg, JArray exports, Func<string, JArray> load)
    {
        string leaf = pkg.Substring(pkg.LastIndexOf('/') + 1);
        var objs = exports.OfType<JObject>().ToList();
        var anim = objs.FirstOrDefault(o => (string)o["Name"] == leaf && IsAnimation((string)o["Type"]))
                   ?? objs.FirstOrDefault(o => IsAnimation((string)o["Type"]));
        if (anim == null) throw new InvalidDataException("no AnimSequence / AnimMontage / AnimComposite export");
        var p = anim["Properties"] as JObject ?? new JObject();
        string type = (string)anim["Type"];
        var byName = objs.Where(o => o["Name"] != null).GroupBy(o => (string)o["Name"]).ToDictionary(g => g.Key, g => g.First());

        var e = new JObject
        {
            ["package"] = pkg, ["type"] = type,
            ["length"] = p["SequenceLength"]?.DeepClone(),          // as stored (s); montages store it too
            ["numFrames"] = p["NumFrames"]?.DeepClone(),            // as stored; sequences only
            ["rateScale"] = p["RateScale"]?.DeepClone(),            // as stored; null = 1
            ["skeleton"] = Ref(p["Skeleton"]),
        };
        double? fps = FrameRate(p);
        e["frameRate"] = fps;                                       // derived, see "units"
        e["ueanim"] = new JArray(pkg + ".ueanim");

        var own = ReadNotifies(p, byName, load);
        if (type == "AnimSequence")
        {
            foreach (var n in own) { n["ueanim"] = pkg + ".ueanim"; AddFrames(n, (double?)n["time"], fps); }
            e["notifies"] = new JArray(own);
        }
        else
        {
            // AnimMontage: SlotAnimTracks; AnimComposite: one AnimationTrack. CUE4Parse writes one .ueanim per
            // segment, in slot then segment order: <AM>.ueanim for the first, <AM>_SEQ1.ueanim, ... for the others.
            var slots = new JArray();
            var segs = new List<Segment>();
            var tracks = p["SlotAnimTracks"] is JArray st ? st.OfType<JObject>().Select(t => ((string)t["SlotName"], t["AnimTrack"] as JObject)).ToList()
                       : p["AnimationTrack"] is JObject at ? new List<(string, JObject)> { (null, at) } : new();
            for (int si = 0; si < tracks.Count; si++)
            {
                var segArr = new JArray();
                var list = tracks[si].Item2?["AnimSegments"] as JArray ?? new JArray();
                for (int gi = 0; gi < list.Count; gi++)
                {
                    var g = (JObject)list[gi];
                    var s = new Segment
                    {
                        Slot = si, Index = gi, Sequence = Ref(g["AnimReference"]),
                        StartPos = D(g["StartPos"]), AnimStart = D(g["AnimStartTime"]), AnimEnd = D(g["AnimEndTime"]),
                        Rate = (double?)g["AnimPlayRate"] ?? 1.0, Loops = Math.Max(1, (int?)g["LoopingCount"] ?? 1),
                        Ueanim = pkg + (segs.Count == 0 ? "" : "_SEQ" + segs.Count) + ".ueanim",
                    };
                    var seqExports = s.Sequence != null ? load(s.Sequence) : null;
                    if (seqExports != null)
                    {
                        var sp = (seqExports.OfType<JObject>().FirstOrDefault(o => (string)o["Type"] == "AnimSequence")?["Properties"]) as JObject;
                        s.FrameRate = sp != null ? FrameRate(sp) : null;
                        s.Exports = seqExports; s.Props = sp;
                    }
                    segs.Add(s);
                    segArr.Add(new JObject
                    {
                        ["index"] = gi, ["sequence"] = s.Sequence, ["startPos"] = g["StartPos"]?.DeepClone(),
                        ["animStartTime"] = g["AnimStartTime"]?.DeepClone(), ["animEndTime"] = g["AnimEndTime"]?.DeepClone(),
                        ["playRate"] = g["AnimPlayRate"]?.DeepClone(), ["loopingCount"] = g["LoopingCount"]?.DeepClone(),
                        ["ueanim"] = s.Ueanim, ["sequenceFrameRate"] = s.FrameRate,
                        ["sequenceLoaded"] = seqExports != null,
                    });
                }
                slots.Add(new JObject { ["slot"] = tracks[si].Item1, ["segments"] = segArr });
            }
            e["ueanim"] = new JArray(segs.Select(s => s.Ueanim));
            e["frameRate"] = segs.FirstOrDefault()?.FrameRate;   // the first segment's sequence: the frames of <AM>.ueanim
            e["slots"] = slots;
            if (p["CompositeSections"] is JArray cs)
                e["sections"] = new JArray(cs.OfType<JObject>().Select(c => new JObject
                {
                    ["name"] = c["SectionName"]?.DeepClone(), ["next"] = c["NextSectionName"]?.DeepClone(),
                    ["time"] = LinkTime(c), ["slotIndex"] = c["SlotIndex"]?.DeepClone(), ["segmentIndex"] = c["SegmentIndex"]?.DeepClone(),
                }));

            // the montage's own notifies: montage time; frame via the segment that plays at that time
            foreach (var n in own)
            {
                n["source"] = "montage";
                var seg = SegmentAt(segs, (double?)n["time"], (int?)n["link"]?["slotIndex"], (int?)n["link"]?["segmentIndex"]);
                if (seg != null)
                {
                    double st2 = seg.ToSequence((double)n["time"]);
                    n["segment"] = new JObject { ["slot"] = seg.Slot, ["index"] = seg.Index };
                    n["sequenceTime"] = st2; n["ueanim"] = seg.Ueanim;
                    AddFrames(n, st2, seg.FrameRate, (double?)n["duration"] * seg.Rate);
                }
            }
            // the segments' sequences' notifies, mapped into montage time (once per loop)
            var inherited = new List<JObject>();
            foreach (var seg in segs.Where(s => s.Props != null))
            {
                var sByName = seg.Exports.OfType<JObject>().Where(o => o["Name"] != null).GroupBy(o => (string)o["Name"]).ToDictionary(g => g.Key, g => g.First());
                foreach (var n0 in ReadNotifies(seg.Props, sByName, load))
                {
                    double? t = (double?)n0["time"];
                    if (t == null || t < seg.AnimStart - 1e-6 || t > seg.AnimEnd + 1e-6) continue;   // outside the played part
                    for (int k = 0; k < seg.Loops; k++)
                    {
                        var n = (JObject)n0.DeepClone();
                        n["source"] = seg.Sequence;
                        n["segment"] = new JObject { ["slot"] = seg.Slot, ["index"] = seg.Index, ["loop"] = k };
                        n["sequenceTime"] = t;
                        n["time"] = seg.ToMontage(t.Value, k);
                        if (n0["duration"]?.Type is JTokenType.Float or JTokenType.Integer)
                        {
                            n["duration"] = (double)n0["duration"] / seg.Rate;
                            n["endTime"] = (double)n["time"] + (double)n["duration"] + D(n0["link"]?["endTriggerTimeOffset"]);
                        }
                        n["ueanim"] = seg.Ueanim;
                        AddFrames(n, t, seg.FrameRate, (double?)n0["duration"]);
                        inherited.Add(n);
                    }
                }
            }
            var all = own.Concat(inherited).OrderBy(n => (double?)n["time"] ?? 0).ToList();
            e["notifies"] = new JArray(all);
        }
        var arr = (JArray)e["notifies"];
        e["counts"] = new JObject
        {
            ["notifies"] = arr.Count,
            ["effect"] = arr.Count(n => (string)n["kind"] == "effect"),
            ["materialController"] = arr.Count(n => (string)n["kind"] == "materialController"),
            ["unsupported"] = arr.Count(n => (bool?)n["supported"] != true),
        };
        return e;
    }

    // ------------------------------------------------------------------ notifies of one asset

    /// <summary>Properties.Notifies (FAnimNotifyEvent list) -> one entry per event, times in this asset's own timeline.
    /// The notify object is found by name: "Class'Owner:Name'" in Notify / NotifyStateClass, as effect_resolver.py does.</summary>
    static List<JObject> ReadNotifies(JObject animProps, Dictionary<string, JObject> byName, Func<string, JArray> load)
    {
        var list = new List<JObject>();
        var events = animProps["Notifies"] as JArray;
        if (events == null) return list;
        for (int i = 0; i < events.Count; i++)
        {
            if (events[i] is not JObject ev) continue;
            var objRef = (ev["Notify"] as JObject) ?? (ev["NotifyStateClass"] as JObject);
            bool state = ev["NotifyStateClass"] is JObject;
            string objName = ObjectName(objRef);
            byName.TryGetValue(objName ?? "", out var obj);
            string cls = (string)obj?["Type"] ?? ClassOf(objRef);
            string kind = KindOf(cls);
            // any other notify that names a MaterialController (AnimNotifyAddMotionVertexOffset_C on movement anims)
            if (kind == "other" && obj?["Properties"]?["MaterialAssetData"] != null) kind = "materialController";
            double time = LinkTime(ev) + D(ev["TriggerTimeOffset"]);   // FAnimNotifyEvent::GetTriggerTime
            var n = new JObject
            {
                ["index"] = i, ["class"] = cls, ["notifyName"] = ev["NotifyName"]?.DeepClone(), ["name"] = objName,
                ["state"] = state, ["kind"] = kind, ["supported"] = kind is "effect" or "materialController",
                ["time"] = time,
            };
            if (state)
            {
                double dur = D(ev["Duration"]);
                n["duration"] = dur;
                n["endTime"] = time + dur + D(ev["EndTriggerTimeOffset"]);      // GetEndTriggerTime
            }
            else { n["duration"] = null; n["endTime"] = null; }
            n["trackIndex"] = ev["TrackIndex"]?.DeepClone();
            n["enabled"] = ev["bEnabled"]?.DeepClone();
            n["triggerChance"] = ev["NotifyTriggerChance"]?.DeepClone();
            n["link"] = new JObject
            {
                ["linkValue"] = ev["LinkValue"]?.DeepClone(), ["linkMethod"] = ev["LinkMethod"]?.DeepClone(),
                ["triggerTimeOffset"] = ev["TriggerTimeOffset"]?.DeepClone(), ["endTriggerTimeOffset"] = ev["EndTriggerTimeOffset"]?.DeepClone(),
                ["endLinkValue"] = ev["EndLink"]?["LinkValue"]?.DeepClone(),
                ["slotIndex"] = ev["SlotIndex"]?.DeepClone(), ["segmentIndex"] = ev["SegmentIndex"]?.DeepClone(),
                ["segmentBeginTime"] = ev["SegmentBeginTime"]?.DeepClone(), ["segmentLength"] = ev["SegmentLength"]?.DeepClone(),
                ["montageTickType"] = ev["MontageTickType"]?.DeepClone(),
            };
            var props = obj?["Properties"] as JObject;
            if (kind == "effect" && props != null) n["effect"] = Effect(props, state, load);
            if (kind == "materialController" && props != null) n["materialController"] = Ref(props["MaterialAssetData"]);
            if (props != null)
            {
                var raw = (JObject)props.DeepClone();
                raw.Remove("exportIndex");                          // Kuro's own counter, not the package export index
                n["properties"] = raw;
                var known = kind == "effect" ? EffectKeys : kind == "materialController" ? MaterialKeys : Array.Empty<string>();
                n["understood"] = new JArray(raw.Properties().Select(x => x.Name).Where(known.Contains));
            }
            else if (objRef != null) n["note"] = "notify object " + objName + " not found in the package";
            list.Add(n);
        }
        return list;
    }

    /// <summary>Placement of an AnimNotifyEffect_C / AnimNotifyStateEffect_C. Absent properties take the class
    /// defaults; for the native ones (Attached, SocketName, Location, Rotation, Scale, in KuroEffectMakerAN/ANS) these are
    /// INFERRED: across 1,168 effect notifies in the FModel export Attached is only ever stored as false, Scale never as
    /// (1,1,1), Rotation never as 0, SocketName never as None, so the defaults are true / 1 / 0 / None.</summary>
    static JObject Effect(JObject p, bool state, Func<string, JArray> load)
    {
        var defaulted = new JArray();
        T Get<T>(string key, T def) { if (p[key] == null) { defaulted.Add(key); return def; } return p[key].ToObject<T>(); }
        string socket = Get("SocketName", "None");
        bool attached = Get("Attached", true);
        bool notReal = (bool?)p["NotRealAttach"] ?? false;
        var e = new JObject
        {
            ["group"] = Ref(p["EffectDataAssetRef"]),
            ["socket"] = socket,
            ["attached"] = attached,
            // what SetupTransform does: attach to the socket only when Attached, a socket is named, and (states) not NotRealAttach
            ["attachToSocket"] = attached && socket != "None" && !(state && notReal),
            ["location"] = Vec(p["Location"], "X", "Y", "Z") ?? Def(defaulted, "Location", 0, 0, 0),
            ["rotation"] = Vec(p["Rotation"], "Pitch", "Yaw", "Roll") ?? Def(defaulted, "Rotation", 0, 0, 0),
            ["scale"] = Vec(p["Scale"], "X", "Y", "Z") ?? Def(defaulted, "Scale", 1, 1, 1),
            ["locationType"] = EnumIndex(p["LocationType"]),            // 0 socket, 1 foot ground trace, 2 TraceFrom/TraceTo trace
            ["conditional"] = p["PlayNeedTags"] is JArray tags && tags.Count > 0,   // plays only with gameplay tags
        };
        if (state)
        {
            e["playOnEnd"] = (bool?)p["PlayOnEnd"] ?? false;             // spawned at the end instead of the begin
            e["notRealAttach"] = notReal;                                // follows the socket by script, not attached
            e["attachLocationOnly"] = (bool?)p["AttachLocationOnly"] ?? false;
            e["syncTime"] = (bool?)p["SyncEventTimeToEffectTime"] ?? false; // effect time = time since the notify began
            e["fasterStop"] = (bool?)p["FasterStop"] ?? true;           // class default true (Default__AnimNotifyStateEffect_C)
        }
        else e["attachTimeLength"] = (double?)p["AttachTimeLength"] ?? 0;   // > 0: detached from the socket after that many s
        e["defaulted"] = defaulted;
        e["timing"] = Timing((string)e["group"], load);
        return e;
    }

    /// <summary>The effect asset's three-stage lifetime (EffectGroup or DataAsset: StartTime, LoopTime, EndTime), as the
    /// game's EffectLifeTime uses it: life = start + loop + end; it loops when StartTime &lt; 0 or LoopTime &gt; 0 (then it runs
    /// until stopped: a state notify's end, or the skill's end). Raw values; null = not stored (class default, not in the
    /// files: LoopTime / EndTime are never stored as 0, so their default is 0; StartTime's default is unknown).</summary>
    static JObject Timing(string asset, Func<string, JArray> load)
    {
        var a = asset != null ? load(asset) : null;
        var o = a?.OfType<JObject>().FirstOrDefault();
        if (o == null) return null;
        var p = o["Properties"] as JObject ?? new JObject();
        double? start = (double?)p["StartTime"], loop = (double?)p["LoopTime"] ?? 0, end = (double?)p["EndTime"] ?? 0;
        bool? loops = start == null ? null : start < 0 || loop > 0;
        return new JObject
        {
            ["class"] = o["Type"]?.DeepClone(),
            ["startTime"] = p["StartTime"]?.DeepClone(), ["loopTime"] = p["LoopTime"]?.DeepClone(), ["endTime"] = p["EndTime"]?.DeepClone(),
            ["continuousLoop"] = p["ContinuousLoop"]?.DeepClone(),
            ["loops"] = loops,
            ["lifetime"] = loops == false ? start + loop + end : null,   // s, for a non-looping effect
        };
    }

    // ------------------------------------------------------------------ helpers

    /// <summary>One played segment of a montage / composite track.</summary>
    sealed class Segment
    {
        public int Slot, Index, Loops; public string Sequence, Ueanim;
        public double StartPos, AnimStart, AnimEnd, Rate; public double? FrameRate;
        public JArray Exports; public JObject Props;
        double Len => (AnimEnd - AnimStart) / Rate;                   // montage seconds per loop
        public double ToMontage(double seqTime, int loop) => StartPos + loop * Len + (seqTime - AnimStart) / Rate;
        public double ToSequence(double montageTime)
        {
            double local = montageTime - StartPos;
            if (Len > 0 && local >= Len) local -= Math.Floor(local / Len) * Len;   // inside a later loop
            return AnimStart + local * Rate;
        }
        public bool Contains(double montageTime) => montageTime >= StartPos - 1e-6 && montageTime <= StartPos + Len * Loops + 1e-6;
    }

    /// <summary>The segment a montage notify lies in: the one its link names, else the first in slot 0 that contains the time.</summary>
    static Segment SegmentAt(List<Segment> segs, double? time, int? slot, int? index)
    {
        if (time == null) return null;
        var named = segs.FirstOrDefault(s => s.Slot == slot && s.Index == index && s.Contains(time.Value));
        return named ?? segs.Where(s => s.Slot == 0).FirstOrDefault(s => s.Contains(time.Value)) ?? segs.FirstOrDefault(s => s.Contains(time.Value));
    }

    /// <summary>FAnimLinkableElement::GetTime: LinkValue is absolute, relative to its segment, or a fraction of it.</summary>
    static double LinkTime(JObject ev)
    {
        double v = D(ev["LinkValue"]);
        string m = (string)ev["LinkMethod"] ?? "EAnimLinkMethod::Absolute";
        if (m.EndsWith("Relative")) return D(ev["SegmentBeginTime"]) + v;
        if (m.EndsWith("Proportional")) return D(ev["SegmentBeginTime"]) + v * D(ev["SegmentLength"]);
        return v;
    }

    /// <summary>Key spacing of the .ueanim CUE4Parse writes: NumFrames keys over SequenceLength, the first at 0, the last at
    /// SequenceLength (Hold01: 147 keys over 4.866667 s = 30 per s). (The .ueanim header stores NumFrames / SequenceLength
    /// as its rate, 30.2 for Hold01, but UEFormat keys the action by key index, so the key spacing is what counts.)</summary>
    static double? FrameRate(JObject p)
    {
        double? n = (double?)p["NumFrames"], len = (double?)p["SequenceLength"];
        return n > 1 && len > 0 ? (n - 1) / len : null;
    }

    static void AddFrames(JObject n, double? seqTime, double? fps, double? seqDuration = null)
    {
        seqDuration ??= (double?)n["duration"];
        n["frame"] = seqTime != null && fps != null ? seqTime * fps : null;
        n["endFrame"] = seqTime != null && fps != null && seqDuration != null ? (seqTime + seqDuration) * fps : null;
    }

    /// <summary>A Blueprint enum value: stored as a number, or by name ("EAnimNotifyEffectLocationType::NewEnumerator1" -> 1).
    /// A name without a trailing index is kept as the string. Absent = 0.</summary>
    static JToken EnumIndex(JToken t)
    {
        if (t == null || t.Type == JTokenType.Null) return 0;
        if (t.Type == JTokenType.Integer) return t.DeepClone();
        string s = (string)t;
        var m = System.Text.RegularExpressions.Regex.Match(s ?? "", @"(\d+)$");
        return m.Success ? int.Parse(m.Groups[1].Value) : s;
    }

    static double D(JToken t) => t == null || t.Type == JTokenType.Null ? 0 : (double)t;

    /// <summary>"AnimNotifyEffect_C'Hold01:AnimNotifyEffect_C_13'" -> "AnimNotifyEffect_C_13"</summary>
    static string ObjectName(JObject r)
    {
        string s = (string)r?["ObjectName"];
        if (s == null) return null;
        int q = s.IndexOf('\''); if (q >= 0) s = s.Substring(q + 1).TrimEnd('\'');
        int c = s.LastIndexOf(':'); return c >= 0 ? s.Substring(c + 1) : s;
    }

    static string ClassOf(JObject r)
    {
        string s = (string)r?["ObjectName"];
        int q = s?.IndexOf('\'') ?? -1;
        return q > 0 ? s.Substring(0, q) : null;
    }

    /// <summary>Soft or hard reference -> "Client/Content/Aki/..." package path, or null.</summary>
    static string Ref(JToken t)
    {
        string raw = (string)t?["ObjectPath"] ?? (string)t?["AssetPathName"];
        return raw == null ? null : Rules.Normalize(raw, out _) ?? raw;
    }

    static JArray Vec(JToken t, string a, string b, string c) =>
        t is JObject o ? new JArray((double?)o[a] ?? 0, (double?)o[b] ?? 0, (double?)o[c] ?? 0) : null;

    static JArray Def(JArray defaulted, string key, double a, double b, double c) { defaulted.Add(key); return new JArray(a, b, c); }
}
