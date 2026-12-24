# Changes against upstream FModel

This fork is based on upstream FModel commit `e952f6c3` (31 October 2026), with CUE4Parse `85495b5e` and Snooper `9d44219c`. It builds on the earlier Wuthering Waves fork of FModel by EMIL. This file lists what the fork adds and changes. For how to use it, see [GUIDE.md](GUIDE.md).

FModel's own features stay. Left out: its update check (an update would replace this version with stock FModel), build jobs and sponsor files, and the sample programs of CUE4Parse and Snooper. Every change to an upstream file is marked with a `WuWa` comment.

## At a glance

| | Files |
|---|---|
| New projects | `WuwaExtract.Core` (65 source files), `WuwaExtract.Cli` (`wuwa_extract.exe`) |
| New files in FModel | 28 (the Studio window, its modes, viewer, theme and caches) |
| New files in CUE4Parse / Snooper | 3 |
| Changed upstream files | 59 (FModel 38, CUE4Parse 15, Snooper 4, README and NOTICE) |

## New: Resonance Toolkit: Studio

One window for exporting Wuthering Waves assets ready for the Resonance Toolkit Blender add-on. FModel's own window stays available as the explorer behind it.

- **Start page** with four modes, also reachable from the header (Ctrl+1 to Ctrl+4):
  - **Characters**: playable characters, NPCs, monsters, weapons, and the Utilities group (vehicles, gliders and wings). It shows game portraits and icons, skins in a drop-down, NPC looks assembled from their parts and dyed, and body parts as their own preview. Exports carry the full material chain, textures, animations and notifies.
  - **World assets**: a catalog of scene meshes sorted by purpose (props, buildings, structure, roads, trees and plants, rocks and ground, water, lights and signs, effect meshes, sky and weather, and more), by region and by area. It shows a picture per mesh, set grouping, favourites, and "exported" and "new" marks.
  - **Map export**: open-world maps and interiors on the game's own world-map tiles. Pick an area to export its placements, lights and effects as a map manifest for the add-on.
  - **Essentials**: shader textures and tables the add-on needs, the add-on's icons and asset-library pictures, and checks to run after a game update.
- **Export queue**: exports from every mode wait in one queue and run one at a time, each with progress and cancel.
- **3D panel**: a model viewer in the inspector (OpenGL) with free turn, move and zoom, a large view, cut-out foliage and two-colour eyes.
- **Opens with FModel** (it can be turned off on the start page). The explorer's package tree is built only when it is first needed, which makes start-up lighter.
- **Game detection** for Steam, the Kuro launcher and Epic. Keys are fetched automatically.
- **Its own settings folder**, apart from a stock FModel on the same PC.

## New: WuwaExtract.Core and wuwa_extract.exe

The export code behind the Studio, also usable from the command line.

- **Chain export**: a package and everything it references (materials up to their masters, textures, meshes, skeletons, animations, Niagara systems), written in the layout the add-on reads. Writes are atomic, so a cancelled run leaves no half-written files.
- **Catalogs**: characters, skins, NPC looks, weapons, vehicles and vehicle DIY parts, the mech with its parts, colours and presets, accessories, scene meshes, map locations and weathers, all read from the game's own tables.
- **Maps**: World Partition and FastGeo levels resolved to placements, with lights, effects, baked textures, engine settings, character lighting from the weather, and per-cell counts.
- **Effects**: Niagara systems evaluated for the add-on's particle placer (spawn shapes, particle transforms, renderers, vector fields, user parameters, draw order), plus gameplay cues, bullets and skin effect swaps.
- **Animation data**: notifies, facial expressions and dialogue animations.
- **Textures**: JSON beside each texture with its colour-space facts, lossless float textures as OpenEXR, and block-compressed textures as `.dds` with the game's own data.
- **Pictures**: flat tile thumbnails and head shots, drawn from the mesh and its real materials.
- **Maintenance**: a self-test that counts what the fork depends on in the game files and compares it with the last run (for game updates), finds exports from older game versions, and uses a memory guard on long runs.

## Wuthering Waves 4.0

