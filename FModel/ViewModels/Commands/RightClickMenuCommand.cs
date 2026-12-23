using System;
using System.Collections;
using System.Collections.Generic;
using System.Data;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CUE4Parse.FileProvider.Objects;
using CUE4Parse.Utils;
using FModel.Framework;
using FModel.Services;
using FModel.Settings;
using FModel.Views.Resources.Controls;

namespace FModel.ViewModels.Commands;

public class RightClickMenuCommand : ViewModelCommand<ApplicationViewModel>
{
    private ThreadWorkerViewModel _threadWorkerView => ApplicationService.ThreadWorkerView;

    public RightClickMenuCommand(ApplicationViewModel contextViewModel) : base(contextViewModel) { }

    private enum EAction
    {
        Show,
        Export,
    }

    private enum EShowAssetType
    {
        None,
        JSON,
        Metadata,
        References,
        Decompile,
    }

    public override async void Execute(ApplicationViewModel contextViewModel, object parameter)
    {
        if (parameter is not object[] parameters || parameters[0] is not string trigger)
            return;

        var param = (parameters[1] as IEnumerable)?.OfType<object>().ToArray() ?? [];
        if (param.Length == 0) return;

        // WuWa chain export (ViewModels/WuwaChainExport.cs)
        if (WuwaChainExport.IsWuwaTrigger(trigger))
        {
            await WuwaChainExport.RunAsync(contextViewModel, trigger, param);
            return;
        }

        if (trigger == "Go_To_Folder")
        {
            // Works from search results (any of the 3 modes) or normal browsing alike — jumps
            // the left tree straight to whichever folder actually contains the clicked asset,
            // instead of leaving you to retrace the path by hand.
            var target = param.OfType<GameFileViewModel>().FirstOrDefault();
            if (target?.Asset.Directory is not { Length: > 0 } directory) return;

            var folder = FindFolderByPath(contextViewModel.CUE4Parse.AssetsFolder.Folders, directory);
            if (folder == null) return;

            contextViewModel.SelectedLeftTabIndex = 1;
            folder.NavigateInto();
            return;
        }

        if (trigger == "Save_Selected")
        {
            // The right-click panel now lets you tick as many export types as you want and hit
            // one "Export" item at the bottom, instead of navigating into a submenu per type.
            // Each ticked type still runs through the exact same per-type pipeline below (own
            // destination directory, own file/folder handling) — just looped instead of picked once.
            var selection = ExportSelectionViewModel.Instance;
            var triggers = new List<string>(8);
            if (selection.Data) triggers.Add("Save_Data");
            if (selection.EmbeddedFiles) triggers.Add("Save_EmbeddedFiles");
            if (selection.Properties) triggers.Add("Save_Properties");
            if (selection.Textures) triggers.Add("Save_Textures");
            if (selection.Models) triggers.Add("Save_Models");
            if (selection.Worlds) triggers.Add("Save_Worlds");
            if (selection.Animations) triggers.Add("Save_Animations");
            if (selection.Audio) triggers.Add("Save_Audio");
            if (selection.Code) triggers.Add("Save_Code");

            // "All" used to be a single combined bulktype value that RunAsync could recognize
            // and use to scope Models exports to only what's physically inside the picked
            // folder. Now that each ticked type runs through its own separate RunAsync call,
            // no single call ever sees the full combination, so that scoping never fires and
            // Models exports silently pull shared textures/materials from wherever they
            // actually live in the archive. Decide it once, up front, from the ticks themselves.
            var isAllExport = selection.Models && selection.Textures && selection.Animations && selection.Properties;
            UserSettings.SuppressModelAttachments = isAllExport;

            // Properties (.json) and Models can end up writing the same .json (e.g. a material's). Whatever Properties
            // wrote is protected for the duration of this run, so it wins no matter which type runs first.
            CUE4Parse_Conversion.ExportFileGuard.Begin();
            try
            {
                foreach (var t in triggers)
                {
                    await RunAsync(contextViewModel, t, param);
                }
            }
            finally
            {
                UserSettings.SuppressModelAttachments = false;
                // with Automatic Export off the models are only queued and get written later, so keep the protection until then
                CUE4Parse_Conversion.ExportFileGuard.End(keepProtected: !UserSettings.Default.AutoExport);
            }

            // WuWa: the ticked chain export runs last, on the same selection (packages and folders)
            if (selection.Chain)
                await WuwaChainExport.RunAsync(contextViewModel, WuwaChainExport.ChainTrigger, param);
            return;
        }

        await RunAsync(contextViewModel, trigger, param);
    }

