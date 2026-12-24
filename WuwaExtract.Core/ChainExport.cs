using System.Text.RegularExpressions;
using CUE4Parse.FileProvider;

namespace WuwaExtract;

/// <summary>What the "Export chain" action of a host (the FModel fork menu, the test harness) does with a list of selected packages.
/// Provider-agnostic: the host passes the provider it already has, the export root (the folder that holds "Client") and a log
/// callback. Mirrors Program.cs: blueprint -> RunBlueprint with auto cues, weapon -> cues of the weapon folder + its meshes,
/// anything else (animation, montage, effect group, DataAsset, Niagara system, mesh, MaterialController) -> RunAnimation.</summary>
public static class ChainExport
{
    public enum Kind { Chain, Weapon }

    public record Result(int Exported, int Missing, int Skipped, int Errors, int Warnings, List<string> Files, List<string> Roots);

    static readonly Regex WeaponFolder = new(@"(?<![A-Za-z0-9])R\d[A-Za-z]+?\d{3}(?:Md\d{5})?(?![0-9])", RegexOptions.CultureInvariant);

    /// <summary>The weapon folder name (R5Sword505 ...) inside a package path, or null.</summary>
    public static string WeaponNameOf(string package)
    {
        var p = Rules.Normalize(package, out _) ?? package.Trim('/');
        // first match in the folder part (the sword folder comes before its scabbard folder); a weapon mesh / DataAsset / cue group names its folder
        string dir = p.Contains('/') ? p.Substring(0, p.LastIndexOf('/')) : p;
        var m = WeaponFolder.Matches(dir).Cast<Match>().FirstOrDefault(x => x.Success);
        if (m == null) return null;
        return Regex.Replace(m.Value, @"Md\d{5}$", "");
    }

    public static Result Run(IFileProvider provider, string exportRoot, Kind kind, IEnumerable<string> packages,
                             Action<string> log, CancellationToken cancel = default, Action<ExtractProgress> progress = null)
    {
        Directory.CreateDirectory(exportRoot);
        var roots = packages.Select(p => Rules.Normalize(p, out _) ?? p.Trim('/')).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var weapons = kind == Kind.Weapon
            ? roots.Select(WeaponNameOf).Where(w => w != null).Distinct(StringComparer.OrdinalIgnoreCase).ToList()
            : new List<string>();
        if (kind == Kind.Weapon && weapons.Count == 0)
        {
            log?.Invoke("no weapon folder name (like R5Sword505) found in the selected path(s)");
            return new Result(0, 0, 0, 0, 0, new(), roots);
        }
        using var imports = new ImportCache();   // shared masters, textures and skeletons are opened once
        var bps = kind == Kind.Chain ? roots.Where(r => r.Substring(r.LastIndexOf('/') + 1).StartsWith("BP_", StringComparison.OrdinalIgnoreCase)).ToList() : new List<string>();
        var others = kind == Kind.Chain ? roots.Except(bps, StringComparer.OrdinalIgnoreCase).ToList() : new List<string>();

        var ex = new ChainExtractor(provider, new ChainOptions
        {
            OutDir = exportRoot, BinaryBatch = 4 * ChainExtractor.BatchThreads, AutoCues = bps.Count > 0, WeaponMeshes = true, Log = log, Cancel = cancel, Progress = progress,
        });
        var files = new List<string>();
        foreach (var bp in bps)
        {
            ex.RunBlueprint(bp);
            files.Add(Path.GetFileName(Outputs.WriteAttachments(ex, exportRoot, bp)));
        }
        foreach (var r in others) ex.RunAnimation(r);
        if (weapons.Count > 0) ex.RunCues(Array.Empty<string>(), Array.Empty<string>(), weapons);
        if (bps.Count > 0 || weapons.Count > 0)
        {
            // one cues file per run: named after the blueprint when there is exactly one, else after the ids / weapons
            string owner = bps.Count == 1 ? bps[0] : null;
            var prefixes = ex.RoleIds.Select(i => i.ToString()).ToList();
            files.Add(Path.GetFileName(Outputs.WriteCues(ex, exportRoot, owner, prefixes, Array.Empty<string>(),
                bps.Count > 0 ? "blueprint lookup (role id, or AI id for monsters)" : "weapon folder in the cue group paths", weapons)));
        }
        return Finish(ex, exportRoot, kind == Kind.Weapon ? "weapon" : "fmodel", kind == Kind.Weapon ? weapons : roots, files, roots, log);
    }

