// Resonance Toolkit: Studio - what a new user has done already: the first steps on the start page, and the hints every page shows once.
using System;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using WuwaExtract;

namespace ResonanceStudio.ViewModels;

public static class FirstSteps
{
    private const string Section = "first_steps";

    private static JObject Read() => WuwaSettings.Get(Section) ?? new JObject();

    private static void Change(Action<JObject> change)
    {
        var o = Read();
        change(o);
        WuwaSettings.Set(Section, o);
    }

    /// <summary>The user closed the first steps; the start page shows its four pages from then on.</summary>
    public static bool Closed
    {
        get => (bool?)Read()["closed"] ?? false;
        set => Change(o => o["closed"] = value);
    }

    /// <summary>The user wants no hints on pages opened for the first time.</summary>
    public static bool NoHints
    {
        get => (bool?)Read()["no_hints"] ?? false;
        set => Change(o => o["no_hints"] = value);
    }

    /// <summary>Whether a page showed its hints already.</summary>
    public static bool Seen(string page) => (Read()["seen"] as JArray)?.Any(x => (string)x == page) == true;

    public static void SetSeen(string page) => Change(o =>
    {
        if (o["seen"] is not JArray seen) o["seen"] = seen = new JArray();
        if (seen.All(x => (string)x != page)) seen.Add(page);
    });

    /// <summary>Whether a model was exported into this folder.</summary>
    public static bool ModelThere(string exportRoot) => File.Exists(Path.Combine(exportRoot, Outputs.BlueprintIndex.Replace('/', Path.DirectorySeparatorChar)));

    /// <summary>Whether the start page opens with the first steps: until the shared files and a first model are there, or the user closed them.</summary>
    public static bool Wanted(string exportRoot) => !Closed && (WuwaEssentialsState.Nothing(exportRoot) || !ModelThere(exportRoot));
}
