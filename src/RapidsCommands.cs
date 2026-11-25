using System;
using System.IO;
using Vintagestory.API.Common;
using Vintagestory.API.Server;

namespace RapidsExporter
{
    public class RapidsCommands
    {
        private const string ConfigFile = "rapidsexporter.json";
        private const int MaxRadius = 600_000;

        private readonly ICoreServerAPI sapi;
        private readonly ILogger log;
        private RapidsExporterConfig config = new();
        private RapidScanJob? job;
        private string? pendingDeleteConfirm;
        private long pendingDeleteConfirmMs;

        public RapidsCommands(ICoreServerAPI sapi, ILogger log)
        {
            this.sapi = sapi;
            this.log = log;
        }

        private string Folder => Path.Combine(sapi.GetOrCreateDataPath("ModData"), "rapidsexporter", sapi.WorldManager.SaveGame.SavegameIdentifier);

        public void Register()
        {
            LoadConfig();
            sapi.Event.ServerRunPhase(EnumServerRunPhase.RunGame, () =>
            {
                var state = RapidScanJob.TryLoadState(Folder);
                if (state != null && !state.Finished)
                    log.Notification("[rapids] An unfinished rapids scan exists ({0}/{1} columns). Use /rapids resume to continue.", state.CompletedThrough + 1, state.TotalColumns);
            });
            sapi.Event.ServerRunPhase(EnumServerRunPhase.Shutdown, () => job?.Stop("server shutdown"));

            var p = sapi.ChatCommands.Parsers;
            sapi.ChatCommands.Create("rapids")
                .WithDescription("Find and export worldgen rapids (rapid-water sources).")
                .RequiresPrivilege(Privilege.controlserver)
                .BeginSubCommand("scan")
                    .WithDescription("Scan a square area around the center (absolute block coords, default world spawn). mode: exact = full generation, real rapid blocks + likelihoods (default); fast = terrain-only generation in memory + replay of the rapid generator (~5x faster, approximate). chunks: keep = leave generated chunks in the save (default), delete = delete them again (THROWAWAY WORLDS ONLY).")
                    .WithArgs(
                        p.OptionalInt("radius-blocks", 2048),
                        p.OptionalWordRange("mode", "exact", "fast"),
                        p.OptionalWordRange("chunks", "keep", "delete"),
                        p.OptionalInt("concurrency", 8),
                        p.OptionalInt("center-x", int.MinValue),
                        p.OptionalInt("center-z", int.MinValue))
                    .HandleWith(OnScan)
                .EndSubCommand()
                .BeginSubCommand("resume")
                    .WithDescription("Resume the saved, unfinished scan.")
                    .HandleWith(OnResume)
                .EndSubCommand()
                .BeginSubCommand("stop")
                    .WithDescription("Pause the running scan (progress is kept).")
                    .HandleWith(_ => { if (job?.Running != true) return TextCommandResult.Error("No scan running."); job.Stop("stopped by command"); return TextCommandResult.Success(); })
                .EndSubCommand()
                .BeginSubCommand("status")
                    .WithDescription("Show scan progress.")
                    .HandleWith(_ => EnsureJob() is { } j ? TextCommandResult.Success(j.StatusText()) : TextCommandResult.Error("No scan exists."))
                .EndSubCommand()
                .BeginSubCommand("export")
                    .WithDescription("Write the rapids found so far to JSON (also done automatically when a scan finishes). Optionally only those with likelihood >= min-likelihood (0..1).")
                    .WithArgs(p.OptionalDouble("min-likelihood", 0))
                    .HandleWith(OnExport)
                .EndSubCommand()
                .BeginSubCommand("reset")
                    .WithDescription("Delete the saved scan state and results for this world.")
                    .HandleWith(OnReset)
                .EndSubCommand();
        }

        public void Dispose()
        {
            job?.Stop("mod unloaded");
        }

        private void LoadConfig()
        {
            try
            {
                config = sapi.LoadModConfig<RapidsExporterConfig>(ConfigFile) ?? new RapidsExporterConfig();
            }
            catch (Exception e)
            {
                log.Error("[rapids] Could not read {0}, using defaults: {1}", ConfigFile, e.Message);
                config = new RapidsExporterConfig();
            }
            sapi.StoreModConfig(config, ConfigFile);
        }

