using System.Numerics;
using System.Text;
using Newtonsoft.Json.Linq;

namespace WuwaExtract.Niagara;

// Niagara VectorVM reader with constant folding (UE 4.26 cooked NiagaraSystem JSON, as CUE4Parse / FModel serialise it).
// C# port of Build\tools\niagara_vm.py; same opcode table, constant-buffer layout and folding rules. The encoding and
// its confidence are documented in NIAGARA_VM.md. No console I/O here.
//
// The big picture, for a reader new to this:
//   A Niagara emitter's particle logic is compiled to bytecode for a small "vector VM". A cooked game keeps only that
//   bytecode plus a pool of constants ("literals"); the friendly module parameters are gone. To recover, say, the
//   particle scale we run the bytecode *symbolically*: instead of numbers, registers hold expression trees (Expr).
//   An instruction whose inputs are all known numbers is computed right away ("folded"); anything that depends on
//   runtime data (random, particle inputs, engine values) stays an expression. What the script writes to the
//   particle attributes (Scale, MeshOrientation, ...) is then either a number or an expression we can describe.

/// <summary>Bytecode problems (unknown opcode, truncated stream). Caught per script by the transforms builder.</summary>
public class DecodeException : Exception { public DecodeException(string m) : base(m) { } }

/// <summary>Opcode names and how many operands each kind has. Order = UE 4.26 EVectorVMOp (byte value = index).</summary>
public static class Ops
{
    public static readonly string[] Names = (
        "done add sub mul div mad lerp rcp rsq sqrt neg abs exp exp2 log log2 sin cos tan asin acos atan atan2 " +
        "ceil floor fmod frac trunc clamp min max pow round sign step random noise cmplt cmple cmpgt cmpge cmpeq cmpneq select " +
        "addi subi muli divi clampi mini maxi absi negi signi randomi cmplti cmplei cmpgti cmpgei cmpeqi cmpneqi " +
        "bit_and bit_or bit_xor bit_not bit_lshift bit_rshift logic_and logic_or logic_xor logic_not f2i i2f f2b b2f i2b b2i " +
        "inputdata_float inputdata_int32 inputdata_half inputdata_noadvance_float inputdata_noadvance_int32 inputdata_noadvance_half " +
        "outputdata_float outputdata_int32 outputdata_half acquireindex external_func_call exec_index noise2D noise3D " +
        "enter_stat_scope exit_stat_scope update_id acquire_id").Split(' ', StringSplitOptions.RemoveEmptyEntries);

    static readonly string[] Unary = "rcp rsq sqrt neg abs exp exp2 log log2 sin cos tan asin acos atan ceil floor frac trunc round sign random noise absi negi signi randomi bit_not logic_not f2i i2f f2b b2f i2b b2i".Split(' ');
    static readonly string[] Binary = "add sub mul div atan2 fmod min max pow step cmplt cmple cmpgt cmpge cmpeq cmpneq addi subi muli divi mini maxi cmplti cmplei cmpgti cmpgei cmpeqi cmpneqi bit_and bit_or bit_xor bit_lshift bit_rshift logic_and logic_or logic_xor noise2D".Split(' ');
    static readonly string[] Ternary = "mad lerp clamp select clampi noise3D".Split(' ');

    /// <summary>Arithmetic ops: name -> operand count. Their encoding is op, type byte, args (u16 each), dst (u16).</summary>
    public static readonly Dictionary<string, int> Arity = Unary.Select(n => (n, 1)).Concat(Binary.Select(n => (n, 2)))
        .Concat(Ternary.Select(n => (n, 3))).ToDictionary(p => p.Item1, p => p.Item2);

    /// <summary>Ops whose result is an int (or bool, which is an int: true = -1).</summary>
    public static readonly HashSet<string> IntOps = new("addi subi muli divi clampi mini maxi absi negi signi randomi bit_and bit_or bit_xor bit_not bit_lshift bit_rshift logic_and logic_or logic_xor logic_not i2f i2b".Split(' '));

    public const int ExtRegBit = 0x8000;  // external-function input: register when set, constant-buffer offset otherwise
    public const int ExtNoOut = 0xFFFF;   // external-function output discarded
}

/// <summary>One decoded instruction. Args are register numbers or constant byte offsets (see IsConst).</summary>
public class Ins
{
    public int Pc; public string Op; public int Types; public int[] Args = Array.Empty<int>();
    public int Dst = -1;            // destination register (or component index for outputdata)
    public int[] Dsts;              // external_func_call: one per output
    public int DataSet, Index;      // inputdata: dataset + component; outputdata: dataset + index register
    public int Func;                // external_func_call: index into CalledVMExternalFunctions
    public bool IsConst(int k) => ((Types >> k) & 1) != 0;   // type byte: bit k set = operand k is a constant
}

