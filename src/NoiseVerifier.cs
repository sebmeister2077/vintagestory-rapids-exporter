using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using RapidsExporter.Noise;
using Vintagestory.API.Common;
using Vintagestory.API.Server;

namespace RapidsExporter
{
    /// <summary>
    /// Compares <see cref="NoiseTerrain"/> with what the server really generated: the region maps of all loaded
    /// map regions, and terrain heights of all loaded map chunks. Run it after game updates.
    /// </summary>
    public static class NoiseVerifier
    {
        public static void Start(ICoreServerAPI sapi, ILogger log, NoiseTerrain terrain, Action<string> notify)
        {
            // Snapshot on the main thread; compare on a background thread.
            var regions = sapi.WorldManager.AllLoadedMapRegions.Select(kv =>
            {
                var pos = sapi.WorldManager.MapRegionPosFromIndex2D(kv.Key);
                var r = kv.Value;
                return (pos.X, pos.Z, climate: r.ClimateMap?.Data?.ToArray(), ocean: r.OceanMap?.Data?.ToArray(), upheaval: r.UpheavelMap?.Data?.ToArray(), landform: r.LandformMap?.Data?.ToArray());
            }).ToList();
            var chunks = sapi.WorldManager.AllLoadedMapchunks.Select(kv =>
            {
                var pos = sapi.WorldManager.MapChunkPosFromChunkIndex2D(kv.Key);
                return (pos.X, pos.Y, heights: kv.Value.WorldGenTerrainHeightMap?.ToArray());
            }).Where(c => c.heights != null).ToList();

            new Thread(() =>
            {
                try
                {
                    int[] equal = new int[4];
                    foreach (var r in regions)
                    {
                        var ours = terrain.GetRegion(r.X, r.Z);
                        if (Same(r.climate, ours.ClimateMap.Data)) equal[0]++;
                        if (Same(r.ocean, ours.OceanMap.Data)) equal[1]++;
                        if (Same(r.upheaval, ours.UpheavelMap.Data)) equal[2]++;
                        if (Same(r.landform, ours.LandformMap.Data)) equal[3]++;
                    }
                    notify($"[verifynoise] Region maps identical (climate/ocean/upheaval/landform): {equal[0]}/{equal[1]}/{equal[2]}/{equal[3]} of {regions.Count} loaded regions");

                    long columns = 0, exact = 0, within1 = 0, within3 = 0, landColumns = 0, landExact = 0, boundViolations = 0;
                    var clock = Stopwatch.StartNew();
                    foreach (var c in chunks)
                    {
                        var ct = terrain.ForChunk(c.X, c.Y);
                        int bound = ct.MaxHeight;
                        for (int lz = 0; lz < 32; lz++)
                            for (int lx = 0; lx < 32; lx++)
                            {
                                int real = c.heights![lz * 32 + lx];
                                int noiseHeight = ct.HeightUncached(lx, lz);
                                if (noiseHeight > bound) boundViolations++;
                                int d = Math.Abs(noiseHeight - real);
                                columns++;
                                if (d == 0) exact++;
                                if (d <= 1) within1++;
                                if (d <= 3) within3++;
                                if (real >= terrain.SeaLevel)
                                {
                                    landColumns++;
                                    if (d == 0) landExact++;
                                }
                            }
                    }
                    double us = clock.Elapsed.TotalMilliseconds * 1000 / Math.Max(1, columns);
                    notify($"[verifynoise] Heights of {chunks.Count} loaded chunks ({columns} columns): exact {Pct(exact, columns)}, within 1 block {Pct(within1, columns)}, within 3 {Pct(within3, columns)}; " +
                           $"above sea level exact {Pct(landExact, landColumns)}; height-bound violations {boundViolations} (must be 0). {us:F1} us/column single-threaded. " +
                           "Differences are expected where caves open the surface, shores were raised, or structures/lakes changed the ground.");
                }
                catch (Exception e)
                {
                    log.Error("[verifynoise] failed: {0}", e);
                    notify("[verifynoise] failed: " + e.Message);
                }
            })
            { IsBackground = true, Name = "rapidsexporter-verify" }.Start();
        }

        private static bool Same(int[]? a, int[]? b) => a != null && b != null && a.AsSpan().SequenceEqual(b);

        private static string Pct(long n, long total) => total == 0 ? "-" : $"{100.0 * n / total:F2}%";
    }
}
