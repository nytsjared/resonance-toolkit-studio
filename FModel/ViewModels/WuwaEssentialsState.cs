// ---- WuWa fork (our own code, not upstream FModel): which parts of the add-on's shared files an export folder already holds. ----
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using CUE4Parse.FileProvider;
using Newtonsoft.Json.Linq;
using WuwaExtract;

namespace FModel.ViewModels;

public static class WuwaEssentialsState
{
    /// <summary>Whether a part needs an export (nothing there, incomplete, or from another game version), and that in words.</summary>
    public sealed record Part(bool Needed, string Text);

    /// <summary>The files the Model names run writes.</summary>
    private static readonly string[] NameFiles =
    {
        ModelNames.ModelFile, ModelNames.MonsterFile, Weapons.FileName, Catalog.CatalogFile, VehicleDiy.FileName, MechDiy.FileName, CharacterAccessories.FileName,
    };

    private static string At(string root, string package) => Path.Combine(root, package.Replace('/', Path.DirectorySeparatorChar));

    /// <summary>The state of every part of the list, read from the files in the export folder. The record of a part's last run gives
    /// its date, its game version and how many packages that run could not write, so those do not ask for another run.</summary>
    public static Dictionary<string, Part> Read(IFileProvider provider, string listPath, string root, string gameVersion)
    {
        JObject manifest = null;
        try { if (File.Exists(At(root, ShaderAssets.ManifestFile))) manifest = JObject.Parse(File.ReadAllText(At(root, ShaderAssets.ManifestFile))); }
        catch (Exception) { }
        var (character, _, list) = ShaderAssets.Packages(provider, listPath);
        var optional = ShaderAssets.OptionalFolders(list).Select(f => f + "/").ToArray();
        var lighting = ShaderAssets.LightingFolders.Select(f => f + "/").ToArray();
        var luts = ShaderAssets.LutFolders.Select(f => f + "/").ToArray();
        bool In(string p, string[] folders) => folders.Any(f => p.StartsWith(f, StringComparison.OrdinalIgnoreCase));
        // sets: a file a game update replaced stands in the list once per archive
        HashSet<string> lightingPackages = new(StringComparer.OrdinalIgnoreCase), optionalPackages = new(StringComparer.OrdinalIgnoreCase),
                        lutPackages = new(ShaderAssets.LutPackages.Where(p => provider.TryGetGameFile(p, out _)), StringComparer.OrdinalIgnoreCase);
        foreach (var k in provider.Files.Keys)
        {
            if (!k.EndsWith(".uasset", StringComparison.OrdinalIgnoreCase)) continue;
            var to = In(k, lighting) ? lightingPackages : In(k, luts) ? lutPackages : In(k, optional) ? optionalPackages : null;
            if (to == null) continue;
            string p = k[..^".uasset".Length], leaf = p[(p.LastIndexOf('/') + 1)..];
            if (to == lightingPackages && Regex.IsMatch(leaf, "^(T|TC|RT)_", RegexOptions.IgnoreCase)) continue;   // that part takes no textures
            to.Add(p);
        }
        int cap = list["scene_max_texture"]?.Type == JTokenType.Integer ? (int) list["scene_max_texture"] : 2048;
        var icons = (list["icons"] as JObject)?.Properties().Select(p => p.Name).ToList() ?? new List<string>();

        var folders = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        bool There(string package)
        {
            int cut = package.LastIndexOf('/');
            string folder = package[..Math.Max(cut, 0)], leaf = package[(cut + 1)..];
            if (!folders.TryGetValue(folder, out var names))
            {
                string dir = At(root, folder);
                names = Directory.Exists(dir) ? Directory.EnumerateFiles(dir).Select(Path.GetFileName).ToHashSet(StringComparer.OrdinalIgnoreCase) : new HashSet<string>();
                folders[folder] = names;
            }
            return names.Count > 0 && new[] { ".json", $"_max{cap}.json", ".png", ".exr", ".uemodel" }.Any(e => names.Contains(leaf + e));
        }

        Part State(string block, IReadOnlyCollection<string> packages, bool alsoThere = true)
        {
            int there = packages.Count(p => There(p.Trim('/')));
            var record = manifest?["blocks"]?[block] as JObject;
            if (there == 0 && packages.Count > 0) return new Part(true, "not exported yet");
            int left = ((record?["missing"] as JArray)?.Count ?? 0) + ((record?["notRead"] as JArray)?.Count ?? 0) + ((int?) record?["leftOut"] ?? 0) + ((int?) record?["errors"] ?? 0);
            if (record == null || !alsoThere || packages.Count - there > left) return new Part(true, $"incomplete: {there:N0} of {packages.Count:N0} are there");
            return Exported((string) record["ran"], (string) record["game_version"], gameVersion);
        }

        return new Dictionary<string, Part>
        {
            [ShaderAssets.Blocks.Character] = State(ShaderAssets.Blocks.Character, character),
            [ShaderAssets.Blocks.World] = State(ShaderAssets.Blocks.World, ShaderAssets.ScenePackages(list).Where(p => !In(p, optional)).ToList()),
            [ShaderAssets.Blocks.Lighting] = State(ShaderAssets.Blocks.Lighting, lightingPackages, File.Exists(At(root, Weathers.IndexFile))),
            [ShaderAssets.Blocks.Luts] = State(ShaderAssets.Blocks.Luts, lutPackages),
            [ShaderAssets.Blocks.Icons] = State(ShaderAssets.Blocks.Icons, icons),
            [ShaderAssets.Blocks.Optional] = State(ShaderAssets.Blocks.Optional, optionalPackages),
        };
    }

    /// <summary>The state of the name lists: every file the run writes, with the date and game version of the first.</summary>
    public static Part Names(string root, string gameVersion)
    {
        int there = NameFiles.Count(f => File.Exists(At(root, f)));
        if (there == 0) return new Part(true, "not exported yet");
        if (there < NameFiles.Length) return new Part(true, $"incomplete: {there} of {NameFiles.Length} lists are there");
        try
        {
            using var reader = new StreamReader(At(root, ModelNames.ModelFile));   // the fields stand at the start of a large file
            var head = new char[1024];
            string text = new(head, 0, reader.ReadBlock(head, 0, head.Length));
            string Field(string name) => Regex.Match(text, $"\"{name}\": *\"([^\"]*)\"") is { Success: true } m ? m.Groups[1].Value : null;
            return Exported(Field("generated"), Field("game_version"), gameVersion);
        }
        catch (Exception) { return new Part(false, "exported"); }
    }

    /// <summary>True when the export folder holds none of the add-on's shared files (the start page says so).</summary>
    public static bool Nothing(string root) => !File.Exists(At(root, ShaderAssets.ManifestFile)) && !File.Exists(At(root, ModelNames.ModelFile));

    private static Part Exported(string when, string version, string gameVersion)
    {
        string text = DateTime.TryParse(when, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? "exported " + d.ToString("d MMM yyyy", CultureInfo.InvariantCulture) : "exported";
        bool old = !string.IsNullOrEmpty(version) && !string.IsNullOrEmpty(gameVersion) && version != gameVersion;
        return new Part(old, old ? text + ", before the last game update" : text);
    }
}
