using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using RapidsExporter.Noise;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;

namespace RapidsExporter
{
    /// <summary>
    /// Walks every chunk column of a square area, map region by map region (spiralling out from the
    /// center), and records rapids:
    /// - Exact mode: the server loads each column (generating and saving it if missing); real rapid
    ///   blocks are found and annotated by <see cref="RivuletReplay"/>.
    /// - Fast mode: each column is generated in memory up to the Terrain pass only and the rapid
    ///   generator is replayed on it. One real "anchor" column per region keeps the map region loaded,
    ///   otherwise every peek would regenerate the whole region.
    /// Optionally deletes generated chunks/regions again so the save does not grow. State and results
    /// are persisted so the job can be resumed.
    /// </summary>
    public class RapidScanJob
    {
        private const int ChunkSize = 32;
        private const int TickMs = 100;
        private const int SaveEveryMs = 10_000;
        private const int ProgressLogEveryMs = 30_000;

        private readonly ICoreServerAPI sapi;
        private readonly ILogger log;
        private readonly Func<RapidsExporterConfig> getConfig;
        private readonly ColumnAnalyzer analyzer;
        private readonly string folder;
        private readonly object sync = new();

        public ScanJobState State { get; }
        public Dictionary<long, RapidSource> Results { get; } = new();

        private readonly (int minCx, int minCz, int maxCx, int maxCz) bounds;
        private readonly int areaWidth;
        private readonly BitArray scanned;
        private readonly int regionChunks;
        private readonly List<(int rx, int rz)> regions;
        private readonly Dictionary<(int rx, int rz), int> regionIndex = new();
        private int[] regionRemaining = Array.Empty<int>();
        private bool[] regionCleaned = Array.Empty<bool>();

        // Regions are processed in 2x2 blocks; fast mode loads 4 adjacent anchor columns at a block's center
        // corner, which keeps all 4 map regions loaded for roughly the cost of a single anchor.
        private readonly List<(int bx, int bz)> blocks = new();
        private readonly int[] regionBlock;
        private int[] blockRemaining = Array.Empty<int>();
        private bool[] blockCleaned = Array.Empty<bool>();

        private IEnumerator<ColumnRef>? cursor;
        private ColumnRef? pending;
        private bool enumerationDone;
        private long nextOrdinal;
        private readonly Dictionary<long, (ColumnRef col, long dispatchedMs, bool peek)> outstanding = new();
        private readonly SortedSet<long> finishedAboveWatermark = new();

        private sealed class Anchor
        {
            public readonly List<(int cx, int cz)> Columns = new();
            public int LoadedCount;
            public bool TimedOut;
            public long RequestedMs;
            public bool Ready => TimedOut || LoadedCount >= Columns.Count;
        }
        private readonly Dictionary<int, Anchor> anchors = new();

        private enum OpKind { DeleteColumn, DeleteRegion, UnloadColumn }
        private readonly record struct WorldOp(OpKind Kind, int X, int Z);

        // Exact mode: scanned columns waiting until every in-area column within DeleteRadius is scanned too.
        private readonly HashSet<(int cx, int cz)> pendingDelete = new();
        private readonly Queue<WorldOp> opQueue = new();
        private IEnumerator<WorldOp>? sweep;
        private bool sweepDone;
        private long columnsDeleted, regionsDeleted;

        private long listenerId = -1;
        private int runId;
        private readonly Stopwatch runClock = new();
        private long columnsDoneThisRun;
        private long lastSaveMs, lastProgressMs;
        private StreamWriter? resultWriter;
        private IServerPlayer? caller;

        public bool Running => listenerId >= 0;

        public List<RapidSource> SnapshotResults()
        {
            lock (sync) return Results.Values.ToList();
        }

        public string Folder => folder;

        private bool Fast => State.Mode == ScanMode.Fast;

        private bool NoiseMode => State.Mode == ScanMode.Noise;

        private NoiseTerrain? noiseTerrain;
        private readonly Func<NoiseTerrain> getNoiseTerrain;

        private int DeleteRadius => Math.Max(1, getConfig().DeleteNeighbourRadius);

        private string StatePath => Path.Combine(folder, "job.json");
        private string ResultsPath => Path.Combine(folder, "rapids.jsonl");

