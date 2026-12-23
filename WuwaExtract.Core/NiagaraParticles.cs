using Newtonsoft.Json.Linq;

namespace WuwaExtract.Niagara;

// Transforms file v5: the representative particle (NiagaraAgeEval.cs) repeated for every particle an emitter spawns over
// one loop. The spawn schedule comes from the system update script run frame by frame (emitter state, spawn infos); each
// particle gets its own ExecIndex / UniqueID / spawn info, the seeded hashes are computed with InstanceSeed and random(x)
// is drawn from RandomSeed. Same rules as niagara_vm.py (spawn_schedule / particles_block); NIAGARA_VM.md, "Version 5".

public static class NiagaraParticles
{
    public const int InstanceSeed = 7989;        // Engine.Emitter.InstanceSeed: UE picks one per instance; this is a sample value
    public const int RandomSeed = 20261026;      // the extractor's own draws for random(x) (UE's own draws cannot be reproduced)
    public const int DefaultCap = 64;
    /// <summary>Particles listed per emitter at most (--particle-cap; the list covers one loop, or 10 s, up to it).</summary>
    public static int Cap = DefaultCap;
    public const int EventRibbonCap = 1024;      // 5.4: an event-spawned emitter with a ribbon renderer (one ribbon per source particle)
    public const int OneShotCap = 1024;          // 5.6: an emitter spawned only by spawn / trace events (one event per source particle)
    public const int TraceMaxFrames = 300;       // 5.6: update frames a trace source is followed for its collision query (10 s)
    public const int EventPayloadTag = 3000000;  // 5.4: random draw tag of a source particle's payload at frame f: + f
    public const int MinList = 64;              // 5.8: a looping emitter is followed past its first loop until this many particles (or MaxFrames)
    public const int MaxFrames = 300;                   // 10 s at the evaluation's deltaTime when the emitter states no loop duration
    const int ExecActive = 0;                    // ENiagaraExecutionState::Active
    static readonly HashSet<string> IndexInputs = new(StringComparer.Ordinal) { "ExecIndex", "In.UniqueID", "ParticleIndex", "Engine.Emitter.TotalSpawnedParticles" };

    /// <summary>The "particlesEvaluation" object at the top of the file.</summary>
    public static JObject Document() => new()
    {
        ["schedule"] = "the system update script run frame by frame (deltaTime as in evaluation) from the system spawn " +
                       "script's values, User.* defaults and systemValues: each frame the emitter's spawn infos (Count, " +
                       "InterpStartDt, IntervalDt) give one batch each, spawned only while <Emitter>.ExecutionState is Active; " +
                       "over one loop (<Emitter>.CurrentLoopDuration), or 10 s when there is none, up to the cap",
        ["particle"] = "ExecIndex = index in its batch, TotalSpawnedParticles = particles spawned before the batch, UniqueID = " +
                       "their sum, <Emitter>.InterpSpawnStartDt / SpawnInterval = the batch's spawn info, Engine.ExecutionCount " +
                       "= the batch size, <Emitter>.* = the emitter values of the spawn frame; spawnTime = frame start + " +
                       "InterpStartDt + IntervalDt * ExecIndex",
        ["random"] = "seeded hash randoms computed from UniqueID / ExecIndex and instanceSeed (exact for that seed); random(x) " +
                     "drawn uniformly in [0, x) from randomSeed, one draw per instruction, particle and age (not UE's draws)",
        ["values"] = "as evaluation: spawn = spawn script, values = the update script once at each normalized age of this " +
                     "particle's lifetime; only the attributes whose representative value is not constant",
        ["spread"] = "per renderer attribute: exact (seeded hash or spawn index / time only), drawn (random(x) only), mixed " +
                     "(both), none (the same for every particle)",
        ["events"] = "v5.3: an emitter spawned by another emitter's events (spawn rows of mode 'event'): its batches are the " +
                     "source particles' deaths (assumedValues 'event spawns'); count.event = their particles",
        ["engineTime"] = "v5.2: Engine.Time = the system age: the spawn script at spawnTime, the update at spawnTime + the " +
                         "particle's age after the frame",
        ["tickCount"] = "v5.1: Engine.System+20 (the system's TickCount by the 4.26 FNiagaraSystemParameters order; some seeded " +
                        "hashes read it) = the frame of the particle's spawn batch, counted from 0",
    };

    /// <summary>The extractor's own uniform [0, 1) for one random instruction (pc) of one particle (uid); tag 0 = spawn
    /// script, 1 + age index = update script. Same integer hash as niagara_vm.py draw_unit.</summary>
    public static double DrawUnit(int seed, int tag, int pc, int uid)
    {
        unchecked
        {
            uint h = (uint)seed;
            foreach (int v in new[] { tag, pc, uid })
            {
                h = (h ^ (uint)v) * 0x9E3779B1u;
                h ^= h >> 15;
            }
            h *= 0x85EBCA6Bu; h ^= h >> 13;
            h *= 0xC2B2AE35u; h ^= h >> 16;
            return (h >> 8) / 16777216.0;
        }
    }

