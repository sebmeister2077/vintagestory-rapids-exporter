using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using RapidsExporter.Noise;
using Vintagestory.API.Common;
using Vintagestory.API.Server;

namespace RapidsExporter
{
    /// <summary>
    /// Exports a terrain height map (GenTerra output, computed from the seed by <see cref="NoiseTerrain"/>, no
    /// chunks generated) as a colored PNG, a raw 16-bit PNG and a world.json georeference for a webmap.
    /// </summary>
    public class HeightmapExporter
    {
        private readonly ICoreServerAPI sapi;
        private readonly ILogger log;
        private int running;

        public HeightmapExporter(ICoreServerAPI sapi, ILogger log)
        {
            this.sapi = sapi;
            this.log = log;
        }

        public bool Running => running != 0;

        public bool TryStart(NoiseTerrain terrain, RapidsExporterConfig config, string rootFolder, int centerX, int centerZ, int halfSize, int outputPx, int threads, IServerPlayer? caller)
        {
            if (Interlocked.CompareExchange(ref running, 1, 0) != 0) return false;

            var spawn = sapi.World.DefaultSpawnPosition.AsBlockPos;
            int spawnX = config.SpawnX ?? spawn.X, spawnY = config.SpawnY ?? spawn.Y, spawnZ = config.SpawnZ ?? spawn.Z;
            long seed = sapi.World.Seed;

            new Thread(() =>
            {
                try
                {
                    string folder = Export(terrain, rootFolder, centerX, centerZ, halfSize, outputPx, threads, seed, spawnX, spawnY, spawnZ, msg => Notify(caller, msg));
                    Notify(caller, $"[heightmap] Done: {folder}");
                }
                catch (Exception e)
                {
                    log.Error("[heightmap] Export failed: {0}", e);
                    Notify(caller, "[heightmap] Export failed: " + e.Message);
                }
                finally
                {
                    Interlocked.Exchange(ref running, 0);
                }
            })
            { IsBackground = true, Name = "rapidsexporter-heightmap", Priority = ThreadPriority.BelowNormal }.Start();
            return true;
        }

        private string Export(NoiseTerrain terrain, string rootFolder, int centerX, int centerZ, int halfSize, int outputPx, int threads,
            long seed, int spawnX, int spawnY, int spawnZ, Action<string> notify)
        {
            int minX = centerX - halfSize, minZ = centerZ - halfSize;
            double bpp = 2.0 * halfSize / outputPx;
            int w = outputPx, h = outputPx;
            int regionSize = terrain.RegionSize;

            // Sample at the block under each pixel center; group pixels by map region so each region's maps are
            // generated once (generation is serialized, height evaluation runs in parallel).
            var sampleX = new int[w];
            var sampleZ = new int[h];
            for (int i = 0; i < w; i++) sampleX[i] = (int)Math.Floor(minX + (i + 0.5) * bpp);
            for (int i = 0; i < h; i++) sampleZ[i] = (int)Math.Floor(minZ + (i + 0.5) * bpp);
            var pxByRegionX = Enumerable.Range(0, w).GroupBy(i => sampleX[i] / regionSize).OrderBy(g => g.Key).ToList();
            var pyByRegionZ = Enumerable.Range(0, h).GroupBy(i => sampleZ[i] / regionSize).OrderBy(g => g.Key).ToList();
            long totalRegions = (long)pxByRegionX.Count * pyByRegionZ.Count;

            notify($"[heightmap] {w}x{h} px, {bpp:F2} blocks/px, center {centerX},{centerZ}, half-size {halfSize}, {totalRegions} map regions, {threads} threads...");

            var heights = new ushort[w * h];
            var clock = Stopwatch.StartNew();
            long doneRegions = 0, lastNotifyMs = 0;
            var options = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, threads) };

            foreach (var rowGroup in pyByRegionZ)
            {
                int[] rows = rowGroup.ToArray();
                Parallel.ForEach(pxByRegionX, options, colGroup =>
                {
                    var chunkCache = new Dictionary<long, NoiseTerrain.ChunkTerrain>();
                    foreach (int py in rows)
                    {
                        int wz = sampleZ[py];
                        foreach (int px in colGroup)
                        {
                            int wx = sampleX[px];
                            int cx = wx >> 5, cz = wz >> 5;
                            long key = ((long)cx << 32) | (uint)cz;
                            if (!chunkCache.TryGetValue(key, out var ct))
                            {
                                if (chunkCache.Count > 64) chunkCache.Clear();
                                chunkCache[key] = ct = terrain.ForChunk(cx, cz);
                            }
                            heights[py * w + px] = (ushort)ct.HeightUncached(wx & 31, wz & 31);
                        }
                    }
                    Interlocked.Increment(ref doneRegions);
                });

                long now = clock.ElapsedMilliseconds;
                if (now - lastNotifyMs > 15_000)
                {
                    lastNotifyMs = now;
                    double rate = doneRegions / Math.Max(0.001, clock.Elapsed.TotalSeconds);
                    var eta = TimeSpan.FromSeconds((totalRegions - doneRegions) / Math.Max(0.001, rate));
                    notify($"[heightmap] {doneRegions}/{totalRegions} regions ({100.0 * doneRegions / totalRegions:F1}%), {rate:F1} regions/s, ETA {eta:hh\\:mm\\:ss}");
                }
            }

            string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
            string baseName = $"heightmap_{stamp}";
            string folder = Path.Combine(rootFolder, baseName);
            Directory.CreateDirectory(folder);

            int seaLevel = terrain.SeaLevel, mapSizeY = terrain.MapSizeY;
            var pixels = new byte[w * h * 4];
            RenderColor(heights, w, h, bpp, seaLevel, mapSizeY, pixels);
            string colorPng = baseName + ".png";
            Util.WritePngBgra(Path.Combine(folder, colorPng), w, h, pixels);

