# Resonance Toolkit: Studio, user guide

The Studio takes characters, objects and map areas out of your own copy of Wuthering Waves, ready for the Resonance Toolkit add-on in Blender.

**In a hurry?** Start it and follow **First steps** on the start page. The rest of this guide explains the options.

## Contents

1. [Before you start](#before-you-start)
2. [First start](#first-start)
3. [Coming from version 4.4.4](#coming-from-version-444)
4. [The window](#the-window)
5. [Characters](#characters)
6. [World assets](#world-assets)
7. [Map export](#map-export)
8. [Essentials](#essentials)
9. [Where files go](#where-files-go)
10. [Settings](#settings)
11. [Updates of the Studio](#updates-of-the-studio)
12. [After a game update](#after-a-game-update)
13. [Troubleshooting](#troubleshooting)
14. [Linux](#linux)

## Before you start

You need:

- **Windows 10 or 11** with the [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0). On Linux, see [Linux](#linux).
- **Wuthering Waves installed** from Steam, the Kuro launcher or Epic. The Studio only reads the game's files. It never changes them.
- **An internet connection for the first start.** The Studio then gets the keys of the game files and a small library it needs to open them.
- **The Resonance Toolkit add-on** in Blender, to use what you export.

About 3 GB of free memory is enough for browsing. Exports and large map areas take more.

## First start

1. Unzip the download into its own new folder and start `ResonanceToolkitStudio.exe`.
2. The Studio looks for the game and opens its files. This takes a few seconds, up to a minute on a slow drive.
3. **First steps** on the start page leads you through the rest. Each step has its own button, and the next one is highlighted:
   1. **The game:** where Wuthering Waves is installed. Usually found by itself.
   2. **Where the files go:** your exports folder. At first it is the `Export` folder beside the program; you can choose another one here. In Blender you choose the same folder.
   3. **The files every model needs:** shader textures, lighting, icons and names. **Export them now** takes about 5 minutes and 1.3 GB, once, and again after a game update. Without them, models come out wrong in Blender.
   4. **Your first model:** opens Characters.
   5. **In Blender:** what to press in the add-on.

You can skip these steps. A link at the bottom of the start page brings them back.

The first time you open **Characters** or **World assets**, the list is built from the game files. The page says so; it takes up to a minute and happens again only after a game update.

## Coming from version 4.4.4

Version 4.4.4 was a changed FModel. The new Studio is a program of its own, so it gets its own folder:

1. Unzip it into a **new** folder, not over the old one.
2. Start it. It takes over your game folder, exports folder, lists and favourites.
3. Look at **Exports folder** in **Settings**. If it lies inside the old Studio's folder (`Output\Exports`), your exports are in there: **don't delete the old folder** before you have moved them. To move them, close the Studio, move the `Exports` folder, start the Studio, and choose the new place in **Settings**. Choose it in the Blender add-on too.
4. You can then delete the old Studio's folder.

You don't have to export anything again. An FModel you installed yourself keeps its own settings; the Studio doesn't use or change it.

## The window

The start page and four pages, on the buttons at the top:

| Page | Shortcut | For |
|---|---|---|
| Characters | Ctrl+1 | playable characters, NPCs, monsters, weapons, vehicles, mechs, gliders and wings |
| World assets | Ctrl+2 | single scene meshes: props, buildings, plants, rocks and more |
| Map export | Ctrl+3 | whole areas of the open world or an interior |
| Essentials | Ctrl+4 | the files every model needs, pictures for the add-on and checks after a game update |

Ctrl+0 goes back to the start page, and Ctrl+F jumps to the search box of the page. Every page shows you around the first time. **Show me around** (F1) does it again.

**3D view:** drag to turn, right-drag to move, and use the wheel to zoom. The arrow button at the top right opens a larger view.

**Exporting several things:** you don't have to wait for an export to end. Pick the next one and press **Export** again: it goes into the queue, and exports run one after another. **Queue** at the top shows the progress, stops or removes each one, and opens its folder. **Cancel** on a page stops the export that is running there.

**How much it writes:** the line above **Export** says about how much the export will write and how much room your drive has. It is an estimate. Files you already have don't count.

## Characters

Browse by group on the left: **Characters**, **Monsters**, **NPCs**, **Weapons & Props**, **Utilities** (vehicles, mechs, gliders and wings) and **Miscellaneous**.

- **Pick an entry** to see its portrait, its parts and the 3D view. Hold Ctrl or Shift to pick several. Skins are in the **Version** drop-down, not separate tiles.
- **NPC looks** are shown assembled from their parts and dyed in their colours, as in the game.
- **Characters built from parts** (a full body plus swappable pieces) export with the full model and all parts. You can switch the preview to a single part.
- **Weapons** are listed once. A sword's scabbard and a pair of gauntlets export together with the weapon.
- **Filters** narrow the grid to exported entries, out-of-date exports or new entries. A star marks a favourite.

**Export options**, above the Export button:

| Option | At first | What it adds |
|---|---|---|
| **Body model, materials and textures** | on | the character itself. Also the hair and cloth physics settings, when the game has any |
| **Attachments, weapon and buff effects** | on | props, the weapon and the effects of buffs |
| **All animations** | **off** | every game animation with its effects and expressions. Tick it if you want to animate. It takes several minutes |
| **Dialogue animations** | off | the character's story scenes. Hundreds of clips |

The details show whether an entry was exported already. "Out of date" means that the game was updated since then, so export it again.

**Delete exported** (or the Delete key) removes a model from your exports folder. The Studio first says how many files go and how many stay:

- Files that another export, a map or the add-on's shared files may need always stay.
- The files go to the Recycle Bin, so you can take them back. On a drive without a Recycle Bin they are deleted for good, and the question says so.
- The model stays in the list with its name and icon, and you can export it again.
- Blender scenes that use the model lose its textures, unless you packed them into the `.blend` file.

Several selected entries can be deleted at once. A model exported with version 4.4.4 may leave a few more files behind, because older exports did not note down everything they wrote.

## World assets

Scene meshes, sorted by **purpose** on the left: props, buildings, structure, roads, trees and plants, rocks and ground, water, lights and signs, effect meshes, sky and weather, cutscene props, and more. Above the categories you can narrow by **region**, and inside a category by **area**.

- Each tile shows a picture of the mesh in its own colours. A gold tick marks a mesh you have exported, a star a favourite.
- Meshes that belong to one set (pieces of the same building style, for example) are grouped. **Select kit** picks all of them.
- **Filters** cover style set, size, kit pieces, interactive meshes, meshes not exported yet, and more.
- **Open exported** opens the mesh's folder in your exports folder.

**Export** writes the mesh with its materials, textures and the JSON files the add-on reads, plus a small picture for the add-on's asset library.

Some materials can't be shown exactly in the preview. See-through layers are left out, and ice and water get a plain colour. The export itself is complete.

## Map export

Export a whole area: its placed meshes, lights and effects, as a map file the add-on rebuilds in Blender.

1. **Map data:** the first time, press **Build map data**. This reads the game's world layout once and takes a few minutes. Build it again after a game update.
2. **Pick a map** (open world, or an interior under Locations). The game's own world map is shown as the background.
3. **Choose the area:** drag a box, or set a centre and radius. **Select whole region** takes a whole region.
4. **Choose what to include:** meshes, materials and textures, distant meshes and terrain, animated objects, gameplay entities (NPCs, chests and so on), map marks, effects.
5. **Choose the detail:** a LOD is a version of a model, and the higher its number, the simpler it is, for the distance. Take the full models only (**LOD0 only**) or the simpler ones too (**All LODs**), and the largest texture size.
6. **Edge band** sets how far around your area the distant buildings and the ground reach. 1000 m fits the add-on's own setting. More takes longer and needs more disk space.
7. Press **Export**. The job goes to the shared queue.

Map exports can be large. Start with a small area, about 250 by 250 metres, to see how long it takes. **Estimate** says how much the area holds.

**Scene effects** (light beams in windows, waterfalls, dust) come with every map and interior export, unless **Meshes, materials and textures** is unticked. To see them in Blender, turn on **Map Effects** in the add-on before you import the map. For a map exported with an older version, export it again; files you already have are kept, so this is quicker than the first time.

**Cancelling** an export removes the files it had written so far. Files from earlier exports stay. If an export stops by itself, its files are kept, so the next try goes faster.

## Essentials

- **Shader assets and tables:** the shared files every model needs in Blender. What is missing in your exports folder, or older than the last game update, is already ticked: just press **Export**. The Studio brings the list of these files with it and uses the one of your installed add-on when it finds it. For a portable Blender, press **Change…** and choose `shader_assets.json` in the add-on's `data` folder. Two of the parts are not textures:
  - **Add-on icons:** the game's icons for the add-on's panels, as small pictures.
  - **Model names:** the model, monster and weapon name lists the add-on uses, with the icons of the exported models and of all bikes, mechs and accessories. Takes a few minutes.
- **Thumbnails:** pictures of your exported models for the add-on's model library. Run it again after you export more; pictures you already have are skipped. Untick **Only models you have exported** to draw every model of the ticked groups at once. That is several thousand pictures and takes the better part of an hour, but you can stop and go on later.
- **After a game update:** **Check now** tests whether the Studio still understands the game's files. See [After a game update](#after-a-game-update).
- **Clean up old exports…** moves exports from older game versions aside, so they don't mix with new ones.
- **Rebuild timings…** reads again when each effect of an animation starts. Use it when the add-on says that a clip has no effect data.

## Where files go

Everything is written under:

```
<your exports folder>\Client\Content\Aki\...
```

The folders inside follow the game's own layout, which is what the add-on expects. In the add-on, choose the same exports folder.

You see the folder at **Export into** above the Export button and in **Settings**, and can change it in both places. **Exports folder** at the top opens it. If you keep the `Export` folder beside the program, **don't delete the program folder** without moving `Export` out first. Updates leave it alone. **Map export** uses the same folder unless you choose another one on its page.

If the folder is on a drive that isn't connected, the Studio says so and waits. It never switches to another folder by itself.

Exports from different pages share these folders. A mesh exported from World assets and the same mesh inside a map export are the same files, written once.

## Settings

**Settings** at the top has the game folder, the exports folder, the language of the names, the preview pictures, how often the Studio asks for new keys, and how often it looks for a new version.

**Log** at the top shows what the Studio did. **Problems** shows only what went wrong, and **Copy** puts it on the clipboard for a bug report.

The settings, lists and logs are kept in `%APPDATA%\ResonanceToolkitStudio` and `%LOCALAPPDATA%\ResonanceToolkitStudio`, apart from the program, so they stay when you update or move it.

## Updates of the Studio

Once a day the Studio looks for a new version on its GitHub page. When there is one, **Update to …** appears at the top. Press it to read what is new.

- **Download and install** gets the new version. You can keep working meanwhile.
- **Restart now** puts it in place at once. Otherwise that happens when you close the Studio.
- **Skip this version** hides it until the next one.

Your settings and exports stay. If a file can't be replaced, for example because another program has it open, the old version is put back and the Studio tells you.

In **Settings** you can turn the daily look off and look by hand.

## After a game update

1. Let the game finish updating, then start the Studio. It notices the new version.
2. Open **Essentials** and export what is ticked.
3. Press **Check now**. The report lists what changed: files that no longer open, things that moved, and new content.
4. The lists of Characters and World assets are built again the first time you open them.
5. In **Map export**, build the map data again.
6. Use **Clean up old exports…** if you want to keep old and new exports apart. Entries exported from the old version show as "Out of date".

If **Check now** reports problems, the Studio may need an update for the new game version. Pictures and lists may be incomplete until then.

## Troubleshooting

- **Models look wrong or grey in Blender.** Export the files every model needs: **Essentials**, then **Export**.
- **Blender finds no animations.** Export the character again with **All animations** ticked.
- **Blender shows no Physics panel for a character.** The character was exported with a version before 4.4.4-wuwa.4. Export it again with **All animations** off, into the same folder, then select its armature in Blender. You don't have to import it again.
- **The start page says that the game files are still locked.** The Studio could not get the right keys. Check your internet connection and firewall, then press **Try again**. After a game update it can take a while until the new keys are available.
- **A few archives stay closed** (Settings shows, for example, "467 of 470 archives open"). That is normal.
- **An export ends with problems.** The message says how many files are missing and, if it is known, why: the drive is full, the folder can't be written to, or another program has the file open. The details are in **Log**.
- **A picture looks wrong.** Pictures are drawn without the game's full shaders. The exported files are what matter for Blender.
- **The Studio doesn't start.** Install the [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0), the x64 version.

**Found a bug?** Please report it [here](https://github.com/nytsjared/resonance-toolkit-studio/issues). Say what you exported and which options were ticked, and add the lines from **Log**.

This is a fan project and is not made by or affiliated with Kuro Games or the FModel team. It contains no game files.

## Linux

The Studio runs on Linux through Proton. `resonance-studio.sh`, beside `ResonanceToolkitStudio.exe`, sets everything up. Open a terminal in the Studio's folder and run:

```
bash resonance-studio.sh
```

You need a 64-bit PC, bash, Python 3.10 or newer, and your graphics drivers. Nothing is installed on the system. The first start downloads the .NET Desktop Runtime, and umu-launcher and GE-Proton when they are missing. The Studio's own Wine prefix and .NET are in `~/.local/share/resonance-studio`; umu-launcher keeps its runtime in `~/.local/share/umu` and puts GE-Proton with Steam's other compatibility tools. The game's prefix and files are not changed.

The game is found in your Steam libraries. If it is somewhere else, choose its folder in the Studio, or name it at the start: `WUWA_DIR="/path/to/Wuthering Waves" bash resonance-studio.sh`.

Good to know:

- **Delete exported** cannot use the Recycle Bin. Wine asks first, then the files are deleted for good.
- **Updates:** installing one from inside the Studio has not been tested on Linux. Unzipping the new version yourself is the safe way.
- To start over, delete `~/.local/share/resonance-studio`. Your exports are not in there, unless you chose a folder inside it.