    /// <summary>acc += "hash" / "drawn" / "index" for what makes e differ between particles; In.X of the update script
    /// follows the spawn script's X.</summary>
    static void SpreadFlags(Expr e, Outputs spawnOuts, HashSet<Expr> seen, HashSet<string> acc)
    {
        if (e == null || !seen.Add(e)) return;
        if (e.Op == "v")
        {
            string n = e.Name.Replace("PREV_", "");
            if (IndexInputs.Contains(n) || n.EndsWith(".InterpSpawnStartDt", StringComparison.Ordinal) || n.EndsWith(".SpawnInterval", StringComparison.Ordinal))
                acc.Add("index");
            else if (n.StartsWith("In.", StringComparison.Ordinal))
                foreach (var kd in new[] { "f:", "i:" })
                {
                    var s = spawnOuts.Get(kd + n.Substring(3));
                    if (s != null) SpreadFlags(s, spawnOuts, seen, acc);
                }
            return;
        }
        if (AgeEval.IsHashFloat(e)) acc.Add("hash");
        else if (e.Op is "random" or "randomi") acc.Add("drawn");
        foreach (var a in e.Args) SpreadFlags(a, spawnOuts, seen, acc);
    }

    static string SpreadWord(HashSet<string> flags)
    {
        bool drawn = flags.Contains("drawn"), exact = flags.Contains("hash") || flags.Contains("index");
        return drawn && exact ? "mixed" : drawn ? "drawn" : exact ? "exact" : "none";
    }

    /// <summary>System spawn / update outputs with In.User.* = the defaults, and the curves they use.</summary>
    public static (Outputs spawn, Outputs update, Dictionary<string, JObject> curves) SystemScripts(JArray exports, JToken scd, Dictionary<string, EnvValue> env)
    {
        var inputs = env.Where(p => p.Key.StartsWith("User.")).ToDictionary(p => "In." + p.Key, p => p.Value);
        var res = new List<Outputs>(); var curves = new Dictionary<string, JObject>();
        foreach (var (usage, key) in new[] { ("SystemSpawnScript", "SpawnInstanceParamsDataSetCompiledData"), ("SystemUpdateScript", "UpdateInstanceParamsDataSetCompiledData") })
        {
            var outs = new Outputs();
            foreach (var e in exports.OfType<JObject>())
            {
                if ((string)e["Type"] != "NiagaraScript" || !((string)e["Properties"]?["Usage"] ?? "").EndsWith(usage)) continue;
                (List<string>, List<string>)? ds1;
                try { ds1 = NiagaraTypes.DatasetLayout(scd?[key]?["Variables"] as JArray ?? new JArray()); }
                catch (KeyNotFoundException) { ds1 = null; }
                var sc = new Script(e, exports, ds1);
                var o = sc.Run(inputs);
                foreach (var k in o.Order) outs.Set(k, o.Get(k));
                foreach (var (cl, cd) in sc.CurvesUsed) curves[cl] = cd;
            }
            res.Add(outs);
        }
        return (res[0], res[1], curves);
    }

    /// <summary>Spawn infos the system scripts write for emitter name: (prefix "&lt;Emitter&gt;.&lt;Module&gt;...", mode), in output order.</summary>
    internal static List<(string prefix, string mode)> SpawnGroups(string name, Outputs outs)
    {
        var groups = new List<(string prefix, string mode)>();
        foreach (var key in outs.Order)
        {
            string attr = key.Substring(2);
            if (!(attr.StartsWith(name + ".") && (attr.EndsWith(".Count") || attr.EndsWith(".IntervalDt")) && attr.Contains("Spawn"))) continue;
            string prefix = attr.Substring(0, attr.LastIndexOf('.'));
            if (groups.Any(g => g.prefix == prefix)) continue;
            string module = prefix.Substring(name.Length + 1).Split('.')[0];
            groups.Add((prefix, module.Contains("Burst") ? "burst" : module.Contains("Rate") ? "rate" : module.Contains("PerUnit") ? "perUnit" : "other"));
        }
        return groups;
    }

    public class Batch
    {
        public double Time; public int Frame; public string Prefix, Mode; public int Count, Total;
        public double InterpStartDt, IntervalDt;
        public List<(string name, EnvValue v)> Emitter;
        /// <summary>5.4, event batches: the handler and per event its source particle (SpawnNumber particles each).</summary>
        public EventHandler Handler; public List<EventSource> Sources;
    }

    /// <summary>5.4: the source particle of one event: emitter, uniqueId, spawn / death time, event kind.</summary>
    public record EventSource(string Emitter, int Uid, double T0, double T1, string Kind);

    public class Schedule
    {
        public List<Batch> Batches; public string Error;
        public double? Horizon; public int Frames; public bool Truncated; public int Cap = NiagaraParticles.Cap;
        /// <summary>v5.3: per frame (from 0, while the emitter is scheduled) its ExecutionState and &lt;Emitter&gt;.* values.</summary>
        public List<(EnvValue es, List<(string name, EnvValue v)> values)> PerFrame = new();
    }

    class EmState
    {
        public List<(string prefix, string mode)> Groups; public List<Batch> Batches = new();
        public int Total, Frames; public double? Horizon; public bool Truncated, Done, Active = true; public string Error;
        public List<(EnvValue es, List<(string name, EnvValue v)> values)> PerFrame = new();
    }

    public const string EventNote = "event spawns: a SpawnedParticles event handler spawns SpawnNumber particles per event of its source emitter " +
                                    "(at most MaxEventsPerFrame events a frame) while this emitter is active; a death event (ID containing " +
                                    "\"Death\") at the source particle's spawn time + lifetime, on the frame that ends at or after it (deaths " +
                                    "before the lifetime are not simulated); a location event (ID containing \"Location\") on every frame the " +
                                    "source particle lives, from its spawn to its death (one event per particle and frame); other events " +
                                    "(collision ...) are not simulated; the spawned particles start with InterpSpawnStartDt 0, SpawnInterval 0; " +
                                    "v5.4: their event script runs after the spawn script with the source particle's payload at the event " +
                                    "frame (the values its scripts write to the event dataset: GenerateLocationEvent writes Position, Velocity, " +
                                    "Acceleration, RibbonID, NormalizedAge, a random float), ExecIndex = the index among the particles of that " +
                                    "event; each such particle names its source (particles.list[].source)";

