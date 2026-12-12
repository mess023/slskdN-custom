// <copyright file="DownloadAutoRetryService.cs" company="slskdN Team">
//     Copyright (c) slskdN Team. All rights reserved.
// </copyright>
namespace slskd.Transfers.Downloads
{
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.Linq;
    using System.Threading;
    using System.Threading.Tasks;
    using Microsoft.Extensions.Hosting;
    using Microsoft.Extensions.Options;
    using Serilog;
    using Soulseek;

    /// <summary>
    ///     Background service that periodically restarts, at the same peer, the failed downloads that are not given
    ///     up on yet (see <see cref="DownloadService.IsGivenUp"/>): a first timeout, and an unavailable peer.
    /// </summary>
    public class DownloadAutoRetryService : BackgroundService
    {
        private readonly IDownloadService downloadService;
        private readonly ISoulseekClient client;
        private readonly IOptionsMonitor<slskd.Options> options;
        private readonly ILogger log = Log.ForContext<DownloadAutoRetryService>();

        // Tracks transfer IDs already scheduled for retry so we don't double-queue the same failure.
        private readonly HashSet<Guid> retriedIds = [];

        // Tracks how many times each (username, filename) has been auto-retried this process lifetime.
        private readonly ConcurrentDictionary<string, int> retryCounts = new();

        // Keeps retries from repeatedly contacting the same Soulseek peer after failures.
        private readonly ConcurrentDictionary<string, DateTime> peerRetryCooldowns = new(StringComparer.OrdinalIgnoreCase);

        public DownloadAutoRetryService(
            IDownloadService downloadService,
            ISoulseekClient client,
            IOptionsMonitor<slskd.Options> options)
        {
            this.downloadService = downloadService;
            this.client = client;
            this.options = options;
        }

        /// <inheritdoc/>
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            await Task.Yield();
            log.Information("[AUTO-RETRY] Download auto-retry service started");

            try
            {
                while (!stoppingToken.IsCancellationRequested)
                {
                    var opts = options.CurrentValue?.Global?.Download?.AutoRetry;
                    var intervalSeconds = opts?.CheckIntervalSeconds ?? 60;

                    try
                    {
                        if (opts?.Enabled == true && client.State.HasFlag(SoulseekClientStates.Connected))
                        {
                            await RetryFailedDownloadsAsync(opts, stoppingToken);
                        }
                    }
                    catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        log.Error(ex, "[AUTO-RETRY] Error during auto-retry cycle: {Message}", ex.Message);
                    }

                    await Task.Delay(TimeSpan.FromSeconds(intervalSeconds), stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
            }

            log.Information("[AUTO-RETRY] Download auto-retry service stopped");
        }