            for (int i = 0; i < heights.Length; i++)
            {
                int p = i * 4;
                pixels[p + 0] = 0;
                pixels[p + 1] = (byte)(heights[i] & 0xFF);
                pixels[p + 2] = (byte)(heights[i] >> 8);
                pixels[p + 3] = 0xFF;
            }
            string rawPng = baseName + ".raw.png";
            Util.WritePngBgra(Path.Combine(folder, rawPng), w, h, pixels);

            int hMin = heights.Min(v => (int)v), hMax = heights.Max(v => (int)v);
            File.WriteAllText(Path.Combine(folder, baseName + ".world.json"), JsonConvert.SerializeObject(new
            {
                originBlockX = minX,
                originBlockZ = minZ,
                originRel = new { x = minX - spawnX, z = minZ - spawnZ },
                blocksPerPixelX = bpp,
                blocksPerPixelZ = bpp,
                widthPx = w,
                heightPx = h,
                imagePngRelative = colorPng,
                imageRawPngRelative = rawPng,
                rawDecodeFormula = "height = R*256 + G  (Y of the highest solid terrain block)",
                seaLevel,
                mapSizeY,
                seed,
                worldSpawn = new { x = spawnX, y = spawnY, z = spawnZ },
                stats = new { min = hMin, max = hMax },
                generatedUtc = DateTimeOffset.UtcNow,
                note = "Terrain shape as produced by the base terrain generator (GenTerra), computed from the seed. Not included: caves opening the surface, beach/shore raising below sea level, lakes, structures. Below seaLevel the surface is water. Each pixel samples the block under its center."
            }, Formatting.Indented));

            log.Notification("[heightmap] Wrote {0} in {1:F0}s", folder, clock.Elapsed.TotalSeconds);
            return folder;
        }

        // Hypsometric tint (water by depth, land by height) with NW hillshade.
        private static void RenderColor(ushort[] heights, int w, int h, double bpp, int seaLevel, int mapSizeY, byte[] bgra)
        {
            var land = new (float t, int r, int g, int b)[]
            {
                (0.00f, 0x3E, 0x7D, 0x3A), (0.14f, 0x6E, 0x9B, 0x3E), (0.28f, 0xB8, 0xB6, 0x5A), (0.45f, 0xA3, 0x7E, 0x4A),
                (0.62f, 0x7E, 0x6A, 0x5A), (0.80f, 0xA8, 0xA8, 0xA8), (0.95f, 0xF5, 0xF5, 0xF5)
            };
            double landRange = Math.Max(1, mapSizeY - 2 - seaLevel);
            const double zFactor = 3.0;
            double lx = -1 / Math.Sqrt(3), lz = -1 / Math.Sqrt(3), ly = 1 / Math.Sqrt(3);

            for (int z = 0; z < h; z++)
            {
                for (int x = 0; x < w; x++)
                {
                    int hh = heights[z * w + x];
                    int r, g, b;
                    if (hh < seaLevel - 1)
                    {
                        double d = Math.Min(1, (seaLevel - 1 - hh) / 60.0);
                        r = (int)(0x6B + (0x0B - 0x6B) * d);
                        g = (int)(0xA7 + (0x2E - 0xA7) * d);
                        b = (int)(0xD8 + (0x59 - 0xD8) * d);
                    }
                    else
                    {
                        float t = (float)((hh - seaLevel) / landRange);
                        (r, g, b) = Ramp(land, t);

                        int hl = heights[z * w + Math.Max(0, x - 1)], hr = heights[z * w + Math.Min(w - 1, x + 1)];
                        int hu = heights[Math.Max(0, z - 1) * w + x], hd = heights[Math.Min(h - 1, z + 1) * w + x];
                        double dx = (hr - hl) * zFactor / (2 * bpp), dz = (hd - hu) * zFactor / (2 * bpp);
                        double nLen = Math.Sqrt(dx * dx + dz * dz + 1);
                        double shade = Math.Clamp((-dx * lx - dz * lz + ly) / nLen, 0, 1) / ly;
                        double f = Math.Clamp(0.55 + 0.45 * shade, 0.35, 1.25);
                        r = (int)Math.Clamp(r * f, 0, 255);
                        g = (int)Math.Clamp(g * f, 0, 255);
                        b = (int)Math.Clamp(b * f, 0, 255);
                    }
                    int p = (z * w + x) * 4;
                    bgra[p + 0] = (byte)b;
                    bgra[p + 1] = (byte)g;
                    bgra[p + 2] = (byte)r;
                    bgra[p + 3] = 0xFF;
                }
            }
        }

        private static (int r, int g, int b) Ramp((float t, int r, int g, int b)[] stops, float t)
        {
            if (t <= stops[0].t) return (stops[0].r, stops[0].g, stops[0].b);
            for (int i = 0; i < stops.Length - 1; i++)
            {
                if (t <= stops[i + 1].t)
                {
                    float f = (t - stops[i].t) / (stops[i + 1].t - stops[i].t);
                    return ((int)(stops[i].r + (stops[i + 1].r - stops[i].r) * f), (int)(stops[i].g + (stops[i + 1].g - stops[i].g) * f), (int)(stops[i].b + (stops[i + 1].b - stops[i].b) * f));
                }
            }
            var last = stops[^1];
            return (last.r, last.g, last.b);
        }

        private void Notify(IServerPlayer? caller, string msg)
        {
            log.Notification(msg);
            if (caller != null) sapi.Event.EnqueueMainThreadTask(() => { if (caller.ConnectionState == EnumClientState.Playing) Util.Notify(caller, msg); }, "rapidsexporter-notify");
        }
    }
}
