using CUE4Parse.Compression;
using CUE4Parse.Encryption.Aes;
using CUE4Parse.FileProvider;
using CUE4Parse.UE4.Objects.Core.Misc;
using CUE4Parse.UE4.Versions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Serialization;
using WuwaExtract;

// wuwa_extract: the fork's command line; the families and their flags are in Usage() at the end of this file
// UTF-8 to a pipe or file (the Studio reads it so); a console window keeps its own encoding
if (Console.IsOutputRedirected) Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), new System.Text.UTF8Encoding(false)) { AutoFlush = true });
if (Console.IsErrorRedirected) Console.SetError(new StreamWriter(Console.OpenStandardError(), new System.Text.UTF8Encoding(false)) { AutoFlush = true });
var roots = new List<string>();
var cuePrefixes = new List<string>(); var cueFolders = new List<string>(); var weaponNames = new List<string>(); var groupFolders = new List<string>(); bool weaponMeshes = false;
string cfgPath = null, outDir = null, mode = null, oodle = null;
string animBones = null; bool thumbExported = false, updateMapData = false, mechDiy = false, farCards = false; string newFilesList = null, undoExport = null; var boneNames = new List<string>(); var dumpRaw = new List<string>(); var findRefs = new List<string>(); var findIn = new List<string>(); bool keepTransforms = false; bool verbose = false, withBody = false, niagaraTransforms = true, noAutoCues = false, followBullets = true, followAnims = true; string probe = null, roles = null, rolesCache = null, shaderAssets = null, saBlocks = null; bool withOptional = false; bool modelNames = false; bool vehicleDiy = false, withWraps = false; bool charAcc = false; string mapRoot = null; string mapLevels = null; bool noAssets = false; string mapIndex = null; string mapSweep = null; int mapTiles = int.MinValue; string placeName = null; string mapBox = null, mapCenter = null, mapGrids = null, mapDataLayers = null, chunkName = null; double mapRadius = 0, farRing = 0, maxCellSize = 100800; bool allDataLayers = false, startState = false, mapLocations = false, progressLines = false; string listLevels = null; string mapFoliage = null, mapLods = null, cellStats = null; int mapMaxTexture = 0; double landscapeRing = 0, regionTerrain = 0; bool regionTerrainOnly = false; bool mapEstimate = false, mapMarks = false, noAnimated = false, noPlaceholders = false, mapEntities = false; double maxMemoryGb = WuwaExtract.MemoryGuard.DefaultLimitGb; bool rebuildNotifies = false, withSequences = true; string notifiesTarget = null; int notifyThreads = 0; string thumbGroups = null; bool thumbAll = false, thumbIcons = false; int thumbLimit = 0; string thumbOnly = null; bool faceAnims = false; string exportPackages = null; string mapEffects = null; string mapMedia = null; string onlyTypes = null; string textureJson = null; bool dryRun = false; int tableAges = WuwaExtract.Niagara.AgeEval.TableAges; double passTime = 0.0; var findTexture = new List<string>(); bool materialUsage = false; string mapDataDir = null, onlyWorld = null; string bakedTextures = null; string textureFacts = null; bool staleExports = false, staleApply = false, keysFromStudio = false;
string lutVerify = null, lutVerifyLayers = null; bool lutSelftest = false;
string meshSurvey = null, selfTest = null, uiSurvey = null, uiPreview = null, iconCheck = null;
string sceneCatalog = null, scenePrevious = null, contactSheet = null, sceneExport = null; bool sceneCompanions = false; float sheetYaw = 90, sheetPitch = 8;
var niagaraJson = new List<string>(); var fieldRoots = new List<string>(); var notifiesJson = new List<string>(); bool downloadOodle = false; int maxDepth = 16, maxPackages = 5000;
for (int i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--config": cfgPath = args[++i]; break;
        case "--out": outDir = args[++i]; break;
        case "--anim": case "--group": case "--montage": case "--bp": mode = args[i].Substring(2); roots.Add(args[++i]); break;
        case "--oodle": oodle = args[++i]; break;
        case "--download-oodle": downloadOodle = true; break;
        case "--verbose": verbose = true; break;
        case "--with-body": withBody = true; break;
        case "--no-niagara-transforms": niagaraTransforms = false; break;
        case "--keep-niagara-transforms": keepTransforms = true; break;
        case "--niagara-json": niagaraJson.Add(args[++i]); break;
        case "--fields": fieldRoots.Add(args[++i]); break;
        case "--notifies-json": notifiesJson.Add(args[++i]); break;
        case "--cues": cuePrefixes.Add(args[++i]); break;
        case "--cue-folder": cueFolders.Add(args[++i]); break;
        case "--group-folder": groupFolders.Add(args[++i]); break;
        case "--weapon": weaponNames.Add(args[++i]); break;
        case "--weapon-meshes": weaponMeshes = true; break;
        case "--no-auto-cues": noAutoCues = true; break;
        case "--no-bullets": followBullets = false; break;   // animation roots: do not follow the bullets the notifies spawn
        case "--no-follow-anims": followAnims = false; break;   // --bp: do not read the component ABPs' follow maps
        case "--probe": probe = args[++i]; break;
        case "--shader-assets": shaderAssets = args[++i]; break;
        case "--lut-atlas-selftest": lutSelftest = true; break;                       // layout check of the colour-table atlas on a known synthetic array
        case "--lut-atlas-verify": lutVerify = args[++i]; lutVerifyLayers = args[++i]; break;   // <atlas.png> <layer png prefix, e.g. ...\T_Com2_Tre_01A_Lut_Array_LAYER> (files <prefix><k>_max2048.png)
        case "--with-optional": withOptional = true; break;   // --shader-assets: also the list's optional folders
        case "--blocks": saBlocks = args[++i]; break;          // --shader-assets: comma list of character, world, lighting, luts, icons, optional (default: all but optional)
        case "--model-names": modelNames = true; break;
        case "--vehicle-diy": vehicleDiy = true; break;
        case "--mech-diy": mechDiy = true; break;   // WW_MechDIY.json + its icons and the mech's parts (Core\MechDiy.cs)
        case "--with-wraps": withWraps = true; break;
        case "--rebuild-notifies": rebuildNotifies = true; break;   // notifies.json for every .ueanim under --out, read from the paks (Core\NotifiesStore.cs)
        case "--with-sequences": withSequences = true; break;       // --rebuild-notifies: also Sequence/SequenceAnim (cinematics; the default)
        case "--no-sequences": withSequences = false; break;        // --rebuild-notifies: leave the cinematic Sequence clips out
        case "--notifies-root": notifiesTarget = args[++i]; break;   // --rebuild-notifies: write the WW_Notifies.json files under this root instead of --out (testing)
        case "--map": mapRoot = args[++i]; break;                      // WW_Map_<level>.json for a root level and its streaming levels (Core\MapManifest.cs)
        case "--map-index": mapIndex = args[++i]; break;              // WW_MapIndex_<world>.json (Core\MapWorld.cs)
        case "--map-tiles": mapTiles = int.Parse(args[++i]); break;    // WW_MapTiles_<MapId>.json + the tile images (Core\MapTiles.cs)
        case "--map-locations": mapLocations = true; break;
        case "--progress": progressLines = true; break;              // "progress: <phase> <done>/<total>" lines for a panel
        case "--list-levels": listLevels = args[++i]; break;          // the levels of an interior, as JSON on stdout
        case "--foliage": mapFoliage = args[++i]; break;              // all | thin:<N> | near:<radius cm> | none (chunks; default all)
        case "--lods": mapLods = args[++i]; break;                    // 0 (default: LOD0 in <mesh>.uemodel) | all (also <mesh>_LOD<n>.uemodel)
        case "--max-texture": mapMaxTexture = int.Parse(args[++i], System.Globalization.CultureInfo.InvariantCulture); break;   // 0 = as stored; N: <texture>_max<N>.png
        case "--landscape-ring": landscapeRing = double.Parse(args[++i], System.Globalization.CultureInfo.InvariantCulture); break;   // cm: terrain-only cells around the box
        case "--region-terrain": regionTerrain = double.Parse(args[++i], System.Globalization.CultureInfo.InvariantCulture); break;   // metres per pixel
        case "--region-terrain-only": regionTerrainOnly = true; break;   // with --map <world> --region-terrain <m>: every world's region terrain, no chunk
        case "--marks": mapMarks = true; break;
        case "--no-animated": noAnimated = true; break;
        case "--no-placeholders": noPlaceholders = true; break;
        case "--entities": mapEntities = true; break;
        case "--estimate": mapEstimate = true; break;                  // with --map --box: print the estimate from the cell stats, export nothing
        case "--map-cell-stats": cellStats = args[++i]; break;
        case "--material-usage": materialUsage = true; break;          // WW_MaterialUsage.json over every map and location (--map-data <dir> with the map data; --threads N; --only <world substring>)
        case "--map-data": mapDataDir = args[++i]; break;
        case "--update-map-data": updateMapData = true; break;   // only the shared map lists, pictures and weather list: --map-data <dir> --out <export root> (Core\MapDataSync.cs)
        case "--map-baked-textures": bakedTextures = args[++i]; break;
        case "--texture-facts": textureFacts = args[++i]; break;
        case "--stale-exports": staleExports = true; break;   // exports from older game versions under --out: listed (dry run), moved with --apply
        case "--apply": staleApply = true; break;
        case "--keys-from-studio": case "--keys-from-fmodel": keysFromStudio = true; break;   // the game folder and keys from the Studio's settings (the second is the option's earlier name)
        case "--only-world": onlyWorld = args[++i]; break;        // world: WW_MapCellStats_<world>.json   // WW_MapLocations.json: every map and small location
        case "--map-sweep": mapSweep = args[++i]; break;              // count animated / ticking actor classes over every cell of a world (writes to --out <file>)
        case "--box": mapBox = args[++i]; break;                      // --map <world>: minX,minY,maxX,maxY (cm)
        case "--center": mapCenter = args[++i]; break;                // --map <world>: x,y (cm) with --radius
        case "--radius": mapRadius = double.Parse(args[++i], System.Globalization.CultureInfo.InvariantCulture); break;
        case "--grids": mapGrids = args[++i]; break;                  // StaticMesh,StaticMeshHLOD,CustomSuperFar,Foliage,Landscape,Env,Volume,GlobalWater (default) or grid names
        case "--max-cell-size": maxCellSize = double.Parse(args[++i], System.Globalization.CultureInfo.InvariantCulture); break;
        case "--list-new-files": newFilesList = args[++i]; break;   // every file this run creates, for --undo-export
        case "--undo-export": undoExport = args[++i]; break;        // with --out: removes the files listed by a stopped run
        case "--far-cards": farCards = true; break;   // also the imposter cards and the far landscape (the add-on does not use them)
        case "--far-ring": farRing = double.Parse(args[++i], System.Globalization.CultureInfo.InvariantCulture); break;
        case "--data-layers": mapDataLayers = args[++i]; break;
        case "--start-state": startState = true; break;          // only the game's start state (cells without a layer or whose layers start Activated)
        case "--max-memory": maxMemoryGb = double.Parse(args[++i], System.Globalization.CultureInfo.InvariantCulture); break;   // GB, map runs
        case "--name": chunkName = args[++i]; break;
        case "--place-name": placeName = args[++i]; break;
        case "--particle-cap": WuwaExtract.Niagara.NiagaraParticles.Cap = Math.Max(1, int.Parse(args[++i], System.Globalization.CultureInfo.InvariantCulture)); break;   // particles listed per emitter in the transforms files (default 64)   // the map panel's name for the section, written to the manifest header
        case "--map-levels": mapLevels = args[++i]; break;            // --map: only these sublevels (comma list of names or paths)
        case "--no-assets": noAssets = true; break;                   // --map: the manifest only
        case "--threads": notifyThreads = int.Parse(args[++i]); break;
        case "--character-accessories": charAcc = true; break;   // WW_CharacterAccessories.json + assets only (also part of --model-names)
        case "--selftest": selfTest = args[++i]; break;   // <out.json> [--previous <last report>]: the "check game update" self-test (Core\SelfTest.cs)
        case "--icon-check": iconCheck = args[++i]; break;   // <dir>: reads every Studio game icon (Core\GameIcons.cs), writes them as PNG + the check
        case "--ui-survey": uiSurvey = args[++i]; break;
        case "--ui-preview": uiPreview = args[++i]; break;   // <list.txt> --out <dir>: listed UI texture packages as small PNG previews + sizes.json (read-only)   // <out.json>: UI picture packages by folder under UI/UIResources (read-only, names only)
        case "--mesh-survey": meshSurvey = args[++i]; break;   // <out.json>: every mesh-named package by folder, outside Character/ and Scene/Assets/ (read-only, names only)
        case "--scene-catalog": sceneCatalog = args[++i]; break;   // <out.json>: the World Asset Picker's mesh catalog (Core\SceneCatalog.cs) + its self-check
        case "--previous": scenePrevious = args[++i]; break;       // --scene-catalog: the last version's catalog file, for added / removed / new tokens
        case "--sheet-angle": { var a = args[++i].Split(','); sheetYaw = float.Parse(a[0], System.Globalization.CultureInfo.InvariantCulture); sheetPitch = float.Parse(a[1], System.Globalization.CultureInfo.InvariantCulture); break; }   // --contact-sheet: <yaw>,<pitch> in degrees (default 90,8: front)
        case "--scene-export": sceneExport = args[++i]; break;   // <list.txt> --out <export root>: the World Asset Picker's export of the listed mesh packages (Core\SceneExport.cs)
        case "--with-companions": sceneCompanions = true; break;   // with --scene-export: also the LOD / shadow / billboard meshes
        case "--contact-sheet": contactSheet = args[++i]; break;   // <list.txt> --out <dir>: flat pictures of the listed mesh packages + index.html with the colour picks
        case "--thumbnails": thumbGroups ??= "characters,monsters,npcs,weapons,character_props,other_props,misc"; break;   // flat asset-library pictures (Core\Thumbnails.cs)
        case "--groups": thumbGroups = args[++i]; break;      // --thumbnails: comma list of characters, monsters, npcs, weapons, character_props, other_props, misc
        case "--all": thumbAll = true; break;                 // --thumbnails: draw again even when unchanged
        case "--changed": thumbAll = false; break;            // --thumbnails: only missing or changed (the default)
        case "--with-icons": thumbIcons = true; break;        // --thumbnails: also entries that have a game icon
        case "--exported": thumbExported = true; break;       // --thumbnails: only models that are in the export
        case "--limit": thumbLimit = int.Parse(args[++i]); break;
        case "--only": thumbOnly = args[++i]; break;   // --thumbnails: only keys containing this text (testing)   // --thumbnails: at most N entries per group (testing)   // WW_VehicleDIY.json + its icons only (also part of --model-names)
        case "--only-types": onlyTypes = args[++i]; break;   // with --export-packages: only these export types and what they reference, as <package>.<type>.json
        case "--map-effects": mapEffects = args[++i]; break;
        case "--map-media": mapMedia = args[++i]; break;   // a map / interior manifest: <manifest>_Media.json (video screens) + <manifest>_Animated.json (Core\MapMedia.cs)   // a map / interior manifest: its effects as <manifest>_Effects.json (Core\MapEffects.cs)
        case "--export-packages": exportPackages = args[++i]; break;   // a list file: package paths or asset names, one per line
        case "--dry-run": dryRun = true; break;
        case "--table-ages": tableAges = int.Parse(args[++i]); break;   // dense age tables: sample count (0 = no <NS>.niagara_tables.json)
        case "--pass-time": passTime = double.Parse(args[++i], System.Globalization.CultureInfo.InvariantCulture); break;   // --niagara-json with a DataAsset: PassTime of its curve parameters
        case "--texture-json": textureJson = args[++i]; break;   // backfill <stem>.json beside texture images (--in <subfolder>)
        case "--find-texture": findTexture.Add(args[++i]); break;
        case "--face-anims": faceAnims = true; break;   // per character: expression / dialogue clip counts (the picker's two options) and the folders no character claims
        case "--roles": roles = i + 1 < args.Length && !args[i + 1].StartsWith("--") ? args[++i] : "en"; break;
        case "--roles-cache": rolesCache = args[++i]; break;
        case "--find-refs": findRefs.Add(args[++i]); break;
        case "--in": findIn.Add(args[++i]); break;
        case "--dump": dumpRaw.Add(args[++i]); break;
        case "--anim-bones": animBones = args[++i]; break;
        case "--bone": boneNames.Add(args[++i]); break;
        case "--max-depth": maxDepth = int.Parse(args[++i]); break;
        case "--max-packages": maxPackages = int.Parse(args[++i]); break;
        default: return Usage("unknown argument " + args[i]);
    }
}
if (undoExport != null)
{
    if (outDir == null) { Console.Error.WriteLine("--undo-export <list> needs --out <export root>"); return 2; }
    var (gone, kept) = WuwaExtract.AtomicFile.Undo(undoExport, outDir, 0);
    Console.WriteLine($"undo: {gone} files removed, {kept} could not be removed");
    return kept == 0 ? 0 : 1;
}
if (newFilesList != null) WuwaExtract.AtomicFile.ListNewFiles(newFilesList);
if (niagaraJson.Count > 0) return NiagaraOffline(niagaraJson, outDir, fieldRoots, tableAges, passTime);
if (notifiesJson.Count > 0) return NotifiesOffline(notifiesJson, outDir);
if (mode == null && weaponNames.Count > 0 && cuePrefixes.Count == 0 && cueFolders.Count == 0) { mode = "weapon"; roots.AddRange(weaponNames); }
else if (mode == null && groupFolders.Count > 0 && cuePrefixes.Count == 0 && cueFolders.Count == 0 && weaponNames.Count == 0) mode = "groupfolder";
else if (mode == null && (cuePrefixes.Count > 0 || cueFolders.Count > 0 || weaponNames.Count > 0)) mode = "cues";
if (lutSelftest || lutVerify != null)
{
    int bad = 0; void Fail(string m) { bad++; Console.Error.WriteLine("FAIL: " + m); }
    if (lutSelftest)
    {
        foreach (int n in new[] { 95, 57, 6, 1 })
        {
            var layers = new List<byte[]>();
            for (int k = 0; k < n; k++)
            {
                var l = new byte[8 * 6 * 4];
                for (int y = 0; y < 6; y++) for (int x = 0; x < 8; x++) { int o = (y * 8 + x) * 4; l[o] = (byte)k; l[o + 1] = (byte)y; l[o + 2] = (byte)x; l[o + 3] = 255; }
                layers.Add(l);
            }
            var (px, W, H, cols, rows, why) = WuwaExtract.ShaderAssets.LutAtlasPixels(8, 6, layers);
            if (why != null) { Fail($"{n} layers: {why}"); continue; }
            int expC = (int)Math.Ceiling(Math.Sqrt(n)), expR = (n + expC - 1) / expC;
            if (cols != expC || rows != expR || W != 8 * expC || H != 8 * expR) Fail($"{n} layers: size {W}x{H} cols {cols} rows {rows}");
            if (n == 95 && (W != 80 || H != 80)) Fail("95 layers must be 80x80");
            if (n == 57 && (W != 64 || H != 64)) Fail("57 layers must be 64x64");
            for (int k = 0; k < expC * expR; k++)
                for (int r = 0; r < 8; r++) for (int x = 0; x < 8; x++)
                {
                    int o = (((k / expC) * 8 + r) * W + (k % expC) * 8 + x) * 4;
                    int sr = Math.Clamp(r - 1, 0, 5);
                    var exp = k < n ? new byte[] { (byte)k, (byte)sr, (byte)x, 255 } : new byte[] { 0, 0, 0, 0 };
                    for (int c = 0; c < 4; c++) if (px[o + c] != exp[c]) { Fail($"{n} layers: layer {k} cell row {r} col {x} ch {c}: {px[o + c]} != {exp[c]}"); goto next; }
                }
            next: Console.WriteLine($"selftest {n} layers: {W}x{H}, {expC}x{expR} cells");
        }
        if (WuwaExtract.ShaderAssets.LutAtlasPixels(8, 5, new List<byte[]> { new byte[160] }).why == null) Fail("layer height 5 must be refused");
    }
    if (lutVerify != null)
    {
        var (aw, ah, a) = WuwaExtract.Png.ReadRgba8(lutVerify);
        int nFound = 0; for (; File.Exists($"{lutVerifyLayers}{nFound}_max2048.png"); nFound++) { }
        int cols = (int)Math.Ceiling(Math.Sqrt(nFound)), rows = (nFound + cols - 1) / cols;
        if (aw != 8 * cols || ah != 8 * rows) Fail($"atlas is {aw}x{ah}, expected {8 * cols}x{8 * rows} for {nFound} layers");
        else for (int k = 0; k < cols * rows; k++)
        {
            byte[] lay = null;
            if (k < nFound) { var (lw, lh, d) = WuwaExtract.Png.ReadRgba8($"{lutVerifyLayers}{k}_max2048.png"); if (lw != 8 || lh != 6) { Fail($"layer {k} is {lw}x{lh}"); continue; } lay = d; }
            for (int r = 0; r < 8; r++) for (int x = 0; x < 8; x++)
            {
                int o = (((k / cols) * 8 + r) * aw + (k % cols) * 8 + x) * 4, so = (Math.Clamp(r - 1, 0, 5) * 8 + x) * 4;
                for (int c = 0; c < 4; c++) { byte e = lay == null ? (byte)0 : lay[so + c]; if (a[o + c] != e) { Fail($"layer {k} row {r} col {x} ch {c}: {a[o + c]} != {e}"); goto done; } }
            }
        }
        done: Console.WriteLine($"verify {Path.GetFileName(lutVerify)}: {nFound} layers, {aw}x{ah}");
    }
    Console.WriteLine(bad == 0 ? "OK" : $"{bad} FAILED");
    return bad == 0 ? 0 : 1;
}
if (selfTest == null && meshSurvey == null && uiSurvey == null && uiPreview == null && iconCheck == null && sceneCatalog == null && contactSheet == null && sceneExport == null && probe == null && roles == null && !faceAnims && shaderAssets == null && !modelNames && !vehicleDiy && !mechDiy && !charAcc && !rebuildNotifies && mapRoot == null && !materialUsage && bakedTextures == null && textureFacts == null && !staleExports && !updateMapData && mapIndex == null && mapSweep == null && mapTiles == int.MinValue && !mapLocations && cellStats == null && listLevels == null && thumbGroups == null && Environment.GetEnvironmentVariable("WUWA_HEAD_TEST") == null && exportPackages == null && mapEffects == null && mapMedia == null && textureJson == null && findTexture.Count == 0 && findRefs.Count == 0 && dumpRaw.Count == 0 && animBones == null && (outDir == null || mode == null)) return Usage("--out and one of --anim/--group/--montage/--bp/--cues are required");
// --bp without --cues / --cue-folder: the role ids are looked up from the game's tables (Cues.RoleIdsForBlueprint)
bool explicitCues = cuePrefixes.Count > 0 || cueFolders.Count > 0 || weaponNames.Count > 0;
bool autoCues = mode == "bp" && !explicitCues && !noAutoCues;