        public RapidScanJob(ICoreServerAPI sapi, ILogger log, Func<RapidsExporterConfig> getConfig, Func<NoiseTerrain> getNoiseTerrain, string folder, ScanJobState state)
        {
            this.sapi = sapi;
            this.log = log;
            this.getConfig = getConfig;
            this.getNoiseTerrain = getNoiseTerrain;
            this.folder = folder;
            State = state;
            analyzer = new ColumnAnalyzer(sapi);
            bounds = Bounds(state.CenterX, state.CenterZ, state.RadiusBlocks);
            areaWidth = bounds.maxCx - bounds.minCx + 1;
            scanned = new BitArray(checked((int)state.TotalColumns));
            regionChunks = sapi.WorldManager.RegionSize / ChunkSize;
            regions = SortedRegions();
            regionBlock = new int[regions.Count];
            var blockIndex = new Dictionary<(int, int), int>();
            for (int i = 0; i < regions.Count; i++)
            {
                regionIndex[regions[i]] = i;
                var b = (Util.FloorDiv(regions[i].rx, 2), Util.FloorDiv(regions[i].rz, 2));
                if (!blockIndex.TryGetValue(b, out int bi))
                {
                    bi = blocks.Count;
                    blockIndex[b] = bi;
                    blocks.Add(b);
                }
                regionBlock[i] = bi;
            }
            Directory.CreateDirectory(folder);
            LoadResults();
        }

        public static ScanJobState? TryLoadState(string folder)
        {
            string path = Path.Combine(folder, "job.json");
            if (!File.Exists(path)) return null;
            return JsonConvert.DeserializeObject<ScanJobState>(File.ReadAllText(path));
        }

        public static void Reset(string folder)
        {
            foreach (var name in new[] { "job.json", "rapids.jsonl" })
            {
                string path = Path.Combine(folder, name);
                if (File.Exists(path)) File.Delete(path);
            }
        }

        public void Start(IServerPlayer? caller)
        {
            if (Running || State.Finished) return;
            if (NoiseMode) noiseTerrain ??= getNoiseTerrain();
            this.caller = caller;

            if (State.Mode == ScanMode.Exact && analyzer.RapidSourceBlockTypes == 0)
                Notify("WARNING: no 'rapidwater-still-*' block types are registered; nothing can be found.");

            runId++;
            regionRemaining = new int[regions.Count];
            regionCleaned = new bool[regions.Count];
            for (int i = 0; i < regions.Count; i++) regionRemaining[i] = RegionColumns(i).Count();

            cursor = EnumerateColumns().GetEnumerator();
            nextOrdinal = 0;
            long skip = State.CompletedThrough + 1;
            scanned.SetAll(false);
            while (nextOrdinal < skip && cursor.MoveNext())
            {
                MarkScanned(cursor.Current.Cx, cursor.Current.Cz);
                regionRemaining[cursor.Current.Region]--;
                nextOrdinal++;
            }
            // Regions/blocks finished in an earlier run were cleaned up back then.
            blockRemaining = new int[blocks.Count];
            for (int i = 0; i < regions.Count; i++)
            {
                regionCleaned[i] = regionRemaining[i] == 0;
                blockRemaining[regionBlock[i]] += regionRemaining[i];
            }
            blockCleaned = blockRemaining.Select(r => r == 0).ToArray();

            pending = null;
            enumerationDone = false;
            outstanding.Clear();
            finishedAboveWatermark.Clear();
            anchors.Clear();
            pendingDelete.Clear();
            opQueue.Clear();
            sweep = null;
            sweepDone = false;
            foreach (var c in State.PendingDelete) pendingDelete.Add((c[0], c[1]));
            columnsDoneThisRun = 0;
            lastSaveMs = lastProgressMs = 0;
            runClock.Restart();

            resultWriter = new StreamWriter(new FileStream(ResultsPath, FileMode.Append, FileAccess.Write, FileShare.Read));
            SaveState();

            listenerId = sapi.Event.RegisterGameTickListener(_ => OnTick(), TickMs);
            Notify($"Scanning {State.TotalColumns - skip} of {State.TotalColumns} chunk columns in {regions.Count} regions (mode={State.Mode}, concurrency={State.Concurrency}, center={State.CenterX},{State.CenterZ}, radius={State.RadiusBlocks}, deleteScannedChunks={State.DeleteScannedChunks}). Use /rapids status.");

            if (NoiseMode) StartNoiseWorkers();
        }

        // ---- Noise mode: own worker threads, no chunks involved -------------------------------------

        private void StartNoiseWorkers()
        {
            int myRun = runId;
            for (int i = 0; i < State.Concurrency; i++)
            {
                new System.Threading.Thread(() => NoiseWorker(myRun))
                {
                    IsBackground = true,
                    Name = "rapidsexporter-noise-" + i,
                    Priority = System.Threading.ThreadPriority.BelowNormal
                }.Start();
            }
        }

