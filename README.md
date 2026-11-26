# Rapids Exporter (Vintage Story 1.22)

Server-side mod that finds every **worldgen rapid** (`rapidwater-still-*` source block) in an area.
Each rapid gets a **likelihood**, and the list is exported as JSON in the webmap feature format.

Author: vintagecreeper

## How rapids are generated

Rapids come from `GenRivulets.tryGenMountainSideRivers` (vsessentialsmod,
`Systems/WorldGen/Standard/ChunkGen/9.GenRivulets.cs`, Vegetation pass). For every chunk column:

1. **Random number generator:** `rnd = LCGRandom(worldSeed)`, then
   `rnd.InitPositionSeed(chunkX, chunkZ)`. This is a deterministic generator, so the same seed and
   chunk always give the same numbers.
2. **Ordinary springs:** `q = quantityWaterRivulets / 400`, where `quantityWaterRivulets` comes from
   the region **climate map** (rain, humidity, temperature). Before the mountain-side attempts,
   `quantityWaterRivulets` ordinary springs consume random numbers. How many depends on the
   **terrain height map**.
3. **Mountain-side attempts:** there are `RoundRandom(q)` of them. Each one:
   - Is a rapid with chance `waterRapidsChance * 2` (5 % in vanilla).
   - Is placed at `dx, dz ∈ [4, 28)` and `y = height - 2`.
   - Needs solid rock on all 4 sides and a 2-4 block tunnel on solid ground out to open air.
   - Must not be inside a rivulet-suppressing structure or story structure.
4. If all of that passes, it places `rapidwater-still-7` and carves the tunnel. The flowing
   `rapidwater-<dir>-<h>` blocks appear later.

So rapids are **not random per world**. The same seed, world config, game version and worldgen mods
give the same rapids. There is no shortcut formula, though: the terrain has to be generated.

### Likelihood (the one order-dependent part)

`RoundRandom(q)` runs **before** `InitPositionSeed`. It draws from random state left behind by
whichever chunk was generated just before, so it depends on generation order. Attempts `0 …
floor(q)-1` always happen. Attempt `floor(q)` happens only with probability `frac(q)`.

The mod replays the generator's random stream exactly. Every rapid gets:

- `likelihood: 1`, `certain: true`: present in every world with this seed and config.
- `likelihood: frac(q)` (for example `0.37`), `certain: false`: produced by that last,
  order-dependent attempt.

In the test area **38 %** of all rapids were of the order-dependent kind. Their likelihoods ranged
from 0.03 to 0.96.

## Modes

| Mode | What it does | Speed (desktop CPU) | Accuracy |
| --- | --- | --- | --- |
| `exact` | Full generation of every column. It finds the real rapid blocks and annotates them with the replay. It also lists order-dependent rapids this world did not roll but would have placed (`generated: false`). | ~15-18 columns/s | Exact; the replay is self-checked against the real blocks. |
| `fast` | Generates only the Terrain pass of each column, in memory, and replays the rapid generator on it. The later passes (structures, lakes, trees, story locations) are not generated, so it is approximate. | ~40-45 columns/s | 98 % recall, ~87 % precision vs `exact`. Likelihoods are identical. |

Validation, seed `1826456631`, 4 096 × 4 096 blocks:

- **Exact mode:**
  - All 56 real rapids were predicted by the replay at the same block: 0 unexplained, 0 "certain
    but missing".
  - It also found 10 additional order-dependent "possible" rapids.
  - A second world with a different generation order gave the same positions and likelihoods. Only
    `generated` differed, on one rapid with likelihood 0.76, as expected.
- **Fast mode:**
  - Found 65 of exact mode's 66 rapids and added 10 false positives.
  - Repeated runs give identical results.

### Time estimates

A square of radius R blocks has `(2R/32)²` chunk columns.

| Radius | Columns | fast (~40/s) | exact (~16/s) |
| --- | --- | --- | --- |
| 10 000 | 0.39 M | ~3 h | ~7 h |
| 20 000 | 1.56 M | ~11 h | ~1.1 days |
| 40 000 | 6.25 M | ~1.8 days | ~4.5 days |
| 50 000 | 9.8 M | ~2.8 days | ~7 days |
| 100 000 | 39 M | ~11 days | ~28 days |

World generation in one server is effectively single-threaded, and raising `concurrency` past 16
doesn't help. To use more CPU cores, run **several servers in parallel**, each on its own copy of
the throwaway world with the same seed. Give each one a different sub-square using the
`center-x center-z` arguments. For example, 100 000 radius = four 50 000-radius squares centred at
spawn ± 50 000. That is about 3 days in fast mode on 4 cores. Merge the exported `features` lists
afterwards.

Scans are resumable: `/rapids stop`, then restart the server and run `/rapids resume`. Progress is
saved every 10 s.

## Disk usage and `delete`

Generated chunks cost about 50 KB per column in the save. Use `delete` in a **throwaway** world.
The server first asks you to repeat the command to confirm.

- **exact:** scanned columns are deleted once all columns within 4 chunks are scanned too. Worldgen
  depends on neighbours that far out. Whole regions, including their map region, are swept again
  once all 8 neighbouring regions are finished.
