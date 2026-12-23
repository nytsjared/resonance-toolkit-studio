using Newtonsoft.Json.Linq;

namespace WuwaExtract.Niagara;

// Transforms file 5.7: what a particle spawner needs besides the particle list.
// - loop: the emitter's loop as its state script runs it (duration, delay, loop count, when spawning stops, what happens
//   to its particles then), from the system update script run frame by frame for up to LoopSeconds.
// - spawn[].rate / rateCurve: the spawn rate of a rate module as the same run resolves it (User.* values, the
//   DataAsset's values for a DataAsset file, curves over the emitter's age).
// - motion: the spawn velocity and the update's velocity solve fitted as v' = (v + a dt) / (1 + k dt) (drag k,
//   acceleration a), written only when the fit is exact; forces that depend on the position or on a vector field or
//   noise are flagged, with the constants their modules use.

public static class NiagaraSpawner
{
    public const double LoopSeconds = 60.0;
    public const int RateSamples = 33;
    const int ExecActive = 0, ExecInactive = 1;
    const double Tol = 1e-4;

    public const string LoopNote = "loop: the emitter's state script (system update) run frame by frame at evaluation.deltaTime for up to 60 s with " +
        "one particle alive: duration / delay = <Emitter>.CurrentLoopDuration / CurrentLoopDelay of the first loop (durations: one per loop " +
        "when they differ); count = loops run before spawning stops (countFrom 'simulated'), or, for an emitter still spawning after 60 s, the " +
        "smallest loop count its state script stops at, found by setting <Emitter>.LoopCount at the end of a loop (countFrom 'probed'); null " +
        "when it never stops (behavior 'infinite'); stopAt = the emitter age (s) when <Emitter>.ExecutionState leaves Active; onStop: " +
        "'letParticlesFinish' (state Inactive: no new particles, the living ones finish) or 'kill' (the particles are removed)";
    public const string RateNote = "spawn[].rate: particles per second of a rate module (1 / IntervalDt) as the loop run resolves it, with User.* " +
        "values (userDefaults, or this DataAsset's userParameters) and curves over the emitter's age; rateFrom: 'constant' (no inputs), " +
        "'userParameters' (rateInputs names them), 'curve' (it changes over the loop: rateCurve gives it at loop ages, the first loop only; a negative loop age is inside the loop delay), " +
        "'runtime' (it does not fold: rateInputs)";
    public const string MotionNote = "motion (CPU emitters): spawnVelocity = the spawn script's Velocity for the representative particle (owner at " +
        "the origin) with every random at the low end of its range, the middle and the high end (randomLow / randomMid / randomHigh; speed = " +
        "|v| range of the two ends; modules = the spawn modules that write it). update = the update script's Velocity fitted as " +
        "v' = (v + a * dt) / (1 + k * dt) (form 'implicit') or v' = (v + a * dt) * (1 - k * dt) (form 'explicit'): drag k and acceleration a " +
        "(cm/s^2) at the low and high random ends, written only when the fit is exact (linear in v, the same k and a at dt 1/30 and 1/60). " +
        "Vector field samples and noise are set to 0 for the fit and their modules listed in nonlinearModules; a force that depends on the " +
        "particle's position (vortex, point attraction ...) makes the fit inexact (positionDependent; atOrigin then gives the fit for a particle at the owner origin, exact there). spawnVelocity.attribute: Previous.Velocity when the spawn script keeps it (the velocity before its own force step). moduleConstants: per module (stat " +
        "scope) the distinct constants its nodes (and the dynamic inputs it reads) use on the velocity path, unnamed (what they mean depends on the module)";

    // ------------------------------------------------------------------ loop and rate

    public sealed class EmitterRun
    {
        public JObject Loop;
        /// <summary>spawn group prefix (without the emitter name) -> rate block (rate / rateFrom / rateCurve).</summary>
        public Dictionary<string, JObject> Rates = new(StringComparer.Ordinal);
    }

    static EnvValue? Val(JToken n, char kind) =>
        n == null || n.Type == JTokenType.Null ? null : kind == 'i' ? new EnvValue((long)n, true) : new EnvValue((double)n, false);

