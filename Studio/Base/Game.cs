// Resonance Toolkit: Studio - the opened game: its archives, the steps of opening them and what is wrong when that fails.
using System;
using System.IO;
using System.Linq;
using System.Runtime.Intrinsics.X86;
using System.Threading;
using System.Threading.Tasks;
using CUE4Parse.Compression;
using CUE4Parse.FileProvider;
using CUE4Parse.FileProvider.Vfs;
using CUE4Parse.UE4.Assets.Exports;
using CUE4Parse.UE4.Versions;
using CUE4Parse_Conversion.Textures.BC;
using Serilog;

namespace ResonanceStudio.Base;

public static class Game
{
    /// <summary>A small table every install has, in an archive that opens only with the main key.</summary>
    private const string Table = WuwaExtract.Cues.RoleDb;

    /// <summary>The game's files; null until they are opened.</summary>
    public static AbstractVfsFileProvider Provider { get; private set; }

    /// <summary>Whether a folder of the game is known.</summary>
    public static bool Found { get; private set; } = true;

    /// <summary>What is being done now, for the start page.</summary>
    public static string Step { get; private set; } = "";
    public static event Action StepChanged;

    private static readonly SemaphoreSlim One = new(1, 1);
    private static int _virtualPaths;
    private static bool _detex;

    private static void Say(string step) { Step = step; StepChanged?.Invoke(); }

    private static bool Readable => Provider?.Files.ContainsKey(Table) == true;

    /// <summary>Opens the game, or tries again what failed before. Never throws; <see cref="Problem"/> tells how it went.</summary>
    public static async Task Open()
    {
        await One.WaitAsync();
        try { await OpenSteps(); }
        catch (Exception e) { Log.Error(e, "The game could not be opened"); }
        finally { Say(""); One.Release(); }
    }

    private static async Task OpenSteps()
    {
        var s = StudioSettings.Now;
        bool again = Provider != null;
        string folder = again ? s.GameFolder : await Task.Run(GameInstall.Current);
        Found = folder != null;
        if (!Found) { Log.Warning("{Game} was not found", GameInstall.GameName); return; }

        // the keys are asked for while the archives are opened, which needs none
        Task<bool> early = !again && (s.KeyCheck == KeyCheck.Always || s.KeyCheck == KeyCheck.OncePerDay && s.KeysDate != DateTime.Today) ? Task.Run(() => GameKeys.Fetch()) : null;
        Say("Preparing");
        await Libraries();
        if (!again)
        {
            Say("Opening the archives");
            Provider = await Task.Run(() => NewProvider(folder, s.TexturePlatform));
            Log.Information("{Folder}: {Archives} archives", folder, Provider.UnloadedVfs.Count + Provider.MountedVfs.Count);
        }
        bool newKeys = early != null && await early;
        await Mount(s.Keys);
        // a few archives are always closed (content that is not out yet): with today's keys the same ones would stay closed
        bool known = !again && Readable && s.KeyCheck == KeyCheck.OncePerDay && s.KeysDate == DateTime.Today && Locked() == s.LockedArchives;
        // archives are still locked: the saved keys may be old
        if (!newKeys && !known && Provider.UnloadedVfs.Count > 0 && (again || !Readable || s.KeyCheck != KeyCheck.Never))
        {
            Say("Asking for the keys");
            newKeys = await Task.Run(() => GameKeys.Fetch());
            if (newKeys) await Mount(s.Keys);
        }
        if (newKeys && Locked() is var locked && locked != s.LockedArchives) { s.LockedArchives = locked; s.Save(); }
        if (!Readable) return;
        Say("Reading the plugin folders");
        await LoadVirtualPaths();
    }

    /// <summary>The names of the archives no key fits, in order.</summary>
    private static string Locked() => string.Join("|", Provider.UnloadedVfs.Select(v => v.Name).OrderBy(n => n, StringComparer.OrdinalIgnoreCase));

