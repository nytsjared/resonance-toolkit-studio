// ---- WuWa chain export (our own code, not upstream FModel): the glue between FModel's UI and WuwaExtract.Core (ChainExport.Run). ----
// Menu items "Export chain (with dependencies)" / "Export weapon (cues + meshes)" in FileContextMenu.xaml send the triggers
// Wuwa_Export_Chain / Wuwa_Export_Weapon through RightClickMenuCommand to RunAsync below; the tick "Chain (with dependencies)"
// (ExportSelectionViewModel.Chain) runs the chain export after the other ticked types when "Export" is clicked.
using System;
using System.Collections;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CUE4Parse.FileProvider.Objects;
using FModel.Services;
using FModel.Settings;
using FModel.Views.Resources.Controls;
using WuwaExtract;

namespace FModel.ViewModels;

public static class WuwaChainExport
{
    public const string ChainTrigger = "Wuwa_Export_Chain", MapTrigger = "Wuwa_Save_Map";

    public static bool IsWuwaTrigger(string trigger) => trigger is ChainTrigger or MapTrigger;

    /// <summary>The files of a folder of the left tree and of all its subfolders.</summary>
    static System.Collections.Generic.IEnumerable<GameFile> FolderPackages(TreeItem folder) =>
        folder.AssetsList.Assets.Select(static a => a.Asset).Concat(folder.Folders.SelectMany(FolderPackages));

    public static async Task RunAsync(ApplicationViewModel contextViewModel, string trigger, object[] param)
    {
        var assets = param.Select(static item => item switch { GameFile gf => gf, GameFileViewModel gvm => gvm.Asset, _ => null })
                          .Where(static gf => gf is not null)
                          .Concat(param.OfType<TreeItem>().SelectMany(FolderPackages))   // a selected folder: every package in it and below
                          .Where(static gf => gf.Extension is "uasset" or "umap")
                          .DistinctBy(static gf => gf.PathWithoutExtension, StringComparer.OrdinalIgnoreCase).ToArray();
        if (assets.Length == 0)
        {
            Log(ELog.Warning, "Export chain: select one or more packages or folders with packages.");
            return;
        }

        if (trigger == MapTrigger)
        {   // the Map Export panel (child process with its memory guard, area choice) opened on that map
            var level = assets.FirstOrDefault(static a => a.Extension == "umap")?.PathWithoutExtension;
            if (level == null) { Log(ELog.Warning, "Save map (WuWa): select a .umap level."); return; }
            System.Windows.Application.Current.Dispatcher.Invoke(() =>
                FModel.Views.WuwaStudio.Open(FModel.Views.WuwaStudio.Mode.MapExport, level));
            return;
        }

        await contextViewModel.CUE4Parse.LoadVirtualPaths();   // /ACLPlugin/... codec settings of ACL animations (no-op once loaded)
        var provider = contextViewModel.CUE4Parse.Provider;
        // the folder that holds Client\ (FModel's "Exports" folder; the same one Save Properties writes to)
        var exportRoot = UserSettings.Default.PropertiesDirectory;
        var kind = ChainExport.Kind.Chain;
        var packages = assets.Select(static a => a.PathWithoutExtension).ToArray();

        Log(ELog.Information, $"Export chain: {packages.Length} root(s) -> {exportRoot} ...");
        ChainExport.Result result = null;
        await ApplicationService.ThreadWorkerView.Begin(cancellationToken =>
        {
            try
            {
                result = ChainExport.Run(provider, exportRoot, kind, packages,
                    msg => Log(msg.StartsWith("error", StringComparison.Ordinal) ? ELog.Error : msg.StartsWith("warning", StringComparison.Ordinal) || msg.StartsWith("missing", StringComparison.Ordinal) ? ELog.Warning : ELog.Information, msg),
                    cancellationToken,
                    p => { if (p.Stage == null && p.Done % 200 == 0) Log(ELog.Information, $"Export chain: {p.Done} packages ({p.Queued} queued) ..."); });
            }
            catch (OperationCanceledException) { Log(ELog.Warning, "Export chain cancelled."); }
            catch (Exception e) { Log(ELog.Error, $"Export chain failed: {e.GetType().Name}: {e.Message}"); }
        });

        if (result == null) return;
        var ok = result.Missing == 0 && result.Errors == 0;
        FLogger.Append(ok ? ELog.Information : ELog.Warning, () =>
        {
            FLogger.Text($"Export chain: exported {result.Exported}, missing {result.Missing}, skipped {result.Skipped}, errors {result.Errors}, warnings {result.Warnings}. Files: {string.Join(", ", result.Files)} in ", Constants.WHITE);
            FLogger.Link(exportRoot, exportRoot, true);
        });
    }