    /// <summary>What the character picker asks for. Blueprint entries: the body (mesh, materials, textures), the effects
    /// (attachments, buff cues, weapon meshes: a blueprint chain export) and these animation roots (each with its notifies,
    /// bullets and effects). Skins / weapons / props: Meshes (their Model folder) when Body; a weapon's cues (Weapon = its folder
    /// name, R5Sword505) when Effects.</summary>
    /// <summary>Setup = an NPC look's PD_NpcSetupData package (NpcLooks.cs): Body then exports the setup JSON, its meshes and
    /// materials instead of the blueprint's body; Icon = the entry's icon texture, written beside the model (Catalog.WriteIcons).</summary>
    public record CharacterRequest(string Blueprint, bool Body, bool Effects, IReadOnlyList<string> Animations,
                                   IReadOnlyList<string> Meshes = null, string Weapon = null, string Setup = null, string Icon = null);

    /// <summary>The character picker's export (FModel fork: WuWa -> Character Picker). Writes the same files as Run, plus the
    /// entry's icon and a WW_Exports.json record ({model package: game_version, exported}).</summary>
    public static Result RunCharacter(IFileProvider provider, string exportRoot, CharacterRequest req, Action<string> log,
                                      CancellationToken cancel = default, Action<ExtractProgress> progress = null, string gameVersion = null)
    {
        Directory.CreateDirectory(exportRoot);
        var bp = req.Blueprint == null ? null : Rules.Normalize(req.Blueprint, out _) ?? req.Blueprint.Trim('/');
        bool look = req.Setup != null;
        // the manifest is named after the root: the setup DataAsset of a look, else the blueprint, else the folder holding the
        // entry's Model folder
        string firstMesh = req.Meshes?.FirstOrDefault();
        int model = firstMesh?.IndexOf("/Model/", StringComparison.OrdinalIgnoreCase) ?? -1;
        string root = look ? req.Setup : bp ?? (model > 0 ? firstMesh.Substring(0, model) : firstMesh) ?? req.Weapon ?? "picker";
        using var imports = new ImportCache();   // shared masters, textures and skeletons are opened once
        var ex = new ChainExtractor(provider, new ChainOptions
        {
            OutDir = exportRoot, ReadAhead = ChainExtractor.BatchThreads, BinaryBatch = 4 * ChainExtractor.BatchThreads, IncludeBody = req.Body, AutoCues = req.Effects && !look, WeaponMeshes = req.Effects && !look, Log = log, Cancel = cancel, Progress = progress,
        });
        var files = new List<string>();
        try
        {
            // progress steps: one per root walked below, so the bar counts the roots still to come (each walk empties its queue)
            var lkPlan = req.Body && look ? NpcLooks.Read(provider, req.Setup) : null;
            var weapons = req.Effects && !look && req.Weapon != null ? new[] { req.Weapon } : Array.Empty<string>();
            ex.Steps = (bp != null && !look && (req.Body || req.Effects) ? 1 : 0)
                     + (req.Body && !look ? req.Meshes?.Count ?? 0 : 0)
                     + (req.Body && look ? 1 + (req.Meshes ?? lkPlan?.MeshPackages ?? new List<string>()).Count + (lkPlan?.MaterialPackages?.Count ?? 0) : 0)
                     + (weapons.Length > 0 ? 1 : 0) + (req.Animations?.Count ?? 0) + (req.Icon != null && (req.Body || req.Effects) ? 1 : 0);
            if (bp != null && !look && (req.Body || req.Effects))
            {
                ex.Step++;
                ex.Try(bp, () => ex.RunBlueprint(bp));
                ex.Try(bp + " (attachments)", () => files.Add(Path.GetFileName(Outputs.WriteAttachments(ex, exportRoot, bp))));
            }
            if (req.Body && !look)
                foreach (var m in req.Meshes ?? Array.Empty<string>()) { ex.Step++; ex.Run(m); ex.Try(m + " (physics)", () => ex.RunPhysics(m)); }
            if (req.Body && look)
            {   // the look: its setup JSON at its own path, every mesh (with the materials the mesh binds) and the setup's own materials
                ex.Step++;
                ex.Run(req.Setup, "<look>");
                var lk = lkPlan;
                foreach (var m in req.Meshes ?? lk?.MeshPackages ?? new List<string>()) { ex.Step++; ex.Run(m, req.Setup); }
                foreach (var mat in lk?.MaterialPackages ?? new List<string>()) { ex.Step++; ex.Run(mat, req.Setup); }
            }
            if (weapons.Length > 0) { ex.Step++; ex.Try(req.Weapon + " (weapon effects)", () => ex.RunCues(Array.Empty<string>(), Array.Empty<string>(), weapons)); }
            ex.Upcoming(req.Animations ?? Array.Empty<string>());
            foreach (var a in req.Animations ?? Array.Empty<string>()) { ex.Step++; ex.Try(a, () => ex.RunAnimation(a)); }
            // a skin: its effect swaps (DT_ReplaceEffect) with the new effects and what they use
            if (req.Effects && !look && bp == null && req.Weapon == null)
                ex.Try(root + " (skin effects)", () => { if (SkinEffects.Run(ex, exportRoot, SkinEffects.FolderOf(req.Meshes), log) is { } swaps) files.Add(Path.GetFileName(swaps)); });
            if (req.Effects && !look && (bp != null || weapons.Length > 0))
                ex.Try(root + " (effect list)", () => files.Add(Path.GetFileName(Outputs.WriteCues(ex, exportRoot, bp, ex.RoleIds.Select(i => i.ToString()).ToList(), Array.Empty<string>(),
                    bp != null ? "blueprint lookup (role id)" : "weapon folder in the cue group paths", weapons))));
            if (req.Icon != null && (req.Body || req.Effects)) { ex.Step++; ex.Run(req.Icon, "<icon>"); }   // the entry's icon beside its model
            if (req.Body || req.Effects) files.Add(Path.GetFileName(Catalog.RecordExport(exportRoot, root, gameVersion)));
            return Finish(ex, exportRoot, "picker", new[] { root }, files, new List<string> { root }, log, gameVersion);
        }
        catch (OperationCanceledException)
        {   // what a stopped export wrote stays, and is known as this model's
            Outputs.WriteManifest(ex, exportRoot, "picker", new[] { root });
            throw;
        }
    }