    public const string CustomEventNote = "custom events (5.6): an event whose ID names neither Death nor Location is classified from its source " +
        "emitter's scripts (the write condition of the event dataset, ds1). 'spawn': the spawn script always writes it and the particle is not " +
        "kept or its update script writes no event: one event per source particle on its spawn frame, payload = its spawn-script values. " +
        "'trace': the update script writes it when an asynchronous collision query (PerformCollisionQueryAsyncCPU) returns CollisionValid: the " +
        "query is sent on the first update frame (In.Age = the spawn Age + (k - 1) * DeltaTime on update frame k) whose SkipTrace input folds " +
        "false with no query pending (the PreviousFrameQueryID input = -1), and read on the next frame, when the event is written. No scene " +
        "geometry is read: the trace hits flat ground at the owner's height (z 0 in owner space, the effect origin), at the point where the " +
        "trace segment crosses it, normal +Z; a segment that does not cross it gives no event. Other custom events are not simulated. Events of " +
        "both kinds are one per source particle, so an emitter spawned only by them is capped at OneShotCap particles instead of Cap. The " +
        "generator's MaxEventsPerFrame is not applied (the handler's is)";

    /// <summary>"death" / "location" by the event's ID (the Generate Death / Location Event modules' default names), else null.</summary>
    public static string EventKind(string ev)
    {
        string e = (ev ?? "").ToLowerInvariant();
        return e.Contains("death") ? "death" : e.Contains("location") ? "location" : null;
    }

    /// <summary>v5: env values of particle j of spawn batch b (indices, seeds, spawn info, the emitter values of its frame).</summary>
    public static Dictionary<string, EnvValue> ParticleEnv(string name, Batch b, int j)
    {
        int uid = b.Total + j;
        var part = new Dictionary<string, EnvValue>
        {
            ["ExecIndex"] = new(j, true), ["Engine.Emitter.TotalSpawnedParticles"] = new(b.Total, true), ["In.UniqueID"] = new(uid, true),
            ["ParticleIndex"] = new(uid, true), ["Engine.Emitter.InstanceSeed?"] = new(InstanceSeed, true),
            [$"{name}.InterpSpawnStartDt"] = new(b.InterpStartDt, false), ["Emitter.InterpSpawnStartDt"] = new(b.InterpStartDt, false),
            [$"{name}.SpawnInterval"] = new(b.IntervalDt, false), ["Emitter.SpawnInterval"] = new(b.IntervalDt, false),
            ["Engine.ExecutionCount"] = new(b.Count, true), [AgeEval.TickCount] = new(b.Frame, true),
            [AgeEval.EngineTime] = new(Bits.F32(Bits.OfFloat(b.Time + b.InterpStartDt + b.IntervalDt * j)), false),
        };
        var ea = new EnvValue(Bits.F32(Bits.OfFloat(b.Time + AgeEval.DeltaTime)), false);   // 5.5: the emitter's age on the spawn frame (as <Emitter>.Age, after the step)
        foreach (var n in AgeEval.EmitterAgeInputs) part[n] = ea;
        foreach (var (a, v) in b.Emitter) part[a] = v;
        return part;
    }

    public class EventHandler
    {
        public string Source, Event; public long Count, MinCount, MaxPerFrame; public bool RandomCount;
        public List<double> Times; public string Note;
        /// <summary>5.6: the simulated kind (death, location, spawn, trace), null when not simulated.</summary>
        public string Kind;
    }

    /// <summary>The emitter's SpawnedParticles event handlers; ids: handle id (upper case) -> emitter name.</summary>
    public static List<EventHandler> EventHandlers(JObject emitterProps, Dictionary<string, string> ids)
    {
        var list = new List<EventHandler>();
        foreach (var h in (emitterProps?["EventHandlerScriptProps"] as JArray ?? new JArray()).OfType<JObject>())
        {
            if (!((string)h["ExecutionMode"] ?? "").Contains("SpawnedParticles")) continue;
            list.Add(new EventHandler
            {
                Source = ids.GetValueOrDefault(((string)h["SourceEmitterID"] ?? "").ToUpperInvariant()), Event = (string)h["SourceEventName"],
                Count = (long?)h["SpawnNumber"] ?? 0, RandomCount = (bool?)h["bRandomSpawnNumber"] ?? false,
                MinCount = (long?)h["MinSpawnNumber"] ?? 0, MaxPerFrame = (long?)h["MaxEventsPerFrame"] ?? 0,
            });
        }
        return list;
    }

