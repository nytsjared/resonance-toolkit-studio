// Resonance Toolkit: Studio - the glue between the pages and WuwaExtract.Core: the character export, the runs' summary lines, the
// clean-up of old exports.
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using ResonanceStudio.Base;
using Serilog.Events;
using WuwaExtract;

namespace ResonanceStudio.ViewModels;

public static class WuwaChainExport
{
    /// <summary>The character picker's export (Views/WuwaCharacterPicker): ChainExport.RunCharacter into the Exports folder.
    /// False when it was cancelled or failed before a result (the picker's batch export stops there; the reason is in the log).</summary>
    /// <returns>Ran = it came to its end; Problems = packages that could not be written; Reason = why, when that is known.</returns>
    public static async Task<(bool Ran, int Problems, string Reason)> RunCharacterAsync(ChainExport.CharacterRequest request, string label, Action<ExtractProgress> onProgress = null,
                                                     CancellationToken cancellationToken = default)
    {
        await Game.LoadVirtualPaths();   // /ACLPlugin/... codec settings of ACL animations (no-op once loaded)
        var provider = Game.Provider;
        var exportRoot = StudioSettings.Now.ExportFolder;
        Log(LogEventLevel.Information, $"Export {label}: body {request.Body}, effects {request.Effects}, {request.Animations.Count} animation(s) -> {exportRoot} ...");
        ChainExport.Result result = null;
        string reason = null;
        using var pause = await MeshThumbnail.PauseForExportAsync();   // no preview pictures in between (same packages and decoders)
        await Task.Run(() =>
        {
            try
            {
                result = ChainExport.RunCharacter(provider, exportRoot, request, StudioLog.Line, cancellationToken,
                    p => { onProgress?.Invoke(p); if (p.Stage == null && p.Done % 200 == 0) Log(LogEventLevel.Information, $"Export {label}: {p.Done} packages ({p.Queued} queued) ..."); },
                    GameVersionOfInstall());
            }
            catch (OperationCanceledException) { Log(LogEventLevel.Warning, $"Export {label} cancelled."); }
            catch (Exception e) { reason = Trouble.Words(e); Log(LogEventLevel.Error, $"Export {label} failed: {e.GetType().Name}: {e.Message}"); }
        });

        if (result == null) return (false, 0, reason);
        Log(result.Missing == 0 && result.Errors == 0 ? LogEventLevel.Information : LogEventLevel.Warning,
            $"Export {label}: exported {result.Exported}, missing {result.Missing}, skipped {result.Skipped}, errors {result.Errors}, warnings {result.Warnings}. Files: {string.Join(", ", result.Files)} in {exportRoot}");
        return (true, result.Errors, result.Errors > 0 && Trouble.Full(exportRoot) ? "The drive is full." : null);
    }

    /// <summary>The run's summary line with the manifest's path, in the log.</summary>
    public static void LogShaderAssets(ShaderAssets.Result result)
    {
        if (result == null) return;
        var ok = result.Missing.Count == 0 && result.Errors == 0 && result.AtlasProblems.Count == 0;
        Log(ok ? LogEventLevel.Information : LogEventLevel.Warning,
            $"Export shader assets ({string.Join(", ", result.BlocksRun ?? new())}): {result.Packages} packages, {result.Scene} scene packages, optional folders {result.OptionalFolders?.Count ?? 0}, exported {result.Exported}, missing {result.Missing.Count}, atlases {result.Atlases.Count}, atlas problems {result.AtlasProblems.Count}, errors {result.Errors}. Manifest: {result.Manifest}");
    }

    public static void LogModelNamesResult(ModelNames.Result result)
    {
        if (result == null) return;
        Log(LogEventLevel.Information, $"Export model names: {result.Models} model keys, {result.Monsters} monster folders, {result.Weapons?.Characters ?? 0} characters' weapons (WW_Weapons.json). {result.ModelPath}");
    }

