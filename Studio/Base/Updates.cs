// Resonance Toolkit: Studio - a newer version from the project's GitHub page: looking for it, downloading it, and putting it in place
// when the Studio closes. Nothing is downloaded before the user asks for it.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Serilog;

namespace ResonanceStudio.Base;

public enum UpdateCheck { OncePerDay, Never }

/// <summary>Where an update stands. Found = there is a newer version; Ready = it is unpacked and goes in when the Studio closes.</summary>
public enum UpdateStep { None, Looking, Found, Loading, Ready }

public static class Updates
{
    public const string Page = "https://github.com/nytsjared/resonance-toolkit-studio/releases/latest";
    private static string _address = "https://api.github.com/repos/nytsjared/resonance-toolkit-studio/releases/latest";
    private static string _source = "https://github.com/nytsjared/resonance-toolkit-studio/releases/download/";   // a download from anywhere else is refused
    private const string Program = "ResonanceToolkitStudio";

    /// <summary>A published version. Zip is null when it cannot be installed from here (Why says so); its page still can be opened.</summary>
    public sealed record Release(string Version, DateTime Date, string Notes, string Page, string Zip, string Sha256, long Size, string Why);

    public static string Current { get; } =
        typeof(Updates).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0";

    public static UpdateStep Step { get; private set; }
    public static Release Newest { get; private set; }
    public static double Progress { get; private set; }
    /// <summary>The last thing that went wrong, in words for the user, or null.</summary>
    public static string Problem { get; private set; }
    /// <summary>Raised on the thread the work was started from.</summary>
    public static event Action Changed;

    /// <summary>A version the user was told about and does not want to hear of again.</summary>
    public static bool Skipped => Newest != null && Newest.Version == StudioSettings.Now.SkippedVersion;

    private static string _folder = AppContext.BaseDirectory;   // the program's folder
    private static string Work => Path.Combine(_folder, ".update");
    private static string New => Path.Combine(Work, "new");
    private static string Old => Path.Combine(Work, "old");

    private static readonly HttpClient Client = NewClient();