// config: file (paks, mainKey, dynamic[{guid,key}], optional oodle) with env overrides
// "--config -": the config as JSON on stdin (a host process passes it without writing a file)
var cfg = cfgPath == "-" ? JObject.Parse(Console.In.ReadToEnd()) : cfgPath != null ? JObject.Parse(File.ReadAllText(cfgPath)) : new JObject();
if (keysFromStudio)
{   // the Studio's settings (%APPDATA%\ResonanceToolkitStudio\Studio.json, or the folder RESONANCE_STUDIO_DATA names): the game folder and
    // the last keys, as the map page passes them; read in memory, never printed or written
    string own = Environment.GetEnvironmentVariable("RESONANCE_STUDIO_DATA");
    string file = Path.Combine(string.IsNullOrEmpty(own) ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ResonanceToolkitStudio") : own, "Studio.json");
    JObject settings = null;
    try { if (File.Exists(file)) settings = JObject.Parse(File.ReadAllText(file)); }
    catch (Exception e) when (e is IOException or UnauthorizedAccessException or Newtonsoft.Json.JsonException) { }
    string gd = (string)settings?["GameFolder"];
    if (string.IsNullOrEmpty(gd) || string.IsNullOrEmpty((string)settings["Keys"]?["Main"])) return Usage("--keys-from-studio: no game folder with keys in the Studio's settings; start the Studio once");
    string pk = Directory.Exists(Path.Combine(gd, "Content", "Paks")) ? Path.Combine(gd, "Content", "Paks") : gd;
    cfg["paks"] = pk;
    cfg["mainKey"] = settings["Keys"]["Main"];
    cfg["dynamic"] = new JArray((settings["Keys"]["Dynamic"] as JArray ?? new JArray()).OfType<JObject>().Select(k => new JObject { ["guid"] = k["Guid"], ["key"] = k["Key"] }));
}
// "paks": one directory, or an array / ';'-separated list (WuWa keeps HD textures in Client\Content\HD next to Client\Content\Paks)
var pakDirs = (Environment.GetEnvironmentVariable("WUWA_PAKS")?.Split(';', StringSplitOptions.RemoveEmptyEntries)
    ?? (cfg["paks"] is JArray pa ? pa.Select(x => (string)x).ToArray() : cfg["paks"] != null ? new[] { (string)cfg["paks"] } : Array.Empty<string>())).ToArray();
string paks = pakDirs.FirstOrDefault();
// add the sibling HD / UHD folder (the game's texture quality option) when the config lists only Paks (most character/prop textures
// live only there)
foreach (string quality in new[] { "HD", "UHD" })
    if (paks != null && Directory.Exists(Path.Combine(paks, "..", quality)) &&
        !pakDirs.Any(d => Path.GetFileName(Path.TrimEndingDirectorySeparator(d)).Equals(quality, StringComparison.OrdinalIgnoreCase)))
        pakDirs = pakDirs.Append(Path.GetFullPath(Path.Combine(paks, "..", quality))).ToArray();
// and the option packs the launcher downloads into Client\Saved\Resources\<version>\<pack> (maps, languages: 46 GB in 3.8,
// one folder per pack)
if (paks != null && Directory.Exists(Path.Combine(paks, "..", "..", "Saved", "Resources")) &&
    !pakDirs.Any(d => d.Contains(Path.Combine("Saved", "Resources"), StringComparison.OrdinalIgnoreCase)))
    pakDirs = pakDirs.Append(Path.GetFullPath(Path.Combine(paks, "..", "..", "Saved", "Resources"))).ToArray();
string mainKey = Environment.GetEnvironmentVariable("WUWA_AES_KEY") ?? (string)cfg["mainKey"];
oodle ??= Environment.GetEnvironmentVariable("WUWA_OODLE") ?? (string)cfg["oodle"];
if (string.IsNullOrEmpty(paks) || string.IsNullOrEmpty(mainKey)) return Usage("need paks and mainKey (config file or WUWA_PAKS / WUWA_AES_KEY)");

if (verbose) Serilog.Log.Logger = new Serilog.LoggerConfiguration().MinimumLevel.Warning().WriteTo.Sink(new ConsoleSink()).CreateLogger();

// Oodle: explicit path > next to the exe > cwd > with the Studio's keys its Libraries folder > (only with --download-oodle) download next to the exe
string exeDir = AppContext.BaseDirectory;
var cand = new[] { oodle, Path.Combine(exeDir, OodleHelper.OODLE_NAME_CURRENT), Path.Combine(Directory.GetCurrentDirectory(), OodleHelper.OODLE_NAME_CURRENT) };
if (keysFromStudio)
{
    string own = Environment.GetEnvironmentVariable("RESONANCE_STUDIO_DATA");
    string libraries = Path.Combine(string.IsNullOrEmpty(own) ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ResonanceToolkitStudio") : own, "Libraries");
    cand = cand.Append(Path.Combine(libraries, OodleHelper.OODLE_NAME_CURRENT)).Append(Path.Combine(libraries, OodleHelper.OODLE_NAME_OLD)).ToArray();
}
string found = cand.FirstOrDefault(c => !string.IsNullOrEmpty(c) && File.Exists(c));
if (found != null) OodleHelper.Initialize(Path.GetFullPath(found));
else if (downloadOodle) OodleHelper.Initialize(Path.Combine(exeDir, OodleHelper.OODLE_NAME_CURRENT));
else { Console.Error.WriteLine("Oodle DLL not found. Pass --oodle <path>, put oodle-data-shared.dll next to wuwa_extract.exe, or allow a one-time download with --download-oodle."); return 2; }

// Detex (BCn texture decode) is embedded in CUE4Parse-Conversion: unpack next to the exe, no download
string detex = Path.Combine(exeDir, "Detex.dll");
CUE4Parse_Conversion.Textures.BC.DetexHelper.LoadDll(detex);
CUE4Parse_Conversion.Textures.BC.DetexHelper.Initialize(detex);

if (!System.Runtime.InteropServices.NativeLibrary.TryLoad("CUE4Parse-Natives", typeof(ChainExtractor).Assembly, null, out _))
    Console.Error.WriteLine("warning: CUE4Parse-Natives.dll not found next to the exe: AnimSequence track data (ACL) cannot be decoded, animations will be reported as errors.");

var sw = System.Diagnostics.Stopwatch.StartNew();
var provider = new DefaultFileProvider(new DirectoryInfo(paks), pakDirs.Skip(1).Select(d => new DirectoryInfo(d)).ToArray(), SearchOption.AllDirectories, new VersionContainer(EGame.GAME_WutheringWaves), StringComparer.OrdinalIgnoreCase);
provider.Initialize();
provider.SubmitKey(new FGuid(), new FAesKey(mainKey));
int dyn = 0;
if (cfg["dynamic"] is JArray da) foreach (var d in da) { try { provider.SubmitKey(new FGuid((string)d["guid"]), new FAesKey((string)d["key"])); dyn++; } catch { } }
if (Environment.GetEnvironmentVariable("WUWA_READ_SCRIPT") != null) provider.ReadScriptData = true;   // testing: blueprint bytecode in the package JSON
int vp = provider.LoadVirtualPaths(); // plugin mount points (/ACLPlugin/...) needed to resolve the animation codec
Console.WriteLine($"opened paks: {provider.Files.Count} files, {dyn} dynamic keys, {vp} virtual paths, {sw.ElapsedMilliseconds} ms");
{   // archives still encrypted (no key for their GUID): their packages are invisible to every command
    var locked = provider.UnloadedVfs.ToList();
    if (locked.Count > 0)
    {
        Console.WriteLine($"warning: {locked.Count} archive(s) not mounted, no AES key for them (newer dynamic keys needed in the config)");
        if (Environment.GetEnvironmentVariable("WUWA_DEBUG") != null)
            foreach (var v in locked) Console.WriteLine($"  locked: {v.Name} key guid {v.EncryptionKeyGuid}");
    }
}

if (animBones != null)
{   // debug: local (parent-space) and component-space transforms of chosen bones at the first, middle and last key of an
    // AnimSequence (decoded with CUE4Parse; needs CUE4Parse-Natives for ACL). Quaternions x y z w, positions cm.
    var seqObj = provider.LoadPackageObject<CUE4Parse.UE4.Assets.Exports.Animation.UAnimSequence>(animBones.Trim('/') + "." + animBones.Substring(animBones.LastIndexOf('/') + 1));
    var set = CUE4Parse_Conversion.Animations.AnimConverter.ConvertAnims(seqObj);
    var seq = set.Sequences[0];
    var rs = set.Skeleton.ReferenceSkeleton;
    int nb = rs.FinalRefBoneInfo.Length;
    Console.WriteLine($"{seq.Name}: {seq.NumFrames} frames at {seq.FramesPerSecond} fps, {nb} bones");
    var wanted = boneNames.Count == 1 && boneNames[0] == "*" ? rs.FinalRefBoneInfo.Take(8).Select(x => x.Name.Text).ToList() : boneNames.Count > 0 ? boneNames : new List<string> { rs.FinalRefBoneInfo[0].Name.Text };
    foreach (int frame in new[] { 0, seq.NumFrames / 2, Math.Max(0, seq.NumFrames - 1) })
    {
        var loc = new CUE4Parse.UE4.Objects.Core.Math.FTransform[nb];
        for (int b = 0; b < nb; b++)
        {
            var t = rs.FinalRefBonePose[b];
            var q = t.Rotation; var v = t.Translation;
            var tr = b < seq.Tracks.Count ? seq.Tracks[b] : null;
            var sc3 = CUE4Parse.UE4.Objects.Core.Math.FVector.OneVector; if (tr != null) { tr.GetBoneTransform(frame, seq.NumFrames, ref q, ref v, ref sc3); }
            loc[b] = new CUE4Parse.UE4.Objects.Core.Math.FTransform(q, v, CUE4Parse.UE4.Objects.Core.Math.FVector.OneVector);
        }
        var comp = new CUE4Parse.UE4.Objects.Core.Math.FTransform[nb];
        for (int b = 0; b < nb; b++) { int pi = rs.FinalRefBoneInfo[b].ParentIndex; comp[b] = pi < 0 ? loc[b] : loc[b] * comp[pi]; }
        foreach (var name in wanted)
        {
            int b = Array.FindIndex(rs.FinalRefBoneInfo, x => x.Name.Text.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (b < 0) { Console.WriteLine($"  bone {name} not in the skeleton"); continue; }
            var l = loc[b]; var c = comp[b];
            Console.WriteLine($"  frame {frame} {name} (parent {(rs.FinalRefBoneInfo[b].ParentIndex >= 0 ? rs.FinalRefBoneInfo[rs.FinalRefBoneInfo[b].ParentIndex].Name.Text : "-")}): local q ({l.Rotation.X:F4}, {l.Rotation.Y:F4}, {l.Rotation.Z:F4}, {l.Rotation.W:F4}) p ({l.Translation.X:F2}, {l.Translation.Y:F2}, {l.Translation.Z:F2}) | component q ({c.Rotation.X:F4}, {c.Rotation.Y:F4}, {c.Rotation.Z:F4}, {c.Rotation.W:F4}) p ({c.Translation.X:F2}, {c.Translation.Y:F2}, {c.Translation.Z:F2})");
        }
    }
    return 0;
}
if (dumpRaw.Count > 0)
{   // raw files (game scripts .js, .db, .uasset ...) whose path starts with a prefix, written as-is under --out (default: current dir)
    string root = Path.GetFullPath(outDir ?? ".");
    int nDump = 0;
    foreach (var k in provider.Files.Keys.Where(k => dumpRaw.Any(px => k.StartsWith(px.Trim('/'), StringComparison.OrdinalIgnoreCase))))
    {
        try
        {
            var target = Path.Combine(root, k.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(target));
            File.WriteAllBytes(target, provider.SaveAsset(k));
            nDump++;
        }
        catch (Exception e) { Console.Error.WriteLine($"FAILED {k}: {e.Message}"); }
    }
    Console.WriteLine($"dump: {nDump} files -> {root}");
    return 0;
}
if (findRefs.Count > 0)
{   // reverse references: packages (under --in prefixes, default Client/Content/Aki/) whose bytes name one of the given
    // package names (a uasset lists every package it imports in its name table). Read-only, writes nothing.
    var prefixes = findIn.Count > 0 ? findIn.Select(x => x.Trim('/')).ToList() : new List<string> { "Client/Content/Aki" };
    var needles = findRefs.SelectMany(n => new[] { System.Text.Encoding.ASCII.GetBytes(n), System.Text.Encoding.Unicode.GetBytes(n) }).ToList();
    var files = provider.Files.Keys.Where(k => (k.EndsWith(".uasset", StringComparison.OrdinalIgnoreCase) || k.EndsWith(".umap", StringComparison.OrdinalIgnoreCase)) && prefixes.Any(px => k.StartsWith(px, StringComparison.OrdinalIgnoreCase))).ToList();
    Console.WriteLine($"find-refs {string.Join(", ", findRefs)} in {files.Count} packages under {string.Join(", ", prefixes)} ...");
    int hits = 0, scanned = 0;
    foreach (var f in files)
    {
        byte[] b;
        try { b = provider.SaveAsset(f); } catch { continue; }
        scanned++;
        if (needles.Any(nd => IndexOf(b, nd) >= 0) && !findRefs.Any(n => Path.GetFileNameWithoutExtension(f).Equals(n, StringComparison.OrdinalIgnoreCase)))
        { Console.WriteLine("REF " + f.Substring(0, f.LastIndexOf('.'))); hits++; }
    }
    Console.WriteLine($"find-refs: {hits} referencing packages ({scanned} scanned)");
    return 0;
}
if (findTexture.Count > 0)
{   // game textures with the pixels of a reference image (a PNG): the mip of the image's size of every Texture2D
    // under --in (default Effect/Texture), mean |difference| over RGBA (0-255); the 5 closest per image
    var prefixes = findIn.Count > 0 ? findIn.Select(x => x.Trim('/')).ToList() : new List<string> { "Client/Content/Aki/Effect/Texture" };
    var caps = findTexture.Select(f => (f, img: Png.ReadRgba8(f))).ToList();
    var best = caps.ToDictionary(c => c.f, c => new List<(double d, double dRgb, string pkg, int w, int h)>());
    var keys = provider.Files.Keys.Where(k => k.EndsWith(".uasset", StringComparison.OrdinalIgnoreCase) && prefixes.Any(px => k.StartsWith(px, StringComparison.OrdinalIgnoreCase))).ToList();
    Console.WriteLine($"find-texture: {keys.Count} packages under {string.Join(", ", prefixes)}");
    int n = 0;
    foreach (var k in keys)
    {
        string pkg = k.Substring(0, k.Length - ".uasset".Length);
        if (++n % 2000 == 0) Console.WriteLine($"  .. {n}");
        try
        {
            if (provider.LoadPackage(pkg).GetExports().FirstOrDefault(e => e is CUE4Parse.UE4.Assets.Exports.Texture.UTexture2D) is not CUE4Parse.UE4.Assets.Exports.Texture.UTexture2D tex) continue;
            foreach (var (f, img) in caps)
            {
                if (tex.PlatformData?.Mips == null || !tex.PlatformData.Mips.Any(m => m.SizeX == img.w && m.SizeY == img.h)) continue;
                var ct = CUE4Parse_Conversion.Textures.TextureDecoder.Decode(tex, Math.Max(img.w, img.h));
                if (ct == null) continue;
                using var bmp = CUE4Parse_Conversion.Textures.TextureEncoder.ToSkBitmap(ct);
                if (bmp.Width != img.w || bmp.Height != img.h) continue;
                double sum = 0, sumRgb = 0;
                for (int y = 0; y < img.h; y++)
                    for (int x = 0; x < img.w; x++)
                    {
                        var c = bmp.GetPixel(x, y);
                        int o = (y * img.w + x) * 4;
                        double dr = Math.Abs(c.Red - img.rgba[o]), dg = Math.Abs(c.Green - img.rgba[o + 1]), db = Math.Abs(c.Blue - img.rgba[o + 2]), dAlpha = Math.Abs(c.Alpha - img.rgba[o + 3]);
                        sum += dr + dg + db + dAlpha; sumRgb += dr + dg + db;
                    }
                double px = img.w * img.h;
                best[f].Add((sum / (4 * px), sumRgb / (3 * px), pkg, tex.PlatformData.SizeX, tex.PlatformData.SizeY));
            }
        }
        catch (Exception) { }
    }
    foreach (var (f, list) in best)
    {
        Console.WriteLine($"{Path.GetFileName(f)}:");
        foreach (var b in list.OrderBy(b => b.d).Take(5)) Console.WriteLine($"  {b.d,8:F3} rgba  {b.dRgb,8:F3} rgb  {b.pkg}  ({b.w} x {b.h})");
    }
    return 0;
}
if (textureJson != null)
{   // the texture JSONs an older export lacks (Core\TextureJsons.cs): <stem>.json beside every texture image, no image decoded
    var tj = TextureJsons.Backfill(provider, textureJson, findIn.FirstOrDefault(), Console.WriteLine, default, dryRun);
    return tj.Unresolved.Count > 0 ? 1 : 0;
}
if (mapEffects != null)
{   // the effects of an exported map or interior: DataAsset, system, meshes, materials, textures + <manifest>_Effects.json; the manifest stays as it is
    if (outDir == null) return Usage("--map-effects needs --out <export root>");
    using var guard = new MemoryGuard(maxMemoryGb);
    var me = MapEffects.Run(provider, Path.GetFullPath(outDir), Path.GetFullPath(mapEffects), Console.WriteLine);
    foreach (var n in me.Missing) Console.WriteLine("missing: " + n);
    foreach (var e in me.Errors) Console.WriteLine("error: " + e);
    Console.WriteLine($"map effects: {me.Effects} effects, {me.WithMeshRenderer} with a mesh renderer, {me.Unresolved} unresolved -> {me.SidecarPath}");
    return me.Errors.Count > 0 ? 1 : 0;
}
if (mapMedia != null)
{   // video screens and animated things of an exported map or interior, as two sidecars; the manifest stays as it is
    if (outDir == null) return Usage("--map-media needs --out <export root>");
    using var guard = new MemoryGuard(maxMemoryGb);
    var mm = MapMedia.Run(provider, Path.GetFullPath(outDir), Path.GetFullPath(mapMedia), Console.WriteLine);
    foreach (var e in mm.Errors) Console.WriteLine("error: " + e);
    return mm.Errors.Count > 0 ? 1 : 0;
}
if (exportPackages != null)
{   // package JSONs (properties format) of a list, each with its material Parent chain
    if (outDir == null) return Usage("--export-packages needs --out <export root>");
    if (onlyTypes != null)
    {
        var sr = PackageExport.RunSlim(provider, Path.GetFullPath(outDir), File.ReadAllLines(exportPackages), onlyTypes.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), Console.WriteLine, paks != null ? ShaderAssets.GameVersion(paks) : null);
        foreach (var n in sr.NotFound) Console.WriteLine("not found: " + n);
        foreach (var e in sr.Errors) Console.WriteLine("error: " + e);
        return sr.Errors.Count > 0 ? 1 : 0;
    }
    var pr = PackageExport.Run(provider, Path.GetFullPath(outDir), File.ReadAllLines(exportPackages), Console.WriteLine, paks != null ? ShaderAssets.GameVersion(paks) : null, maxTexture: mapMaxTexture);   // --max-texture: textures as <texture>_max<N>.png + sidecar
    foreach (var n in pr.NotFound) Console.WriteLine("not found: " + n);
    foreach (var e in pr.Errors) Console.WriteLine("error: " + e);
    return pr.Errors.Count > 0 ? 1 : 0;
}
if (Environment.GetEnvironmentVariable("WUWA_HEAD_TEST") is { } headTest && outDir != null)
{   // testing: head-shot variants of one model (Thumbnails.HeadVariants)
    float[] F(string env, string def) => (Environment.GetEnvironmentVariable(env) ?? def).Split(',').Select(x => float.Parse(x, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
    var hv = Thumbnails.HeadVariants(provider, headTest, outDir, F("WUWA_HEAD_ZOOMS", "0.6,0.8,1.0,1.2"), F("WUWA_HEAD_LIFTS", "0.15"), F("WUWA_HEAD_YAWS", "0,30"), F("WUWA_HEAD_PITCH", "3")[0]);
    Console.WriteLine($"{hv.Count} head shots -> {outDir}");
    return 0;
}
if (sceneExport != null)
{   // the picker's export from the command line (checks)
    if (outDir == null) return Usage("--scene-export needs --out <export root>");
    var pk = File.ReadAllLines(sceneExport).Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith('#')).Select(l => l.EndsWith(".uasset") ? l[..^7] : l).ToList();
    var se = SceneExport.Run(provider, Path.GetFullPath(outDir), SceneCatalog.Build(pk), new SceneExport.Options(sceneCompanions), Console.WriteLine,
                             progress: (d, t, n) => { if (d % 10 == 0) Console.WriteLine($"  {d}/{t} {n}"); });
    Console.WriteLine($"scene export: {se.Meshes} meshes, {se.Packages} packages written, {se.AlreadyPresent} already present, {se.Missing} missing, {se.Errors} errors, " +
                      $"{se.Pictures} pictures ({se.PicturesFailed} failed), {se.Seconds:F1} s -> {se.Index}");
    return se.Errors > 0 ? 1 : 0;
}
if (selfTest != null)
{   // what the fork depends on, counted and compared with the last report
    var stw = System.Diagnostics.Stopwatch.StartNew();
    JObject prevReport = scenePrevious != null && File.Exists(scenePrevious) ? JObject.Parse(File.ReadAllText(scenePrevious)) : null;
    var st = SelfTest.Run(provider, prevReport, m => Console.WriteLine(m));
    Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(selfTest))!);
    File.WriteAllText(selfTest, st.Report.ToString(Formatting.Indented));
    Console.WriteLine($"self-test: {st.Errors.Count} error(s), {st.Warnings.Count} warning(s), {st.Notes.Count} note(s) in {stw.Elapsed.TotalSeconds:F0} s -> {selfTest}");
    foreach (var x in st.Errors) Console.WriteLine("  ERROR " + x);
    foreach (var x in st.Warnings) Console.WriteLine("  warning " + x);
    foreach (var x in st.Notes) Console.WriteLine("  note " + x);
    return st.Errors.Count > 0 ? 1 : 0;
}

if (iconCheck != null)
{   // the Studio window's game icons, read like the window reads them
    Directory.CreateDirectory(iconCheck);
    int got = 0;
    foreach (var id in GameIcons.Slots.Keys)
    {
        var pic = GameIcons.Read(provider, id, 128, m => Console.WriteLine("  " + m));
        if (pic == null) { Console.WriteLine($"  {id}: not read"); continue; }
        got++;
        Png.Write8(Path.Combine(iconCheck, id + ".png"), pic.Width, pic.Height, 4, pic.Rgba);
    }
    var (ok, problems) = GameIcons.Check(provider);
    foreach (var pr in problems) Console.WriteLine("  " + pr);
    Console.WriteLine($"icon check: {got}/{GameIcons.Slots.Count} read, first sources ok {ok} -> {iconCheck}");
    return problems.Count > 0 ? 1 : 0;
}

if (uiPreview != null)
{   // previews of listed UI pictures (one package per line, /Game/... or Aki/UI/...), 512 px at most, for picking backdrops
    Directory.CreateDirectory(outDir);
    var sizes = new JArray();
    foreach (var line in File.ReadAllLines(uiPreview).Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith("#")))
    {
        string pkg = line.StartsWith("/Game/") ? line : "/Game/" + line.TrimStart('/').Replace("Client/Content/", "");
        string name = pkg[(pkg.LastIndexOf('/') + 1)..];
        try
        {
            var full = GameIcons.ReadTexture(provider, pkg, 8192);
            if (full == null) { Console.WriteLine($"  {name}: not a picture"); continue; }
            var pic = GameIcons.ReadTexture(provider, pkg, 512);
            Png.Write8(Path.Combine(outDir, name + ".png"), pic.Width, pic.Height, 4, pic.Rgba);
            sizes.Add(new JObject { ["package"] = pkg, ["width"] = full.Width, ["height"] = full.Height });
        }
        catch (Exception e) { Console.WriteLine($"  {name}: {e.Message.Split('\n')[0]}"); }
    }
    File.WriteAllText(Path.Combine(outDir, "sizes.json"), sizes.ToString());
    Console.WriteLine($"ui preview: {sizes.Count} pictures -> {outDir}");
    return 0;
}

