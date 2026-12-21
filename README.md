# sbox-tes4-mount: an s&box mount for The Elder Scrolls IV: Oblivion (2006)

Mounts **Oblivion (classic, Steam app 22330)** in s&box, reading `Oblivion.esm` and the vanilla BSAs straight from the install.
Nothing is extracted or redistributed. Oblivion Remastered (UE5) is out of scope.

> **Disclaimer:** this project was written with heavy AI assistance (Anthropic's Claude, through Claude Code). The code has been tested in game and checked against the game's data and the decompilation, but review it as you would any AI-assisted code.

| What we want | What works now |
|---|---|
| Models and textures | Close to complete |
| Tamriel worldspace | Work in progress, but very polished |
| NPCs | Work in progress: creatures mostly working, characters walk, fight hand to hand and with melee weapons |
| Weapons | Early work in progress: NPCs' melee weapons only |
| Other worldspaces and interior cells | Not implemented |

## Screenshots

| | |
|---|---|
| ![A stone footbridge over a stream, the White-Gold Tower behind](docs/screenshots/stone-bridge-white-gold-tower.jpg) | ![Lake Rumare and the Imperial City from the hills above](docs/screenshots/lake-rumare-from-above.jpg) |
| A stone footbridge, the White-Gold Tower behind: `.spt` trees, water and sky | Lake Rumare and the Imperial City from above: streamed terrain with distant land and objects |
| ![A walled castle on a lake among pine forest](docs/screenshots/lakeside-castle.jpg) | ![An Ayleid ruin on a lakeshore, with a mud crab](docs/screenshots/ayleid-ruin-lakeshore.jpg) |
| Bravil on its lake, with the forest and mountains in the haze | An Ayleid ruin outside the Imperial Sewers (and a mud crab) |

## Status

✅ means seen working in game; 🚧 means partly done.

### Formats

| Area | State |
|---|---|
| BSA v103 archives (zlib, per-file compression toggle, vanilla `sArchiveList` order) | ✅ |
| Plugin reader (TES4 20-byte headers, groups, zlib records, `XXXX`) | ✅ |
| NIF reader: 20.0.0.4/5 and 10.x files, nodes, geometry, skinning, properties, extra data, controllers and animation (`.kf`), particles, Havok collision | ✅ 1,763 of Tamriel's 1,765 placed models (two are NetImmerse 10.0.1.0) |
| DDS: DXT1/3/5, RGB 24/32, luminance 8/16, mip chains | ✅ |
| `.spt` trees, grown as the game grows them | ✅ |
| FaceGen: `.egm`/`.egt`/`.tri` face shapes and textures from each NPC's face coordinates | ✅ |
| Sounds: SOUN records, WAV/PCM, random files from sound folders | ✅ |

### Tamriel (`maps/tamriel`)

| Area | State |
|---|---|
| Worldspace and cell index (14,686 cells), terrain streamed around the camera and every player, spawn at Talos Bridge | ✅ |
| Terrain: heights, normals, vertex colours, base and up to 8 blended layers per quadrant, collision | ✅ |
| Water: ocean and lakes, the game's water shader (`WATER000.pso`) and FFT ripple simulation, planar reflections, underwater fog | ✅ |
| Sky and weather: baked sky with cloud layers, sun, ambient and fog from the climate's weather; time of day by console variable | ✅ (the settings menu doesn't appear yet; night lighting is a little off) |
| Distant land (LOD blocks) and distant objects (`DistantLOD`, `_far` models), cut out under loaded cells | ✅ |
| Objects: references of each streamed cell, persistent references, enable parents, doors, collision; editor markers hidden | ✅ |
| Trees: 3D `.spt` trees near you, the game's billboards in the distance, trunk collision | ✅ |
| Animated objects: waterfalls, fire, particles, butterflies, flickering lights | ✅ (no ship-mast sway or candle flames yet) |
| World sounds: region sounds by weather and hour, weather ambience, placed loops (waterfalls, fires, torches, ships) | ✅ (no water ambience or door sounds yet) |
| Interiors, other worldspaces, Shivering Isles, plugins and load order | ❌ |

### Spawn menu and NPCs

| Area | State |
|---|---|
| Spawn menu: ~7,000 placeable meshes (architecture, clutter, furniture, weapons, armour…) and every tree | ✅ |
| Ragdoll characters and creatures for posing; faceposer (FaceGen expressions) and finger poser | ✅ |
| NPC menu: approved creatures and a few test characters, each with its game name, scale and collision shape | ✅ |
| Creature AI: navmesh around loaded cells, the game's path grids, AI packages (wander), the game's speeds, detection, aggression and fleeing, melee attacks, faction reactions, ragdoll on death | ✅ |
| Creature sounds: footsteps, idle, aware, attack, hit, death and impacts, from animation text keys | ✅ |
| Character AI: stats auto-calculated as the game does, character walk and run speeds, default outfits from leveled lists, best melee weapon drawn and sheathed, weapon damage, reach and armour | 🚧 (no blocking, bows, staves or magic yet) |
| AI packages other than wander (travel, eat, sleep, find…), swimming, character voices | ❌ |

## Console commands

