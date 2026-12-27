# Changelog

## 0.3.8 (2026-12-26)

### Base Object Swapper 4

- With Base Object Swapper 4 installed, configs are read from `Data\BaseObjectSwapper` only; with an older one, from the Data folder
  only, as before. Configs in the other place are counted in a warning.
- The new condition syntax is read: `A+B` groups, `*part` keyword names, and their `-` forms. Exact entries in one line now match if
  any one does, and the base object's own keywords count, as in Base Object Swapper.

## 0.3.7 (2026-12-26)

### Test fix: 3D tree LOD is written without glow maps

- A repeating crash in `d3d11.dll` on a 3D tree LOD block was drawing a shape with a glow map in every logged case. 3D tree LOD shapes now
  drop the Glow_Map flag, the glow texture and the emissive values. Distant 3D trees no longer glow. Objects and grass are unchanged.
  Regenerate the LOD to apply it.

## 0.3.6 (2026-12-26)

### Fix: flat world maps (Flat World Map Framework and its paper maps) no longer turn purple

- A plugin that overrides a cell brings the worldspace record with it, from the plugin that supplied the cell, not from the load order
  winner. `AnvilLOD.esp`, the effects plugins, `AnvilLOD.esm` and `Occlusion.esp` therefore put the vanilla map camera back in Tamriel,
  Solstheim and other worldspaces, and loaded after the map mod the map drew as a blank purple texture.
- `AnvilLOD.esp`, the effects plugins and `Occlusion.esp` now write the load order winner's worldspace values, with the flat map's camera
  and offsets. `AnvilLOD.esm` takes the map values only, so it gains no masters.
- With a flat map mod in the load order, `AnvilLOD.esp` also carries every map worldspace, so it restores the map over any other plugin
  that reverted it, when it is loaded after the map plugins. It is written even when the underside and native grid objects are off.
- `AnvilLOD.esp` then has the map plugins as masters: run Generate again after adding or removing a map mod.

## 0.3.5 (2026-12-06)

### Fix: a swap config that names a plugin without its `.esp` no longer stops the run

- A report from a 349-plugin list stopped 3.8 s in, right after `Worldspaces with LOD settings: 34`, with
  `ERROR: System.ArgumentException: Could not construct ModKey: JK's Dragonsreach` and no generate at all. `BosSwaps.FormOf` builds a
  `ModKey` from the text after the `~` of a form token, and `ModKey.FromFileName` throws on a name it cannot turn into a plugin file
  name - which `0x1A2B3~JK's Dragonsreach`, a line with the extension left off, is. It is read with `ModKey.TryFromFileName` now, so such
  a token names no form instead: the swap is skipped and the run counts it among the unresolved names (`AnvilLOD bos` shows the line),
  which is what the game does with the same config, since it looks a plugin up by its file name and finds none.
- `SeasonalLod.PluginForm` has carried this exact guard for a season INI line like `Skyrim|0x1234` since it was written; the Base Object
  Swapper reader added in 0.3.2 never got it.
- 549/549 tests.

## 0.3.4 (2026-12-02)

### Fix: the scan no longer stops on a cell that is in no region

- 0.3.3 built a scoped Base Object Swapper rule's cell scope with `ICellGetter.Regions` unguarded. Most cells are in no
  region at all and Mutagen hands those back as a null list rather than an empty one, so the scan died with
  `NullReferenceException` in `BosSwaps.ScopeOfCell` (`BosSwaps.cs:242`) about 22 s into a Tabula run, before a single block
  was built: scan and generate both stopped and the GUI reported it as an unexpected error. `Regions` is guarded now, as are
  the two nullable location links the same scope walks (`cell.Location`, `record.ParentLocation`).
- The H: profile that stopped now scans to the end in 29 s with 0.3.3's numbers intact: 33 config(s), 266 base swap(s)
  everywhere, 120 by scope, 396 reference edits, 35 chance swaps, 22 unresolved names, 1,909 blocks to rebuild. 549/549 tests.

### Everything since 0.2.97

0.2.97 was the last published release; this build carries the seven versions after it. Each keeps its own section below, and here is the whole span in one place. 549/549 tests.