if (uiSurvey != null)
{   // which UI pictures the game has, by folder (package names only, nothing is loaded)
    const string ui = "Client/Content/Aki/UI/";
    var pkgs = provider.Files.Keys.Where(k => k.EndsWith(".uasset", StringComparison.OrdinalIgnoreCase) && k.StartsWith(ui, StringComparison.OrdinalIgnoreCase))
        .Select(k => k.Substring(ui.Length, k.Length - ui.Length - 7)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    static string FolderOf(string p) { var i = p.LastIndexOf('/'); return i < 0 ? "" : p.Substring(0, i); }
    var groups = new JArray();
    foreach (var g in pkgs.GroupBy(FolderOf, StringComparer.OrdinalIgnoreCase).OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
    {
        var list = g.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
        var step = Math.Max(1, list.Count / 10);
        groups.Add(new JObject
        {
            ["folder"] = g.Key, ["count"] = list.Count,
            ["t_prefix"] = list.Count(p => p.Substring(p.LastIndexOf('/') + 1).StartsWith("T_", StringComparison.OrdinalIgnoreCase)),
            ["samples"] = new JArray(list.Where((_, n) => n % step == 0).Take(10).Select(p => p.Substring(p.LastIndexOf('/') + 1)).ToArray()),
        });
    }
    var res = new JObject { ["game_version"] = ShaderAssets.GameVersionOf(provider), ["packages_under_ui"] = pkgs.Count, ["folders"] = groups.Count, ["groups"] = groups };
    Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(uiSurvey))!);
    File.WriteAllText(uiSurvey, res.ToString(Formatting.Indented));
    File.WriteAllLines(Path.ChangeExtension(uiSurvey, ".names.txt"), pkgs.OrderBy(x => x, StringComparer.OrdinalIgnoreCase));   // every package name, one per line
    Console.WriteLine($"ui survey: {pkgs.Count} packages under UI/ in {groups.Count} folders -> {uiSurvey}");
    return 0;
}

