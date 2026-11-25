using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Vintagestory.API.Common;
using Vintagestory.API.Server;

namespace RapidsExporter
{
    /// <summary>
    /// Walks every chunk column of a square area (map region by map region, spiralling out from the
    /// center), has the server load it (generating and saving it if it does not exist yet), and records
    /// rapid-water sources. Optionally deletes scanned columns again so the save file does not grow.
    /// State and results are persisted so the job can be resumed.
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
        private readonly ColumnScanner scanner;
        private readonly string folder;
        private readonly object sync = new();

        public ScanJobState State { get; }
        public Dictionary<long, RapidSource> Results { get; } = new();

        private readonly (int minCx, int minCz, int maxCx, int maxCz) bounds;
        private readonly int areaWidth;
        private readonly BitArray scanned;

        private IEnumerator<ColumnRef>? cursor;
        private bool enumerationDone;
        private long nextOrdinal;
        private readonly Dictionary<long, (ColumnRef col, long dispatchedMs)> outstanding = new();
        private readonly SortedSet<long> finishedAboveWatermark = new();

        // Scanned columns waiting until every in-area column within DeleteRadius is scanned too.
        private readonly HashSet<(int cx, int cz)> pendingDelete = new();
        private readonly Queue<(int cx, int cz)> deleteQueue = new();
        private IEnumerator<(int cx, int cz)>? sweep;
        private bool sweepDone;
        private long columnsDeleted;

        private long listenerId = -1;
        private int runId;
        private readonly Stopwatch runClock = new();
        private long columnsDoneThisRun;
        private long lastSaveMs, lastProgressMs;
        private StreamWriter? resultWriter;
        private IServerPlayer? caller;

        public bool Running => listenerId >= 0;

        public string Folder => folder;

        private int DeleteRadius => Math.Max(1, getConfig().DeleteNeighbourRadius);

        private string StatePath => Path.Combine(folder, "job.json");
        private string ResultsPath => Path.Combine(folder, "rapids.jsonl");