**Base Object Swapper (0.3.2 - 0.3.4)**

- AnvilLOD reads every `*_SWAP.ini` in the data folder before it scans, the way DynDOLOD does: the LOD gets the swapped base record's model and the reference's own position, rotation and scale, so a farmhouse that Unique Northern Vanilla Farmhouses swapped and a tree that a lowering rule moved no longer keep their vanilla far view. `[Forms]`, `[Forms|location,cell,...]` (child locations, and since 0.3.3 regions, keywords and `-name` exclusions), `[References]` and `[Transforms]` are read, with `posA`/`posR`, `rotA`/`rotR`, `scale`/`scaleA` and `flags(...)`; a reference with `flags(0x00000800)` is initially disabled in game and gets no LOD.
- Not applied, and counted in the log: `chanceR` (a different pick every load, and DynDOLOD keeps the original base too), `chanceS`, `chanceL` and lines with several targets. Those references keep their plugin's base.
- The configs live at the data folder root, outside the indexed folders, so a straight `EnumeratePaths` read found none of them; the scan's asset index keeps them now.
- 0.3.4 fixes the stop that 0.3.3 introduced: a cell that is in no region gets a null `Regions` list from Mutagen rather than an empty one, so the scan died in `BosSwaps.ScopeOfCell` (`BosSwaps.cs:242`) about 22 s into a Tabula run, before a single block was built, and scan and generate both stopped. `Regions`, `cell.Location` and `record.ParentLocation` are guarded now; that profile scans to the end in 29 s with 33 configs, 266 base swaps everywhere, 120 by scope, 396 reference edits, 35 chance swaps and 22 unresolved names.
- New read-only command `AnvilLOD bos --mo2 <instance>`: every config, what resolves, what does not.

**Occlusion against DynDOLOD (0.3.0, 0.3.1)**

- `AnvilLOD compare-occlusion --ours <Occlusion.esp> --theirs <Occlusion.esp> [--csv <file>] [--mo2 <instance> | --data <path>]` decodes one TVDT per CELL from both plugins and reports the cells only one side writes, the visible LOD4 blocks and the quads of every level (means over the cells both write), the cells where each hides more, the 6 lead bits and a per-worldspace table; the load order supplies the worldspace, since a CELL does not name it. It writes nothing and needs no generate. `--csv` writes one line per cell so a diff stays checkable.
- The first H: run (120,789 cells in 65 worldspaces): ours 57,588 cells against 15,692, both 14,946; ours shows 1,596.8 LOD4 blocks per cell (61.0% hidden) against their 488.1 (88.1%); theirs hides more in 14,910 cells and ours in 36; levels 3-6 are visible in every cell of ours (100.0%) against their 8.7-14.8%.
- 0.3.1 answers whether "hides more" is over-culling: every shared cell casts 64 seeded, jittered rays, each from a random standable point in the cell (eye 128 above the ground) to a random point of a random block in the generator's 100-cell radius, walked through the plugins' own MHDT (the exact inverse of `BuildMaxHeight`), so the test needs no scan and both plugins are judged against the same rays. A block a plugin hides that a ray reaches is a false hide. On the H: list (14,946 shared cells): 554,901 rays went to a block either side hides and 52,274 reached the ground; ours hides 4,904 of those 52,274 (9.38%) and DynDOLOD 51,083 (97.72%).
- The review of both commands counts a cell with no worldspace, grid or MHDT in its own warning instead of dropping it, prints `-` for a worldspace only one side writes, skips an invalid MHDT, and measures the radius from the cell centre like the generator.

**Water (0.2.99)**

- The generate prints one `Water:` line per worldspace it built LOD for: the water the LOD uses (`WRLD` NAM3), the worldspace's own (`NAM2`) and the water the exterior cells name (`CELL` XCWT), with how many cells use one the LOD cannot show. Skyrim draws everything beyond the loaded cells with the single worldspace LOD water type, so where a cell names another water (the mouth of Solitude, `RiverWaterFlow` against the ocean's `DefaultWater`) the boundary is between two water records and no LOD change can close it.

**Animated Ships and the release flow (0.2.98)**

