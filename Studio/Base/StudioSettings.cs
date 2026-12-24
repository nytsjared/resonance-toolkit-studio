// Resonance Toolkit: Studio - the program's own settings (%APPDATA%\ResonanceToolkitStudio\Studio.json).
// What a page remembers for itself is in WuwaSettings.json, see WuwaSettings.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using CUE4Parse.UE4.Assets.Exports.Texture;
using CUE4Parse.UE4.Versions;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Newtonsoft.Json.Linq;

namespace ResonanceStudio.Base;

public enum PreviewQuality { Low, Medium, High }
public enum PreviewAngle { Front, ThreeQuarter, Side, Back }
public enum KeyCheck { OncePerDay, Always, Never }

public sealed class StudioSettings
{
    public const string DefaultKeyAddress = "https://yarik0chka.github.io/wuwa-keys/keys.json", DefaultKeyPath = "$['mainKey', 'dynamicKeys']";

    /// <summary>The settings in use.</summary>
    public static StudioSettings Now { get; private set; } = new();

    public static string FilePath => Path.Combine(StudioData.Roaming, "Studio.json");

    /// <summary>The install's Client folder, which holds every archive; empty when the game was not found.</summary>
    public string GameFolder = "";
    /// <summary>The folder every page exports into.</summary>
    public string ExportFolder = "";
    public ELanguage Language = ELanguage.English;
    public ETexturePlatform TexturePlatform = ETexturePlatform.DesktopMobile;
    public PreviewQuality PreviewQuality = PreviewQuality.Low;
    public PreviewAngle PreviewAngle = PreviewAngle.Front;
    public bool PreviewFlat;
    public KeyCheck KeyCheck = KeyCheck.OncePerDay;
    public DateTime KeysDate;
    /// <summary>The archives that stayed closed with the keys of KeysDate; asking again the same day would not open them.</summary>
    public string LockedArchives;
    public string KeyAddress = DefaultKeyAddress;
    public string KeyPath = DefaultKeyPath;
    /// <summary>The last keys that came, used when the address does not answer.</summary>
    public KeySet Keys = new();
    public UpdateCheck UpdateCheck = UpdateCheck.OncePerDay;
    public DateTime UpdateDate;
    /// <summary>A newer version the page named at UpdateDate, and one the user does not want to hear of again.</summary>
    public string UpdateSeen, SkippedVersion;
    /// <summary>What the last update did, told once at the next start: the version before it, or the one that did not go in.</summary>
    public string UpdatedFrom, UpdateFailed;

    /// <summary>Values of a newer Studio: kept when this one saves.</summary>
    [JsonExtensionData] private IDictionary<string, JToken> _other;

    private static readonly JsonSerializerSettings Json = new() { Formatting = Formatting.Indented, Converters = { new StringEnumConverter() } };

    /// <summary>Reads the settings, or takes them over on the first start. Returns what happened, for the log, or null.</summary>
    public static string Load()
    {
        string note = null;
        StudioSettings s = null;
        if (File.Exists(FilePath))
        {
            try { s = JsonConvert.DeserializeObject<StudioSettings>(File.ReadAllText(FilePath), Json); }
            catch (Exception e)
            {   // kept beside the new one, so nothing the user set is lost for good
                try { File.Copy(FilePath, FilePath + ".unreadable", true); } catch (IOException) { }
                note = $"The settings could not be read ({e.GetType().Name}); the usual ones are used";
            }
        }
        if (s == null)
        {
            s = new StudioSettings();
            try { if (TakeOver(s) is { Length: > 0 } taken) note = (note == null ? "" : note + ". ") + "Settings taken over: " + taken; }
            catch (Exception e) { note = $"Earlier settings could not be taken over ({e.GetType().Name})"; }
        }
        s.Complete();
        Now = s;
        return note;
    }

    public void Save()
    {
        try { StudioData.WriteWhole(FilePath, JsonConvert.SerializeObject(this, Json)); }
        catch (Exception e) { Serilog.Log.Error(e, "The settings could not be saved"); }
    }

    /// <summary>Another exports folder was picked: the old one and the new one.</summary>
    public static event Action<string, string> ExportFolderChanged;

    public static void SetExportFolder(string folder)
    {
        string old = Now.ExportFolder;
        if (string.Equals(old, folder, StringComparison.OrdinalIgnoreCase)) return;
        Now.ExportFolder = folder;
        Now.Save();
        ExportFolderChanged?.Invoke(old, folder);
    }

    /// <summary>Fills what is missing. An export folder that is not there now (a drive that is not connected) is kept, not replaced.</summary>
    private void Complete()
    {
        Keys ??= new KeySet();
        if (string.IsNullOrWhiteSpace(KeyAddress)) KeyAddress = DefaultKeyAddress;
        if (string.IsNullOrWhiteSpace(KeyPath)) KeyPath = DefaultKeyPath;
        if (!Usable(ExportFolder)) ExportFolder = DefaultExportFolder();
        else if (!Directory.Exists(ExportFolder)) try { Directory.CreateDirectory(ExportFolder); } catch (Exception) { /* ExportProblem tells the user */ }
    }