- **fast:** only 4 "anchor" columns per 2×2 block of regions are really generated. They keep the
  map regions (climate) loaded; without them every peek would regenerate the region, about 5×
  slower. When a block is done, its anchor area and the block's 4 map regions are deleted.
- **Both modes:** a final sweep deletes everything left over, including a 2-region ring around the
  area.

In testing, only the server's own 15×15 spawn area remained afterwards. SQLite does not shrink the
file, but freed space is reused.

## Recommended workflow (for a server you don't run, e.g. TOPS)

1. Get the seed (for example with `extract-VS-seed`) and the server's world settings.
2. Create a new **throwaway** world with the same seed, world settings and game version. Install
   any worldgen mods the server uses. A dedicated server or singleplayer both work.
3. Edit `ModConfig/rapidsexporter.json` (created on first start) so the `rel` coordinates match the
   server:

   ```json
   {
     "Upstream": "tops.vintagestory.at",
     "SpawnX": 511997, "SpawnY": 123, "SpawnZ": 512000,
     "RequestTimeoutSeconds": 300,
     "PeekTimeoutSeconds": 20,
     "DeleteNeighbourRadius": 4,
     "MaxDeletesPerTick": 200
   }
   ```

4. Run `/rapids scan 100000 fast delete 16` and enter it twice to confirm the deletion. Follow
   progress with `/rapids status`.
5. Use `rapids_latest.json`. Alternatively, run `/rapids export 0.5` to get only rapids with
   likelihood ≥ 0.5.

Caveats:

- Old servers keep terrain that was generated by older game versions. Rapids in those areas can
  differ.
- Rapids that players destroyed are still listed.

For your **own** world, use `exact` with `keep` (the default). Existing chunks are read from disk,
and land claims are reported in `claimed` / `owner`.

## Commands (privilege `controlserver`)

| Command | Description |
| --- | --- |
| `/rapids scan [radius-blocks=2048] [exact\|fast] [keep\|delete] [concurrency=8] [center-x center-z]` | Start a scan. The center is in absolute block coords and defaults to world spawn. |
| `/rapids status` | Progress, rate, ETA, rapids, deletions, and replay statistics. |
| `/rapids stop` / `/rapids resume` | Pause and continue (also works across restarts). |
| `/rapids export [min-likelihood=0]` | Write results; this also happens automatically when a scan finishes. Filtered exports get a `_min<value>` suffix. |
| `/rapids reset` | Discard the saved scan state and results (exported files are kept). |

## Output

Files are written to `ModData/rapidsexporter/<savegame-id>/`:

- `rapids_<timestamp>.json` and `rapids_latest.json`: the export.
- `rapids.jsonl` and `job.json`: the resumable scan state.

```json
{
  "generatedUtc": "2026-11-25T04:04:51.1233680+00:00",
  "category": "rapids",
  "count": 1,
  "features": [
    {
      "abs": { "x": 512389, "y": 131, "z": 511545 },
      "rel": { "x": 392, "y": 8, "z": -455 },
      "flow": "still",
      "height": 7,
      "code": "rapidwater-still-7",
      "claimed": false,
      "owner": null,
      "outflow": "w",
      "likelihood": 0.76,
      "certain": false,
      "generated": true
    }
  ],
  "upstream": "tops.vintagestory.at",
  "worldSpawn": { "x": 511997, "y": 123, "z": 512000 },
  "seed": 1826456631,
  "scan": { "mode": "exact", "radiusBlocks": 2048, "replay": { "Matched": 56, "...": 0 }, "...": "..." }
}
```

- `rel = abs - worldSpawn` (all three axes, same as the existing webmap data).
- Each feature is the rapid's **source block**: 2 blocks below the terrain surface, inside the
  slope. `outflow` (n/e/s/w) is the direction of the carved outlet. The visible rapids start 2-4
  blocks from the source in that direction and run downhill. Existing webmap entries such as
  `rapidwater-n-7` are flowing blocks, so match them to sources by proximity.
- `generated` is true if the block exists in the scanned world. It is false for rapids that were
  only predicted by the replay: in fast mode, or for order-dependent rapids this world didn't roll.

## Building

```
dotnet build -c Release
```

The build expects the game in `%APPDATA%\Vintagestory`. The csproj automates packaging and
deployment:

- The mod version comes from `"version"` in `modinfo.json`. That is the only place it is defined;
  the DLL's assembly version is set from it.
- Every build creates `artifacts/RapidsExporter-<version>.zip`. Debug builds produce
  `…-<version>-Debug.zip` instead.
- Release builds also copy the zip into the game's Mods folder,
  `%APPDATA%\VintagestoryData\Mods`, and remove older `RapidsExporter-*.zip` files there first.
  - Use `-p:DeployMod=false` to skip the copy.
  - Use `-p:ModsDir=<path>` to deploy somewhere else.
- `-p:BumpVersion=patch|minor|major` increments the version in `modinfo.json` before building.

### Releasing a change

**Every change to the mod must bump the version, package the mod and deploy it.** One command does
all three:

```
dotnet build -c Release -p:BumpVersion=patch
```

Use `minor` for new features or changed output/commands, and `major` for breaking changes. Then
commit the changes together with the updated `modinfo.json`.