    /// <summary>The character picker's export (Views/WuwaCharacterPicker): ChainExport.RunCharacter into the Exports folder.
    /// False when it was cancelled or failed before a result (the picker's batch export stops there; the reason is in the log).
    /// Runs on its own task with the caller's cancel, not on FModel's worker: that one may be busy (the explorer loading a
    /// folder), and would then skip the export without a word.</summary>
    public static async Task<bool> RunCharacterAsync(ChainExport.CharacterRequest request, string label, Action<ExtractProgress> onProgress = null,
                                                     CancellationToken cancellationToken = default)
    {
        await ApplicationService.ApplicationView.CUE4Parse.LoadVirtualPaths();   // /ACLPlugin/... codec settings of ACL animations (no-op once loaded)
        var provider = ApplicationService.ApplicationView.CUE4Parse.Provider;
        var exportRoot = UserSettings.Default.PropertiesDirectory;
        Log(ELog.Information, $"Export {label}: body {request.Body}, effects {request.Effects}, {request.Animations.Count} animation(s) -> {exportRoot} ...");
        ChainExport.Result result = null;
        using var pause = await MeshThumbnail.PauseForExportAsync();   // no explorer pictures in between (same packages and decoders)
        await Task.Run(() =>
        {
            try
            {
                result = ChainExport.RunCharacter(provider, exportRoot, request,
                    msg => Log(msg.StartsWith("error", StringComparison.Ordinal) ? ELog.Error : msg.StartsWith("warning", StringComparison.Ordinal) || msg.StartsWith("missing", StringComparison.Ordinal) ? ELog.Warning : ELog.Information, msg),
                    cancellationToken,
                    p => { onProgress?.Invoke(p); if (p.Stage == null && p.Done % 200 == 0) Log(ELog.Information, $"Export {label}: {p.Done} packages ({p.Queued} queued) ..."); },
                    GameVersionOfInstall());
            }
            catch (OperationCanceledException) { Log(ELog.Warning, $"Export {label} cancelled."); }
            catch (Exception e) { Log(ELog.Error, $"Export {label} failed: {e.GetType().Name}: {e.Message}"); }
        });

        if (result == null) return false;
        var ok = result.Missing == 0 && result.Errors == 0;
        FLogger.Append(ok ? ELog.Information : ELog.Warning, () =>
        {
            FLogger.Text($"Export {label}: exported {result.Exported}, missing {result.Missing}, skipped {result.Skipped}, errors {result.Errors}, warnings {result.Warnings}. Files: {string.Join(", ", result.Files)} in ", Constants.WHITE);
            FLogger.Link(exportRoot, exportRoot, true);
        });
        return true;
    }

    /// <summary>A run line to FModel's log, its level from its start (error / warning / missing / atlas).</summary>
    public static void LogLine(string msg) =>
        Log(msg.StartsWith("error", StringComparison.Ordinal) ? ELog.Error
            : msg.StartsWith("warning", StringComparison.Ordinal) || msg.StartsWith("missing", StringComparison.Ordinal) || msg.StartsWith("atlas:", StringComparison.Ordinal) ? ELog.Warning
            : ELog.Information, msg);

    /// <summary>The run's summary line with the manifest link, in FModel's log.</summary>
    public static void LogShaderAssets(ShaderAssets.Result result)
    {
        if (result == null) return;
        var ok = result.Missing.Count == 0 && result.Errors == 0 && result.AtlasProblems.Count == 0;
        FLogger.Append(ok ? ELog.Information : ELog.Warning, () =>
        {
            FLogger.Text($"Export shader assets ({string.Join(", ", result.BlocksRun ?? new())}): {result.Packages} packages, {result.Scene} scene packages, optional folders {result.OptionalFolders?.Count ?? 0}, exported {result.Exported}, missing {result.Missing.Count}, atlases {result.Atlases.Count}, atlas problems {result.AtlasProblems.Count}, errors {result.Errors}. Manifest: ", Constants.WHITE);
            FLogger.Link(result.Manifest, result.Manifest, true);
        });
    }

