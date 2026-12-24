// ---- WuWa fork (our own code, not upstream FModel): are the game's archives open, and what to do when they are not. ----
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FModel;
using FModel.Settings;
using FModel.ViewModels.ApiEndpoints;
using FModel.ViewModels.ApiEndpoints.Models;
using Serilog;

namespace FModel.ViewModels;

public static class WuwaKeys
{
    /// <summary>A small table every install has, in an archive that opens only with the game's main key.</summary>
    const string Table = WuwaExtract.Cues.RoleDb;

    /// <summary>True when the selected folder is a Wuthering Waves install.</summary>
    public static bool IsGame => WuwaGameDetection.InstallOf(UserSettings.Default.CurrentDir?.GameDirectory) != null;

    /// <summary>The keys from the Studio's own address, whatever another FModel saved in the shared settings (an old address there can
    /// answer with outdated keys); from the saved address only when the own one gives none.</summary>
    public static AesResponse Fetch(DynamicApiEndpoint api, CancellationToken token, EndpointSettings saved)
    {
        var usual = EndpointSettings.Default(WuwaGameDetection.GameName)[0];
        foreach (var address in new[] { usual, saved }.DistinctBy(a => a.Url + a.Path))
        {
            try
            {
                if (api.GetAesKeys(token, address.Url, address.Path) is { IsValid: true } keys) return keys;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception e) { Log.Warning(e, "WuWa keys: no usable answer"); }
        }
        return null;
    }

    /// <summary>The keys at the start, asked for while the archives are opened; true when they came.</summary>
    public static Task<bool> FetchEarly()
    {
        var directory = UserSettings.Default.CurrentDir;
        return Task.Run(() =>
        {
            if (Fetch(FModel.Services.ApplicationService.ApiEndpointView.DynamicApi, CancellationToken.None, directory.Endpoints[(int) EEndpointType.Aes]) is not { } keys) return false;
            directory.AesKeys = keys;
            return true;
        });
    }

    static bool Readable(CUE4ParseViewModel game) => game.Provider.Files.ContainsKey(Table);

    /// <summary>Asks for the keys again and opens the archives they fit. Without "always" only when keys are missing, and never
    /// against the "Never" setting unless the game cannot be read at all.</summary>
    public static async Task OpenLocked(ApplicationViewModel app, bool always)
    {
        var game = app.CUE4Parse;
        bool readable = Readable(game);
        if (!always && (game.Provider.UnloadedVfs.Count == 0 || readable && UserSettings.Default.AesReload == EAesReload.Never)) return;
        if (!await game.RefreshAes()) return;
        UserSettings.Default.CurrentDir.LastAesReload = DateTime.Today;
        var keys = UserSettings.Default.CurrentDir.AesKeys;
        // a few archives have no published key: nothing is loaded again for those
        var needed = game.Provider.RequiredKeys.Select(g => g.ToString()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (readable && keys.DynamicKeys?.Any(k => needed.Contains(k.Guid)) != true) return;
        await app.AesManager.InitAes();
        app.AesManager.HasChange = true;
        await app.UpdateProvider(false);
        app.AesManager.HasChange = false;
    }

    /// <summary>What keeps the Studio from reading the game, as a heading and what to do; null when all is well.</summary>
    public static (string Title, string Text)? Problem(ApplicationViewModel app)
    {
        if (Readable(app.CUE4Parse)) return null;
        if (!IsGame)
            return ("Wuthering Waves was not found in the selected folder",
                    "Press Choose game folder and pick Wuthering Waves in the list, or the folder the game is installed in.");
        if (app.CUE4Parse.Provider.UnloadedVfs.Count > 0)
            return ("The game files are still locked",
                    "The Studio could not get the right keys. Check your internet connection and firewall, then press Try again. After a game update it can take a while until the new keys are available.");
        return ("Some game files are missing",
                "Let the game's launcher finish its download or repair the game there, then start the Studio again.");
    }
}