        private void NoiseWorker(int myRun)
        {
            while (true)
            {
                ColumnRef col;
                lock (sync)
                {
                    if (myRun != runId || enumerationDone || cursor == null) return;
                    if (!cursor.MoveNext())
                    {
                        enumerationDone = true;
                        return;
                    }
                    col = cursor.Current with { Ordinal = nextOrdinal++ };
                    outstanding[col.Ordinal] = (col, runClock.ElapsedMilliseconds, false);
                }

                List<RapidSource>? found = null;
                var stats = new ReplayStats();
                bool failed = false;
                try
                {
                    found = analyzer.AnalyzeNoise(noiseTerrain!, col.Cx, col.Cz, stats);
                }
                catch (Exception e)
                {
                    failed = true;
                    log.Error("[rapids] Noise analysis of column {0},{1} failed: {2}", col.Cx, col.Cz, e);
                }

                if (!failed && found!.Count > 0 && getConfig().NoiseVerifyCandidates)
                {
                    // Caves, soil and tall grass are not in the noise terrain; let the server generate this chunk's
                    // Terrain pass in memory and decide with the real blocks (same as fast mode).
                    lock (sync)
                    {
                        if (myRun != runId) return;
                        outstanding[col.Ordinal] = (col, long.MaxValue / 4, false);
                        verifyQueue.Enqueue(new VerifyItem(col, found, stats));
                    }
                    while (verifyQueue.Count > MaxVerifyBacklog && myRun == runId) System.Threading.Thread.Sleep(20);
                    continue;
                }
                Complete(myRun, col, found, stats, failed);
            }
        }

        private const int MaxVerifyBacklog = 256;

        private sealed record VerifyItem(ColumnRef Col, List<RapidSource> NoiseFound, ReplayStats NoiseStats);

        private readonly System.Collections.Concurrent.ConcurrentQueue<VerifyItem> verifyQueue = new();
        private readonly Dictionary<long, VerifyItem> verifyInFlight = new();

        /// <summary>Main thread (tick).</summary>
        private void DispatchVerifyPeeks()
        {
            int limit = Math.Max(1, getConfig().NoiseVerifyConcurrency);
            while (verifyInFlight.Count < limit && verifyQueue.TryDequeue(out var item))
            {
                var col = item.Col;
                verifyInFlight[col.Ordinal] = item;
                outstanding[col.Ordinal] = (col, runClock.ElapsedMilliseconds, true);
                int myRun = runId;
                sapi.WorldManager.PeekChunkColumn(col.Cx, col.Cz, new ChunkPeekOptions
                {
                    UntilPass = EnumWorldGenPass.Terrain,
                    OnGenerated = columns =>
                    {
                        lock (sync)
                        {
                            if (myRun != runId || !verifyInFlight.Remove(col.Ordinal)) return;
                        }
                        var stats = item.NoiseStats;
                        List<RapidSource> found;
                        try
                        {
                            if (columns == null || !columns.TryGetValue(new Vec2i(col.Cx, col.Cz), out var chunks) || chunks == null)
                                throw new InvalidOperationException("peek returned no chunks");
                            var verifyStats = new ReplayStats();
                            found = analyzer.AnalyzeTerrainOnly(chunks, col.Cx, col.Cz, verifyStats);
                            var noiseKeys = item.NoiseFound.Select(r => r.Key).ToHashSet();
                            var realKeys = found.Select(r => r.Key).ToHashSet();
                            stats.Verified++;
                            stats.VerifyRejected += noiseKeys.Count(k => !realKeys.Contains(k));
                            stats.VerifyAdded += realKeys.Count(k => !noiseKeys.Contains(k));
                            stats.Predicted += found.Count - item.NoiseFound.Count;
                        }
                        catch (Exception e)
                        {
                            log.Warning("[rapids] Verifying column {0},{1} failed, keeping the noise result: {2}", col.Cx, col.Cz, e.Message);
                            found = item.NoiseFound;
                            stats.PeekFallbacks++;
                        }
                        Complete(myRun, col, found, stats, failed: false);
                    }
                });
            }
        }

        /// <summary>Stops dispatching; in-flight results arriving later are ignored. Progress is kept.</summary>
        public void Stop(string reason)
        {
            if (!Running) return;
            sapi.Event.UnregisterGameTickListener(listenerId);
            listenerId = -1;
            lock (sync)
            {
                runId++;
                outstanding.Clear();
                verifyQueue.Clear();
                verifyInFlight.Clear();
                finishedAboveWatermark.Clear();
                foreach (var a in anchors.Values)
                    foreach (var (cx, cz) in a.Columns) sapi.WorldManager.UnloadChunkColumn(cx, cz);
                anchors.Clear();
                foreach (var op in opQueue)
                {
                    if (op.Kind == OpKind.DeleteColumn) pendingDelete.Add((op.X, op.Z));
                }
                opQueue.Clear();
                SaveState();
                resultWriter?.Dispose();
                resultWriter = null;
            }
            Notify($"Scan stopped ({reason}). {State.CompletedThrough + 1}/{State.TotalColumns} columns done, {Results.Count} rapids. Use /rapids resume to continue.");
        }

