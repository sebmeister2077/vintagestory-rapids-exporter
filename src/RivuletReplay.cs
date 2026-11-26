using System;
using System.Collections.Generic;
using Vintagestory.API.Common;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.ServerMods;
using Vintagestory.ServerMods.NoObf;
using Func3 = System.Func<int, int, int, bool>;
using BlockLookup = System.Func<int, int, int, Vintagestory.API.Common.Block?>;

namespace RapidsExporter
{
    /// <summary>One mountain-side spring attempt (rapid or normal water), before terrain checks.</summary>
    public readonly record struct MountainAttempt(int Index, bool IsRapid, int X, int Y, int Z, bool Certain, float Likelihood);

    /// <summary>
    /// Re-runs the random number stream of vsessentials' GenRivulets.OnChunkColumnGen for one chunk
    /// column (same LCGRandom seeding, same call order) to find which mountain-side attempts roll a
    /// rapid and where, and re-evaluates tryGenMountainSideRivers' terrain checks.
    ///
    /// The number of attempts is RoundRandom(q) using random state left over from the previously
    /// generated chunk, i.e. it depends on generation order. Attempts below floor(q) always happen;
    /// attempt floor(q) happens with probability frac(q), which becomes that rapid's likelihood.
    /// </summary>
    public class RivuletReplay
    {
        private const int ChunkSize = 32;

        private readonly ICoreServerAPI sapi;
        private readonly long seed;
        private readonly int mapSizeY;
        private readonly int regionSize;
        private readonly float rapidChance;
        private readonly ModStdWorldGen? rivuletsGen;
        private readonly Block[] blocks;

        public RivuletReplay(ICoreServerAPI sapi)
        {
            this.sapi = sapi;
            seed = sapi.WorldManager.Seed;
            mapSizeY = sapi.WorldManager.MapSizeY;
            regionSize = sapi.WorldManager.RegionSize;
            rapidChance = GlobalConfig.GetInstance(sapi).waterRapidsChance * 2;
            rivuletsGen = sapi.ModLoader.GetModSystem<GenRivulets>();
            blocks = new Block[sapi.World.Blocks.Count];
            for (int i = 0; i < blocks.Length; i++) blocks[i] = sapi.World.Blocks[i];
        }

        public Block Air => blocks[0];

        /// <summary>Lowest Y a mountain-side spring source can have.</summary>
        public static float MinSpringY => TerraGenConfig.seaLevel * 1.1f + 10;

        public static bool PlainSpringsNeverPlace => MinSpringY > TerraGenConfig.seaLevel + 20;

        /// <summary>Mountain-side attempts with Y filled from the chunk's terrain height map.</summary>
        public List<MountainAttempt> MountainAttempts(IMapChunk mapChunk, int chunkX, int chunkZ)
        {
            var climateMap = (mapChunk.MapRegion ?? sapi.WorldManager.GetMapRegion(chunkX * ChunkSize / regionSize, chunkZ * ChunkSize / regionSize))?.ClimateMap;
            var heightMap = mapChunk.WorldGenTerrainHeightMap;
            if (climateMap == null || heightMap == null) return new List<MountainAttempt>();

            var attempts = MountainAttempts(climateMap, chunkX, chunkZ, (lx, lz, y) => y > heightMap[lz * ChunkSize + lx]);
            for (int i = 0; i < attempts.Count; i++) attempts[i] = WithY(attempts[i], heightMap[(attempts[i].Z - chunkZ * ChunkSize) * ChunkSize + attempts[i].X - chunkX * ChunkSize] - 2);
            return attempts;
        }

        public static MountainAttempt WithY(MountainAttempt a, int y) => a with { Y = y };