    /// <summary>Why nothing can be exported into the chosen folder now, or null when it is there.</summary>
    public string ExportProblem() => Directory.Exists(ExportFolder) ? null
        : $"Your export folder is not there: {ExportFolder}. Connect its drive, or choose another folder.";

    private static bool Usable(string folder) => !string.IsNullOrWhiteSpace(folder) && Path.IsPathRooted(folder);

    /// <summary>The Export folder beside the program, or in the user's documents when that place cannot be written to.</summary>
    private static string DefaultExportFolder()
    {
        foreach (var root in new[] { AppContext.BaseDirectory, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Resonance Toolkit") })
        {
            try
            {
                string dir = Path.Combine(root, "Export");
                Directory.CreateDirectory(dir);
                using (File.Create(Path.Combine(dir, Path.GetRandomFileName()), 1, FileOptions.DeleteOnClose)) { }
                return dir;
            }
            catch (Exception e) when (e is UnauthorizedAccessException or IOException) { }
        }
        return Path.Combine(StudioData.Local, "Export");
    }

    // ---------------------------------------------------------------- the first start

    /// <summary>The settings of an earlier Studio, from its own folder, else its folders and look from where it began. Only read.</summary>
    private static string TakeOver(StudioSettings s)
    {
        string own = Path.Combine(StudioData.Roaming, "AppSettings.json"), early = StudioData.EarlySettings;
        if (File.Exists(own)) return FromStudio(s, JObject.Parse(File.ReadAllText(own)), true);
        return File.Exists(early) ? FromStudio(s, JObject.Parse(File.ReadAllText(early)), false) : null;
    }

    private static string FromStudio(StudioSettings s, JObject old, bool everything)
    {
        var taken = new List<string>();
        string game = (string)old["GameDirectory"];
        if (GameInstall.InstallOf(game) is { } install) { s.GameFolder = GameInstall.ClientOf(install); taken.Add("game folder"); }
        if (Value<ELanguage>(old["AssetLanguage"]) is { } language) { s.Language = language; taken.Add("language"); }

        if ((string)old["PropertiesDirectory"] is { } export && Usable(export)) { s.ExportFolder = export; taken.Add("exports folder"); }
        if ((string)old["OutputDirectory"] is { } output && Usable(output) && CopyLibraries(Path.Combine(output, ".data"))) taken.Add("helper libraries");
        if (old["MeshPreviewQuality"] is { } q) s.PreviewQuality = Value<PreviewQuality>(q) ?? PreviewQuality.High;   // the removed "Ultra" is High
        if (Value<PreviewAngle>(old["MeshPreviewAngle"]) is { } angle) s.PreviewAngle = angle;
        if (old["MeshPreviewFlat"] is { Type: JTokenType.Boolean } flat) s.PreviewFlat = (bool)flat;
        if (!everything) return string.Join(", ", taken);

        if (Value<KeyCheck>(old["AesReload"], "Always", "Never", "OncePerDay") is { } check) s.KeyCheck = check;
        if ((old["PerDirectory"] as JObject)?.Properties().FirstOrDefault(p => string.Equals(p.Name, game, StringComparison.OrdinalIgnoreCase))?.Value is JObject dir)
        {
            if (Value<ETexturePlatform>(dir["TexturePlatform"]) is { } platform) s.TexturePlatform = platform;
            if (KeySet.Read(dir["AesKeys"]) is { IsValid: true } keys) { s.Keys = keys; taken.Add("last keys"); }
            if ((dir["Endpoints"] as JArray)?.FirstOrDefault() is JObject e && (bool?)e["Overwrite"] == true && (string)e["Url"] is { Length: > 0 } url && (string)e["Path"] is { Length: > 0 } path)
            { s.KeyAddress = url; s.KeyPath = path; taken.Add("own key address"); }
        }
        return string.Join(", ", taken);
    }

    /// <summary>The unpacking library an earlier Studio downloaded, so the first start needs no download.</summary>
    private static bool CopyLibraries(string from)
    {
        bool any = false;
        foreach (var name in new[] { CUE4Parse.Compression.OodleHelper.OODLE_NAME_OLD, CUE4Parse.Compression.OodleHelper.OODLE_NAME_CURRENT })
        {
            string file = Path.Combine(from, name), to = Path.Combine(StudioData.Libraries, name);
            if (!File.Exists(file) || File.Exists(to)) continue;
            Directory.CreateDirectory(StudioData.Libraries);
            File.Copy(file, to);
            any = true;
        }
        return any;
    }

    /// <summary>An enum saved as a number or a name, or null when it is neither or not one of ours.</summary>
    private static T? Value<T>(JToken t, params string[] order) where T : struct, Enum
    {
        if (t == null) return null;
        if (t.Type == JTokenType.Integer)
        {
            int n = (int)t;
            if (order.Length > 0) return n >= 0 && n < order.Length && Enum.TryParse(order[n], out T byName) ? byName : null;
            var v = (T)Enum.ToObject(typeof(T), n);
            return Enum.IsDefined(v) ? v : null;
        }
        return t.Type == JTokenType.String && Enum.TryParse((string)t, true, out T named) && Enum.IsDefined(named) ? named : null;
    }
}