        public RapidScanJob(ICoreServerAPI sapi, ILogger log, Func<RapidsExporterConfig> getConfig, string folder, ScanJobState state)
        {
            this.sapi = sapi;
            this.log = log;
            this.getConfig = getConfig;
            this.folder = folder;
            State = state;
            scanner = new ColumnScanner(sapi);
            bounds = Bounds(state.CenterX, state.CenterZ, state.RadiusBlocks);
            areaWidth = bounds.maxCx - bounds.minCx + 1;
            scanned = new BitArray(checked((int)state.TotalColumns));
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
            this.caller = caller;

            if (scanner.RapidSourceBlockTypes == 0)
                Notify("WARNING: no 'rapidwater-still-*' block types are registered; nothing can be found.");

            runId++;
            cursor = EnumerateColumns().GetEnumerator();
            nextOrdinal = 0;
            long skip = State.CompletedThrough + 1;
            scanned.SetAll(false);
            while (nextOrdinal < skip && cursor.MoveNext())
            {
                MarkScanned(cursor.Current.Cx, cursor.Current.Cz);
                nextOrdinal++;
            }
            enumerationDone = false;
            outstanding.Clear();
            finishedAboveWatermark.Clear();
            pendingDelete.Clear();
            deleteQueue.Clear();
            sweep = null;
            sweepDone = false;
            foreach (var c in State.PendingDelete) pendingDelete.Add((c[0], c[1]));
            columnsDoneThisRun = 0;
            lastSaveMs = lastProgressMs = 0;
            runClock.Restart();

            resultWriter = new StreamWriter(new FileStream(ResultsPath, FileMode.Append, FileAccess.Write, FileShare.Read));
            SaveState();

            listenerId = sapi.Event.RegisterGameTickListener(_ => OnTick(), TickMs);
            Notify($"Scanning {State.TotalColumns - skip} of {State.TotalColumns} chunk columns (concurrency={State.Concurrency}, center={State.CenterX},{State.CenterZ}, radius={State.RadiusBlocks}, deleteScannedChunks={State.DeleteScannedChunks}). Use /rapids status.");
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
                finishedAboveWatermark.Clear();
                while (deleteQueue.Count > 0) pendingDelete.Add(deleteQueue.Dequeue());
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
                string deletes = State.DeleteScannedChunks ? $", deleted {columnsDeleted} (waiting {pendingDelete.Count + deleteQueue.Count})" : "";
                return $"[rapids] {phase}: {done}/{State.TotalColumns} columns ({pct:F2}%), {Results.Count} rapids found, " +
                       $"{rate:F1} columns/s, ETA {eta}, in flight {outstanding.Count}, failed {State.FailedColumns.Count}{deletes}, " +
                       $"server gen queue {sapi.WorldManager.CurrentGeneratingChunkCount}";
            }
        }

        private void OnTick()
        {
            var timedOut = new List<ColumnRef>();
            lock (sync)
            {
                long now = runClock.ElapsedMilliseconds;
                long timeoutMs = Math.Max(10, getConfig().RequestTimeoutSeconds) * 1000L;
                foreach (var kv in outstanding)
                {
                    if (now - kv.Value.dispatchedMs > timeoutMs) timedOut.Add(kv.Value.col);
                }
            }
            foreach (var col in timedOut)
            {
                log.Warning("[rapids] Column {0},{1} timed out; recorded as failed.", col.Cx, col.Cz);
                Complete(runId, col, null, failed: true);
            }

            lock (sync)
            {
                ProcessDeletes();
                DispatchMore();

                if (enumerationDone && outstanding.Count == 0)
                {
                    if (State.DeleteScannedChunks && sweep == null)
                    {
                        Notify("All columns scanned; deleting the scanned chunks from the save...");
                        sweep = FinalSweep();
                    }
                    if (deleteQueue.Count == 0 && (sweep == null || sweepDone))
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
            while (!enumerationDone && outstanding.Count < State.Concurrency)
            {
                if (cursor == null || !cursor.MoveNext())
                {
                    enumerationDone = true;
                    return;
                }
                Dispatch(cursor.Current with { Ordinal = nextOrdinal++ });
            }
        }

        private void Dispatch(ColumnRef col)
        {
            outstanding[col.Ordinal] = (col, runClock.ElapsedMilliseconds);
            int myRun = runId;
            sapi.WorldManager.LoadChunkColumnPriority(col.Cx, col.Cz, new ChunkLoadOptions
            {
                OnLoaded = () =>
                {
                    List<RapidSource>? found = null;
                    bool failed;
                    try
                    {
                        int chunksY = sapi.WorldManager.MapSizeY / ChunkSize;
                        var column = new IServerChunk?[chunksY];
                        for (int cy = 0; cy < chunksY; cy++) column[cy] = sapi.WorldManager.GetChunk(col.Cx, cy, col.Cz);
                        failed = column.All(c => c == null);
                        if (!failed) found = scanner.Scan(column, col.Cx, col.Cz);
                    }
                    catch (Exception e)
                    {
                        failed = true;
                        log.Error("[rapids] Scanning column {0},{1} failed: {2}", col.Cx, col.Cz, e);
                    }
                    Complete(myRun, col, found, failed);
                }
            });
        }

        private void Complete(int fromRun, ColumnRef col, List<RapidSource>? found, bool failed)
        {
            lock (sync)
            {
                if (fromRun != runId || !outstanding.Remove(col.Ordinal)) return;
                columnsDoneThisRun++;

                if (failed) State.FailedColumns.Add(new[] { col.Cx, col.Cz });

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
                if (State.DeleteScannedChunks)
                {
                    pendingDelete.Add((col.Cx, col.Cz));
                    QueueDeletableAround(col.Cx, col.Cz);
                }

                // Advance the contiguous watermark used for resuming.
                finishedAboveWatermark.Add(col.Ordinal);
                while (finishedAboveWatermark.Count > 0 && finishedAboveWatermark.Min == State.CompletedThrough + 1)
                {
                    finishedAboveWatermark.Remove(finishedAboveWatermark.Min);
                    State.CompletedThrough++;
                }
            }
        }

        // ---- Chunk deletion -------------------------------------------------------------------------
        // Generating a column to "Done" needs its neighbours at earlier passes, which need theirs, and so
        // on (about 4 columns out). A scanned column is therefore only deleted once every in-area column
        // within that radius is scanned. Some deleted columns still get re-saved by neighbour generation
        // that was in flight (mostly along map-region edges), so the final sweep deletes everything again.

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
                        deleteQueue.Enqueue(c);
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

        /// <summary>After the last column: every column of the area plus the ring of neighbour columns the server generated around it.</summary>
        private IEnumerator<(int cx, int cz)> FinalSweep()
        {
            pendingDelete.Clear();
            int r = DeleteRadius + 1;
            for (int cz = bounds.minCz - r; cz <= bounds.maxCz + r; cz++)
                for (int cx = bounds.minCx - r; cx <= bounds.maxCx + r; cx++)
                    yield return (cx, cz);
        }

        private void ProcessDeletes()
        {
            int budget = Math.Max(1, getConfig().MaxDeletesPerTick);
            if (sapi.WorldManager.ChunkDeletionsInQueue > budget * 10) return;
            while (budget-- > 0)
            {
                (int cx, int cz) c;
                if (deleteQueue.Count > 0) c = deleteQueue.Dequeue();
                else if (sweep != null && !sweepDone && sweep.MoveNext()) c = sweep.Current;
                else
                {
                    if (sweep != null) sweepDone = true;
                    return;
                }
                sapi.WorldManager.DeleteChunkColumn(c.cx, c.cz);
                columnsDeleted++;
            }
        }

        private int AreaIndex(int cx, int cz) => (cz - bounds.minCz) * areaWidth + (cx - bounds.minCx);

        private void MarkScanned(int cx, int cz) => scanned[AreaIndex(cx, cz)] = true;

        // ---- Lifecycle ------------------------------------------------------------------------------

        private void FinishLocked()
        {
            sapi.Event.UnregisterGameTickListener(listenerId);
            listenerId = -1;
            State.Finished = true;
            State.FinishedUtc = DateTime.UtcNow;
            SaveState();
            resultWriter?.Dispose();
            resultWriter = null;
            double secs = runClock.Elapsed.TotalSeconds;
            Notify($"Scan finished: {State.TotalColumns} columns, {Results.Count} rapids, {State.FailedColumns.Count} failed, {secs:F0}s this run. Writing export...");
            sapi.Event.EnqueueMainThreadTask(() =>
            {
                string path = RapidsExport.Write(sapi, getConfig(), this);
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

        public readonly record struct ColumnRef(int Cx, int Cz, long Ordinal);

        /// <summary>
        /// Deterministic column order: map regions sorted by ring distance from the center region
        /// (then angle), and row-major columns inside each region, clipped to the area. Spiralling
        /// out means a partial scan always covers a contiguous area around the center.
        /// </summary>
        public IEnumerable<ColumnRef> EnumerateColumns()
        {
            var b = bounds;
            int regionChunks = sapi.WorldManager.RegionSize / ChunkSize;
            int rx0 = Util.FloorDiv(b.minCx, regionChunks), rx1 = Util.FloorDiv(b.maxCx, regionChunks);
            int rz0 = Util.FloorDiv(b.minCz, regionChunks), rz1 = Util.FloorDiv(b.maxCz, regionChunks);
            int crx = Util.FloorDiv(Util.FloorDiv(State.CenterX, ChunkSize), regionChunks);
            int crz = Util.FloorDiv(Util.FloorDiv(State.CenterZ, ChunkSize), regionChunks);

            var regions = new List<(int rx, int rz)>();
            for (int rz = rz0; rz <= rz1; rz++)
                for (int rx = rx0; rx <= rx1; rx++)
                    regions.Add((rx, rz));

            regions.Sort((a, c) =>
            {
                int ra = Math.Max(Math.Abs(a.rx - crx), Math.Abs(a.rz - crz));
                int rc = Math.Max(Math.Abs(c.rx - crx), Math.Abs(c.rz - crz));
                if (ra != rc) return ra.CompareTo(rc);
                int cmp = Math.Atan2(a.rz - crz, a.rx - crx).CompareTo(Math.Atan2(c.rz - crz, c.rx - crx));
                return cmp != 0 ? cmp : (a.rz != c.rz ? a.rz.CompareTo(c.rz) : a.rx.CompareTo(c.rx));
            });

            foreach (var (rx, rz) in regions)
            {
                int cz0 = Math.Max(b.minCz, rz * regionChunks), cz1 = Math.Min(b.maxCz, rz * regionChunks + regionChunks - 1);
                int cx0 = Math.Max(b.minCx, rx * regionChunks), cx1 = Math.Min(b.maxCx, rx * regionChunks + regionChunks - 1);
                for (int cz = cz0; cz <= cz1; cz++)
                    for (int cx = cx0; cx <= cx1; cx++)
                        yield return new ColumnRef(cx, cz, -1);
            }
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
