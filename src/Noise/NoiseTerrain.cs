using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using Vintagestory.API.Common;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.ServerMods;
using Vintagestory.ServerMods.NoObf;

namespace RapidsExporter.Noise
{
    /// <summary>The 2D region maps terrain generation depends on.</summary>
    public sealed class RegionMaps
    {
        public int RegionX, RegionZ;
        public IntDataMap2D ClimateMap = null!, OceanMap = null!, UpheavelMap = null!, LandformMap = null!;
        public LerpedWeightedIndex2DMap LandLerp = null!;
    }

    /// <summary>
    /// Computes vanilla terrain (the output of GenTerra, the first Terrain-pass generator) for single block
    /// columns straight from the world seed, without generating, loading or saving any chunk or map region.
    ///
    /// - Region maps (climate, ocean, upheaval, landform) come from a private copy of GenMaps' map layers,
    ///   built with the same seed/config and the same forced landforms/climates (story locations), so they
    ///   are identical to the server's but never touch its (non-thread-safe) instances.
    /// - Column solidity is a line-by-line port of GenTerra.generate() for one column, using GenTerra's own
    ///   noise objects (read-only, already used multi-threaded by the game).
    /// Later generators (caves, block layers, lakes, structures) are not applied.
    /// </summary>
    public sealed class NoiseTerrain
    {
        private const int ChunkSize = 32;
        private const double TerrainDistortionMultiplier = 4.0;
        private const double TerrainDistortionThreshold = 40.0;
        private const double GeoDistortionMultiplier = 10.0;
        private const double GeoDistortionThreshold = 10.0;
        private const double MaxDistortionAmount = (55 + 40 + 30 + 10) * SimplexNoiseOctave.MAX_VALUE_2D_WARP;
        private const int RegionCacheSize = 96;

        public int MapSizeY { get; }
        public int RegionSize { get; }
        public int RegionChunks { get; }
        public int SeaLevel { get; }

        private readonly ICoreServerAPI sapi;
        private readonly GenMaps maps;
        private readonly object regionGenLock = new();
        private readonly MethodInfo forceLandformM, forceNoUpheavelM, forceClimateM;
        private readonly object[] forcedLandforms, forcedClimates;

        private readonly NewNormalizedSimplexFractalNoise terrainNoise;
        private readonly SimplexNoise distort2dx, distort2dz;
        private readonly NormalizedSimplexNoise geoUpheavalNoise;
        private readonly int octaves;
        private readonly LandformVariant[] landforms;
        private readonly float[][] yThresholds;

        /// <summary>Per landform: highest Y at which its (undisplaced) threshold still allows solid blocks.</summary>
        private readonly int[] landformMaxSolidY;

        private readonly ConcurrentDictionary<long, Lazy<RegionMaps>> regionCache = new();
        private readonly ConcurrentQueue<long> regionCacheOrder = new();

        [ThreadStatic] private static float[]? tlWeights;
        [ThreadStatic] private static double[]? tlAmps, tlThs;

        public NoiseTerrain(ICoreServerAPI sapi)
        {
            this.sapi = sapi;
            MapSizeY = sapi.WorldManager.MapSizeY;
            RegionSize = sapi.WorldManager.RegionSize;
            RegionChunks = RegionSize / ChunkSize;
            SeaLevel = TerraGenConfig.seaLevel;

            var genTerra = sapi.ModLoader.GetModSystem<GenTerra>() ?? throw new InvalidOperationException("GenTerra (standard world generator) is not loaded.");
            var realMaps = sapi.ModLoader.GetModSystem<GenMaps>() ?? throw new InvalidOperationException("GenMaps is not loaded.");
            if (realMaps.landformsGen == null) throw new InvalidOperationException("World generator is not initialized yet (non-standard world type?).");
            LandformThreadSafetyPatch.Apply();

            terrainNoise = (NewNormalizedSimplexFractalNoise)Field(genTerra, "terrainNoise");
            distort2dx = (SimplexNoise)Field(genTerra, "distort2dx");
            distort2dz = (SimplexNoise)Field(genTerra, "distort2dz");
            geoUpheavalNoise = (NormalizedSimplexNoise)Field(genTerra, "geoUpheavalNoise");
            octaves = (int)Field(genTerra, "terrainGenOctaves");

            landforms = NoiseLandforms.landforms.LandFormsByIndex;
            yThresholds = new float[landforms.Length][];
            landformMaxSolidY = new int[landforms.Length];
            for (int i = 0; i < landforms.Length; i++)
            {
                yThresholds[i] = landforms[i].TerrainYThresholds;
                int top = -1;
                for (int y = 0; y < yThresholds[i].Length; y++) if (yThresholds[i][y] < 1) top = y;
                landformMaxSolidY[i] = top;
            }

            maps = CloneGenMaps(realMaps);
            forceLandformM = Method("forceLandform");
            forceNoUpheavelM = Method("forceNoUpheavel");
            forceClimateM = Method("ForceClimate");
            forcedLandforms = ((IList)Field(realMaps, "forceLandforms")).Cast();
            forcedClimates = ((IList)Field(realMaps, "forceClimate")).Cast();
        }

