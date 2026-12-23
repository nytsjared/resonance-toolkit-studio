using Newtonsoft.Json.Linq;

namespace WuwaExtract.Niagara;

// Transforms file v3: values that stay symbolic (they depend on the particle's age, on random numbers, on the
// spawn interval ...) are evaluated for one representative particle at a few ages, so a reader can key them over the
// effect's lifetime. Same rules as niagara_vm.py (AgeEvaluator / evaluate); NIAGARA_VM.md, "Version 3".
//
// The idea, for a reader new to this: the symbolic run leaves an expression such as
//     Scale.x = 10 * (rand * 0.2 + 1.1) * ScaleCurve(Age / Lifetime)
// Here we choose values for the unknowns (the first particle, owner at the origin, random = middle of its range,
// a given age) and fold again; curve calls whose input becomes a number are sampled from their LUT.

/// <summary>Fixed choices of the evaluation (written once at the top of the file as "evaluation").</summary>
public static class AgeEval
{
    public const double DeltaTime = 1.0 / 30.0;
    public static readonly double[] NormalizedAges = { 0.0, 0.25, 0.5, 0.75, 1.0 };
    const int HashMask = 16777215;   // UE seeded random: i2f(hash & 0xFFFFFF) / 16777216 = uniform [0, 1)
    /// <summary>Set from the sampled age, never carried from frame to frame.</summary>
    public static readonly HashSet<string> AgeState = new(StringComparer.Ordinal) { "In.Age", "In.NormalizedAge", "In.Lifetime" };
    public const int IntegrateMaxSteps = 300;   // frames integrated at most (10 s)
    public const int IntegrateTag = 1000;       // v5 draw tag of the integrated frames: IntegrateTag + frame
    public const int DenseTag = 1000000;        // tables: draw tag of dense age i that is not one of NormalizedAges
    public const int TableAges = 129;           // tables: default sample count (ages i / 128: NormalizedAges at 0, 32, 64, 96, 128)

    /// <summary>The five atAge samples as (normalized age, update draw tag).</summary>
    public static (double a, int tag)[] EvalAges() => NormalizedAges.Select((a, i) => (a, 1 + i)).ToArray();

    /// <summary>n normalized ages i / (n - 1) as (age, update draw tag); an age equal to a NormalizedAges entry keeps that
    /// entry's tag, so with n = 129 rows 0, 32, 64, 96, 128 are the atAge values exactly. Same as niagara_vm.py dense_ages.</summary>
    public static (double a, int tag)[] DenseAges(int n)
    {
        if (n <= 1) return new[] { (0.0, 1) };
        var r = new (double, int)[n];
        for (int i = 0; i < n; i++)
        {
            double a = (double)i / (n - 1);
            int j = Array.IndexOf(NormalizedAges, a);
            r[i] = (a, j >= 0 ? 1 + j : DenseTag + i);
        }
        return r;
    }
    public const string OwnerNote = "owner at the origin with identity rotation and scale 1 (LocalToWorld / WorldToLocal identity, Position and " +
                                    "Velocity 0, Scale 1): values are relative to the owner (the socket the system is attached to); assumes the " +
                                    "owner does not move or scale during a particle's life (world-space emitters: positions relative to the " +
                                    "owner at spawn)";
    public const string DeltaTimeNote = "1/30 s per frame: atAge values listed in atAge.integrated run the particle update frame by frame at " +
                                        "this step from the spawn values (Position from Velocity, forces, vector fields)";
    /// <summary>FNiagaraGlobalParameters.EngineTime (world clock): v5.2 = the system age at the frame.</summary>
    public const string EngineTime = "Engine.Time?";
    /// <summary>Engine.Emitter.Age (+588 = FNiagaraEmitterParameters.EmitterAge) under the names the scripts read it by.</summary>
    public static readonly string[] EmitterAgeInputs = { "Engine.Emitter.Age?", "In.Engine.Emitter.Age", "Engine.Emitter.Age" };
    /// <summary>FNiagaraSystemParameters.EngineLodDistance (4.26 order): v5.2 = CameraDistance.</summary>
    public const string LodDistance = "Engine.System+4";
    public const double CameraDistance = 500.0;   // cm, as NiagaraTransforms.CameraDistance (the system values' camera)
    public const string TimeNote = "the system age at the evaluated frame (the effect starts at 0): the spawn script at the particle's spawn " +
                                   "time (representative particle: 0; particles list: its spawnTime), its update frames at spawn time + the " +
                                   "particle's age after the frame (at normalized age a: spawn time + a * lifetime)";
    public const string LodNote = "camera 500 cm from the effect (the LOD distance, as CAMERA_NOTE for the system values)";

    static readonly string[] OwnerMatrices = { "LocalToWorld", "WorldToLocal", "LocalToWorldTransposed", "WorldToLocalTransposed", "LocalToWorldNoScale", "WorldToLocalNoScale" };
    static readonly (string name, double[] v)[] OwnerVectors =
    {
        ("Rotation", new double[] { 0, 0, 0, 1 }), ("Position", new double[] { 0, 0, 0, 0 }), ("Velocity", new double[] { 0, 0, 0, 0 }),
        ("SystemXAxis", new double[] { 1, 0, 0, 0 }), ("SystemYAxis", new double[] { 0, 1, 0, 0 }), ("SystemZAxis", new double[] { 0, 0, 1, 0 }),
        ("Scale", new double[] { 1, 1, 1, 1 }),
    };

