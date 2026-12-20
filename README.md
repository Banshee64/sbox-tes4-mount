# sbox-tes4-mount: an s&box mount for The Elder Scrolls IV: Oblivion (2008)

Mounts **Oblivion (classic, Steam app 22330)** in s&box, reading `Oblivion.esm` and the vanilla BSAs straight from the install.
Nothing is extracted or redistributed. Oblivion Remastered (UE5) is out of scope.

| What we want | What works now |
|---|---|
| Models/Textures|Pretty much perfect|
| Tamriel worldspace|WIP, but very polished|
| NPCs|WIP, Creatures working mostly|
| Other worldspaces and cells|Not implemented|
| Weapons|Early WIP|

## Status

| Area | State |
|---|---|
| BSA v103 archives (zlib, per-file compression toggle, vanilla `sArchiveList` order) | ✅ |
| Plugin reader (TES4 20-byte headers, groups, zlib records, `XXXX`) | ✅ |
| Worldspaces and the Tamriel cell index (14,686 cells, X −64…69, Y −69…59, ~55 ms) | ✅ |
| LAND: heights, normals, vertex colours, base and layer textures (decoded as `TESObjectLAND::LoadVerticesIntoArrays` does) | ✅ |
| Terrain mesh: engine quadrant layout, alternating diagonals, `fLandTextureTilingMult` 2 UVs, collision | ✅ |
| DDS: DXT1/3/5, RGB 24/32, luminance 8/16, mip chains | ✅ |
| `maps/tamriel` scene: terrain streamed around the camera and every player, sun, sky, spawn at Talos Bridge | ✅ seen working in game |
| Texture blending: base + up to 8 alpha layers per quadrant and vertex colours (`Assets/shaders/oblivion/terrain.shader`) | ✅ seen working in game |
| Water: an ocean at sea level (0) and a water body per lake cell (XCLW) | ✅ seen working in game |
| Oblivion water surface: WATR records, `WATER000.pso` reimplemented on the engine water (`Assets/shaders/water.shader-oblivion.shader`), the game's FFT ripple simulation (`WaterWaves`), planar reflections at the game's 256×256, underwater fog | ✅ seen working in game |
| Sky and weather at 12:00 Clear (`DefaultClimate`): baked sky with cloud layers, sun, ambient, the weather's linear fog | ✅ seen working in game |
| Distant land: the 36 LOD blocks (`meshes\landscape\lod`), cut out under the loaded cells | ✅ seen working in game |
| Screenshot comparison with the game (`oblivion_mark`, `oblivion_compare`, Oblivion batch files) | ✅ |
| NIF reader: 20.0.0.4/5 and 10.x files, nodes, geometry, properties, extra data, Havok collision | ✅ 1,763 of Tamriel's 1,765 placed models read (two are NetImmerse 10.0.1.0) |
| Objects: REFRs of each streamed cell and the world's persistent references, enable parents, models with collision (`Assets/shaders/oblivion/object.shader`) | 🚧 first pass, **not yet seen in game** |
| Trees (SpeedTree `.spt`), particles and animated models, interiors, Shivering Isles, plugins and load order | ❌ next milestones |

## Units

1 Oblivion unit = **0.5625 in** (72/128: an Oblivion human, about 128 units, becomes the 72-inch s&box player).
A cell is 4096 units, which is 2304 in. All of Tamriel spans about X −147k…161k and Y −159k…138k s&box units.

## Layout

- `src/Sandbox.Mounting.Oblivion/Formats/`: engine-free readers (BSA, plugin, world, LAND, terrain mesh, DDS). They must not reference s&box; the test project compiles them without it.
- `src/Sandbox.Mounting.Oblivion/Mount/`: the s&box side:
  - `OblivionMount` registers landscape textures and the `maps/tamriel` scene.
  - `WorldSceneLoader` builds the scene.
  - `OblivionTerrainStreamer` streams cells.
  - `TerrainCells` turns LAND into models with collision.
- `tests/Oblivion.Tests/`: xUnit tests.
  - **Synthetic** (Tier 1): hand-built archives, plugins, LAND and DDS. Needs nothing installed.
  - **Oblivion** (Tier 2): runs against the installed vanilla `Oblivion.esm` and BSAs, and skips if they're not found. Set `OBLIVION_DATA=/path/to/Oblivion/Data` to point it elsewhere.
  - Among the Tier 2 checks: every one of the ~29k shared cell edges must agree between neighbours, which validates the height decoding end to end.

## Build, test, deploy

Uses the .NET 11 SDK in `~/.dotnet` and the s&box install at `/mnt/systems/SteamLibrary/steamapps/common/sbox`. Override the install path with `-p:SboxDir=...`.

```sh
~/.dotnet/dotnet test tests/Oblivion.Tests                                   # all tests
~/.dotnet/dotnet test tests/Oblivion.Tests --filter Category=Synthetic       # Tier 1 only
~/.dotnet/dotnet build src/Sandbox.Mounting.Oblivion -c Release -p:DeployToSbox=true   # -> sbox/mounts/oblivion/ (dll + Assets, shaders cooked there)
```

Close s&box before deploying. Then start s&box, enable **The Elder Scrolls IV: Oblivion** in the mount list, and pick the **Tamriel (Cyrodiil)** map.

## References

- `SurDno/tes4decomp-public`: Oblivion decompilation. Behaviour reference only; no code is copied from it.
  - `TESLand.cpp`: LAND layout and the default terrain block.
  - `GridCell.cpp` / `GridArray.cpp`: cell grid streaming.
  - `GridDistant.cpp`, `DistantLODLoader.cpp`: distant LOD.
  - `bhkWorldM.cpp`: physics origin shifting.
- UESP's Oblivion Mod File Format pages and nif.xml for record and mesh layouts.

## Tools

`tools/d3d9dis.py <package.sdp> <ENTRY.pso>` disassembles one of Oblivion's compiled shaders (SM 1.x-3.0 bytecode, with
constant names from its CTAB), e.g. `WATER000.pso`, the exterior water surface that `water.shader` reimplements.
