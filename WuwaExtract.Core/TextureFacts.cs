using CUE4Parse.FileProvider;
using CUE4Parse.UE4.Assets.Exports.Texture;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace WuwaExtract;

/// <summary>Writes the colour space facts (srgb: the effective value, srgb_property, compression, pixel_format) into the
/// texture variant sidecars already on disk (&lt;texture&gt;_max&lt;N&gt;.json with variant_of), reading each texture's package
/// from the paks. Sidecars that already hold the same values are left alone.</summary>
public static class TextureFactsRefresh
{
    public static string Run(IFileProvider prov, string exportRoot, string under, int threads, Action<string> log, CancellationToken cancel = default)
    {
        string dir = under == null ? exportRoot : Path.Combine(exportRoot, under.Replace('/', Path.DirectorySeparatorChar));
        var files = Directory.EnumerateFiles(dir, "*_max*.json", SearchOption.AllDirectories)
                             .Where(f => System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(f), @"_max\d+\.json$")).ToList();
        log?.Invoke($"texture facts: {files.Count:N0} sidecars under {dir}");
        int written = 0, same = 0, failed = 0, done = 0;
        var errors = new System.Collections.Concurrent.ConcurrentQueue<string>();
        Parallel.ForEach(files, new ParallelOptions { MaxDegreeOfParallelism = threads, CancellationToken = cancel }, f =>
        {
            try
            {
                var info = JObject.Parse(File.ReadAllText(f));
                string pkg = (string)info["variant_of"];
                if (pkg == null) { Interlocked.Increment(ref failed); errors.Enqueue(f + ": no variant_of"); return; }
                // the texture object named like the package, ignoring case (T_X_Fx_D can hold Texture2D T_X_FX_D), else the first texture
                var package = prov.LoadPackage(pkg);
                var t = package.GetExportOrNull(pkg.Substring(pkg.LastIndexOf('/') + 1), StringComparison.OrdinalIgnoreCase) as UTexture
                        ?? package.GetExports().OfType<UTexture>().FirstOrDefault();
                if (t == null) { Interlocked.Increment(ref failed); errors.Enqueue(pkg + ": not a texture"); return; }
                var before = info.ToString(Formatting.None);
                ChainExtractor.TextureFacts(info, t);
                if (info.ToString(Formatting.None) == before) Interlocked.Increment(ref same);
                else { AtomicFile.WriteAllText(f, info.ToString(Formatting.Indented)); Interlocked.Increment(ref written); }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception e) { Interlocked.Increment(ref failed); errors.Enqueue(f + ": " + e.GetType().Name + ": " + e.Message); }
            int n = Interlocked.Increment(ref done);
            if (n % 5000 == 0) log?.Invoke($"texture facts: {n:N0} / {files.Count:N0}");
        });
        foreach (var e in errors.Take(10)) log?.Invoke("texture facts: ERROR " + e);
        string summary = $"texture facts: {written:N0} sidecars written, {same:N0} already current, {failed:N0} failed";
        log?.Invoke(summary);
        return summary;
    }
}