    /// <summary>The "evaluation" object at the top of the file: what was assumed, in words.</summary>
    public static JObject Document(Func<double, double> shortF32) => new()
    {
        ["deltaTime"] = shortF32(Bits.F32(Bits.OfFloat(DeltaTime))),
        ["normalizedAges"] = new JArray(NormalizedAges),
        ["particle"] = "first particle: ExecIndex 0, InterpSpawnStartDt 0, SpawnInterval 0, UniqueID 0, TotalSpawnedParticles 0, " +
                       "seeds 0",
        ["owner"] = "Engine.Owner.*: at the origin, identity rotation, scale 1",
        ["random"] = "random(x) = x / 2 (range [0, x] listed per emitter); seeded hash randoms i2f(h & 0xFFFFFF) / 2^24 = 0.5",
        ["age"] = "spawn = spawn script; at normalized age a: the update script once, from the spawn state, with In.Age = a * " +
                  "lifetime - deltaTime (so Age = a * lifetime); curves sampled at the folded input. Stateless: values " +
                  "integrated over frames (Position from Velocity) are one update step, not a simulation; except (v5.1) the " +
                  "values listed in atAge.integrated: their update state is run frame by frame (assumedValues Engine.DeltaTime)",
    };

    /// <summary>Known values for one particle of emitter `name`, on top of the User / System values.</summary>
    public static Dictionary<string, EnvValue> Env(string name, Dictionary<string, EnvValue> baseEnv)
    {
        var env = new Dictionary<string, EnvValue>(baseEnv);
        void I(string k, double v) => env[k] = new EnvValue(v, true);
        void F(string k, double v) => env[k] = new EnvValue(v, false);
        F("Engine.DeltaTime", DeltaTime); F("Engine.InverseDeltaTime", 1.0 / DeltaTime);
        I("ExecIndex", 0); I("In.UniqueID", 0); I("ParticleIndex", 0);
        I("Engine.Emitter.TotalSpawnedParticles", 0); I("Engine.Emitter.InstanceSeed?", 0); I("Engine.Emitter.RandomSeed?", 0);
        F("Engine.Emitter.SpawnCountScale?", 1.0); F("Engine.Emitter.Age?", 0.0);
        F($"{name}.InterpSpawnStartDt", 0.0); F("Emitter.InterpSpawnStartDt", 0.0);
        F($"{name}.SpawnInterval", 0.0); F("Emitter.SpawnInterval", 0.0);
        F($"In.Engine.{name}.SpawnCountScale", 1.0);
        F(EngineTime, 0.0); F(LodDistance, CameraDistance);
        foreach (var m in OwnerMatrices)
            for (int k = 0; k < 16; k++) F($"Engine.Owner.{m}.m{k / 4}{k % 4}?", k / 4 == k % 4 ? 1.0 : 0.0);
        foreach (var (v, vals) in OwnerVectors)
            for (int c = 0; c < 4; c++) F($"Engine.Owner.{v}.{"xyzw"[c]}?", vals[c]);
        return env;
    }

    /// <summary>Engine values that are integers although the parameter store names them without a type (the seeded hashes
    /// read them). Same as niagara_vm.py INT_INPUTS.</summary>
    public static readonly HashSet<string> IntInputs = new(StringComparer.Ordinal)
    {
        "ExecIndex", "In.UniqueID", "ParticleIndex", "Engine.Emitter.TotalSpawnedParticles", "Engine.Emitter.InstanceSeed?", "Engine.Emitter.RandomSeed?", TickCount,
    };
    /// <summary>FNiagaraSystemParameters.EngineTickCount (4.26 order; unnamed in the report): v5.1 particles = spawn batch frame.</summary>
    public const string TickCount = "Engine.System+20";

    static bool HashInner(Expr x) =>
        x.Op == "i2f" && x.Args[0].Op == "bit_and" && x.Args[0].Args.Any(a => a.IsConst && a.BitsVal == HashMask);

    /// <summary>i2f(hash &amp; 0xFFFFFF) / 16777216 (or * 2^-24): UE's seeded uniform random in [0, 1).</summary>
    public static bool IsHashFloat(Expr e)
    {
        if (e.Op == "div" && e.Args[1].IsConst && e.Args[1].BitsVal == Bits.OfFloat(16777216.0) && HashInner(e.Args[0])) return true;
        if (e.Op == "mul")
        {
            uint inv = Bits.OfFloat(1.0 / 16777216.0);
            if (e.Args[1].IsConst && e.Args[1].BitsVal == inv && HashInner(e.Args[0])) return true;
            if (e.Args[0].IsConst && e.Args[0].BitsVal == inv && HashInner(e.Args[1])) return true;
        }
        return false;
    }

    /// <summary>What the evaluation of one emitter assumed: random ranges met, and whether a seeded hash random was.</summary>
    public class Record
    {
        public readonly SortedSet<(double lo, double hi)> Randoms = new();
        public bool Hash;
        /// <summary>v5: pc -> [0, 1). Set: random(x) = x * draw, seeded hashes computed from the env's indices and seeds.</summary>
        public Func<int, double> Draw;
        /// <summary>v5.1: an Engine.Owner.* value was plugged in / the update was integrated / a vector field was sampled.</summary>
        public bool Owner, Integrated, Field;
        /// <summary>v5.2: Engine.Time (the system age) / the LOD distance was plugged in.</summary>
        public bool Time, Lod;
    }