    private static DefaultFileProvider NewProvider(string folder, CUE4Parse.UE4.Assets.Exports.Texture.ETexturePlatform platform)
    {
        var p = new DefaultFileProvider(folder, SearchOption.AllDirectories, new VersionContainer(EGame.GAME_WutheringWaves, platform), StringComparer.OrdinalIgnoreCase) { ReadNaniteData = true };
        PropertyUtil.SearchPropertyInTemplate = true;   // a value an object does not save comes from its template, as in the game
        p.Initialize();
        return p;
    }

    /// <summary>Opens every archive the keys fit; those already open stay open.</summary>
    private static Task Mount(KeySet keys) => Task.Run(() =>
    {
        int total = Provider.UnloadedVfs.Count + Provider.MountedVfs.Count;
        void Count(object sender, int n) => Say($"Reading the archives · {Provider.MountedVfs.Count} of {total}");
        Provider.VfsMounted += Count;
        try
        {
            Provider.SubmitKeys(keys.ForArchives().ToList());
            Provider.PostMount();
        }
        finally { Provider.VfsMounted -= Count; }
        Log.Information("Archives open: {Mounted} of {Total}, {Files} files", Provider.MountedVfs.Count, total, Provider.Files.Count);
    });

    /// <summary>The paths of the game's plugins (/ACLPlugin/...): without them an animation's codec settings are not found and the clip
    /// comes out empty. Read once.</summary>
    public static Task LoadVirtualPaths() => _virtualPaths > 0 || Provider == null ? Task.CompletedTask : Task.Run(() =>
    {
        lock (One)
        {
            if (_virtualPaths > 0) return;
            _virtualPaths = Provider.LoadVirtualPaths();
        }
        if (_virtualPaths > 0) Log.Information("{Count} plugin paths", _virtualPaths);
        else Log.Warning("No plugin paths were found; animations may come out empty");
    });

    /// <summary>The libraries that unpack the archives (Oodle, fetched once when it is not there) and read textures (Detex, inside the program).</summary>
    private static async Task Libraries()
    {
        string folder = StudioData.Libraries;
        Directory.CreateDirectory(folder);
        if (OodleHelper.Instance == null && Avx2.IsSupported)
        {
            try { await OodleHelper.InitializeAsync(OodleFile() ?? Path.Combine(folder, OodleHelper.OODLE_NAME_CURRENT)); }
            catch (Exception e) { Log.Error("The Oodle library could not be loaded: {Error}", e.Message); }
        }
        if (_detex) return;
        string detex = Path.Combine(folder, DetexHelper.DLL_NAME);
        if (!File.Exists(detex)) await DetexHelper.LoadDllAsync(detex);
        DetexHelper.Initialize(detex);
        _detex = true;
    }

    /// <summary>The Oodle library on this PC, or null.</summary>
    public static string OodleFile() => new[] { OodleHelper.OODLE_NAME_OLD, OodleHelper.OODLE_NAME_CURRENT }
        .Select(n => Path.Combine(StudioData.Libraries, n)).FirstOrDefault(File.Exists);

    /// <summary>What keeps the Studio from reading the game, as a heading and what to do; null when all is well.</summary>
    public static (string Title, string Text)? Problem()
    {
        if (Readable && OodleHelper.Instance != null) return null;
        if (!Found)
            return ("Wuthering Waves was not found on this PC",
                    "Press Choose game folder and pick the folder the game is installed in.");
        if (OodleHelper.Instance == null)
            return Avx2.IsSupported
                ? ("A helper library is missing", "The Studio needs the Oodle library to unpack the game files and could not download it. Check your internet connection and firewall, then press Try again.")
                : ("This processor is not supported", "The library that unpacks the game files needs a processor with AVX2.");
        if (Provider == null)
            return ("The game files could not be opened", "The log says why. Close programs that may be using the game files, then press Try again.");
        if (Provider.UnloadedVfs.Count > 0)
            return ("The game files are still locked",
                    "The Studio could not get the right keys. Check your internet connection and firewall, then press Try again. After a game update it can take a while until the new keys are available.");
        return ("Some game files are missing",
                "Let the game's launcher finish its download or repair the game there, then start the Studio again.");
    }
}