    private async Task RunAsync(ApplicationViewModel contextViewModel, string trigger, object[] param)
    {
        var folders = param.OfType<TreeItem>().ToArray();
        var assets = param
            .Select(static item => item switch
            {
                GameFile gf => gf, // Search view passes GameFile directly
                GameFileViewModel gvm => gvm.Asset,
                _ => null
            })
            .Where(static gf => gf is not null).ToArray();

        if (folders.Length == 0 && assets.Length == 0)
            return;

        var assetsGroups = assets.GroupBy(static gf => gf.Directory);
        var (action, showtype, bulktype) = trigger switch
        {
            "Assets_Extract_New_Tab" => (EAction.Show, EShowAssetType.JSON, EBulkType.None),
            "Assets_Show_Metadata" => (EAction.Show, EShowAssetType.Metadata, EBulkType.None),
            "Assets_Show_References" => (EAction.Show, EShowAssetType.References, EBulkType.None),
            "Assets_Decompile" => (EAction.Show, EShowAssetType.Decompile, EBulkType.Code),

            "Save_Data" => (EAction.Export, EShowAssetType.None, EBulkType.Raw),
            "Save_EmbeddedFiles" => (EAction.Export, EShowAssetType.None, EBulkType.EmbeddedFiles),
            "Save_Properties" => (EAction.Export, EShowAssetType.None, EBulkType.Properties),
            "Save_Textures" => (EAction.Export, EShowAssetType.None, EBulkType.Textures),
            "Save_Models" => (EAction.Export, EShowAssetType.None, EBulkType.Meshes),
            "Save_Worlds" => (EAction.Export, EShowAssetType.None, EBulkType.Worlds),
            "Save_Animations" => (EAction.Export, EShowAssetType.None, EBulkType.Animations),
            "Save_Audio" => (EAction.Export, EShowAssetType.None, EBulkType.Audio),
            "Save_Code" => (EAction.Export, EShowAssetType.None, EBulkType.Code),

            _ => throw new ArgumentOutOfRangeException("Unsupported asset action."),
        };

        // no 3D preview picture is drawn while this export runs (they read and decode the same assets)
        using var exportPause = action is EAction.Export ? await MeshThumbnail.PauseForExportAsync() : null;

        Interlocked.Exchange(ref contextViewModel.CUE4Parse.ExportedCount, 0);
        Interlocked.Exchange(ref contextViewModel.CUE4Parse.FailedExportCount, 0);
        await _threadWorkerView.Begin(cancellationToken =>
        {
            if (action is EAction.Show)
            {
                if (showtype is EShowAssetType.References)
                    assets = [assets.FirstOrDefault()];

                Action<GameFile> entryAction = showtype switch
                {
                    EShowAssetType.JSON => entry => contextViewModel.CUE4Parse.Extract(cancellationToken, entry, true),
                    EShowAssetType.Metadata => entry => contextViewModel.CUE4Parse.ShowMetadata(entry),
                    EShowAssetType.Decompile => entry => contextViewModel.CUE4Parse.Decompile(entry),
                    EShowAssetType.References => entry => contextViewModel.CUE4Parse.FindReferences(entry),
                    _ => throw new ArgumentOutOfRangeException("Unsupported asset action type."),
                };

                foreach (var entry in assets)
                {
                    Thread.Yield();
                    cancellationToken.ThrowIfCancellationRequested();
                    entryAction(entry);
                }

                return;
            }

            var (dirType, filetype) = bulktype switch
            {
                EBulkType.Raw => (UserSettings.WithExports(UserSettings.Default.RawDataDirectory), "files"),
                EBulkType.EmbeddedFiles => (UserSettings.WithExports(UserSettings.Default.RawDataDirectory), "embedded files"),
                EBulkType.Properties => (UserSettings.WithExports(UserSettings.Default.PropertiesDirectory), "json files"),
                EBulkType.Textures => (UserSettings.WithExports(UserSettings.Default.TextureDirectory), "textures"),
                EBulkType.Meshes => (UserSettings.WithExports(UserSettings.Default.ModelDirectory), "models"),
                EBulkType.Worlds => (UserSettings.WithExports(UserSettings.Default.ModelDirectory), "worlds"),
                EBulkType.Animations => (UserSettings.WithExports(UserSettings.Default.ModelDirectory), "animations"),
                EBulkType.Audio => (UserSettings.WithExports(UserSettings.Default.AudioDirectory), "audio files"),
                EBulkType.Code => (UserSettings.WithExports(UserSettings.Default.CodeDirectory), "code files"),
                var all when all == (EBulkType.Meshes | EBulkType.Textures | EBulkType.Animations | EBulkType.Properties)
                    => (UserSettings.WithExports(UserSettings.Default.ModelDirectory), "assets"),
                _ => (null, null),
            };

            if (string.IsNullOrEmpty(dirType))
                return;

            Action<TreeItem> folderAction = bulktype switch
            {
                EBulkType.Raw => folder => contextViewModel.CUE4Parse.ExportFolder(cancellationToken, folder),
                _ => folder => contextViewModel.CUE4Parse.ExtractFolder(cancellationToken, folder, bulktype | EBulkType.Auto),
            };

            foreach (var folder in folders)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var queuedBefore = ExportSessionViewModel.Instance.Session.TotalQueued;
                folderAction(folder);

                var path = Path.Combine(dirType, UserSettings.Default.KeepDirectoryStructure ? folder.PathAtThisPoint : folder.PathAtThisPoint.SubstringAfterLast('/')).Replace('\\', '/');
                LogExport(contextViewModel, folder.PathAtThisPoint, path, dirType, filetype, queuedBefore);
            }

            Action<GameFile, EBulkType> fileAction = bulktype switch
            {
                EBulkType.Raw => (entry, _) => contextViewModel.CUE4Parse.ExportData(entry),
                _ => (entry, bulk) => contextViewModel.CUE4Parse.Extract(cancellationToken, entry, false, bulk),
            };

            foreach (var group in assetsGroups)
            {
                var directory = group.Key;
                var list = group.ToArray();
                var update = list.Length > 1;
                var bulk = bulktype | (update ? EBulkType.Auto : EBulkType.None);
                var queuedBefore = ExportSessionViewModel.Instance.Session.TotalQueued;
                foreach (var entry in list)
                {
                    Thread.Yield();
                    cancellationToken.ThrowIfCancellationRequested();
                    fileAction(entry, bulk);
                }

                if (update)
                {
                    var path = Path.Combine(dirType, UserSettings.Default.KeepDirectoryStructure ? directory : directory.SubstringAfterLast('/')).Replace('\\', '/');
                    LogExport(contextViewModel, directory, path, dirType, filetype, queuedBefore);
                }
            }
        });

