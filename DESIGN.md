# MapPorter: design notes and audit

MapPorter converts a GMod (Source) map into native s&box assets. **The rule:** everything comes from the GMod
files (BSP, VMT/VTF, MDL, sounds) or reproduces what the Source engine does with them. Nothing is tuned for one map.
A rule that guesses ("hide what lands here", "scale by x") is a bug to replace, even if it fixes a symptom.

Source lives in `src/` (C# tool) and `src/sbox/*.csx` (runtime scripts copied into the
s&box project's `Assets/scripts/mapporter/`).

## Pipeline (bake)
1. Content: GMod install + `--content` folders + `--workshop` addons (GMA read in place, cached).
2. World: compiled BSP faces (already split where brushes overlap) drawn; brushes kept as invisible collision.
   Displacements, info_overlay, infodecal (R_DecalComputeBasis).
3. Lighting: see v142 at the end. World faces, props and brush entities are drawn by `mapporter_gmod.shader` with GMod's own data
   (`GmodDraw`). Players, weapons and other s&box things take their light from LightProbeVolumes (MpPrtAmbientProbes.csx).
4. Entities: converted to components in MapEntities.csx (doors, buttons, triggers, logic_*, math_counter, trains,
   path_track, fog controllers, env_fade, ambient_generic, soundscapes, sprites, beams, ladders, switchable lights...).
5. Materials: VMT to vmat (standard.vfx), VTF to TGA. Models: MDL/VVD/VTX to OBJ + vmdl, animations per bone.

## s&box script limits (csx)
- No interface members with `in`/ref/generic signatures (so no `Component.IDamageable`: map scripts can't take bullet damage).
- No `CameraComponent.Hud`. One compile error disables the whole script: every door/button stops at once.

## Audit: rules that are not faithful yet (fix in this order)
| # | Area | What it does now | Why it's wrong | Replace with |
|---|------|------------------|----------------|--------------|
| 1 (done v102) | 3D skybox | Skybox room copied into the world, scaled 16x, and any piece landing in a map area cut away (SkyModel / SkyHidden / SkyPointHidden) | Guess. Source draws the skybox in its own pass behind the world. Caused main door wall, flicker, missing command-window building | **s&box's native `Skybox3D` component** (renders a separate scene behind the world, Scale 16, transform = -sky_camera origin x scale). Write the skybox room to `<map>_skybox.scene`, put the 2D sky in it (s&box takes the 2D sky from the skybox world when one is active). Delete all cutting. |
| 2 (done v103) | 2D sky | Six faces stitched into an equirect panorama, face layout picked by a seam-scoring search | Guess; visible seams on square skies | Use Source's fixed face orientation (from the engine / a faithful renderer such as noclip.website), sample bilinearly, or build a cube texture directly. Check HDR-compressed faces ($hdrcompressedtexture). |
| 3 | Reflections | Nearest env_cubemap's average colour folded into the albedo of shiny materials (per-spot material copies) | Approximation | `EnvmapProbe` per env_cubemap with the map's own cubemap VTF as its Texture, bounds = the region nearest it. |
| 4 (done v105) | Big-model cut | PvsModel: models > 2048 units cut where the model's origin cluster can't see (7x7x7 grid test) | Guess, and doesn't explain GMod: Source still draws a renderable in every leaf its bounds touch | Find why GMod hides the Kamino dome in the range first (fog? missing wall? areaportal?), then remove PvsModel. |
| 5 (done v105) | Visibility | MapVisibility.csx: Source's CServerNetworkProperty::IsInPVS area rule. Entity areas = CM_BoxLeafnums over its bounds (128 leaves max, first area + last different one); camera area floods through open areaportals (func_areaportal follows its door; window portals open within FadeDist). Data: `<map>_vis.txt` (nodes, leaf areas, portals). The world itself also follows the PVS (v145). | | |
| 6 | Fade distances | Not converted (fademindist/fademaxdist on 14 entities, static prop fade) | Missing Source feature | Convert to distance-based render toggling. |
| 7 | Moving-prop light fallback | NearStatic: 8 nearest static props within 768 units when the map has no leaf ambient | Guess | Keep leaf ambient + worldlights only; if missing, say so in the log. |
| 8 | Water | Dark glossy translucent stand-in | Placeholder | Real water later. |
| 9 | Detail textures | Off (drew nothing in the editor on gm_vexten) | Missing | Retry with s&box detail mode. |
| 10 | Damage | Shootable buttons / trigger_hurt damage limited | csx limit | Needs compiled code in the project (the tester to decide). |
| 11 | Vehicles | prop_vehicle_prisoner_pod (bacta tanks, seats) not converted | Missing | Convert later. |

Necessary approximations (keep): roughness from $envmap (Source has none); unlit materials as fully self-lit
standard (keeps render-colour tint, which a black albedo broke in v97); lightmap luxel size chosen to fit the atlas.

## Light styles (v106-v107)
Faces store up to 4 light styles; style 0 = static lights, 32+ = named switchable lights. Each style is a block of luxels,
x4 for bump-mapped faces (SURF_BUMPLIGHT: flat + 3 bump directions). Styles of switchable lights that start on are added
into the baked lightmap; their realtime light only lights props/players (BakeLightIndex). Limitation: switching such a
light off doesn't darken the walls (s&box has one lightmap). Lights that start off stay realtime.

## Things tried and reverted (don't repeat)
- v89: a second camera for the 3D skybox drew a black sky (use Skybox3D instead, #1).
- v97: unlit materials with black albedo + tinted self-illum: render colour stopped tinting (hangar doors, decals white).
- v98-v100: keeping skybox pieces in sky-seeing air: brought back the main door wall (fixed properly by #1).
- HDR leaf ambient scaled 1150x to match static props: red Kamino. Removed; leaf ambient + worldlights matches within 8%.
- IDamageable in csx: broke the whole script (v91-v95).

## Status (rp_republic_base, v101)
Working per the tester: doors, sliding doors, main door, hangar doors (colour), elevators/trains, LAAT (teleport, fade,
sound), black bars, static prop lighting, sounds/soundscapes, ladders, fog switching.
Open: square-sky seams (#2), Kamino dome visible in training room/range (#4), command-window building (#1),
sim room window walled + patchy lights, bacta tanks (#11), range targets (#10).

## Status and handoff (v116, 2026-12-22) — read this first in a new thread
Working per the tester: everything in the v101 list, plus 3D skybox (native Skybox3D), square-sky seams fixed (v103), Kamino
dome hidden from rooms (areaportal visibility, v105), sim room lights (light-style lightmaps, v107), sim window
(additive glass = F_TRANSLUCENT, v109), command window fade (Source func_areaportalwindow curve, v110), domes
(lightingorigin), citadel wall (tools/toolsblack = solid black, v112), elevator shaft cyan / prop blue tint (cubemap
colour rounding keeps hue, v114).

## v117 (2026-12-22): root causes of the three problems left open by v116
Waiting for the tester to confirm in game. The engine source is public: github.com/Facepunch/sbox-public.
1. **Decals (and bright colours) white: the display, not the decal.** The decal lighting was right (lightmap 0.51,0.67,0.99
   on a white texture). The sandbox camera applies AgX + auto exposure up to 3x + bloom, which bleach it. GMod shows LDR maps
   1:1. The bake now writes a "Display" object: infinite PostProcessVolume + Tonemapping Linear (no exposure; HDR maps get
   Source's 0.5 to 2 range) + Bloom strength 0 on LDR maps. sandbox's DefaultTonemapping steps aside for it.
   Also: `color_correction` was ignored. Its 32^3 table is now drawn by MapColorCorrection.csx + its shader (up to 4 tables by
   weight, gamma space). s&box's own ColorGrading LUT isn't used: 16 steps in linear space, 10-20/255 off in dark colours.
2. **Doors dark.** s&box gives an object the highest priority LightProbeVolume holding its bounds centre. Prop volumes were as
   big as the prop, so 138 of 140 door panels took their frame's constant light and never saw the threshold probes. Prop
   volumes are now +-0.5 unit around the exact centre of the prop's mesh box (ModelConverter.Shape), clear of any mover's
   centre. What moves (doors, animated props, riders, physics) has no volume: threshold probes, then the grid. Volumes are
   placed at their own middle, as s&box breaks ties by distance to the volume's origin.
3. **Pipes glow.** The lighting origin only picks a model's lights (and its ambient). The 4 strongest then fall off from each
   vertex's own place (common_vs_fxc.h VertexAttenInternal in source-sdk-2013), so a light beside a far away lightingorigin
   adds nothing. ModelLighting.AddModelDirect does this. The v112 2x clamp is gone (Source passes it in a TEXCOORD, unclamped).
   Switchable lights that start off no longer light models (kamino_lightning_light_b did, everywhere).
Checks used: every one of 177 moving brush meshes and all animated door parts pick probes; every fixed prop its own volume.
MapAmbientProbes keeps files it has read for the whole editor run; Stamp (content hash) makes a new bake load its own.
Baking over a slow mount: bake to a local project folder that links to the real Assets, then copy maps/scripts/shaders.
s&box shader sources (slang) are readable in sbox/.source2/gamesources/<hash>/shaders/sbox/ (lighting.slangh etc).

## v118 (2026-12-22): brightness, outdoor doors, decal colour
Compared the tester's GMod and s&box screenshots of the main entrance, pixel by pixel, with the map's data. Not yet confirmed in game.
1. **Too dark / too saturated, two causes.**
   - The map's `color_correction` isn't showing in the tester's GMod: the unlit sky texture is on screen with its exact file colours.
     (It's the player setting mat_colorcorrection, or the file, a raw table named .vtf, not loading. Which one is unknown.)
     v117 applied it. Now off unless `--color-correction` is given. (v134: on again, see there.)
   - LDR lightmaps: the engine stores them with a 2.2 gamma at half brightness (mathlib lineartolightmap), the shader's sampler
     undoes that with the sRGB curve (EnableSRGBRead on SHADER_SAMPLER1 for HDR_TYPE_NONE), times LIGHT_MAP_SCALE 2^2.2. The two
     curves differ in the dark: 0.022 becomes 0.037, 0.176 becomes 0.194. GmodLighting.AsDrawn does this per luxel, clamp included.
     Predicted facade colour (21,44,57), GMod (22,45,59), v117 (7,35,61). Confirmed in game: much closer. HDR lightmaps and .vhv props don't have it.
2. **armory_door / medbay_door too bright: the reflection, not the light.** $envmap is folded into the material as a constant glow.
   Parts of animated props never got a cubemap (EnvGroup), so they used the average of all 285 cubemaps, on both sides: 55 of 255
   on an outside face whose lighting alone gives 4. Now they take the cubemap nearest their lighting origin, and shiny parts are cut
   by facing (ModelConverter.Sides, `_px`..`_nz` models under each bone) so each side reflects what the cubemap has on that side.
   Other shiny props still use their cubemap's average for every side.
   Tried and dropped: lighting an animated prop from its one lighting origin. It is what the engine does, but changed little here.
3. **Decals: unchanged.** The first build that opened (v59, 2026-12-17 20:23) drew decals as meshes that got no light at all and came
   out navy (6,27,74), like the unlit Kamino walls in the same screenshots. The VMT has no colour, the VTF is (241,240,241),
   and lightmap x texture gives about (177,200,239) in GMod. A GMod screenshot of L1 is needed to settle it.
   Settled 2026-12-22: a GMod screenshot shows white decals there too. Nothing to fix.

## v119 (2026-12-22): model light, model reflections, the main door
Measured in GMod screenshots of the main door, the flags with the pipes, and medbay_door. Not yet confirmed in s&box.
1. **Leaf ambient was 255 times too weak** (black pipes, dull flags). vrad stores the cubes in 0..1, and the engine reads them with
   ColorRGBExp32ToVector, which multiplies by 255 (mathlib/color_conversion.cpp). MapPorter read them like lightmaps, which
   have a / 255. Everything lit as a model was missing it: props, doors, players. Check: light on the pipes in GMod is
   red 0.022 on top, 0.0105 at the sides, blue about 0.05-0.08. The cube at their lighting origin says 0.024, 0.008-0.011, 0.057.
   The flags' darkest and usual red (0.12, 0.2) match theirs too. The "static props' own lighting" check went from x0.92 to x0.76:
   it compares the middle of a prop in open air with vertices that shade each other, so it can't tell which is right.
2. **Reflections on models 4x too bright** (medbay_door, armory_door). VertexLitGeneric takes $envmaptint as a gamma colour
   (SetEnvMapTintPixelShaderDynamicStateGammaToLinear), so 0.3 means 7%. LightmappedGeneric takes it as it is. $envmapcontrast and
   $envmapsaturation are applied now, as in the pixel shaders.
3. **Main door dark: the wrong file.** The GMod folder had an old loose copy of rb_big_door.vtf (average 0.055), the workshop addon has
   the real one (0.21, also what vrad recorded in the map). GMod mounts addons in front of its own loose files, MapPorter did the
   opposite. A file found in several places is noted in materials/mapporter_sources.txt with its hash, so converted files made
   from the wrong copy are made again.
Textures are written whole and then renamed, so a convert that is stopped can't leave half a texture that later ones reuse.

## v120 (2026-12-22): materials whose textures are missing
A material from the current version was kept even when one of its textures no longer existed, so s&box failed to compile it. It is
now made again.

## v121 (2026-12-22): water, and the 3D skybox's lighting
- **Water** (contents 0x20 brushes whose top uses Source's Water shader) becomes s&box's WaterBody, one per brush, sized from the
  brush's top and depth (LevelRectangles: strips when it isn't a rectangle). The compiled water faces (top and $bottommaterial
  underside) are left out. The material is a shaders/water.shader .vmat from the VMT: $fogcolor, $fogstart/$fogend, $normalmap, texture size, scroll.
  $forcecheap water is opaque, as in WaterCheap_ps2x.fxc; on LDR maps that shader takes $fogcolor as linear, so it is converted.
  $reflecttint and a custom $envmap have no equivalent: the water reflects the scene and the sky.
- **Slime** (0x10) was solid. It keeps its own opaque surface and gets a trigger tagged water, which s&box's swimming uses.
- **VMT values for some hardware**: ">=DX90" blocks and "srgb?$key" keys were ignored (slime came out untextured). Those materials are marked v15.
- **3D skybox lighting**: it had realtime sun and the map's ambient next to a map lit by vrad, so the map's edge showed. The skybox
  scene now has a lightmap of its own from the same vrad data (<map>_skybox_lightmap, 2048) and a layout probe of its own
  (mapporter_lm_<map>_skybox.txt): open the map once, then bake again. gm_vexten median light: map 1.06, skybox 1.14.
- **3D skybox fog**: s&box gives the skybox the map's fog, scaled. A sky_camera with different fog gets Skybox3D.FogOverride.

## v122 (2026-12-22): water colour
water.shader uses SurfaceColor and UndersideColor as linear light, where standard.vfx converts g_vColorTint in the shader
(SrgbGammaToLinear). v121 wrote them as gamma, so water was about 3 times too bright and looked milky. Now linear: $fogcolor's
RGB as it is for cheap water on LDR maps, else converted with 2.2. Slime pools on rp_coruscantbelow are 12 to 40 units deep.

## v123 (2026-12-22): smooth fades
s&box's standard shader fades a solid material by leaving out pixels (alpha to coverage), so `MapFadeBrush`
(func_areaportalwindow targets) looked like random dots. Only `F_TRANSLUCENT` materials blend.
- Every drawn mesh of a fading brush gets a copy, `fade_blend`, with see-through twins of its materials
  (`<name>_blend.vmat`). The copy is drawn while the brush is part faded, and the solid mesh when it is fully solid:
  translucent materials write no depth, so a hollow building stand-in would sort wrongly if it always used them.
  The copy shares its mesh's `LightmapOffset`, so a saved lightmap layout stays valid.
- Brush entities with a render mode and `renderamt` below 255 use the see-through twins directly.

## v124 (2026-12-23): works on any PC
- The project is asked for (and remembered in `last_project.txt`) instead of a fixed folder name.
- s&box is found through Steam's library list. Before, only `--sbox` gave MapPorter the saved lightmap layout, so a map
  converted from the menu never got past the patchy first lighting.

## v125 (2026-12-23): options in the window
- Every question in the double-click window goes through `Ask`, which takes options after the answer (`1 --reindex`). The
  command line uses the same `SetOption`. An unknown option or a wrong value is reported instead of being taken as the path.
- The menu also offers `props` and `pack`.

## v126 (2026-12-23): scan lists only used model materials
- A model can name materials that none of its meshes use and that never shipped (GMod's `concrete_barrier00/01.mdl` name 19).
  The scan reported them as missing. It now follows the meshes through the skin table (`UsedTextures`).

## v127 (2026-12-23): missing materials follow the skins the map uses
- v126 counted every skin of a model. Maps can pack an older copy of a model with more skins (gm_vyten's barriers have 10,
  9 of them never shipped), so the false alarms stayed. A missing material is now only reported when a skin the map places
  draws with it. Materials for other skins are still included when they exist, so `pack` keeps them.

## v128 (2026-12-23): reflection masks, ropes, particles and other effects
- `$basealphaenvmapmask` reads the base texture's alpha the other way round: Source multiplies the reflection by 1 - alpha.
  MapPorter used alpha, so mostly opaque textures got nearly the whole reflection and looked grey and washed out. The mask
  textures are called `_reflb_`, and only materials with this key are remade (materials v16). VertexLitGeneric with a bump map
  ignores the base alpha, so those get no reflection.
- `Effects.cs` holds the bake side and `sbox/MapEffects.csx` the runtime side.
- Ropes: the client's rope simulation run until it settles, then its Catmull-Rom points, as a `LineRenderer`. They don't move
  in the wind.
- `info_particle_system`: reads binary DMX `.pcf` files listed in the map's or the game's manifests. Sprite systems become
  s&box particle effects. Operators with no equivalent are listed in the report.
- `lua_run`: `LuaInputs` follows `include`, keeps `ents.FindByName(..)` and `:Fire(..)` calls that run for the calling button, and
  turns them into outputs. Other conditions are dropped.
- `env_sun` is two sprites placed near the far plane in the sun's direction, so the world covers them.
- `env_skypaint`: a gradient fitted to GMod's fallback `painted` textures, written as `<map>_painted`. The sky shader itself is
  closed source, so stars, dusk and sun are left out.
- `trigger_soundscape` is a box trigger with the soundscape of the `env_soundscape_triggerable` it names.
- Entities covered elsewhere or with nothing to do in s&box are counted in one line instead of listed as unconverted.

## v129 (2026-12-23): NPC path-finding and wind
- NPC nodes only decide whether a map gets a navigation mesh. s&box paths over a mesh made from the collision, so the nodes
  themselves have no use. The settings are Source's human hull (32x72), step 18, slope 45 and jump limits.
- The scene names a navmesh file, `<map>_scene_data/navmesh/baked.navdata`, that MapPorter writes empty. The editor then
  generates the mesh on opening and saves it there, without the scene being saved.
- Every `func_useableladder` gets a `NavMeshLink` of the engine's ladder type, from its foot to its top dismount point.
- The engine doesn't update the mesh when a door or lift moves. `MapNavigation` asks for new tiles once a mover has come to rest
  somewhere else, only while the scene has agents. `prop_door_rotating` is tagged `nonav` and opened for NPCs near it.
- `env_wind` is `MapWind`. `MapRope` runs the rope simulation near the camera, and sways a little without a wind entity too.
- Ladders: a dismount point only counts for the end it is nearest to. On short ladders the bottom took the top's point.

## v130 (2026-12-23): teleporters and doors that start open
- `AddOutput` can change an entity's keys (`target`, `landmark`, `wait`, `damage`), not only `targetname`. Maps use it to pick a
  random teleport destination: OnStartTouch, `logic_case` PickRandom, `trigger,AddOutput,target X`.
- `trigger_teleport` moves whoever is touching it, on every tick, as `CTriggerTeleport::Touch` does. It used to act only when
  someone walked in. OnEndTouch now fires after a teleport too.
- A trigger that isn't one plain box carries its brush sides in `Shape`, tested against the player's 32x32x72 hull. Its bounding
  box can be far bigger than the brushes, and overlap a spawn point or another teleporter's exit.
- `func_door` with `spawnpos` 1 (or the old start-open flag) is closed in the map and moves to its open spot at spawn
  (`CBaseDoor::Spawn`). MapPorter took the map's spot as the open one, so the door started shut and closed into the wall.
  `func_movelinear` really is at its start position in the map. A door that starts open doesn't close by itself.

## v131 and v132 (2026-12-24): component names that can't clash
- Every runtime component now starts with `MpPrt`, short for MapPorter (`MpPrtEntity`, `MpPrtMover`, `MpPrtButton`...), and so do the
  script files. v131 used `Gmd` and was never released. Older notes
  in this file use the `Map` names. Scenes store a component by its short class name, whatever its namespace, so a gamemode with
  its own `MapEntity` could take the place of ours.
- The new scripts sit next to the old ones, so scenes from an older MapPorter keep working. When a conversion finds that no scene
  or prefab in the project uses a `Map` or `Gmd` component any more, it deletes the old scripts. Until then it lists the scenes that do.
- The lightmap layout is only saved in the editor. In a running game, brushes that start disabled were missing from it.
- Entities at rest do no work. rp_republic_base has over a thousand entity components, and all of them ran every physics step. A
  `MpPrtWorld` (made at run time, one per scene) now keeps the entities by name and runs only the awake ones. An input, an output or
  the Use key wakes an entity, and it sleeps again when it has no output waiting and `Busy()` is false. Triggers, timers and touch
  doors stay awake while enabled. Ladders are only checked while somebody climbs.
- A simulation of all four maps, with 60 to 250 random uses and trigger visits each, gives the same positions, outputs and teleports as
  before. A woken entity can start one physics step later.
- Areaportal visibility is worked out ten times a second instead of every frame, asks each portal once, and also finds the map's
  entities when a gamemode loads the map under another object.

## v133 (2026-12-24): hands and weapons that went dark in spots
Moving things (players, weapons, NPCs, carried props) take their light from the ambient probe volume their centre is in. Two faults:
1. **Holes.** A 5120 unit block of probes was only written if one of 64 test points in it was in open space. Blocks that hold a few
   rooms could miss all 64, so nothing there had a volume. s&box then takes any volume that touches the object's box, which is the
   1 unit volume of whatever prop is next to the player, or the reflection probes. The light changed with every step.
2. **Coarse.** The spacing was the same for the whole map, 320 to 384 units on large maps. A room can fit between two probes, and
   got a blend of the rooms, shafts and voids around it.
The grid is now an octree of 8x8x8 blocks. It starts at 1024 units and covers everything. The light is worked out as the engine
does it at up to 60,000 spots on the floors (at 36 and 60 units up), and the block that is furthest off there is split in eight, again and
again, down to 32 units or until the budget (1,000,000 probes) is used. Only probes near those spots are traced; the others keep the
coarser block's light. Finer blocks have a higher priority. The log says how many spots are still under half as bright as in GMod.
rp_republic_base: 0.1% of spots, and an average difference of 1.5 of 255. A room threshold keeps its own volume only where that is finer.

## v134 (2026-12-24): matching the workshop screenshots

The map maker's own GMod screenshots were compared with s&box ones from the same places. Every fix copies an engine rule.
- **Colour correction is on by default** (`--no-color-correction` leaves it out). Applying the map's table to the s&box
  screenshots gives the average colour of the GMod ones, so the maker saw the map with it.
- **Lights reach as far as the engine lets them.** `ComputeLightRadius`: a light with no set distance ends where its intensity
  falls to 0.03 (0.015 in HDR), or at 2000 units when it has no falloff. MapPorter let them reach 16384, which made models too
  light. The ambient cube for a model's direct lights is a least-squares fit of the light on every side.
- **Static props with a normal map or phong are lit as models.** The engine can't use vrad's vertex colours with them.
- **Big static props are cut into pieces** (`ModelConverter.Pieces`), because s&box lights a model by one ambient cube. Each piece
  has the cube that fits its own vertex colours. Collision stays on the whole model.
- **Rain**: `func_precipitation` type 0 becomes `MpPrtRain`, a port of the engine's client effect (around the camera only).
- **`$detailblendmode 5`** adds the detail texture unlit, as self-illumination. **`$nofog`** turns fog off for the material.

## v135 (2026-12-24): rain under clip brushes, and fast players in triggers

- **Clip brushes and sky brushes carry a tag** (`clip_brush`, `sky_brush`). Rain fell only beside a deck because a player clip
  above it counted as a roof. The engine traces rain with MASK_SOLID_BRUSHONLY, which ignores clips, and starts it at the sky
  when the sky is lower than 512 units above the player.
- **Rain straightens as it falls.** The engine takes 5 units a second off a drop's sideways drift each frame. Without that the
  streaks crossed at all angles.
- **Triggers test the whole way since the last step**, as Source does. A player flying fast could pass a thin one between steps.

## v136 (2026-12-24): cheap rain, stand-ins in front, light across big props

- **Rain costs next to nothing per frame.** The script went through every drop each frame, and traced twice for each new one.
  Now a drop gets its width, alpha and age when it starts (old enough to run out as it lands), and the engine moves it. Roofs and
  landing spots are kept per 32 unit square for ten seconds, with at most 12 looked at per frame. The sideways drift of the first
  quarter second, high above the player, is left out.
- **Rain streaks were twice too long and wide.** s&box's velocity stretch draws `velocity * StretchTime * 2`, and a particle's
  size is half its width.
- **A fading window's stand-in is drawn a thousandth nearer to the eye** (`MpPrtFadeBrush.Nearer`). Mappers build a stand-in room
  exactly on the walls of the real one, so the two flickered. Scaling about the eye changes only the depth, not the picture.
- **Big props (192 units and up) that the engine lights get a probe grid over their box** (`BigPropGrids`). Source picks the
  lamps at the lighting origin but lights each vertex from where it is. One cube for the whole model averaged the sides that face
  the lamp with those that face away. Props in the middle of each other share a grid when their light is alike. A prop keeps
  one cube when that looks the same, or when the grid would light the players inside its box wrong.

## v137 (2026-12-25, never released) and v138 (2026-12-25): GMod's shine on props, steam, the hangar door

- **Props have no shine of their own in Source.** VertexLitGeneric only has its `$envmap`, which MapPorter writes into the glow
  texture. s&box's `standard` shader also reflects 4% of the surroundings on every material, evened out to the light on the
  surface, so a dark prop could be three times as bright as in GMod. No setting turns that off (`generic` is an alias of `standard`).
  With an EnvmapProbe near, that is. Converted maps have none (see v139), so props only need roughness 1. v137 used a shader of its
  own for this, and v138 made the colour textures 0.016 darker, which turned dark props black.
- **The v136 effects script never loaded.** s&box's script reader (Breen) takes only literals and the script's own constants in a
  `const`, so `float.MaxValue` stopped the whole file and with it all rain, shakes and messages. A normal C# compiler accepts it:
  check scripts with `ScriptSystem.LoadFiles` from s&box's own assemblies before a release.
- **A window's areaportal closes by the distance to its stand-in**, because in Source the window takes over that brush's model. It
  used the portal's own opening, so from some sides the real room went away while its stand-in was still faint.
- **`env_laser` without a render mode is at full brightness**: Source ignores `renderamt` then.
- **`env_steam`** (type 0) becomes a particle effect with the engine's own numbers.

## v139 (2026-12-25): the hangar door for real, dark props

- **`GameObject.GetBounds()` only knows boxes of colliders and models.** A MeshComponent without collision has an empty one, so
  v138's force field was never moved, and a stand-in's fade was measured from the middle of the room. MapPorter now writes the box
  into `MpPrtFadeBrush` (`BoxMins`, `BoxMaxs`), and the distance is to its nearest point, as in Source.
- **A force field in front of a fading stand-in** (`KeepInFront`, `MpPrtInFront`). s&box draws see-through things from far to near
  by the nearest point of their boxes. Moving the force field to the eye could make it show through its frame. Instead it has a
  copy with a speck at each corner of a box around both, drawn only during the fade. The copy has no lightmap, and a tiny black
  probe volume keeps it unlit. Only for faces that vrad gave no light.
- **Props had 0.016 taken off their texture for a reflection that isn't there.** Without an EnvmapProbe s&box's shader adds no
  reflection, and vbsp removes env_cubemap entities, so no converted map has one. In v138's reactor room the stair posts and the seams
  of the core were pure black. Props use their plain texture again.
- **`$envmapcontrast` on models** squares what each spot reflects. MapPorter squared the average reflection, which loses the
  lamps in a dark room. It now uses the average of the squares (`Vtf.CubeSquares`).
- **The map's workshop screenshot 6 shows an older reactor core**: no fins under the top and no upright seams on the ball. It isn't
  a reference for that model. The lights of the current .bsp on the current model give what s&box shows.

## v140 (2026-12-25): doors keep their own lightmap

- **A brush that moves keeps its lightmap in Source**, on every side, wherever it goes. MapPorter lit it like a model, from the
  probes around it. For the main door (1056 units tall) those are 128 units apart, so its back got a grey mix of both rooms where
  vrad baked a clear blue: light (0.010, 0.033, 0.049), probes (0.021, 0.027, 0.032). The front only looked right by luck.
- **s&box can't draw a lightmap on something that moves**: a MeshComponent with one is static, and the renderer doesn't upload the
  new place of static objects. So the lightmap goes into a probe grid for that one door (`MoverGrids`). A probe has six
  directions, one per side of the door.
- **The grid is a sheet 0.1 units thick** through the middle of the door, along the way it moves. s&box lights an object by the
  volume its middle is in. The door never leaves the sheet, and somebody walking through the open doorway is practically never in it.
  Moving a volume with the door would work too, but every change to a volume makes s&box choose the volumes of all objects again.
- While a door is open its light is read at its new place, so the pattern shifts by as much as the door moved. What moves further than
  1.5 times its own length has one light along that way.
- vrad gives a face whose samples are all inside solid a flat grey (128, 128, 128). GMod draws that too, so some small doors are
  brighter or darker than the room, as in GMod.
- Not done: lifts and trains, rotating doors, and brushes parented to something else still take the light of the room.

## v141 (2026-12-26): the sky behind a 3D skybox, and trains that turn

- **See-through pieces of a 3D skybox were gone.** s&box draws a 3D skybox's solid things, then its see-through ones, and its 2D
  sky last, wherever nothing solid wrote depth. A glow, skyline or cloud with only sky behind it was painted over: on
  rp_republic_base the whole orange horizon and two of the three rings of city, on other maps fog cards and flying cars. Source draws
  the 2D sky first. The skybox scene now has a dome with the same panorama around everything (`SkyDome`), a solid, fully self-lit
  s&box material, so the see-through things blend over it. The scene keeps its SkyBox2D too, behind the dome.
- `sky.vfx` can't be put on a mesh (it needs the sky's own constants), and `F_UNLIT` isn't a feature of `standard`.
- **Far away lights were too bright.** GMod shows a distant surface from the small copies (mips) stored in its VTF, which Valve's
  tools average as gamma values, so tiny lit windows on black fade with distance. s&box always makes its own mips, averaged as light,
  and stays 2 to 3 times brighter. `SkyFar` works out for every surface of the 3D skybox which mip GMod shows from the nearest place a
  player can see it from (texel density x distance, a 1920 wide view), and gives it a material made from that mip (`_far265`: 2.65
  steps down), scaled to the mean of the two mips GMod mixes there. Nearer than one step nothing changes. Moving things are left
  alone, and so is the map itself: anything a player can walk up to needs the full texture.
- **Trains turn.** `MpPrtTrain` only moved. It now follows CFuncTrackTrain: the first corner's direction at the start, then toward the
  path ahead or blending from corner to corner (`orientationtype`), pitch only without "No Pitch", bank, and speeds that blend between
  corners (`velocitytype`). With "Fixed Orientation" (spawnflag 16, all the lifts) it never turns, as before. Corners set the speed only
  when the train has "No User Control" (spawnflag 2), as in Source.
- An open s&box editor reads a new texture the moment it's written, so writing the same rope texture a second time could fail and stop the
  map (gm_vyten). PNGs that are already right aren't written again, and a busy file is tried again for 5 seconds. A map that fails now
  also makes the command return 1.

## v142 (2026-12-27): lighting started over, drawn as Source draws it

This replaces the way surfaces and props were lit in every version before it. Nothing is baked or approximated in s&box: `GmodDraw`
writes GMod's data, `MpPrtGmod.csx` loads it and `mapporter_gmod.shader` does the arithmetic of Valve's shaders, in their order.

- **World:** texture x lightmap (block 0 of a bumped face), detail, $selfillum. **Reflections:** cubemap x mask x tint, then contrast,
  saturation and fresnel. A world face uses the cubemap its material names. A model uses one, the nearest to its lighting origin.
- **Props:** static props use the light vrad stored for each vertex (.vhv), unless a material has a normal map. Other models use the leaf's
  ambient cube and the 4 strongest lights. Textures are the VTFs with their own mips.
- **Glows** (`MpPrtGlow`): sprites, spotlight cones, lasers and lamp halos are added in gamma space at `Stage.EarlyUI`, before the colour
  correction. A camera leaves that stage out unless `AddCommandList` gave it a list, and depth has to be fetched with
  `GrabDepthTexture`. A cone ends at SpotlightLength, and both its texture and its fade run over that length.
- **Mirrors** (`MpPrtMirror`): func_reflective_glass shows a second camera's picture. The shader drops what is behind the glass, because
  scripts can't use `Matrix` or `Plane`.
- **Fog:** the volume that makes water murky is a `Fog` too. Only one with an `MpPrtFog` beside it is the map's.
- **Checked in play mode** on a large roleplay map against GMod screenshots from the same places. Difference per colour channel (0-255), median:
  1 to 3 in four places, indoors and outdoors.
- **Limits:** mirrors leave out glows. After play mode
  s&box's editor view stops drawing glows and colour correction until the tab is opened again (`Scene.Camera` is null in a scene
  without a camera of its own); the game isn't affected.

## v143 (2026-12-27): switches for lights that start on

- vrad keeps each named light's light apart (light styles 32 and up). v142 added the ones that start on to the lightmap and left
  their switches without anything to switch.
- Faces, and props, that share switchable lights now lie together in one rectangle of the lightmap (or whole rows of the vertex
  light). For each rectangle there is a file for every on/off combination, `switch_<number>_<state>.txt` (state: a bit per light,
  in the order `index.txt` lists the styles), added up as the engine does. A script can only
  replace the top left corner of a texture (`Texture.Update( Bitmap )`; the overloads that take bytes are closed to scripts), so all
  the rectangles are in one block there, kept as a .tga file in memory (`switch_l`, `switch_v`) that a switch copies them into.
  A prop follows at most five switchable lights; fainter ones stay on for it.
- Ambient probes (players, moving things): the volumes a switchable light reaches are stored once for every on/off combination.
- `MpPrtLight` has the style, and gives the light back when the game stops, because the editor draws from the same data.
- **Video memory:** measured in the editor's `devtools vram`. Maps with the lighting from before v142 load three empty 4096
  textures and three 2048 ones each (320 MiB per map); v142 and later don't use them.

## v144 (2026-12-27): switching a light takes no time

- v143 worked out the probes again in the script when a light was switched. A script needs tens of milliseconds for one volume,
  and one switchable light can reach over 50: the game stood still for 1.5 seconds. Never loop over pixels, vertices or probes in a script.
- `ambient_half.txt` has the probes as the graphics card takes them (16-bit floats), for every combination. The textures are all
  made while the map loads, and a switch picks another one. The lightmap's files are read while the map loads too.
- Every volume of the map used to go through such a loop when a map opened, so maps load faster as well. `ambient.txt` of maps
  converted earlier is still read the old way.
- Measured in play mode on a large map (38 switches of 8 lights): the call takes at most 16 ms (the first one; 5-13 ms after that), and the worst frame around a switch is 40 ms in the median, the same as without a switch (41 ms, in the editor).

## v145 (2026-12-27): closed rooms don't show from outside

- The world itself (faces, displacements, static props) now follows Source's rule for surfaces: drawn only when one of its leaves is
  in the PVS of the camera's leaf and in an area that open areaportals connect. Before, only entities followed the areas, and the
  walls of a sealed room, which are only painted on the inside, floated in the open for anyone who looked from outside.
- `<map>_vis.txt` (version 2) also has each leaf's cluster, vvis's table (lump 4 as it is) and the clusters of every part: a face's
  from the leaves' face lists (lump 16), a static prop's from the leaf list vbsp stored with it, a displacement's from its box.
  Faces are grouped by 1024 unit cell **and area**, so a part never belongs to two rooms. Older files still work the old way.
- The world is looked at again when the camera changes cluster, or an areaportal opens or closes. A door that starts to
  open asks for it in the same frame. Outside the map everything is drawn, as in the engine.
- Measured in play mode in the editor on a large map: indoor views went from about 43 to 130 frames a second, and the worst frame when the
  camera jumps between far apart rooms is 60 ms.
- Entities keep the area rule only: they move, and their clusters would have to be found again each time.

## v146 (2026-12-27): pods, bubbles, embers, sparks, fade distances

- `prop_vehicle_prisoner_pod` is `MpPrtPod`. GMod's base gamemode chooses the pose (`GM:HandlePlayerDriving`): `drive_pd` in the inner
  pod, `sit_rollercoaster` in any other. Both are in the .ani file of GMod's player animations, so the decoder now reads external animation blocks.
  The baker stores where that pose has 19 joints; the script turns each limb of the s&box skeleton to point the same way, once per
  model, and sets the bones each frame. Limbs keep their own length, and in a standing pose the feet are put at GMod's height.
- The rider is pinned on their own machine only. Other machines show the pose for any player who stands exactly on the seat, so
  nothing has to be sent. The Use key lets them out, back where they came from, and then `PlayerOff` fires (maps often teleport from there).
- `env_bubbles` follows FizzEffect, `env_embers` follows C_Embers.
- `fademaxdist` on prop entities: hidden beyond that distance. Source fades them out before it; here they go at once. Map makers use a
  distance of 1 to hide a prop (such as the pod's own model) for good.
- `func_occluder` changes nothing you can see: it saves drawing props behind a wall, and s&box's own occlusion culling does that for everything.
- `info_node_hint` with a cover hint (100, 101) becomes an empty object tagged `npc_cover`.
- An unnamed `info_target`, an `ai_goal_*` without an actor and a decal further than 16 units from any surface do nothing in Source
  either, and are no longer listed as missing.

## v147 (2026-12-27): sparks as Source draws them

- `MpPrtSpark` copies Valve's published Source SDK 2013: `CEnvSpark` (when it sparks, OnSpark, SparkOnce turning it off), `FX_ElectricSpark` (counts,
  directions, speeds, lives, widths, lengths, the two flares, the smoke), `CTrailParticles` (each ribbon starts at the spark and is speed x length x life left,
  never wider than long, at full brightness) and `CParticleCollision` (gravity 800/400, the big sparks bounce off walls found at the burst and keep 0.2-0.4 of
  their speed). Nothing is estimated.
- The script moves the particles and pauses the `ParticleEffect`s: a running one works out each particle's life again from its own Lifetime every step, so a life
  set by script is lost (v146's sparks all lived a second). s&box's velocity stretch draws the ribbon behind the particle, from its velocity x StretchTime;
  a particle's Size is its whole width times the picture's width/height.
- The flares are drawn over everything while the spark is in sight, like Source's no-depth material: moved to
  just past the camera's near plane, and made as much smaller.

## v148 (2026-12-28): invisible walls in doorways, sunlight indoors

- **A brush is only solid when its contents say so** (`BspWorld.StopsBodies`: solid, window, grate, moveable, player clip). MapPorter gave every
  world brush collision. Mappers put a light blocker (`CONTENTS_OPAQUE`, 0x80) in the doorway of a sliding door: vrad and NPCs' sight stop at it,
  players walk through. Once the door was open, that brush was still in the way.
- **NPC clips** stop NPCs only: they are now a `NavMeshArea` that blocks the navigation mesh, over the brush's box, without collision.
- **Light on models went through func_detail.** `TraceSolid` followed the BSP tree only, and vbsp doesn't cut the tree along func_detail: those
  brushes are just listed in the open leaves around them. A house made of func_detail let the sun in, so a player had the same light on a dark
  staircase as in the street. The trace now tests the brushes listed in each leaf it passes (the engine's `CM_ClipBoxToBrush`), and
  displacements, kept in a tree of boxes. Lights, cubemaps, light cones and ladders all use this trace.
- A probe inside a func_detail wall takes the light of its open neighbours, and such a spot no longer counts as one people can stand at.
- **What GMod itself does:** the ambient light is stored per leaf. A map made mostly of func_detail has huge leaves, so indoors players
  keep a little of the sky's light, in GMod too.
- The edges of the sun's shadows make the light on players harder to fit in the same number of probes: on average it is 1 to 4 of 255 off
  from what the engine's rules give.