        public string StatusText()
        {
            lock (sync)
            {
                long done = State.CompletedThrough + 1 + finishedAboveWatermark.Count;
                double pct = State.TotalColumns == 0 ? 100 : 100.0 * done / State.TotalColumns;
                double secs = runClock.Elapsed.TotalSeconds;
                double rate = secs > 0 ? columnsDoneThisRun / secs : 0;
                string eta = rate > 0 && Running ? TimeSpan.FromSeconds((State.TotalColumns - done) / rate).ToString(@"d\.hh\:mm\:ss") : "-";
                string phase = State.Finished ? "finished" : Running ? "running" : "paused";
                string deletes = State.DeleteScannedChunks ? $", deleted {columnsDeleted} columns/{regionsDeleted} regions (queued {pendingDelete.Count + opQueue.Count})" : "";
                return $"[rapids] {phase}: {done}/{State.TotalColumns} columns ({pct:F2}%), {Results.Count} rapids, " +
                       $"{rate:F1} columns/s, ETA {eta}, in flight {outstanding.Count}, failed {State.FailedColumns.Count}{deletes}, " +
                       $"server gen queue {sapi.WorldManager.CurrentGeneratingChunkCount}, mode={State.Mode}; {State.Stats}";
            }
        }

        private void OnTick()
        {
            var timedOut = new List<ColumnRef>();
            var noiseFallbacks = new List<VerifyItem>();
            lock (sync)
            {
                long now = runClock.ElapsedMilliseconds;
                long timeoutMs = Math.Max(10, getConfig().RequestTimeoutSeconds) * 1000L;
                long peekTimeoutMs = Math.Max(5, getConfig().PeekTimeoutSeconds) * 1000L;
                var fallbacks = new List<ColumnRef>();
                foreach (var kv in outstanding)
                {
                    if (kv.Value.peek && now - kv.Value.dispatchedMs > peekTimeoutMs) fallbacks.Add(kv.Value.col);
                    else if (now - kv.Value.dispatchedMs > timeoutMs) timedOut.Add(kv.Value.col);
                }
                foreach (var col in fallbacks)
                {
                    if (NoiseMode)
                    {
                        // Unanswered verification peek: keep the noise result rather than generating and saving the chunk.
                        if (verifyInFlight.Remove(col.Ordinal, out var item)) noiseFallbacks.Add(item);
                        continue;
                    }
                    // The server occasionally drops peeks (seen next to freshly generated anchor columns): load the
                    // column normally instead, which also gives the exact result for it.
                    State.Stats.PeekFallbacks++;
                    State.FallbackColumns.Add(new[] { col.Cx, col.Cz });
                    DispatchLoad(col);
                }
                foreach (var a in anchors.Values)
                {
                    if (!a.Ready && now - a.RequestedMs > timeoutMs)
                    {
                        log.Warning("[rapids] Anchor columns near {0},{1} timed out; peeking without them (slower).", a.Columns[0].cx, a.Columns[0].cz);
                        a.TimedOut = true;
                    }
                }
            }
            foreach (var item in noiseFallbacks)
            {
                log.Warning("[rapids] Verification peek of column {0},{1} unanswered; keeping the noise result.", item.Col.Cx, item.Col.Cz);
                item.NoiseStats.PeekFallbacks++;
                Complete(runId, item.Col, item.NoiseFound, item.NoiseStats, failed: false);
            }
            foreach (var col in timedOut)
            {
                log.Warning("[rapids] Column {0},{1} timed out; recorded as failed.", col.Cx, col.Cz);
                Complete(runId, col, null, null, failed: true);
            }

            lock (sync)
            {
                ProcessOps();
                DispatchMore();

                if (enumerationDone && outstanding.Count == 0)
                {
                    if (sweep == null)
                    {
                        if (State.DeleteScannedChunks) Notify("All columns scanned; deleting remaining generated chunks and regions from the save...");
                        sweep = FinalSweep().GetEnumerator();
                    }
                    if (opQueue.Count == 0 && sweepDone)
                    {
                        FinishLocked();
                        return;
                    }
                }

                long now = runClock.ElapsedMilliseconds;
                if (now - lastSaveMs > SaveEveryMs)
                {
                    lastSaveMs = now;
                    SaveState();
                    resultWriter?.Flush();
                }
            }

            if (runClock.ElapsedMilliseconds - lastProgressMs > ProgressLogEveryMs)
            {
                lastProgressMs = runClock.ElapsedMilliseconds;
                Notify(StatusText());
            }
        }

        private void DispatchMore()
        {
            if (NoiseMode)
            {
                DispatchVerifyPeeks();
                return;
            }
            while (outstanding.Count < State.Concurrency)
            {
                if (pending == null)
                {
                    if (enumerationDone || cursor == null || !cursor.MoveNext())
                    {
                        enumerationDone = true;
                        return;
                    }
                    pending = cursor.Current with { Ordinal = nextOrdinal++ };
                }

                var col = pending.Value;
                if (Fast)
                {
                    int block = regionBlock[col.Region];
                    EnsureAnchor(block);
                    if (block + 1 < blocks.Count) EnsureAnchor(block + 1);
                    if (!anchors[block].Ready) return;
                    pending = null;
                    DispatchPeek(col);
                }
                else
                {
                    pending = null;
                    DispatchLoad(col);
                }
            }
        }

