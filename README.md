<p align="center"><img src="docs/icon.png" width="128" alt="Resonance Toolkit icon"></p>

# Resonance Toolkit: Studio

It exports Wuthering Waves characters, weapons, bikes, mechs, scene meshes and map areas from your own copy of the game, ready for the [Resonance Toolkit](https://github.com/nytsjared/resonance-toolkit) add-on for Blender.

From version 5 on, the Studio is a program of its own. It no longer contains FModel, doesn't need it, and doesn't touch an FModel you have installed.

It is a fan project. It is not made by or affiliated with Kuro Games or the FModel team.

## What it does

- **Characters:** playable characters, NPCs, monsters, weapons, bikes, mechs, gliders and wings, with pictures, parts and a 3D view.
- **World assets:** single scene meshes, sorted by purpose, region and area.
- **Map export (Beta):** a chosen area of the open world, or an interior.
- **Essentials:** the shared textures, tables, names, icons and pictures the add-on needs, and checks after a game update.

How to use everything: [GUIDE.md](GUIDE.md). What is new: [CHANGES.md](CHANGES.md).

## Install

You need Windows 10 or 11 (64-bit), the [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0) and an installed copy of Wuthering Waves.

1. Download the zip from [Releases](https://github.com/nytsjared/resonance-toolkit-studio/releases) and unzip it into its own new folder.
2. Start `ResonanceToolkitStudio.exe`. It finds the game from Steam, the Kuro launcher or Epic by itself; otherwise choose the game folder.
3. Follow **First steps** on the start page. They take you from the game to your first model in Blender.

**On Linux:** unzip it the same way and run `bash resonance-studio.sh` in that folder. See [Linux](GUIDE.md#linux).

**Coming from version 4.4.4?** Don't unzip it over the old folder. The new Studio takes over your game folder, exports folder, lists and favourites on its first start. See [Coming from version 4.4.4](GUIDE.md#coming-from-version-444).

**Updates:** the Studio looks for a new version once a day and shows it at the top. It downloads and installs one only when you press the button.

## Problems and questions

Please report them [here](https://github.com/nytsjared/resonance-toolkit-studio/issues). **Report a Studio bug** on the start page opens the same page.

## Build it yourself

You need the .NET 10 SDK, and CMake with the Visual Studio C++ tools for the small library that reads compressed animations.

```
dotnet build Studio -c Release -o build
```

The build stops with a message when that library is missing.

| Folder | What it is |
|---|---|
| `Studio` | the program: its window, pages, settings and updates |
| `WuwaExtract.Core` | reads the game's tables, characters, maps and effects, and writes the exports |
| `WuwaExtract.Cli` | `wuwa_extract.exe`, the same exports from the command line; the Map export page runs it |
| `CUE4Parse` | opens the game archives (a changed copy, see [CHANGES.md](CHANGES.md)) |

## Use of AI

Most of the programming was done by Claude, an AI model by Anthropic, under my direction. I made the decisions and tested the app. This is about the Studio itself, not about CUE4Parse and the other libraries.

## Credits

- [CUE4Parse](https://github.com/FabianFG/CUE4Parse), which reads the game archives.
- [FModel](https://github.com/4sval/FModel) by 4sval and its contributors. The Studio began as a part of it, and a few pieces of its code are still in use. If FModel is useful to you, consider [supporting them](https://fmodel.app/donate).
- EMIL, for the earlier Wuthering Waves fork of FModel.
- Further libraries and their licences: [NOTICE](NOTICE).

## Licence

[GPL-3](LICENSE). The source of each release is in this repository.

No game files are included. Pictures shown in the app are read from your own installation while it runs. The Oodle library is not included either.

Wuthering Waves is a trademark of its owners.