    /// <summary>Like Folder.Substitute, plus: random(x) -> x / 2 (range recorded), seeded hash randoms -> 0.5,
    /// curve outputs sampled when their input folds to a number.</summary>
    public static Expr Evaluate(Expr e, IReadOnlyDictionary<string, EnvValue> env, IReadOnlyDictionary<string, JObject> curves,
                                Record rec, Dictionary<Expr, Expr> memo, AgeFree free = null)
    {
        if (e.IsConst) return e;
        if (memo.TryGetValue(e, out var done)) return done;
        Expr r;
        if (free != null && free.Is(e))
        {   // the same at every age: calculated once
            r = Evaluate(e, env, curves, rec, free.Memo);
            memo[e] = r;
            return r;
        }
        if (e.Op == "v")
        {
            string name = e.Name.Replace("PREV_", "");
            r = env.TryGetValue(name, out var v) ? Expr.C(v.Value, IntInputs.Contains(name) ? 'i' : e.Kind) : e;
            if (r != e && name.StartsWith("Engine.Owner.")) rec.Owner = true;
            else if (r != e && name == EngineTime) rec.Time = true;
            else if (r != e && name == LodDistance) rec.Lod = true;
        }
        else if (rec.Draw == null && IsHashFloat(e)) { rec.Hash = true; r = Expr.C(0.5); }
        else if (e.Op is "random" or "randomi" && rec.Draw != null)
        {   // v5: a draw of this particle
            var x = Evaluate(e.Args[0], env, curves, rec, memo, free);
            double u = rec.Draw(e.Index);
            if (x.IsConst && e.Op == "random") r = Expr.C(x.Num('f') * u);
            else if (x.IsConst) r = Expr.C(Math.Truncate(x.Num('i') * u), 'i');
            else r = Expr.Node(e.Op, new[] { x }, e.Kind, e.Scope);
        }
        else if (e.Op is "random" or "randomi")
        {
            var x = Evaluate(e.Args[0], env, curves, rec, memo, free);
            if (x.IsConst && e.Op == "random")
            {
                if (double.IsFinite(x.Num('f'))) rec.Randoms.Add((0.0, x.Num('f')));   // ranges listed only when finite
                r = Expr.C(x.Num('f') * 0.5);
            }
            else if (x.IsConst) { double xi = x.Num('i'); rec.Randoms.Add((0.0, xi)); r = Expr.C(Math.Truncate(xi / 2), 'i'); }
            else r = Expr.Node(e.Op, new[] { x }, e.Kind, e.Scope);
        }
        else if (e.Op == "out")
        {
            var call = e.Args[0];
            r = e;
            if (curves.TryGetValue(call.Name, out var di) && call.Args.Length == 1)
            {
                var t = Evaluate(call.Args[0], env, curves, rec, memo, free);
                if (t.IsConst)
                {
                    var vals = Curves.Sample(di, t.Num('f'));
                    if (vals != null && vals.Length > 0 && e.Index < vals.Length) r = Expr.C(vals[e.Index]);
                }
            }
            else if (call.Field != null && e.Index < 3)
            {   // vector field: sampled when the position folds
                var p = EvaluateAll(call.Args, env, curves, rec, memo, free);
                if (p.All(x => x.IsConst))
                {
                    var vals = call.Field.Sample(p.Select(x => x.Num('f')).ToArray());
                    if (vals != null) { r = Expr.C(vals[e.Index]); rec.Field = true; }
                }
            }
        }
        else if (e.Op == "call") r = e;
        else r = Folder.Fold(e.Op, EvaluateAll(e.Args, env, curves, rec, memo, free), e.Scope);
        memo[e] = r;
        return r;
    }

    static Expr[] EvaluateAll(Expr[] args, IReadOnlyDictionary<string, EnvValue> env, IReadOnlyDictionary<string, JObject> curves,
                              Record rec, Dictionary<Expr, Expr> memo, AgeFree free)
    {   // a plain loop: this runs for every operation of an effect at every age
        var r = new Expr[args.Length];
        for (int i = 0; i < r.Length; i++) r[i] = Evaluate(args[i], env, curves, rec, memo, free);
        return r;
    }
}

/// <summary>Which parts of an update script are the same at every age of a particle: they read no age, no time, no value the
/// update script carries from frame to frame, and make no random draw. Memo keeps their results for one particle.</summary>
public sealed class AgeFree
{
    readonly Dictionary<Expr, bool> known;
    readonly Func<string, bool> varies;
    readonly bool draws;
    public readonly Dictionary<Expr, Expr> Memo = new(ReferenceEqualityComparer.Instance);

    /// <summary>known: shared by the particles of an emitter (the answer depends on the script only).</summary>
    public AgeFree(Dictionary<Expr, bool> known, Func<string, bool> varies, bool draws) { this.known = known; this.varies = varies; this.draws = draws; }

    public bool Is(Expr e)
    {
        if (e.IsConst) return true;
        if (known.TryGetValue(e, out var k)) return k;
        bool r = e.Op == "v" ? !varies(e.Name) : !(draws && (e.Op is "random" or "randomi"));
        if (r) foreach (var a in e.Args) if (!Is(a)) { r = false; break; }
        return known[e] = r;
    }
}