public static class Decoder
{
    /// <summary>Bytecode -> instructions. Operands are little-endian u16. Throws DecodeException on anything unexpected,
    /// so a successful decode (ending in 'done' at the last byte) is itself a check of the opcode table.</summary>
    public static List<Ins> Decode(byte[] bc, JArray extFuncs)
    {
        var outList = new List<Ins>();
        int i = 0, n = bc.Length;
        int U16()
        {
            if (i + 2 > n) throw new DecodeException($"truncated at {i}");
            int v = bc[i] | bc[i + 1] << 8; i += 2; return v;
        }
        while (i < n)
        {
            int pc = i, code = bc[i++];
            if (code >= Ops.Names.Length) throw new DecodeException($"unknown opcode {code} at {pc}");
            string op = Ops.Names[code];
            var ins = new Ins { Pc = pc, Op = op };
            if (op == "done") { outList.Add(ins); break; }
            if (Ops.Arity.TryGetValue(op, out int ar))
            {
                ins.Types = bc[i++];
                ins.Args = new int[ar];
                for (int k = 0; k < ar; k++) ins.Args[k] = U16();
                ins.Dst = U16();
            }
            else if (op.StartsWith("inputdata")) { ins.DataSet = U16(); ins.Index = U16(); ins.Dst = U16(); }
            else if (op.StartsWith("outputdata"))
            {
                ins.Types = bc[i++];
                ins.DataSet = U16(); ins.Index = U16();
                ins.Args = new[] { U16() };     // source: register or constant
                ins.Dst = U16();                // component index in the dataset
            }
            else if (op == "acquireindex") { ins.Types = bc[i++]; ins.DataSet = U16(); ins.Args = new[] { U16() }; ins.Dst = U16(); }
            else if (op == "exec_index") ins.Dst = U16();
            else if (op == "enter_stat_scope") { ins.Types = 1; ins.Args = new[] { U16() }; }   // a literal: index into StatScopes
            else if (op == "exit_stat_scope") { }
            else if (op is "update_id" or "acquire_id") { U16(); U16(); U16(); }                // not interpreted
            else if (op == "external_func_call")
            {
                int f = bc[i++];
                if (f >= extFuncs.Count) throw new DecodeException($"external function {f} not in CalledVMExternalFunctions at {pc}");
                var fn = (JObject)extFuncs[f];
                int nin = (fn["InputParamLocations"] as JArray)?.Count ?? 0;
                int nout = (int)(fn["NumOutputs"] ?? 0);
                ins.Func = f;
                ins.Args = new int[nin]; for (int k = 0; k < nin; k++) ins.Args[k] = U16();
                ins.Dsts = new int[nout]; for (int k = 0; k < nout; k++) ins.Dsts[k] = U16();
            }
            else throw new DecodeException($"no decoder for {op} at {pc}");
            outList.Add(ins);
        }
        if (i != n) throw new DecodeException($"{n - i} trailing bytes");
        if (outList.Count == 0 || outList[^1].Op != "done") throw new DecodeException("no done");
        return outList;
    }
}

/// <summary>Niagara types -> their 32-bit components. Floats and ints are stored in separate dataset tables.</summary>
public static class NiagaraTypes
{
    static (string, char)[] M4() => Enumerable.Range(0, 16).Select(k => ($"m{k / 4}{k % 4}", 'f')).ToArray();
    static readonly Dictionary<string, (string name, char kind)[]> Structs = new()
    {
        ["NiagaraFloat"] = new[] { ("", 'f') }, ["NiagaraInt32"] = new[] { ("", 'i') }, ["NiagaraBool"] = new[] { ("", 'i') },
        ["Vector2D"] = new[] { ("x", 'f'), ("y", 'f') }, ["Vector"] = new[] { ("x", 'f'), ("y", 'f'), ("z", 'f') },
        ["Vector4"] = new[] { ("x", 'f'), ("y", 'f'), ("z", 'f'), ("w", 'f') }, ["Quat"] = new[] { ("x", 'f'), ("y", 'f'), ("z", 'f'), ("w", 'f') },
        ["LinearColor"] = new[] { ("r", 'f'), ("g", 'f'), ("b", 'f'), ("a", 'f') },
        ["NiagaraSpawnInfo"] = new[] { ("Count", 'i'), ("InterpStartDt", 'f'), ("IntervalDt", 'f'), ("SpawnGroup", 'i') },
        ["NiagaraID"] = new[] { ("Index", 'i'), ("AcquireTag", 'i') },
        ["MeshTriCoordinate"] = new[] { ("Tri", 'i'), ("BaryCoord.x", 'f'), ("BaryCoord.y", 'f'), ("BaryCoord.z", 'f') },
        ["NiagaraRandInfo"] = new[] { ("Seed1", 'i'), ("Seed2", 'i'), ("Seed3", 'i') },
        ["Matrix"] = M4(), ["NiagaraMatrix"] = M4(),
    };

    /// <summary>TypeDef -> components. 'o' = object (data interface): no dataset storage. Throws KeyNotFoundException
    /// for a struct missing from the table (the Python tool raises KeyError at the same place).</summary>
    public static (string name, char kind)[] Components(JToken typeDef)
    {
        string name = (string)typeDef["ClassStructOrEnum"]["ObjectName"];
        int q = name.IndexOf('\'');
        string kind = q < 0 ? name : name.Substring(0, q);
        string shortName = q < 0 ? "" : name.Substring(q + 1).TrimEnd('\'');
        if (kind is "Enum" or "UserDefinedEnum") return new[] { ("", 'i') };
        if (kind == "Class") return new[] { ("", 'o') };
        if (Structs.TryGetValue(shortName, out var c)) return c;
        throw new KeyNotFoundException("unknown Niagara type " + name);
    }

    /// <summary>Attribute list -> (float component names, int component names), e.g. "Scale.x". This is the
    /// order the bytecode's component indices count in (FNiagaraDataSetCompiledData::BuildLayout).</summary>
    public static (List<string> floats, List<string> ints) DatasetLayout(JArray attributes)
    {
        var fl = new List<string>(); var il = new List<string>();
        foreach (var a in attributes ?? new JArray())
            foreach (var (comp, k) in Components(a["TypeDef"]))
            {
                if (k == 'o') continue;
                (k == 'f' ? fl : il).Add((string)a["Name"] + (comp != "" ? "." + comp : ""));
            }
        return (fl, il);
    }
}

/// <summary>Bit-level helpers. Registers are untyped 32-bit; floats are IEEE single precision.</summary>
public static class Bits
{
    public static double F32(uint bits) => BitConverter.Int32BitsToSingle((int)bits);
    public static int I32(uint bits) => (int)bits;
    public static uint OfFloat(double x) => (uint)BitConverter.SingleToInt32Bits((float)x);   // overflow -> +-inf, as Python
    public static uint OfInt(long x) => (uint)(x & 0xFFFFFFFF);
    /// <summary>Python's math.nan is a positive quiet NaN; double.NaN in .NET is negative. Use this where Python writes math.nan.</summary>
    public static readonly double PyNaN = BitConverter.Int64BitsToDouble(0x7FF8000000000000);
}

