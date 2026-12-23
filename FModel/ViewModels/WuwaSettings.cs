// ---- WuWa: one settings file for our windows (our own code, not upstream FModel; see WUWA_INTEGRATION.md). ----
// %LOCALAPPDATA%\FModel\WuwaSettings.json holds one object per window ("map_export", "shader_assets", "thumbnails").
// A section that is not there yet is read once from that window's old file, which is then left alone.
using System;
using System.IO;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace FModel.ViewModels;

public static class WuwaSettings
{
    static readonly object Gate = new();
    static string Dir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FModel");
    public static string FilePath => Path.Combine(Dir, "WuwaSettings.json");

    static JObject Load()
    {
        try { return File.Exists(FilePath) ? JObject.Parse(File.ReadAllText(FilePath)) : new JObject(); }
        catch (Exception) { return new JObject(); }
    }

    /// <summary>The window's settings, or null. <paramref name="oldFile"/>: the file it used before, read when the section is missing.</summary>
    public static JObject Get(string section, string oldFile = null)
    {
        lock (Gate)
        {
            if (Load()[section] is JObject o) return o;
            try { return oldFile != null && File.Exists(oldFile) ? JObject.Parse(File.ReadAllText(oldFile)) : null; }
            catch (Exception) { return null; }
        }
    }

    public static void Set(string section, JObject value)
    {
        lock (Gate)
        {
            try
            {
                var all = Load();
                all[section] = value;
                Directory.CreateDirectory(Dir);
                string tmp = FilePath + ".tmp";
                File.WriteAllText(tmp, all.ToString(Formatting.Indented));
                File.Move(tmp, FilePath, true);
            }
            catch (Exception) { }
        }
    }
}