| Command | Does |
|---|---|
| `oblivion_sky 0/1` | Oblivion's sky on or off (on by default in Tamriel, off on other maps) |
| `oblivion_sky_hour <0-24>` | Time of day (starts at 12) |
| `oblivion_pos` | Logs the camera position in Oblivion's terms, with the matching Oblivion console commands |
| `oblivion_mark [name]` | Marks the current view for a comparison screenshot and writes Oblivion batch files (`sandcmpN`, `sandcmpNb`) |
| `oblivion_compare` | Visits each marked view and takes a screenshot at Oblivion's field of view |
| `oblivion_marks_clear` | Removes all marked views |

## Units

1 Oblivion unit = **0.5625 in** (72/128: an Oblivion human, about 128 units, becomes the 72-inch s&box player).
A cell is 4096 units, which is 2304 in. All of Tamriel spans about X −147k…161k and Y −159k…138k s&box units.

## Layout

- `src/Sandbox.Mounting.Oblivion/Formats/`: engine-free readers and game rules (BSA, plugin, NIF, DDS, `.spt` trees, FaceGen, sky,
  world records, combat, movement, stats, equipment, sounds). They must not reference s&box; the test project compiles them without it.
- `src/Sandbox.Mounting.Oblivion/Mount/`: the s&box side. The main entry points:
  - `OblivionMount` registers the resources and the `maps/tamriel` scene; `ModelLoaders` the spawn menu models and NPC prefabs.
  - `WorldSceneLoader` builds the scene; `TerrainStreamer` streams cells, `CellObjects` their objects, `DistantLand`, `DistantObjects` and `DistantTrees` the far view.
  - `OblivionSky*` and `WorldSounds` handle sky, weather and ambience.
  - `CreatureAi`, `CreatureCombat`, `CreatureSounds`, `PathGridAi` and `CharacterEquipment` make up the NPC brain, used by creatures and characters alike.
  - `StreamerWatcher` attaches the streamer, sky and NPC brains to running scenes.
- `src/Sandbox.Mounting.Oblivion/Assets/shaders/`: terrain, water, object, actor, tree, distant land and particle shaders.
- `tests/Oblivion.Tests/`: xUnit tests.
  - **Synthetic** (Tier 1): hand-built archives, plugins, LAND and DDS. Needs nothing installed.
  - **Oblivion** (Tier 2): runs against the installed vanilla `Oblivion.esm` and BSAs, and skips if they're not found. Set `OBLIVION_DATA=/path/to/Oblivion/Data` to point it elsewhere.
  - Among the Tier 2 checks: every one of the ~29k shared cell edges must agree between neighbours, which validates the height decoding end to end.

## Build, test, deploy

Needs the .NET 11 SDK. The build looks for s&box in Steam's default library (`C:\Program Files (x86)\Steam\steamapps\common\sbox` on Windows, `~/.local/share/Steam/steamapps/common/sbox` on Linux). If yours is elsewhere, point it there in any of these ways:

- pass `-p:SboxDir=/path/to/sbox` to `dotnet`;
- set the `SboxDir` environment variable;
- create a `Directory.Build.local.props` next to `Directory.Build.props` (it's git-ignored):

  ```xml
  <Project><PropertyGroup><SboxDir>/path/to/sbox</SboxDir></PropertyGroup></Project>
  ```

```sh
dotnet test tests/Oblivion.Tests                                   # all tests
dotnet test tests/Oblivion.Tests --filter Category=Synthetic       # Tier 1 only
dotnet build src/Sandbox.Mounting.Oblivion -c Release -p:DeployToSbox=true   # -> sbox/mounts/oblivion/ (dll + Assets, shaders cooked there)
```

Close s&box before deploying shaders; a DLL-only change just needs s&box restarted. Then start s&box, enable **The Elder Scrolls IV: Oblivion** in the mount list, and pick the **Tamriel (Cyrodiil)** map.

## References

- [`SurDno/tes4decomp-public`](https://github.com/SurDno/tes4decomp-public): the Oblivion decompilation. The game behaviour here (terrain decoding, streaming, sky and weather, water, AI, combat, movement, stats, equipment, sounds) is reimplemented from it, and the comments name the functions each piece follows.
- UESP's Oblivion Mod File Format pages and nif.xml for record and mesh layouts.
- The game's own compiled shaders, read with `tools/`, for the water, tree and terrain shading.

## Credits

- [SurDno/tes4decomp-public](https://github.com/SurDno/tes4decomp-public): the Oblivion decompilation this mount's game behaviour, and its `.spt` tree generation, are built from.
- [Facepunch/sbox-mounts](https://github.com/Facepunch/sbox-mounts): Facepunch's official s&box mounts, the reference for how a mount registers resources and builds scenes.
- [smilefordiscord/sbox-blam-mount](https://github.com/smilefordiscord/sbox-blam-mount): the Halo mount, whose model, animation and spawn-menu approach this mount follows.

## Tools

- `tools/sdp.py <package.sdp>...` reads Oblivion's shader packages (`Data/Shaders/*.sdp`) and lists the water shaders in each.
- `tools/d3d9dis.py <package.sdp> <ENTRY.pso>` disassembles one of them (SM 1.x-3.0 bytecode, with constant names from its CTAB),
  e.g. `WATER000.pso`, the exterior water surface that `water.shader-oblivion.shader` reimplements.

## License

MIT; see [LICENSE](LICENSE).