    /// <summary>v5: the spawn batches of an event-spawned emitter (EventNote) in the SpawnSchedule form; fills each handler's
    /// Times / Note. livesOf(source) -> (spawn time, death time) per particle sorted by death, or null with a reason;
    /// generates(source, event).</summary>
    public static Schedule EventBatches(string name, List<EventHandler> handlers, Dictionary<string, Schedule> schedules,
                                        Func<string, (List<(double t0, double t1, int uid)> lives, string reason)> livesOf, Func<string, string, bool> generates,
                                        Func<double, double> shortF32, int cap = -1,
                                        Func<string, string, (string kind, List<(int f, int uid, double t0, double t1)> hits, string reason)> custom = null)
    {   // 5.6: custom(source, event) classifies an event whose ID names neither Death nor Location (CustomEventNote)
        if (cap < 0) cap = Cap;
        var own = schedules.GetValueOrDefault(name);
        if (own == null || own.Error != null)
        {
            string reason = own?.Error ?? "no schedule";
            foreach (var h in handlers) h.Note = $"this emitter's schedule: {reason}";
            return new Schedule { Error = reason };
        }
        var events = new List<(int frame, int count, EventHandler h, List<(string, EnvValue)> values, List<EventSource> sources)>();
        foreach (var h in handlers)
        {
            if (h.Source == null) { h.Note = "source emitter not found among the handles"; continue; }
            if (!generates(h.Source, h.Event)) { h.Note = $"the source emitter generates no {h.Event} event"; continue; }
            string kind = EventKind(h.Event);
            List<(int f, int uid, double t0, double t1)> traceHits = null;
            if (kind == null && custom != null)
            {
                var (ck, ch, cr) = custom(h.Source, h.Event);
                if (ck == null) { h.Note = $"event {h.Event} not simulated ({cr ?? "death, location, spawn and trace events only"})"; continue; }
                kind = ck; traceHits = ch;
                if (kind == "trace" && traceHits == null) { h.Note = cr; continue; }
            }
            if (kind == null) { h.Note = $"event {h.Event} not simulated (death and location events only)"; continue; }
            h.Kind = kind;
            var (lives, reason) = kind == "trace" ? (new List<(double, double, int)>(), null) : livesOf(h.Source);
            if (lives == null) { h.Note = reason; continue; }
            var frames = new List<(int f, List<(int uid, double t0, double t1)> src)>();
            if (kind == "spawn")        // 5.6: one event per source particle on its spawn frame
                foreach (var (t0, t1, uid) in lives.OrderBy(x => x.t0).ThenBy(x => x.uid))
                {
                    int f = (int)Math.Floor(t0 / AgeEval.DeltaTime + 1e-6);
                    int i = frames.FindIndex(x => x.f == f);
                    if (i >= 0) frames[i].src.Add((uid, t0, t1));
                    else frames.Add((f, new List<(int, double, double)> { (uid, t0, t1) }));
                }
            else if (kind == "trace")   // 5.6: one event per source particle on the frame its collision query is read
            {
                var hf = new SortedDictionary<int, List<(int, double, double)>>();
                foreach (var (f, uid, t0, t1) in traceHits.OrderBy(x => x.f).ThenBy(x => x.uid))
                {
                    if (!hf.TryGetValue(f, out var l)) hf[f] = l = new List<(int, double, double)>();
                    l.Add((uid, t0, t1));
                }
                foreach (var (f, l) in hf) frames.Add((f, l));
            }
            else if (kind == "death")
                foreach (var (t0, t, uid) in lives)
                {
                    int f = (int)Math.Ceiling(t / AgeEval.DeltaTime - 1e-6);
                    int i = frames.FindIndex(x => x.f == f);
                    if (i >= 0) frames[i].src.Add((uid, t0, t));
                    else frames.Add((f, new List<(int, double, double)> { (uid, t0, t) }));
                }
            else
            {   // location: every frame k with spawn <= k * dt < death, sources by uniqueId
                var hits = new SortedDictionary<int, List<(int, double, double)>>();
                foreach (var (t0, t1, uid) in lives.OrderBy(x => x.uid))
                    for (int f = (int)Math.Ceiling(t0 / AgeEval.DeltaTime - 1e-6); f < (int)Math.Ceiling(t1 / AgeEval.DeltaTime - 1e-6); f++)
                    {
                        if (!hits.TryGetValue(f, out var l)) hits[f] = l = new List<(int, double, double)>();
                        l.Add((uid, t0, t1));
                    }
                foreach (var (f, l) in hits) frames.Add((f, l));
            }
            h.Times = new List<double>();
            foreach (var (f, src) in frames)
            {
                long k = h.MaxPerFrame == 0 ? src.Count : Math.Min(src.Count, h.MaxPerFrame);
                if (f < own.PerFrame.Count && own.PerFrame[f].es.Value == ExecActive && h.Count > 0)
                {
                    events.Add((f, (int)(k * h.Count), h, own.PerFrame[f].values,
                                src.Take((int)k).Select(x => new EventSource(h.Source, x.uid, x.t0, x.t1, kind)).ToList()));
                    h.Times.Add(shortF32(Bits.F32(Bits.OfFloat(f * AgeEval.DeltaTime))));
                }
            }
            if (h.Times.Count == 0) h.Note = "no event falls on this emitter's active frames";
        }
        // 5.6: handlers whose events are one-shot per source particle (spawn / trace) are bounded by the source: a higher cap
        var sim = handlers.Where(h => h.Kind != null).ToList();
        if (sim.Count > 0 && sim.All(h => h.Kind is "spawn" or "trace")) cap = Math.Max(cap, OneShotCap);
        // the emitter's own spawn batches (a spawn module beside the handler) and the event batches, by frame (own first in
        // a frame), with the totals and the cap applied again
        var merged = own.Batches.Select((b, i) => (frame: b.Frame, src: 0, i, b)).ToList();
        merged.AddRange(events.Select((e, i) => (frame: e.frame, src: 1, i, b: new Batch
        {
            Time = e.frame * AgeEval.DeltaTime, Frame = e.frame, Prefix = $"{name}.EventHandler.{e.h.Event}", Mode = "event", Count = e.count,
            InterpStartDt = 0.0, IntervalDt = 0.0, Total = 0, Emitter = e.values, Handler = e.h, Sources = e.sources,
        })));
        var batches = new List<Batch>();
        int total = 0; bool truncated = own.Truncated;
        foreach (var (_, _, _, b) in merged.OrderBy(e => e.frame).ThenBy(e => e.src).ThenBy(e => e.i))
        {
            int k = Math.Min(b.Count, cap - total);
            if (k < b.Count) truncated = true;
            if (k <= 0) continue;
            batches.Add(new Batch
            {
                Time = b.Time, Frame = b.Frame, Prefix = b.Prefix, Mode = b.Mode, Count = k,
                InterpStartDt = b.InterpStartDt, IntervalDt = b.IntervalDt, Total = total, Emitter = b.Emitter,
                Handler = b.Handler, Sources = b.Sources,
            });
            total += k;
        }
        return new Schedule { Batches = batches, Horizon = own.Horizon, Frames = own.Frames, Truncated = truncated, Cap = cap };
    }