/// <summary>Input values in two layers: the emitter's, shared by its particles, and on top those of one particle or age.</summary>
public sealed class LayeredEnv : IReadOnlyDictionary<string, EnvValue>
{
    public readonly Dictionary<string, EnvValue> Shared, Own = new();
    public LayeredEnv(Dictionary<string, EnvValue> shared) => Shared = shared;

    /// <summary>The same values, ready for more on top.</summary>
    public LayeredEnv Copy() => new LayeredEnv(Shared).Reset(this);
    public LayeredEnv Reset(LayeredEnv from)
    {
        Own.Clear();
        foreach (var (k, v) in from.Own) Own[k] = v;
        return this;
    }

    public EnvValue this[string key]
    {
        get => Own.TryGetValue(key, out var v) ? v : Shared[key];
        set => Own[key] = value;
    }
    public bool TryGetValue(string key, out EnvValue value) => Own.TryGetValue(key, out value) || Shared.TryGetValue(key, out value);
    public bool ContainsKey(string key) => Own.ContainsKey(key) || Shared.ContainsKey(key);
    public IEnumerator<KeyValuePair<string, EnvValue>> GetEnumerator() => Own.Concat(Shared.Where(p => !Own.ContainsKey(p.Key))).GetEnumerator();
    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    public IEnumerable<string> Keys => this.Select(p => p.Key);
    public IEnumerable<EnvValue> Values => this.Select(p => p.Value);
    public int Count => Own.Count + Shared.Keys.Count(k => !Own.ContainsKey(k));
}

/// <summary>One emitter: evaluates attribute keys ("f:Scale.x") at spawn and at the normalized ages.</summary>
public class AgeEvaluator
{
    readonly LayeredEnv env;
    readonly Outputs so, uo;
    readonly Dictionary<string, JObject> sc, uc;
    readonly AgeEval.Record rec = new();
    readonly Dictionary<Expr, Expr> memoS = new(ReferenceEqualityComparer.Instance);
    int tag;                        // v5 draws: 0 = spawn script, 1 + age index = update script
    readonly double t0;
    readonly double? e0;            // 5.5: emitter age at spawn of a list particle (null: the representative, age 0)
    readonly Func<Expr, char, JToken> number;
    readonly Func<double, double> shortF32;
    public readonly double Lifetime;
    public readonly string LifetimeFrom;
    /// <summary>Keys the last AtAges integrated frame by frame (sorted).</summary>
    public List<string> Integrated = new();
    public AgeEval.Record Rec => rec;

    public AgeEvaluator(string name, Dictionary<string, EnvValue> baseEnv, Outputs spawnOuts, Outputs updateOuts,
                        Dictionary<string, JObject> spawnCurves, Dictionary<string, JObject> updateCurves,
                        Func<Expr, char, JToken> number, Func<double, double> shortF32,
                        Dictionary<string, EnvValue> particle = null, Func<int, int, double> draw = null,
                        Dictionary<string, EnvValue> shared = null)
    {   // shared: AgeEval.Env(name, baseEnv), made once for many particles
        // v5: particle = env values of one particle (indices, seeds, spawn info); draw(tag, pc) -> [0, 1)
        env = new LayeredEnv(shared ?? AgeEval.Env(name, baseEnv));
        envA = new LayeredEnv(env.Shared); envB = new LayeredEnv(env.Shared);
        if (particle != null) foreach (var (k, v) in particle) env[k] = v;
        t0 = env[AgeEval.EngineTime].Value;     // system age at spawn (the spawn script's Engine.Time)
        // 5.5: a list particle's emitter age runs on from its spawn value; the representative keeps age 0
        e0 = particle != null && particle.TryGetValue(AgeEval.EmitterAgeInputs[0], out var ea0) ? (double?)ea0.Value : null;
        so = spawnOuts; uo = updateOuts; sc = spawnCurves; uc = updateCurves;
        this.number = number; this.shortF32 = shortF32;
        if (draw != null) rec.Draw = pc => draw(tag, pc);
        free = new AgeFree(Known(updateOuts, draw != null), Varies, draw != null);
        var lt = so.Get("f:Lifetime");
        var lv = lt != null ? number(SpawnEval(lt), 'f') : JValue.CreateNull();
        if (lv.Type != JTokenType.Null && (double)lv > 0) { Lifetime = (double)lv; LifetimeFrom = "spawn"; }
        else { Lifetime = 1.0; LifetimeFrom = "assumed 1"; }
    }

    readonly AgeFree free;          // for AtAges / Integrate: every In.* there is either a spawn value or carried by the update

    [ThreadStatic] static System.Runtime.CompilerServices.ConditionalWeakTable<Outputs, Dictionary<Expr, bool>[]> knownOf;
    static Dictionary<Expr, bool> Known(Outputs update, bool draws)
    {
        knownOf ??= new();
        var two = knownOf.GetValue(update, _ => new Dictionary<Expr, bool>[2]);
        return two[draws ? 1 : 0] ??= new Dictionary<Expr, bool>(ReferenceEqualityComparer.Instance);
    }