/// <summary>Expression node. Op "c" = constant (Bits), "v" = named input (Name), "call" = data-interface call
/// (Name = label, Args = inputs), "out" = output Index of a call, anything else = operator over Args.</summary>
public sealed class Expr
{
    public readonly string Op;
    public readonly Expr[] Args;
    public readonly uint BitsVal;       // "c"
    public readonly string Name;        // "v" and "call"
    public readonly int Index;          // "out"
    public readonly char Kind;          // 'f' or 'i': how a constant is read when nothing else says
    public string Scope;                // stat scope (module) that produced it; reported as writtenBy
    public FieldSampler Field;          // "call" of a vector field DI: sampled when its position folds (age evaluation)
    ulong? key;

    Expr(string op, Expr[] args, uint bits, string name, int index, char kind, string scope)
    { Op = op; Args = args ?? Array.Empty<Expr>(); BitsVal = bits; Name = name; Index = index; Kind = kind; Scope = scope; }

    public static Expr Const(uint bits, char kind = 'f') => new("c", null, bits, null, 0, kind, null);
    public static Expr C(double x, char kind = 'f') => Const(kind == 'f' ? Bits.OfFloat(x) : Bits.OfInt(TruncToLong(x)), kind);
    public static Expr Var(string name, char kind = 'f') => new("v", null, 0, name, 0, kind, null);
    public static Expr Call(string label, Expr[] args, string scope) => new("call", args, 0, label, 0, 'f', scope);
    public static Expr Out(Expr call, int k, string scope) => new("out", new[] { call }, 0, null, k, 'f', scope);
    public static Expr Node(string op, Expr[] args, char kind, string scope) => new(op, args, 0, null, 0, kind, scope);
    /// <summary>random / randomi with the instruction's pc in Index (not part of Key: the structure is the same).</summary>
    public static Expr Random(string op, Expr[] args, char kind, string scope, int pc) => new(op, args, 0, null, pc, kind, scope);

    public bool IsConst => Op == "c";
    public double Num(char kind) => kind == 'f' ? Bits.F32(BitsVal) : Bits.I32(BitsVal);

    /// <summary>Python int(x): truncation toward zero; fails on inf / NaN like Python does.</summary>
    public static long TruncToLong(double x)
    {
        if (!double.IsFinite(x)) throw new OverflowException("cannot convert non-finite float to int");
        double t = Math.Truncate(x);
        if (Math.Abs(t) < 9.0e18) return (long)t;
        return (long)(ulong)(new BigInteger(t) & 0xFFFFFFFF);   // only the low 32 bits are ever used
    }

    /// <summary>Structural hash, memoised. Two expressions with the same key are treated as the same value (used by
    /// lerp/select folding). PREV_ parameters hash like the current ones: the scene is static.</summary>
    public ulong Key()
    {
        if (key.HasValue) return key.Value;
        ulong h = 1469598103934665603UL;
        void Mix(ulong v) { h ^= v; h *= 1099511628211UL; h ^= h >> 29; }
        Mix(StrHash(Op));
        if (Op == "c") Mix(BitsVal);
        else if (Op == "out") Mix((ulong)Index + 0x9E3779B97F4A7C15UL);
        else if (Name != null) Mix(StrHash(Name.Replace("PREV_", "")));
        foreach (var a in Args) Mix(a.Key());
        key = h;
        return h;
    }

    static ulong StrHash(string s)
    {
        ulong h = 14695981039346656037UL;
        foreach (char ch in s) { h ^= ch; h *= 1099511628211UL; }
        return h;
    }
}

/// <summary>The constant table a script reads its constant operands from: one byte-offset space made of the engine
/// parameter block(s), the parameter store and the literals, back to back (layout in NIAGARA_VM.md).</summary>
public class ConstBuffer
{
    public const int EngineSize = 608;
    static readonly (string name, int start, int len)[] EngineBlocks = { ("Global", 0, 32), ("System", 32, 48), ("Owner", 80, 496), ("Emitter", 576, 32) };
    static readonly Dictionary<int, string> EngineNames = BuildEngineNames();

    // Tentative names (4.26 struct order checked against block sizes and usage frequency); '?' = unverified.
    static Dictionary<int, string> BuildEngineNames()
    {
        var d = new Dictionary<int, string>
        {
            [0] = "Engine.DeltaTime", [4] = "Engine.InverseDeltaTime", [8] = "Engine.Time?", [12] = "Engine.RealTime?",
            [576] = "Engine.Emitter.NumParticles?", [580] = "Engine.Emitter.TotalSpawnedParticles",
            [584] = "Engine.Emitter.SpawnCountScale?", [588] = "Engine.Emitter.Age?", [592] = "Engine.Emitter.RandomSeed?",
            [596] = "Engine.Emitter.InstanceSeed?",
        };
        string[] mats = { "LocalToWorld", "WorldToLocal", "LocalToWorldTransposed", "WorldToLocalTransposed", "LocalToWorldNoScale", "WorldToLocalNoScale" };
        for (int m = 0; m < mats.Length; m++)
            for (int k = 0; k < 16; k++) d[80 + 64 * m + 4 * k] = $"Engine.Owner.{mats[m]}.m{k / 4}{k % 4}?";
        string[] vecs = { "Rotation", "Position", "Velocity", "SystemXAxis", "SystemYAxis", "SystemZAxis", "Scale" };
        for (int m = 0; m < vecs.Length; m++)
            for (int k = 0; k < 4; k++) d[464 + 16 * m + 4 * k] = $"Engine.Owner.{vecs[m]}.{"xyzw"[k]}?";
        return d;
    }

