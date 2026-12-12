// <copyright file="AutoReplaceService.cs" company="slskdN Team">
//     Copyright (c) slskdN Team. All rights reserved.
// </copyright>
namespace slskd.Transfers.AutoReplace
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Text.RegularExpressions;
    using System.Threading;
    using System.Threading.Tasks;
    using Microsoft.AspNetCore.SignalR;
    using Microsoft.Extensions.Options;
    using Serilog;
    using slskd.Common.Security;
    using slskd.Search;
    using slskd.Transfers.API;
    using slskd.Transfers.Downloads;
    using slskd.Transfers.Ranking;
    using Soulseek;
    using SlskdTransfer = slskd.Transfers.Transfer;

    /// <summary>
    ///     Service for automatically replacing stuck downloads with alternative sources.
    /// </summary>
    public interface IAutoReplaceService
    {
        /// <summary>
        ///     Gets all stuck downloads.
        /// </summary>
        /// <returns>A list of stuck downloads.</returns>
        IEnumerable<SlskdTransfer> GetStuckDownloads();

        /// <summary>
        ///     Finds alternative sources for a download.
        /// </summary>
        /// <param name="request">The request containing download details.</param>
        /// <param name="cancellationToken">Cancellation token.</param>
        /// <returns>A list of alternative candidates.</returns>
        Task<List<AlternativeCandidate>> FindAlternativesAsync(FindAlternativeRequest request, CancellationToken cancellationToken = default);

        /// <summary>
        ///     Replaces a stuck download with an alternative source.
        /// </summary>
        /// <param name="request">The replacement request.</param>
        /// <param name="cancellationToken">Cancellation token.</param>
        /// <returns>True if replacement was successful.</returns>
        Task<bool> ReplaceDownloadAsync(ReplaceDownloadRequest request, CancellationToken cancellationToken = default);

        /// <summary>
        ///     Processes all stuck downloads and attempts auto-replacement.
        /// </summary>
        /// <param name="request">The auto-replace request.</param>
        /// <param name="cancellationToken">Cancellation token.</param>
        /// <returns>The result of the auto-replace operation.</returns>
        Task<AutoReplaceResult> ProcessStuckDownloadsAsync(AutoReplaceRequest request, CancellationToken cancellationToken = default);
    }

    /// <summary>
    ///     Request for finding an alternative source for a download.
    /// </summary>
    public class FindAlternativeRequest
    {
        /// <summary>
        ///     Gets or sets the username of the original source.
        /// </summary>
        public string Username { get; set; } = string.Empty;

        /// <summary>
        ///     Gets or sets the filename to find an alternative for.
        /// </summary>
        public string Filename { get; set; } = string.Empty;

        /// <summary>
        ///     Gets or sets the expected file size.
        /// </summary>
        public long Size { get; set; }

        /// <summary>
        ///     Gets or sets the playing time in seconds, when known. Sizes of different lossless formats cannot be
        ///     compared, so an alternative in another lossless format is judged on this instead.
        /// </summary>
        public int? Length { get; set; }

        /// <summary>
        ///     Gets or sets the maximum size difference percentage for alternatives.
        /// </summary>
        public double Threshold { get; set; } = 5.0;
    }

    /// <summary>
    ///     Request for replacing a stuck download.
    /// </summary>
    public class ReplaceDownloadRequest
    {
        /// <summary>
        ///     Gets or sets the ID of the original download.
        /// </summary>
        public string OriginalId { get; set; } = string.Empty;

        /// <summary>
        ///     Gets or sets the username of the original source.
        /// </summary>
        public string OriginalUsername { get; set; } = string.Empty;

        /// <summary>
        ///     Gets or sets the username of the new source.
        /// </summary>
        public string NewUsername { get; set; } = string.Empty;

        /// <summary>
        ///     Gets or sets the filename from the new source.
        /// </summary>
        public string NewFilename { get; set; } = string.Empty;

        /// <summary>
        ///     Gets or sets the size of the new file.
        /// </summary>
        public long NewSize { get; set; }
    }

    /// <summary>
    ///     Request for auto-replacing stuck downloads.
    /// </summary>
    public class AutoReplaceRequest
    {
        /// <summary>
        ///     Gets or sets the maximum size difference percentage for auto-replacement.
        /// </summary>
        public double Threshold { get; set; } = 5.0;
    }

    /// <summary>
    ///     Result of an auto-replace operation.
    /// </summary>
    public class AutoReplaceResult
    {
        /// <summary>
        ///     Gets or sets the number of downloads that were replaced.
        /// </summary>
        public int Replaced { get; set; }

        /// <summary>
        ///     Gets or sets the number of downloads that could not be replaced.
        /// </summary>
        public int Failed { get; set; }

        /// <summary>
        ///     Gets or sets the number of downloads that were skipped.
        /// </summary>
        public int Skipped { get; set; }

        /// <summary>
        ///     Gets or sets details about each replacement.
        /// </summary>
        public List<ReplacementDetail> Details { get; set; } = new List<ReplacementDetail>();
    }

    /// <summary>
    ///     Details about a specific replacement.
    /// </summary>
    public class ReplacementDetail
    {
        /// <summary>
        ///     Gets or sets the original filename.
        /// </summary>
        public string OriginalFilename { get; set; } = string.Empty;

        /// <summary>
        ///     Gets or sets the original username.
        /// </summary>
        public string OriginalUsername { get; set; } = string.Empty;

        /// <summary>
        ///     Gets or sets the new username.
        /// </summary>
        public string NewUsername { get; set; } = string.Empty;

        /// <summary>
        ///     Gets or sets the new filename.
        /// </summary>
        public string NewFilename { get; set; } = string.Empty;

        /// <summary>
        ///     Gets or sets the size difference percentage.
        /// </summary>
        public double SizeDiffPercent { get; set; }

        /// <summary>
        ///     Gets or sets whether the replacement was successful.
        /// </summary>
        public bool Success { get; set; }

        /// <summary>
        ///     Gets or sets the error message if the replacement failed.
        /// </summary>
        public string Error { get; set; } = string.Empty;
    }

    /// <summary>
    ///     An alternative candidate for a stuck download.
    /// </summary>
    public class AlternativeCandidate
    {
        /// <summary>
        ///     Gets or sets the username of the alternative source.
        /// </summary>
        public string Username { get; set; } = string.Empty;

        /// <summary>
        ///     Gets or sets the filename from the alternative source.
        /// </summary>
        public string Filename { get; set; } = string.Empty;

        /// <summary>
        ///     Gets or sets the file size.
        /// </summary>
        public long Size { get; set; }

        /// <summary>
        ///     Gets or sets the size difference percentage from the original.
        /// </summary>
        public double SizeDiffPercent { get; set; }

        /// <summary>
        ///     Gets or sets whether the user has a free upload slot.
        /// </summary>
        public bool HasFreeUploadSlot { get; set; }

        /// <summary>
        ///     Gets or sets the user's queue length.
        /// </summary>
        public int QueueLength { get; set; }

        /// <summary>
        ///     Gets or sets the user's upload speed.
        /// </summary>
        public int UploadSpeed { get; set; }
    }

    /// <summary>
    ///     Implementation of <see cref="IAutoReplaceService"/>.
    /// </summary>
    public sealed class AutoReplaceService : IAutoReplaceService, IDisposable
    {
        private static readonly TransferStates[] StuckStates = new[]
        {
            TransferStates.Completed | TransferStates.TimedOut,
            TransferStates.Completed | TransferStates.Errored,
            TransferStates.Completed | TransferStates.Rejected,
        };

        private const TransferStates QueuedRemotely = TransferStates.Queued | TransferStates.Remotely;

        // ponytail: fixed bounds for how small lossless compression makes a file; unusual bit depths fall outside
        // them when no playing time is known. Read the sample format from the search result if that ever matters.
        private const double MinimumCompressedShare = 0.30;
        private const double MaximumCompressedShare = 0.85;
        private const int CrossFormatLengthToleranceSeconds = 5;
        private static readonly HashSet<string> UncompressedExtensions = new(StringComparer.Ordinal) { "wav", "aiff", "aif" };
        private static readonly HashSet<string> CompressedLosslessExtensions = new(StringComparer.Ordinal) { "flac", "alac", "ape", "wv" };
        private static readonly TimeSpan CancelPollInterval = TimeSpan.FromMilliseconds(100);
        private static readonly TimeSpan PeerDeliveringWindow = TimeSpan.FromHours(1);
        private static readonly TimeSpan DefaultSearchCompletionTimeout = TimeSpan.FromSeconds(45);
        private static readonly TimeSpan DefaultSearchPollInterval = TimeSpan.FromSeconds(2);
        private readonly SemaphoreSlim _searchBudgetGate = new(1, 1);
        private DateTimeOffset _nextAlternativeSearchNotBeforeUtc = DateTimeOffset.MinValue;

        /// <summary>
        ///     Initializes a new instance of the <see cref="AutoReplaceService"/> class.
        /// </summary>
        /// <param name="transferService">The transfer service.</param>
        /// <param name="searchService">The search service.</param>
        /// <param name="soulseekClient">The Soulseek client.</param>
        /// <param name="optionsMonitor">The options monitor.</param>
        /// <param name="rankingService">The source ranking service.</param>
        /// <param name="searchCompletionTimeout">How long to wait for the search finalizer to persist responses.</param>
        /// <param name="searchPollInterval">How often to poll for finalized search responses.</param>
        /// <param name="minimumSearchInterval">Optional override for the minimum interval between alternative searches.</param>
        /// <param name="transfersHub">Optional transfers hub used to emit immediate replacement UI removals.</param>
        public AutoReplaceService(
            ITransferService transferService,
            ISearchService searchService,
            ISoulseekClient soulseekClient,
            IOptionsMonitor<slskd.Options> optionsMonitor,
            ISourceRankingService rankingService,
            TimeSpan? searchCompletionTimeout = null,
            TimeSpan? searchPollInterval = null,
            TimeSpan? minimumSearchInterval = null,
            IHubContext<TransfersHub>? transfersHub = null)
        {
            Transfers = transferService;
            Searches = searchService;
            Client = soulseekClient;
            OptionsMonitor = optionsMonitor;
            RankingService = rankingService;
            SearchCompletionTimeout = searchCompletionTimeout ?? DefaultSearchCompletionTimeout;
            SearchPollInterval = searchPollInterval ?? DefaultSearchPollInterval;
            MinimumSearchIntervalOverride = minimumSearchInterval;
            TransfersHub = transfersHub;
        }

        private ITransferService Transfers { get; }

        private IHubContext<TransfersHub>? TransfersHub { get; }

        private ISearchService Searches { get; }

        private ISoulseekClient Client { get; }

        private IOptionsMonitor<slskd.Options> OptionsMonitor { get; }

        private ISourceRankingService RankingService { get; }

        private TimeSpan SearchCompletionTimeout { get; }

        private TimeSpan SearchPollInterval { get; }

        private TimeSpan? MinimumSearchIntervalOverride { get; }

        /// <summary>
        ///     Gets how long a replacement waits for its cancelled original to end before it lets the rest happen in
        ///     the background (settable for tests).
        /// </summary>
        internal TimeSpan CancelSettleTimeout { get; init; } = TimeSpan.FromSeconds(10);

        /// <summary>
        ///     Gets how long the background follow-up keeps waiting for a slow cancellation (settable for tests).
        /// </summary>
        internal TimeSpan CancelFollowUpTimeout { get; init; } = TimeSpan.FromMinutes(10);

        private ILogger Log { get; } = Serilog.Log.ForContext<AutoReplaceService>();

        /// <inheritdoc/>
        public IEnumerable<SlskdTransfer> GetStuckDownloads()
        {
            var exclusions = OptionsMonitor.CurrentValue?.Filters.Download.Exclude ?? Array.Empty<string>();
            var stuckDownloads = Transfers.Downloads
                .List(t => StuckStates.Any(s => t.State == s))
                .Where(download => !download.NoAutoRetry) // its owner tries the next source itself
                .Where(download => !DownloadFilter.IsExcluded(download.Filename, exclusions))
                .ToList();

            // A download that keeps waiting in a peer's queue is stuck too, although it has not failed. The time
            // filter is applied below, across attempts: the current attempt alone starts over at every restart.
            var queueTimeoutHours = OptionsMonitor.CurrentValue?.AutoReplace.QueueTimeoutHours ?? 0;
            var known = stuckDownloads.Select(download => download.Id).ToHashSet();
            var waiting = queueTimeoutHours > 0
                ? Transfers.Downloads
                    .List(t => t.State == QueuedRemotely)
                    .Where(download => download.State == QueuedRemotely && !download.NoAutoRetry && known.Add(download.Id))
                    .Where(download => !DownloadFilter.IsExcluded(download.Filename, exclusions))
                    .ToList()
                : new List<SlskdTransfer>();

            // A peer that is sending us something right now, or did so within the last hour, is working through our
            // files one by one: the rest of an album waits in its queue by design and is not stuck.
            if (waiting.Count > 0)
            {
                var deliveredSince = DateTime.UtcNow - PeerDeliveringWindow;
                var delivering = Transfers.Downloads
                    .List(t => t.State == TransferStates.InProgress ||
                        (t.State == (TransferStates.Completed | TransferStates.Succeeded) && t.EndedAt > deliveredSince))
                    .Where(t => t.State == TransferStates.InProgress ||
                        (t.State == (TransferStates.Completed | TransferStates.Succeeded) && t.EndedAt > deliveredSince))
                    .Select(t => t.Username)
                    .ToHashSet(StringComparer.Ordinal);
                waiting.RemoveAll(download => delivering.Contains(download.Username));
            }

            var maxRetries = OptionsMonitor.CurrentValue?.AutoReplace.MaxRetries ?? 0;
            if (maxRetries == 0 && waiting.Count == 0)
            {
                return stuckDownloads;
            }

            var requestIds = stuckDownloads
                .Concat(waiting)
                .Where(download => download.RequestId.HasValue)
                .Select(download => download.RequestId!.Value)
                .Distinct()
                .ToArray();

            var attemptsByRequest = requestIds.Length == 0
                ? new Dictionary<Guid, List<SlskdTransfer>>()
                : Transfers.Downloads
                    .List(
                        transfer => transfer.RequestId.HasValue && requestIds.Contains(transfer.RequestId.Value),
                        includeRemoved: true)
                    .GroupBy(transfer => transfer.RequestId!.Value)
                    .ToDictionary(group => group.Key, group => group.ToList());

            IReadOnlyList<SlskdTransfer> AttemptsOf(SlskdTransfer download)
                => download.RequestId.HasValue && attemptsByRequest.TryGetValue(download.RequestId.Value, out var attempts)
                    ? attempts
                    : Array.Empty<SlskdTransfer>();

            var now = DateTime.UtcNow;
            stuckDownloads.AddRange(waiting.Where(download =>
                IsQueueTimeoutDue(WaitingSince(download, AttemptsOf(download)), download.AutoReplaceAttempts, queueTimeoutHours, now)));

            if (maxRetries == 0)
            {
                return stuckDownloads;
            }

            return stuckDownloads.Where(download =>
            {
                // An attempt that a restart cut short, or that the peer put off because its queue was full, is not a
                // replacement. Counting those used up the budget of exactly the downloads that waited longest.
                var replacementCount = Math.Max(
                    download.AutoReplaceAttempts,
                    Math.Max(0, AttemptsOf(download).Count(attempt => !WasPutOff(attempt)) - 1));

                if (replacementCount < maxRetries)
                {
                    return true;
                }

                // a download that simply keeps waiting in a queue would add this line every cycle for as long as it waits
                if (download.State == QueuedRemotely)
                {
                    return false;
                }

                Log.Information(
                    "Auto-replace retry limit reached for {Filename} ({Attempts} replacement cycles, max retries {MaxRetries})",
                    LoggingSanitizer.SanitizeFilePath(CleanTrackTitle(download.Filename)),
                    replacementCount,
                    maxRetries);
                return false;
            });
        }

        /// <summary>
        ///     True when a download waiting in a peer's queue is due for (another) alternative-source search. Every
        ///     search already spent on it buys one more timeout period, so the searches are spread out instead of
        ///     using up the whole retry budget within minutes.
        /// </summary>
        internal static bool IsQueueTimeoutDue(DateTime waitingSince, int searchesSpent, int timeoutHours, DateTime now)
            => now - waitingSince >= TimeSpan.FromHours((double)timeoutHours * (searchesSpent + 1));

        /// <summary>
        ///     The moment a download's request first stood in the queue of the peer it is waiting at now. A restart
        ///     ends the attempt and a new one is queued with the same peer; the wait runs on across those attempts.
        ///     A replacement at another peer starts a new wait. Only time in the peer's queue counts (EnqueuedAt, set when
        ///     the peer queued the file): an attempt that only ever waited here, in the local batch of
        ///     transfers.download.per_user_batch_size, adds nothing.
        /// </summary>
        internal static DateTime WaitingSince(SlskdTransfer download, IEnumerable<SlskdTransfer> attemptsOfRequest)
        {
            var since = download.EnqueuedAt ?? download.RequestedAt;
            var earlier = attemptsOfRequest
                .Where(attempt => attempt.Id != download.Id && attempt.RequestedAt <= download.RequestedAt)
                .OrderByDescending(attempt => attempt.RequestedAt);

            foreach (var attempt in earlier)
            {
                if (!string.Equals(attempt.Username, download.Username, StringComparison.Ordinal))
                {
                    break;
                }

                if (attempt.EnqueuedAt is { } started && started < since)
                {
                    since = started;
                }
            }

            return since;
        }

        /// <summary>
        ///     True for an attempt that ended without the source having failed: the application was restarted, or the
        ///     peer's queue was full at that moment.
        /// </summary>
        internal static bool WasPutOff(SlskdTransfer attempt)
            => string.Equals(attempt.Exception, Application.ApplicationShutdownTransferExceptionMessage, StringComparison.Ordinal)
                || DownloadService.IsQueueLimitRejection(attempt);

        /// <summary>
        ///     Decides whether a search result may stand in for the wanted file, and how far its size is off (percent,
        ///     used for ranking and for the caller's threshold).
        /// </summary>
        /// <remarks>
        ///     Same format (or WAV for AIFF, FLAC for ALAC: comparable sizes): the size may differ by twice the
        ///     threshold, as before. Lossy never stands in for lossless or the other way round. Between an uncompressed
        ///     and a compressed lossless format the size says little (a FLAC is roughly 30 to 85 percent of its WAV),
        ///     so the playing time decides when both are known, and that size band when they are not.
        /// </remarks>
        internal static bool TryGetSizeDeviation(
            string wantedFilename,
            long wantedSize,
            int? wantedLength,
            string candidateFilename,
            long candidateSize,
            int? candidateLength,
            double threshold,
            out double deviationPercent)
        {
            deviationPercent = 0;
            if (wantedSize <= 0 || candidateSize <= 0)
            {
                return false;
            }

            var wanted = GetExtension(wantedFilename)?.ToLowerInvariant();
            var candidate = GetExtension(candidateFilename)?.ToLowerInvariant();
            var sameFormat = string.IsNullOrEmpty(wanted) || string.IsNullOrEmpty(candidate) || wanted == candidate;
            var wantedCompressed = CompressedLosslessExtensions.Contains(wanted ?? string.Empty);
            var candidateCompressed = CompressedLosslessExtensions.Contains(candidate ?? string.Empty);

            if (!sameFormat)
            {
                var bothLossless =
                    (wantedCompressed || UncompressedExtensions.Contains(wanted!)) &&
                    (candidateCompressed || UncompressedExtensions.Contains(candidate!));
                if (!bothLossless)
                {
                    return false;
                }
            }

            if (sameFormat || wantedCompressed == candidateCompressed)
            {
                deviationPercent = Math.Abs(candidateSize - wantedSize) / (double)wantedSize * 100;
                return deviationPercent <= threshold * 2;
            }

            if (wantedLength > 0 && candidateLength > 0)
            {
                // the same recording, to within a few seconds of silence; another edit or mix is minutes off
                return Math.Abs(wantedLength.Value - candidateLength.Value) <= CrossFormatLengthToleranceSeconds;
            }

            // no playing time to go on: accept only a size that fits the other format, and rank it last
            var compressedShare = wantedCompressed ? wantedSize / (double)candidateSize : candidateSize / (double)wantedSize;
            deviationPercent = threshold;
            return compressedShare >= MinimumCompressedShare && compressedShare <= MaximumCompressedShare;
        }

        private async Task<bool> WaitUntilEndedAsync(Guid id, TimeSpan timeout, CancellationToken cancellationToken)
        {
            for (var waited = TimeSpan.Zero; waited < timeout; waited += CancelPollInterval)
            {
                // a record that is gone has ended as well
                if (Transfers.Downloads.Find(t => t.Id == id)?.State.HasFlag(TransferStates.Completed) != false)
                {
                    return true;
                }

                await Task.Delay(CancelPollInterval, cancellationToken);
            }

            return false;
        }

        /// <inheritdoc/>
        public async Task<List<AlternativeCandidate>> FindAlternativesAsync(
            FindAlternativeRequest request,
            CancellationToken cancellationToken = default)
        {
            var (candidates, _) = await FindAlternativesWithStatusAsync(request, cancellationToken);
            return candidates;
        }

        private async Task<(List<AlternativeCandidate> Candidates, bool SearchBudgetExceeded)> FindAlternativesWithStatusAsync(
            FindAlternativeRequest request,
            CancellationToken cancellationToken = default)
        {
            var candidates = new List<AlternativeCandidate>();

            var targetExclusion = DownloadFilter.GetMatchingExclusion(
                request.Filename,
                OptionsMonitor.CurrentValue?.Filters.Download.Exclude);
            if (targetExclusion is not null)
            {
                Log.Information(
                    "Skipping alternative-source search for {Filename}; blocked by global exclusion {Exclusion}",
                    LoggingSanitizer.SanitizeFilePath(request.Filename),
                    LoggingSanitizer.SanitizeExternalIdentifier(targetExclusion));
                return (candidates, SearchBudgetExceeded: false);
            }

            // Build search query from filename
            var searchText = BuildAlternativeSearchText(request.Filename);
            if (string.IsNullOrWhiteSpace(searchText))
            {
                Log.Warning("Could not build search text from filename: {Filename}", LoggingSanitizer.SanitizeFilePath(request.Filename));
                return (candidates, SearchBudgetExceeded: false);
            }

            var expectedMatchTokens = GetMatchTokens(searchText);
            if (expectedMatchTokens.Count < 2)
            {
                Log.Information("Skipping unsafe alternative search with fewer than two identifying filename tokens: {Filename}", LoggingSanitizer.SanitizeFilePath(request.Filename));
                return (candidates, SearchBudgetExceeded: false);
            }

            Log.Debug("Searching for alternatives: {SearchText}", LoggingSanitizer.SanitizeQueryText(searchText));

            var searchId = Guid.NewGuid();
            var searchOptions = new Soulseek.SearchOptions(
                searchTimeout: 15000,
                responseLimit: 100,
                fileLimit: 1000);

            try
            {
                await WaitForSearchBudgetAsync(cancellationToken);

                await Searches.StartAsync(
                    searchId,
                    SearchQuery.FromText(searchText),
                    SearchScope.Network,
                    searchOptions,
                    requestedProviders: null,
                    safetySource: "auto-replace");

                var waited = TimeSpan.Zero;
                slskd.Search.Search? searchState = null;

                while (waited < SearchCompletionTimeout)
                {
                    await Task.Delay(SearchPollInterval, cancellationToken);
                    waited += SearchPollInterval;

                    searchState = await Searches.FindAsync(s => s.Id == searchId, includeResponses: false);

                    if (searchState?.State.HasFlag(SearchStates.Completed) == true)
                    {
                        break;
                    }
                }

                if (searchState?.State.HasFlag(SearchStates.Completed) != true)
                {
                    Log.Warning("Search for alternatives did not complete within {TimeoutSeconds}s: {SearchText}", SearchCompletionTimeout.TotalSeconds, LoggingSanitizer.SanitizeQueryText(searchText));
                    return (candidates, SearchBudgetExceeded: false);
                }

                var searchWithResponses = await Searches.FindAsync(s => s.Id == searchId, includeResponses: true);

                if (searchWithResponses?.Responses == null || !searchWithResponses.Responses.Any())
                {
                    Log.Debug("No search responses found for: {SearchText}", LoggingSanitizer.SanitizeQueryText(searchText));
                    return (candidates, SearchBudgetExceeded: false);
                }

                // Get expected extension, and the wanted file's own name ("Artist - Title (Version)")
                var expectedExt = GetExtension(request.Filename)?.ToLowerInvariant();
                var wantedTitle = CleanTrackTitle(request.Filename);
                foreach (var response in searchWithResponses.Responses)
                {
                    // Skip the original source
                    if (response.Username.Equals(request.Username, StringComparison.OrdinalIgnoreCase)
                        || IsOwnUsername(response.Username))
                    {
                        continue;
                    }

                    foreach (var file in response.Files)
                    {
                        if (DownloadFilter.IsExcluded(
                            file.Filename,
                            OptionsMonitor.CurrentValue?.Filters.Download.Exclude))
                        {
                            continue;
                        }

                        // Check format and size (or, across lossless formats, duration)
                        if (file.Size <= 0)
                        {
                            continue;
                        }

                        if (!TryGetSizeDeviation(request.Filename, request.Size, request.Length, file.Filename, file.Size, file.Length, request.Threshold, out var sizeDiff))
                        {
                            continue;
                        }

                        if (!IsPlausibleFilenameMatch(expectedMatchTokens, file.Filename))
                        {
                            continue;
                        }

                        // the same track in the same version: the title in the file name itself (not only in a
                        // folder name) and no other remix, edit or the like
                        if (!slskd.Wishlist.TrackTitleMatch.TitleInFilename(wantedTitle, file.Filename) ||
                            !slskd.Wishlist.TrackTitleMatch.SameVersion(wantedTitle, CleanTrackTitle(file.Filename)))
                        {
                            continue;
                        }

                        candidates.Add(new AlternativeCandidate
                        {
                            Username = response.Username,
                            Filename = file.Filename,
                            Size = file.Size,
                            SizeDiffPercent = sizeDiff,
                            HasFreeUploadSlot = response.HasFreeUploadSlot,
                            QueueLength = (int)response.QueueLength,
                            UploadSpeed = response.UploadSpeed,
                        });
                    }
                }

                // Use smart ranking service for scoring
                var sourceCandidates = candidates.Select(c => new SourceCandidate
                {
                    Username = c.Username,
                    Filename = c.Filename,
                    Size = c.Size,
                    HasFreeUploadSlot = c.HasFreeUploadSlot,
                    QueueLength = c.QueueLength,
                    UploadSpeed = c.UploadSpeed,
                    SizeDiffPercent = c.SizeDiffPercent,
                });

                var rankedSources = await RankingService.RankSourcesAsync(sourceCandidates, cancellationToken);

                // Convert back to AlternativeCandidate, taking top 10. The same format comes first; another lossless
                // format is the next best thing (a FLAC for a WAV that cannot be had), in ranking order within each.
                candidates = rankedSources
                    .OrderBy(r => string.Equals(GetExtension(r.Filename), expectedExt, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                    .Take(10)
                    .Select(r => new AlternativeCandidate
                    {
                        Username = r.Username,
                        Filename = r.Filename,
                        Size = r.Size,
                        SizeDiffPercent = r.SizeDiffPercent ?? 0,
                        HasFreeUploadSlot = r.HasFreeUploadSlot,
                        QueueLength = r.QueueLength,
                        UploadSpeed = r.UploadSpeed,
                    })
                    .ToList();

                if (candidates.Count > 0)
                {
                    Log.Information("Found {Count} alternative candidates for: {SearchText} (using smart ranking)", candidates.Count, LoggingSanitizer.SanitizeQueryText(searchText));
                }
                else
                {
                    Log.Debug("Found no alternative candidates for: {SearchText} (using smart ranking)", LoggingSanitizer.SanitizeQueryText(searchText));
                }
            }
            catch (InvalidOperationException ex) when (IsSearchRateLimitExceeded(ex))
            {
                Log.Warning("Search safety budget exhausted while finding alternatives for: {SearchText}. Deferring remaining auto-replace work.", LoggingSanitizer.SanitizeQueryText(searchText));
                return (candidates, SearchBudgetExceeded: true);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Log.Error("Error searching for alternatives: {Exception}", LoggingSanitizer.SanitizeExternalIdentifier(ex.ToString()));
            }

            return (candidates, SearchBudgetExceeded: false);
        }

        private bool IsOwnUsername(string username)
        {
            return !string.IsNullOrWhiteSpace(Client.Username)
                && string.Equals(username, Client.Username, StringComparison.OrdinalIgnoreCase);
        }

        /// <inheritdoc/>
        public async Task<bool> ReplaceDownloadAsync(
            ReplaceDownloadRequest request,
            CancellationToken cancellationToken = default)
        {
            try
            {
                var policyExclusion = DownloadFilter.GetMatchingExclusion(
                    request.NewFilename,
                    OptionsMonitor.CurrentValue?.Filters.Download.Exclude);
                if (policyExclusion is not null)
                {
                    Log.Information(
                        "Blocked replacement download of {Filename} by global exclusion {Exclusion}",
                        LoggingSanitizer.SanitizeFilePath(request.NewFilename),
                        LoggingSanitizer.SanitizeExternalIdentifier(policyExclusion));
                    return false;
                }

                if (!Guid.TryParse(request.OriginalId, out var originalGuid))
                {
                    Log.Warning("Invalid original download ID: {Id}", LoggingSanitizer.SanitizeExternalIdentifier(request.OriginalId));
                    return false;
                }

                // Capture the original before removal so the UI can drop the
                // exact row the instant the replacement is enqueued, rather
                // than waiting for the periodic reconcile.
                // Read fresh: a cycle finds its candidates first and then searches for minutes. A download that has
                // started, or come in, since then is not stuck any more and must not be cancelled.
                var original = Transfers.Downloads.Find(t => t.Id == originalGuid);
                if (original != default && original.State != QueuedRemotely && !StuckStates.Contains(original.State))
                {
                    Log.Information("Not replacing download {Id} of {Filename}: it is {State} now",
                        originalGuid, LoggingSanitizer.SanitizeFilePath(CleanTrackTitle(original.Filename)), original.State);
                    return false;
                }

                // Cancel and remove the original download. One that was still waiting in a peer's queue needs a
                // moment to end; without that the replacement would run next to it and the file could arrive twice.
                if (Transfers.Downloads.TryCancel(originalGuid) && !await WaitUntilEndedAsync(originalGuid, CancelSettleTimeout, cancellationToken))
                {
                    // the original is cancelled already: leaving it there would lose the download, as nothing retries a
                    // cancelled one. The replacement follows as soon as the original has ended.
                    Log.Warning("Cancelled download {Id} has not ended yet; its replacement follows once it has", originalGuid);
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            if (await WaitUntilEndedAsync(originalGuid, CancelFollowUpTimeout, CancellationToken.None))
                            {
                                await CompleteReplacementAsync(originalGuid, original, request, CancellationToken.None);
                            }
                            else
                            {
                                Log.Error("Cancelled download {Id} did not end within {Minutes} minutes; no replacement was enqueued", originalGuid, CancelFollowUpTimeout.TotalMinutes);
                            }
                        }
                        catch (Exception ex)
                        {
                            Log.Error("Error completing replacement of {Id}: {Exception}", originalGuid, LoggingSanitizer.SanitizeExternalIdentifier(ex.ToString()));
                        }
                    });
                    return false;
                }

                return await CompleteReplacementAsync(originalGuid, original, request, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Log.Error("Error replacing download: {Exception}", LoggingSanitizer.SanitizeExternalIdentifier(ex.ToString()));
                return false;
            }
        }

        private async Task<bool> CompleteReplacementAsync(Guid originalGuid, SlskdTransfer? original, ReplaceDownloadRequest request, CancellationToken cancellationToken)
        {
            try
            {
                Transfers.Downloads.Remove(originalGuid);

                if (original != default && TransfersHub != null)
                {
                    _ = TransfersHub.EmitTransferRemovedAsync(new TransferRemoved
                    {
                        Id = original.Id,
                        RequestId = original.RequestId,
                        Direction = original.Direction,
                        Username = original.Username,
                        Filename = original.Filename,
                    });
                }

                Log.Information("Removed stuck download from {Username}: {Filename}",
                    LoggingSanitizer.SanitizeExternalIdentifier(request.OriginalUsername),
                    LoggingSanitizer.SanitizeFilePath(CleanTrackTitle(request.NewFilename)));

                // Enqueue the new download under the original request so the UI row stays stable.
                var (enqueued, failed) = await Transfers.Downloads.EnqueueAsync(
                    request.NewUsername,
                    new[]
                    {
                        new global::slskd.Transfers.Downloads.DownloadEnqueueRequest
                        {
                            Filename = request.NewFilename,
                            Size = request.NewSize,
                            RequestId = original?.RequestId,
                            BatchId = original?.BatchId,
                            DestinationDirectory = original?.DestinationDirectory,
                            AutoReplaceAttempts = original?.AutoReplaceAttempts ?? 0,
                        },
                    },
                    cancellationToken);

                if (enqueued.Count > 0)
                {
                    Log.Information("Enqueued replacement from {Username}: {Filename}",
                        LoggingSanitizer.SanitizeExternalIdentifier(request.NewUsername),
                        LoggingSanitizer.SanitizeFilePath(CleanTrackTitle(request.NewFilename)));
                    return true;
                }
                else
                {
                    Log.Warning("Failed to enqueue replacement from {Username}: {Filename}",
                        LoggingSanitizer.SanitizeExternalIdentifier(request.NewUsername),
                        LoggingSanitizer.SanitizeFilePath(CleanTrackTitle(request.NewFilename)));
                    return false;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Log.Error("Error replacing download: {Exception}", LoggingSanitizer.SanitizeExternalIdentifier(ex.ToString()));
                return false;
            }
        }

        /// <inheritdoc/>
        public async Task<AutoReplaceResult> ProcessStuckDownloadsAsync(
            AutoReplaceRequest request,
            CancellationToken cancellationToken = default)
        {
            var result = new AutoReplaceResult();

            var stuckDownloads = GetStuckDownloads().ToList();
            if (stuckDownloads.Count == 0)
            {
                return result;
            }

            Log.Information("Processing {Count} stuck downloads for auto-replacement", stuckDownloads.Count);

            // Track processed to avoid duplicates
            var processedTracks = new HashSet<string>();

            foreach (var download in stuckDownloads)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                var trackKey = download.Filename.ToLowerInvariant();
                if (processedTracks.Contains(trackKey))
                {
                    result.Skipped++;
                    continue;
                }

                processedTracks.Add(trackKey);

                var detail = new ReplacementDetail
                {
                    OriginalFilename = download.Filename,
                    OriginalUsername = download.Username,
                };

                try
                {
                    // Record this as a failure for ranking purposes
                    await RankingService.RecordFailureAsync(download.Username, cancellationToken);

                    // Find alternatives
                    var (alternatives, searchBudgetExceeded) = await FindAlternativesWithStatusAsync(
                        new FindAlternativeRequest
                        {
                            Username = download.Username,
                            Filename = download.Filename,
                            Size = download.Size,
                            Length = download.Length,
                            Threshold = request.Threshold,
                        },
                        cancellationToken);

                    if (searchBudgetExceeded)
                    {
                        detail.Error = "Search safety budget exhausted; deferred to a later auto-replace cycle";
                        result.Skipped++;
                        result.Details.Add(detail);
                        Log.Information("Stopping auto-replace cycle early because the Soulseek search safety budget is exhausted");
                        break;
                    }

                    if (!RecordAutoReplaceAttempt(download))
                    {
                        detail.Error = "The download changed state during the cycle; left alone";
                        result.Skipped++;
                        result.Details.Add(detail);
                        continue;
                    }

                    // Find the best candidate within threshold
                    var bestCandidate = alternatives
                        .Where(c => c.SizeDiffPercent <= request.Threshold)
                        .FirstOrDefault();

                    if (bestCandidate == null)
                    {
                        detail.Error = "No suitable alternative found";
                        result.Failed++;
                        result.Details.Add(detail);
                        continue;
                    }

                    detail.NewUsername = bestCandidate.Username;
                    detail.NewFilename = bestCandidate.Filename;
                    detail.SizeDiffPercent = bestCandidate.SizeDiffPercent;

                    // Replace the download
                    var replaced = await ReplaceDownloadAsync(
                        new ReplaceDownloadRequest
                        {
                            OriginalId = download.Id.ToString(),
                            OriginalUsername = download.Username,
                            NewUsername = bestCandidate.Username,
                            NewFilename = bestCandidate.Filename,
                            NewSize = bestCandidate.Size,
                        },
                        cancellationToken);

                    if (replaced)
                    {
                        detail.Success = true;
                        result.Replaced++;
                        Log.Information("Replaced: {Original} -> {New} (diff: {Diff:F1}%)",
                            LoggingSanitizer.SanitizeFilePath(CleanTrackTitle(download.Filename)),
                            LoggingSanitizer.SanitizeFilePath(CleanTrackTitle(bestCandidate.Filename)),
                            bestCandidate.SizeDiffPercent);
                    }
                    else
                    {
                        detail.Error = "Failed to enqueue replacement";
                        result.Failed++;
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    detail.Error = "Auto-replace processing failed";
                    result.Failed++;
                    Log.Error("Error processing {Filename}: {Exception}",
                        LoggingSanitizer.SanitizeFilePath(CleanTrackTitle(download.Filename)),
                        LoggingSanitizer.SanitizeExternalIdentifier(ex.ToString()));
                }

                result.Details.Add(detail);

                // Brief delay between operations
                await Task.Delay(500, cancellationToken);
            }

            Log.Information("Auto-replace complete: {Replaced} replaced, {Failed} failed, {Skipped} skipped",
                result.Replaced,
                result.Failed,
                result.Skipped);

            return result;
        }

        /// <summary>
        ///     Counts a replacement search on the download's current row, not on the snapshot the cycle started with:
        ///     writing the minutes-old snapshot back would undo what happened since (a download that came in would be
        ///     queued again, with its file name gone).
        /// </summary>
        /// <returns>False when the download has moved on since the snapshot; it is then left alone.</returns>
        private bool RecordAutoReplaceAttempt(SlskdTransfer download)
        {
            // ponytail: read-then-write of the fresh row leaves a window of milliseconds instead of minutes; a
            // column-only update needs a new IDownloadService method if that window ever matters.
            var current = Transfers.Downloads.Find(t => t.Id == download.Id);
            if (current == default || current.State != download.State)
            {
                return false;
            }

            current.AutoReplaceAttempts = Math.Max(current.AutoReplaceAttempts, download.AutoReplaceAttempts) + 1;
            Transfers.Downloads.Update(current);
            download.AutoReplaceAttempts = current.AutoReplaceAttempts;
            return true;
        }

        /// <summary>
        ///     Clean a track title for searching.
        /// </summary>
        private static string CleanTrackTitle(string filename)
        {
            if (string.IsNullOrEmpty(filename))
            {
                return string.Empty;
            }

            // Handle both Windows and Unix path separators
            var name = filename;
            var lastBackslash = name.LastIndexOf('\\');
            var lastSlash = name.LastIndexOf('/');
            var lastSep = Math.Max(lastBackslash, lastSlash);
            if (lastSep >= 0)
            {
                name = name.Substring(lastSep + 1);
            }

            // Remove extension
            var lastDot = name.LastIndexOf('.');
            if (lastDot > 0)
            {
                name = name.Substring(0, lastDot);
            }

            // Replace underscores with spaces
            name = name.Replace("_", " ");

            // Strip quality/bitrate info
            name = Regex.Replace(name, @"\s*\(?\[?(?:FLAC|MP3|AAC|ALAC|WAV|OGG|WMA)[\s\d]*(?:kbps|kHz|bit)?\]?\)?", string.Empty, RegexOptions.IgnoreCase);
            name = Regex.Replace(name, @"\s*\(?\[?\d+\s*kbps\]?\)?", string.Empty, RegexOptions.IgnoreCase);

            // Strip leading track numbers
            name = Regex.Replace(name, @"^[0-9]{1,4}[\s.\-)_]+", string.Empty);

            // Strip year patterns
            name = Regex.Replace(name, @"\s*[\(\[]?\d{4}[\)\]]?\s*", " ");

            // Collapse whitespace and trim
            name = Regex.Replace(name, @"\s+", " ").Trim();
            name = name.Trim('-', ' ');

            return name;
        }

        internal static bool IsPlausibleFilenameMatch(string expectedFilename, string candidateFilename)
        {
            var expected = GetMatchTokens(expectedFilename);

            return IsPlausibleFilenameMatch(expected, candidateFilename);
        }

        internal static bool IsPlausibleFilenameMatch(HashSet<string> expected, string candidateFilename)
        {
            if (expected.Count == 0)
            {
                return false;
            }

            var cleanCandidate = candidateFilename.ToLowerInvariant();
            if (expected.Count < 2)
            {
                return false;
            }

            if (expected.Count == 2)
            {
                foreach (var token in expected)
                {
                    if (!ContainsMatchToken(cleanCandidate, token))
                    {
                        return false;
                    }
                }

                return true;
            }

            var overlap = 0;
            foreach (var token in expected)
            {
                if (ContainsMatchToken(cleanCandidate, token))
                {
                    overlap++;
                }
            }

            return overlap == expected.Count;
        }

        private static bool ContainsMatchToken(string candidate, string expectedToken)
        {
            var index = 0;
            while (index < candidate.Length)
            {
                while (index < candidate.Length && !IsAsciiLetterOrDigit(candidate[index]))
                {
                    index++;
                }

                var tokenStart = index;
                while (index < candidate.Length && IsAsciiLetterOrDigit(candidate[index]))
                {
                    index++;
                }

                var tokenLength = index - tokenStart;
                if (tokenLength > 1 && candidate.AsSpan(tokenStart, tokenLength).SequenceEqual(expectedToken))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool IsAsciiLetterOrDigit(char value)
        {
            return (value >= 'a' && value <= 'z') || (value >= '0' && value <= '9');
        }

        internal static HashSet<string> GetMatchTokens(string filename)
        {
            var clean = GetMatchText(filename).ToLowerInvariant();
            var tokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (Match match in Regex.Matches(clean, "[a-z0-9]+"))
            {
                var token = match.Value;
                if (token.Length > 1 && !IgnoredMatchTokens.Contains(token))
                {
                    tokens.Add(token);
                }
            }

            return tokens;
        }

        internal static string BuildAlternativeSearchText(string filename)
        {
            var normalized = filename.Replace('\\', '/');
            var segments = normalized
                .Split('/', StringSplitOptions.RemoveEmptyEntries)
                .ToList();
            var leaf = segments.Count == 0 ? filename : segments[^1];
            var context = segments
                .SkipLast(1)
                .Where(segment => !IsGenericPathSegment(segment))
                .TakeLast(2)
                .Select(CleanTrackTitle)
                .Where(segment => !string.IsNullOrWhiteSpace(segment));

            return string.Join(' ', context.Append(CleanTrackTitle(leaf)));
        }

        private static string GetMatchText(string filename)
        {
            return BuildAlternativeSearchText(filename);
        }

        private static bool IsGenericPathSegment(string segment)
        {
            var normalized = segment.Trim().ToLowerInvariant();
            return normalized is "music" or "audio" or "media" or "library" or "share" or "shared" or
                "download" or "downloads" or "downloaded" or "incomplete" or "files";
        }

        private static readonly HashSet<string> IgnoredMatchTokens = new(StringComparer.OrdinalIgnoreCase)
        {
            "the",
            "and",
            "feat",
            "ft",
            "with",
            "remaster",
            "remastered",
            "version",
            "explicit",
            "clean",
            "mono",
            "stereo",
            "disc",
            "cd",
        };

        private async Task WaitForSearchBudgetAsync(CancellationToken cancellationToken)
        {
            var minimumInterval = GetMinimumSearchInterval();
            if (minimumInterval <= TimeSpan.Zero)
            {
                return;
            }

            await _searchBudgetGate.WaitAsync(cancellationToken);

            try
            {
                var now = DateTimeOffset.UtcNow;
                if (_nextAlternativeSearchNotBeforeUtc > now)
                {
                    var delay = _nextAlternativeSearchNotBeforeUtc - now;
                    Log.Debug("Pacing alternative search for {DelaySeconds:F1}s to respect Soulseek search safety budget", delay.TotalSeconds);
                    await Task.Delay(delay, cancellationToken);
                    now = DateTimeOffset.UtcNow;
                }

                _nextAlternativeSearchNotBeforeUtc = now + minimumInterval;
            }
            finally
            {
                _searchBudgetGate.Release();
            }
        }

        private TimeSpan GetMinimumSearchInterval()
        {
            if (MinimumSearchIntervalOverride.HasValue)
            {
                return MinimumSearchIntervalOverride.Value;
            }

            var safetyOptions = OptionsMonitor.CurrentValue?.Soulseek.Safety;
            if (safetyOptions?.Enabled != true || safetyOptions.MaxSearchesPerMinute <= 0)
            {
                return TimeSpan.Zero;
            }

            return TimeSpan.FromMinutes(1.0 / safetyOptions.MaxSearchesPerMinute);
        }

        private static bool IsSearchRateLimitExceeded(Exception exception)
        {
            return exception.Message.Contains("Search rate limit exceeded", StringComparison.OrdinalIgnoreCase);
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            _searchBudgetGate.Dispose();
        }

        /// <summary>
        ///     Get file extension handling both Windows and Unix paths.
        /// </summary>
        private static string? GetExtension(string filename)
        {
            if (string.IsNullOrEmpty(filename))
            {
                return null;
            }

            var lastBackslash = filename.LastIndexOf('\\');
            var lastSlash = filename.LastIndexOf('/');
            var lastSep = Math.Max(lastBackslash, lastSlash);
            var lastDot = filename.LastIndexOf('.');

            if (lastDot > lastSep && lastDot < filename.Length - 1)
            {
                return filename.Substring(lastDot + 1);
            }

            return null;
        }
    }
}