    [ThreadStatic] static System.Runtime.CompilerServices.ConditionalWeakTable<Expr, SortedSet<string>> inputsOf;
    /// <summary>Folder.Inputs of a script's expression, listed once (every particle and value asks again). Read only.</summary>
    static SortedSet<string> InputsOf(Expr e) => (inputsOf ??= new()).GetValue(e, Folder.Inputs);

    bool Varies(string name) =>
        name.Contains("PREV_") || name == AgeEval.EngineTime || AgeEval.AgeState.Contains(name) || Array.IndexOf(AgeEval.EmitterAgeInputs, name) >= 0 || StateKey(name) != null;

    /// <summary>Spawn-script values: draws with tag 0, whichever age asks for them.</summary>
    Expr SpawnEval(Expr e)
    {
        int t = tag;
        tag = 0;
        var r = AgeEval.Evaluate(e, env, sc, rec, memoS);
        tag = t;
        return r;
    }

    public Expr Spawn(string key)
    {
        var e = so.Get(key);
        return e == null ? null : SpawnEval(e);
    }

    /// <summary>5.6: an update-script expression on one update frame: In.* = the spawn values (as AtAges), In.Age = age
    /// (before the frame's step), extra inputs on top; draws with the given tag.</summary>
    public Expr EvalUpdate(Expr e, double age, IReadOnlyDictionary<string, EnvValue> extra, int drawTag)
    {
        var x = env.Copy();
        foreach (var n in InputsOf(e))
        {
            if (!n.StartsWith("In.") || AgeEval.AgeState.Contains(n)) continue;
            foreach (var kd in new[] { "f:", "i:" })
            {
                if (!so.Has(kd + n.Substring(3))) continue;
                var s = Spawn(kd + n.Substring(3));
                if (s.IsConst) x[n] = new EnvValue(s.Num(kd == "f:" ? 'f' : 'i'), kd == "i:");
                break;
            }
        }
        x["In.Age"] = new EnvValue(age, false);
        x["In.Lifetime"] = new EnvValue(Lifetime, false);
        x["In.NormalizedAge"] = new EnvValue(age / Lifetime, false);
        x[AgeEval.EngineTime] = new EnvValue(t0 + age + AgeEval.DeltaTime, false);
        if (e0 is { } eAge) foreach (var an in AgeEval.EmitterAgeInputs) x[an] = new EnvValue(eAge + age + AgeEval.DeltaTime, false);
        if (extra != null) foreach (var (k, v) in extra) x[k] = v;
        int t = tag;
        tag = drawTag;
        var r = AgeEval.Evaluate(e, x, uc, rec, new Dictionary<Expr, Expr>(ReferenceEqualityComparer.Instance));
        tag = t;
        return r;
    }

    // The tables of one frame, reused for the next: fresh ones for every frame kept the memory clean-up busier than the maths.
    readonly LayeredEnv envA, envB;
    readonly Dictionary<Expr, Expr> memoA = new(ReferenceEqualityComparer.Instance), memoB = new(ReferenceEqualityComparer.Instance);

    LayeredEnv Reset(LayeredEnv d) => d.Reset(env);

    Expr Updated(string key)
    {
        var u = uo.Get(key);
        return u != null && !(u.Op == "v" && u.Name == "In." + key.Substring(2)) ? u : null;
    }

