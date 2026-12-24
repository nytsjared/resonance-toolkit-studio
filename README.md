<p align="center"><img src="docs/icon.png" width="128" alt="Resonance Toolkit icon"></p>

# Resonance Toolkit: Studio

**My modified version of [FModel](https://github.com/4sval/FModel), building on the Wuthering Waves fork by EMIL.** It exports Wuthering Waves characters, weapons, bikes, mechs, scene meshes and map areas from your own copy of the game, ready for the [Resonance Toolkit](https://github.com/nytsjared/resonance-toolkit) add-on for Blender.

It is a fan project. It is not made by or affiliated with the FModel team or Kuro Games.

## What it does

- **Characters:** playable characters, NPCs, monsters, weapons, bikes, mechs, gliders and wings, with pictures, parts and a 3D view.
- **World assets:** single scene meshes, sorted by purpose, region and area.
- **Map export (Beta):** a chosen area of the open world, or an interior.
- **Essentials:** the shared textures, tables, names, icons and pictures the add-on needs, and checks after a game update.

FModel's own window is still there as the explorer. How to use everything: [GUIDE.md](GUIDE.md). What this version changes: [CHANGES.md](CHANGES.md).

## Install

You need Windows 10 or 11 (64-bit), the [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0) and an installed copy of Wuthering Waves.

1. Download the zip from [Releases](https://github.com/nytsjared/resonance-toolkit-studio/releases) and unzip it into its own folder, not over a stock FModel.
2. Start `FModel.exe`. It looks for the game in Steam, the Kuro launcher and Epic; otherwise choose the game folder.
3. On the Characters page, **Export into** shows where the files go; the folder button beside it changes it. In the add-on, choose the same folder.

There is no automatic update. New versions appear on the Releases page (Help ▸ Resonance Toolkit: Studio releases). Its settings are its own: a stock FModel on the same PC keeps its settings, and nothing in them can stop the Studio from opening the game.

## Problems and questions

Please report them to me [here](https://github.com/nytsjared/resonance-toolkit-studio/issues), not to the FModel team: they can't help with this version.

## Build it yourself

You need the .NET 10 SDK, and CMake with the Visual Studio C++ tools for the small library that reads compressed animations.

```
dotnet build FModel -c Release -o FModel/bin
```

The build stops with a message when that library is missing. More for developers: [WUWA_INTEGRATION.md](WUWA_INTEGRATION.md).

## Use of AI

Most of the programming that this version adds to FModel was done by Claude, an AI model by Anthropic, under my direction. I made the decisions and tested the app. This is about the additions listed in [CHANGES.md](CHANGES.md), not about FModel, CUE4Parse or Snooper themselves.

## Credits

- [FModel](https://github.com/4sval/FModel) by 4sval and its contributors, the app this is built on. If it is useful to you, consider [supporting them](https://fmodel.app/donate).
- [CUE4Parse](https://github.com/FabianFG/CUE4Parse), which reads the game archives, and [Snooper](https://github.com/FModel/Snooper), the 3D viewer.
- EMIL, for the earlier Wuthering Waves fork of FModel.
- Further libraries and their licences: [NOTICE](NOTICE).

Based on FModel commit `e952f6c3` (31 October 2026), CUE4Parse `85495b5e` and Snooper `9d44219c`. Modified in 2026; changed files are marked with "WuWa" comments.

## Licence

[GPL-3](LICENSE), the same as FModel, for the original and the new code. The source of each release is in this repository.

No game files are included. Pictures shown in the app are read from your own installation while it runs. The Oodle library is not included either.

Wuthering Waves is a trademark of its owners.