    readonly List<(int start, int end, string label, string kind)> ranges = new();
    readonly Dictionary<int, JToken> storeNames = new();
    readonly int storeHalf;
    public readonly int LitStart;
    public readonly uint[] Literals;

    public ConstBuffer(string usage, JToken store, byte[] literals)
    {
        string u = usage.Split("::")[^1];
        int pd = (store?["ParameterData"] as JArray)?.Count ?? 0;
        foreach (var p in (store?["SortedParameterOffsets"] as JArray) ?? new JArray()) storeNames[(int)p["Offset"]] = p;
        int paramSize = store?["ParameterSize"]?.Type == JTokenType.Integer ? (int)store["ParameterSize"] : 0;
        int half = paramSize != 0 ? paramSize : pd / 2;
        if (u.StartsWith("System"))
        {   // system scripts: Global 32, then the store
            ranges.Add((0, 32, "Engine.Global", "engine"));
            ranges.Add((32, 32 + pd, "", "store"));
        }
        else if (u == "ParticleSpawnScriptInterpolated")
        {   // engine, store current half, engine PREV, store PREV half
            ranges.Add((0, EngineSize, "", "engine"));
            ranges.Add((EngineSize, EngineSize + half, "", "store"));
            ranges.Add((EngineSize + half, 2 * EngineSize + half, "PREV_", "engine"));
            ranges.Add((2 * EngineSize + half, 2 * EngineSize + pd, "", "store_prev"));
        }
        else
        {
            ranges.Add((0, EngineSize, "", "engine"));
            ranges.Add((EngineSize, EngineSize + pd, "", "store"));
        }
        LitStart = ranges[^1].end;
        Literals = new uint[literals.Length / 4];
        for (int k = 0; k < Literals.Length; k++) Literals[k] = BitConverter.ToUInt32(literals, 4 * k);
        storeHalf = u == "ParticleSpawnScriptInterpolated" ? half : 0;
    }

    /// <summary>Byte offset -> (true, literal bits) or (false, parameter name).</summary>
    public (bool isLiteral, uint bits, string name) Lookup(int off)
    {
        if (off >= LitStart)
        {
            int k = (off - LitStart) / 4;
            if ((off - LitStart) % 4 != 0 || k >= Literals.Length) return (false, 0, $"BAD_LITERAL+{off - LitStart}");
            return (true, Literals[k], null);
        }
        foreach (var (s, e, label, kind) in ranges)
        {
            if (!(s <= off && off < e)) continue;
            int r = off - s;
            if (kind == "engine")
            {
                if (label == "Engine.Global") return (false, 0, EngineNames.GetValueOrDefault(r, $"Engine.Global+{r}"));
                foreach (var (bn, bs, bl) in EngineBlocks)
                    if (bs <= r && r < bs + bl) return (false, 0, label + EngineNames.GetValueOrDefault(r, $"Engine.{bn}+{r - bs}"));
            }
            if (kind == "store") return (false, 0, StoreName(r));
            if (kind == "store_prev") return (false, 0, StoreName(r + storeHalf));
        }
        return (false, 0, $"CONST+{off}");
    }

    // the parameter with the largest offset <= r, plus the component inside it
    string StoreName(int r)
    {
        int bestOff = -1; JToken best = null;
        foreach (var (o, p) in storeNames)
            if (o <= r && (best == null || o > bestOff)) { bestOff = o; best = p; }
        if (best == null) return $"Store+{r}";
        var comps = NiagaraTypes.Components(best["TypeDef"]);
        int k = (r - bestOff) / 4;
        string name = (string)best["Name"];
        if (k < comps.Length) return name + (comps[k].name != "" ? "." + comps[k].name : "");
        return $"{name}+{r - bestOff}";
    }
}

/// <summary>Builds expression nodes, computing constants on the spot. Arithmetic follows the Python tool exactly
/// (double precision, then rounded to float32), including the cases where Python refuses to fold (overflow, inf input).</summary>
public static class Folder
{
    static readonly HashSet<string> FloatFn = new("add sub mul div mad lerp rcp rsq sqrt neg abs exp exp2 log log2 sin cos tan asin acos atan atan2 ceil floor fmod frac trunc clamp min max pow round sign step".Split(' '));
    static readonly HashSet<string> FCmp = new("cmplt cmple cmpgt cmpge cmpeq cmpneq".Split(' '));
    static readonly HashSet<string> IntFn = new("addi subi muli divi clampi mini maxi absi negi signi bit_and bit_or bit_xor bit_not bit_lshift bit_rshift logic_and logic_or logic_xor logic_not".Split(' '));
    static readonly HashSet<string> ICmp = new("cmplti cmplei cmpgti cmpgei cmpeqi cmpneqi".Split(' '));

    /// <summary>Thrown inside the constant evaluation where Python raises ValueError / OverflowError / ZeroDivisionError:
    /// the node then stays symbolic.</summary>
    sealed class NoFold : Exception { }

    // Python's min/max keep the first argument unless the second is strictly smaller/larger (matters for NaN).
    static double PyMin(double a, double b) => b < a ? b : a;
    static double PyMax(double a, double b) => b > a ? b : a;
    static long PyMin(long a, long b) => b < a ? b : a;
    static long PyMax(long a, long b) => b > a ? b : a;
    static double Finite(double x) => double.IsFinite(x) ? x : throw new NoFold();
    // Python's math.exp / ** raise OverflowError when finite inputs give an infinite result
    static double NoOverflow(double r, params double[] inputs) => double.IsInfinity(r) && inputs.All(double.IsFinite) ? throw new NoFold() : r;