        /// <summary>Corner chunk coordinates shared by the 4 regions of a block.</summary>
        private (int cx, int cz) BlockCenter(int block) => ((blocks[block].bx * 2 + 1) * regionChunks, (blocks[block].bz * 2 + 1) * regionChunks);

        private void EnsureAnchor(int block)
        {
            if (anchors.ContainsKey(block) || blockRemaining[block] == 0) return;
            var (ccx, ccz) = BlockCenter(block);
            var anchor = new Anchor { RequestedMs = runClock.ElapsedMilliseconds };
            anchor.Columns.AddRange(new[] { (ccx - 1, ccz - 1), (ccx, ccz - 1), (ccx - 1, ccz), (ccx, ccz) });
            anchors[block] = anchor;
            int myRun = runId;
            foreach (var (cx, cz) in anchor.Columns)
            {
                sapi.WorldManager.LoadChunkColumnPriority(cx, cz, new ChunkLoadOptions
                {
                    KeepLoaded = true,
                    OnLoaded = () => { lock (sync) { if (myRun == runId) anchor.LoadedCount++; } }
                });
            }
        }

        private void DispatchLoad(ColumnRef col)
        {
            outstanding[col.Ordinal] = (col, runClock.ElapsedMilliseconds, false);
            int myRun = runId;
            sapi.WorldManager.LoadChunkColumnPriority(col.Cx, col.Cz, new ChunkLoadOptions
            {
                OnLoaded = () =>
                {
                    List<RapidSource>? found = null;
                    var stats = new ReplayStats();
                    bool failed;
                    try
                    {
                        int chunksY = sapi.WorldManager.MapSizeY / ChunkSize;
                        var column = new IServerChunk?[chunksY];
                        for (int cy = 0; cy < chunksY; cy++) column[cy] = sapi.WorldManager.GetChunk(col.Cx, cy, col.Cz);
                        failed = column.All(c => c == null);
                        if (!failed) found = analyzer.AnalyzeGenerated(column, col.Cx, col.Cz, stats);
                    }
                    catch (Exception e)
                    {
                        failed = true;
                        log.Error("[rapids] Scanning column {0},{1} failed: {2}", col.Cx, col.Cz, e);
                    }
                    Complete(myRun, col, found, stats, failed);
                }
            });
        }

        private void DispatchPeek(ColumnRef col)
        {
            outstanding[col.Ordinal] = (col, runClock.ElapsedMilliseconds, true);
            int myRun = runId;
            sapi.WorldManager.PeekChunkColumn(col.Cx, col.Cz, new ChunkPeekOptions
            {
                UntilPass = EnumWorldGenPass.Terrain,
                OnGenerated = columns =>
                {
                    List<RapidSource>? found = null;
                    var stats = new ReplayStats();
                    bool failed = false;
                    try
                    {
                        if (columns != null && columns.TryGetValue(new Vec2i(col.Cx, col.Cz), out var chunks) && chunks != null)
                            found = analyzer.AnalyzeTerrainOnly(chunks, col.Cx, col.Cz, stats);
                        else
                            failed = true;
                    }
                    catch (Exception e)
                    {
                        failed = true;
                        log.Error("[rapids] Analyzing peeked column {0},{1} failed: {2}", col.Cx, col.Cz, e);
                    }
                    Complete(myRun, col, found, stats, failed);
                }
            });
        }

        private void Complete(int fromRun, ColumnRef col, List<RapidSource>? found, ReplayStats? stats, bool failed)
        {
            lock (sync)
            {
                if (fromRun != runId || !outstanding.Remove(col.Ordinal)) return;
                columnsDoneThisRun++;

                if (failed) State.FailedColumns.Add(new[] { col.Cx, col.Cz });
                if (stats != null) State.Stats.Add(stats);

                if (found != null)
                {
                    foreach (var rapid in found)
                    {
                        if (Results.ContainsKey(rapid.Key)) continue;
                        Results[rapid.Key] = rapid;
                        resultWriter?.WriteLine(JsonConvert.SerializeObject(rapid));
                    }
                }

                MarkScanned(col.Cx, col.Cz);
                if (State.DeleteScannedChunks && !Fast)
                {
                    pendingDelete.Add((col.Cx, col.Cz));
                    QueueDeletableAround(col.Cx, col.Cz);
                }

                if (--regionRemaining[col.Region] == 0) OnRegionFinished(col.Region);
                if (--blockRemaining[regionBlock[col.Region]] == 0) OnBlockFinished(regionBlock[col.Region]);

                // Advance the contiguous watermark used for resuming.
                finishedAboveWatermark.Add(col.Ordinal);
                while (finishedAboveWatermark.Count > 0 && finishedAboveWatermark.Min == State.CompletedThrough + 1)
                {
                    finishedAboveWatermark.Remove(finishedAboveWatermark.Min);
                    State.CompletedThrough++;
                }
            }
        }