    static EnvValue? Val(JToken n, char kind) =>
        n == null || n.Type == JTokenType.Null ? null : kind == 'i' ? new EnvValue((long)n, true) : new EnvValue((double)n, false);

    /// <summary>The system update script run frame by frame for all emitters together (Document "schedule").</summary>
    public static Dictionary<string, Schedule> SpawnSchedule(List<string> names, (Outputs spawn, Outputs update, Dictionary<string, JObject> curves) sys,
                                                             Dictionary<string, EnvValue?> sysAll, Func<Expr, char, JToken> number)
    {
        var state = new Dictionary<string, EnvValue>();
        var empty = new Dictionary<string, EnvValue>();
        foreach (var k in sys.spawn.Order)
            if (Val(number(Folder.Substitute(sys.spawn.Get(k), empty), k[0]), k[0]) is { } v) state[k.Substring(2)] = v;
        var ups = sys.update.Order.Select(k => (k, e: sys.update.Get(k))).ToList();
        var baseEnv = new Dictionary<string, EnvValue>();
        foreach (var (k, v) in sysAll) if (v.HasValue) baseEnv["In." + k] = v.Value;
        baseEnv["Engine.DeltaTime"] = new EnvValue(AgeEval.DeltaTime, false);
        baseEnv["Engine.InverseDeltaTime"] = new EnvValue(1.0 / AgeEval.DeltaTime, false);
        baseEnv["In.Engine.Owner.ExecutionState"] = new EnvValue(ExecActive, true);
        foreach (char c in "xyz")              // 5.4: the owner does not move (OwnerNote): spawn per unit spawns nothing
            baseEnv[$"In.Engine.Owner.Velocity.{c}"] = new EnvValue(0.0, false);
        var em = new Dictionary<string, EmState>(); var order = new List<string>();
        foreach (var n in names)
        {
            if (!em.ContainsKey(n)) order.Add(n);
            em[n] = new EmState { Groups = SpawnGroups(n, sys.update) };
        }
        foreach (var n in names) baseEnv[$"In.Engine.{n}.SpawnCountScale"] = new EnvValue(1.0, false);
        for (int frame = 0; frame < MaxFrames; frame++)
        {
            double t0 = frame * AgeEval.DeltaTime;
            foreach (var m in em.Values)
                if (!m.Done && m.Horizon is { } h && t0 >= h - 1e-6 && (m.Total >= Math.Min(MinList, Cap) || !m.Active)) m.Done = true;   // 5.8: more loops while active and short
            if (em.Values.All(m => m.Done)) break;
            var env = new Dictionary<string, EnvValue>(baseEnv);
            foreach (var (a, v) in state) env["In." + a] = v;
            env["In.Engine.System.Age"] = new EnvValue(t0, false);
            foreach (var n in order) env[$"In.Engine.{n}.NumParticles"] = new EnvValue(em[n].Total, true);   // spawned so far: deaths are not simulated
            var memo = new Dictionary<Expr, Expr>(ReferenceEqualityComparer.Instance); var rec = new AgeEval.Record();
            var newOrder = new List<string>(); var newV = new Dictionary<string, EnvValue?>(); var left = new Dictionary<string, Expr>();
            foreach (var (k, e) in ups)
            {
                var r = AgeEval.Evaluate(e, env, sys.curves, rec, memo);
                string a = k.Substring(2);
                if (!newV.ContainsKey(a)) newOrder.Add(a);
                newV[a] = Val(number(r, k[0]), k[0]);
                if (newV[a] == null) left[a] = r;
            }
            foreach (var n in order)
            {
                var m = em[n];
                if (m.Done) continue;
                m.Frames = frame + 1;
                string pre = n + ".";
                if (m.Horizon == null && newV.GetValueOrDefault(pre + "CurrentLoopDuration") is { } loop && loop.Value > 0) m.Horizon = loop.Value;
                EnvValue? es = newV.TryGetValue(pre + "ExecutionState", out var esv) ? esv : new EnvValue(ExecActive, true);
                if (es == null)
                {
                    var ins = left.TryGetValue(pre + "ExecutionState", out var le) ? Folder.Inputs(le).ToList() : new List<string>();
                    m.Error = $"ExecutionState does not fold (frame {frame}): {(ins.Count > 0 ? string.Join(", ", ins) : "non-finite")}";
                    m.Done = true;
                    continue;
                }
                m.Active = es.Value.Value == ExecActive;
                m.PerFrame.Add((es.Value, newOrder.Where(a => a.StartsWith(pre, StringComparison.Ordinal) && newV[a] != null).Select(a => (a, newV[a].Value)).ToList()));
                if (es.Value.Value != ExecActive) continue;
                foreach (var (prefix, mode) in m.Groups)
                {
                    EnvValue? cnt = newV.GetValueOrDefault(prefix + ".Count");
                    EnvValue? st = newV.TryGetValue(prefix + ".InterpStartDt", out var stv) ? stv : new EnvValue(0.0, false);
                    EnvValue? iv = newV.TryGetValue(prefix + ".IntervalDt", out var ivv) ? ivv : new EnvValue(0.0, false);
                    if (cnt is { } cz && cz.Value <= 0) continue;   // 5.4: nothing spawned, whatever the interval (1 / speed of a still owner)
                    if (cnt == null || st == null || iv == null)
                    {
                        var ins = new SortedSet<string>(StringComparer.Ordinal);
                        foreach (var f in new[] { ".Count", ".InterpStartDt", ".IntervalDt" })
                            if (left.TryGetValue(prefix + f, out var lx)) ins.UnionWith(Folder.Inputs(lx));
                        m.Error = $"{prefix} does not fold (frame {frame}): {(ins.Count > 0 ? string.Join(", ", ins) : "non-finite")}";
                        m.Done = true;
                        break;
                    }
                    int c = (int)cnt.Value.Value;
                    if (c <= 0) continue;
                    int k = Math.Min(c, Cap - m.Total);
                    if (k < c) m.Truncated = true;
                    if (k > 0)
                    {
                        m.Batches.Add(new Batch
                        {
                            Time = t0, Frame = frame, Prefix = prefix, Mode = mode, Count = k, InterpStartDt = st.Value.Value, IntervalDt = iv.Value.Value,
                            Total = m.Total, Emitter = newOrder.Where(a => a.StartsWith(pre, StringComparison.Ordinal) && newV[a] != null).Select(a => (a, newV[a].Value)).ToList(),
                        });
                        m.Total += k;
                    }
                }
                if (m.Truncated) m.Done = true;
            }
            foreach (var a in newOrder)
            {
                if (newV[a] is { } v) state[a] = v;
                else state.Remove(a);
            }
        }
        var result = new Dictionary<string, Schedule>();
        foreach (var n in order)
        {
            var m = em[n];
            result[n] = m.Error != null ? new Schedule { Error = m.Error }
                                        : new Schedule { Batches = m.Batches, Horizon = m.Horizon, Frames = m.Frames, Truncated = m.Truncated, PerFrame = m.PerFrame };
        }
        return result;
    }

