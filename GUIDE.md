# Resonance Toolkit: Studio, user guide

The Studio takes characters, objects and map areas out of your own copy of Wuthering Waves, ready for the Resonance Toolkit add-on in Blender. It is a window inside a modified FModel.

**In a hurry?** Do [First start](#first-start), then export one character and the Essentials. The rest of this guide explains the options.

## Contents

1. [Before you start](#before-you-start)
2. [First start](#first-start)
3. [The Studio window](#the-studio-window)
4. [Characters](#characters)
5. [World assets](#world-assets)
6. [Map export](#map-export)
7. [Essentials](#essentials)
8. [Where files go](#where-files-go)
9. [After a game update](#after-a-game-update)
10. [FModel's own explorer](#fmodels-own-explorer)
11. [Troubleshooting](#troubleshooting)

## Before you start

You need:

- **Windows 10 or 11** with the [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0).
- **Wuthering Waves installed** from Steam, the Kuro launcher or Epic. The Studio only reads the game's files. It never changes them.
- **An internet connection for the first start.** FModel then downloads a small library it needs to open the game's files.
- **The Resonance Toolkit add-on** in Blender, to use what you export.

About 3 GB of free memory is enough for browsing. Building the character list for the first time, and large map exports, take more.

## First start

1. Start `FModel.exe`. The Studio looks for Wuthering Waves in Steam, the Kuro launcher and Epic. If it finds the game, it's selected for you; otherwise pick the game folder yourself. Any folder of the game's installation works.
2. The encryption keys are fetched automatically. If that fails, the start page says so: check your internet connection and press **Try again**.
3. The Studio opens on its own while the game files load. A loading ring shows the progress. You can start when it is gone.
4. On the Characters page, **Export into** at the bottom right shows where the files go. At first that is `Output\Exports` beside `FModel.exe`. To change it, press the folder button beside the path. You can also set the **Output directory** in FModel's own window (menu **Settings**); the files then go to an `Exports` folder inside it. See [Where files go](#where-files-go).

The first time you open **Characters**, the Studio builds the character list. This takes a few minutes and happens again only after a game update.

![The start page with its four mode cards](docs/images/ST-2.png)

## The Studio window

The Studio has a start page and four modes:

| Mode | Shortcut | For |
|---|---|---|
| Characters | Ctrl+1 | playable characters, NPCs, monsters, weapons, vehicles, mechs, gliders and wings |
| World assets | Ctrl+2 | single scene meshes: props, buildings, plants, rocks and more |
| Map export | Ctrl+3 | whole areas of the open world or an interior |
| Essentials | Ctrl+4 | shader textures, add-on pictures and checks after a game update |

The start page also has **Start FModel in Resonance Toolkit: Studio**; untick it if you'd rather start in FModel's explorer.

Ctrl+0 goes back to the start page, and Ctrl+F jumps to the current mode's search box. From FModel's own window, **Resonance Toolkit: Studio** (Ctrl+Shift+W) opens the Studio.

Every mode has the same layout: categories on the left, a grid of tiles in the middle, and an inspector with a 3D view on the right.

**3D view:** drag to turn, right-drag to move, and use the wheel to zoom. The arrow button at the top right opens a larger view.

**Export queue:** pressing Export in any mode adds a job to one shared queue. The **Queue** button at the top right of the header shows how many jobs are waiting and opens the list. Jobs run one at a time, each shows its progress and can be cancelled, so you can keep browsing meanwhile.

## Characters

Browse by group on the left: **Characters**, **Monsters**, **NPCs**, **Weapons & Props**, **Utilities** (vehicles, mechs, gliders and wings) and **Miscellaneous**.

- **Pick an entry** to see its portrait, its parts and the 3D view. Skins are in the **Version** drop-down, not separate tiles.
- **NPC looks** are shown assembled from their parts and dyed in their colours, as in the game.
- **Characters built from parts** (a full body plus swappable pieces) show the full model by default. You can switch the preview to a single part.
- **Weapons** are listed once. A sword's scabbard and a pair of gauntlets export together with the weapon.
- **Filters** narrow the grid to exported entries, out-of-date exports or new entries. A star marks a favourite.

**Export options**, above the Export button:

| Option | At first | What it adds |
|---|---|---|
| **Body model, materials and textures** | on | the character itself |
| **Attachments, weapon and buff effects** | on | props, the weapon and the effects of buffs |
| **All animations** | **off** | every game animation with its effects and expressions. Tick it if you want to animate. It takes several minutes |
| **Dialogue animations** | off | the character's story scenes. Hundreds of clips |

The inspector shows whether an entry was exported already. "Out of date" means that the game was updated since then, so export it again.

![The Characters page with one character chosen, the export options and the Export button](docs/images/ST-1.png)

## World assets

Scene meshes, sorted by **purpose** on the left: props, buildings, structure, roads, trees and plants, rocks and ground, water, lights and signs, effect meshes, sky and weather, cutscene props, and more. Above the categories you can narrow by **region**, and inside a category by **area**.

- Each tile shows a picture of the mesh in its own colours. A gold tick marks a mesh you have exported, a star a favourite.
- Meshes that belong to one set (pieces of the same building style, for example) are grouped.
- **Filters** cover style set, size, kit pieces, interactive meshes, meshes not exported yet, and more.
- **Open exported** opens the mesh's folder in your Exports folder. **Go to folder** shows it in FModel's explorer.

**Export** writes the mesh with its materials, textures and the JSON files the add-on reads, plus a small picture for the add-on's asset library.

Some materials can't be shown exactly in the preview. See-through layers are left out, and ice and water get a plain colour. The export itself is complete.

![World assets with the Props category open](docs/images/ST-3.png)

## Map export

Export a whole area: its placed meshes, lights and effects, as a map file the add-on rebuilds in Blender.

1. **Map data:** the first time, press **Build map data**. This reads the game's world layout once and keeps it in the map data folder (by default your output folder). Build it again after a game update.
2. **Pick a map** (open world or an interior). The game's own world map is shown as the background.
3. **Choose the area:** drag a box, or set a centre and radius. **Select whole region** takes a whole region.
4. **Choose what to include:** meshes, materials and textures, distant meshes and terrain, animated objects, gameplay entities (NPCs, chests and so on), map marks, effects.
5. **Choose the detail:** a LOD is a version of a model, and the higher its number, the simpler it is, for the distance. Take the full models only (**LOD0 only**) or the simpler ones too (**All LODs**), and the largest texture size.
6. **Edge band** sets how far around your area the distant buildings and the ground reach. 1000 m fits the add-on's own setting. More takes longer and needs more disk space.
7. **Only missing or changed** skips files already exported.
8. Press **Export**. The job goes to the shared queue.

Map exports can be large. Start with a small area to see how long it takes.

**Cancelling** an export removes the files it had written so far. Files from earlier exports stay. If an export stops by itself, its files are kept, so the next try goes faster.

![Map export with a small box on the map](docs/images/ST-4.png)

## Essentials

- **Shader assets and tables:** the shared textures the add-on's shaders use. Export them once, and again after a game update. The parts that are ticked at first are the ones you need. Beside each part you can see whether it is already in your export folder, and a part that is missing or from before the last game update is ticked for you. The Studio finds the add-on's list by itself once the add-on is installed in Blender. If it doesn't, for example with a portable Blender, press **Change…** and choose `shader_assets.json` in the add-on's `data` folder. The usual place is `%APPDATA%\Blender Foundation\Blender\5.3\extensions\user_default\ww_setup\data`. Two of the parts are not textures:
  - **Add-on icons:** the game's icons for the add-on's panels, as small pictures. Takes a few seconds.
  - **Model names:** the model, monster and weapon name lists the add-on uses, with the icons of the exported models and of all bikes, mechs and accessories. Takes a few minutes.
- **Thumbnails:** pictures of your exported models for the add-on's model library.
- **After a game update:** **Check now** tests whether the Studio still understands the game's files. See [After a game update](#after-a-game-update).
- **Clean up old exports…** moves exports from older game versions aside, so they don't mix with new ones.
- **Rebuild timings…** reads again when each effect of an animation starts. Use it when the add-on says that a clip has no effect data.

![The Essentials page with the parts a new user needs ticked](docs/images/ST-5.png)

## Where files go

Everything is written under:

```
<the folder shown at Export into>\Client\Content\Aki\...
```

The folders inside follow the game's own layout, which is what the add-on expects. Point the add-on at the folder shown at **Export into**, usually called `Exports`.

**Map export** has its own **Output folder** in its settings and remembers it. If you change the folder on the Characters page, change it there too, so that everything stays together.

Exports from different modes share these folders. A mesh exported from World assets and the same mesh inside a map export are the same files, written once.

## After a game update

1. Let the game finish updating, then start FModel. The Studio notices the new version.
2. Open **Essentials** and press **Check now**. The report lists what changed: files that no longer open, things that moved, and new content.
3. The character list and the world-asset catalog rebuild on their own the first time you open them.
4. In **Map export**, build the map data again.
5. Use **Clean up old exports…** if you want to keep old and new exports apart. Entries exported from the old version show as "out of date".

If **Check now** reports problems, the Studio may need an update for the new game version. Look for a [new release](https://github.com/nytsjared/resonance-toolkit-studio/releases). Pictures and lists may be incomplete until then.

## FModel's own explorer

FModel's explorer is still there behind the Studio. It's built when you first need it (for example through **Go to folder**), so the Studio starts faster. It works as in the original FModel, with these additions:

- **Export chain** in the right-click menu: exports a package and everything it references, in the add-on's layout.
- 3D tile previews are drawn only for the tiles on screen, or only under the mouse, so large mesh folders stay smooth.
- The colours match the Studio.

## Troubleshooting

- **Blender finds no animations.** Export the character again with **All animations** ticked.
- **Blender shows no Physics panel for a character.** The character was exported with a version before 4.4.4-wuwa.4. Export it again with **All animations** off, into the same folder, then select its armature in Blender. You don't have to import it again.
- **The Studio stays on the loading ring.** The game files are still loading, which can take a minute on a slow drive. If something is wrong, the start page says what it is, with buttons to try again or choose another game folder.
- **"The game files are still locked".** The Studio could not get the right keys. Check your internet connection and firewall, then press **Try again**. After a game update it can take a while until the new keys are available. Version 4.4.4-wuwa.1 shows "There is no game file with the path ... db_role.db" instead: install the newest version.
- **Characters list is empty or old.** Close the Studio and open Characters again; the list rebuilds after a game update.
- **A picture looks wrong.** Pictures are drawn without the game's full shaders. The exported files are what matter for Blender.
- **Exports go to the wrong place.** Check **Export into** at the bottom right of the Characters page and change it with the folder button beside it. The **Output directory** in FModel's own window (menu **Settings**) sets it too: exports then go into its `Exports` folder. For maps, check **Output folder** on the Map export page.

**Found a bug?** Please report it [here](https://github.com/nytsjared/resonance-toolkit-studio/issues), not to the FModel team: they can't help with this version. Say what you exported and which options were ticked, and add the messages from the log in FModel's own window.

This is a fan project and is not made by or affiliated with the FModel team or Kuro Games. It contains no game files.