    public static void LogModelNamesResult(ModelNames.Result result) => LogModelNames(result);

    /// <summary>"Export Model Names": the add-on's English name tables (WuwaExtract.ModelNames.Run) into the Exports folder.
    /// Export Shader Assets runs it too, inside its own worker.</summary>
    static ModelNames.Result ModelNamesIn(CUE4Parse.FileProvider.IFileProvider provider, string exportRoot)
    {
        try { return ModelNames.Run(provider, exportRoot, msg => Log(ELog.Information, msg), GameVersionOfInstall(), "en"); }   // exported files are always English (the add-on matches these names), whatever the asset language
        catch (Exception e) { Log(ELog.Error, $"Export model names failed: {e.GetType().Name}: {e.Message}"); return null; }
    }

    static void LogModelNames(ModelNames.Result result)
    {
        if (result == null) return;
        FLogger.Append(ELog.Information, () =>
        {
            FLogger.Text($"Export model names: {result.Models} model keys, {result.Monsters} monster folders, {result.Weapons?.Characters ?? 0} characters' weapons (WW_Weapons.json). ", Constants.WHITE);
            FLogger.Link(result.ModelPath, result.ModelPath, true);
        });
    }

    /// <summary>The game version string of the loaded install (ShaderAssets.GameVersion: the Steam build id, else the newest pak's
    /// date); FModel's game directory is the game's Client folder, which GameVersion walks down from.</summary>
    public static string GameVersionOfInstall() => ShaderAssets.GameVersion(UserSettings.Default.CurrentDir?.GameDirectory ?? "");

    /// <summary>The "tool" of the WW_Notifies.json files when the fork writes them.</summary>
    public const string NotifiesTool = "fmodel_wuwa";