    /// <summary>v5 "particles" of one emitter. reg: (renderer export, key, attribute object) whose atAge the representative
    /// evaluation wrote. Null when the emitter spawns at most one particle; {"error"} when the schedule does not fold.</summary>
    public static JToken Block(string name, Schedule schedule, Dictionary<string, EnvValue> baseEnv, Outputs spawnOuts, Outputs updateOuts,
                               Dictionary<string, JObject> spawnCurves, Dictionary<string, JObject> updateCurves,
                               List<(int ri, string key, JObject obj)> reg, Func<string, (string name, char kind)[]> compsOf,
                               Func<Expr, char, JToken> number, Func<double, double> shortF32,
                               int tableN = 0, List<(int uid, JToken lifetime, JToken spawnTime, JObject values)> tableOut = null,
                               Func<Batch, int, Outputs, (Outputs so, JObject source)> eventHook = null)
    {   // tables: with tableN > 0, tableOut gets one (uniqueId, lifetime, spawnTime, {renderer: {key: base64}}) per particle
        if (reg.Count == 0 || schedule == null) return JValue.CreateNull();
        if (schedule.Error != null) return new JObject { ["error"] = schedule.Error };
        int n = schedule.Batches.Sum(b => b.Count);
        if (n == 0) return JValue.CreateNull();   // 5.8: a single particle is listed too
        var keys = new List<(int ri, string key, char kind, string[] ks)>();
        foreach (var (ri, key, obj) in reg)
        {
            var cs = compsOf((string)obj["attribute"]);
            char kind = cs.Select(c => c.kind).Distinct().Count() == 1 ? cs[0].kind : 'f';
            keys.Add((ri, key, kind, cs.Select(c => $"{kind}:{(string)obj["attribute"]}{(c.name != "" ? "." + c.name : "")}").ToArray()));
        }
        var spread = new JObject();
        foreach (var (ri, key, _, ks) in keys)
        {
            var fl = new HashSet<string>();
            foreach (var k in ks)
            {
                var seen = new HashSet<Expr>(ReferenceEqualityComparer.Instance);
                SpreadFlags(spawnOuts.Get(k), spawnOuts, seen, fl);
                SpreadFlags(updateOuts.Get(k), spawnOuts, seen, fl);
            }
            if (spread[ri.ToString()] is not JObject r) spread[ri.ToString()] = r = new JObject();
            r[key] = SpreadWord(fl);
        }
        var ltFl = new HashSet<string>();
        SpreadFlags(spawnOuts.Get("f:Lifetime"), spawnOuts, new HashSet<Expr>(ReferenceEqualityComparer.Instance), ltFl);
        var list = new JArray();
        var shared = AgeEval.Env(name, baseEnv);
        var allKeys = keys.SelectMany(k => k.ks).Distinct(StringComparer.Ordinal).ToArray();   // evaluated together: they share most of their maths
        foreach (var b in schedule.Batches)
            for (int j = 0; j < b.Count; j++)
            {
                int uid = b.Total + j;
                var part = ParticleEnv(name, b, j);
                int u = uid;
                var so = spawnOuts; JObject source = null;
                if (eventHook != null && b.Mode == "event") (so, source) = eventHook(b, j, spawnOuts);   // 5.4: event script + the source's payload
                var ev = new AgeEvaluator(name, baseEnv, so, updateOuts, spawnCurves, updateCurves, number, shortF32, part,
                                          (tag, pc) => DrawUnit(RandomSeed, tag, pc, u), shared);
                var ages = ev.AtAges(allKeys);
                var rend = new JObject();
                foreach (var (ri, key, kind, ks) in keys)
                {
                    var spawn = ks.Select(ev.Spawn).ToArray();
                    var values = new JArray();
                    for (int i = 0; i < AgeEval.NormalizedAges.Length; i++) values.Add(new JArray(ks.Select(k => number(ages[k][i], kind))));
                    if (rend[ri.ToString()] is not JObject r) rend[ri.ToString()] = r = new JObject();
                    r[key] = new JObject { ["spawn"] = new JArray(spawn.Select(e => number(e, kind))), ["values"] = values };
                }
                JToken spawnTime = shortF32(Bits.F32(Bits.OfFloat(b.Time + b.InterpStartDt + b.IntervalDt * j)));
                JToken life = ev.LifetimeFrom == "spawn" ? shortF32(Bits.F32(Bits.OfFloat(ev.Lifetime))) : JValue.CreateNull();
                var recP = new JObject
                {
                    ["uniqueId"] = uid, ["execIndex"] = j, ["batch"] = b.Prefix.Substring(name.Length + 1),
                    ["spawnTime"] = spawnTime, ["lifetime"] = life, ["renderers"] = rend,
                };
                if (source != null) recP["source"] = source;
                list.Add(recP);
                if (tableN > 0 && tableOut != null)
                {
                    var tv = new JObject();
                    var dense = ev.AtDenseAges(allKeys, tableN);
                    foreach (var (ri, key, kind, ks) in keys)
                    {
                        if (tv[ri.ToString()] is not JObject tr) tv[ri.ToString()] = tr = new JObject();
                        tr[key] = ev.Table(dense, ks, kind);
                    }
                    tableOut.Add((uid, life.DeepClone(), spawnTime.DeepClone(), tv));
                }
            }
        int burst = schedule.Batches.Where(b => b.Mode == "burst").Sum(b => b.Count);
        int evt = schedule.Batches.Where(b => b.Mode == "event").Sum(b => b.Count);
        var count = new JObject { ["burst"] = burst, ["rate"] = n - burst - evt };
        if (evt > 0) count["event"] = evt;      // v5.3: spawned by another emitter's events
        count["cap"] = schedule.Cap; count["truncated"] = schedule.Truncated;
        return new JObject
        {
            ["instanceSeed"] = InstanceSeed, ["randomSeed"] = RandomSeed,
            ["count"] = count,
            ["horizon"] = schedule.Horizon is { } h ? shortF32(Bits.F32(Bits.OfFloat(h))) : JValue.CreateNull(),
            ["frames"] = schedule.Frames,
            ["loops"] = schedule.Horizon is { } lh && lh > 0 ? Math.Max(1, (int)Math.Ceiling((schedule.Frames - 1) * AgeEval.DeltaTime / lh - 1e-6)) : 1,   // 5.8
            ["lifetimeSpread"] = SpreadWord(ltFl), ["spread"] = spread, ["list"] = list,
        };
    }