- AnvilLOD's own ship rules are added before a custom rules file, so the Animated Ships option decides whether ships get LOD, instead of a rules file that inlines DynDOLOD's no-LOD ship lines; a FormID rule still can take them over, and a ship left out is logged with the rule that won it, its file and how many references it covers.
- `skse\build.ps1` checks each DLL it builds, `build.ps1` refuses to bundle a stale `skse\dist` copy, and `package.ps1` refreshes the installed `SKSE\<line>` DLLs from `packaging\install.local.txt` and verifies the copies; `packaging\test-version-guards.ps1` proves the refusals. 0.2.97 was deployed with the 0.2.89 plugin, and the in-game menu showed it.

## 0.3.3 (2026-12-02)

### Base Object Swapper: match the scope the game matches

- A `[Forms|...]` scope is a location, cell, keyword or region, with `-name` exclusions (Base Object Swapper's own readme).
  AnvilLOD read only locations and cells, so `[Forms|Brie2npassReach01]` (a region in Skyrim.esm), `[Forms|WindhelmWorld]` (a
  worldspace) and `[Forms|-RiverwoodLocation]` (an exclusion) dropped the whole rule - the game applies them, so the LOD does too
  now. A cell carries its regions (`ICellGetter.Regions`) and its locations' keywords, so no polygon maths is needed.
- The C: list's first 36 unresolved names are now 22, and they are not Base Object Swapper's fault: four were regions and now
  apply; the 16 Copper Ware names, `dtaBarrel02` and the five `Farmhouse*shor` names are not records of any plugin in this
  profile (that patch is for Jorrvaskr Kitchen SE, `dtaBarrel02` for Dynamic Things Alternative, the `shor` names for a Shor's
  Stone module - none installed), so the game cannot swap them either. `DanFallForest02` is a typo for the region
  `lcDanFallForest02`, which keeps the Rift rule out in game as well.
- A rule AnvilLOD skips no longer asks for its names, each later type is read only while a name is still open, and the per-file
  `BosCounts` nobody read is gone. 5 new tests (549/549).


## 0.3.2 (2026-12-02)

### Base Object Swapper: the LOD shows what the game swaps

- AnvilLOD reads every `*_SWAP.ini` in the data folder before it scans, the way DynDOLOD does
  (`dyndolod.info/Mods/Base-Object-Swapper`): the LOD gets the swapped base record's model and a reference's Base Object Swapper
  position, rotation and scale. Until now the LOD came from the plugin records alone, so a farmhouse that Unique Northern Vanilla
  Farmhouses swapped kept its vanilla LOD mesh and a tree that `NOTWL Pine Trees can be lowered` moved kept its old height - the
  far view showed what the near view had replaced.
- Reads `[Forms]`, `[Forms|location,cell,...]` (child locations included), `[References]` and `[Transforms]`, with `posA`/`posR`,
  `rotA`/`rotR`, `scale`/`scaleA` and `flags(...)`; applies them to object LOD, tree LOD and walled-city parent copies. A reference
  with `flags(0x00000800)` is initially disabled in game and gets no LOD.
- Not applied, and counted in the log: `chanceR` (a different pick every load; DynDOLOD keeps the original base too), `chanceS` and
  `chanceL` (they need Base Object Swapper's seed) and lines with several targets. Those references keep their plugin's base.
- The scan's asset index now keeps the configs, which live at the data folder root where Mod Organizer keeps root files rather than
  under one of the indexed folders - the reason a straight `EnumeratePaths` read found none of them.
- New read-only command `AnvilLOD bos --mo2 <instance>`: every config, what resolves, what does not; the generate's log line names
  the totals it applied. 11 new tests (544/544).


## 0.3.1 (2026-12-02)

### `compare-occlusion` now answers whether "hides more" is over-culling

- The false-hide half: every shared cell casts 64 jittered rays, each from a random standable point in the cell (eye 128 above the ground) to a random point of a random block within the generator's 100-cell radius, and walks the line through the ground exactly as `OcclusionCalculator.Sees` does. A block a plugin hides that a ray reaches is a false hide: its ground is drawn, so hiding the block culls what is on screen. "Hides more" alone cannot tell that apart from hiding better.
- The ground is the plugins' own MHDT, decoded from every CELL with the exact inverse of `BuildMaxHeight` (ours where ours has one, the other plugin's otherwise), so the test needs no scan or LOD grid. Both plugins are judged against the same rays and the same ground; the rays are seeded by the cell, so a later run samples exactly the same ones and a before/after difference is not sampling noise.
- The first run on the H: list (120,789 cells, 65 worldspaces; 14,946 shared cells, 0 skipped): 554,901 rays went to a block either side hides, and 52,274 reached its ground. Ours hides 4,904 of those 52,274 (9.38%), DynDOLOD 51,083 (97.72%). Against the bare ground nearly every block their file hides can be reached - their height map holds object LOD - while 9.4% is our own baseline, the number a hide change has to keep from rising. The pair predates 0.2.99, so this is a baseline, not a verdict on the deployed build.
- `--csv` gained `rays,reached,false_ours,false_theirs` per cell.
- Review of the new command: a cell with no worldspace in the load order, no grid or no MHDT is now counted in its own warning instead of being dropped silently; a worldspace only one plugin writes shows `-` rather than a 0.0 mean; an MHDT with the wrong size is skipped instead of walked; the progress line reports the count it actually tested; and the radius is now measured from the cell's centre, as the generator measures it, so a boundary block is not called a false hide when the generator never shows it.
- 9 tests for the ray test (an MHDT step, a clear ray, a 5,000-high ridge, one-sided cells, no MHDT, a short MHDT, no .lod, the seeded rays, and the generator's own flat cell); 533/533 pass.
- Not deployed: 0.2.99 is still what the load order runs; the rig ships with 0.3.1.

## 0.3.0 (2026-12-01)

### New read-only command: our occlusion against DynDOLOD's, cell by cell

- `AnvilLOD compare-occlusion --ours <Occlusion.esp> --theirs <Occlusion.esp> [--csv <file>] [--mo2 <instance> | --data <path>]` decodes one TVDT per CELL from both plugins and reports the cells only one of them writes, the visible LOD4 blocks and the quads of every level (means over the cells both write), the cells where each hides more, the 6 lead bits and a per-worldspace table. A CELL record does not name its worldspace, so the load order does (a grid position in two worldspaces is two cells); the command writes nothing and needs no generate.
- `--csv` writes one line per cell (`worldspace,x,y,verdict,ours_0`..`ours_6`,`theirs_0`..`theirs_6`,`ours_lead`,`theirs_lead`), so the diff stays checkable after the printout scrolls away.
- The first run on the H: list (120,789 cells in 65 worldspaces): ours 57,588 cells against 15,692, both 14,946 (ours only 42,642, theirs only 746). Ours shows 1,596.8 LOD4 blocks per cell (61.0% hidden), theirs 488.1 (88.1%): theirs hides more in 14,910 cells, ours in 36. Levels 3-6 are visible in every cell of ours (100.0%), against their 8.7-14.8% - P0's unclaimed win, now measured against their file instead of argued from the source.
- 9 tests for the comparison model (cells on one side, sums, means, per-level quads, lead bits, worldspaces); 524/524 pass.
- Not deployed: 0.2.99 is what the load order runs (deployed before this change); the rig ships with 0.3.0.

## 0.2.99 (2026-12-01)

### New log line: which water the distance is drawn with

- The generate now prints one `Water:` line per worldspace it built LOD for: the water the LOD uses (`WRLD` NAM3), the worldspace's own water (NAM2), and the water the exterior cells name (`CELL` XCWT), with how many cells use one the LOD cannot show.
- It exists because Skyrim draws every bit of water beyond the loaded cells with the single worldspace LOD water type, so where a cell names another water - the mouth of Solitude, where `RiverWaterFlow` meets the ocean's `DefaultWater` - the boundary is a boundary between two water records and no LOD change can close it. The line says so in the log instead of leaving a seam to be diagnosed from a screenshot.
- 7 new tests for the line (wording, the counts it names, more types than it lists, no LOD water type, no water at all, and a LOD water type that differs from the worldspace's water). 515/515 pass.

## 0.2.98 (2026-12-01)

### Animated Ships

- AnvilLOD's own ship rules are now added before a custom rules file, so the Animated Ships option decides whether ships get LOD instead of a rules file that inlines DynDOLOD's no-LOD ship lines. A custom mesh rule can no longer take the animated ships over; a FormID rule still can.
- A ship that is left out is logged with the rule that won it, its file and how many references it covers, instead of a guess.

### Reliability

- `build.ps1` and `package.ps1` check every `skse\dist` DLL's version before they build or write a zip, so a stale SKSE DLL cannot be packaged into a release. `packaging\test-version-guards.ps1` proves both refusals.

## 0.2.97 (2026-12-01)

Everything since 0.2.80: the occlusion rework, the pond-sheet rule and a new command, plus two small fixes in the SKSE plugin.

### Occlusion (AnvilLOD's own, `--occlusion`)

- The line of sight is walked as an interpolated ray through the height field instead of being compared with the nearest 128-unit samples. The safety margin now covers only what the grid cannot show, so `--occlusion-clearance` defaults to 512 units instead of 3072 (the app offers 1024, 512, 256 and 128). On the test list 512 hides slightly more than 3072 did, and runs faster.
- The observer stands on the ground at eye height (128 units), not on the tallest thing in its cell. A tree crown, roof or tower no longer lifts the eye above the walls and ridges around it, which is why the map used to hide so little behind them.
- The coarse quadtree levels (8, 16 and 32 cells) are written visible; only single 4-cell blocks are culled. A hidden coarse quad switched off a whole patch of LOD at once, which showed in game as region-sized holes in the landscape and as peaks appearing late.
- Target points are spread one per sector over a block instead of only its highest points, so a block is no longer hidden by its own wall or peak.
- Object LOD blocking is off by default again, after it hid whole regions in game; `--occlusion-objects-block` turns it back on.
- New `--occlusion-mesh-cover`: the object LOD blocks as its own rasterized triangles instead of the rectangle of its footprint, so a tower, an arch or a windmill hides only where its geometry is. Off by default; it implies object blocking.
- `--occlusion-terrain-only` is kept so old scripts keep working (it is the default now).
- The "N of M cells" line prints every 500 cells or 5 seconds, whichever comes first, instead of every 2,000 cells. On a full-size grid the old line went quiet for minutes and a healthy run looked hung.

### Reliability

- A file that a mod manager removes while the run is going no longer takes the run down: the asset index checks the disk before reading its size or hashing it, instead of throwing `FileNotFoundException`.
- `build.ps1` no longer copies a stray `AnvilLOD.scan.json` report from `bin` into the deployed tool folder.

### SKSE plugin (AnvilLOD.ini and the in-game menu)

- Saving settings logs the absolute path it wrote, and logs a failure, instead of a failed write looking exactly like a successful one.
- Each menu page shows only its own "Saved."/"Reloaded." message; the shared status line no longer shows one page's result on another.

### Water stand-ins

- A flat pond sheet (`Water1024`/`Water2048`) that fits inside its cell and sits on the water that cell already draws - at its height or up to 700 units above it - is no longer drawn as a stand-in. A second flat surface there is the shelf seen near Solitude. Streams, creeks, waterfalls, pools on a real shelf and sheets wider than a cell keep their stand-in.
- The rule drops a sheet only when the terrain LOD actually draws that water at every level it wrote (LOD4, 8, 16 and 32). When a quad is missing or cannot be read, the sheet stays and the log names the file.
- The log says how many flat pond sheets were left out, and which cells have no terrain LOD quad so the rule cannot judge them.

### New command: `check-water`

- `AnvilLOD check-water --mo2 <instance> --dyn <the installed AnvilLOD.dyn>` (or `--output <folder>`) replays the pond rule over the installed `AnvilLOD.dyn` and this load order's terrain quads without generating and without writing anything. It prints the drop count, a reason for every sheet kept, and any terrain LOD quad it could not read.
- On the 6,887-entry test file: 304 flat pond sheets, 0 further drops (that file was generated with the rule already) and 4 cells in DLC01FalmerValley whose terrain LOD quad does not exist at all.