    private static HttpClient NewClient()
    {
        var c = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };   // each call has its own
        c.DefaultRequestHeaders.UserAgent.ParseAdd(Program);
        return c;
    }

    private static void Set(UpdateStep step, string problem = null) { Step = step; Problem = problem; Changed?.Invoke(); }

    // ---------------------------------------------------------------- looking

    /// <summary>At the start: asks once a day, unless the user turned it off. No answer is no news.</summary>
    public static async Task LookOnceADay()
    {
        var s = StudioSettings.Now;
        if (s.UpdateCheck == UpdateCheck.Never || s.UpdateDate == DateTime.Today && s.UpdateSeen == null) return;
        await Look();
    }

    /// <summary>Asks the page for its newest version. False when it did not answer.</summary>
    public static async Task<bool> Look()
    {
        if (Step is UpdateStep.Looking or UpdateStep.Loading or UpdateStep.Ready) return true;
        Set(UpdateStep.Looking);
        try
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var ask = new HttpRequestMessage(HttpMethod.Get, _address);
            ask.Headers.Accept.ParseAdd("application/vnd.github+json");
            using var answer = await Client.SendAsync(ask, limit.Token);
            Log.Information("Updates: the page answered {Status}", (int)answer.StatusCode);
            answer.EnsureSuccessStatusCode();
            var found = Read(JObject.Parse(await answer.Content.ReadAsStringAsync(limit.Token)));
            var s = StudioSettings.Now;
            bool newer = found != null && Compare(found.Version, Current) > 0;
            s.UpdateDate = DateTime.Today;
            s.UpdateSeen = newer ? found.Version : null;   // asked again at the next start, so the notice stays until it is installed
            s.Save();
            Newest = newer ? found : null;
            if (newer) Log.Information("Updates: version {Version} is out, this is {Current}", found.Version, Current);
            Set(newer ? UpdateStep.Found : UpdateStep.None);
            return true;
        }
        catch (Exception e)
        {
            Log.Warning("Updates: no usable answer ({Error})", e.GetType().Name);
            Set(Newest != null ? UpdateStep.Found : UpdateStep.None);
            return false;
        }
    }

    private static Release Read(JObject r)
    {
        string version = ((string)r["tag_name"])?.TrimStart('v', 'V');
        if (string.IsNullOrEmpty(version) || (bool?)r["draft"] == true || (bool?)r["prerelease"] == true) return null;
        var zip = (r["assets"] as JArray)?.OfType<JObject>().FirstOrDefault(a =>
            (string)a["name"] is { } n && n.StartsWith("resonance-toolkit-studio", StringComparison.OrdinalIgnoreCase) && n.EndsWith(".zip", StringComparison.OrdinalIgnoreCase));
        string url = (string)zip?["browser_download_url"], digest = (string)zip?["digest"];
        long size = (long?)zip?["size"] ?? 0;
        // installed from here only what the page itself vouches for: its own address and its checksum
        string why = zip == null ? "This version has no file the Studio can install."
            : url == null || !url.StartsWith(_source, StringComparison.OrdinalIgnoreCase) || digest == null || !digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) || size <= 0
                ? "The page gives no checksum for this version, so the Studio does not install it by itself." : null;
        // the date as it is written, not in the PC's own format
        DateTime.TryParse(r["published_at"]?.Type == JTokenType.Date ? ((DateTime)r["published_at"]).ToString("o") : (string)r["published_at"],
                          System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var date);
        return new Release(version, date, (string)r["body"] ?? "", (string)r["html_url"] is { } p && p.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase) ? p : Page,
                           why == null ? url : null, why == null ? digest.Substring(7) : null, size, why);
    }

    /// <summary>Which version is the later one: by its numbers; the finished 5.0.0 is later than 5.0.0-something.</summary>
    public static int Compare(string a, string b)
    {
        static (int[] Numbers, string[] Suffix) Split(string v)
        {
            int dash = v.IndexOf('-');
            var numbers = (dash < 0 ? v : v.Substring(0, dash)).Split('.').Select(x => int.TryParse(x, out int n) ? n : 0).ToArray();
            return (numbers, dash < 0 ? Array.Empty<string>() : v.Substring(dash + 1).Split('.'));
        }
        var (na, ra) = Split(a);
        var (nb, rb) = Split(b);
        for (int i = 0; i < Math.Max(na.Length, nb.Length); i++)
        {
            int c = na.ElementAtOrDefault(i).CompareTo(nb.ElementAtOrDefault(i));
            if (c != 0) return c;
        }
        if (ra.Length == 0 || rb.Length == 0) return rb.Length.CompareTo(ra.Length);
        for (int i = 0; i < Math.Min(ra.Length, rb.Length); i++)
        {
            bool x = int.TryParse(ra[i], out int p), y = int.TryParse(rb[i], out int q);
            int c = x && y ? p.CompareTo(q) : x != y ? (x ? -1 : 1) : string.CompareOrdinal(ra[i], rb[i]);
            if (c != 0) return c;
        }
        return ra.Length.CompareTo(rb.Length);
    }

    public static void Skip()
    {
        StudioSettings.Now.SkippedVersion = Newest?.Version;
        StudioSettings.Now.Save();
        Changed?.Invoke();
    }

    // ---------------------------------------------------------------- downloading

    private static CancellationTokenSource _stop;

    public static void Cancel() => _stop?.Cancel();

    /// <summary>Downloads the found version, checks it and unpacks it beside the program. The files in use are not touched yet.</summary>
    public static async Task Download()
    {
        if (Step != UpdateStep.Found || Newest?.Zip == null) return;
        var r = Newest;
        using var stop = _stop = new CancellationTokenSource();
        Progress = 0;
        Set(UpdateStep.Loading);
        string problem = null;
        bool ready = false;
        try
        {
            var report = new Progress<double>(p => { if (Step != UpdateStep.Loading) return; Progress = p; Changed?.Invoke(); });
            await Task.Run(() => Fetch(r, report, stop.Token), stop.Token);
            ready = true;
            Log.Information("Updates: version {Version} is ready, it goes in when the Studio closes", r.Version);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Refused e) { problem = e.Message; Log.Warning("Updates: {Problem:l}", e.Message); }
        catch (Exception e)
        {
            Log.Warning(e, "Updates: the download failed");
            problem = e is HttpRequestException or OperationCanceledException ? "The download stopped. Check the connection and try again." : Trouble.Words(e) ?? "It did not work. The log has the details.";
        }
        if (!ready) Clean(New);
        _stop = null;
        Set(ready ? UpdateStep.Ready : UpdateStep.Found, problem);
    }

    /// <summary>A reason not to install, in words for the user.</summary>
    private sealed class Refused(string words) : Exception(words);

    private static async Task Fetch(Release r, IProgress<double> report, CancellationToken stop)
    {
        try { Clean(Work); Directory.CreateDirectory(New); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new Refused("Windows does not allow changes in the Studio's folder. Download the new version from its page instead."); }
        try { File.SetAttributes(Work, File.GetAttributes(Work) | FileAttributes.Hidden); } catch (IOException) { }
        if (new DriveInfo(Path.GetPathRoot(Path.GetFullPath(_folder))!).AvailableFreeSpace < r.Size * 5) throw new Refused("There is not enough room on the Studio's drive.");

        string zip = Path.Combine(Work, "download.zip");
        using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
        {
            using var answer = await Client.GetAsync(r.Zip, HttpCompletionOption.ResponseHeadersRead, stop);
            answer.EnsureSuccessStatusCode();
            await using var from = await answer.Content.ReadAsStreamAsync(stop);
            await using var to = File.Create(zip);
            var part = new byte[1 << 17];
            long done = 0;
            while (true)
            {
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(stop);
                wait.CancelAfter(TimeSpan.FromSeconds(30));   // a connection that went silent
                int n = await from.ReadAsync(part, wait.Token);
                if (n == 0) break;
                done += n;
                if (done > r.Size) throw new Refused("The download is not the file the page describes. Try again later.");
                hash.AppendData(part, 0, n);
                await to.WriteAsync(part.AsMemory(0, n), stop);
                report.Report(0.9 * done / r.Size);
            }
            if (done != r.Size || !Convert.ToHexString(hash.GetHashAndReset()).Equals(r.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new Refused("The download arrived damaged. Try again.");
        }
        Unpack(zip, New, stop);
        File.Delete(zip);
        CheckNew(New);
        report.Report(1);
    }

    /// <summary>Unpacks a release; the one folder everything in it sits in is left out.</summary>
    private static void Unpack(string zip, string into, CancellationToken stop)
    {
        using var z = ZipFile.OpenRead(zip);
        var files = z.Entries.Where(e => e.Name.Length > 0).ToList();
        string top = files.Count > 0 && files[0].FullName.Replace('\\', '/') is var first && first.Contains('/') ? first.Substring(0, first.IndexOf('/') + 1) : "";
        if (top.Length > 0 && !files.All(e => e.FullName.Replace('\\', '/').StartsWith(top, StringComparison.Ordinal))) top = "";
        string root = Path.GetFullPath(into) + Path.DirectorySeparatorChar;
        foreach (var e in files)
        {
            stop.ThrowIfCancellationRequested();
            string to = Path.GetFullPath(Path.Combine(root, e.FullName.Substring(top.Length)));
            if (!to.StartsWith(root, StringComparison.OrdinalIgnoreCase)) throw new Refused("The download is not a release of the Studio.");
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            e.ExtractToFile(to);
        }
    }

    /// <summary>The unpacked files are a Studio that starts on this PC.</summary>
    private static void CheckNew(string folder)
    {
        string config = Path.Combine(folder, Program + ".runtimeconfig.json");
        if (!File.Exists(Path.Combine(folder, Program + ".exe")) || !File.Exists(Path.Combine(folder, Program + ".dll")) || !File.Exists(config))
            throw new Refused("This version cannot replace the one you have. Download it from its page instead.");
        var options = JObject.Parse(File.ReadAllText(config))["runtimeOptions"];
        var needs = (options?["frameworks"] as JArray)?.Select(f => (string)f["version"]) ?? new[] { (string)options?["framework"]?["version"] };
        foreach (var v in needs)
            if (Version.TryParse(v, out var need) && need.Major > Environment.Version.Major)
                throw new Refused($"This version needs .NET {need.Major}, which is not in use here. Its page says how to get it.");
    }

    // ---------------------------------------------------------------- putting it in place

    /// <summary>At the program's end, with nothing running any more: the new files take the places of the old ones. Windows lets files
    /// in use be renamed, so the old ones move aside, and move back when anything fails. True when the new version is in place.</summary>
    public static bool Install()
    {
        if (Step != UpdateStep.Ready) return false;
        Step = UpdateStep.None;
        var moved = new List<(string From, string To)>();
        void Move(string from, string to)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            for (int tries = 0; ; tries++)
                try { File.Move(from, to); break; }
                catch (IOException) when (tries < 5) { Thread.Sleep(200); }   // a virus scanner may hold a new file for a moment
            moved.Add((from, to));
        }
        try
        {
            if (Others() > 0) throw new IOException("another Studio of this folder is open");
            Clean(Old);
            // the update's own list of what it brought, so the next one can take away what is no longer part of the Studio
            string own = Path.Combine("Data", "files.txt"), list = Path.Combine(New, own), before = Path.Combine(_folder, own);
            var now = Files(New).Append(own).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var gone = File.Exists(before) ? File.ReadAllLines(before).Where(f => f.Length > 0).Except(now, StringComparer.OrdinalIgnoreCase).Where(f => Inside(f) && File.Exists(Path.Combine(_folder, f))).ToList() : new List<string>();
            Directory.CreateDirectory(Path.GetDirectoryName(list)!);
            File.WriteAllLines(list, now);
            foreach (var f in Files(New).ToList())
            {
                string here = Path.Combine(_folder, f);
                if (File.Exists(here)) Move(here, Path.Combine(Old, f));
                Move(Path.Combine(New, f), here);
            }
            foreach (var f in gone) Move(Path.Combine(_folder, f), Path.Combine(Old, f));
            StudioSettings.Now.UpdatedFrom = Current;
            StudioSettings.Now.UpdateSeen = null;
            StudioSettings.Now.Save();
            Log.Information("Updates: version {Version} is in place ({Files} files)", Newest?.Version, now.Count);
            return true;
        }
        catch (Exception e)
        {
            int stuck = 0;
            foreach (var (from, to) in Enumerable.Reverse(moved))
                try { File.Move(to, from, true); } catch (Exception) { stuck++; }
            Log.Error(e, "Updates: the new version could not be put in place; the old files are back ({Stuck} could not be moved back)", stuck);
            StudioSettings.Now.UpdateFailed = Newest?.Version;
            StudioSettings.Now.Save();
            return false;
        }

        static IEnumerable<string> Files(string folder) => Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(folder, f));
        static bool Inside(string f) => !Path.IsPathRooted(f) && !f.Split('/', '\\').Contains("..");
    }

    /// <summary>Other running Studios of the same folder.</summary>
    private static int Others()
    {
        int n = 0;
        foreach (var p in Process.GetProcessesByName(Program))
            using (p)
                try { if (p.Id != Environment.ProcessId && string.Equals(Path.GetDirectoryName(p.MainModule?.FileName), Path.TrimEndingDirectorySeparator(_folder), StringComparison.OrdinalIgnoreCase)) n++; }
                catch (Exception) { }
        return n;
    }

    /// <summary>After a start: removes what an update left behind (the closing Studio may hold the old files a moment longer).</summary>
    public static Task CleanUp() => Task.Run(async () =>
    {
        for (int i = 0; i < 10 && Directory.Exists(Work); i++)
        {
            if (Step is UpdateStep.Loading or UpdateStep.Ready) return;
            if (i > 0) await Task.Delay(1500);
            try { Clean(Work); } catch (Exception) { }
        }
    });

    private static void Clean(string folder) { if (Directory.Exists(folder)) Directory.Delete(folder, true); }
}