        // ---- Chunk/region cleanup --------------------------------------------------------------------
        // Exact mode: generating a column to "Done" needs its neighbours at earlier passes, which need theirs,
        // and so on (about 4 columns out). A scanned column is therefore only deleted once every in-area column
        // within that radius is scanned. Neighbour generation that was still in flight re-saves a few of them,
        // so whole regions are swept again (and their map region deleted) once they and all 8 neighbouring
        // regions are finished. Fast mode only ever saves the anchor columns and their neighbourhood around
        // the block's center corner, so a block is swept as soon as it is finished.

        private const int AnchorSweepRadius = 8;

        private void OnBlockFinished(int block)
        {
            if (!Fast || !anchors.Remove(block, out var anchor)) return;
            if (State.DeleteScannedChunks)
            {
                QueueBlockCleanup(block);
                // Regions deleted earlier can be re-saved while neighbouring chunks still held them; by now nothing does.
                int earlier = block - RegionRedeleteLagBlocks;
                if (earlier >= 0 && blockCleaned[earlier])
                    foreach (var op in BlockCleanupOps(earlier)) if (op.Kind == OpKind.DeleteRegion) opQueue.Enqueue(op);
            }
            else foreach (var (cx, cz) in anchor.Columns) opQueue.Enqueue(new WorldOp(OpKind.UnloadColumn, cx, cz));
        }

        private const int RegionRedeleteLagBlocks = 4;

        private IEnumerable<WorldOp> BlockCleanupOps(int block)
        {
            var (ccx, ccz) = BlockCenter(block);
            for (int cz = ccz - AnchorSweepRadius; cz < ccz + AnchorSweepRadius; cz++)
                for (int cx = ccx - AnchorSweepRadius; cx < ccx + AnchorSweepRadius; cx++)
                    yield return new WorldOp(OpKind.DeleteColumn, cx, cz);
            var (bx, bz) = blocks[block];
            for (int dz = 0; dz < 2; dz++)
                for (int dx = 0; dx < 2; dx++)
                    yield return new WorldOp(OpKind.DeleteRegion, bx * 2 + dx, bz * 2 + dz);
        }

        private void QueueBlockCleanup(int block)
        {
            blockCleaned[block] = true;
            foreach (var op in BlockCleanupOps(block)) opQueue.Enqueue(op);
        }

        private void OnRegionFinished(int region)
        {
            if (Fast || !State.DeleteScannedChunks) return;

            var (rx, rz) = regions[region];
            for (int dz = -1; dz <= 1; dz++)
                for (int dx = -1; dx <= 1; dx++)
                {
                    if (!regionIndex.TryGetValue((rx + dx, rz + dz), out int q) || regionCleaned[q] || regionRemaining[q] != 0) continue;
                    if (NeighbourRegionsFinished(q)) QueueRegionCleanup(q);
                }
        }

        private bool NeighbourRegionsFinished(int region)
        {
            var (rx, rz) = regions[region];
            for (int dz = -1; dz <= 1; dz++)
                for (int dx = -1; dx <= 1; dx++)
                    if (regionIndex.TryGetValue((rx + dx, rz + dz), out int n) && regionRemaining[n] != 0) return false;
            return true;
        }

        private void QueueRegionCleanup(int region)
        {
            regionCleaned[region] = true;
            var (rx, rz) = regions[region];
            foreach (var c in RegionColumns(region))
            {
                pendingDelete.Remove((c.Cx, c.Cz));
                opQueue.Enqueue(new WorldOp(OpKind.DeleteColumn, c.Cx, c.Cz));
            }
            opQueue.Enqueue(new WorldOp(OpKind.DeleteRegion, rx, rz));
        }

        private void QueueDeletableAround(int cx, int cz)
        {
            int r = DeleteRadius;
            for (int dz = -r; dz <= r; dz++)
                for (int dx = -r; dx <= r; dx++)
                {
                    var c = (cx + dx, cz + dz);
                    if (pendingDelete.Contains(c) && NeighbourhoodScanned(c.Item1, c.Item2, r))
                    {
                        pendingDelete.Remove(c);
                        opQueue.Enqueue(new WorldOp(OpKind.DeleteColumn, c.Item1, c.Item2));
                    }
                }
        }

        private bool NeighbourhoodScanned(int cx, int cz, int r)
        {
            int x0 = Math.Max(bounds.minCx, cx - r), x1 = Math.Min(bounds.maxCx, cx + r);
            int z0 = Math.Max(bounds.minCz, cz - r), z1 = Math.Min(bounds.maxCz, cz + r);
            for (int z = z0; z <= z1; z++)
                for (int x = x0; x <= x1; x++)
                    if (!scanned[AreaIndex(x, z)]) return false;
            return true;
        }

