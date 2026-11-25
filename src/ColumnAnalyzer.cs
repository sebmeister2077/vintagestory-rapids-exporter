using System.Collections.Generic;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.ServerMods;
using Vintagestory.ServerMods.NoObf;

namespace RapidsExporter
{
    /// <summary>Counters showing how well the replay agrees with real generation (exact mode).</summary>
    public class ReplayStats
    {
        /// <summary>Rapids in the generated chunks that the replay predicted at the same spot.</summary>
        public long Matched { get; set; }
        /// <summary>Rapids in the generated chunks the replay did not predict (should stay ~0).</summary>
        public long Unexplained { get; set; }
        /// <summary>Certain attempts whose checks pass on the generated chunk but no rapid exists (should stay ~0).</summary>
        public long CertainMissing { get; set; }
        /// <summary>Order-dependent attempts that did not happen in this world but would succeed if rolled.</summary>
        public long PossibleNotGenerated { get; set; }
        /// <summary>Fast mode: rapids predicted from terrain-only chunks.</summary>
        public long Predicted { get; set; }
        /// <summary>Fast mode: peeks the server never answered, re-done as a full (exact) load.</summary>
        public long PeekFallbacks { get; set; }

        public void Add(ReplayStats o)
        {
            Matched += o.Matched; Unexplained += o.Unexplained; CertainMissing += o.CertainMissing;
            PossibleNotGenerated += o.PossibleNotGenerated; Predicted += o.Predicted; PeekFallbacks += o.PeekFallbacks;
        }

        public override string ToString() => $"replay: matched {Matched}, unexplained {Unexplained}, certain-missing {CertainMissing}, possible-not-generated {PossibleNotGenerated}, predicted {Predicted}, peek fallbacks {PeekFallbacks}";
    }

    public class ColumnAnalyzer
    {
        private readonly ColumnScanner scanner;
        private readonly RivuletReplay replay;
        private readonly string rapidSourceCode;

        public int RapidSourceBlockTypes => scanner.RapidSourceBlockTypes;

        public ColumnAnalyzer(ICoreServerAPI sapi)
        {
            scanner = new ColumnScanner(sapi);
            replay = new RivuletReplay(sapi);
            rapidSourceCode = GlobalConfig.GetInstance(sapi).rivuletRapidWaterBlockCode.ToShortString();
        }

        /// <summary>Fully generated column: real rapid blocks, annotated with the replay's likelihood.</summary>
        public List<RapidSource> AnalyzeGenerated(IServerChunk?[] column, int chunkX, int chunkZ, ReplayStats stats)
        {
            var found = new Dictionary<long, RapidSource>();
            foreach (var r in scanner.Scan(column, chunkX, chunkZ)) found[r.Key] = r;

            var result = new List<RapidSource>();
            var mapChunk = FirstMapChunk(column);
            if (mapChunk != null)
            {
                List<Cuboidi>? structures = null;
                foreach (var a in replay.MountainAttempts(mapChunk, chunkX, chunkZ))
                {
                    if (!a.IsRapid) continue;
                    long key = RapidSource.PosKey(a.X, a.Y, a.Z);
                    if (found.Remove(key, out var real))
                    {
                        real.Likelihood = a.Likelihood;
                        real.Certain = a.Certain;
                        result.Add(real);
                        stats.Matched++;
                        continue;
                    }

                    // The attempt did not place a rapid here: either the terrain checks failed, or (only for
                    // the order-dependent attempt) it was not rolled in this world. Placing happens last, so
                    // the generated blocks are exactly what that attempt would have seen.
                    string? outflow = replay.CheckPlacement(column, a, ref structures);
                    if (outflow == null) continue;
                    if (a.Certain)
                    {
                        stats.CertainMissing++;
                        continue;
                    }
                    stats.PossibleNotGenerated++;
                    result.Add(Predicted(a, outflow, generated: false));
                }
            }

            foreach (var r in found.Values)
            {
                stats.Unexplained++;
                result.Add(r);
            }
            return result;
        }

        /// <summary>Terrain-pass-only column: simulate every mountain-side attempt in order, including tunnel carving.</summary>
        public List<RapidSource> AnalyzeTerrainOnly(IServerChunk?[] column, int chunkX, int chunkZ, ReplayStats stats)
        {
            var result = new List<RapidSource>();
            var mapChunk = FirstMapChunk(column);
            if (mapChunk == null) return result;

            List<Cuboidi>? structures = null;
            var carved = new HashSet<int>();
            foreach (var a in replay.MountainAttempts(mapChunk, chunkX, chunkZ))
            {
                string? outflow = replay.CheckPlacement(column, a, ref structures, carved);
                if (outflow == null || !a.IsRapid) continue;
                stats.Predicted++;
                result.Add(Predicted(a, outflow, generated: false));
            }
            return result;
        }

        private RapidSource Predicted(MountainAttempt a, string outflow, bool generated) => new()
        {
            X = a.X, Y = a.Y, Z = a.Z,
            Code = rapidSourceCode,
            Outflow = outflow,
            Likelihood = a.Likelihood,
            Certain = a.Certain,
            Generated = generated
        };

        private static Vintagestory.API.Common.IMapChunk? FirstMapChunk(IServerChunk?[] column)
        {
            foreach (var c in column) if (c?.MapChunk != null) return c.MapChunk;
            return null;
        }
    }
}
