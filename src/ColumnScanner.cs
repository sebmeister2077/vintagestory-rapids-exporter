using System;
using System.Collections.Generic;
using Vintagestory.API.Common;
using Vintagestory.API.Server;

namespace RapidsExporter
{
    /// <summary>Finds rapid-water source blocks in a chunk column.</summary>
    public class ColumnScanner
    {
        private const int ChunkSize = 32;
        private const int ChunkVolume = ChunkSize * ChunkSize * ChunkSize;

        private readonly bool[] isRapidSource;
        private readonly string?[] codeById;

        // Index offsets for the four horizontal neighbours, with the facing code used in the export.
        private static readonly (int dx, int dz, string code)[] Horizontals =
        {
            (0, -1, "n"), (1, 0, "e"), (0, 1, "s"), (-1, 0, "w")
        };

        public int RapidSourceBlockTypes { get; }

        public ColumnScanner(ICoreServerAPI sapi)
        {
            int maxId = 0;
            foreach (var block in sapi.World.Blocks)
            {
                if (block != null && block.Id > maxId) maxId = block.Id;
            }

            isRapidSource = new bool[maxId + 1];
            codeById = new string?[maxId + 1];
            foreach (var block in sapi.World.Blocks)
            {
                if (block?.Code == null) continue;
                // GenRivulets places gcfg.rivuletRapidWaterBlockCode ("rapidwater-still-7"); flowing rapid water spreads from it.
                if (block.Code.Path.StartsWith("rapidwater-still-", StringComparison.Ordinal))
                {
                    isRapidSource[block.Id] = true;
                    codeById[block.Id] = block.Code.ToShortString();
                    RapidSourceBlockTypes++;
                }
            }
        }

        public List<RapidSource> Scan(IServerChunk?[] column, int chunkX, int chunkZ)
        {
            var found = new List<RapidSource>();
            for (int cy = 0; cy < column.Length; cy++)
            {
                var chunk = column[cy];
                if (chunk == null) continue;

                chunk.Unpack_ReadOnly();
                var data = chunk.Data;
                if (data == null) continue;

                for (int index = 0; index < ChunkVolume; index++)
                {
                    int fluidId = data.GetFluid(index);
                    if (fluidId <= 0 || fluidId >= isRapidSource.Length || !isRapidSource[fluidId]) continue;

                    int lx = index % ChunkSize;
                    int lz = (index / ChunkSize) % ChunkSize;
                    int ly = index / (ChunkSize * ChunkSize);

                    found.Add(new RapidSource
                    {
                        X = chunkX * ChunkSize + lx,
                        Y = cy * ChunkSize + ly,
                        Z = chunkZ * ChunkSize + lz,
                        Code = codeById[fluidId]!,
                        Outflow = FindOutflow(data, lx, ly, lz)
                    });
                }
            }
            return found;
        }

        // The generator carves a horizontal tunnel (solid layer = air) from the source to the mountain face;
        // all other horizontal neighbours are required to be solid at generation time.
        private static string? FindOutflow(IChunkBlocks data, int lx, int ly, int lz)
        {
            foreach (var (dx, dz, code) in Horizontals)
            {
                int nx = lx + dx, nz = lz + dz;
                if (nx < 0 || nx >= ChunkSize || nz < 0 || nz >= ChunkSize) continue;
                int nIndex = (ly * ChunkSize + nz) * ChunkSize + nx;
                if (data.GetBlockId(nIndex, BlockLayersAccess.Solid) == 0) return code;
            }
            return null;
        }
    }
}