    // ------------------------------------------------------------------------------------------------ 5.4 (niagara_vm.py)

    /// <summary>e with the named inputs in repl replaced by those expressions, folded again (niagara_vm.py compose).</summary>
    public static Expr Compose(Expr e, Dictionary<string, Expr> repl, Dictionary<Expr, Expr> memo = null)
    {
        memo ??= new Dictionary<Expr, Expr>(ReferenceEqualityComparer.Instance);
        if (memo.TryGetValue(e, out var done)) return done;
        Expr r;
        if (e.Op == "v") r = repl.TryGetValue(e.Name.Replace("PREV_", ""), out var x) ? x : e;
        else if (e.Op is "c" or "call" or "out" or "random" or "randomi") r = e;   // random(x): kept with its instruction (its draw)
        else r = Folder.Fold(e.Op, e.Args.Select(a => Compose(a, repl, memo)).ToArray(), e.Scope);
        memo[e] = r;
        return r;
    }

    /// <summary>The spawn outputs of an event-spawned particle: the event script's outputs with In.&lt;attr&gt; = the spawn
    /// script's value, In.ds1.* = the payload (constants or symbolic), ExecIndex = the index within its event.</summary>
    public static Outputs EventSpawnOuts(Outputs spawnOuts, Outputs eventOuts, List<(string key, double? v)> payload, int execIndex)
    {
        var repl = new Dictionary<string, Expr>(StringComparer.Ordinal) { ["ExecIndex"] = Expr.C(execIndex, 'i') };
        foreach (var k in spawnOuts.Order) repl["In." + k.Substring(2)] = spawnOuts.Get(k);
        foreach (var (k, v) in payload) repl["In." + k.Substring(2)] = v is { } d ? Expr.C(d, k[0]) : Expr.Var("In." + k.Substring(2), k[0]);
        var outs = new Outputs();
        foreach (var k in spawnOuts.Order) outs.Set(k, spawnOuts.Get(k));
        var memo = new Dictionary<Expr, Expr>(ReferenceEqualityComparer.Instance);
        foreach (var k in eventOuts.Order) outs.Set(k, Compose(eventOuts.Get(k), repl, memo));
        return outs;
    }

    static List<Expr> MulFactors(Expr e) => e.Op == "mul" ? MulFactors(e.Args[0]).Concat(MulFactors(e.Args[1])).ToList() : new List<Expr> { e };

    static List<Expr> Find(Expr e, Func<Expr, bool> pred, HashSet<Expr> seen = null)
    {
        seen ??= new HashSet<Expr>(ReferenceEqualityComparer.Instance);
        var r = new List<Expr>();
        if (e == null || !seen.Add(e)) return r;
        if (pred(e)) r.Add(e);
        foreach (var a in e.Args) r.AddRange(Find(a, pred, seen));
        return r;
    }