    /// <summary>After an Export Session run, the clips whose .ueanim it wrote get their
    /// entry in their folder's WW_Notifies.json (NotifiesStore.ForExported: read from the paks in memory, merged into
    /// the folder file). Runs after the export, on a worker thread; logs one line.</summary>
    public static async Task NotifiesAfterExportAsync(System.Collections.Generic.IReadOnlyList<CUE4Parse_Conversion.ExportResult> results)
    {
        var files = results?.Where(static r => r.Success && r.DiskFilePaths != null)
                            .SelectMany(static r => r.DiskFilePaths)
                            .Where(static f => f.EndsWith(".ueanim", StringComparison.OrdinalIgnoreCase)).ToList();
        if (files is not { Count: > 0 }) return;
        // the export root of each file: the folder holding its Client\ (or Engine\)
        static string RootOf(string f)
        {
            var full = Path.GetFullPath(f);
            foreach (var top in new[] { "Client", "Engine" })
            {
                int k = full.IndexOf(Path.DirectorySeparatorChar + top + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
                if (k > 0) return full.Substring(0, k);
            }
            return null;
        }
        var provider = ApplicationService.ApplicationView.CUE4Parse.Provider;
        string version = GameVersionOfInstall();
        foreach (var group in files.GroupBy(RootOf, StringComparer.OrdinalIgnoreCase).Where(static g => g.Key != null))
        {
            try
            {
                var r = await Task.Run(() => NotifiesStore.ForExported(provider, group.Key, group, version, NotifiesTool));
                if (r.Built > 0 || r.Failed > 0)
                    Log(r.Failed > 0 ? ELog.Warning : ELog.Information,
                        $"WW_Notifies.json: {r.Built} clip(s) updated in {r.Written.Files} folder file(s){(r.Failed > 0 ? $", {r.Failed} failed ({r.Failures.FirstOrDefault()})" : "")}, {r.Seconds:F1} s");
            }
            catch (Exception e) { Log(ELog.Error, $"notifies.json not updated: {e.GetType().Name}: {e.Message}"); }
        }
    }

    /// <summary>WuWa -> Move Outputs: the root attachments_* / cues_* / manifest_*
    /// of an export made before rev. 3 to their new places, and WW_Blueprints.json written (Outputs.MoveRootFiles).</summary>
    /// <summary>WuWa -> Clean Up Old Exports: a dry run with FModel's provider (every
    /// archive open), its counts in a question, then the move into WW_Stale/&lt;date&gt; (StaleExports.Run).</summary>
    public static async Task RunStaleExportsAsync()
    {
        var provider = ApplicationService.ApplicationView.CUE4Parse.Provider;
        var exportRoot = UserSettings.Default.PropertiesDirectory;
        Newtonsoft.Json.Linq.JObject dry = null;
        await ApplicationService.ThreadWorkerView.Begin(cancellationToken =>
        {
            // older exports first get the texture JSON (with WuwaAssetPath) the clean-up reads to place texture copies
            try
            {
                var tj = TextureJsons.Backfill(provider, exportRoot, null, msg => { if (msg.Contains("unresolved", StringComparison.Ordinal)) Log(ELog.Warning, msg); }, cancellationToken);
                if (tj.Written > 0) Log(ELog.Information, $"Clean Up Old Exports: wrote {tj.Written} missing texture JSONs first ({tj.Unresolved.Count} unresolved).");
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception e) { Log(ELog.Warning, $"Texture JSONs: {e.GetType().Name}: {e.Message}"); }
            try { dry = StaleExports.Run(provider, exportRoot, false, msg => Log(ELog.Information, msg), cancellationToken); }
            catch (OperationCanceledException) { Log(ELog.Warning, "Clean Up Old Exports cancelled."); }
            catch (Exception e) { Log(ELog.Error, $"Clean Up Old Exports failed: {e.GetType().Name}: {e.Message}"); }
        });
        if (dry == null) return;
        int files = (int)dry["counts"]["files"], locked = (int)dry["archives_not_opened"];
        if (locked > 0) { Log(ELog.Warning, $"Clean Up Old Exports: {locked} archive(s) are not open, so nothing is decided. Load every archive's key first."); return; }
        if (files == 0) { Log(ELog.Information, $"Clean Up Old Exports: nothing from an older game version under {exportRoot}."); return; }
        var kinds = string.Join(", ", ((Newtonsoft.Json.Linq.JObject)dry["counts"]["by_kind"]).Properties().Select(p => $"{p.Value} {p.Name}"));
        int entries = ((Newtonsoft.Json.Linq.JArray)dry["index_entries"]).Sum(x => ((Newtonsoft.Json.Linq.JArray)x["entries_removed"]).Count);
        int undecided = ((Newtonsoft.Json.Linq.JArray)dry["undecided_texture_copies"]).Count;
        var box = new AdonisUI.Controls.MessageBoxModel
        {
            Text = $"{files} exported files come from game packages that are no longer at that path ({kinds}).\n\n" +
                   $"Move them to {Path.Combine(exportRoot, "WW_Stale", DateTime.Now.ToString("yyyy-MM-dd"))}, keeping their folders, and remove " +
                   $"their {entries} entries from the indexes (copies of the indexes go there too)? Nothing is deleted: moving the folder's " +
                   $"contents back undoes it.\n\nThe list is in WW_Logs\\stale_{DateTime.Now:yyyy-MM-dd}.md." +
                   (undecided > 0 ? $" {undecided} texture copies beside models could not be decided and stay where they are." : ""),
            Caption = "WuWa Clean Up Old Exports", Icon = AdonisUI.Controls.MessageBoxImage.Question,
            Buttons = AdonisUI.Controls.MessageBoxButtons.YesNo(), IsSoundEnabled = false,
        };
        AdonisUI.Controls.MessageBox.Show(box);
        if (box.Result != AdonisUI.Controls.MessageBoxResult.Yes) return;
        await ApplicationService.ThreadWorkerView.Begin(cancellationToken =>
        {
            try { StaleExports.Run(provider, exportRoot, true, msg => Log(ELog.Information, msg), cancellationToken); }
            catch (Exception e) { Log(ELog.Error, $"Clean Up Old Exports failed: {e.GetType().Name}: {e.Message}"); }
        });
    }

    private static void Log(ELog level, string message) => FLogger.Append(level, () => FLogger.Text(message, Constants.WHITE, true));
}