        if (action is EAction.Export)
        {
            await ExportSessionViewModel.Instance.ExportAutomaticallyAsync();
        }
    }

    private static TreeItem FindFolderByPath(IEnumerable<TreeItem> roots, string directory)
    {
        var segments = directory.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var current = roots;
        TreeItem found = null;
        foreach (var segment in segments)
        {
            found = current.FirstOrDefault(f => string.Equals(f.Header, segment, StringComparison.OrdinalIgnoreCase));
            if (found == null) return null;
            current = found.Folders;
        }
        return found;
    }

    private void LogExport(ApplicationViewModel contextViewModel, string directory, string path, string basePath, string fileType, int queuedBefore = 0)
    {
        var queuedDelta = ExportSessionViewModel.Instance.Session.TotalQueued - queuedBefore;
        if (contextViewModel.CUE4Parse.ExportedCount > 0)
        {
            FLogger.Append(ELog.Information, () =>
            {
                FLogger.Text($"Successfully exported {contextViewModel.CUE4Parse.ExportedCount} {fileType} from ", Constants.WHITE);
                FLogger.Link(directory, path, true);
            });
        }
        else if (queuedDelta > 0)
        {
            FLogger.Append(ELog.Information, () =>
            {
                FLogger.Text($"Queued {queuedDelta} {fileType} for export from {directory}, exporting automatically...", Constants.WHITE, true);
            });
        }
        else if (contextViewModel.CUE4Parse.FailedExportCount == 0)
        {
            // Not an error because folder simply might not contain type of asset user is trying to save
            FLogger.Append(ELog.Warning, () =>
            {
                FLogger.Text($"Failed to find any {fileType} in {directory}", Constants.WHITE, true);
            });
        }

        if (contextViewModel.CUE4Parse.FailedExportCount > 0)
        {
            FLogger.Append(ELog.Error, () =>
            {
                FLogger.Text($"Failed to export {contextViewModel.CUE4Parse.FailedExportCount} {fileType} from {directory}", Constants.WHITE, true);
            });
        }

        Interlocked.Exchange(ref contextViewModel.CUE4Parse.ExportedCount, 0);
        Interlocked.Exchange(ref contextViewModel.CUE4Parse.FailedExportCount, 0);
    }
}
