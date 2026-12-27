# MapPorter: GMod maps as native s&box maps

MapPorter converts a Garry's Mod map (`.bsp`) into real s&box assets inside your own s&box project: a scene, meshes,
materials, models, sounds, working doors and buttons, and the lighting that was baked into the GMod map. People who play the
converted map don't need Garry's Mod.

MapPorter is an unofficial community tool. It isn't made or endorsed by Facepunch or Valve.

- [Download](#download)
- [What you need](#what-you-need)
- [Why you convert twice](#why-you-convert-twice)
- [Command line](#command-line)
- [Commands](#commands)
- [Options](#options)
- [Examples](#examples)
- [What gets converted](#what-gets-converted)
- [Troubleshooting](#troubleshooting)
- [Build it yourself](#build-it-yourself)

## Download

**[Download MapPorter.exe](https://github.com/agent20054/S-Box-MapPorter/releases/latest/download/MapPorter.exe)** (64-bit
Windows). There is nothing to install: drag a map's `.bsp` onto it to start. Windows may warn you about an unknown publisher,
because the exe isn't signed. Older versions and release notes are on the
[releases page](https://github.com/agent20054/S-Box-MapPorter/releases).

## What you need

- Windows, with **Garry's Mod** and **s&box** installed through Steam. MapPorter finds both by itself.
- An **s&box project** to put the map in. Create one in the s&box editor if you don't have one.
- The **map's `.bsp` file**. Workshop maps are packed inside a `.gma` file, so extract that first, for example with `gmad.exe`
  from Garry's Mod's `bin` folder.
- The **content the map uses**. If the Workshop page lists required addons, subscribe to them and let Garry's Mod download
  them. MapPorter reads them from there. Without them, some models and textures will be missing.

If the map came with its own `materials`, `models` or `sound` folders, keep them next to the `maps` folder:

    my_map/
        maps/my_map.bsp
        materials/...
        models/...
        sound/...

MapPorter looks in the folder above `maps` for anything the map needs. You can drag the whole `my_map` folder onto the exe too.

## The lighting comes from GMod

MapPorter copies the light that was compiled into the GMod map, together with its reflections and glows, and draws it the way
Garry's Mod does. There is nothing to bake in s&box, so you only convert once. A map you converted before v142 has to be
converted again to get this lighting.

## Command line

    MapPorter.exe <command> <map.bsp or folder> [options]

Put quotes around any path that contains a space or an `&`, such as `"C:\Users\You\Documents\s&box projects\my_project"`.
If you leave out the command, MapPorter asks you what to do.

### Options in the MapPorter window

You can use every option when you double-click `MapPorter.exe` too. Type your answer, then the options after it. Each step
lists the ones that fit it in brackets, but any step takes any option. For example, to convert with a fresh file list:

    Choose 1, 2, 3 or 4
      [--reindex] [--no-workshop] ...: 1 --reindex

And to use the last project, without the map's colour grading:

    A number, or the path of the project's folder (Enter for my_project)
      [--no-color-correction] ...: --no-color-correction

## Commands

| Command | What it does |
|---|---|
| `bake` | Converts the map into your s&box project. This is choice 1 in the menu. |
| `scan` | Changes nothing. Lists what the map needs, where each part was found, and what is missing. This is choice 2 in the menu. |
| `props` | Converts models into s&box props with physics, without the map. Give it a folder with a `models` folder in it, or a `.bsp` to take every model that map uses. This is choice 3 in the menu. |
| `pack` | Doesn't convert. Packs the map and the content it needs into one `.gma` in `garrysmod/addons`, for people who play it through s&box's own Garry's Mod mount. Players then do need Garry's Mod. This is choice 4 in the menu. |

## Options

### Where things are

You only need these if MapPorter doesn't find something, or finds the wrong one.

| Option | What it does | If you leave it out |
|---|---|---|
| `--project <folder>` | The s&box project to write to: the folder with the `.sbproj` file in it. Used by `bake` and `props`. | It asks. When you give a command, it uses the last project you picked, or your only project. |
| `--gmod <folder>` | Your Garry's Mod install: the `GarrysMod` folder that contains `garrysmod`. | Found through Steam. |
| `--sbox <folder>` | Your s&box install: the folder with `sbox-dev.exe`. MapPorter finds it by itself. | Found through Steam. |
| `--workshop <folder>` | The folder with your GMod Workshop addons, normally `steamapps/workshop/content/4000`. | Taken from the Steam library Garry's Mod is in. |

### Extra content

| Option | What it does | If you leave it out |
|---|---|---|
| `--content <folder>` | Also looks for materials, models and sounds in this folder, such as an extracted content pack. Use it more than once for several folders. These come before Workshop addons and Garry's Mod's own files. | Only the map, its folder, your Workshop addons and Garry's Mod are searched. |
| `--no-workshop` | Ignores your Workshop addons. This is faster, and shows what the map needs without them. | Workshop addons are used. |
| `--cache <folder>` | Where older Workshop addons are unpacked. Keep the folder, because it saves time on the next run. | `workshop_cache` next to the exe. |
| `--reindex` | Reads Garry's Mod's file list again. Use it after you add or remove something in Garry's Mod. | The saved list from the last run is used. |

### How the map looks

These are for `bake`.

| Option | What it does | If you leave it out |
|---|---|---|
| `--no-color-correction` | Leaves out the map's own colour grading, as Garry's Mod does when its colour correction video setting is off. | The colours are graded, as the map's author made them. |
| `--no-normal-flip` | Leaves the green channel of normal maps as it is. Try it if bumps look like dents. | The channel is flipped, because Source and s&box read it in opposite ways. |

### Choosing maps and saving a report

| Option | What it does | If you leave it out |
|---|---|---|
| `--map <text>` | When you give a folder with several maps, only takes the ones with this text in their name. | Every map in the folder. |
| `--out <file>` | Saves everything MapPorter reports to a text file. | With the menu, it goes to `last_report.txt` next to the exe. |
| `--dry-run` | For `pack`: shows what would be packed, and writes nothing. | The `.gma` is written. |
| `--help` | Shows a short list of the options. | |

### Only for `props`

`props` also writes a `.proplist` file in `Assets/content/proplists`. It is a plain JSON list of the converted props, which your
own gamemode can read to fill a spawn menu. More than 60 props are split into one list per folder.

| Option | What it does | If you leave it out |
|---|---|---|
| `--valve <include, skip or only>` | What to do with Valve's and Garry's Mod's own models: take them too, leave them out, or take nothing else. | `include` |
| `--exclude <path>` | Leaves out models whose path starts with this, such as `models/props_c17/`. Use it more than once for several paths. | Nothing is left out. |
| `--list-id <id>` | The list's file name and id. | Made from the folder or map name. |
| `--list-name <name>` | The name shown for the list. | The folder or map name. |
| `--sort <number>` | Where the list comes among the others. Lower comes first. | `100` |

## Examples

The examples use a made-up map and folders. Replace them with your own.

Convert a map. Run the same line again after you have opened the scene once:

    MapPorter.exe bake "C:\Maps\gm_example\maps\gm_example.bsp" --project "C:\Users\You\Documents\s&box projects\my_project"

See what a map is missing before you convert it, and save the list:

    MapPorter.exe scan "C:\Maps\gm_example\maps\gm_example.bsp" --out "C:\Maps\gm_example_report.txt"

Convert a map that uses two content packs you extracted yourself:

    MapPorter.exe bake "C:\Maps\gm_example\maps\gm_example.bsp" --content "C:\Maps\prop_pack" --content "C:\Maps\texture_pack"

Convert only the night version from a folder with several maps, with its colour grading:

    MapPorter.exe bake "C:\Maps\gm_example" --map night

Say where the games are, if MapPorter can't find them:

    MapPorter.exe bake "C:\Maps\gm_example\maps\gm_example.bsp" --gmod "D:\Games\GarrysMod" --sbox "D:\Games\sbox"

Turn a folder of models into props, without Valve's models:

    MapPorter.exe props "C:\Maps\prop_pack" --valve skip --list-name "My props"

Check what `pack` would put in the `.gma`:

    MapPorter.exe pack "C:\Maps\gm_example\maps\gm_example.bsp" --dry-run

## What gets converted

- **World:** brushes, displacements (terrain), overlays, decals, collision and the 3D skybox.
- **Lighting:** the map's own lightmaps, the light on props, players and moving objects, shine and reflections, mirrors, light cones,
  fog, and lights that switch on and off.
- **Materials and models:** textures, normal maps, reflections, glowing and see-through surfaces, scrolling textures, skins and
  model animations.
- **Things that work:** doors, lifts, buttons, triggers, trains, ladders, teleports and most map logic.
- **Water:** becomes s&box's own water, so you can swim in it.
- **NPC path-finding:** maps with NPC nodes get s&box's navigation mesh, with ladders, jumps and drops. s&box makes the mesh
  the first time you open the map in the editor, so give it time to finish. The map doesn't come with NPCs.
- **Sound:** ambient sounds, door sounds and soundscapes.
- **Effects:** glows and light beams, ropes and cables that sway in the wind, screen shake, the sun's glow, falling snow, sparks, embers, bubbles,
  painted skies and particle systems made of sprites.
- **Seats:** prisoner pods hold a player in the pose GMod gives them, until they press Use.
- **Cover for NPCs:** the map's cover points become empty objects tagged `npc_cover` (and `npc_cover_low` where an NPC has to
  crouch), facing the way they protect from. s&box's NPCs don't use them by themselves; a gamemode can find them by tag.

Not everything has an equivalent yet. Fire is left out, and painted skies lose their
stars and sunset colours. Each conversion ends with a list called "Entities not converted yet". Lua scripts and gamemodes
aren't converted either. When a map's button runs Lua that only sends inputs to other entities, MapPorter connects the button
to them directly, but conditions in the script, such as "admins only", are lost.

## Troubleshooting

| Problem | What to do |
|---|---|
| The lighting is patchy, or looks different from GMod | Convert the map again with v142 or newer. |
| Colours or glows go missing in the editor after you stop playing | That is the editor's own view. They are still there when you play. Close the map's tab and open it again. |
| Doors and buttons don't work with your gamemode | Maps converted before v132 use component names that a gamemode may use too. Convert them again. |
| Pink or missing textures, missing models | Run `scan`. It lists what is missing and where it is used. Subscribe to the addons the map needs, or pass their folder with `--content`. |
| You added an addon and nothing changed | Garry's Mod may not have downloaded it yet. If it is in Garry's Mod's own folder, use `--reindex`. |
| Your changes to the scene are gone | A new conversion overwrites the map's scene. Keep your own changes in a separate scene or prefab. |
| s&box still shows the old version | Restart s&box without saving the open scene, because saving puts the old version back. |

## Before you publish a converted map

MapPorter only converts files you already have. It gives you no rights to them: maps, models, textures and sounds still
belong to the people who made them. Get their permission before you publish or share a converted map.

## Build it yourself

You need the [.NET 8 SDK](https://dotnet.microsoft.com/download). Run this in the repository's folder:

    dotnet publish src -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:PublishTrimmed=true -p:EnableCompressionInSingleFile=true

`src` holds the source, and `src/sbox` the scripts MapPorter copies into your project. [DESIGN.md](DESIGN.md) explains how each
part works and why.

## Licence

MapPorter's own code is under the [MIT licence](LICENSE). That licence doesn't cover other people's work: the parts that
follow Valve's Source SDK stay under Valve's Source 1 SDK licence, which only allows sharing them free of charge. Read
[THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) before you use MapPorter's code in anything paid.

Garry's Mod and s&box belong to Facepunch Studios, and Source to Valve.