        internal async Task RetryFailedDownloadsAsync(slskd.Options.GlobalOptions.GlobalDownloadOptions.AutoRetryOptions opts, CancellationToken ct)
        {
            var cutoff = DateTime.UtcNow - TimeSpan.FromSeconds(opts.RetryDelaySeconds);

            var now = DateTime.UtcNow;
            var plan = await CreateRetryPlanAsync(
                downloadService.StreamAutoRetryCandidatesAsync(cutoff, ct),
                retriedIds,
                retryCounts,
                peerRetryCooldowns,
                opts,
                now,
                ct).ConfigureAwait(false);

            if (plan.Count == 0)
            {
                return;
            }

            log.Information(
                "[AUTO-RETRY] Re-queueing {Count} failed download(s) across {PeerCount} peer(s); limits: global={GlobalLimit}, perPeer={PerPeerLimit}, peerCooldown={PeerCooldownSeconds}s",
                plan.Count,
                plan.Select(t => t.Username).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
                opts.MaxFilesPerCycle,
                opts.MaxFilesPerPeerPerCycle,
                opts.PeerCooldownSeconds);

            foreach (var group in plan.GroupBy(t => t.Username, StringComparer.OrdinalIgnoreCase))
            {
                if (ct.IsCancellationRequested)
                {
                    break;
                }

                var username = group.Key;

                var eligible = group
                    .Where(transfer => IsWithinAttemptBudget(retryCounts.GetOrAdd(RetryKey(transfer), 0), opts))
                    .ToList();

                if (eligible.Count == 0)
                {
                    continue;
                }

                // Mark as retried before enqueueing to prevent double-queuing if the service loops fast.
                foreach (var transfer in eligible)
                {
                    retriedIds.Add(transfer.Id);
                }

                peerRetryCooldowns[username] = DateTime.UtcNow.AddSeconds(opts.PeerCooldownSeconds);

                try
                {
                    // restarted at the same peer only: another source is chosen by hand (or, for a wishlist item, by
                    // the item itself)
                    var files = eligible
                        .Select(transfer => new DownloadEnqueueRequest
                        {
                            Filename = transfer.Filename,
                            Size = transfer.Size,
                            RequestId = transfer.RequestId,

                            // keeps the request's replacement budget across a restart instead of handing out a new one
                            AutoReplaceAttempts = transfer.AutoReplaceAttempts,
                            NoAutoRetry = transfer.NoAutoRetry,

                            // the second source of a wishlist download that keeps waiting runs next to it
                            BesideWaiting = true,
                        })
                        .ToList();
                    await downloadService.EnqueueAsync(username, files, ct);

                    foreach (var transfer in eligible)
                    {
                        var attempt = retryCounts.AddOrUpdate(RetryKey(transfer), 1, (_, c) => c + 1);
                        log.Information(
                            "[AUTO-RETRY] Re-queued {Filename} from {Username} (auto-retry #{Attempt}/{Max}, state was {State})",
                            transfer.Filename,
                            username,
                            attempt,
                            opts.MaxAttempts == 0 ? "unlimited" : opts.MaxAttempts.ToString(),
                            transfer.State);
                    }
                }
                catch (Exception ex)
                {
                    log.Warning(ex, "[AUTO-RETRY] Failed to re-enqueue from {Username}: {Message}", username, ex.Message);

                    // Remove from retried set so we'll attempt again next cycle.
                    foreach (var transfer in eligible)
                    {
                        retriedIds.Remove(transfer.Id);
                    }
                }
            }
        }

        private static string RetryKey(slskd.Transfers.Transfer t) => $"{t.Username}:{t.Filename}";

        private static bool IsAudioFile(string filename)
        {
            var extension = GetExtension(filename);
            return extension is ".flac" or ".mp3" or ".m4a" or ".aac" or ".ogg" or ".opus" or ".wav" or ".alac" or ".aiff" or ".aif" or ".ape" or ".wv";
        }

        private static string GetExtension(string filename)
        {
            var leaf = GetLeaf(filename);
            var lastDot = leaf.LastIndexOf('.');
            return lastDot >= 0 ? leaf[lastDot..].ToLowerInvariant() : string.Empty;
        }

        private static string GetLeaf(string filename)
        {
            var lastSlash = filename.LastIndexOfAny(['\\', '/']);
            return lastSlash >= 0 ? filename[(lastSlash + 1)..] : filename;
        }

        internal static IReadOnlyList<slskd.Transfers.Transfer> CreateRetryPlan(
            IEnumerable<slskd.Transfers.Transfer> failed,
            ISet<Guid> alreadyRetried,
            ConcurrentDictionary<string, int> retryCounts,
            ConcurrentDictionary<string, DateTime> peerRetryCooldowns,
            slskd.Options.GlobalOptions.GlobalDownloadOptions.AutoRetryOptions opts,
            DateTime now)
        {
            var perPeerLimit = Math.Max(1, opts.MaxFilesPerPeerPerCycle);
            var globalLimit = Math.Max(1, opts.MaxFilesPerCycle);
            var accumulator = new RetryPlanAccumulator(perPeerLimit, globalLimit);

            foreach (var transfer in failed.OrderBy(t => t.EndedAt ?? DateTime.MaxValue))
            {
                if (!IsEligibleForRetry(
                    transfer,
                    alreadyRetried,
                    retryCounts,
                    peerRetryCooldowns,
                    opts,
                    now))
                {
                    continue;
                }

                accumulator.Add(transfer);
            }

            return accumulator.Build();
        }