if (meshSurvey != null)
{   // where do meshes live outside the two picker roots (package names only, nothing is loaded)
    const string aki = "Client/Content/Aki/";
    var pkgs = provider.Files.Keys.Where(k => k.EndsWith(".uasset", StringComparison.OrdinalIgnoreCase) && k.StartsWith(aki, StringComparison.OrdinalIgnoreCase))
        .Select(k => k.Substring(aki.Length, k.Length - aki.Length - 7)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    static string LeafOf(string p) => p.Substring(p.LastIndexOf('/') + 1);
    bool MeshLike(string p)
    {
        string leaf = LeafOf(p);
        if (leaf.StartsWith("SM_", StringComparison.OrdinalIgnoreCase) || leaf.StartsWith("SK_", StringComparison.OrdinalIgnoreCase)) return true;
        var dirs = p.Split('/');
        return dirs.Take(dirs.Length - 1).Any(d => d.Equals("Mesh", StringComparison.OrdinalIgnoreCase) || d.Equals("Meshes", StringComparison.OrdinalIgnoreCase) || d.Equals("Model", StringComparison.OrdinalIgnoreCase))
               && !leaf.StartsWith("T_", StringComparison.OrdinalIgnoreCase) && !leaf.StartsWith("M_", StringComparison.OrdinalIgnoreCase) && !leaf.StartsWith("MI_", StringComparison.OrdinalIgnoreCase)
               && !leaf.StartsWith("PA_", StringComparison.OrdinalIgnoreCase) && !leaf.StartsWith("PhysicsAsset", StringComparison.OrdinalIgnoreCase);
    }
    var meshes = pkgs.Where(MeshLike).ToList();
    bool InRoots(string p) => p.StartsWith("Character/", StringComparison.OrdinalIgnoreCase) || p.StartsWith("Scene/Assets/", StringComparison.OrdinalIgnoreCase);
    string Key(string p) { var d = p.Split('/'); return d.Length <= 2 ? d[0] : d.Length <= 3 ? d[0] + "/" + d[1] : d[0] + "/" + d[1] + "/" + d[2]; }
    var outside = meshes.Where(p => !InRoots(p)).ToList();
    var groups = new JArray();
    foreach (var g in outside.GroupBy(Key, StringComparer.OrdinalIgnoreCase).OrderByDescending(g => g.Count()))
    {
        var list = g.ToList();
        var step = Math.Max(1, list.Count / 12);
        groups.Add(new JObject
        {
            ["folder"] = g.Key, ["count"] = list.Count,
            ["sm"] = list.Count(p => LeafOf(p).StartsWith("SM_", StringComparison.OrdinalIgnoreCase)),
            ["sk"] = list.Count(p => LeafOf(p).StartsWith("SK_", StringComparison.OrdinalIgnoreCase)),
            ["samples"] = new JArray(list.Where((_, n) => n % step == 0).Take(12).ToArray()),
        });
    }
    var res = new JObject
    {
        ["game_version"] = ShaderAssets.GameVersionOf(provider),
        ["packages_under_aki"] = pkgs.Count, ["mesh_like"] = meshes.Count,
        ["in_character"] = meshes.Count(p => p.StartsWith("Character/", StringComparison.OrdinalIgnoreCase)),
        ["in_scene_assets"] = meshes.Count(p => p.StartsWith("Scene/Assets/", StringComparison.OrdinalIgnoreCase)),
        ["outside"] = outside.Count,
        ["top_folders_outside"] = new JObject(outside.GroupBy(p => p.Split('/')[0], StringComparer.OrdinalIgnoreCase).OrderByDescending(g => g.Count()).Select(g => new JProperty(g.Key, g.Count()))),
        ["groups"] = groups,
    };
    Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(meshSurvey))!);
    File.WriteAllText(meshSurvey, res.ToString(Formatting.Indented));
    Console.WriteLine($"mesh survey: {meshes.Count} mesh-like packages, {outside.Count} outside Character/ and Scene/Assets/ in {groups.Count} folders -> {meshSurvey}");
    return 0;
}