    static double EvalFloat(string op, double[] x)
    {
        double a = x[0], b = x.Length > 1 ? x[1] : 0, c = x.Length > 2 ? x[2] : 0;
        switch (op)
        {
            case "add": return a + b;
            case "sub": return a - b;
            case "mul": return a * b;
            case "div": return b != 0 ? a / b : a != 0 ? (a < 0 ? double.NegativeInfinity : double.PositiveInfinity) : Bits.PyNaN;
            case "mad": return a * b + c;
            case "lerp": return a + (b - a) * c;
            case "rcp": return a != 0 ? 1 / a : double.PositiveInfinity;
            case "rsq": return a > 0 ? 1 / Math.Sqrt(a) : double.PositiveInfinity;
            case "sqrt": return a >= 0 ? Math.Sqrt(a) : Bits.PyNaN;
            case "neg": return -a;
            case "abs": return Math.Abs(a);
            case "exp": return NoOverflow(Math.Exp(a), a);
            case "exp2": return NoOverflow(Math.Pow(2, a), a);
            case "log": return a > 0 ? Math.Log(a) : double.NegativeInfinity;
            case "log2": return a > 0 ? Math.Log2(a) : double.NegativeInfinity;
            case "sin": return Math.Sin(double.IsInfinity(a) ? throw new NoFold() : a);
            case "cos": return Math.Cos(double.IsInfinity(a) ? throw new NoFold() : a);
            case "tan": return Math.Tan(double.IsInfinity(a) ? throw new NoFold() : a);
            case "asin": return Math.Asin(PyMax(-1, PyMin(1, a)));
            case "acos": return Math.Acos(PyMax(-1, PyMin(1, a)));
            case "atan": return Math.Atan(a);
            case "atan2": return Math.Atan2(a, b);
            // Python's ceil/floor/trunc/round return ints: no -0.0 and an error for inf / NaN
            case "ceil": return Math.Ceiling(Finite(a)) + 0.0;
            case "floor": return Math.Floor(Finite(a)) + 0.0;
            case "trunc": return Math.Truncate(Finite(a)) + 0.0;
            case "round": return Math.Round(Finite(a), MidpointRounding.ToEven) + 0.0;
            case "fmod": return b != 0 ? (double.IsInfinity(a) ? throw new NoFold() : a % b) : Bits.PyNaN;   // C# % = C fmod
            case "frac": return a - (Math.Floor(Finite(a)) + 0.0);
            case "clamp": return PyMin(PyMax(a, b), c);
            case "min": return PyMin(a, b);
            case "max": return PyMax(a, b);
            case "pow":
                if (!(a > 0))
                {   // Python: a ** b only when b is a whole number (int(b) fails on inf / NaN)
                    if (!double.IsFinite(b)) throw new NoFold();
                    if (b != Math.Truncate(b)) return Bits.PyNaN;
                    if (a == 0 && b < 0) throw new NoFold();          // ZeroDivisionError
                }
                return NoOverflow(Math.Pow(a, b), a, b);
            case "sign": return a > 0 ? 1.0 : a < 0 ? -1.0 : 0.0;
            case "step": return b >= a ? 1.0 : 0.0;
        }
        throw new InvalidOperationException(op);
    }

    static bool EvalFCmp(string op, double a, double b) => op switch
    {
        "cmplt" => a < b, "cmple" => a <= b, "cmpgt" => a > b, "cmpge" => a >= b, "cmpeq" => a == b, _ => a != b,
    };

    static bool EvalICmp(string op, long a, long b) => op switch
    {
        "cmplti" => a < b, "cmplei" => a <= b, "cmpgti" => a > b, "cmpgei" => a >= b, "cmpeqi" => a == b, _ => a != b,
    };

    static long EvalInt(string op, long[] x)
    {
        long a = x[0], b = x.Length > 1 ? x[1] : 0, c = x.Length > 2 ? x[2] : 0;
        return op switch
        {
            "addi" => a + b, "subi" => a - b, "muli" => a * b,
            "divi" => b != 0 ? (long)Math.Truncate((double)a / b) : 0,
            "clampi" => PyMin(PyMax(a, b), c), "mini" => PyMin(a, b), "maxi" => PyMax(a, b),
            "absi" => Math.Abs(a), "negi" => -a, "signi" => a > 0 ? 1 : a < 0 ? -1 : 0,
            "bit_and" => a & b, "bit_or" => a | b, "bit_xor" => a ^ b, "bit_not" => ~a,
            "bit_lshift" => a << (int)(b & 31), "bit_rshift" => a >> (int)(b & 31),
            "logic_and" => a & b, "logic_or" => a | b, "logic_xor" => a ^ b, "logic_not" => ~a,
            _ => throw new InvalidOperationException(op),
        };
    }