        /// <summary>After the last column: release anchors, and in delete mode remove whatever is left (regions not swept yet, the ring of columns/regions generated around the area).</summary>
        private IEnumerable<WorldOp> FinalSweep()
        {
            foreach (var a in anchors.Values)
                foreach (var (cx, cz) in a.Columns) yield return new WorldOp(OpKind.UnloadColumn, cx, cz);
            if (!State.DeleteScannedChunks) yield break;

            if (Fast)
            {
                for (int b = 0; b < blocks.Count; b++)
                    if (!blockCleaned[b]) foreach (var op in BlockCleanupOps(b)) yield return op;

                // A fallback load generated that column's neighbourhood (about 5 columns out) to completion.
                const int fr = 6;
                foreach (var c in State.FallbackColumns)
                    for (int cz = c[1] - fr; cz <= c[1] + fr; cz++)
                        for (int cx = c[0] - fr; cx <= c[0] + fr; cx++)
                            yield return new WorldOp(OpKind.DeleteColumn, cx, cz);
            }
            else
            {
                foreach (var c in pendingDelete.ToList()) yield return new WorldOp(OpKind.DeleteColumn, c.cx, c.cz);
                for (int i = 0; i < regions.Count; i++)
                {
                    if (regionCleaned[i]) continue;
                    foreach (var c in RegionColumns(i)) yield return new WorldOp(OpKind.DeleteColumn, c.Cx, c.Cz);
                    yield return new WorldOp(OpKind.DeleteRegion, regions[i].rx, regions[i].rz);
                }

                int r = DeleteRadius + 1;
                for (int cz = bounds.minCz - r; cz <= bounds.maxCz + r; cz++)
                    for (int cx = bounds.minCx - r; cx <= bounds.maxCx + r; cx++)
                    {
                        bool inside = cx >= bounds.minCx && cx <= bounds.maxCx && cz >= bounds.minCz && cz <= bounds.maxCz;
                        if (!inside) yield return new WorldOp(OpKind.DeleteColumn, cx, cz);
                    }
            }

            // Map regions can be re-saved after deletion while neighbouring chunks still held them, so delete
            // every region of the area (and a 2-region ring) once more now that nothing is loaded any more.
            int rx0 = Util.FloorDiv(bounds.minCx, regionChunks) - 2, rx1 = Util.FloorDiv(bounds.maxCx, regionChunks) + 2;
            int rz0 = Util.FloorDiv(bounds.minCz, regionChunks) - 2, rz1 = Util.FloorDiv(bounds.maxCz, regionChunks) + 2;
            for (int rz = rz0; rz <= rz1; rz++)
                for (int rx = rx0; rx <= rx1; rx++)
                    yield return new WorldOp(OpKind.DeleteRegion, rx, rz);
        }

        private void ProcessOps()
        {
            int budget = Math.Max(1, getConfig().MaxDeletesPerTick);
            if (sapi.WorldManager.ChunkDeletionsInQueue > budget * 10) return;
            while (budget-- > 0)
            {
                WorldOp op;
                if (opQueue.Count > 0) op = opQueue.Dequeue();
                else if (sweep != null && !sweepDone && sweep.MoveNext()) op = sweep.Current;
                else
                {
                    if (sweep != null) sweepDone = true;
                    return;
                }

                switch (op.Kind)
                {
                    case OpKind.DeleteColumn:
                        sapi.WorldManager.DeleteChunkColumn(op.X, op.Z);
                        columnsDeleted++;
                        break;
                    case OpKind.DeleteRegion:
                        sapi.WorldManager.DeleteMapRegion(op.X, op.Z);
                        regionsDeleted++;
                        break;
                    case OpKind.UnloadColumn:
                        sapi.WorldManager.UnloadChunkColumn(op.X, op.Z);
                        break;
                }
            }
        }

        private int AreaIndex(int cx, int cz) => (cz - bounds.minCz) * areaWidth + (cx - bounds.minCx);

        private void MarkScanned(int cx, int cz) => scanned[AreaIndex(cx, cz)] = true;

        // ---- Lifecycle ------------------------------------------------------------------------------

        private void FinishLocked()
        {
            sapi.Event.UnregisterGameTickListener(listenerId);
            listenerId = -1;
            anchors.Clear();
            State.Finished = true;
            State.FinishedUtc = DateTime.UtcNow;
            SaveState();
            resultWriter?.Dispose();
            resultWriter = null;
            double secs = runClock.Elapsed.TotalSeconds;
            Notify($"Scan finished: {State.TotalColumns} columns, {Results.Count} rapids, {State.FailedColumns.Count} failed, {secs:F0}s this run; {State.Stats}. Writing export...");
            sapi.Event.EnqueueMainThreadTask(() =>
            {
                string path = RapidsExport.Write(sapi, getConfig(), this, 0f);
                Notify($"Exported {Results.Count} rapids to {path}");
            }, "rapidsexporter-export");
        }

