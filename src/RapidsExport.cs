using System;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;

namespace RapidsExporter
{
    /// <summary>Writes results in the webmap feature format (abs/rel/flow/height/code/claimed/owner).</summary>
    public static class RapidsExport
    {
        public static string Write(ICoreServerAPI sapi, RapidsExporterConfig config, RapidScanJob job, float minLikelihood)
        {
            var spawn = sapi.World.DefaultSpawnPosition.AsBlockPos;
            int spawnX = config.SpawnX ?? spawn.X;
            int spawnY = config.SpawnY ?? spawn.Y;
            int spawnZ = config.SpawnZ ?? spawn.Z;

            var pos = new BlockPos(0);
            var features = job.SnapshotResults()
                .Where(r => r.Likelihood >= minLikelihood)
                .OrderBy(r => r.X).ThenBy(r => r.Z).ThenBy(r => r.Y)
                .Select(r =>
                {
                    pos.Set(r.X, r.Y, r.Z);
                    var claim = sapi.World.Claims.Get(pos)?.FirstOrDefault();
                    var variant = sapi.World.GetBlock(new AssetLocation(r.Code))?.Variant;
                    return new
                    {
                        abs = new { x = r.X, y = r.Y, z = r.Z },
                        rel = new { x = r.X - spawnX, y = r.Y - spawnY, z = r.Z - spawnZ },
                        flow = variant?["flow"] ?? "still",
                        height = int.TryParse(variant?["height"], out int h) ? h : 7,
                        code = new AssetLocation(r.Code).Path,
                        claimed = claim != null,
                        owner = claim?.LastKnownOwnerName,
                        outflow = r.Outflow,
                        likelihood = Math.Round(r.Likelihood, 3),
                        certain = r.Certain,
                        generated = r.Generated
                    };
                })
                .ToList();

            var state = job.State;
            var export = new
            {
                generatedUtc = DateTimeOffset.UtcNow,
                category = "rapids",
                count = features.Count,
                features,
                upstream = config.Upstream,
                worldSpawn = new { x = spawnX, y = spawnY, z = spawnZ },
                seed = sapi.World.Seed,
                scan = new
                {
                    mode = state.Mode.ToString().ToLowerInvariant(),
                    center = new { x = state.CenterX, z = state.CenterZ },
                    radiusBlocks = state.RadiusBlocks,
                    deleteScannedChunks = state.DeleteScannedChunks,
                    columnsScanned = state.CompletedThrough + 1,
                    totalColumns = state.TotalColumns,
                    complete = state.Finished,
                    failedColumns = state.FailedColumns.Count,
                    minLikelihood,
                    replay = state.Stats,
                    note = "Positions are worldgen rapid SOURCE blocks. 'outflow' = direction of the carved outlet. 'likelihood' = probability the rapid exists in any world with this seed/config (1 = certain; <1 = the chunk's generation-order-dependent last attempt). 'generated' = the block exists in the scanned world (exact mode) vs predicted by replaying the generator."
                }
            };

            string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
            string suffix = minLikelihood > 0 ? $"_min{minLikelihood.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)}" : "";
            string path = Path.Combine(job.Folder, $"rapids_{stamp}{suffix}.json");
            string json = JsonConvert.SerializeObject(export, Formatting.Indented);
            File.WriteAllText(path, json);
            File.WriteAllText(Path.Combine(job.Folder, $"rapids_latest{suffix}.json"), json);
            return path;
        }
    }
}
