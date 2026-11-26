using System;
using System.Collections.Generic;
using Newtonsoft.Json;

namespace RapidsExporter
{
    /// <summary>Persisted at ModConfig/rapidsexporter.json.</summary>
    public class RapidsExporterConfig
    {
        /// <summary>Copied verbatim into the export's "upstream" field (e.g. "tops.vintagestory.at").</summary>
        public string? Upstream { get; set; }

        /// <summary>
        /// Override for the spawn used to compute "rel" coordinates and the "worldSpawn" field.
        /// Leave null to use this world's default spawn. Set it when scanning a local copy of a
        /// server world so the relative coordinates match the ones players see on that server.
        /// </summary>
        public int? SpawnX { get; set; }
        public int? SpawnY { get; set; }
        public int? SpawnZ { get; set; }

        /// <summary>Seconds after which an unanswered chunk request is counted as failed.</summary>
        public int RequestTimeoutSeconds { get; set; } = 300;

        /// <summary>Fast mode: seconds after which an unanswered peek is redone as a normal (exact) load.</summary>
        public int PeekTimeoutSeconds { get; set; } = 20;

        /// <summary>
        /// Noise mode: re-check every chunk where the noise terrain predicts a rapid with an in-memory Terrain-pass
        /// peek (adds caves, soil and tall grass; makes results equal to fast mode). Costs one peek per ~150 chunks.
        /// </summary>
        public bool NoiseVerifyCandidates { get; set; } = true;

        /// <summary>Noise mode: verification peeks in flight at once.</summary>
        public int NoiseVerifyConcurrency { get; set; } = 8;

        /// <summary>
        /// With deletion enabled, a scanned column is deleted only once every column within this many
        /// chunks is scanned too, because worldgen of a column depends on neighbours this far out.
        /// </summary>
        public int DeleteNeighbourRadius { get; set; } = 4;

        public int MaxDeletesPerTick { get; set; } = 200;
    }

    public enum ScanMode
    {
        /// <summary>Full generation (load, or generate and save): real rapid blocks plus replay likelihoods.</summary>
        Exact,
        /// <summary>Terrain-pass-only generation in memory plus replay of the rapid generator: ~5x faster, approximate.</summary>
        Fast,
        /// <summary>No chunks at all: terrain computed per column from the seed (GenTerra port) on all CPU cores, plus replay.</summary>
        Noise
    }

    /// <summary>Persisted at ModData/rapidsexporter/&lt;savegame&gt;/job.json so long scans can be resumed.</summary>
    public class ScanJobState
    {
        public int CenterX { get; set; }
        public int CenterZ { get; set; }
        public int RadiusBlocks { get; set; }
        public ScanMode Mode { get; set; }
        /// <summary>Delete scanned columns from the save again (only for throwaway worlds!).</summary>
        public bool DeleteScannedChunks { get; set; }
        public int Concurrency { get; set; }
        public long TotalColumns { get; set; }

        /// <summary>All column ordinals &lt;= this value are finished; resume continues after it.</summary>
        public long CompletedThrough { get; set; } = -1;

        public bool Finished { get; set; }
        public DateTime StartedUtc { get; set; }
        public DateTime? FinishedUtc { get; set; }
        public List<int[]> FailedColumns { get; set; } = new();
        public List<int[]> PendingDelete { get; set; } = new();
        public List<int[]> FallbackColumns { get; set; } = new();
        public ReplayStats Stats { get; set; } = new();
    }

    /// <summary>One worldgen rapid source block ("rapidwater-still-*").</summary>
    public class RapidSource
    {
        public int X { get; set; }
        public int Y { get; set; }
        public int Z { get; set; }
        public string Code { get; set; } = "";

        /// <summary>Horizontal direction (n/e/s/w) of the carved outlet the water flows out of, if found.</summary>
        public string? Outflow { get; set; }

        /// <summary>
        /// Probability that this rapid exists in a world generated from the same seed and config: 1 for
        /// certain attempts, frac(attempt count) for the generation-order-dependent last attempt of a chunk.
        /// </summary>
        public float Likelihood { get; set; } = 1f;

        public bool Certain { get; set; } = true;

        /// <summary>True if the rapid block exists in the scanned world; false if only predicted by the replay.</summary>
        public bool Generated { get; set; } = true;

        [JsonIgnore]
        public long Key => PosKey(X, Y, Z);

        public static long PosKey(int x, int y, int z) => ((long)x << 36) ^ ((long)z << 12) ^ (uint)y;
    }
}