    static readonly HashSet<string> OwnerSpeedInputs = new(StringComparer.Ordinal) { "In.Engine.Owner.Velocity.x", "In.Engine.Owner.Velocity.y", "In.Engine.Owner.Velocity.z" };
    static readonly Dictionary<string, string> CmpNames = new() { ["cmplt"] = "lt", ["cmple"] = "le", ["cmpgt"] = "gt", ["cmpge"] = "ge" };
    public const string PerUnitNote = "spawn per unit (5.4): one particle per spacing units the owner travels (owner speed * DeltaTime + the " +
                                      "remainder carried from frame to frame, floored), the settings read from the folded Count of the system " +
                                      "update script; speedChecks = comparisons of the owner speed (cm/s) with a constant that gate the spawn " +
                                      "(SpawnPerUnit: gt = MaxMovementThreshold, no particles above it; lt = MovementTolerance); lifetime and " +
                                      "localSpace as the emitter. With the owner static (assumedValues) the schedule spawns none of them: the " +
                                      "addon lays them along the owner (socket) path itself.";

    /// <summary>{spacing, speedChecks, note} from a SpawnPerUnit Count expression, or null (niagara_vm.py per_unit_info).</summary>
    public static JObject PerUnitInfo(Expr count, Func<double, double> shortF32)
    {
        var speed = Find(count, x => x.Op == "sqrt").Where(x => { var ins = Folder.Inputs(x); return ins.Count > 0 && ins.IsSubsetOf(OwnerSpeedInputs); }).ToList();
        if (speed.Count == 0) return null;
        var sp = speed[0];
        JToken spacing = JValue.CreateNull();
        foreach (var fl in Find(count, x => x.Op == "floor"))
        {
            var arg = fl.Args[0];
            var terms = arg.Op == "add" ? new[] { arg.Args[0], arg.Args[1] } : new[] { arg };
            bool found = false;
            foreach (var t in terms)
            {
                var fs = MulFactors(t);
                if (!fs.Any(f => f.Key() == sp.Key())) continue;
                double k = 1.0;
                foreach (var f in fs) if (f.IsConst) k *= f.Num('f');
                spacing = k != 0 ? shortF32(Bits.F32(Bits.OfFloat(1.0 / k))) : JValue.CreateNull();
                found = true;
                break;
            }
            if (found) break;
        }
        var checks = new JArray();
        var flip = new Dictionary<string, string> { ["lt"] = "gt", ["le"] = "ge", ["gt"] = "lt", ["ge"] = "le" };
        foreach (var c in Find(count, x => CmpNames.ContainsKey(x.Op)))
        {
            var (a, b) = (c.Args[0], c.Args[1]);
            if (a.Key() == sp.Key() && b.IsConst) checks.Add(new JArray(CmpNames[c.Op], shortF32(Bits.F32(Bits.OfFloat(b.Num('f'))))));
            else if (b.Key() == sp.Key() && a.IsConst) checks.Add(new JArray(flip[CmpNames[c.Op]], shortF32(Bits.F32(Bits.OfFloat(a.Num('f'))))));
        }
        return new JObject { ["spacing"] = spacing, ["speedChecks"] = checks, ["note"] = PerUnitNote };
    }

    public const string SpinesNote = "spines (5.4): one ribbon per source particle of an event-spawned emitter (its RibbonID comes from the " +
                                     "payload: the source particle's ID). Per ribbon its particles newest first: uniqueId, spawn time (system " +
                                     "age), lifetime, position at spawn. At system age T a ribbon is the particles with time <= T < time + " +
                                     "lifetime, newest first, each at age T - time (read the attributes at that age from particles.list). spine " +
                                     "stays the single-ribbon reading for old readers.";

    /// <summary>[{ribbon, source, particles, times, lifetimes, points}] of one ribbon renderer, or null (niagara_vm.py ribbon_spines).</summary>
    public static JArray RibbonSpines(JToken particles, int ri)
    {
        var lst = (particles as JObject)?["list"] as JArray;
        if (lst == null) return null;
        var groups = new List<(string em, int uid, List<JObject> ps)>();
        foreach (var p in lst.OfType<JObject>())
        {
            if (p["source"] is not JObject src) continue;
            string em = (string)src["emitter"]; int uid = (int)src["uniqueId"];
            int gi = groups.FindIndex(g => g.em == em && g.uid == uid);
            if (gi < 0) groups.Add((em, uid, new List<JObject> { p })); else groups[gi].ps.Add(p);
        }
        if (groups.Count == 0) return null;
        var out_ = new JArray();
        int n = 0;
        foreach (var (em, uid, ps0) in groups.OrderBy(g => g.uid))
        {
            var ps = ps0.OrderByDescending(p => p["spawnTime"]?.Type == JTokenType.Null ? 0.0 : (double)p["spawnTime"]).ThenByDescending(p => (int)p["uniqueId"]).ToList();
            out_.Add(new JObject
            {
                ["ribbon"] = n++, ["source"] = new JObject { ["emitter"] = em, ["uniqueId"] = uid },
                ["particles"] = new JArray(ps.Select(p => p["uniqueId"])), ["times"] = new JArray(ps.Select(p => p["spawnTime"])),
                ["lifetimes"] = new JArray(ps.Select(p => p["lifetime"])),
                ["points"] = new JArray(ps.Select(p => (JToken)(p["renderers"]?[ri.ToString()]?["position"]?["spawn"]?.DeepClone() ?? JValue.CreateNull()))),
            });
        }
        return out_;
    }
}