    sealed class Track
    {
        public string Name; public List<string> RateGroups = new();
        public double? Duration, Delay; public List<double> Durations = new();
        public long LastLoop = -1; public int? StopFrame; public long StopState; public long LoopsAtStop;
        public bool Done; public string Error;
        public Dictionary<string, List<(double age, double rate)>> Samples = new(StringComparer.Ordinal);
        public Dictionary<string, SortedSet<string>> RateLeft = new(StringComparer.Ordinal);
    }

    /// <summary>The system update script run frame by frame for every emitter (LoopNote, RateNote).</summary>
    public static Dictionary<string, EmitterRun> Run(List<string> names, (Outputs spawn, Outputs update, Dictionary<string, JObject> curves) sys,
                                                     Dictionary<string, EnvValue?> sysAll, Func<Expr, char, JToken> number, Func<double, double> shortF32)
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
        foreach (char c in "xyz") baseEnv[$"In.Engine.Owner.Velocity.{c}"] = new EnvValue(0.0, false);
        var tracks = new List<Track>();
        foreach (var n in names.Distinct())
        {
            var t = new Track { Name = n };
            foreach (var (prefix, mode) in NiagaraParticles.SpawnGroups(n, sys.update))
                if (mode == "rate") { t.RateGroups.Add(prefix); t.Samples[prefix] = new(); }
            tracks.Add(t);
            baseEnv[$"In.Engine.{n}.SpawnCountScale"] = new EnvValue(1.0, false);
            baseEnv[$"In.Engine.{n}.NumParticles"] = new EnvValue(1, true);   // one particle alive: the state waits for it
        }
        int maxFrames = (int)Math.Round(LoopSeconds / AgeEval.DeltaTime);
        Dictionary<string, EnvValue> lastEnv = null;
        for (int frame = 0; frame < maxFrames && tracks.Any(t => !t.Done); frame++)
        {
            double t0 = frame * AgeEval.DeltaTime;
            var env = new Dictionary<string, EnvValue>(baseEnv);
            foreach (var (a, v) in state) env["In." + a] = v;
            env["In.Engine.System.Age"] = new EnvValue(t0, false);
            var memo = new Dictionary<Expr, Expr>(ReferenceEqualityComparer.Instance); var rec = new AgeEval.Record();
            var newV = new Dictionary<string, EnvValue?>(); var left = new Dictionary<string, Expr>();
            foreach (var (k, e) in ups)
            {
                var r = AgeEval.Evaluate(e, env, sys.curves, rec, memo);
                string a = k.Substring(2);
                newV[a] = Val(number(r, k[0]), k[0]);
                if (newV[a] == null) left[a] = r;
            }
            foreach (var t in tracks)
            {
                if (t.Done) continue;
                string pre = t.Name + ".";
                var es = newV.TryGetValue(pre + "ExecutionState", out var esv) ? esv : new EnvValue(ExecActive, true);
                if (es == null) { t.Error = "ExecutionState does not fold"; t.Done = true; continue; }
                long loop = (long?)newV.GetValueOrDefault(pre + "LoopCount")?.Value ?? 0;
                double? dur = newV.GetValueOrDefault(pre + "CurrentLoopDuration")?.Value;
                if (frame == 0) { t.Duration = dur; t.Delay = newV.GetValueOrDefault(pre + "CurrentLoopDelay")?.Value; }
                if (loop != t.LastLoop) { if (dur is { } d) t.Durations.Add(d); t.LastLoop = loop; }
                if ((long)es.Value.Value != ExecActive)
                {
                    t.StopFrame = frame; t.StopState = (long)es.Value.Value; t.LoopsAtStop = loop; t.Done = true;
                    continue;
                }
                if (loop == 0 || t.Durations.Count <= 1)   // the first loop only
                {
                    double age = newV.GetValueOrDefault(pre + "LoopedAge")?.Value ?? t0;
                    foreach (var g in t.RateGroups)
                    {
                        var iv = newV.GetValueOrDefault(g + ".IntervalDt");
                        var cnt = newV.GetValueOrDefault(g + ".Count");
                        if (iv == null && cnt == null)
                        {
                            var ins = new SortedSet<string>(StringComparer.Ordinal);
                            if (left.TryGetValue(g + ".IntervalDt", out var lx)) ins.UnionWith(Folder.Inputs(lx));
                            t.RateLeft[g] = ins;
                            continue;
                        }
                        double rate = iv is { } ivv && double.IsFinite(ivv.Value) && ivv.Value > 0 ? 1.0 / ivv.Value : 0.0;
                        t.Samples[g].Add((age, rate));
                    }
                }
            }
            foreach (var (a, v) in newV)
            {
                if (v is { } vv) state[a] = vv;
                else state.Remove(a);
            }
            lastEnv = env;
        }