    /// <summary>Node for op(args): computed when every input is a constant, simplified by a few identities
    /// (x*1, x+0, x*0, lerp/select between equal values, lerp at t = 0 or 1), else a new symbolic node.</summary>
    public static Expr Fold(string op, Expr[] a, string scope)
    {
        bool known = true;
        foreach (var e in a) if (!e.IsConst) { known = false; break; }
        if (known)
        {
            try
            {
                if (FloatFn.Contains(op)) return Expr.C(EvalFloat(op, Array.ConvertAll(a, e => e.Num('f'))));
                if (FCmp.Contains(op)) return Expr.C(EvalFCmp(op, a[0].Num('f'), a[1].Num('f')) ? -1 : 0, 'i');
                if (IntFn.Contains(op)) return Expr.Const(Bits.OfInt(EvalInt(op, Array.ConvertAll(a, e => (long)e.Num('i')))), 'i');
                if (ICmp.Contains(op)) return Expr.C(EvalICmp(op, (long)a[0].Num('i'), (long)a[1].Num('i')) ? -1 : 0, 'i');
                if (op == "select") return a[0].BitsVal != 0 ? a[1] : a[2];
                if (op == "f2i") return Expr.Const(Bits.OfInt(Expr.TruncToLong(a[0].Num('f'))), 'i');
                if (op == "i2f") return Expr.C(a[0].Num('i'));
                if (op is "f2b" or "i2b") return Expr.C(a[0].Num(op == "f2b" ? 'f' : 'i') != 0 ? -1 : 0, 'i');   // NaN != 0: true, as in Python
                if (op == "b2f") return Expr.C(a[0].BitsVal != 0 ? 1.0 : 0.0);
                if (op == "b2i") return Expr.C(a[0].BitsVal != 0 ? 1 : 0, 'i');
            }
            catch (NoFold) { }
            catch (OverflowException) { }
        }
        char kind = Ops.IntOps.Contains(op) || ICmp.Contains(op) || FCmp.Contains(op) || op is "f2i" or "f2b" or "b2i" ? 'i' : 'f';
        bool Z(Expr e, double v) => e.IsConst && e.Num(kind) == v;
        if (op is "mul" or "muli")
        {
            if (Z(a[0], 1)) return a[1];
            if (Z(a[1], 1)) return a[0];
            if (Z(a[0], 0) || Z(a[1], 0)) return Expr.C(0, kind);
        }
        if (op is "add" or "addi")
        {
            if (Z(a[0], 0)) return a[1];
            if (Z(a[1], 0)) return a[0];
        }
        if (op is "sub" or "subi" && Z(a[1], 0)) return a[0];
        if (op == "div" && Z(a[1], 1)) return a[0];
        if (op == "mad") return Fold("add", new[] { Fold("mul", new[] { a[0], a[1] }, scope), a[2] }, scope);
        if (op == "lerp")
        {
            bool same = a[0].Key() == a[1].Key();
            if (Z(a[2], 0) || same) return same ? a[1] : a[0];
            if (Z(a[2], 1)) return a[1];
        }
        if (op == "select")
        {
            if (a[0].IsConst) return a[0].BitsVal != 0 ? a[1] : a[2];
            if (a[1].Key() == a[2].Key()) return a[1];
        }
        return Expr.Node(op, a, kind, scope);
    }

    /// <summary>Re-fold e with named inputs replaced by values (User.* defaults, SpawnCountScale = 1).
    /// Data-interface calls are left as they are, except outputs of curves listed in flatCurves (label -> value per
    /// channel): a curve that is flat over its whole LUT gives that value whatever its input (transforms v2 only).</summary>
    public static Expr Substitute(Expr e, IReadOnlyDictionary<string, EnvValue> env, Dictionary<Expr, Expr> memo = null,
                                  IReadOnlyDictionary<string, double[]> flatCurves = null)
    {
        memo ??= new Dictionary<Expr, Expr>(ReferenceEqualityComparer.Instance);
        if (memo.TryGetValue(e, out var done)) return done;
        Expr r;
        if (e.Op == "c") r = e;
        else if (e.Op == "v")
        {
            string name = e.Name.Replace("PREV_", "");
            r = env.TryGetValue(name, out var v) ? Expr.C(v.Value, e.Kind) : e;
        }
        else if (e.Op == "out" && flatCurves != null && flatCurves.TryGetValue(e.Args[0].Name, out var fc) && e.Index < fc.Length)
            r = Expr.C(fc[e.Index]);
        else if (e.Op is "call" or "out") r = e;
        else r = Fold(e.Op, e.Args.Select(x => Substitute(x, env, memo, flatCurves)).ToArray(), e.Scope);
        memo[e] = r;
        return r;
    }

    /// <summary>What an expression still depends on: variable names (PREV_ stripped), "random", "noise",
    /// "call:&lt;data interface.function&gt;". Iterative, so deep expressions do not recurse.</summary>
    public static SortedSet<string> Inputs(Expr e)
    {
        var outSet = new SortedSet<string>(StringComparer.Ordinal);
        var seen = new HashSet<Expr>(ReferenceEqualityComparer.Instance);
        var stack = new Stack<Expr>(); stack.Push(e);
        while (stack.Count > 0)
        {
            var x = stack.Pop();
            if (!seen.Add(x)) continue;
            if (x.Op == "v") outSet.Add(x.Name.Replace("PREV_", ""));
            else if (x.Op is "random" or "randomi") outSet.Add("random");
            else if (x.Op is "noise" or "noise2D" or "noise3D") outSet.Add("noise");
            else if (x.Op == "call") outSet.Add("call:" + x.Name);
            foreach (var a in x.Args) stack.Push(a);
        }
        return outSet;
    }
}

/// <summary>A User.* default from ExposedParameters: the number and whether it was stored as an int.</summary>
public readonly record struct EnvValue(double Value, bool IsInt);

/// <summary>Curve data interfaces: sampled from their baked ShaderLUT exactly as UE 4.26 does on the GPU/VM.</summary>
public static class Curves
{
    static readonly Dictionary<string, int> Channels = new()
    {
        ["NiagaraDataInterfaceCurve"] = 1, ["NiagaraDataInterfaceVector2DCurve"] = 2, ["NiagaraDataInterfaceVectorCurve"] = 3,
        ["NiagaraDataInterfaceVector4Curve"] = 4, ["NiagaraDataInterfaceColorCurve"] = 4,
    };

    static double Num(JToken p, string key, double dflt)
    {
        var t = p?[key];
        if (t == null || t.Type == JTokenType.Null) return dflt;
        if (t.Type == JTokenType.String)
        {
            string s = ((string)t).Replace("Infinity", "inf");
            return s switch { "inf" => double.PositiveInfinity, "-inf" => double.NegativeInfinity, "NaN" => Bits.PyNaN,
                _ => double.Parse(s, System.Globalization.CultureInfo.InvariantCulture) };
        }
        return (double)t;
    }