        private void SaveState()
        {
            State.PendingDelete = pendingDelete.Select(c => new[] { c.cx, c.cz }).ToList();
            string tmp = StatePath + ".tmp";
            File.WriteAllText(tmp, JsonConvert.SerializeObject(State, Formatting.Indented));
            File.Move(tmp, StatePath, overwrite: true);
        }

        private void LoadResults()
        {
            if (!File.Exists(ResultsPath)) return;
            foreach (var line in File.ReadLines(ResultsPath))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                try
                {
                    var rapid = JsonConvert.DeserializeObject<RapidSource>(line);
                    if (rapid != null) Results[rapid.Key] = rapid;
                }
                catch (JsonException)
                {
                    // A torn last line after a crash; it is re-found when its column is rescanned.
                }
            }
        }

        private void Notify(string msg)
        {
            log.Notification(msg);
            if (caller?.ConnectionState == EnumClientState.Playing) Util.Notify(caller, msg);
        }

        // ---- Area enumeration -----------------------------------------------------------------------

        public readonly record struct ColumnRef(int Cx, int Cz, int Region, long Ordinal);

        /// <summary>Map regions intersecting the area, sorted by ring distance from the center region, then angle.</summary>
        private List<(int rx, int rz)> SortedRegions()
        {
            var b = bounds;
            int rx0 = Util.FloorDiv(b.minCx, regionChunks), rx1 = Util.FloorDiv(b.maxCx, regionChunks);
            int rz0 = Util.FloorDiv(b.minCz, regionChunks), rz1 = Util.FloorDiv(b.maxCz, regionChunks);
            int crx = Util.FloorDiv(Util.FloorDiv(State.CenterX, ChunkSize), regionChunks);
            int crz = Util.FloorDiv(Util.FloorDiv(State.CenterZ, ChunkSize), regionChunks);
            int cbxCenter = Util.FloorDiv(crx, 2), cbzCenter = Util.FloorDiv(crz, 2);

            var list = new List<(int rx, int rz)>();
            for (int rz = rz0; rz <= rz1; rz++)
                for (int rx = rx0; rx <= rx1; rx++)
                    list.Add((rx, rz));

            list.Sort((a, c) =>
            {
                // Spiral over 2x2 region blocks, then a fixed order inside each block.
                int abx = Util.FloorDiv(a.rx, 2), abz = Util.FloorDiv(a.rz, 2), cbx = Util.FloorDiv(c.rx, 2), cbz = Util.FloorDiv(c.rz, 2);
                int ra = Math.Max(Math.Abs(abx - cbxCenter), Math.Abs(abz - cbzCenter));
                int rc = Math.Max(Math.Abs(cbx - cbxCenter), Math.Abs(cbz - cbzCenter));
                if (ra != rc) return ra.CompareTo(rc);
                if (abx != cbx || abz != cbz)
                {
                    int cmp = Math.Atan2(abz - cbzCenter, abx - cbxCenter).CompareTo(Math.Atan2(cbz - cbzCenter, cbx - cbxCenter));
                    return cmp != 0 ? cmp : (abz != cbz ? abz.CompareTo(cbz) : abx.CompareTo(cbx));
                }
                return a.rz != c.rz ? a.rz.CompareTo(c.rz) : a.rx.CompareTo(c.rx);
            });
            return list;
        }

        private IEnumerable<ColumnRef> RegionColumns(int region)
        {
            var (rx, rz) = regions[region];
            int cz0 = Math.Max(bounds.minCz, rz * regionChunks), cz1 = Math.Min(bounds.maxCz, rz * regionChunks + regionChunks - 1);
            int cx0 = Math.Max(bounds.minCx, rx * regionChunks), cx1 = Math.Min(bounds.maxCx, rx * regionChunks + regionChunks - 1);
            for (int cz = cz0; cz <= cz1; cz++)
                for (int cx = cx0; cx <= cx1; cx++)
                    yield return new ColumnRef(cx, cz, region, -1);
        }

        /// <summary>Deterministic column order (used for resuming): region by region, row-major inside each region.</summary>
        public IEnumerable<ColumnRef> EnumerateColumns()
        {
            for (int i = 0; i < regions.Count; i++)
                foreach (var c in RegionColumns(i)) yield return c;
        }

        public static (int minCx, int minCz, int maxCx, int maxCz) Bounds(int centerX, int centerZ, int radius)
        {
            return (Util.FloorDiv(centerX - radius, ChunkSize), Util.FloorDiv(centerZ - radius, ChunkSize),
                    Util.FloorDiv(centerX + radius, ChunkSize), Util.FloorDiv(centerZ + radius, ChunkSize));
        }

        public static long CountColumns(int centerX, int centerZ, int radius)
        {
            var b = Bounds(centerX, centerZ, radius);
            return (long)(b.maxCx - b.minCx + 1) * (b.maxCz - b.minCz + 1);
        }
    }
}
