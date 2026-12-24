# WuWa integration: developer notes

How the Wuthering Waves additions fit into this FModel fork. For what changed against upstream, see [CHANGES.md](CHANGES.md); for how to use it, see [GUIDE.md](GUIDE.md).

## Layout

| Project | What it is |
|---|---|
| `FModel\` | upstream FModel plus the Studio window, its modes and the glue to the export library. Changes to upstream files carry a `WuWa` comment. |
| `CUE4Parse\` | upstream CUE4Parse plus the game's FastGeo and packed-instance readers, and texture-export additions (target folder, `.dds`, texture JSON, float `.exr`). |
| `Snooper\` | upstream 3D viewer plus FastGeo containers as actors. |
| `WuwaExtract.Core\` | the export library: chain walker, catalogs, maps, Niagara evaluation, pictures, maintenance. Compiled against this fork's CUE4Parse. |
| `WuwaExtract.Cli\` | `wuwa_extract.exe`, a command-line front end to the library. Built into `bin\wuwa_extract\` by the `WuwaExtractCli` target in `FModel.csproj`. |

FModel is GPL-3, and so is this fork as a whole. CUE4Parse is Apache-2.0.

## How FModel calls the library

- **Provider.** In-process exports use FModel's own `CUE4Parse.Provider` (keys, Oodle and archives already loaded). The library takes it as an `IFileProvider`.
- **Export session.** The walker uses its own `ExportSession` with its own `ExportOptions`, not `ExportSessionViewModel.Instance.Session`. It needs each `.uemodel` / `.png` written in step with the walk, with raw-JSON materials. The shared session carries the UI's export options and the user's queue. Output formats are therefore the library's (UEFormat `.uemodel` / `.ueanim`, PNG, `.exr`), not the Export Options panel's.
- **Glue.** `FModel\ViewModels\WuwaChainExport.cs` collects the selected `GameFile`s, runs the library on FModel's thread worker and logs to FModel's log. `WuwaExportQueue.cs` is the one queue the Studio modes share: one export at a time, each with progress and cancel.
- **Virtual paths.** `MainWindow.OnLoaded` calls `CUE4Parse.LoadVirtualPaths()` with the other start-up tasks, and the WuWa exports wait for it. Without it, ACL animations export with no tracks (`/ACLPlugin/` settings unresolved). The walker re-exports such empty `.ueanim` files (`ChainExtractor.IsEmptyUeAnim`).
- **Previews pause during exports.** `MeshThumbnail.PauseForExportAsync` / `Guarded` keep explorer and picker drawings from loading packages while an export runs.
- **Map exports run out of process.** The Map export mode starts `wuwa_extract.exe` as a child process, so the memory guard applies per run and Cancel is a process stop. The game folder and keys go to it on standard input (`--config -`).

## The Studio

`FModel\Views\WuwaStudio.xaml` hosts four modes, each its own view:

| Mode | View | Library |
|---|---|---|
| Characters | `WuwaCharacterPicker` | `Roles`, `NpcLooks`, `FaceAnims`, `ChainExport.RunCharacter` |
| World assets | `WuwaWorldAssetPicker` | `SceneCatalog`, `SceneExport` |
| Map export | `WuwaMapExport` | `MapWorld`, `MapManifest`, `MapCellStats`, `MapTiles`, `MapLocations` (via the CLI) |
| Essentials | `WuwaEssentials` | `ShaderAssets`, `ModelNames`, `Thumbnails`, `SelfTest`, `NotifiesStore`, `StaleExports` |

Shared pieces: `WuwaTiles.cs` (virtualized tile list, pictures decoded only for tiles on screen), `WuwaMeshView.cs` (the inspector's 3D panel), `WuwaLook.cs` and `Resources\WuwaPickerStyles.xaml` (theme).

The right-click menu also has **Export chain** (direct item and a tick in the export panel), and **Save map (WuWa)** on a `.umap`, which opens the Map export mode on that level.

## The library

- **Chain export** (`Extractor.cs`, `ChainExport.cs`, `Rules.cs`, `Cues.cs`, `Bullets.cs`): a package and what it references (materials up to the master, textures, meshes, skeletons, animations, Niagara systems). Blueprints get their gameplay cues (by role id; monsters through the AI table), weapon meshes and bullet effect groups. Files already on disk are reused.
- **Atomic writes** (`AtomicFile.cs`): every file goes through a temporary name and a rename. Export-session output is staged in `<export root>\.wuwa_staging\<pid>\` and moved into place, so a cancelled run leaves no partial files.
- **Catalogs** (`Roles.cs`, `Catalog.cs`, `NpcLooks.cs`, `PlacedEntities.cs`, `Weapons.cs`, `Vehicles.cs`, `VehicleDiy.cs`, `CharacterAccessories.cs`, `SceneCatalog.cs`, `Weathers.cs`): names, icons and structure from the game's ConfigDB tables and folder tree. FlatBuffers field names come from the game's JavaScript accessors (`Core/Define/Config/*.js`). Names are read in English for the exported files. The picker shows the asset language.
- **Maps** (`MapWorld.cs`, `MapManifest.cs`, `MapGrid.cs`, `MapEffects.cs`, `MapMedia.cs`, `MapBakedTextures.cs`, `MapCharacterLighting.cs`, `DataLayerRules.cs`, `MapCellStats.cs`): World Partition and FastGeo levels resolved to placements, landscape, lights, effects, video screens, animated objects and data-layer states. `MemoryGuard.cs` stops a run at a memory limit (12 GB by default).
- **Niagara** (`NiagaraVm.cs`, `NiagaraTransforms.cs`, `NiagaraAgeEval.cs`, `NiagaraShapes.cs`, `NiagaraSpawner.cs`, `NiagaraParticles.cs`, `NiagaraRenderers.cs`, `NiagaraUserParams.cs`, `VectorField.cs`, `Layering.cs`): the cooked VM bytecode decoded and run symbolically. It writes `<NS>.niagara_transforms.json`, dense age tables (`.niagara_tables.json`), DataAsset `User.*` overrides and the draw order of see-through layers.
- **Textures** (`TextureJsons.cs`, `TextureFacts.cs`, `FloatExr.cs`, `ShaderAssets.cs`): a JSON beside every texture image (the package's property JSON plus `WuwaAssetPath`), float and cube textures as OpenEXR, matcap / cube / LUT atlases, and volume-texture slice atlases. `FloatExr.cs` is also linked into CUE4Parse-Conversion (define `WUWA_IN_CONVERSION`), so FModel's normal texture export writes the `.exr` files too.
- **Pictures** (`Thumbnails.cs`): flat base-colour thumbnails and head shots drawn on the CPU from the mesh and its materials. The explorer's flat previews use the same code.
- **Maintenance** (`SelfTest.cs`, `StaleExports.cs`, `NotifiesStore.cs`, `Outputs.cs`): a game-update self-test (package counts, table fields, catalog shares, compared with the previous report), finding exports from older game versions, and rebuilding per-folder `WW_Notifies.json` files.

## Output files

Everything goes under the Exports root (the folder that holds `Client\`), at each asset's package path. Library-wide files sit in `Client/Content/Aki/` and start with `WW_`: `WW_Catalog.json`, `WW_ModelNames.json`, `WW_MonsterNames.json`, `WW_Weapons.json`, `WW_VehicleDIY.json`, `WW_CharacterAccessories.json`, `WW_ShaderAssets.json`, `WW_MeshCatalog.json`, `WW_MapLocations.json`, `WW_Exports.json` and `WW_Thumbnails.json`. Map exports write `WW_Map_<level>.json` beside the level. Each file carries a `format` and a `version` field.

## Caches and settings

- `%APPDATA%\ResonanceToolkitStudio\AppSettings.json`: FModel's own settings file, kept apart from a stock FModel's (`ViewModels\WuwaData.cs`). At the first start the game folder is taken over from a stock FModel's file, and an earlier Studio's output folders, window choices and caches; never keys, key addresses, the engine version or export formats. FModel's folders are only read.
- The key address is a constant (`EndpointSettings.Default`); an address in the settings file is asked only when that one gives no answer.
- Environment variable `RESONANCE_STUDIO_DATA`: one other folder for the settings and all caches below, for a portable copy or a test.
- `%LOCALAPPDATA%\ResonanceToolkitStudio\WuwaSettings.json`: one settings file for the WuWa windows (`ViewModels\WuwaSettings.cs`).
- `%LOCALAPPDATA%\ResonanceToolkitStudio\WuwaCatalog\`: the character catalog and icons. The key covers the game version, asset language, archive names, sizes and times, and a `CodeVersion` constant in `WuwaCatalogCache.cs`. Bump that constant when the catalog rules change.
- `%LOCALAPPDATA%\ResonanceToolkitStudio\WuwaWorldAssets\`: the scene catalog per game build, the previous build's catalog (for "new in this version"), and favourites.
- `%LOCALAPPDATA%\ResonanceToolkitStudio\WuwaSelfTest\`: self-test reports.
- `<map data folder>\.panel_cache\`: slim world indexes and map pictures for the Map export mode.

## Setup defaults

- **Game detection** (`ViewModels\WuwaGameDetection.cs`): Steam, the Kuro launcher (uninstall entries, its registry key and settings files, so a moved game folder is found) and Epic. An install is recognised by `Client\Binaries\Win64\Client-Win64-Shipping.exe` plus `Client\Content\Paks`.
- **AES**: a game named "Wuthering Waves..." gets its keys automatically, refreshed by FModel's key reload.
- **New settings file**: compression off, animation JSONs written (the add-on reads their notifies and curves), and no upstream update prompt, because an upstream build would replace the fork.

## Command line

`wuwa_extract.exe` with no arguments prints its usage, grouped by family: chain and character exports, catalogs and tables, maps, scene meshes, textures, and maintenance (`--selftest`, `--stale-exports`). Every Studio action has a CLI equivalent, which is useful for checks and batch runs.

## Build

```
set CUE4PARSE_SKIP_NATIVE=true
cd FModel
dotnet build -c Release -o bin
```

Needs the .NET 10 SDK (Windows desktop). `CUE4Parse-Natives.dll` decodes ACL animations; CMake and the Visual Studio C++ tools build it from the ACL source in `CUE4Parse\CUE4Parse-Natives`. `CUE4PARSE_SKIP_NATIVE` skips that step and uses the copy in `CUE4Parse\CUE4Parse-Natives\bin\Release`. Without the DLL the build stops. Keys and Oodle are not in the source and come from the user's FModel setup at run time.

## Known limits

- FModel's provider is shared with its UI. The walker only reads, and WuWa exports share FModel's thread worker (one job at a time).
- A big chain (500+ packages) with many Niagara systems keeps the worker busy for some time. Each system's transforms run on a thread with a large stack.
- There is no automatic update: FModel's own would replace the fork with the stock build. Keep the fork in its own folder.