if (sceneCatalog != null)
{   // the catalog from the package paths, then the self-check
    var scw = System.Diagnostics.Stopwatch.StartNew();
    var entries = SceneCatalog.Build(SceneCatalog.MeshPackages(provider));
    JObject prev = scenePrevious != null && File.Exists(scenePrevious) ? JObject.Parse(File.ReadAllText(scenePrevious)) : null;
    var rep = SceneCatalog.Check(entries, prev);
    Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(sceneCatalog))!);
    File.WriteAllText(sceneCatalog, SceneCatalog.ToJson(entries, ShaderAssets.GameVersionOf(provider)).ToString(Formatting.Indented));
    Console.WriteLine($"scene catalog: {rep.Count} meshes in {scw.Elapsed.TotalSeconds:F1} s -> {sceneCatalog}");
    Console.WriteLine($"  on the name pattern {rep.OnPatternShare:P1}, in Other {rep.OtherShare:P1}");
    foreach (var g in rep.Groups.OrderByDescending(g => g.Value)) Console.WriteLine($"  {g.Key}: {g.Value}");
    if (rep.OtherTokens.Count > 0) Console.WriteLine("  Other tokens: " + string.Join(", ", rep.OtherTokens.Take(40).Select(t => $"{t.Key} {t.Value}")));
    if (prev != null) Console.WriteLine($"  against {scenePrevious}: {rep.Added.Count} added, {rep.Removed.Count} removed, new tokens: {(rep.NewTokens.Count == 0 ? "none" : string.Join(", ", rep.NewTokens))}");
    foreach (var w in rep.Warnings) Console.WriteLine("  WARNING: " + w);
    return rep.Warnings.Count > 0 ? 2 : 0;
}
if (contactSheet != null)
{   // flat pictures of listed meshes with the texture / tint each material's colour came from (checking the colour rules)
    if (outDir == null) return Usage("--contact-sheet needs --out <dir>");
    Directory.CreateDirectory(outDir);
    var lines = File.ReadAllLines(contactSheet).Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith('#')).ToList();
    var html = new System.Text.StringBuilder("<!DOCTYPE html><html><head><meta charset=utf-8><title>Contact sheet</title><style>body{background:#1e1e24;color:#ddd;font:12px sans-serif}h2{margin:18px 0 6px}.t{display:inline-block;width:200px;vertical-align:top;margin:4px;background:#2a2a32;padding:4px}.t img{width:192px;height:192px;background:#3a3a44}.n{font-weight:bold;word-break:break-all}.p{color:#9a9;font-size:10px;word-break:break-all}</style></head><body>");
    string section = null; int done = 0, failed = 0;
    var scw = System.Diagnostics.Stopwatch.StartNew();
    foreach (var line in lines)
    {
        var parts = line.Split('\t');   // <section>\t<package>
        string sec = parts.Length > 1 ? parts[0] : "Meshes", pkg = parts[^1];
        if (sec != section) { html.Append($"<h2>{System.Net.WebUtility.HtmlEncode(sec)}</h2>"); section = sec; }
        string name = pkg[(pkg.LastIndexOf('/') + 1)..], file = $"{done + failed:D4}_{name}.png", info;
        try
        {
            var exports = provider.LoadPackage(pkg + ".uasset").GetExports().ToList();
            if (MechDiy.IsMech(pkg))
            {   // the mech and its parts, put together as the character picker shows them
                var whole = Thumbnails.RenderPortrait(provider, MechDiy.Whole(provider, pkg) != null ? "blueprint" : "single", pkg, false, 512, 2) ?? throw new InvalidOperationException("nothing drawn");
                File.WriteAllBytes(Path.Combine(outDir, file), Png.Encode8(512, 512, 4, whole));
                var view = Thumbnails.BuildViewMech(provider, pkg);
                html.Append($"<div class=t><img src=\"{file}\"><div class=n>{System.Net.WebUtility.HtmlEncode(name)}</div></div>");
                Console.WriteLine($"  {name}: {view?.Parts.Count ?? 0} parts, {view?.Triangles ?? 0} triangles in the model view");
                done++;
                continue;
            }
            var mesh = exports.FirstOrDefault(o => o is CUE4Parse.UE4.Assets.Exports.StaticMesh.UStaticMesh or CUE4Parse.UE4.Assets.Exports.SkeletalMesh.USkeletalMesh);
            if (mesh == null) throw new InvalidOperationException("no mesh in the package");
            var rgba = Thumbnails.RenderMeshFlat(mesh, 192, 2, sheetYaw, sheetPitch, out var picks, 256, CUE4Parse_Conversion.Options.EMeshQuality.Highest);
            if (rgba == null) throw new InvalidOperationException("nothing drawn");
            File.WriteAllBytes(Path.Combine(outDir, file), Png.Encode8(192, 192, 4, rgba));
            info = string.Join("<br>", picks.Select(System.Net.WebUtility.HtmlEncode));
            done++;
        }
        catch (Exception e) { info = "FAILED: " + System.Net.WebUtility.HtmlEncode(e.Message); file = null; failed++; }
        html.Append($"<div class=t>{(file != null ? $"<img src=\"{file}\">" : "<div style=\"width:192px;height:192px\"></div>")}<div class=n>{System.Net.WebUtility.HtmlEncode(name)}</div><div class=p>{info}</div></div>");
        if ((done + failed) % 25 == 0) Console.WriteLine($"  {done + failed} / {lines.Count}");
    }
    html.Append("</body></html>");
    File.WriteAllText(Path.Combine(outDir, "index.html"), html.ToString());
    Console.WriteLine($"contact sheet: {done} drawn, {failed} failed in {scw.Elapsed.TotalSeconds:F0} s -> {Path.Combine(outDir, "index.html")}");
    return 0;
}
if (thumbGroups != null)
{   // flat thumbnails for the addon's asset library (Core\Thumbnails.cs; FModel: WuWa -> Export Thumbnails)
    if (outDir == null) return Usage("--thumbnails needs --out <export root>");
    var groups = thumbGroups.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(g => g.ToLowerInvariant()).ToHashSet();
    var unknown = groups.Where(g => !Thumbnails.Groups.Any(x => x.Key == g)).ToList();
    if (unknown.Count > 0) return Usage("unknown thumbnail group(s): " + string.Join(", ", unknown) + "; groups: " + string.Join(", ", Thumbnails.Groups.Select(x => x.Key)));
    int last = -1;
    var tr = Thumbnails.Run(provider, outDir, new Thumbnails.Options(groups, !thumbAll, thumbIcons, thumbLimit, thumbOnly, thumbExported), Console.WriteLine,
        (d, t, label) => { if (d / 25 != last) { last = d / 25; Console.WriteLine($"  {d} / {t}  {label}"); } });
    Console.WriteLine($"thumbnails: {tr.Groups.Sum(g => g.Rendered)} rendered, {tr.Groups.Sum(g => g.Unchanged)} unchanged, {tr.Groups.Sum(g => g.Failed)} failed, " +
                      $"{tr.Groups.Sum(g => g.Bytes) / 1024} KB in {tr.Seconds:F0} s -> {tr.Index}");
    return tr.Groups.Sum(g => g.Failed) > 0 ? 1 : 0;
}
if (progressLines)
    MapWorld.Progress = (phase, done, total) =>
    {
        if (done % 25 == 0 || done == total - 1) Console.WriteLine($"progress: {phase} {done + 1}/{total}");
    };
