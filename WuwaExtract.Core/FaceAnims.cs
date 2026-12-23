using System.Runtime.CompilerServices;
using CUE4Parse.FileProvider;

namespace WuwaExtract;

/// <summary>A character's facial expressions and story dialogue animations. The game ties
/// them to a character only by folder: db_FaceExpressionData rows name a clip path (Type AnimSequence, Path) and nothing else,
/// so the clips are found by the character's folder name.
/// - Key: the folder below Character/Role/&lt;body&gt;/ (or Character/NPC/RoleNPC/&lt;body&gt;/) of the entry, also without a
///   suffix after "_" (Katixiya_story, Jiabeilina_FP); Rover's element folders (WindNanzhu, ThunderNvzhu ...) -> Nanzhu / Nvzhu.
/// - A folder is the character's when its name is the key or one of its "_" parts is (Calbrena_Jiabeilina, Nvzhu_XiaoFu).
/// - Expressions: every package below &lt;char&gt;/Expression/ in Character/NPC/RoleNPC/&lt;body&gt;/, Character/Role/&lt;body&gt;/
///   and Sequence/SequenceAnim/DialogAnim/&lt;body&gt;/, plus the shared faces directly in Sequence/SequenceAnim/DefaultFace
///   (not its NPCFace / AbuFace subfolders) when the character has any.
/// - Dialogue: every package below Sequence/SequenceAnim/DialogAnim/&lt;body&gt;/&lt;char&gt;/ (or DialogAnim/&lt;char&gt;/: Abu,
///   bozai); Rover takes both Nanzhu and Nvzhu.</summary>
public static class FaceAnims
{
    const string Aki = "Client/Content/Aki/";
    const string RoleNpc = Aki + "Character/NPC/RoleNPC/";
    const string Role = Aki + "Character/Role/";
    const string Dialog = Aki + "Sequence/SequenceAnim/DialogAnim/";
    const string DefaultFace = Aki + "Sequence/SequenceAnim/DefaultFace/";
    static readonly string[] Bodies = { "FemaleM", "FemaleMS", "FemaleS", "FemaleXL", "MaleM", "MaleMS", "MaleS", "MaleXL" };
    /// <summary>Role folder -> story folder where neither the folder nor the English name gives it (Mortefi: Baer -> Motefei).</summary>
    static readonly Dictionary<string, string> Aliases = new(StringComparer.OrdinalIgnoreCase) { ["Baer"] = "Motefei" };
    static readonly ConditionalWeakTable<IFileProvider, List<string>> index = new();
    static readonly StringComparison OIC = StringComparison.OrdinalIgnoreCase;

    /// <summary>The packages below the four roots (without .uasset), read once per provider.</summary>
    static List<string> Index(IFileProvider prov) => index.GetValue(prov, p => p.Files.Keys
        .Where(k => k.EndsWith(".uasset", OIC) && (k.StartsWith(RoleNpc, OIC) || k.StartsWith(Role, OIC) || k.StartsWith(Dialog, OIC) || k.StartsWith(DefaultFace, OIC)))
        .Select(k => k.Substring(0, k.Length - ".uasset".Length)).Distinct(StringComparer.OrdinalIgnoreCase)
        .OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList());

    /// <summary>The folder names that identify the entry's character (see the class summary), or none for an entry that is
    /// not a character / RoleNPC blueprint.</summary>
    public static IReadOnlyList<string> Keys(RoleEntry e, bool dialogue)
    {
        if (e.Type != EntryType.Blueprint || e.Folder == null) return Array.Empty<string>();
        string f = e.Folder.TrimEnd('/') + "/";
        string rest = f.StartsWith(Role, OIC) ? f.Substring(Role.Length) : f.StartsWith(RoleNpc, OIC) ? f.Substring(RoleNpc.Length) : null;
        var segs = rest?.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segs == null || segs.Length < 2) return Array.Empty<string>();
        string full = segs[1], k = full.Contains('_') ? full.Substring(0, full.IndexOf('_')) : full;
        if (k.EndsWith("Nanzhu", OIC)) k = "Nanzhu";
        else if (k.EndsWith("Nvzhu", OIC)) k = "Nvzhu";
        var keys = new List<string> { k };
        if (!full.Equals(k, OIC) && !full.Contains("Nanzhu", OIC) && !full.Contains("Nvzhu", OIC)) keys.Add(full);
        if (dialogue && (k == "Nanzhu" || k == "Nvzhu")) return new List<string> { "Nanzhu", "Nvzhu" };
        // the story folders often use the character's English / pinyin name where the Role folder keeps the internal one
        // (Maxiaofang -> Chixia, Micai -> Danjin, Taohua -> Taoqi); a name of letters only is a key too
        if (e.Name is { Length: > 2 } n && n.All(char.IsLetter) && !keys.Contains(n, StringComparer.OrdinalIgnoreCase)) keys.Add(n);
        if (Aliases.TryGetValue(k, out var a)) keys.Add(a);
        return keys;
    }

    static bool Owns(string folder, IReadOnlyList<string> keys) =>
        keys.Any(k => folder.Equals(k, OIC) || folder.Split('_').Any(p => p.Equals(k, OIC)));

    /// <summary>The character's expression clips (with the shared DefaultFace ones when it has any), sorted.</summary>
    public static List<string> Expressions(IFileProvider prov, RoleEntry e)
    {
        var keys = Keys(e, false);
        if (keys.Count == 0) return new List<string>();
        var own = new List<string>();
        foreach (var p in Index(prov))
        {
            string rest = p.StartsWith(RoleNpc, OIC) ? p.Substring(RoleNpc.Length) : p.StartsWith(Role, OIC) ? p.Substring(Role.Length)
                        : p.StartsWith(Dialog, OIC) ? p.Substring(Dialog.Length) : null;
            if (rest == null) continue;
            var s = rest.Split('/');   // <body>/<char>/Expression/.../<clip>
            if (s.Length >= 4 && Bodies.Contains(s[0], StringComparer.OrdinalIgnoreCase) && s[2].Equals("Expression", OIC) && Owns(s[1], keys))
                own.Add(p);
        }
        if (own.Count > 0)
            own.AddRange(Index(prov).Where(p => p.StartsWith(DefaultFace, OIC) && p.IndexOf('/', DefaultFace.Length) < 0));
        return own;
    }

    /// <summary>The character's story dialogue animations: everything below its DialogAnim folder(s), sorted.</summary>
    public static List<string> Dialogue(IFileProvider prov, RoleEntry e)
    {
        var keys = Keys(e, true);
        if (keys.Count == 0) return new List<string>();
        var list = new List<string>();
        foreach (var p in Index(prov))
        {
            if (!p.StartsWith(Dialog, OIC)) continue;
            var s = p.Substring(Dialog.Length).Split('/');
            bool body = Bodies.Contains(s[0], StringComparer.OrdinalIgnoreCase);
            if (body ? s.Length >= 3 && Owns(s[1], keys) : s.Length >= 2 && Owns(s[0], keys)) list.Add(p);
        }
        return list;
    }
}
