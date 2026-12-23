using CUE4Parse.FileProvider;
using CUE4Parse.UE4.Assets;
using CUE4Parse.UE4.Assets.Exports;

namespace WuwaExtract;

/// <summary>Keeps the packages opened for a reference (a cell's meshes, materials, blueprints) for as long as it lives. Without it
/// each reference opens its package again, so a map export reads the same few thousand packages hundreds of thousands of times.
/// The least recently used ones go when the kept files pass the limit. Any thread may load; when several are alive (an export that
/// runs another one), the newest is used and the one before it takes over again when it ends.</summary>
public sealed class ImportCache : IDisposable
{
    const long LimitBytes = 256L << 20;

    sealed class Entry { public string Key; public Lazy<IPackage> Package; public long Bytes; }

    readonly object gate = new();
    readonly Dictionary<string, LinkedListNode<Entry>> known = new(StringComparer.OrdinalIgnoreCase);
    readonly LinkedList<Entry> recent = new();   // the last used first
    long bytes;
    public long Asked, Opened;

    static readonly List<ImportCache> alive = new();

    public ImportCache() { lock (alive) { alive.Add(this); Package.ImportLoader = Load; } }

    IPackage Load(IFileProvider prov, string name)
    {
        Interlocked.Increment(ref Asked);
        LinkedListNode<Entry> node;
        lock (gate)
        {
            if (known.TryGetValue(name, out node)) { recent.Remove(node); recent.AddFirst(node); }
            else
            {
                var e = new Entry { Key = name };
                if (prov.TryGetGameFile(name, out var gf))
                {
                    e.Bytes = gf.Size + (prov.TryGetGameFile(gf.PathWithoutExtension + ".uexp", out var data) ? data.Size : 0);
                    // opening reads the package's own files only, so a load never waits for another one
                    e.Package = new Lazy<IPackage>(() => { Interlocked.Increment(ref Opened); return prov.TryLoadPackage(gf, out var p) ? p : null; });
                }
                known[name] = node = recent.AddFirst(e);
                bytes += e.Bytes;
                while (bytes > LimitBytes && recent.Count > 1)
                {
                    var last = recent.Last!;
                    recent.RemoveLast(); known.Remove(last.Value.Key); bytes -= last.Value.Bytes;
                }
            }
        }
        return node.Value.Package?.Value;
    }

    /// <summary>An object of a package, the package kept for its next objects: a landscape cell holds hundreds of materials and
    /// textures in one large file.</summary>
    public UObject Object(IFileProvider prov, string package, string name) =>
        (Load(prov, package) ?? prov.LoadPackage(package)).GetExport(name, StringComparison.OrdinalIgnoreCase);

    public void Dispose()
    {
        lock (alive) { alive.Remove(this); Package.ImportLoader = alive.Count > 0 ? alive[^1].Load : null; }
        lock (gate) { known.Clear(); recent.Clear(); bytes = 0; }
    }
}