    /// <summary>v5.3: curve DIs sampled with the class-default LUT (exported without ShaderLUT), by export name, in first-use
    /// order; cleared per transforms file (NiagaraTransforms.Build).</summary>
    [ThreadStatic] static List<string> defaultLuts;
    public static List<string> DefaultLuts => defaultLuts ??= new List<string>();
    public const string DefaultLutNote = "a curve exported without ShaderLUT has the class default's LUT (UE saves only properties that " +
                                         "differ from the default object, whose LUT is built from an empty curve): 0 at every input; seen only on " +
                                         "single-key curves (LUTMinTime = LUTMaxTime)";

    /// <summary>The LUT values, or the class default's (one sample of 0 per channel) when the export has no ShaderLUT.</summary>
    static double[] LutValues(JObject di, int ch)
    {
        if (di["Properties"]?["ShaderLUT"] is JArray a) return a.Select(v => (double)v).ToArray();
        if ((string)di["Name"] is { } nm && !DefaultLuts.Contains(nm)) DefaultLuts.Add(nm);
        return new double[ch];
    }

    /// <summary>The baked LUT: values (interleaved channels), channel count, samples - 1 (negative = unusable).</summary>
    public static (double[] lut, int channels, int n) Lut(JObject di)
    {
        int ch = Channels.GetValueOrDefault((string)di["Type"] ?? "", 1);
        var lut = LutValues(di, ch);
        return (lut, ch, lut.Length / ch - 1);
    }

    /// <summary>A curve's table as numbers, converted from its JSON once: an effect samples the same curve many thousands of times.</summary>
    sealed record Table(double[] Lut, int Channels, double Min, double Inv, bool Stored);
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<JObject, Table> tables = new();

    static Table TableOf(JObject di)
    {
        if (tables.TryGetValue(di, out var t) && t.Stored) return t;
        var p = di["Properties"];
        int ch = Channels.GetValueOrDefault((string)di["Type"] ?? "", 1);
        t = new Table(LutValues(di, ch), ch, Num(p, "LUTMinTime", 0.0), Num(p, "LUTInvTimeRange", 1.0), p?["ShaderLUT"] is JArray);   // not stored: LutValues lists it per file
        if (t.Stored) tables.AddOrUpdate(di, t);
        return t;
    }

    /// <summary>x = (t - LUTMinTime) * LUTInvTimeRange * (N - 1), linear between samples, clamped. null = no LUT.</summary>
    public static double[] Sample(JObject di, double t)
    {
        var (lut, ch, tmin, inv, _) = TableOf(di);
        int n = lut.Length / ch - 1;                       // LUTNumSamplesMinusOne (omitted when 0)
        if (lut.Length == 0 || n < 0) return null;
        double x = n != 0 && double.IsFinite(inv) ? (t - tmin) * inv * n : 0.0;
        if (!double.IsFinite(x)) x = double.IsNaN(x) ? 0.0 : x;
        x = Math.Min(Math.Max(x, 0.0), n);
        int i0 = (int)Math.Floor(x), i1 = Math.Min(i0 + 1, n);
        double f = x - i0;
        var r = new double[ch];
        for (int c = 0; c < ch; c++) r[c] = lut[i0 * ch + c] * (1 - f) + lut[i1 * ch + c] * f;
        return r;
    }
}

/// <summary>Attribute writes of one script run, in first-write order (a later write replaces the value, not the position).</summary>
public class Outputs
{
    public readonly List<string> Order = new();
    readonly Dictionary<string, Expr> map = new();
    public void Set(string key, Expr e) { if (!map.ContainsKey(key)) Order.Add(key); map[key] = e; }
    public Expr Get(string key) => map.GetValueOrDefault(key);
    public bool Has(string key) => map.ContainsKey(key);
    public static readonly Outputs Empty = new();
}

/// <summary>One NiagaraScript export: decodes its bytecode and runs it symbolically.</summary>
public class Script
{
    public readonly string Usage;
    public readonly JArray Attrs;
    readonly List<Ins> code;
    readonly ConstBuffer cb;
    readonly JArray ext;
    readonly List<string> fl, il, ds1f, ds1i;
    readonly List<string> scopes = new();
    readonly Dictionary<string, JObject> di = new();

    /// <param name="ds1">System scripts: the instance-params dataset layout (dataset 1).</param>
    public Script(JObject export, JArray exports, (List<string>, List<string>)? ds1 = null)
    {
        var P = export["Properties"];
        string usageFull = (string)P["Usage"] ?? "";
        Usage = usageFull.Split("::")[^1];
        var vm = P["CachedScriptVM"];
        ext = vm["CalledVMExternalFunctions"] as JArray ?? new JArray();
        code = Decoder.Decode(Bytes(vm["ByteCode"]), ext);
        cb = new ConstBuffer(usageFull, P["ScriptExecutionParamStore"] is JObject st ? st : new JObject(), Bytes(vm["ScriptLiterals"]));
        Attrs = vm["Attributes"] as JArray ?? new JArray();
        (fl, il) = NiagaraTypes.DatasetLayout(Attrs);
        (ds1f, ds1i) = ds1 ?? (new List<string>(), new List<string>());
        foreach (var s in vm["StatScopes"] as JArray ?? new JArray())
            scopes.Add(s["FriendlyName"] != null ? (string)s["FriendlyName"] : (string)s["FullName"]);
        // data interface name -> its export (the curve objects hold the LUTs)
        var dii = vm["DataInterfaceInfo"] as JArray ?? new JArray();
        var cdi = P["CachedDefaultDataInterfaces"] as JArray ?? new JArray();
        for (int k = 0; k < dii.Count; k++)
        {
            string path = k < cdi.Count && cdi[k] is JObject ck && ck["DataInterface"] is JObject dref ? (string)dref["ObjectPath"] ?? "" : "";
            string idx = path.Substring(path.LastIndexOf('.') + 1);
            di[(string)dii[k]["Name"]] = idx.Length > 0 && idx.All(char.IsDigit) && int.Parse(idx) < exports.Count ? exports[int.Parse(idx)] as JObject : null;
        }
    }