    /// <summary>key -> one expression per normalized age. The update script's In.* come from the spawn values.</summary>
    public Dictionary<string, List<Expr>> AtAges(string[] keys, SortedDictionary<string, List<JToken>> curveIn = null, (double a, int tag)[] ages = null)
    {
        ages ??= AgeEval.EvalAges();
        var state = new Dictionary<string, EnvValue>();
        foreach (var key in keys)
        {
            var u = Updated(key);
            if (u == null) continue;
            foreach (var n in InputsOf(u))
            {
                if (!n.StartsWith("In.") || state.ContainsKey(n)) continue;
                foreach (var kd in new[] { "f:", "i:" })
                {
                    if (!so.Has(kd + n.Substring(3))) continue;
                    var s = Spawn(kd + n.Substring(3));
                    if (s.IsConst) state[n] = new EnvValue(s.Num(kd == "f:" ? 'f' : 'i'), kd == "i:");
                    break;
                }
            }
        }
        var outMap = keys.ToDictionary(k => k, _ => new List<Expr>());
        var stateful = Stateful(keys);
        var snaps = stateful.Count > 0 ? Integrate(stateful, ages) : null;
        Integrated = stateful.OrderBy(k => k, StringComparer.Ordinal).ToList();
        for (int ai = 0; ai < ages.Length; ai++)
        {
            double a = ages[ai].a;
            tag = ages[ai].tag;
            var e = Reset(envA);
            foreach (var (k, v) in state) e[k] = v;
            e["In.Age"] = new EnvValue(a * Lifetime - AgeEval.DeltaTime, false);
            e["In.Lifetime"] = new EnvValue(Lifetime, false);
            e["In.NormalizedAge"] = new EnvValue(a, false);
            e[AgeEval.EngineTime] = new EnvValue(t0 + a * Lifetime, false);
            if (e0 is { } eAge) foreach (var an in AgeEval.EmitterAgeInputs) e[an] = new EnvValue(eAge + a * Lifetime, false);
            var memo = memoA; memo.Clear();
            var seenCalls = new HashSet<string>(StringComparer.Ordinal);
            LayeredEnv ie = null;
            Dictionary<Expr, Expr> imemo = null;
            if (snaps != null)
            {   // integrated keys: the state of the frame before this age
                ie = Reset(envB);
                foreach (var (k, v) in snaps[ai]) ie[k] = v;
                ie["In.Age"] = new EnvValue(a * Lifetime - AgeEval.DeltaTime, false);
                ie["In.Lifetime"] = new EnvValue(Lifetime, false);
                ie["In.NormalizedAge"] = new EnvValue(a, false);
                ie[AgeEval.EngineTime] = new EnvValue(t0 + a * Lifetime, false);
                if (e0 is { } eAge2) foreach (var an in AgeEval.EmitterAgeInputs) ie[an] = new EnvValue(eAge2 + a * Lifetime, false);
                imemo = memoB; imemo.Clear();
            }
            foreach (var key in keys)
            {
                var u = Updated(key);
                if (u != null && stateful.Contains(key))
                {
                    outMap[key].Add(AgeEval.Evaluate(u, ie, uc, rec, imemo, free));
                    if (curveIn != null)
                        foreach (var c in CurveCalls(u, new HashSet<Expr>(ReferenceEqualityComparer.Instance)))
                        {
                            if (c.Args.Length == 0 || !seenCalls.Add(c.Name)) continue;
                            if (!curveIn.TryGetValue(c.Name, out var l)) curveIn[c.Name] = l = new List<JToken>();
                            l.Add(number(AgeEval.Evaluate(c.Args[0], ie, uc, rec, imemo, free), 'f'));
                        }
                    continue;
                }
                outMap[key].Add(u != null ? AgeEval.Evaluate(u, e, uc, rec, memo, free) : Spawn(key));
                if (curveIn != null && u != null)
                    foreach (var c in CurveCalls(u, new HashSet<Expr>(ReferenceEqualityComparer.Instance)))
                    {
                        if (c.Args.Length == 0 || !seenCalls.Add(c.Name)) continue;
                        if (!curveIn.TryGetValue(c.Name, out var l)) curveIn[c.Name] = l = new List<JToken>();
                        l.Add(number(AgeEval.Evaluate(c.Args[0], e, uc, rec, memo, free), 'f'));
                    }
            }
        }
        return outMap;
    }

    /// <summary>'In.X' -> the update output key of X when the update script writes X (not a pass-through), else null.</summary>
    string StateKey(string name)
    {
        if (!name.StartsWith("In.") || AgeEval.AgeState.Contains(name)) return null;
        foreach (var kd in new[] { "f:", "i:" })
            if (Updated(kd + name.Substring(3)) != null) return kd + name.Substring(3);
        return null;
    }

    /// <summary>Keys whose update expression reads state the update script itself carries from frame to frame (In.Position of
    /// an integrated Position, In.Velocity ...; not the age): these are integrated, the others stay one step.</summary>
    HashSet<string> Stateful(string[] keys) =>
        new(keys.Where(k => Updated(k) != null && InputsOf(Updated(k)).Any(n => StateKey(n) != null)), StringComparer.Ordinal);

