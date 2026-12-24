# Changes

## 5.0.0

The Studio is a program of its own now. Until version 4.4.4 it was a window inside a changed FModel.

**New**

- **Its own program:** `ResonanceToolkitStudio.exe`. FModel's explorer is no longer part of it, and an installed FModel is neither needed nor changed. The first start takes over the game folder, exports folder, lists and favourites of version 4.4.4.
- **First steps:** the start page leads from the game to the first model in Blender. It also exports the files every model needs, which were easy to miss before.
- **Show me around:** every page explains itself the first time, and again with F1.
- **Several exports at once:** Export stays usable while an export runs. The next ones wait in the queue.
- **Size before exporting:** the line above Export says about how much will be written and how much room the drive has.
- **Delete exported:** removes a model from the exports folder, with the files only it needs. They go to the Recycle Bin.
- **Updates:** the Studio finds new versions on its GitHub page and installs them when you say so.
- **Settings and Log pages** of its own.
- **Hair and cloth physics for more models:** monsters, NPCs, weapons, props and a few world assets now export with their physics settings too, when the game has any. Before, only playable characters did. Export a model again to add them.
- **Thumbnails:** a new option draws only the models you have exported, which takes seconds instead of the better part of an hour. The numbers on the page now stay up to date after an export.

**Faster**

- The character list and the mesh list are built in less time after a game update, and read far less from the drive.
- Large files are read when something in them is used, not when they are only looked up.
- The download and the program folder are smaller, because nothing is in them twice.

**Fixed**

- An export that lost files says so, with the reason where it is known. Before, it was reported as finished.
- The exports folder is never replaced by another one when its drive is not connected.
- The Map export page follows the exports folder in Settings.
- Every map and interior export now lists all its textures. Before, the list was missing at full texture size, and interiors are always exported at full size. In Blender, some walls and arches came in white.
- Every map and interior export now brings the files for its scene effects, such as light beams in windows, waterfalls and dust. Before, the add-on's **Map Effects** switch had nothing to show.
- Weapon exports now bring the pose the game shows when the weapon is drawn: its animation blueprint and the clips that hold it open or closed. The add-on's **Attach Weapon** uses them. Before, many weapons stayed in their resting pose.
- The details show "Exported" right after an export, and export dates are read correctly on every Windows language.
- The 3D preview is still there when you come back to a page.
- The 3D preview shows NPCs and monsters with all their parts. Before, some had no head or hair there. Their export was complete.
- Pictures of animals, robots and other small or unusual models show the whole head. Before, some were a close-up of a cheek or a chest. This goes for the tiles and for the add-on's pictures.
- About 370 more NPCs and monsters have their names from the game, the festival cubes among them. Many passers-by have no name in the game; they keep their file name.

**Same as in 4.4.4-wuwa.5:** what is exported, apart from the map, weapon and physics additions above, and the layout of the files. Exports of both versions can share one folder.

## What is in the source

- **Studio** is new. Taken over from FModel (GPL-3.0) and changed: finding the game through Steam, parts of the control styles and the bug icon; from EMIL's fork of FModel (GPL-3.0): the drawing of the mesh preview pictures.
- **WuwaExtract.Core** and **WuwaExtract.Cli** are the same as in version 4.4.4, except that the command line reads the keys from the new Studio's settings (`--keys-from-studio`), thumbnails can be drawn for exported models only (`--exported`) and show the whole head of small and unusual models, more models are named from the game's tables, and every export notes down which files it wrote, for **Delete exported**.
- **CUE4Parse** is a changed copy, based on commit `85495b5e`. Every changed file is marked with a `WuWa` comment. The changes:
  - **FastGeo** (streaming geometry, as Wuthering Waves stores it): the game's scene-proxy flags and extra data are read, so containers read to their end.
  - **Instanced static meshes:** packed instance data read for the game's layout.
  - **Materials:** shader maps of the game's 4.0 materials are read.
  - **Texture export:** a chosen target folder, the `.dds` format with the game's own blocks, a JSON per texture, a faster PNG writer, and an existing package JSON is never overwritten by a smaller one.
  - **Reading:** the second file of a package is read when its first object is used, and the list of archives is put in order once instead of at every lookup.
  - Its tests and sample program are left out.

## Not included

- No game files: no textures, meshes, tables or icons. Pictures from the game shown in the Studio are read at run time from your own installation and are never distributed.
- No keys for Wuthering Waves. They are fetched automatically.
- No Oodle library. It is downloaded on the first start.