    static byte[] Bytes(JToken t) => (t as JArray)?.Select(v => (byte)(long)v).ToArray() ?? Array.Empty<byte>();

    string DsName(int ds, bool isInt, int idx)
    {
        var names = ds == 0 ? (isInt ? il : fl) : ds == 1 ? (isInt ? ds1i : ds1f) : new List<string>();
        return idx < names.Count ? names[idx] : $"ds{ds}.{(isInt ? 'i' : 'f')}{idx}";
    }

    Expr Const(int off)
    {
        var (lit, bits, name) = cb.Lookup(off);
        return lit ? Expr.Const(bits, 'f') : Expr.Var(name);
    }

    static Expr Reg(Dictionary<int, Expr> regs, int r) => regs.TryGetValue(r, out var e) ? e : Expr.Var($"r{r}?");

    /// <summary>Curve data interfaces this script sampled in its last Run (call label -> the curve export).</summary>
    public readonly Dictionary<string, JObject> CurvesUsed = new();

    /// <summary>5.6: the condition of the last acquireindex per dataset in the last Run (0 = particles, 1 = the event dataset).</summary>
    public readonly Dictionary<int, Expr> Acquire = new();

    /// <summary>Symbolic execution. Returns attribute writes keyed "f:Attr.comp" / "i:Attr.comp".</summary>
    /// <param name="inputs">dataset inputs known in advance ("In.User.X" -> value): they become constants.
    /// Used for system scripts, whose User.* parameters arrive as dataset inputs.</param>
    public Outputs Run(IReadOnlyDictionary<string, EnvValue> inputs = null)
    {
        var regs = new Dictionary<int, Expr>();
        var outs = new Outputs();
        var scopeStack = new List<string>();
        foreach (var ins in code)
        {
            string scope = scopeStack.Count > 0 ? scopeStack[^1] : null;
            string op = ins.Op;
            if (op == "enter_stat_scope")
            {
                var e = Const(ins.Args[0]);
                int k = e.IsConst ? (int)e.Num('i') : -1;
                scopeStack.Add(e.IsConst && k >= 0 && k < scopes.Count ? scopes[k] : ScopeText(e));
            }
            else if (op == "exit_stat_scope") { if (scopeStack.Count > 0) scopeStack.RemoveAt(scopeStack.Count - 1); }
            else if (Ops.Arity.ContainsKey(op))
            {
                var args = new Expr[ins.Args.Length];
                for (int k = 0; k < args.Length; k++) args[k] = ins.IsConst(k) ? Const(ins.Args[k]) : Reg(regs, ins.Args[k]);
                var r = Folder.Fold(op, args, scope);
                if (op is "random" or "randomi" && r.Op == op) r = Expr.Random(op, r.Args, r.Kind, r.Scope, ins.Pc);   // v5: one draw per instruction and particle
                if (r.Scope == null && !r.IsConst && r.Op != "v") r.Scope = scope;
                regs[ins.Dst] = r;
            }
            else if (op.StartsWith("inputdata"))
            {
                bool isInt = op.Contains("int32");
                string inName = "In." + DsName(ins.DataSet, isInt, ins.Index);
                regs[ins.Dst] = inputs != null && inputs.TryGetValue(inName, out var known) ? Expr.C(known.Value, isInt ? 'i' : 'f')
                                                                                         : Expr.Var(inName, isInt ? 'i' : 'f');
            }
            else if (op.StartsWith("outputdata"))
            {
                bool isInt = op.Contains("int32");
                var src = ins.IsConst(0) ? Const(ins.Args[0]) : Reg(regs, ins.Args[0]);
                if (isInt && src.IsConst) src = Expr.Const(src.BitsVal, 'i');
                outs.Set((isInt ? "i:" : "f:") + DsName(ins.DataSet, isInt, ins.Dst), src);
            }
            else if (op == "acquireindex")
            {   // 5.6: the write condition per dataset (ds0 = the particle is kept, ds1 = an event is written)
                Acquire[ins.DataSet] = ins.IsConst(0) ? Const(ins.Args[0]) : Reg(regs, ins.Args[0]);
                regs[ins.Dst] = Expr.Var("ParticleIndex", 'i');
            }
            else if (op == "exec_index") regs[ins.Dst] = Expr.Var("ExecIndex", 'i');
            else if (op == "external_func_call")
            {
                var fn = (JObject)ext[ins.Func];
                var args = ins.Args.Select(v => (v & Ops.ExtRegBit) != 0 ? Reg(regs, v & 0x7FFF) : Const(v)).ToArray();
                string owner = (string)fn["OwnerName"] ?? "None", fname = (string)fn["Name"];
                di.TryGetValue(owner, out var dio);
                string label = $"{owner}.{fname}";
                double[] vals = null;
                if (dio != null && fname.StartsWith("Sample") && fname.Contains("Curve"))
                {
                    CurvesUsed[label] = dio;
                    if (args.Length == 1 && args[0].IsConst) vals = Curves.Sample(dio, args[0].Num('f'));
                }
                var call = Expr.Call(label, args, scope);
                if (dio != null && (string)dio["Type"] == "NiagaraDataInterfaceVectorField" && fname == "SampleField" && args.Length == 3)
                    call.Field = VectorFields.For(dio);
                for (int k = 0; k < ins.Dsts.Length; k++)
                {
                    int d = ins.Dsts[k];
                    if (d == Ops.ExtNoOut) continue;
                    regs[d] = vals != null && k < vals.Length ? Expr.C(vals[k]) : Expr.Out(call, k, scope);
                }
            }
            // done, update_id, acquire_id: nothing to track
        }
        return outs;
    }

    // a non-literal scope operand never occurs in the corpus; keep a readable name like the Python tool's str(e)
    static string ScopeText(Expr e) => e.Op == "v" ? e.Name : e.Op;
}