        /// <summary>Number of mountain-side attempts for the chunk (fractional) and whether rivulets generate at all.</summary>
        public float MountainSideQuantity(IntDataMap2D climateMap, int chunkX, int chunkZ, out int quantityWaterRivulets)
        {
            int regionChunkSize = regionSize / ChunkSize;
            float fac = (float)climateMap.InnerSize / regionChunkSize;
            int rlX = chunkX % regionChunkSize;
            int rlZ = chunkZ % regionChunkSize;

            int climateUpLeft = climateMap.GetUnpaddedInt((int)(rlX * fac), (int)(rlZ * fac));
            int climateUpRight = climateMap.GetUnpaddedInt((int)(rlX * fac + fac), (int)(rlZ * fac));
            int climateBotLeft = climateMap.GetUnpaddedInt((int)(rlX * fac), (int)(rlZ * fac + fac));
            int climateBotRight = climateMap.GetUnpaddedInt((int)(rlX * fac + fac), (int)(rlZ * fac + fac));
            int climateMid = GameMath.BiLerpRgbColor(0.5f, 0.5f, climateUpLeft, climateUpRight, climateBotLeft, climateBotRight);

            int rain = (climateMid >> 8) & 0xff;
            int humidity = climateMid & 0xff;
            int temp = (climateMid >> 16) & 0xff;

            quantityWaterRivulets = 2 * ((int)(160 * (rain + humidity) / 255f) * (mapSizeY / ChunkSize) - Math.Max(0, 100 - temp));
            if (Climate.GetScaledAdjustedTemperatureFloat(temp, 0) < -15) return 0;
            return Math.Max(0, quantityWaterRivulets / 400f);
        }

        /// <summary>
        /// Replays the RNG for one chunk. Y of the returned attempts is not filled in (int.MinValue); the
        /// surface check is only consulted where the generator compares a random Y with the terrain height.
        /// </summary>
        public List<MountainAttempt> MountainAttempts(IntDataMap2D climateMap, int chunkX, int chunkZ, Func3 isAboveSurface)
        {
            var result = new List<MountainAttempt>();
            float mountainSide = MountainSideQuantity(climateMap, chunkX, chunkZ, out int quantityWaterRivulets);
            if (mountainSide <= 0) return result;
            int certainCount = (int)mountainSide;
            float extraChance = mountainSide - certainCount;

            var rnd = new LCGRandom(seed);
            rnd.InitPositionSeed(chunkX, chunkZ);

            // tryGenRivulet: only the random draws matter (they all happen before any block checks).
            int surfaceY = (int)(TerraGenConfig.seaLevel * 1.1f);
            int aboveSurfaceHeight = mapSizeY - surfaceY;
            for (int i = 0; i < quantityWaterRivulets; i++)
            {
                int dx = 1 + rnd.NextInt(ChunkSize - 2);
                int y = Math.Min(1 + rnd.NextInt(surfaceY) + rnd.NextInt(aboveSurfaceHeight) * rnd.NextInt(aboveSurfaceHeight), mapSizeY - 2);
                int dz = 1 + rnd.NextInt(ChunkSize - 2);
                if (isAboveSurface(dx, dz, y)) rnd.NextInt(2);
            }

            int attempts = certainCount + (extraChance > 0 ? 1 : 0);
            for (int i = 0; i < attempts; i++)
            {
                bool rapid = rnd.NextDouble() < rapidChance;
                int dx = 4 + rnd.NextInt(ChunkSize - 8);
                int dz = 4 + rnd.NextInt(ChunkSize - 8);
                bool certain = i < certainCount;
                result.Add(new MountainAttempt(i, rapid, chunkX * ChunkSize + dx, int.MinValue, chunkZ * ChunkSize + dz, certain, certain ? 1f : extraChance));
            }
            return result;
        }

        public string? CheckPlacement(IServerChunk?[] column, MountainAttempt a, ref List<Cuboidi>? structures, ISet<int>? carved = null)
        {
            return CheckPlacement((lx, y, lz) => BlockAt(column, lx, y, lz), a, ref structures, walkStructures: true, carved);
        }