    /// <summary>The game version string of the opened install (ShaderAssets.GameVersion: the Steam build id, else the newest pak's
    /// date), which GameVersion looks for from the Client folder downwards.</summary>
    public static string GameVersionOfInstall() => ShaderAssets.GameVersion(StudioSettings.Now.GameFolder ?? "");

    /// <summary>The "tool" of the WW_Notifies.json files the Studio writes; the same as in earlier versions, so existing files stay as they are.</summary>
    public const string NotifiesTool = "fmodel_wuwa";

    /// <summary>Clean Up Old Exports: a dry run with every archive open, its counts in a question, then the move into
    /// WW_Stale/&lt;date&gt; (StaleExports.Run).</summary>
    public static async Task RunStaleExportsAsync()
    {
        var provider = Game.Provider;
        var exportRoot = StudioSettings.Now.ExportFolder;
        JObject dry = null;
        await Work.Run(cancellationToken =>
        {
            // older exports first get the texture JSON (with WuwaAssetPath) the clean-up reads to place texture copies
            try
            {
                var tj = TextureJsons.Backfill(provider, exportRoot, null, msg => { if (msg.Contains("unresolved", StringComparison.Ordinal)) Log(LogEventLevel.Warning, msg); }, cancellationToken);
                if (tj.Written > 0) Log(LogEventLevel.Information, $"Clean Up Old Exports: wrote {tj.Written} missing texture JSONs first ({tj.Unresolved.Count} unresolved).");
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception e) { Log(LogEventLevel.Warning, $"Texture JSONs: {e.GetType().Name}: {e.Message}"); }
            dry = StaleExports.Run(provider, exportRoot, false, msg => Log(LogEventLevel.Information, msg), cancellationToken);
        });
        if (dry == null) return;
        int files = (int)dry["counts"]["files"], locked = (int)dry["archives_not_opened"];
        if (locked > 0) { Log(LogEventLevel.Warning, $"Clean Up Old Exports: {locked} archive(s) are not open, so nothing is decided."); return; }
        if (files == 0) { Log(LogEventLevel.Information, $"Clean Up Old Exports: nothing from an older game version under {exportRoot}."); return; }
        var kinds = string.Join(", ", ((JObject)dry["counts"]["by_kind"]).Properties().Select(p => $"{p.Value} {p.Name}"));
        int entries = ((JArray)dry["index_entries"]).Sum(x => ((JArray)x["entries_removed"]).Count);
        int undecided = ((JArray)dry["undecided_texture_copies"]).Count;
        var box = new AdonisUI.Controls.MessageBoxModel
        {
            Text = $"{files} exported files come from game packages that are no longer at that path ({kinds}).\n\n" +
                   $"Move them to {Path.Combine(exportRoot, "WW_Stale", DateTime.Now.ToString("yyyy-MM-dd"))}, keeping their folders, and remove " +
                   $"their {entries} entries from the indexes (copies of the indexes go there too)? Nothing is deleted: moving the folder's " +
                   $"contents back undoes it.\n\nThe list is in WW_Logs\\stale_{DateTime.Now:yyyy-MM-dd}.md." +
                   (undecided > 0 ? $" {undecided} texture copies beside models could not be decided and stay where they are." : ""),
            Caption = "Clean Up Old Exports", Icon = AdonisUI.Controls.MessageBoxImage.Question,
            Buttons = AdonisUI.Controls.MessageBoxButtons.YesNo(), IsSoundEnabled = false,
        };
        AdonisUI.Controls.MessageBox.Show(box);
        if (box.Result != AdonisUI.Controls.MessageBoxResult.Yes) return;
        await Work.Run(cancellationToken => StaleExports.Run(provider, exportRoot, true, msg => Log(LogEventLevel.Information, msg), cancellationToken));
    }

    private static void Log(LogEventLevel level, string message) => StudioLog.Write(level, message);
}