    /// <summary>The particle update run frame by frame (DeltaTime) from the spawn values for the state the keys read
    /// (transitively). -> one In.* state per normalized age: the state after the frames before that age (its last update is
    /// done by AtAges with the age values of the stateless rule). Same as niagara_vm.py AgeEvaluator._integrate.</summary>
    List<Dictionary<string, EnvValue>> Integrate(HashSet<string> keys, (double a, int tag)[] ages)
    {
        var need = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var todo = new Stack<string>(keys.OrderBy(k => k, StringComparer.Ordinal));
        while (todo.Count > 0)
            foreach (var n in InputsOf(Updated(todo.Pop())))
            {
                var sk = StateKey(n);
                if (sk != null && !need.ContainsKey(n)) { need[n] = sk; todo.Push(sk); }
            }
        var state = new Dictionary<string, EnvValue>();
        var names = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var k in keys.Concat(need.Values)) names.UnionWith(InputsOf(Updated(k)));
        foreach (var n in names)
        {
            if (!n.StartsWith("In.") || AgeEval.AgeState.Contains(n)) continue;
            foreach (var kd in new[] { "f:", "i:" })
            {
                if (!so.Has(kd + n.Substring(3))) continue;
                var s = Spawn(kd + n.Substring(3));
                if (s.IsConst) state[n] = new EnvValue(s.Num(kd == "f:" ? 'f' : 'i'), kd == "i:");
                break;
            }
        }
        // the frame-by-frame run depends on the carried values only: made once per set of them
        string runKey = string.Join(";", need.Keys);
        if (!runs.TryGetValue(runKey, out var run)) runs[runKey] = run = new Run(state);
        var at = Carry(need, run, ages);
        rec.Integrated = true;
        return at.Select(s =>
        {
            var d = new Dictionary<string, EnvValue>(state);
            foreach (var n in need.Keys) if (s.TryGetValue(n, out var v)) d[n] = v; else d.Remove(n);
            return d;
        }).ToList();
    }

    /// <summary>A frame-by-frame run so far: the state after each frame (0 = the start values) and the age reached.</summary>
    sealed class Run
    {
        public readonly List<Dictionary<string, EnvValue>> After = new();
        public double? Age;
        public Run(Dictionary<string, EnvValue> start) => After.Add(start);
    }
    readonly Dictionary<string, Run> runs = new(StringComparer.Ordinal);

    /// <summary>The state after the frames before each age; the run goes on from where an earlier call left it.</summary>
    List<Dictionary<string, EnvValue>> Carry(SortedDictionary<string, string> need, Run run, (double a, int tag)[] ages)
    {
        var state = new Dictionary<string, EnvValue>(run.After[^1]);
        var a0 = so.Has("f:Age") ? Spawn("f:Age") : null;
        double age0 = a0 != null && a0.IsConst && double.IsFinite(a0.Num('f')) ? a0.Num('f') : 0.0;
        double age = run.Age ?? age0;
        int step = run.After.Count - 1;
        var snaps = new List<Dictionary<string, EnvValue>>();
        foreach (var (a, _) in ages)
        {
            int n = Math.Max(0, (int)Math.Min(AgeEval.IntegrateMaxSteps, Math.Floor((a * Lifetime - AgeEval.DeltaTime - age0) / AgeEval.DeltaTime + 0.5)));
            while (step < n)
            {
                var e = Reset(envA);
                foreach (var (k, v) in state) e[k] = v;
                e["In.Age"] = new EnvValue(age, false);
                e["In.Lifetime"] = new EnvValue(Lifetime, false);
                e["In.NormalizedAge"] = new EnvValue(age / Lifetime, false);
                e[AgeEval.EngineTime] = new EnvValue(t0 + age + AgeEval.DeltaTime, false);
                if (e0 is { } eAge) foreach (var an in AgeEval.EmitterAgeInputs) e[an] = new EnvValue(eAge + age + AgeEval.DeltaTime, false);
                tag = AgeEval.IntegrateTag + step;      // update-script draws of the in-between frames
                var memo = memoA; memo.Clear();
                var next = need.Select(p => (name: p.Key, kd: p.Value[0], v: number(AgeEval.Evaluate(uo.Get(p.Value), e, uc, rec, memo, free), p.Value[0]))).ToList();
                foreach (var (name, kd, v) in next)
                {
                    if (v.Type == JTokenType.Null) state.Remove(name);
                    else state[name] = new EnvValue((double)v, kd == 'i');
                }
                age += AgeEval.DeltaTime;
                step++;
                run.After.Add(new Dictionary<string, EnvValue>(state));
                run.Age = age;
            }
            snaps.Add(run.After[n]);
        }
        return snaps;
    }

    /// <summary>Curve call nodes (labels in uc) inside e, in first-visit order. Same as niagara_vm.py _curve_calls.</summary>
    List<Expr> CurveCalls(Expr e, HashSet<Expr> seen)
    {
        var r = new List<Expr>();
        if (e == null || !seen.Add(e)) return r;
        if (e.Op == "call" && uc.ContainsKey(e.Name)) r.Add(e);
        foreach (var a in e.Args) r.AddRange(CurveCalls(a, seen));
        return r;
    }

    static readonly string[] EmitterAgeInputs = AgeEval.EmitterAgeInputs;
    public const string EmitterAgeNote = "atEmitterAge (5.4): curves of the attribute whose input reads the emitter age, sampled at emitter ages " +
                                         "0 .. horizon at the frame step (horizon: the loop, at most the schedule window of 10 s) (the other inputs as the representative particle at spawn); atAge " +
                                         "evaluates them at emitter age 0 only (the representative particle), so the addon multiplies these in on Scene Time; 5.5: particles.list and its tables evaluate each particle at its own emitter age (the emitter age on its spawn frame + its particle age), so these factors are already in the list values";

    static List<Expr> CurveCallsIn(Expr e, Dictionary<string, JObject> curves, HashSet<Expr> seen)
    {
        var r = new List<Expr>();
        if (e == null || !seen.Add(e)) return r;
        if (e.Op == "call" && curves.ContainsKey(e.Name)) r.Add(e);
        foreach (var a in e.Args) r.AddRange(CurveCallsIn(a, curves, seen));
        return r;
    }

    /// <summary>5.4: [{curve, inputs, ages, values}] for the curve calls in the keys' spawn / update expressions whose input
    /// reads Engine.Emitter.Age (niagara_vm.py emitter_age_curves); horizon() asked only when such a curve exists.</summary>
    public JArray EmitterAgeCurves(string[] keys, Func<double?> horizon)
    {
        var outA = new JArray(); var seen = new HashSet<string>(StringComparer.Ordinal);
        List<double> ages = null;
        foreach (var key in keys)
            foreach (var (src, curves) in new[] { (so.Get(key), sc), (uo.Get(key), uc) })
                foreach (var c in CurveCallsIn(src, curves, new HashSet<Expr>(ReferenceEqualityComparer.Instance)))
                {
                    if (seen.Contains(c.Name) || c.Args.Length != 1) continue;
                    var ins = Folder.Inputs(c.Args[0]);
                    string nm = EmitterAgeInputs.FirstOrDefault(ins.Contains);
                    if (nm == null) continue;
                    seen.Add(c.Name);
                    if (ages == null)
                    {
                        int frames = (int)Math.Ceiling((horizon() ?? 2.0) / AgeEval.DeltaTime - 1e-6);
                        ages = Enumerable.Range(0, frames + 1).Select(f => f * AgeEval.DeltaTime).ToList();
                    }
                    var vals = new JArray(); bool ok = true;
                    foreach (var a in ages)
                    {
                        var e2 = new Dictionary<string, EnvValue>(env);
                        foreach (var n in EmitterAgeInputs) e2[n] = new EnvValue(a, false);
                        var t = AgeEval.Evaluate(c.Args[0], e2, curves, new AgeEval.Record(), new Dictionary<Expr, Expr>(ReferenceEqualityComparer.Instance));
                        var v = t.IsConst ? Curves.Sample(curves[c.Name], t.Num('f')) : null;
                        if (v == null) { ok = false; break; }
                        vals.Add(new JArray(v.Select(x => (JToken)shortF32(Bits.F32(Bits.OfFloat(x))))));
                    }
                    outA.Add(new JObject
                    {
                        ["curve"] = c.Name, ["inputs"] = new JArray(ins),
                        ["ages"] = new JArray(ages.Select(a => (JToken)shortF32(Bits.F32(Bits.OfFloat(a))))),
                        ["values"] = ok ? vals : JValue.CreateNull(),
                    });
                }
        return outA;
    }

    /// <summary>Adds "atAge" {spawn, values, inputsLeft, curveInputs} to a non-constant attribute object.</summary>
    public void AddAtAge(JObject entry, char kind, string[] comps)
    {
        string attr = (string)entry["attribute"];
        var keys = comps.Select(c => $"{kind}:{attr}{(c != "" ? "." + c : "")}").ToArray();
        var spawn = keys.Select(Spawn).ToArray();
        var curveIn = new SortedDictionary<string, List<JToken>>(StringComparer.Ordinal);
        var ages = AtAges(keys, curveIn);
        var left = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var e in spawn.Concat(keys.SelectMany(k => ages[k])))
            if (e != null && number(e, kind).Type == JTokenType.Null) left.UnionWith(Folder.Inputs(e));
        var values = new JArray();
        for (int i = 0; i < AgeEval.NormalizedAges.Length; i++) values.Add(new JArray(keys.Select(k => number(ages[k][i], kind))));
        entry["atAge"] = new JObject
        {
            ["spawn"] = new JArray(spawn.Select(e => number(e, kind))), ["values"] = values, ["inputsLeft"] = new JArray(left),
        };
        var full = new JObject();
        foreach (var (k, v) in curveIn) if (v.Count == AgeEval.NormalizedAges.Length) full[k] = new JArray(v);
        if (full.Count > 0) entry["atAge"]["curveInputs"] = full;
        if (Integrated.Count > 0) entry["atAge"]["integrated"] = new JArray(Integrated.Select(k => k.Substring(2)));
    }

    /// <summary>tables: the keys at n dense ages (AgeEval.DenseAges) with the same rules as AtAges -> base64 of n x keys.Length
    /// float32 little-endian, row-major, NaN (0x7FC00000) where a component stays symbolic. What the evaluator records
    /// (randoms, flags, the integrated keys) is left as AtAges left it, so the transforms file does not change. Same as
    /// niagara_vm.py AgeEvaluator.table.</summary>
    public string Table(string[] keys, char kind, int n) => Table(AtDenseAges(keys, n), keys, kind);

    /// <summary>The keys at n dense ages, for Table: many keys together share the parts they have in common.</summary>
    public Dictionary<string, List<Expr>> AtDenseAges(string[] keys, int n)
    {
        var randoms = rec.Randoms.ToList();
        var (hash, owner, integrated, field, time, lod) = (rec.Hash, rec.Owner, rec.Integrated, rec.Field, rec.Time, rec.Lod);
        int savedTag = tag;
        var savedIntegrated = Integrated;
        try { return AtAges(keys, null, AgeEval.DenseAges(n)); }
        finally
        {
            rec.Randoms.Clear(); foreach (var r in randoms) rec.Randoms.Add(r);
            (rec.Hash, rec.Owner, rec.Integrated, rec.Field, rec.Time, rec.Lod) = (hash, owner, integrated, field, time, lod);
            tag = savedTag;
            Integrated = savedIntegrated;
        }
    }

    public string Table(Dictionary<string, List<Expr>> vals, string[] keys, char kind)
    {
        int rows = keys.Length > 0 ? vals[keys[0]].Count : 0;
        var buf = new byte[rows * keys.Length * 4];
        int o = 0;
        for (int i = 0; i < rows; i++)
            foreach (var k in keys)
            {
                var v = number(vals[k][i], kind);
                int bits = v.Type == JTokenType.Null ? 0x7FC00000 : BitConverter.SingleToInt32Bits((float)(double)v);
                BitConverter.TryWriteBytes(buf.AsSpan(o, 4), bits);   // little-endian on every platform .NET targets here
                o += 4;
            }
        return Convert.ToBase64String(buf);
    }

    public JObject Summary() => new()
    {
        ["lifetime"] = shortF32(Bits.F32(Bits.OfFloat(Lifetime))), ["lifetimeFrom"] = LifetimeFrom,
        ["randoms"] = new JArray(rec.Randoms.Select(p => new JArray(shortF32(Bits.F32(Bits.OfFloat(p.lo))), shortF32(Bits.F32(Bits.OfFloat(p.hi)))))),
        ["seededRandom"] = rec.Hash,
    };
}