        var result = new Dictionary<string, EmitterRun>(StringComparer.Ordinal);
        foreach (var t in tracks)
        {
            var run = new EmitterRun();
            result[t.Name] = run;
            if (t.Error != null) { run.Loop = new JObject { ["error"] = t.Error }; continue; }
            var loopO = new JObject
            {
                ["duration"] = t.Duration is { } d0 ? shortF32(d0) : JValue.CreateNull(),
                ["delay"] = t.Delay is { } dl ? shortF32(dl) : JValue.CreateNull(),
            };
            var distinct = t.Durations.Select(shortF32).Distinct().ToList();
            if (distinct.Count > 1) loopO["durations"] = new JArray(t.Durations.Select(shortF32));
            long? count = null; string countFrom = null;
            if (t.StopFrame is int sf)
            {
                count = t.LoopsAtStop + (t.LoopsAtStop == 0 ? 1 : 0);
                countFrom = "simulated";
                loopO["stopAt"] = shortF32(Bits.F32(Bits.OfFloat(sf * AgeEval.DeltaTime)));
                loopO["onStop"] = t.StopState == ExecInactive ? "letParticlesFinish" : "kill";
            }
            else if (lastEnv != null && Probe(t.Name, state, baseEnv, ups, sys.curves, number) is long pc)
            {
                count = pc; countFrom = "probed";
                loopO["stopAt"] = t.Duration is { } dd && dd > 0 ? shortF32((t.Delay ?? 0) + dd * pc) : JValue.CreateNull();
                loopO["onStop"] = JValue.CreateNull();
            }
            else
            {
                loopO["stopAt"] = JValue.CreateNull(); loopO["onStop"] = JValue.CreateNull();
            }
            loopO["count"] = count is { } c ? c : JValue.CreateNull();
            loopO["behavior"] = count == null ? "infinite" : count == 1 ? "once" : "multiple";
            loopO["countFrom"] = countFrom;
            run.Loop = loopO;

            foreach (var g in t.RateGroups)
            {
                string key = g.Substring(t.Name.Length + 1);
                var s = t.Samples[g];
                var block = new JObject();
                if (s.Count == 0)
                {
                    block["rate"] = JValue.CreateNull(); block["rateFrom"] = "runtime";
                    block["rateInputs"] = new JArray(t.RateLeft.GetValueOrDefault(g) ?? new SortedSet<string>());
                }
                else if (s.All(x => Math.Abs(x.rate - s[0].rate) <= Tol * Math.Max(1, Math.Abs(s[0].rate))))
                    block["rate"] = shortF32(s[0].rate);
                else
                {
                    block["rate"] = JValue.CreateNull(); block["rateFrom"] = "curve";
                    int step = Math.Max(1, (int)Math.Ceiling(s.Count / (double)(RateSamples - 1)));
                    var pick = s.Where((_, i) => i % step == 0).ToList();
                    if (pick[^1] != s[^1]) pick.Add(s[^1]);
                    block["rateCurve"] = new JObject
                    {
                        ["loopAge"] = new JArray(pick.Select(x => shortF32(x.age))), ["rate"] = new JArray(pick.Select(x => shortF32(x.rate))),
                        ["min"] = shortF32(s.Min(x => x.rate)), ["max"] = shortF32(s.Max(x => x.rate)),
                    };
                }
                run.Rates[key] = block;
            }
        }
        return result;
    }

    /// <summary>The smallest loop count at which the emitter's state script stops spawning: its state of the last frame run, at
    /// the end of a loop, with &lt;Emitter&gt;.LoopCount set; null when it keeps spawning up to 2^20 loops.</summary>
    static long? Probe(string name, Dictionary<string, EnvValue> lastState, Dictionary<string, EnvValue> baseEnv, List<(string k, Expr e)> ups,
                       Dictionary<string, JObject> curves, Func<Expr, char, JToken> number)
    {
        string pre = name + ".";
        var esKey = ups.FirstOrDefault(u => u.k.Substring(2) == pre + "ExecutionState");
        if (esKey.e == null) return null;
        double dur = lastState.GetValueOrDefault(pre + "CurrentLoopDuration").Value;
        if (!(dur > 0)) return null;
        bool Stops(long n)
        {
            var env = new Dictionary<string, EnvValue>(baseEnv);
            foreach (var (a, v) in lastState) env["In." + a] = v;
            env[$"In.{pre}LoopCount"] = new EnvValue(n - 1, true);
            env[$"In.{pre}LoopedAge"] = new EnvValue(dur - AgeEval.DeltaTime / 2, false);   // this frame ends the loop
            var r = AgeEval.Evaluate(esKey.e, env, curves, new AgeEval.Record(), new Dictionary<Expr, Expr>(ReferenceEqualityComparer.Instance));
            return Val(number(r, 'i'), 'i') is { } es && (long)es.Value != ExecActive;
        }
        long hi = 1;
        while (hi <= (1L << 20) && !Stops(hi)) hi *= 2;
        if (hi > (1L << 20)) return null;
        long lo = hi / 2;   // Stops(lo) is false (or lo = 0)
        while (hi - lo > 1) { long mid = (lo + hi) / 2; if (Stops(mid)) hi = mid; else lo = mid; }
        return hi;
    }

    // ------------------------------------------------------------------ motion

    /// <summary>Like AgeEval.Evaluate with every random at u (random(x) = x * u, seeded hashes = u); vector field samples and
    /// noise set to 0 when zero is set (their module names go to zeroed).</summary>
    static Expr EvalU(Expr e, IReadOnlyDictionary<string, EnvValue> env, IReadOnlyDictionary<string, JObject> curves, double u, bool zero,
                      Dictionary<Expr, Expr> memo, SortedSet<string> zeroed)
    {
        if (memo.TryGetValue(e, out var done)) return done;
        Expr r;
        if (e.Op == "c") r = e;
        else if (e.Op == "v")
        {
            string name = e.Name.Replace("PREV_", "");
            r = env.TryGetValue(name, out var v) ? Expr.C(v.Value, AgeEval.IntInputs.Contains(name) ? 'i' : e.Kind) : e;
        }
        else if (AgeEval.IsHashFloat(e)) r = Expr.C(u);
        else if (e.Op is "random" or "randomi")
        {
            var x = EvalU(e.Args[0], env, curves, u, zero, memo, zeroed);
            r = !x.IsConst ? Expr.Node(e.Op, new[] { x }, e.Kind, e.Scope)
              : e.Op == "random" ? Expr.C(x.Num('f') * u) : Expr.C(Math.Truncate(x.Num('i') * Math.Min(u, 1 - 1e-9)), 'i');
        }
        else if (e.Op is "noise" or "noise2D" or "noise3D")
        {
            if (zero) { zeroed.Add(Module(e.Scope) ?? "noise"); r = Expr.C(0.0); }
            else r = e;
        }
        else if (e.Op == "out")
        {
            var call = e.Args[0];
            r = e;
            if (curves.TryGetValue(call.Name, out var di) && call.Args.Length == 1)
            {
                var t = EvalU(call.Args[0], env, curves, u, zero, memo, zeroed);
                if (t.IsConst && Curves.Sample(di, t.Num('f')) is { } vals && e.Index < vals.Length) r = Expr.C(vals[e.Index]);
            }
            else if (zero && (call.Field != null || call.Name.Contains("VectorField") || call.Name.Contains("Noise")))
            {
                zeroed.Add(Module(call.Scope) ?? call.Name);
                r = Expr.C(0.0);
            }
            else if (call.Field != null && e.Index < 3)
            {
                var p = call.Args.Select(x => EvalU(x, env, curves, u, zero, memo, zeroed)).ToArray();
                if (p.All(x => x.IsConst) && call.Field.Sample(p.Select(x => x.Num('f')).ToArray()) is { } vals) r = Expr.C(vals[e.Index]);
            }
        }
        else if (e.Op == "call") r = e;
        else r = Folder.Fold(e.Op, e.Args.Select(x => EvalU(x, env, curves, u, zero, memo, zeroed)).ToArray(), e.Scope);
        memo[e] = r;
        return r;
    }

    /// <summary>The module name of a stat scope: "GravityForce_Emitter" -> "GravityForce"; null for a dynamic input script.</summary>
    static string Module(string scope)
    {
        if (string.IsNullOrEmpty(scope) || scope.StartsWith("NiagaraScript ", StringComparison.Ordinal) || scope == "Main") return null;
        string s = scope;
        foreach (var suf in new[] { "_Emitter", "_System", "_Particle" })
            if (s.EndsWith(suf, StringComparison.Ordinal)) return s.Substring(0, s.Length - suf.Length);
        return s;
    }

    static readonly HashSet<string> IntOps = new("addi subi muli divi clampi mini maxi absi negi signi f2i i2f select bit_and bit_or bit_xor bit_not bit_lshift bit_rshift logic_and logic_or logic_xor logic_not cmplti cmplei cmpgti cmpgei cmpeqi cmpneqi".Split(' '), StringComparer.Ordinal);

    static readonly HashSet<string> Solver = new(StringComparer.Ordinal) { "SolveForcesAndVelocity", "Main", "ParticleState", "MapSpawnMain", "MapUpdateMain" };

    /// <summary>Per module the distinct float constants its nodes take as operands, on the paths of exprs (MotionNote).</summary>
    static JObject ModuleConstants(IEnumerable<Expr> exprs, string emitter, Func<double, double> shortF32)
    {
        var seen = new HashSet<Expr>(ReferenceEqualityComparer.Instance);
        var map = new SortedDictionary<string, SortedSet<double>>(StringComparer.Ordinal);
        var stack = new Stack<(Expr x, string parent)>(exprs.Select(e => (e, (string)null)));
        while (stack.Count > 0)
        {
            var (x, parent) = stack.Pop();
            if (!seen.Add(x)) continue;
            string m = Module(x.Scope);
            if (m != null && emitter != null && m.EndsWith("_" + emitter, StringComparison.Ordinal)) m = m.Substring(0, m.Length - emitter.Length - 1);
            if (m == null || Solver.Contains(m)) m = m == "SolveForcesAndVelocity" ? null : parent;   // a dynamic input's constants belong to the module that reads it
            if (m != null && x.Op != "c")
                foreach (var a in x.Args)
                    if (a.IsConst && a.Kind == 'f' && !IntOps.Contains(x.Op))
                    {
                        double v = a.Num('f');
                        if (double.IsFinite(v) && v != 16777216.0 && Math.Abs(v) != 1.0 / 16777216.0)
                        {
                            if (!map.TryGetValue(m, out var set)) map[m] = set = new SortedSet<double>();
                            if (set.Count < 16) set.Add(shortF32(v));
                        }
                    }
            foreach (var a in x.Args) stack.Push((a, m));
        }
        var o = new JObject();
        foreach (var (m, set) in map) o[m] = new JArray(set);
        return o;
    }

    static SortedSet<string> Modules(IEnumerable<Expr> exprs, string emitter)
    {
        var seen = new HashSet<Expr>(ReferenceEqualityComparer.Instance);
        var res = new SortedSet<string>(StringComparer.Ordinal);
        var stack = new Stack<Expr>(exprs);
        while (stack.Count > 0)
        {
            var x = stack.Pop();
            if (!seen.Add(x)) continue;
            string m = Module(x.Scope);
            if (m != null && emitter != null && m.EndsWith("_" + emitter, StringComparison.Ordinal)) m = m.Substring(0, m.Length - emitter.Length - 1);
            if (m != null && !Solver.Contains(m)) res.Add(m);
            foreach (var a in x.Args) stack.Push(a);
        }
        return res;
    }

    const double ULow = 0.0, UMid = 0.5, UHigh = 1.0 - 1.0 / 16777216.0;

    /// <summary>The motion block of one CPU emitter (MotionNote), or null when its scripts write no Velocity.</summary>
    public static JObject Motion(string name, Dictionary<string, EnvValue> baseEnv, Outputs spawnOuts, Outputs updateOuts,
                                 Dictionary<string, JObject> spawnCurves, Dictionary<string, JObject> updateCurves, Func<double, double> shortF32)
    {
        string[] vk = { "f:Velocity.x", "f:Velocity.y", "f:Velocity.z" };
        string[] pk = { "f:Previous.Velocity.x", "f:Previous.Velocity.y", "f:Previous.Velocity.z" };
        string[] sk = pk.All(spawnOuts.Has) ? pk : vk;   // the velocity the spawn modules set, before the spawn script's force step
        bool sv = sk.All(spawnOuts.Has), uv = vk.All(updateOuts.Has);
        if (!sv && !uv) return null;
        var env0 = AgeEval.Env(name, baseEnv);
        var o = new JObject();

        // spawn velocity
        double[] SpawnAt(string[] keys, double u, out SortedSet<string> left)
        {
            var memo = new Dictionary<Expr, Expr>(ReferenceEqualityComparer.Instance); var z = new SortedSet<string>(StringComparer.Ordinal);
            var r = new double[keys.Length]; left = new SortedSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < keys.Length; i++)
            {
                var x = EvalU(spawnOuts.Get(keys[i]), env0, spawnCurves, u, false, memo, z);
                if (x.IsConst) r[i] = x.Num(keys[i][0]);
                else { r[i] = double.NaN; left.UnionWith(Folder.Inputs(x)); }
            }
            return r;
        }
        if (sv)
        {
            var lo = SpawnAt(sk, ULow, out var l1); var mid = SpawnAt(sk, UMid, out _); var hi = SpawnAt(sk, UHigh, out _);
            var b = new JObject { ["attribute"] = sk == pk ? "Previous.Velocity" : "Velocity", ["modules"] = new JArray(Modules(sk.Select(spawnOuts.Get), name)) };
            if (l1.Count > 0) { b["exact"] = false; b["inputs"] = new JArray(l1); }
            else
            {
                JArray V(double[] v) => new(v.Select(x => shortF32(x)));
                double Len(double[] v) => Math.Sqrt(v.Sum(x => x * x));
                b["randomLow"] = V(lo); b["randomMid"] = V(mid); b["randomHigh"] = V(hi);
                b["speed"] = new JArray(shortF32(Math.Min(Len(lo), Len(hi))), shortF32(Math.Max(Len(lo), Len(hi))));
                b["constant"] = lo.Zip(hi).All(p => Math.Abs(p.First - p.Second) <= Tol * Math.Max(1, Math.Abs(p.First)));
                b["exact"] = true;
            }
            b["moduleConstants"] = ModuleConstants(sk.Select(spawnOuts.Get), name, shortF32);
            o["spawnVelocity"] = b;
        }
        else o["spawnVelocity"] = JValue.CreateNull();

        if (!uv) { o["update"] = JValue.CreateNull(); return o; }

        // particle values the update reads, from the spawn script at the same random end
        var upd = vk.Select(updateOuts.Get).ToArray();
        var ins = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var e in upd) ins.UnionWith(Folder.Inputs(e));
        var zeroedAll = new SortedSet<string>(StringComparer.Ordinal);
        var u = new JObject { ["modules"] = new JArray(Modules(upd, name)), ["moduleConstants"] = ModuleConstants(upd, name, shortF32) };

        double[] UpdateAt(double[] vin, double[] pin, double dt, double ru, bool zero, out SortedSet<string> left)
        {
            var env = new Dictionary<string, EnvValue>(env0)
            {
                ["Engine.DeltaTime"] = new EnvValue(dt, false), ["Engine.InverseDeltaTime"] = new EnvValue(1.0 / dt, false),
            };
            var smemo = new Dictionary<Expr, Expr>(ReferenceEqualityComparer.Instance); var sz = new SortedSet<string>(StringComparer.Ordinal);
            double life = 1.0;
            if (spawnOuts.Get("f:Lifetime") is { } le && EvalU(le, env0, spawnCurves, ru, false, smemo, sz) is { IsConst: true } lc) life = lc.Num('f');
            foreach (var n in ins)
            {
                if (!n.StartsWith("In.", StringComparison.Ordinal) || n.StartsWith("In.Engine.", StringComparison.Ordinal) || env.ContainsKey(n)) continue;
                string a = n.Substring(3);
                if (a.StartsWith("Velocity.")) env[n] = new EnvValue(vin["xyz".IndexOf(a[^1])], false);
                else if (a.StartsWith("Position.")) env[n] = new EnvValue(pin["xyz".IndexOf(a[^1])], false);
                else if (a == "Age") env[n] = new EnvValue(life / 2, false);
                else if (a == "NormalizedAge") env[n] = new EnvValue(0.5, false);
                else if (a == "Lifetime") env[n] = new EnvValue(life, false);
                else if (spawnOuts.Get("f:" + a) is { } fe && EvalU(fe, env0, spawnCurves, ru, false, smemo, sz) is { IsConst: true } fc) env[n] = new EnvValue(fc.Num('f'), false);
                else if (spawnOuts.Get("i:" + a) is { } ie && EvalU(ie, env0, spawnCurves, ru, false, smemo, sz) is { IsConst: true } ic) env[n] = new EnvValue(ic.Num('i'), true);
            }
            var memo = new Dictionary<Expr, Expr>(ReferenceEqualityComparer.Instance); var z = new SortedSet<string>(StringComparer.Ordinal);
            var r = new double[3]; left = new SortedSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < 3; i++)
            {
                var x = EvalU(upd[i], env, updateCurves, ru, zero, memo, z);
                if (x.IsConst) r[i] = x.Num('f');
                else { r[i] = double.NaN; left.UnionWith(Folder.Inputs(x)); }
            }
            zeroedAll.UnionWith(z);
            return r;
        }

        double[] p0 = { 0, 0, 0 }, p1 = { 37, -53, 71 }, zero3 = { 0, 0, 0 };
        bool Close(double a, double b) => Math.Abs(a - b) <= Tol * Math.Max(1.0, Math.Max(Math.Abs(a), Math.Abs(b)));
        // (k, a, form) at one random end, or a reason
        (double k, double[] a, string form, string why) Fit(double ru, bool anyPosition = false)
        {
            double[] dts = { AgeEval.DeltaTime, AgeEval.DeltaTime / 2 };
            var ks = new (double imp, double exp)[2]; var cs = new double[2][];
            for (int di = 0; di < 2; di++)
            {
                double dt = dts[di];
                var c = UpdateAt(zero3, p0, dt, ru, true, out var left);
                if (left.Count > 0) return (0, null, null, "does not fold: " + string.Join(", ", left.Take(8)));
                if (!anyPosition && !UpdateAt(zero3, p1, dt, ru, true, out _).Zip(c).All(p => Close(p.First, p.Second))) return (0, null, null, "positionDependent");
                double s = double.NaN;
                for (int i = 0; i < 3; i++)
                {
                    var e = new double[3]; e[i] = 100;
                    var v = UpdateAt(e, p0, dt, ru, true, out _);
                    for (int j = 0; j < 3; j++)
                    {
                        double d = v[j] - c[j];
                        if (j != i) { if (!Close(d, 0)) return (0, null, null, "velocity components mix"); continue; }
                        double sj = d / 100;
                        if (double.IsNaN(s)) s = sj; else if (!Close(s, sj)) return (0, null, null, "drag differs per axis");
                    }
                }
                var vt = new double[] { 130, -70, 45 };
                var w = UpdateAt(vt, p0, dt, ru, true, out _);
                for (int j = 0; j < 3; j++) if (!Close(w[j], s * vt[j] + c[j])) return (0, null, null, "not linear in the velocity");
                if (!(s > 0)) return (0, null, null, "velocity scale " + s);
                ks[di] = ((1 / s - 1) / dt, (1 - s) / dt);
                cs[di] = c;
            }
            string form; double k;
            if (Close(ks[0].imp, ks[1].imp)) { form = "implicit"; k = ks[0].imp; }
            else if (Close(ks[0].exp, ks[1].exp)) { form = "explicit"; k = ks[0].exp; }
            else return (0, null, null, "drag does not match either solve form");
            if (Math.Abs(k) < 1e-6) { k = 0; form = "none"; }
            double[] Acc(int di)
            {
                double dt = dts[di];
                double f = form == "explicit" ? 1 - k * dt : 1 / (1 + k * dt);
                return cs[di].Select(c => c / (dt * f)).ToArray();
            }
            var a0 = Acc(0); var a1 = Acc(1);
            if (!a0.Zip(a1).All(p => Close(p.First, p.Second))) return (0, null, null, "acceleration differs between frame steps");
            return (k, a0, form, null);
        }

        var lowF = Fit(ULow); var highF = Fit(UHigh);
        // nonlinear: vector fields / noise zeroed, or a position-dependent force
        var full = UpdateAt(zero3, p0, AgeEval.DeltaTime, UMid, false, out _);
        var zer = UpdateAt(zero3, p0, AgeEval.DeltaTime, UMid, true, out _);
        bool fieldTerms = zeroedAll.Count > 0 && !full.Zip(zer).All(p => !double.IsNaN(p.First) && Close(p.First, p.Second));
        u["nonlinearModules"] = new JArray(zeroedAll);
        if (lowF.why != null || highF.why != null)
        {
            string why = lowF.why ?? highF.why;
            u["exact"] = false; u["why"] = why;
            u["nonlinear"] = why == "positionDependent" || zeroedAll.Count > 0;
            if (why == "positionDependent")
            {
                u["positionDependent"] = true;
                var lo0 = Fit(ULow, true); var hi0 = Fit(UHigh, true);   // at the owner origin: exact there
                if (lo0.why == null && hi0.why == null)
                    u["atOrigin"] = new JObject
                    {
                        ["form"] = lo0.form != "none" ? lo0.form : hi0.form,
                        ["drag"] = new JArray(shortF32(Math.Min(lo0.k, hi0.k)), shortF32(Math.Max(lo0.k, hi0.k))),
                        ["accelRandomLow"] = new JArray(lo0.a.Select(x => shortF32(x))), ["accelRandomHigh"] = new JArray(hi0.a.Select(x => shortF32(x))),
                    };
            }
            if (why.StartsWith("does not fold")) u["inputs"] = new JArray(why.Substring(15).Split(", "));
        }
        else if (lowF.form != highF.form && !(lowF.form == "none" || highF.form == "none"))
        {
            u["exact"] = false; u["why"] = "the solve form differs between the random ends"; u["nonlinear"] = zeroedAll.Count > 0;
        }
        else
        {
            u["exact"] = true;
            u["form"] = lowF.form != "none" ? lowF.form : highF.form;
            u["drag"] = new JArray(shortF32(Math.Min(lowF.k, highF.k)), shortF32(Math.Max(lowF.k, highF.k)));
            u["accelRandomLow"] = new JArray(lowF.a.Select(x => shortF32(x)));
            u["accelRandomHigh"] = new JArray(highF.a.Select(x => shortF32(x)));
            u["nonlinear"] = zeroedAll.Count > 0;
            if (zeroedAll.Count > 0) u["fieldTerms"] = fieldTerms;
        }
        o["update"] = u;
        return o;
    }
}