if (listLevels != null)
{   // the levels of an interior (for the map panel's sublevel boxes)
    Console.WriteLine(MapManifest.ListLevels(provider, listLevels).ToString(Newtonsoft.Json.Formatting.None));
    return 0;
}
if (staleExports)
{   // exports from older game versions (StaleExports.cs)
    if (outDir == null) return Usage("--stale-exports needs --out <export root> (and --apply to move the files)");
    StaleExports.Run(provider, Path.GetFullPath(outDir), staleApply, Console.WriteLine);
    return 0;
}
if (textureFacts != null)
{   // texture facts from the paks (TextureFacts.cs)
    int th = int.TryParse(Environment.GetEnvironmentVariable("WUWA_THREADS"), out var tv) ? tv : 8;
    TextureFactsRefresh.Run(provider, Path.GetFullPath(textureFacts), findIn.FirstOrDefault(), th, Console.WriteLine);
    return 0;
}
if (bakedTextures != null)
{   // baked map textures (MapBakedTextures.cs)
    if (outDir == null) return Usage("--map-baked-textures <chunk file> needs --out <export root>");
    using var guard = new MemoryGuard(maxMemoryGb);
    MapBakedTextures.Run(provider, Path.GetFullPath(outDir), Path.GetFullPath(bakedTextures), Console.WriteLine, guard.Token);
    return 0;
}
if (materialUsage)
{   // which maps use which materials
    if (outDir == null) return Usage("--material-usage needs --out <dir> (and --map-data <dir> when the map data is elsewhere)");
    using var guard = new MemoryGuard(maxMemoryGb);
    int th = int.TryParse(Environment.GetEnvironmentVariable("WUWA_THREADS"), out var tv) ? tv : 4;
    MaterialUsage.Build(provider, Path.GetFullPath(mapDataDir ?? outDir), Path.GetFullPath(outDir), paks != null ? ShaderAssets.GameVersion(paks) : null, th, Console.WriteLine, guard.Token, () => guard.PeakGb, onlyWorld);
    Console.WriteLine(FormattableString.Invariant($"material usage: peak memory {guard.PeakGb:F1} GB (limit {guard.LimitGb:F0} GB)"));
    return 0;
}
if (cellStats != null)
{   // per-cell counts of a world (MapCellStats.cs)
    if (outDir == null) return Usage("--map-cell-stats needs --out <export root>");
    using var guard = new MemoryGuard(maxMemoryGb);
    MapCellStats.Build(provider, Path.GetFullPath(outDir), cellStats, paks != null ? ShaderAssets.GameVersion(paks) : null, Console.WriteLine, guard.Token);
    Console.WriteLine(FormattableString.Invariant($"map cell stats: peak memory {guard.PeakGb:F1} GB"));
    return 0;
}
if (mapLocations)
{   // the map and location catalog (MapLocations.cs)
    if (outDir == null) return Usage("--map-locations needs --out <export root>");
    MapLocations.Run(provider, Path.GetFullPath(outDir), noAssets, paks != null ? ShaderAssets.GameVersion(paks) : null, "en", Console.WriteLine);
    if (mapTiles == int.MinValue) return 0;
}
if (mapTiles != int.MinValue)
{
    if (outDir == null) return Usage("--map-tiles needs --out <export root>");
    MapTiles.Run(provider, Path.GetFullPath(outDir), mapTiles, noAssets, paks != null ? ShaderAssets.GameVersion(paks) : null, "en", Console.WriteLine);
    return 0;
}
if (mapSweep != null)
{
    if (outDir == null) return Usage("--map-sweep needs --out <export root>");
    var sweepFile = Path.Combine(Path.GetFullPath(outDir), "WW_MapSweep_" + mapSweep.Substring(mapSweep.LastIndexOf('/') + 1) + ".json");
    MapWorld.Sweep(provider, Path.GetFullPath(outDir), mapSweep, paks != null ? ShaderAssets.GameVersion(paks) : null, sweepFile, Console.WriteLine);
    return 0;
}
if (mapIndex != null)
{   // the index of an open-world map (MapWorld.cs)
    if (outDir == null) return Usage("--map-index needs --out <export root>");
    MapWorld.WriteIndex(provider, Path.GetFullPath(outDir), mapIndex, paks != null ? ShaderAssets.GameVersion(paks) : null, null, Console.WriteLine);
    return 0;
}
if (mapRoot != null && regionTerrainOnly)
{   // the region terrain of every world of a map (the world and its level instances), without a chunk
    if (outDir == null || regionTerrain <= 0) return Usage("--region-terrain-only needs --map <world>, --region-terrain <m per px> and --out <export root>");
    using var guard = new MemoryGuard(maxMemoryGb);
    try
    {
        var rts = MapWorld.RegionTerrainAll(provider, Path.GetFullPath(outDir), mapRoot, regionTerrain, mapDataDir != null ? Path.GetFullPath(mapDataDir) : null,
                                            paks != null ? ShaderAssets.GameVersion(paks) : null, Console.WriteLine, guard.Token);
        foreach (var d in rts.OfType<Newtonsoft.Json.Linq.JObject>())
            Console.WriteLine($"region terrain {(string)d["world"]}: {d["landscape_cells"]} cells, {d["components"]} components, {d["failed"]} failed -> {(string)d["file"]}");
        Console.WriteLine(FormattableString.Invariant($"map: peak memory {guard.PeakGb:F1} GB (limit {guard.LimitGb:F0} GB)"));
        return 0;
    }
    catch (OperationCanceledException) when (guard.Exceeded) { Console.Error.WriteLine("map: " + guard.Message); return 3; }
}
// the lists and pictures beside the exported maps (Core\MapDataSync.cs)
void SharedMapData(CancellationToken cancel)
{
    string version = paks != null ? ShaderAssets.GameVersion(paks) : null;
    MapDataSync.Run(mapDataDir, Path.GetFullPath(outDir), version, Console.WriteLine, cancel);
    MapDataSync.Weathers(provider, Path.GetFullPath(outDir), version, Console.WriteLine, cancel);
}
if (updateMapData)
{
    if (outDir == null || mapDataDir == null) return Usage("--update-map-data needs --map-data <dir> and --out <export root>");
    SharedMapData(default);
    return 0;
}
if (mapRoot != null && (mapBox != null || mapCenter != null))
{   // an open-world chunk (Core\MapWorld.cs)
    if (outDir == null) return Usage("--map <world> --box needs --out <export root>");
    double[] D(string s) => s.Split(',').Select(x => double.Parse(x, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
    double[] box = mapBox != null ? D(mapBox) : D(mapCenter) is var cc ? new[] { cc[0] - mapRadius, cc[1] - mapRadius, cc[0] + mapRadius, cc[1] + mapRadius } : null;
    var co = new MapWorld.ChunkOptions(box, mapGrids?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), maxCellSize, farRing,
        mapDataLayers?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), allDataLayers, chunkName, noAssets, startState,
        mapFoliage, mapLods switch { null or "0" => false, "all" => true, _ => throw new ArgumentException("--lods: 0 | all") }, mapMaxTexture,
        landscapeRing, regionTerrain, mapMarks, noAnimated, noPlaceholders, mapEntities, mapBox == null && mapCenter != null ? mapRadius : 0,
        mapDataDir != null ? Path.GetFullPath(mapDataDir) : null, placeName, farCards);
    if (mapEstimate)
    {
        var est = MapCellStats.For(Path.GetFullPath(outDir), mapRoot, paks != null ? ShaderAssets.GameVersion(paks) : null, box,
                                   mapGrids?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), null, null, mapBox == null && mapCenter != null ? mapRadius : 0);
        Console.WriteLine(est.ToJson().ToString(Newtonsoft.Json.Formatting.Indented));
        return 0;
    }
    using var guard = new MemoryGuard(maxMemoryGb);
    try
    {
        var cr = MapWorld.RunChunk(provider, Path.GetFullPath(outDir), mapRoot, co, paks != null ? ShaderAssets.GameVersion(paks) : null, Console.WriteLine, guard.Token, guard);
        SharedMapData(guard.Token);
        Console.WriteLine(FormattableString.Invariant($"map: peak memory {guard.PeakGb:F1} GB (limit {guard.LimitGb:F0} GB)"));
        return cr.Errors.Count > 0 ? 1 : 0;
    }
    catch (OperationCanceledException) when (guard.Exceeded) { MapTiming.Dump(Console.WriteLine); Console.Error.WriteLine("map: " + guard.Message); return 3; }
}
if (mapRoot != null)
{   // the map manifest (FModel: right-click a .umap -> Save map (WuWa))
    if (outDir == null) return Usage("--map needs --out <export root>");
    var mo = new MapManifest.Options(mapLevels?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), noAssets, chunkName,
        mapLods switch { null or "0" => false, "all" => true, _ => throw new ArgumentException("--lods: 0 | all") }, mapMaxTexture);
    using var guard = new MemoryGuard(maxMemoryGb);
    try
    {
        var mr0 = MapManifest.Run(provider, Path.GetFullPath(outDir), mapRoot, mo, paks != null ? ShaderAssets.GameVersion(paks) : null, Console.WriteLine, guard.Token);
        SharedMapData(guard.Token);
        Console.WriteLine(FormattableString.Invariant($"map: peak memory {guard.PeakGb:F1} GB (limit {guard.LimitGb:F0} GB)"));
        return mr0.Errors.Count > 0 ? 1 : 0;
    }
    catch (OperationCanceledException) when (guard.Exceeded) { Console.Error.WriteLine("map: " + guard.Message); return 3; }
}
if (rebuildNotifies)
{   // the catch-up of WuWa -> Rebuild Notifies (Core\NotifiesStore.cs): .ueanim files under --out, packages from the paks
    if (outDir == null) return Usage("--rebuild-notifies needs --out <export root>");
    var nr = NotifiesStore.Rebuild(provider, Path.GetFullPath(outDir), new NotifiesStore.Options(withSequences, thumbLimit, thumbOnly, notifyThreads, notifiesTarget),
                                   paks != null ? ShaderAssets.GameVersion(paks) : null, "wuwa_extract", Console.WriteLine,
                                   (d, t, l) => { if (d % 1000 == 0 || d == t) Console.Error.WriteLine($"  {d}/{t} {l}"); });
    return nr.Failed > 0 ? 1 : 0;
}
if (charAcc && !modelNames)
{   // the character accessories alone (Core\CharacterAccessories.cs; --model-names runs it too)
    if (outDir == null) return Usage("--character-accessories needs --out <export root>");
    var ca = CharacterAccessories.Run(provider, outDir, Console.WriteLine, paks != null ? ShaderAssets.GameVersion(paks) : null);
    Console.WriteLine($"character accessories: {ca.Accessories} accessories, {ca.Icons} icons, {ca.IconsFailed} failed -> {ca.Path}");
    return ca.IconsFailed > 0 ? 1 : 0;
}
if (mechDiy && !modelNames)
{
    if (outDir == null) return Usage("--mech-diy needs --out <export root>");
    var md = MechDiy.Run(provider, outDir, Console.WriteLine, paks != null ? ShaderAssets.GameVersion(paks) : null, withParts: true);
    Console.WriteLine($"mech: {md.Parts} parts, {md.Colors} colours, {md.Presets} presets, {md.Icons} icons, {md.IconsFailed} failed");
    return md.IconsFailed > 0 || md.Path == null ? 1 : 0;
}
if (vehicleDiy && !modelNames)
{   // the motorcycle DIY catalog alone (Core\VehicleDiy.cs; --model-names runs it too)
    if (outDir == null) return Usage("--vehicle-diy needs --out <export root>");
    var vd = VehicleDiy.Run(provider, outDir, Console.WriteLine, paks != null ? ShaderAssets.GameVersion(paks) : null, withWraps: withWraps);   // --with-wraps: the picker's bike export
    Console.WriteLine($"vehicle DIY: {vd.Wraps} wraps, {vd.Frames} frames, {vd.Skins} skins, {vd.Icons} icons, {vd.IconsFailed} failed");
    return vd.IconsFailed > 0 ? 1 : 0;
}
if (modelNames)
{   // the add-on's English name tables: WW_ModelNames.json + WW_MonsterNames.json (Core\ModelNames.cs)
    if (outDir == null) return Usage("--model-names needs --out <export root>");
    var mn = ModelNames.Run(provider, outDir, Console.WriteLine, paks != null ? ShaderAssets.GameVersion(paks) : null);
    Console.WriteLine($"model names: {mn.Models} keys ({string.Join(", ", mn.Categories.Select(kv => kv.Key + " " + kv.Value))}), {mn.Monsters} monster folders ({string.Join(", ", mn.MonsterSources.Select(kv => kv.Key + " " + kv.Value))})");
    return 0;
}
if (shaderAssets != null)
{   // the addon's shader textures + atlases + WW_ShaderAssets.json (Core\ShaderAssets.cs)
    if (outDir == null) return Usage("--shader-assets needs --out <export root>");
    var sa = ShaderAssets.Run(provider, outDir, shaderAssets, Console.WriteLine, default, null, paks != null ? ShaderAssets.GameVersion(paks) : null, withOptional,
        saBlocks?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
        progressLines ? (d, n, w) => { if (d % 100 == 0 || d == n || !w.StartsWith("Client/")) Console.WriteLine($"progress: {d}/{n} {w}"); } : null);
    Console.WriteLine($"shader assets: blocks {string.Join(",", sa.BlocksRun ?? new())}; {sa.Packages} packages, {sa.Scene} scene packages, optional folders {sa.OptionalFolders?.Count ?? 0}, exported {sa.Exported}, missing {sa.Missing.Count}, atlases {sa.Atlases.Count}, atlas problems {sa.AtlasProblems.Count}, errors {sa.Errors}, warnings {sa.Warnings} -> {sa.Manifest}");
    return sa.Missing.Count + sa.Errors + sa.AtlasProblems.Count > 0 ? 1 : 0;
}
if (faceAnims)
{   // FaceAnims: what the picker's "All animations" adds (expressions) and its "Dialogue animations" exports, per character entry
    var claimedE = new HashSet<string>(StringComparer.OrdinalIgnoreCase); var claimedD = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    foreach (var r in Roles.Catalog(provider, "en").Where(r => r.Type == EntryType.Blueprint && FaceAnims.Keys(r, false).Count > 0))
    {
        var ex1 = FaceAnims.Expressions(provider, r); var dl = FaceAnims.Dialogue(provider, r);
        claimedE.UnionWith(ex1); claimedD.UnionWith(dl);
        Console.WriteLine($"{r.Group}	{r.DisplayName}	{r.Folder}	keys {string.Join("/", FaceAnims.Keys(r, true))}	expressions {ex1.Count}	dialogue {dl.Count}");
    }
    foreach (var g in provider.Files.Keys.Where(k => k.EndsWith(".uasset", StringComparison.OrdinalIgnoreCase)).Select(k => k[..^7])
                 .Where(k => (k.Contains("/Expression/", StringComparison.OrdinalIgnoreCase) && (k.StartsWith("Client/Content/Aki/Character/") || k.StartsWith("Client/Content/Aki/Sequence/SequenceAnim/DialogAnim/")) && !claimedE.Contains(k))
                          || (k.StartsWith("Client/Content/Aki/Sequence/SequenceAnim/DialogAnim/") && !claimedD.Contains(k) && !k.Contains("/Expression/", StringComparison.OrdinalIgnoreCase)))
                 .GroupBy(k => k.Substring(0, k.LastIndexOf('/'))).OrderBy(g => g.Key))
        Console.WriteLine($"unclaimed	{g.Key}	{g.Count()}");
    return 0;
}
if (roles != null)
{   // the character blueprints (Roles.Catalog): what the FModel fork's character picker lists
    var catalog = Roles.Catalog(provider, roles);
    if (rolesCache != null)
    {   // the picker's catalog cache document (game version, language, entries), for the picker to read instead of building it
        string gv = paks != null ? ShaderAssets.GameVersion(paks) : null;
        File.WriteAllText(rolesCache, Newtonsoft.Json.JsonConvert.SerializeObject(new { GameVersion = gv, Language = roles, Written = DateTime.UtcNow, Entries = catalog }));
        Console.WriteLine($"catalog: {catalog.Count} entries, game version {gv}, blueprints read whole: {Roles.ComponentFallbacks} -> {rolesCache}");
        return 0;
    }
    foreach (var r in catalog)
        Console.WriteLine($"{r.Group}\t{r.Type}\t{r.Id}\t{r.DisplayName}\t{r.CategoryPath}\t{r.Blueprint ?? r.Folder}\t{r.Icon ?? "-"}\t{(r.Owners != null ? string.Join(" & ", r.Owners.Select(o => o.Name)) : r.Setup ?? "-")}{(r.Unnamed ? "\tunnamed" : "")}");
    return 0;
}
if (probe != null)
{
    foreach (var f in provider.Files.Keys.Where(k => k.Contains(probe, StringComparison.OrdinalIgnoreCase)).Take(int.TryParse(Environment.GetEnvironmentVariable("WUWA_PROBE_MAX"), out var pm) ? pm : 50)) Console.WriteLine(f);
    return 0;
}
outDir = Path.GetFullPath(outDir);
Directory.CreateDirectory(outDir);
using var imports = new ImportCache();   // shared masters, textures and skeletons are opened once
var ex = new ChainExtractor(provider, new ChainOptions { OutDir = outDir, BinaryBatch = 4 * ChainExtractor.BatchThreads, MaxDepth = maxDepth, MaxPackages = maxPackages, IncludeBody = withBody, AutoCues = autoCues, WeaponMeshes = weaponMeshes, OverwriteTransforms = !keepTransforms, TableAges = tableAges, WriteNiagaraTransforms = niagaraTransforms, FollowBullets = followBullets, FollowAnimBlueprints = followAnims, Log = Console.WriteLine,
    Progress = pr => Console.WriteLine($"  [{pr.Done}] {pr.Type} {pr.Package}") });