        /// <summary>
        /// tryGenMountainSideRivers' terrain and structure checks at the attempt's position. Returns the outflow
        /// direction code, or null if nothing would be placed. With <paramref name="carved"/>, the carved tunnel
        /// is recorded so later attempts see it. <paramref name="walkStructures"/> checks generated structures
        /// in loaded regions (needs the main thread / server worldgen); story locations are always checked.
        /// </summary>
        public string? CheckPlacement(BlockLookup blockAtLocal, MountainAttempt a, ref List<Cuboidi>? structures, bool walkStructures, ISet<int>? carved = null)
        {
            int chunkX = Math.DivRem(a.X, ChunkSize, out int dx);
            int chunkZ = Math.DivRem(a.Z, ChunkSize, out int dz);
            int y = a.Y;
            if (y < MinSpringY || y < 1 || y >= mapSizeY - 1) return null;
            if (!a.IsRapid && y - TerraGenConfig.seaLevel > 20) return null;

            Block? BlockAt(int lx, int by, int lz)
            {
                if (lx < 0 || lx >= ChunkSize || lz < 0 || lz >= ChunkSize || by < 0 || by >= mapSizeY) return null;
                if (carved != null && carved.Contains(CarveKey(lx, by, lz))) return blocks[0];
                return blockAtLocal(lx, by, lz);
            }

            Vec3i? dir = null;
            string? dirCode = null;
            int len = 0;
            foreach (var facing in BlockFacing.HORIZONTALS)
            {
                var block = BlockAt(dx + facing.Normali.X, y, dz + facing.Normali.Z);
                if (block == null || !block.SideSolid.All) return null;

                if (dir != null) continue;
                for (len = 1; len <= 4; len++)
                {
                    int fx = dx + facing.Normali.X * len, fz = dz + facing.Normali.Z * len;
                    block = BlockAt(fx, y, fz);
                    var below = BlockAt(fx, y - 1, fz);
                    if (block == null || below == null) break;
                    bool solid = block.SideSolid.All;
                    if ((len < 2 && !solid) || !below.SideSolid.All) break;
                    if (len >= 2 && block.BlockMaterial == EnumBlockMaterial.Air)
                    {
                        dir = facing.Normali;
                        dirCode = facing.Code.Substring(0, 1);
                        break;
                    }
                }
            }
            if (dir == null) return null;

            if (walkStructures && structures == null)
            {
                var found = new List<Cuboidi>();
                sapi.World.BlockAccessor.WalkStructures(
                    new BlockPos(chunkX * ChunkSize, 0, chunkZ * ChunkSize),
                    new BlockPos(chunkX * ChunkSize + ChunkSize, mapSizeY, chunkZ * ChunkSize + ChunkSize),
                    struc => { if (struc.SuppressRivulets) found.Add(struc.Location.Clone().GrowBy(1, 1, 1)); });
                structures = found;
            }

            var pos = new BlockPos(0);
            for (int k = 0; k <= len; k++)
            {
                pos.Set(a.X + k * dir.X, y, a.Z + k * dir.Z);
                if (structures != null) foreach (var c in structures) if (c.Contains(pos)) return null;
                if (rivuletsGen?.GetIntersectingStructure(pos.X, pos.Z, ModStdWorldGen.RivuletsHashCode) != null) return null;
            }

            if (carved != null)
                for (int k = 0; k <= len; k++) carved.Add(CarveKey(dx + k * dir.X, y, dz + k * dir.Z));
            return dirCode;
        }

        public static int CarveKey(int lx, int y, int lz) => (y * ChunkSize + lz) * ChunkSize + lx;

        private Block? BlockAt(IServerChunk?[] column, int lx, int y, int lz)
        {
            var chunk = column[y / ChunkSize];
            if (chunk?.Data == null) return null;
            int id = chunk.Data.GetBlockId((y % ChunkSize * ChunkSize + lz) * ChunkSize + lx, BlockLayersAccess.Solid);
            return id >= 0 && id < blocks.Length ? blocks[id] : null;
        }
    }
}
