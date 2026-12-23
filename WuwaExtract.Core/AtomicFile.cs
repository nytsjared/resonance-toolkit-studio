using System.Diagnostics;
using System.Text;

namespace WuwaExtract;

/// <summary>Files written under a temporary name and renamed when complete, so a cancelled or failed run leaves no partial
/// file under a final name (which a later run would take as present). Exporter output is first written into a staging
/// folder of this process and moved into place file by file.</summary>
public static class AtomicFile
{
    static string Tmp(string path) => path + ".part" + Environment.ProcessId;

    static StreamWriter newFiles;
    static readonly object NewFilesLock = new();

    /// <summary>From now on the files this run creates are listed in a text file, each one before it is written, so a cancelled
    /// run can be undone (Undo). A file that was there before is never listed.</summary>
    public static void ListNewFiles(string listFile)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(listFile))!);
        newFiles = new StreamWriter(listFile, false, new UTF8Encoding(false)) { AutoFlush = true };
    }

    /// <summary>Called before a file is created under its final (or temporary) name.</summary>
    public static void Making(string path)
    {
        if (newFiles == null || File.Exists(path)) return;
        lock (NewFilesLock) newFiles.WriteLine(Path.GetFullPath(path));
    }

    /// <summary>Removes the files a stopped run created under a folder (its list, see ListNewFiles), its unfinished files and the
    /// folders left empty. Returns the number of finished files removed and of those that could not be.</summary>
    public static (int removed, int failed) Undo(string listFile, string root, int pid)
    {
        int removed = 0, failed = 0;
        if (!File.Exists(listFile)) return (0, 0);
        root = Path.GetFullPath(root).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // the last line may be cut short when the run was stopped: only whole lines count
        string text = File.ReadAllText(listFile);
        int end = text.LastIndexOf('\n');
        foreach (var line in (end < 0 ? "" : text.Substring(0, end)).Split('\n').Select(x => x.TrimEnd('\r')).Where(x => x.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            string f = Path.GetFullPath(line);
            if (!f.StartsWith(root, StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                if (File.Exists(f)) { File.Delete(f); removed++; }
                if (File.Exists(f + ".part" + pid)) File.Delete(f + ".part" + pid);
                folders.Add(Path.GetDirectoryName(f)!);
            }
            catch (IOException) { failed++; }
            catch (UnauthorizedAccessException) { failed++; }
        }
        try
        {
            string staging = Path.Combine(root, ".wuwa_staging", pid.ToString(System.Globalization.CultureInfo.InvariantCulture));
            if (Directory.Exists(staging)) Directory.Delete(staging, true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        foreach (var start in folders.OrderByDescending(x => x.Length))
            for (string d = start; d != null && d.Length > root.Length && d.StartsWith(root, StringComparison.OrdinalIgnoreCase); d = Path.GetDirectoryName(d))
                try
                {
                    if (!Directory.Exists(d)) continue;
                    if (Directory.EnumerateFileSystemEntries(d).Any()) break;
                    Directory.Delete(d, false);
                }
                catch (IOException) { break; }
                catch (UnauthorizedAccessException) { break; }
        if (failed == 0) try { File.Delete(listFile); } catch (IOException) { }
        return (removed, failed);
    }

    public static void WriteAllText(string path, string text, Encoding enc = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        Making(path);
        string tmp = Tmp(path);
        File.WriteAllText(tmp, text, enc ?? new UTF8Encoding(false));
        File.Move(tmp, path, true);
    }

    public static void WriteAllBytes(string path, byte[] bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        Making(path);
        string tmp = Tmp(path);
        File.WriteAllBytes(tmp, bytes);
        File.Move(tmp, path, true);
    }

    /// <summary>Moves a finished file into place (replacing an older one).</summary>
    public static void MoveInto(string from, string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        Making(path);
        File.Move(from, path, true);
    }

    /// <summary>The staging folder of this process under an export root: exporters write here, finished files are moved out.
    /// Staging folders of processes that no longer run are removed.</summary>
    public static string StagingRoot(string exportRoot)
    {
        string root = Path.Combine(exportRoot, ".wuwa_staging");
        try
        {
            if (Directory.Exists(root))
                foreach (var d in Directory.GetDirectories(root))
                    if (int.TryParse(Path.GetFileName(d), out int pid) && pid != Environment.ProcessId && !Running(pid))
                        try { Directory.Delete(d, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
        catch (IOException) { }
        return Path.Combine(root, Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    static bool Running(int pid)
    {
        try { using var p = Process.GetProcessById(pid); return !p.HasExited; }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
    }

    /// <summary>Partial files (".part&lt;pid&gt;") of processes that no longer run, under a folder: removed.</summary>
    public static int CleanParts(string folder)
    {
        int n = 0;
        if (!Directory.Exists(folder)) return 0;
        foreach (var f in Directory.EnumerateFiles(folder, "*.part*", SearchOption.AllDirectories))
        {
            int k = f.LastIndexOf(".part", StringComparison.Ordinal);
            if (k < 0 || !int.TryParse(f.Substring(k + 5), out int pid) || pid == Environment.ProcessId || Running(pid)) continue;
            try { File.Delete(f); n++; } catch (IOException) { }
        }
        return n;
    }
}
