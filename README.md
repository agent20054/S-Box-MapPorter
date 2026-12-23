# MapPorter: GMod maps as native s&box maps

Converts a GMod `.bsp` into real s&box assets in your project: scene, meshes, materials, models, sounds, doors and
buttons, and GMod's own baked lighting. Players don't need GMod.

## Use

Double-click `MapPorter.exe` (or drag a `.bsp`, or a folder containing `maps/`, onto it), then pick:

1. **Convert** to a native s&box map.
2. **Scan only**: list every material, texture, model and sound the map needs, and which are missing.

The first time you convert a map, open its scene in s&box once and let it load, then convert it again. s&box saves its
lightmap layout when the map opens, and the lighting looks patchy until MapPorter has used it.

Command line:

    MapPorter.exe bake|scan <bsp or folder> --project "<s&box project>" [--gmod "<GarrysMod>"] [--sbox "<s&box>"]
        [--workshop "<steamapps/workshop/content/4000>"] [--cache <folder>] [--content <extra folder>]
        [--color-correction] [--reindex] [--out report.txt]

- `--color-correction` applies the map's colour correction, as GMod does with that video setting on. It is off by default.
- `--reindex` re-reads your GMod files after you add or remove content.

## Folders

- `_cache`: workshop content it has already unpacked. Keep it, it saves time.
- `_test`: older versions.
- `src`: the C# (.NET 8) source. `DESIGN.md` explains how each part works and why.

Build the exe with:

    dotnet publish src -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:PublishTrimmed=true -p:EnableCompressionInSingleFile=true

## Before you publish a converted map

MapPorter only converts files you already have. It gives you no rights to them: maps, models, textures and sounds still
belong to the people who made them. Get their permission before you publish or share a converted map.

MapPorter is an unofficial community tool. It isn't made or endorsed by Facepunch or Valve. Garry's Mod and s&box belong to
Facepunch Studios, and Source to Valve. See [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md).

## Licence

MapPorter's own code is under the [MIT licence](LICENSE). That licence doesn't cover other people's work: the parts that
follow Valve's Source SDK stay under Valve's Source 1 SDK licence, which only allows sharing them free of charge. Read
[THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) before you use MapPorter's code in anything paid.