    static Result Finish(ChainExtractor ex, string exportRoot, string mode, IEnumerable<string> manifestRoots, List<string> files, List<string> roots, Action<string> log, string gameVersion = null)
    {
        ex.Flush();   // the mesh and texture files still waiting
        foreach (var b in ex.BulletList)
            log?.Invoke($"bullet {b.Bullet}{(b.Parent != null ? " (child of " + b.Parent + ")" : "")}: " + (b.Table == null ? b.Note : b.Groups.Count == 0 ? "no effect" : string.Join(", ", b.Groups.Select(g => g.Substring(g.LastIndexOf('/') + 1)))));
        int nUser = 0; ex.Try("effect values set by data assets", () => nUser = ex.WriteUserOverrides());   // <NS>.<DA>.niagara_transforms.json: systems with their DataAsset's User.* values
        if (nUser > 0) log?.Invoke($"user overrides: {nUser} DataAssets -> <NS>.<DA>{Niagara.NiagaraTransforms.Suffix}");
        int nLayer = 0; ex.Try("draw order of the effects", () => nLayer = Layering.WriteAll(ex.Exported, exportRoot, ex.Errors, left => ex.Report("Writing the effects' draw order", left, 0.8)));
        if (nLayer > 0) log?.Invoke($"layering: {nLayer} systems -> <NS>{Layering.Suffix}");
        var notifies = Outputs.MergeNotifies(ex, exportRoot, gameVersion ?? ShaderAssets.GameVersionOf(ex.Provider));
        if (notifies.Count > 0) files.Add($"{notifies.Count} {NotifiesStore.FolderFile}");
        files.Add(Path.GetFileName(Outputs.WriteManifest(ex, exportRoot, mode, manifestRoots)));
        foreach (var w in ex.Warnings) log?.Invoke($"warning: {w.Package}: {w.Error}");
        foreach (var e in ex.Errors) log?.Invoke($"error: {e.Package}: {e.Error}");
        foreach (var m in ex.Missing.Take(20)) log?.Invoke($"missing: {m.Reference} (from {m.From}): {m.Reason}");
        return new Result(ex.Exported.Count, ex.Missing.Count, ex.Skipped.Count, ex.Errors.Count, ex.Warnings.Count, files, roots);
    }
}