foreach (var r in roots) { if (mode == "weapon") continue; if (mode == "bp") ex.RunBlueprint(r); else ex.RunAnimation(r); } // RunAnimation = Run + a montage's segment sequences
// The files the Blender add-on reads (Core\Outputs.cs; the same calls an FModel fork makes).
foreach (var gf in groupFolders) ex.RunGroupFolder(gf);   // every EffectGroup of Effect/EffectGroup/<folder>
if (explicitCues) ex.RunCues(cuePrefixes, cueFolders, weaponNames);   // with autoCues RunBlueprint has already run them
string bpRoot = mode == "bp" ? roots.FirstOrDefault() : null;
if (bpRoot != null)
    Console.WriteLine($"attachments: {ex.Attachments.Count} -> {Path.GetFileName(Outputs.WriteAttachments(ex, outDir, bpRoot))}");
if (explicitCues || autoCues)
{
    var prefixes = explicitCues ? cuePrefixes : ex.RoleIds.Select(i => i.ToString()).ToList();
    string idSource = explicitCues ? "given" : "blueprint lookup (role id: db_model_config_preload f1 -> db_role roleinfo model id; monster: db_ai aibase row naming the blueprint)";
    Console.WriteLine($"cues: {ex.CueList.Count}, states: {ex.States.Count} -> {Path.GetFileName(Outputs.WriteCues(ex, outDir, bpRoot, prefixes, cueFolders, idSource, weaponNames))}");
    foreach (var w in ex.Weapons) Console.WriteLine($"weapon {w.Folder}: mesh {(w.MeshFound ? "walked" : "not found")}, scabbard {(w.ScabbardFound ? "walked" : "not found")}");
}
ex.Flush();   // the mesh and texture files still waiting
if (ex.BulletList.Count > 0)
    Console.WriteLine($"bullets: {ex.BulletList.Count} ({ex.BulletList.Count(b => b.Table == null)} without a row), {ex.BulletList.Sum(b => b.Groups.Count)} effect groups");
