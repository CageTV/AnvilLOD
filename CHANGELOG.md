# Changelog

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
