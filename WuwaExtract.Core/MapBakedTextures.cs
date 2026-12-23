using System.Text;
using CUE4Parse.FileProvider;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace WuwaExtract;

/// <summary>The textures of the baked map material instances (Client/Content/__MapBaked__: the HLOD meshes' materials) of a
/// finished chunk export, for exports written before the walk followed __MapBaked__ paths.
/// The textures go beside the material instances, capped like the chunk (its max_texture), each with its sRGB flag,
/// compression and pixel format in its _max&lt;N&gt;.json; the chunk's "textures" list gets the new entries. Nothing else in the
/// chunk file changes.</summary>
public static class MapBakedTextures
{
    public static string Run(IFileProvider prov, string exportRoot, string manifest, Action<string> log, CancellationToken cancel = default)
    {
        // the chunk's cap, its baked material instances and the textures it lists (read as a stream: the file is large)
        int cap = 0;
        var mis = new List<string>();
        var listed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var sr = new StreamReader(manifest, Encoding.UTF8))
        using (var jr = new JsonTextReader(sr))
        {
            jr.Read();
            while (jr.Read() && jr.TokenType == JsonToken.PropertyName)
            {
                string name = (string)jr.Value;
                jr.Read();
                if (name == "max_texture") cap = Convert.ToInt32(jr.Value);
                else if (name is "materials" or "textures")
                {
                    foreach (var e in JToken.ReadFrom(jr).OfType<JObject>())
                        if ((string)e["package"] is { } p)
                        {
                            if (name == "textures") listed.Add(p);
                            else if (p.StartsWith("Client/Content/__MapBaked__/", StringComparison.OrdinalIgnoreCase)) mis.Add(p);
                        }
                }
                else jr.Skip();
            }
        }
        log?.Invoke($"baked textures: {mis.Count} baked material instances in {Path.GetFileName(manifest)}, textures capped at {(cap > 0 ? cap.ToString() : "none")}");

        var ex = new ChainExtractor(prov, new ChainOptions
        {
            OutDir = exportRoot, MaxPackages = int.MaxValue, WriteNiagaraTransforms = false, Cancel = cancel, FollowBullets = false,
            MaxTexture = cap, Dds = cap > 0, BinaryBatch = 4 * ChainExtractor.BatchThreads,
        });
        foreach (var mi in mis) ex.Run(mi, "<map>");
        ex.Flush();

        var textures = ex.Exported.Where(e => e.Type.StartsWith("Texture", StringComparison.Ordinal))
                                  .GroupBy(e => e.Package, StringComparer.OrdinalIgnoreCase).Select(g => g.First()).ToList();
        int fresh = textures.Count(e => !e.Files.All(f => f.EndsWith("(already present)")));
        var added = new List<JObject>();
        if (cap > 0)
            foreach (var e in textures.Where(e => !listed.Contains(e.Package)))
            {
                string v = e.Package + $"_max{cap}.png";
                bool has = File.Exists(Path.Combine(exportRoot, v.Replace('/', Path.DirectorySeparatorChar)));
                added.Add(new JObject { ["package"] = e.Package, ["file"] = has ? v : null, ["max_texture"] = cap });
            }
        if (added.Count > 0) AddToList(manifest, added);

        foreach (var x in ex.Errors.Take(10)) log?.Invoke($"baked textures: ERROR {x.Package}: {x.Error}");
        foreach (var x in ex.Missing.Take(10)) log?.Invoke($"baked textures: missing {x.Reference} ({x.Reason})");
        string summary = $"baked textures: {textures.Count} textures ({fresh} exported, {textures.Count - fresh} already present), " +
                         $"{added.Count} added to the chunk's textures list, {ex.Errors.Count} errors, {ex.Missing.Count} missing";
        log?.Invoke(summary);
        return summary;
    }

    /// <summary>Appends entries to the top-level "textures" array of a chunk file, written as Newtonsoft writes it (two-space
    /// indent); every other line is copied as it is. Atomic (a .tmp file moved over the chunk).</summary>
    static void AddToList(string manifest, List<JObject> entries)
    {
        string Item(JObject o) => string.Join("\n", o.ToString(Formatting.Indented).Split('\n').Select(l => "    " + l.TrimEnd('\r')));
        string tmp = manifest + ".tmp";
        bool inList = false, done = false; string last = null;
        using (var sr = new StreamReader(manifest, Encoding.UTF8))
        using (var sw = new StreamWriter(tmp, false, new UTF8Encoding(false), 1 << 20) { NewLine = "\r\n" })
        {
            string line;
            void Flush() { if (last != null) sw.WriteLine(last); last = null; }
            while ((line = sr.ReadLine()) != null)
            {
                if (!done && !inList && (line == "  \"textures\": []," || line == "  \"textures\": []"))
                {   // an empty list
                    sw.WriteLine("  \"textures\": [");
                    sw.WriteLine(string.Join(",\n", entries.Select(Item)).Replace("\n", "\r\n"));
                    sw.WriteLine(line.EndsWith(",") ? "  ]," : "  ]");
                    done = true; continue;
                }
                if (!done && line == "  \"textures\": [") { sw.WriteLine(line); inList = true; continue; }
                if (inList && (line == "  ]," || line == "  ]"))
                {   // the list's last item gets its comma, then the new entries
                    if (last != null) { sw.WriteLine(last + ","); last = null; }
                    sw.WriteLine(string.Join(",\n", entries.Select(Item)).Replace("\n", "\r\n"));
                    sw.WriteLine(line);
                    inList = false; done = true; continue;
                }
                if (inList) { Flush(); last = line; continue; }
                sw.WriteLine(line);
            }
            Flush();
            sw.Flush();
            // the chunk file ends without a line break (as Newtonsoft writes it): so does the copy
            bool endsWithBreak;
            using (var fs = new FileStream(manifest, FileMode.Open, FileAccess.Read)) { fs.Seek(-1, SeekOrigin.End); endsWithBreak = fs.ReadByte() == '\n'; }
            if (!endsWithBreak) sw.BaseStream.SetLength(sw.BaseStream.Length - 2);
        }
        if (!done) { File.Delete(tmp); throw new InvalidOperationException(manifest + ": no top-level \"textures\" list"); }
        File.Move(tmp, manifest, true);
    }
}