int nUser = ex.WriteUserOverrides();   // <NS>.<DA>.niagara_transforms.json: systems with their DataAsset's User.* values
if (nUser > 0) Console.WriteLine($"user overrides: {nUser} DataAssets -> <NS>.<DA>{WuwaExtract.Niagara.NiagaraTransforms.Suffix}");
int nLayer = Layering.WriteAll(ex.Exported, outDir, ex.Errors);   // <NS>.niagara_layering.json: draw order per renderer
if (nLayer > 0) Console.WriteLine($"layering: {nLayer} systems -> <NS>{Layering.Suffix}");
var notifiesFiles = Outputs.MergeNotifies(ex, outDir, ShaderAssets.GameVersionOf(provider));
if (notifiesFiles.Count > 0)
{
    int nEff = ((JObject)ex.NotifiesDocument()["animations"]).Properties().Sum(pr => (int)pr.Value["counts"]["effect"]);
    Console.WriteLine($"notifies: {ex.Animations.Count} animations, {nEff} effect notifies -> merged into {notifiesFiles.Count} {NotifiesStore.FolderFile}");
}
var manifestPath = Outputs.WriteManifest(ex, outDir, mode, roots);
Console.WriteLine($"done in {sw.Elapsed.TotalSeconds:F1}s: exported {ex.Exported.Count}, missing {ex.Missing.Count}, skipped {ex.Skipped.Count}, errors {ex.Errors.Count}, warnings {ex.Warnings.Count} -> {Path.GetFileName(manifestPath)}");
foreach (var wn in ex.Warnings) Console.Error.WriteLine($"warning: {wn.Package}: {wn.Error}");
return ex.Missing.Count + ex.Errors.Count > 0 ? 1 : 0;

// --niagara-json <file or folder>: transforms files for already exported NiagaraSystem JSONs (no paks needed).
// Written next to each JSON, or into --out <dir> (flat) when given. Vector fields (<asset>.vectorfield.json) are read below
// the --fields roots, then below each JSON's export root. An EffectModelNiagara DataAsset JSON (DA_*.json, also in a folder)
// writes <NS>.<DA>.niagara_transforms.json / .niagara_tables.json beside its system's JSON: the system evaluated with the
// DataAsset's User.* parameters (curves at --pass-time, default 0; NiagaraUserParams.cs).
static int NiagaraOffline(List<string> inputs, string outDir, List<string> fieldRoots, int tableAges, double passTime)
{
    var files = inputs.SelectMany(p => Directory.Exists(p) ? Directory.EnumerateFiles(p, "*.json", SearchOption.AllDirectories)
        .Where(f => { var n = Path.GetFileName(f); return (n.StartsWith("NS_", StringComparison.OrdinalIgnoreCase) || n.StartsWith("DA_", StringComparison.OrdinalIgnoreCase))
                                                          && !n.Contains(".niagara_", StringComparison.OrdinalIgnoreCase); }) : new[] { p }).ToList();   // not the sidecars (transforms, tables, layering)
    if (outDir != null) Directory.CreateDirectory(outDir);
    int ok = 0, skipped = 0, failed = 0, da = 0, daNone = 0;
    foreach (var f in files)
    {
        try
        {
            var exports = JArray.Parse(File.ReadAllText(f));
            var fields = WuwaExtract.Niagara.VectorFields.FromDisk(fieldRoots.Append(WuwaExtract.Niagara.VectorFields.ExportRoot(f)));
            if (WuwaExtract.Niagara.UserParams.DaNiagara(exports) != null)
            {
                var r = WuwaExtract.Niagara.NiagaraTransforms.WriteForDataAsset(f, exports, outDir, fields, tableAges, passTime);
                if (r != null) da++; else daNone++;
                continue;
            }
            if (!WuwaExtract.Niagara.NiagaraTransforms.IsNiagaraSystem(exports)) { skipped++; continue; }
            var (doc, tables) = WuwaExtract.Niagara.NiagaraTransforms.BuildWithTables(exports, true, fields, tableAges);
            string target = outDir != null ? Path.Combine(outDir, Path.GetFileNameWithoutExtension(f) + WuwaExtract.Niagara.NiagaraTransforms.Suffix)
                                           : WuwaExtract.Niagara.NiagaraTransforms.PathFor(f);
            File.WriteAllText(target, doc.ToString(Formatting.Indented), new System.Text.UTF8Encoding(false));
            WuwaExtract.Niagara.NiagaraTransforms.WriteTables(tables, WuwaExtract.Niagara.NiagaraTransforms.TablesPathFor(target));
            ok++;
        }
        catch (Exception e) { failed++; Console.Error.WriteLine($"FAILED {f}: {e.Message}"); if (Environment.GetEnvironmentVariable("WUWA_DEBUG") != null) Console.Error.WriteLine(e.InnerException?.ToString()); }
    }
    Console.WriteLine($"niagara transforms: {ok} written, {da} DataAsset overrides written, {daNone} DataAssets without a User override, {skipped} not a NiagaraSystem / Niagara DataAsset, {failed} failed");
    return failed > 0 ? 1 : 0;
}

// --notifies-json <anim JSON or folder>: notifies.json for animation JSONs already on disk (an FModel export works; no paks).
// Referenced packages (montage segments, effect groups) are looked up under the same export root (the folder holding
// "Client"). Written to <--out dir>/notifies.json, or into the export root.
static int NotifiesOffline(List<string> inputs, string outDir)
{
    // "@list.txt": one JSON path per line
    inputs = inputs.SelectMany(p => p.StartsWith("@") ? File.ReadAllLines(p.Substring(1)).Where(l => l.Trim().Length > 0) : new[] { p }).ToList();
    var files = inputs.SelectMany(p => Directory.Exists(p) ? Directory.EnumerateFiles(p, "*.json", SearchOption.AllDirectories) : new[] { p }).ToList();
    string RootOf(string f) { var full = Path.GetFullPath(f); int k = full.IndexOf(Path.DirectorySeparatorChar + "Client" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase); return k < 0 ? null : full.Substring(0, k); }
    var anims = new List<(string, string, string, string)>(); string root = null;
    foreach (var f in files)
    {
        root ??= RootOf(f);
        var r = RootOf(f); if (r == null) { Console.Error.WriteLine($"skipped {f}: not under a Client/Content/Aki export root"); continue; }
        if (f.EndsWith(WuwaExtract.Niagara.NiagaraTransforms.Suffix)) continue;
        string pkg = Path.ChangeExtension(Path.GetRelativePath(r, Path.GetFullPath(f)), null).Replace(Path.DirectorySeparatorChar, '/');
        try
        {
            var ex0 = JArray.Parse(File.ReadAllText(f));
            var t = (string)ex0.OfType<JObject>().FirstOrDefault(o => Notifies.IsAnimation((string)o["Type"]))?["Type"];
            if (t != null) anims.Add((pkg, t, "<root>", "root"));
        }
        catch (Exception e) { Console.Error.WriteLine($"FAILED {f}: {e.Message}"); }
    }
    if (root == null || anims.Count == 0) { Console.Error.WriteLine("no animation JSON found"); return 1; }
    JArray Load(string pkg) { var p = Path.Combine(root, pkg.Replace('/', Path.DirectorySeparatorChar) + ".json"); return File.Exists(p) ? JArray.Parse(File.ReadAllText(p)) : null; }
    var doc = Notifies.Build(anims, Load);
    string target = Path.Combine(outDir ?? root, Notifies.FileName);
    if (outDir != null) Directory.CreateDirectory(outDir);
    Notifies.Write(doc, target);
    Console.WriteLine($"notifies: {anims.Count} animations -> {target}");
    return 0;
}

static int IndexOf(byte[] hay, byte[] needle)
{
    if (needle.Length == 0) return -1;
    for (int i = Array.IndexOf(hay, needle[0]); i >= 0 && i + needle.Length <= hay.Length; i = Array.IndexOf(hay, needle[0], i + 1))
    {
        int k = 1; while (k < needle.Length && hay[i + k] == needle[k]) k++;
        if (k == needle.Length) return i;
    }
    return -1;
}

static int Usage(string msg)
{
    Console.Error.WriteLine(msg);
    Console.Error.WriteLine(@"usage: wuwa_extract (--config <cfg.json> | --keys-from-studio) [--oodle <dll> | --download-oodle] [--max-memory GB] [--verbose] <mode> ...

chain export     --out <dir> (--bp|--anim|--group|--montage) <package> [...] [--cues <id prefix>] [--cue-folder <folder>] [--group-folder <folder>]
                 [--weapon <folder>] [--weapon-meshes] [--with-body] [--no-auto-cues] [--no-bullets] [--no-follow-anims] [--max-depth N] [--max-packages N]
                 [--no-niagara-transforms] [--keep-niagara-transforms] [--table-ages N]
names, catalog   --roles [language] | --model-names --out <root> | --vehicle-diy --out <root> | --mech-diy --out <root> | --character-accessories --out <root> | --face-anims
shader assets    --shader-assets <shader_assets.json> [--blocks character,world,lighting,luts,icons,optional] [--with-optional] [--progress] --out <root>
thumbnails       --thumbnails [--groups characters,monsters,...] [--all] [--changed] [--with-icons] [--limit N] [--only <text>] --out <root>
maps             --map <root level> [--box|--center|--radius ...] [--estimate] [--foliage ...] [--lods ...] [--max-texture N] [--no-assets] --out <root>
                 --map-index | --map-tiles | --map-locations | --map-cell-stats | --list-levels | --map-effects <manifest> | --map-media <manifest>
scene meshes     --scene-catalog <out.json> [--previous <last.json>] | --scene-export <list> --out <root> [--with-companions] | --contact-sheet ...
maintenance      --selftest <out.json> [--previous <last report>] | --rebuild-notifies [--no-sequences] [--notifies-root <dir>] --out <root>
                 --stale-exports --out <root> [--apply] | --texture-json <root> [--in <subfolder>] [--dry-run] | --mesh-survey <out.json>
no paks needed   --niagara-json <NS_*.json or folder> [--out <dir>] [--fields <root>] [--pass-time T] | --notifies-json <anim .json or folder> [--out <dir>]

developer        --probe <text> | --dump <package> | --find-refs <package> [--in <prefix>] | --find-texture <png> [--in <prefix>] | --anim-bones <anim> [--bone <name>]
                 --map-sweep | --material-usage | --update-map-data | --map-data | --only-world | --export-packages <list> [--only-types ...] | --texture-facts | --map-baked-textures");
    return 2;
}

class ConsoleSink : Serilog.Core.ILogEventSink
{
    public void Emit(Serilog.Events.LogEvent e) => Console.Error.WriteLine($"[{e.Level}] {e.RenderMessage()} {e.Exception?.Message}");
}