        internal static async Task<IReadOnlyList<slskd.Transfers.Transfer>> CreateRetryPlanAsync(
            IAsyncEnumerable<slskd.Transfers.Transfer> orderedFailed,
            ISet<Guid> alreadyRetried,
            ConcurrentDictionary<string, int> retryCounts,
            ConcurrentDictionary<string, DateTime> peerRetryCooldowns,
            slskd.Options.GlobalOptions.GlobalDownloadOptions.AutoRetryOptions opts,
            DateTime now,
            CancellationToken cancellationToken)
        {
            var accumulator = new RetryPlanAccumulator(
                Math.Max(1, opts.MaxFilesPerPeerPerCycle),
                Math.Max(1, opts.MaxFilesPerCycle));

            await foreach (var transfer in orderedFailed.WithCancellation(cancellationToken))
            {
                if (!IsEligibleForRetry(
                    transfer,
                    alreadyRetried,
                    retryCounts,
                    peerRetryCooldowns,
                    opts,
                    now))
                {
                    continue;
                }

                accumulator.Add(transfer);
                if (accumulator.IsFinal)
                {
                    break;
                }
            }

            return accumulator.Build();
        }

        private static bool IsEligibleForRetry(
            slskd.Transfers.Transfer transfer,
            ISet<Guid> alreadyRetried,
            ConcurrentDictionary<string, int> retryCounts,
            ConcurrentDictionary<string, DateTime> peerRetryCooldowns,
            slskd.Options.GlobalOptions.GlobalDownloadOptions.AutoRetryOptions opts,
            DateTime now)
            => IsAudioFile(transfer.Filename)
                && !alreadyRetried.Contains(transfer.Id)
                && IsWithinAttemptBudget(retryCounts.GetOrAdd(RetryKey(transfer), 0), opts)
                && (!peerRetryCooldowns.TryGetValue(transfer.Username, out var retryAfter) || retryAfter <= now);

        private sealed class RetryPlanAccumulator
        {
            private readonly int perPeerLimit;
            private readonly int globalLimit;
            private readonly Dictionary<string, List<slskd.Transfers.Transfer>> transfersByPeer =
                new(StringComparer.OrdinalIgnoreCase);
            private readonly List<List<slskd.Transfers.Transfer>> peerGroups = [];

            public RetryPlanAccumulator(int perPeerLimit, int globalLimit)
            {
                this.perPeerLimit = Math.Min(perPeerLimit, globalLimit);
                this.globalLimit = globalLimit;
            }

            public bool IsFinal
            {
                get
                {
                    // A later row can still fill an earlier peer group and displace a newer peer.
                    // The plan is final only when every group before the global boundary is full.
                    var remaining = globalLimit;
                    foreach (var group in peerGroups)
                    {
                        if (group.Count >= remaining)
                        {
                            return true;
                        }

                        if (group.Count < perPeerLimit)
                        {
                            return false;
                        }

                        remaining -= group.Count;
                    }

                    return false;
                }
            }

            public void Add(slskd.Transfers.Transfer transfer)
            {
                if (!transfersByPeer.TryGetValue(transfer.Username, out var peerTransfers))
                {
                    // Later peer groups cannot enter a plan already containing this many older peers.
                    if (peerGroups.Count >= globalLimit)
                    {
                        return;
                    }

                    peerTransfers = [];
                    transfersByPeer.Add(transfer.Username, peerTransfers);
                    peerGroups.Add(peerTransfers);
                }

                if (peerTransfers.Count < perPeerLimit)
                {
                    peerTransfers.Add(transfer);
                }
            }

            public IReadOnlyList<slskd.Transfers.Transfer> Build()
                => peerGroups
                    .SelectMany(group => group)
                    .Take(globalLimit)
                    .ToList();
        }

        private static bool IsWithinAttemptBudget(
            int currentAttempts,
            slskd.Options.GlobalOptions.GlobalDownloadOptions.AutoRetryOptions opts)
            => opts.MaxAttempts == 0 || currentAttempts < opts.MaxAttempts;
    }
}