        // ---- Region maps ----------------------------------------------------------------------------

        /// <summary>
        /// A second GenMaps with its own map-layer instances (they keep per-call RNG state, so the server's
        /// must not be used from our threads). initWorldGen() has side effects on statics that are restored.
        /// </summary>
        private GenMaps CloneGenMaps(GenMaps real)
        {
            var clone = new GenMaps();
            typeof(GenMaps).GetField("sapi", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(clone, sapi);

            var savedLandforms = NoiseLandforms.landforms;
            var savedProvinces = NoiseGeoProvince.provinces;
            var savedLatitude = sapi.World.Calendar.OnGetLatitude;
            float savedUpheavelCommonness = GenMaps.upheavelCommonness;
            try
            {
                clone.initWorldGen();
            }
            finally
            {
                NoiseLandforms.landforms = savedLandforms;
                NoiseGeoProvince.provinces = savedProvinces;
                sapi.World.Calendar.OnGetLatitude = savedLatitude;
                GenMaps.upheavelCommonness = savedUpheavelCommonness;
            }

            // Story locations add forced land after initWorldGen; the ocean layer holds this exact list instance.
            clone.requireLandAt.Clear();
            clone.requireLandAt.AddRange(real.requireLandAt);
            return clone;
        }

        public RegionMaps GetRegion(int rx, int rz)
        {
            long key = ((long)rx << 32) | (uint)rz;
            var lazy = regionCache.GetOrAdd(key, k => new Lazy<RegionMaps>(() => GenerateRegion(rx, rz)));
            if (lazy.IsValueCreated) return lazy.Value;
            var value = lazy.Value;
            regionCacheOrder.Enqueue(key);
            while (regionCacheOrder.Count > RegionCacheSize && regionCacheOrder.TryDequeue(out long old)) regionCache.TryRemove(old, out _);
            return value;
        }

        /// <summary>Same maps, paddings and forced areas as GenMaps.OnMapRegionGen.</summary>
        private RegionMaps GenerateRegion(int rx, int rz)
        {
            var region = new ScratchMapRegion();
            lock (regionGenLock)
            {
                int pad = 2;
                int ns = maps.noiseSizeClimate;
                region.ClimateMap.Data = maps.climateGen.GenLayer(rx * ns - pad, rz * ns - pad, ns + 2 * pad, ns + 2 * pad);
                region.ClimateMap.Size = ns + 2 * pad;
                region.ClimateMap.TopLeftPadding = region.ClimateMap.BottomRightPadding = pad;

                int upPad = 3;
                ns = maps.noiseSizeUpheavel;
                region.UpheavelMap.Size = ns + 2 * upPad;
                region.UpheavelMap.TopLeftPadding = region.UpheavelMap.BottomRightPadding = upPad;
                region.UpheavelMap.Data = maps.upheavelGen.GenLayer(rx * ns - upPad, rz * ns - upPad, ns + 2 * upPad, ns + 2 * upPad);

                int opad = 5;
                ns = maps.noiseSizeOcean;
                region.OceanMap.Size = ns + 2 * opad;
                region.OceanMap.TopLeftPadding = region.OceanMap.BottomRightPadding = opad;
                region.OceanMap.Data = maps.oceanGen.GenLayer(rx * ns - opad, rz * ns - opad, ns + 2 * opad, ns + 2 * opad);

                pad = TerraGenConfig.landformMapPadding;
                ns = maps.noiseSizeLandform;
                region.LandformMap.Data = maps.landformsGen.GenLayer(rx * ns - pad, rz * ns - pad, ns + 2 * pad, ns + 2 * pad);
                region.LandformMap.Size = ns + 2 * pad;
                region.LandformMap.TopLeftPadding = region.LandformMap.BottomRightPadding = pad;

                foreach (var fl in forcedLandforms)
                {
                    forceLandformM.Invoke(maps, new object[] { region, rx, rz, pad, RegionSize, fl });
                    forceNoUpheavelM.Invoke(maps, new object[] { region, rx, rz, upPad, RegionSize, fl });
                }
                foreach (var fc in forcedClimates)
                {
                    forceClimateM.Invoke(maps, new object[] { region, rx, rz, pad, RegionSize, fc });
                }
            }

            var lmap = region.LandformMap;
            return new RegionMaps
            {
                RegionX = rx,
                RegionZ = rz,
                ClimateMap = region.ClimateMap,
                OceanMap = region.OceanMap,
                UpheavelMap = region.UpheavelMap,
                LandformMap = lmap,
                LandLerp = new LerpedWeightedIndex2DMap(lmap.Data, lmap.Size, TerraGenConfig.landFormSmoothingRadius, lmap.TopLeftPadding, lmap.BottomRightPadding)
            };
        }

        // ---- Chunk / column terrain -----------------------------------------------------------------

        public ChunkTerrain ForChunk(int chunkX, int chunkZ) => new(this, chunkX, chunkZ);

        public RegionMaps RegionOfChunk(int chunkX, int chunkZ) => GetRegion(chunkX / RegionChunks, chunkZ / RegionChunks);

        /// <summary>
        /// Upper bound for the terrain height anywhere in the chunk, from the landforms that can influence it
        /// and the maximum upheaval. Cheap; used to skip chunks that cannot reach a given height.
        /// </summary>
        public int MaxPossibleHeight(int chunkX, int chunkZ)
        {
            var region = RegionOfChunk(chunkX, chunkZ);
            int rlX = chunkX % RegionChunks, rlZ = chunkZ % RegionChunks;

            var lmap = region.LandformMap;
            float pixelsPerChunk = (float)lmap.InnerSize / RegionChunks;
            int margin = TerraGenConfig.landFormSmoothingRadius + 2;
            int x0 = Math.Max(0, (int)(rlX * pixelsPerChunk) + lmap.TopLeftPadding - margin);
            int x1 = Math.Min(lmap.Size - 1, (int)((rlX + 1) * pixelsPerChunk) + lmap.TopLeftPadding + margin);
            int z0 = Math.Max(0, (int)(rlZ * pixelsPerChunk) + lmap.TopLeftPadding - margin);
            int z1 = Math.Min(lmap.Size - 1, (int)((rlZ + 1) * pixelsPerChunk) + lmap.TopLeftPadding + margin);
            int maxSolid = -1;
            for (int z = z0; z <= z1; z++)
                for (int x = x0; x <= x1; x++)
                    maxSolid = Math.Max(maxSolid, landformMaxSolidY[lmap.GetInt(x, z)]);

            // distY >= oceanicity + upheaval * -0.4; oceanicity only lowers terrain, so ignore it.
            var umap = region.UpheavelMap;
            float ufac = (float)umap.InnerSize / RegionChunks;
            int upMax = Math.Max(
                Math.Max(umap.GetUnpaddedInt((int)(rlX * ufac), (int)(rlZ * ufac)), umap.GetUnpaddedInt((int)(rlX * ufac + ufac), (int)(rlZ * ufac))),
                Math.Max(umap.GetUnpaddedInt((int)(rlX * ufac), (int)(rlZ * ufac + ufac)), umap.GetUnpaddedInt((int)(rlX * ufac + ufac), (int)(rlZ * ufac + ufac))));

            return maxSolid + (int)Math.Ceiling(0.4 * upMax) + 2;
        }

        public sealed class ChunkTerrain
        {
            private readonly NoiseTerrain t;
            public readonly int ChunkX, ChunkZ;
            public readonly RegionMaps Region;

            /// <summary>Conservative upper bound for any terrain height in this chunk (see <see cref="MaxPossibleHeight"/>).</summary>
            public int MaxHeight => maxHeight ??= t.MaxPossibleHeight(ChunkX, ChunkZ);
            private int? maxHeight;

            private readonly double[] octNoiseX0, octNoiseX1, octNoiseX2, octNoiseX3, octThX0, octThX1, octThX2, octThX3;
            private readonly int upLeft, upRight, botLeft, botRight;
            private readonly int ocUpLeft, ocUpRight, ocBotLeft, ocBotRight;
            private readonly float baseX, baseZ, chunkPixelBlockStep, oceanicityFac;

            private readonly Column?[] columns = new Column?[ChunkSize * ChunkSize];

            internal ChunkTerrain(NoiseTerrain t, int chunkX, int chunkZ)
            {
                this.t = t;
                ChunkX = chunkX;
                ChunkZ = chunkZ;
                Region = t.RegionOfChunk(chunkX, chunkZ);
                int rc = t.RegionChunks;
                int rlX = chunkX % rc, rlZ = chunkZ % rc;

                var oceanMap = Region.OceanMap;
                if (oceanMap != null && oceanMap.Data.Length > 0)
                {
                    float ofac = (float)oceanMap.InnerSize / rc;
                    ocUpLeft = oceanMap.GetUnpaddedInt((int)(rlX * ofac), (int)(rlZ * ofac));
                    ocUpRight = oceanMap.GetUnpaddedInt((int)(rlX * ofac + ofac), (int)(rlZ * ofac));
                    ocBotLeft = oceanMap.GetUnpaddedInt((int)(rlX * ofac), (int)(rlZ * ofac + ofac));
                    ocBotRight = oceanMap.GetUnpaddedInt((int)(rlX * ofac + ofac), (int)(rlZ * ofac + ofac));
                }

                var upheavalMap = Region.UpheavelMap;
                if (upheavalMap != null)
                {
                    float ufac = (float)upheavalMap.InnerSize / rc;
                    upLeft = upheavalMap.GetUnpaddedInt((int)(rlX * ufac), (int)(rlZ * ufac));
                    upRight = upheavalMap.GetUnpaddedInt((int)(rlX * ufac + ufac), (int)(rlZ * ufac));
                    botLeft = upheavalMap.GetUnpaddedInt((int)(rlX * ufac), (int)(rlZ * ufac + ufac));
                    botRight = upheavalMap.GetUnpaddedInt((int)(rlX * ufac + ufac), (int)(rlZ * ufac + ufac));
                }

                oceanicityFac = t.MapSizeY / 256 * 0.33333f;

                float chunkPixelSize = Region.LandformMap.InnerSize / rc;
                baseX = (chunkX % rc) * chunkPixelSize;
                baseZ = (chunkZ % rc) * chunkPixelSize;
                chunkPixelBlockStep = chunkPixelSize * (1.0f / ChunkSize);

                var w = Weights(t);
                t.InterpolatedOctaves(Region.LandLerp.WeightsAt(baseX, baseZ, w), out octNoiseX0, out octThX0);
                t.InterpolatedOctaves(Region.LandLerp.WeightsAt(baseX + chunkPixelSize, baseZ, w), out octNoiseX1, out octThX1);
                t.InterpolatedOctaves(Region.LandLerp.WeightsAt(baseX, baseZ + chunkPixelSize, w), out octNoiseX2, out octThX2);
                t.InterpolatedOctaves(Region.LandLerp.WeightsAt(baseX + chunkPixelSize, baseZ + chunkPixelSize, w), out octNoiseX3, out octThX3);
            }

            /// <summary>
            /// Equivalent to "y > WorldGenTerrainHeightMap[lx, lz]" right after GenTerra. Usually answered from the
            /// landform thresholds alone, without evaluating the 3D terrain noise.
            /// </summary>
            public bool IsAboveSurface(int lx, int lz, int y)
            {
                // Exact shortcut: the landform/upheaval bound proves the whole chunk is air from there up.
                if (y > MaxHeight) return true;
                var col = Get(lx, lz);
                if (col.Height >= 0) return y > col.Height;
                // GenTerra stops a column at the first Y where the threshold reaches the noise maximum; everything
                // from there up is air. If that holds at y, the stop happened at or below y.
                if (!(col.Threshold(y) < col.Noise.BoundMax)) return true;
                return y > col.ComputeHeight();
            }

            public int Height(int lx, int lz)
            {
                var col = Get(lx, lz);
                return col.Height >= 0 ? col.Height : col.ComputeHeight();
            }

            /// <summary>Height without caching the column (for bulk sampling).</summary>
            public int HeightUncached(int lx, int lz)
            {
                int idx = lz * ChunkSize + lx;
                var cached = columns[idx];
                if (cached != null && cached.Height >= 0) return cached.Height;
                return new Column(this, lx, lz).ComputeHeight();
            }

            public bool IsSolid(int lx, int y, int lz)
            {
                if (y <= 0) return true;
                if (y > t.MapSizeY - 2) return false;
                var col = Get(lx, lz);
                if (col.Height < 0) col.ComputeHeight();
                return col.Solid![y];
            }

            private Column Get(int lx, int lz)
            {
                int idx = lz * ChunkSize + lx;
                return columns[idx] ??= new Column(this, lx, lz);
            }

            private sealed class Column
            {
                private readonly ChunkTerrain c;
                private readonly float[] weights;
                private readonly float distY, distortedPosYSlide;
                public readonly NewNormalizedSimplexFractalNoise.ColumnNoise Noise;
                public BitArray? Solid;
                public int Height = -1;

                public Column(ChunkTerrain c, int lX, int lZ)
                {
                    this.c = c;
                    var t = c.t;
                    int worldX = c.ChunkX * ChunkSize + lX;
                    int worldZ = c.ChunkZ * ChunkSize + lZ;
                    const float chunkBlockDelta = 1.0f / ChunkSize;

                    weights = new float[t.landforms.Length];
                    c.Region.LandLerp.WeightsAt(c.baseX + lX * c.chunkPixelBlockStep, c.baseZ + lZ * c.chunkPixelBlockStep, weights);

                    var amps = tlAmps ??= new double[t.octaves];
                    var ths = tlThs ??= new double[t.octaves];
                    for (int i = 0; i < amps.Length; i++)
                    {
                        amps[i] = GameMath.BiLerp(c.octNoiseX0[i], c.octNoiseX1[i], c.octNoiseX2[i], c.octNoiseX3[i], lX * chunkBlockDelta, lZ * chunkBlockDelta);
                        ths[i] = GameMath.BiLerp(c.octThX0[i], c.octThX1[i], c.octThX2[i], c.octThX3[i], lX * chunkBlockDelta, lZ * chunkBlockDelta);
                    }

                    var dist = t.NewDistortionNoise(worldX, worldZ);
                    var distTerrain = ApplyIsotropicDistortionThreshold(dist * TerrainDistortionMultiplier, TerrainDistortionThreshold, TerrainDistortionMultiplier * MaxDistortionAmount);

                    float upHeavalStrength = GameMath.BiLerp(c.upLeft, c.upRight, c.botLeft, c.botRight, lX * chunkBlockDelta, lZ * chunkBlockDelta);
                    float oceanicity = GameMath.BiLerp(c.ocUpLeft, c.ocUpRight, c.ocBotLeft, c.ocBotRight, lX * chunkBlockDelta, lZ * chunkBlockDelta) * c.oceanicityFac;
                    var distGeo = ApplyIsotropicDistortionThreshold(dist * GeoDistortionMultiplier, GeoDistortionThreshold, GeoDistortionMultiplier * MaxDistortionAmount);

                    distY = oceanicity + t.ComputeOceanAndUpheavalDistY(upHeavalStrength, worldX, worldZ, distGeo);
                    distortedPosYSlide = distY - (int)Math.Floor(distY);

                    double verticalNoiseRelativeFrequency = 0.5 / TerraGenConfig.terrainNoiseVerticalScale;
                    Noise = t.terrainNoise.ForColumn(verticalNoiseRelativeFrequency, amps, ths, worldX + distTerrain.X, worldZ + distTerrain.Z);
                }

                public double Threshold(int posY)
                {
                    var t = c.t;
                    int mapsizeYm2 = t.MapSizeY - 2;
                    int distortedPosYBase = GameMath.Clamp((int)Math.Floor(posY + distY), 0, mapsizeYm2);
                    double threshold = 0;
                    for (int i = 0; i < weights.Length; i++)
                    {
                        float weight = weights[i];
                        if (weight == 0) continue;
                        float[] th = t.yThresholds[i];
                        threshold += weight * GameMath.Lerp(th[distortedPosYBase], th[distortedPosYBase + 1], distortedPosYSlide);
                    }
                    ComputeGeoUpheavalTaper(posY, distY, (int)(t.MapSizeY * 0.9f), 255, t.MapSizeY, ref threshold);
                    return threshold;
                }

                /// <summary>The GenTerra column loop; fills <see cref="Solid"/> and returns the highest solid Y.</summary>
                public int ComputeHeight()
                {
                    var t = c.t;
                    int mapsizeYm2 = t.MapSizeY - 2;
                    var solid = new BitArray(t.MapSizeY);
                    solid[0] = true;
                    int height = 0;
                    double boundMin = Noise.BoundMin, boundMax = Noise.BoundMax;
                    var noise = Noise;
                    for (int posY = 1; posY <= mapsizeYm2; posY++)
                    {
                        double threshold = Threshold(posY);
                        if (threshold <= boundMin)
                        {
                            solid[posY] = true;
                            height = posY;
                        }
                        else if (!(threshold < boundMax))
                        {
                            break;
                        }
                        else
                        {
                            double noiseSign = -NormalizedSimplexNoise.NoiseValueCurveInverse(threshold);
                            noiseSign = noise.NoiseSign(posY, noiseSign);
                            if (noiseSign > 0)
                            {
                                solid[posY] = true;
                                height = posY;
                            }
                        }
                    }
                    Solid = solid;
                    Height = height;
                    return height;
                }
            }
        }

        // ---- Ports of GenTerra helpers ----------------------------------------------------------------

        private static float[] Weights(NoiseTerrain t) => tlWeights is { } w && w.Length == t.landforms.Length ? w : tlWeights = new float[t.landforms.Length];

        private void InterpolatedOctaves(float[] indices, out double[] amps, out double[] thresholds)
        {
            amps = new double[octaves];
            thresholds = new double[octaves];
            for (int octave = 0; octave < octaves; octave++)
            {
                double amplitude = 0;
                double threshold = 0;
                for (int i = 0; i < indices.Length; i++)
                {
                    float weight = indices[i];
                    if (weight == 0) continue;
                    LandformVariant l = landforms[i];
                    amplitude += l.TerrainOctaves[octave] * weight;
                    threshold += l.TerrainOctaveThresholds[octave] * weight;
                }
                amps[octave] = amplitude;
                thresholds[octave] = threshold;
            }
        }

        private float ComputeOceanAndUpheavalDistY(float upheavalStrength, double worldX, double worldZ, VectorXZ distGeo)
        {
            float upheavalNoiseValue = (float)geoUpheavalNoise.Noise((worldX + distGeo.X) / 400.0, (worldZ + distGeo.Z) / 400.0) * 0.9f;
            float upheavalMultiplier = Math.Min(0, 0.5f - upheavalNoiseValue);
            return upheavalStrength * upheavalMultiplier;
        }

        private static void ComputeGeoUpheavalTaper(double posY, double distY, double taperThreshold, double geoUpheavalAmplitude, double mapSizeY, ref double threshold)
        {
            const double AMPLITUDE_MODIFIER = 40.0;
            if (posY > taperThreshold && distY < -2)
            {
                double upheavalAmount = GameMath.Clamp(-distY, posY - mapSizeY, posY);
                double ceilingDelta = posY - taperThreshold;
                threshold += ceilingDelta * upheavalAmount / (AMPLITUDE_MODIFIER * geoUpheavalAmplitude);
            }
        }

        private VectorXZ NewDistortionNoise(double worldX, double worldZ)
        {
            SimplexNoise.NoiseFairWarpVector(distort2dx, distort2dz, worldX / 400.0, worldZ / 400.0, out double distX, out double distZ);
            return new VectorXZ { X = distX, Z = distZ };
        }

        private static VectorXZ ApplyIsotropicDistortionThreshold(VectorXZ dist, double threshold, double maximum)
        {
            double distMagnitudeSquared = dist.X * dist.X + dist.Z * dist.Z;
            double thresholdSquared = threshold * threshold;
            if (distMagnitudeSquared <= thresholdSquared) dist.X = dist.Z = 0;
            else
            {
                double baseCurve = (distMagnitudeSquared - thresholdSquared) / distMagnitudeSquared;
                double maximumSquared = maximum * maximum;
                double baseCurveReciprocalAtMaximum = maximumSquared / (maximumSquared - thresholdSquared);
                double slide = baseCurve * baseCurveReciprocalAtMaximum;
                slide *= slide;
                double expectedOutputMaximum = maximum - threshold;
                double forceDown = slide * (expectedOutputMaximum / maximum);
                dist *= forceDown;
            }
            return dist;
        }

        private struct VectorXZ
        {
            public double X, Z;
            public static VectorXZ operator *(VectorXZ a, double b) => new() { X = a.X * b, Z = a.Z * b };
        }

        private static object Field(object o, string name) =>
            o.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)?.GetValue(o)
            ?? throw new MissingFieldException(o.GetType().Name, name);

        private static MethodInfo Method(string name) =>
            typeof(GenMaps).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new MissingMethodException(nameof(GenMaps), name);
    }

    internal static class ListExtensions
    {
        public static object[] Cast(this IList list)
        {
            var result = new object[list.Count];
            list.CopyTo(result, 0);
            return result;
        }
    }
}