        private RapidScanJob? EnsureJob()
        {
            if (job != null) return job;
            var state = RapidScanJob.TryLoadState(Folder);
            if (state == null) return null;
            job = new RapidScanJob(sapi, log, () => config, Folder, state);
            return job;
        }

        private TextCommandResult OnScan(TextCommandCallingArgs args)
        {
            if (job?.Running == true) return TextCommandResult.Error("A scan is already running. /rapids stop first.");
            var existing = EnsureJob();
            if (existing != null && !existing.State.Finished)
                return TextCommandResult.Error("An unfinished scan exists. Use /rapids resume, or /rapids reset to discard it.");

            int radius = (int)args[0];
            var mode = (args[1] as string) == "fast" ? ScanMode.Fast : ScanMode.Exact;
            bool deleteChunks = (args[2] as string) == "delete";
            int concurrency = (int)args[3];
            int centerX = (int)args[4];
            int centerZ = (int)args[5];

            if (radius <= 0 || radius > MaxRadius) return TextCommandResult.Error($"radius-blocks must be in (0, {MaxRadius}]");
            if (concurrency < 1 || concurrency > 64) return TextCommandResult.Error("concurrency must be in [1, 64]");
            if ((centerX == int.MinValue) != (centerZ == int.MinValue)) return TextCommandResult.Error("Give both center-x and center-z, or neither.");
            if (RapidScanJob.CountColumns(0, 0, radius) > int.MaxValue) return TextCommandResult.Error("Area too large.");

            if (deleteChunks)
            {
                string confirmKey = $"{radius}|{mode}|{concurrency}|{centerX}|{centerZ}";
                bool confirmed = pendingDeleteConfirm == confirmKey && sapi.World.ElapsedMilliseconds - pendingDeleteConfirmMs < 60_000;
                pendingDeleteConfirm = null;
                if (!confirmed)
                {
                    pendingDeleteConfirm = confirmKey;
                    pendingDeleteConfirmMs = sapi.World.ElapsedMilliseconds;
                    return TextCommandResult.Error("'delete' removes EVERY chunk in the scanned area from this save (builds included). Only use it in a throwaway world. Re-run the same command within 60 seconds to confirm.");
                }
            }

            LoadConfig();
            var spawn = sapi.World.DefaultSpawnPosition.AsBlockPos;
            if (centerX == int.MinValue)
            {
                centerX = spawn.X;
                centerZ = spawn.Z;
            }

            RapidScanJob.Reset(Folder);
            var state = new ScanJobState
            {
                CenterX = centerX,
                CenterZ = centerZ,
                RadiusBlocks = radius,
                Mode = mode,
                DeleteScannedChunks = deleteChunks,
                Concurrency = concurrency,
                TotalColumns = RapidScanJob.CountColumns(centerX, centerZ, radius),
                StartedUtc = DateTime.UtcNow
            };
            job = new RapidScanJob(sapi, log, () => config, Folder, state);
            job.Start(args.Caller.Player as IServerPlayer);
            return TextCommandResult.Success($"Started. Output folder: {Folder}");
        }

        private TextCommandResult OnResume(TextCommandCallingArgs args)
        {
            if (job?.Running == true) return TextCommandResult.Error("Already running.");
            var j = EnsureJob();
            if (j == null) return TextCommandResult.Error("No saved scan. Use /rapids scan.");
            if (j.State.Finished) return TextCommandResult.Error("The saved scan already finished. Use /rapids export, or /rapids reset and scan again.");
            LoadConfig();
            j.Start(args.Caller.Player as IServerPlayer);
            return TextCommandResult.Success();
        }

        private TextCommandResult OnExport(TextCommandCallingArgs args)
        {
            var j = EnsureJob();
            if (j == null) return TextCommandResult.Error("No scan exists.");
            LoadConfig();
            float minLikelihood = (float)(double)args[0];
            string path = RapidsExport.Write(sapi, config, j, minLikelihood);
            return TextCommandResult.Success($"Exported rapids with likelihood >= {minLikelihood} ({j.Results.Count} total) to {path}");
        }

        private TextCommandResult OnReset(TextCommandCallingArgs args)
        {
            if (job?.Running == true) return TextCommandResult.Error("Stop the running scan first.");
            job = null;
            RapidScanJob.Reset(Folder);
            return TextCommandResult.Success("Scan state and results cleared (exported JSON files are kept).");
        }
    }
}