- **Game tables**: the tables whose layout changed in 4.0 are read again (characters, areas, instance levels, entity templates and quests, which are single files now), and texts split over two parts are joined.
- **Patches**: when several patch folders are installed, files are taken in the game's own order, so an older patch no longer hides a newer file.
- **Characters built from pieces** (such as Carlotta, Denia, Lupa and Zani): the export includes the complete model and every piece.
- **Hair and cloth physics**: a playable character's export includes the physics settings that the add-on's Physics panel needs.
- **Characters**: the new characters with their names, icons and props. Characters without an entry in the role table get their name from the dialogue texts where possible.
- **The mech**: listed under Utilities and shown with its real armour, materials and paint. Exporting it with its body writes `WW_MechDIY.json` (parts, colours and presets), its icons and every part.
- **New Federation**: the new region appears in World assets and Map export. Build map data also indexes the regions a map places.
- **Materials**: shader maps of 4.0 materials are read. Those of older game versions are not.
- **Map export memory**: large worlds need less memory. World indexes are read cell by cell, fewer large cells are read at once, and unused data is cleared as it builds up.
- **Map export speed**: packages that many placements refer to are opened once instead of each time. The materials and textures inside one ground file are read together, and textures already exported are not written again. Character, world asset, thumbnail and shader asset exports and the character list keep opened packages the same way. PNG files are written by a faster encoder (the pixels are the same, the files slightly smaller), the layers of a texture array several at once. Clean Up Old Exports no longer looks up the thumbnails as game textures and checks files on several threads. Distant imposter cards and the far landscape, which the add-on does not use, are left out (`--far-cards` keeps them), and distant cells follow the game's own loading ranges.
- **Map export coverage**: cells much larger than the chosen area are no longer dropped. Their lights, volumes, effects and landmarks in or near the area are kept. Three more kinds of cells are exported: landmarks seen from very far, buildings with their own merged meshes, and those merged meshes.
- **Map export surroundings**: the edge band starts at 1000 m, the distance the add-on shows by default (it was 3000 m).
- **Shared map data**: after a map or location export, the export folder's map lists and world map pictures are updated from the map data folder when they are missing or from an older game version, and the weather list is written again. Weather folders carry the game's English area name.
- **Cancelling a map export** removes the files it had written. Files that were there before stay.
- **Lists and pictures**: a list opens at the top after switching groups, the map opens fitted to its panel, and folders that also hold skeletons, physics assets or textures show their model's picture.

## Changed upstream files

### FModel

- **Main window, Settings and theme**: the Studio's warm dark grey and gold theme applied app-wide, file-type colours aligned with the Studio's category colours, sentence-case labels, plain check boxes in Settings, and the Studio entry in the menu. The window can start hidden while the Studio loads the game files.
- **Explorer**: 3D tile previews are drawn only for tiles on screen (or only under the mouse) through one shared queue, and never while an export runs. This makes the mesh view usable on folders with thousands of meshes.
- **Export**: an "Export chain" action in the right-click menu and the export dialog. Exports always land in an `Exports` folder under the chosen output folder.
- **Game detection**: Wuthering Waves is found by itself, also after its folder moved. Any folder of the installation can be picked by hand, and settings saved by another FModel version are completed.
- **Keys**: for Wuthering Waves the Studio always asks its own address first, so settings left by another FModel version cannot give it outdated keys. A failed download is repeated instead of waiting for the next day. If the game files stay locked, the Studio's start page says so and offers to try again.
- **Images**: saving a texture writes its JSON beside it.

### CUE4Parse

- **FastGeo** (UE 5.x streaming geometry, as Wuthering Waves stores it): the game's scene-proxy flags and extra data are read, so containers read to their end. If one can't be, the reason is kept.
- **Instanced static meshes**: packed instance data read for the game's layout.
- **Texture export**: a chosen target folder, the `.dds` format with the game's own blocks, a JSON per texture, and an existing package JSON is never overwritten by a smaller one.

### Snooper

- **FastGeo** containers are shown as actors in the level viewer, with their override materials and the game's own visibility flags.

## Not included

- No game files: no textures, meshes, tables or icons. Pictures from the game shown in the Studio are read at run time from your own installation and are never distributed.
- No keys for Wuthering Waves in the source. They are fetched automatically.
- No Oodle library. It is taken from your own FModel setup.
