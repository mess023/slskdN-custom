// <copyright file="WishlistService.cs" company="slskdN Team">
//     Copyright (c) slskdN Team. All rights reserved.
// </copyright>
namespace slskd.Wishlist
{
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Text;
    using System.Text.RegularExpressions;
    using System.Threading;
    using System.Threading.Tasks;
    using Microsoft.Data.Sqlite;
    using Microsoft.EntityFrameworkCore;
    using Microsoft.Extensions.Hosting;
    using Microsoft.Extensions.Options;
    using Serilog;
    using slskd.Search;
    using slskd.Transfers.Downloads;
    using slskd.Transfers.Ranking;
    using slskd.Users.Notes;
    using Soulseek;
    using SlskdSearch = slskd.Search.Search;

    /// <summary>
    ///     Wishlist service interface.
    /// </summary>
    public interface IWishlistService
    {
        /// <summary>
        ///     Gets all wishlist items.
        /// </summary>
        Task<List<WishlistItem>> ListAsync();

        /// <summary>
        ///     Gets a wishlist item by ID.
        /// </summary>
        Task<WishlistItem?> GetAsync(Guid id);

        /// <summary>
        ///     Gets the newest wishlist item with the exact search text, case-insensitively.
        /// </summary>
        Task<WishlistItem?> FindBySearchTextAsync(string searchText);

        /// <summary>
        ///     Creates a new wishlist item.
        /// </summary>
        Task<WishlistItem> CreateAsync(WishlistItem item);

        /// <summary>
        ///     Creates wishlist items in bounded database batches.
        /// </summary>
        Task<List<WishlistItem>> CreateManyAsync(
            IEnumerable<WishlistItem> items,
            CancellationToken cancellationToken = default);

        /// <summary>
        ///     Updates an existing wishlist item.
        /// </summary>
        Task<WishlistItem> UpdateAsync(WishlistItem item);

        /// <summary>
        ///     Updates the filter on multiple wishlist items atomically.
        /// </summary>
        Task<int> UpdateFiltersAsync(
            IEnumerable<Guid> ids,
            string filter,
            CancellationToken cancellationToken = default);

        /// <summary>
        ///     Deletes a wishlist item.
        /// </summary>
        Task DeleteAsync(Guid id);

        /// <summary>
        ///     Manually triggers a search for a wishlist item.
        /// </summary>
        /// <returns>The search, or null without searching when a search for this item is already running.</returns>
        Task<SlskdSearch?> RunSearchAsync(Guid id, CancellationToken cancellationToken = default);

        /// <summary>
        ///     Gets searches linked to a wishlist item.
        /// </summary>
        Task<List<SlskdSearch>> GetSearchesForItemAsync(Guid wishlistItemId, int limit = 50);

        /// <summary>
        ///     Marks a wishlist item as viewed, updating the last-viewed timestamp.
        /// </summary>
        Task MarkViewedAsync(Guid id);

        /// <summary>
        ///     Marks all wishlist items as viewed.
        /// </summary>
        Task MarkAllViewedAsync();

        Task<List<WishlistIgnoredResult>> ListIgnoredResultsAsync(Guid wishlistItemId);

        Task<WishlistIgnoredResult> IgnoreResultAsync(Guid wishlistItemId, string username, string directory);

        Task DeleteIgnoredResultAsync(Guid wishlistItemId, Guid ignoredResultId);

        /// <summary>
        ///     Imports wishlist searches from a CSV playlist export.
        /// </summary>
        Task<WishlistCsvImportResult> ImportCsvAsync(
            string csvText,
            WishlistCsvImportOptions options,
            CancellationToken cancellationToken = default);
    }

    /// <summary>
    ///     Handles wishlist management and background searches.
    /// </summary>
    public class WishlistService : BackgroundService, IWishlistService
    {
        private const int WishlistInsertBatchSize = 40;
        private const int MaximumAutomaticDownloadsPerSearch = 50;

        /// <summary>
        ///     The least a track item keeps waiting for its download after the last attempt ended with nothing
        ///     running. After the settle time the download is given up on and the item searches again.
        /// </summary>
        internal static readonly TimeSpan MinimumDownloadSettleTime = TimeSpan.FromMinutes(30);

        // Items whose search is running now; the background cycle, "search now" and automations all go through ExecuteWishlistSearchAsync.
        private readonly ConcurrentDictionary<Guid, byte> searchesInFlight = new();

        // Downloads of track items given up on since the last look, by request; true when the user cancelled it.
        private readonly ConcurrentQueue<(Guid RequestId, bool ByUser)> givenUpDownloads = new();
        private readonly SemaphoreSlim givenUpSignal = new(0);

        public WishlistService(
            IDbContextFactory<WishlistDbContext> contextFactory,
            IDbContextFactory<slskd.Transfers.TransfersDbContext> transfersContextFactory,
            ISearchService searchService,
            ISoulseekClient soulseekClient,
            IOptionsMonitor<slskd.Options> optionsMonitor,
            ISourceRankingService rankingService,
            IDownloadService downloadService,
            IUserBlockService? userBlockService = null,
            slskd.Shares.IShareService? shareService = null)
        {
            ContextFactory = contextFactory;
            TransfersContextFactory = transfersContextFactory;
            SearchService = searchService;
            Client = soulseekClient;
            OptionsMonitor = optionsMonitor;
            RankingService = rankingService;
            DownloadService = downloadService;
            UserBlockService = userBlockService;
            ShareService = shareService;

            downloadService.DownloadGivenUp += OnDownloadGivenUp;
        }

        private IDbContextFactory<WishlistDbContext> ContextFactory { get; }
        private IDbContextFactory<slskd.Transfers.TransfersDbContext> TransfersContextFactory { get; }
        private ISearchService SearchService { get; }
        private ISoulseekClient Client { get; }
        private IOptionsMonitor<slskd.Options> OptionsMonitor { get; }

        // Instance-wide wishlist policy (wishlist.filter / wishlist.max_downloads) applied on top of each item's own settings.
        private string GlobalFilter => OptionsMonitor.CurrentValue.Wishlist.Filter ?? string.Empty;

        private int GlobalMaxDownloads => OptionsMonitor.CurrentValue.Wishlist.MaxDownloads ?? int.MaxValue;
        private ISourceRankingService RankingService { get; }
        private IDownloadService DownloadService { get; }
        private IUserBlockService? UserBlockService { get; }
        private slskd.Shares.IShareService? ShareService { get; }
        private ILogger Log { get; } = Serilog.Log.ForContext<WishlistService>();

        /// <inheritdoc/>
        public async Task<List<WishlistItem>> ListAsync()
        {
            using var context = ContextFactory.CreateDbContext();
            return await context.WishlistItems
                .OrderByDescending(w => w.CreatedAt)
                .ToListAsync();
        }

        /// <inheritdoc/>
        public async Task<WishlistItem?> GetAsync(Guid id)
        {
            using var context = ContextFactory.CreateDbContext();
            return await context.WishlistItems.FindAsync(id);
        }

        /// <inheritdoc/>
        public async Task<WishlistItem?> FindBySearchTextAsync(string searchText)
        {
            searchText = searchText?.Trim() ?? string.Empty;
            if (searchText.Length == 0)
            {
                return null;
            }

            using var context = ContextFactory.CreateDbContext();
            return await context.WishlistItems
                .AsNoTracking()
                .Where(item => EF.Functions.Collate(item.SearchText, "NOCASE") == searchText)
                .OrderByDescending(item => item.CreatedAt)
                .FirstOrDefaultAsync();
        }

        /// <inheritdoc/>
        public async Task<WishlistItem> CreateAsync(WishlistItem item)
        {
            using var context = ContextFactory.CreateDbContext();

            item.Id = Guid.NewGuid();
            item.CreatedAt = DateTime.UtcNow;

            context.WishlistItems.Add(item);
            await context.SaveChangesAsync();

            Log.Information("Created wishlist item {Id} for search: {SearchText}", item.Id, item.SearchText);
            return item;
        }

        /// <inheritdoc/>
        public async Task<List<WishlistItem>> CreateManyAsync(
            IEnumerable<WishlistItem> items,
            CancellationToken cancellationToken = default)
        {
            var created = items.ToList();
            foreach (var item in created)
            {
                item.Id = Guid.NewGuid();
                item.CreatedAt = DateTime.UtcNow;
            }

            if (created.Count == 0)
            {
                return created;
            }

            using var context = ContextFactory.CreateDbContext();
            await InsertWishlistItemsAsync(context, created, cancellationToken).ConfigureAwait(false);
            Log.Information("Created {Count} wishlist items in a batch", created.Count);
            return created;
        }

        /// <inheritdoc/>
        public async Task<WishlistItem> UpdateAsync(WishlistItem item)
        {
            using var context = ContextFactory.CreateDbContext();

            var existing = await context.WishlistItems.FindAsync(item.Id);
            if (existing == null)
            {
                throw new NotFoundException($"Wishlist item {item.Id} not found");
            }

            // A changed search has not been run yet: forget the old run, so the wait after an empty result does not apply to it.
            if (!string.Equals(existing.SearchText, item.SearchText, StringComparison.Ordinal) ||
                !string.Equals(existing.Filter, item.Filter, StringComparison.Ordinal))
            {
                existing.LastSearchedAt = null;
                existing.RepeatSearchCount = 0;
            }

            // switched back on by hand: it may repeat its search once more
            if (!existing.Enabled && item.Enabled)
            {
                existing.RepeatSearchCount = 0;
            }

            existing.SearchText = item.SearchText;
            existing.Filter = item.Filter;
            existing.Enabled = item.Enabled;
            existing.AutoDownload = item.AutoDownload;
            existing.MaxResults = item.MaxResults;
            existing.MaxDownloads = item.MaxDownloads;
            if (item.LidarrAlbumId.HasValue || item.LidarrTrackId.HasValue)
            {
                existing.LidarrAlbumId = item.LidarrAlbumId;
                existing.LidarrTrackId = item.LidarrTrackId;
                existing.LidarrTrackCount = item.LidarrTrackCount;
                existing.LidarrDurationSeconds = item.LidarrDurationSeconds;
                existing.LidarrReleaseDisambiguation = item.LidarrReleaseDisambiguation;
            }

            await context.SaveChangesAsync();

            Log.Information("Updated wishlist item {Id}", item.Id);
            return existing;
        }

        /// <inheritdoc/>
        public async Task<int> UpdateFiltersAsync(
            IEnumerable<Guid> ids,
            string filter,
            CancellationToken cancellationToken = default)
        {
            var distinctIds = ids.Distinct().ToList();
            if (distinctIds.Count == 0)
            {
                throw new ArgumentException("At least one wishlist item is required", nameof(ids));
            }

            using var context = ContextFactory.CreateDbContext();
            await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
            var items = await context.WishlistItems
                .Where(item => distinctIds.Contains(item.Id))
                .ToListAsync(cancellationToken);
            if (items.Count != distinctIds.Count)
            {
                var missing = distinctIds.Except(items.Select(item => item.Id)).First();
                throw new NotFoundException($"Wishlist item {missing} not found");
            }

            foreach (var item in items)
            {
                item.Filter = filter;
            }

            await context.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            Log.Information("Updated filters for {Count} wishlist items", items.Count);
            return items.Count;
        }

        /// <inheritdoc/>
        public async Task DeleteAsync(Guid id)
        {
            using var context = ContextFactory.CreateDbContext();

            var item = await context.WishlistItems.FindAsync(id);
            if (item != null)
            {
                context.WishlistItems.Remove(item);
                await context.SaveChangesAsync();
                Log.Information("Deleted wishlist item {Id}", id);
            }
        }

        /// <inheritdoc/>
        public async Task<List<SlskdSearch>> GetSearchesForItemAsync(Guid wishlistItemId, int limit = 50)
        {
            return await SearchService.GetByWishlistItemIdAsync(wishlistItemId, limit);
        }

        /// <inheritdoc/>
        public async Task MarkViewedAsync(Guid id)
        {
            using var context = ContextFactory.CreateDbContext();
            var item = await context.WishlistItems.FindAsync(id);
            if (item == null)
            {
                throw new NotFoundException($"Wishlist item {id} not found");
            }

            item.LastViewedAt = DateTime.UtcNow;
            await context.SaveChangesAsync();
        }

        /// <inheritdoc/>
        public async Task MarkAllViewedAsync()
        {
            using var context = ContextFactory.CreateDbContext();
            var now = DateTime.UtcNow;
            await context.WishlistItems
                .Where(i => i.LastViewedAt == null || i.LastSearchedAt > i.LastViewedAt)
                .ExecuteUpdateAsync(updates => updates.SetProperty(item => item.LastViewedAt, now));
        }

        public async Task<List<WishlistIgnoredResult>> ListIgnoredResultsAsync(Guid wishlistItemId)
        {
            using var context = ContextFactory.CreateDbContext();
            if (!await context.WishlistItems.AnyAsync(item => item.Id == wishlistItemId))
            {
                throw new NotFoundException($"Wishlist item {wishlistItemId} not found");
            }

            return await context.WishlistIgnoredResults
                .Where(rule => rule.WishlistItemId == wishlistItemId)
                .OrderByDescending(rule => rule.CreatedAt)
                .ToListAsync();
        }

        public async Task<WishlistIgnoredResult> IgnoreResultAsync(Guid wishlistItemId, string username, string directory)
        {
            using var context = ContextFactory.CreateDbContext();
            if (!await context.WishlistItems.AnyAsync(item => item.Id == wishlistItemId))
            {
                throw new NotFoundException($"Wishlist item {wishlistItemId} not found");
            }

            var normalizedDirectory = NormalizeDirectory(directory);
            var existing = await context.WishlistIgnoredResults.FirstOrDefaultAsync(rule =>
                rule.WishlistItemId == wishlistItemId &&
                rule.Username == username &&
                rule.Directory == normalizedDirectory);
            if (existing != null)
            {
                return existing;
            }

            var rule = new WishlistIgnoredResult
            {
                WishlistItemId = wishlistItemId,
                Username = username,
                Directory = normalizedDirectory,
            };
            context.WishlistIgnoredResults.Add(rule);
            await context.SaveChangesAsync();
            return rule;
        }

        public async Task DeleteIgnoredResultAsync(Guid wishlistItemId, Guid ignoredResultId)
        {
            using var context = ContextFactory.CreateDbContext();
            var rule = await context.WishlistIgnoredResults.FirstOrDefaultAsync(candidate =>
                candidate.Id == ignoredResultId && candidate.WishlistItemId == wishlistItemId);
            if (rule == null)
            {
                throw new NotFoundException($"Ignored wishlist result {ignoredResultId} not found");
            }

            context.WishlistIgnoredResults.Remove(rule);
            await context.SaveChangesAsync();
        }

        /// <inheritdoc/>
        public async Task<SlskdSearch?> RunSearchAsync(Guid id, CancellationToken cancellationToken = default)
        {
            using var context = ContextFactory.CreateDbContext();

            var item = await context.WishlistItems.FindAsync([id], cancellationToken);
            if (item == null)
            {
                throw new NotFoundException($"Wishlist item {id} not found");
            }

            return await ExecuteWishlistSearchAsync(item, context, cancellationToken);
        }

        /// <inheritdoc/>
        public async Task<WishlistCsvImportResult> ImportCsvAsync(
            string csvText,
            WishlistCsvImportOptions options,
            CancellationToken cancellationToken = default)
        {
            var result = new WishlistCsvImportResult();
            var parsed = ParseCsvTracks(csvText, options.IncludeAlbum);

            using var context = ContextFactory.CreateDbContext();
            var existingKeys = (await context.WishlistItems
                    .Select(item => item.SearchText + "\u001f" + item.Filter)
                    .ToListAsync(cancellationToken))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var importKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var track in parsed)
            {
                result.TotalRows++;

                if (string.IsNullOrWhiteSpace(track.SearchText))
                {
                    result.SkippedCount++;
                    result.SkippedRows.Add(new WishlistCsvImportSkippedRow
                    {
                        RowNumber = track.RowNumber,
                        Reason = "Missing artist or track title",
                        RawText = track.RawText,
                    });
                    continue;
                }

                var key = track.SearchText + "\u001f" + options.Filter;
                if (existingKeys.Contains(key) || !importKeys.Add(key))
                {
                    result.DuplicateCount++;
                    continue;
                }

                var item = new WishlistItem
                {
                    Id = Guid.NewGuid(),
                    SearchText = track.SearchText,
                    Filter = options.Filter,
                    Enabled = options.Enabled,
                    AutoDownload = options.AutoDownload,
                    MaxResults = options.MaxResults,
                    CreatedAt = DateTime.UtcNow,
                };

                result.CreatedItems.Add(item);
                existingKeys.Add(key);
            }

            if (result.CreatedItems.Count > 0)
            {
                await InsertWishlistItemsAsync(context, result.CreatedItems, cancellationToken).ConfigureAwait(false);
            }

            result.CreatedCount = result.CreatedItems.Count;
            Log.Information(
                "Imported {CreatedCount} wishlist searches from CSV ({DuplicateCount} duplicates, {SkippedCount} skipped)",
                result.CreatedCount,
                result.DuplicateCount,
                result.SkippedCount);

            return result;
        }

        private static async Task InsertWishlistItemsAsync(
            WishlistDbContext context,
            IReadOnlyList<WishlistItem> items,
            CancellationToken cancellationToken)
        {
            await using var transaction = await context.Database
                .BeginTransactionAsync(cancellationToken)
                .ConfigureAwait(false);
            foreach (var batch in items.Chunk(WishlistInsertBatchSize))
            {
                var values = batch.Select((_, index) =>
                    $"(@id{index}, @search_text{index}, @filter{index}, @enabled{index}, @auto_download{index}, @max_results{index}, @created_at{index}, @last_searched_at{index}, @last_match_count{index}, @last_visible_hit_count{index}, @last_hidden_locked_hit_count{index}, @last_filtered_out_hit_count{index}, @last_ignored_result_hit_count{index}, @last_blocked_hit_count{index}, @last_response_count{index}, @total_search_count{index}, @total_download_count{index}, @max_downloads{index}, @last_search_id{index}, @last_viewed_at{index}, @lidarr_album_id{index}, @lidarr_track_id{index}, @lidarr_track_count{index}, @lidarr_duration_seconds{index}, @lidarr_release_disambiguation{index})");
                var commandText = $"""
                    INSERT INTO WishlistItems (
                        Id,
                        SearchText,
                        Filter,
                        Enabled,
                        AutoDownload,
                        MaxResults,
                        CreatedAt,
                        LastSearchedAt,
                        LastMatchCount,
                        LastVisibleHitCount,
                        LastHiddenLockedHitCount,
                        LastFilteredOutHitCount,
                        LastIgnoredResultHitCount,
                        LastBlockedHitCount,
                        LastResponseCount,
                        TotalSearchCount,
                        TotalDownloadCount,
                        MaxDownloads,
                        LastSearchId,
                        LastViewedAt,
                        LidarrAlbumId,
                        LidarrTrackId,
                        LidarrTrackCount,
                        LidarrDurationSeconds,
                        LidarrReleaseDisambiguation)
                    VALUES {string.Join(", ", values)}
                    """;
                var parameters = new List<object>(batch.Length * 25);

                for (var index = 0; index < batch.Length; index++)
                {
                    var item = batch[index];
                    AddParameter(parameters, $"@id{index}", item.Id);
                    AddParameter(parameters, $"@search_text{index}", item.SearchText);
                    AddParameter(parameters, $"@filter{index}", item.Filter);
                    AddParameter(parameters, $"@enabled{index}", item.Enabled);
                    AddParameter(parameters, $"@auto_download{index}", item.AutoDownload);
                    AddParameter(parameters, $"@max_results{index}", item.MaxResults);
                    AddParameter(parameters, $"@created_at{index}", item.CreatedAt);
                    AddParameter(parameters, $"@last_searched_at{index}", item.LastSearchedAt);
                    AddParameter(parameters, $"@last_match_count{index}", item.LastMatchCount);
                    AddParameter(parameters, $"@last_visible_hit_count{index}", item.LastVisibleHitCount);
                    AddParameter(parameters, $"@last_hidden_locked_hit_count{index}", item.LastHiddenLockedHitCount);
                    AddParameter(parameters, $"@last_filtered_out_hit_count{index}", item.LastFilteredOutHitCount);
                    AddParameter(parameters, $"@last_ignored_result_hit_count{index}", item.LastIgnoredResultHitCount);
                    AddParameter(parameters, $"@last_blocked_hit_count{index}", item.LastBlockedHitCount);
                    AddParameter(parameters, $"@last_response_count{index}", item.LastResponseCount);
                    AddParameter(parameters, $"@total_search_count{index}", item.TotalSearchCount);
                    AddParameter(parameters, $"@total_download_count{index}", item.TotalDownloadCount);
                    AddParameter(parameters, $"@max_downloads{index}", item.MaxDownloads);
                    AddParameter(parameters, $"@last_search_id{index}", item.LastSearchId);
                    AddParameter(parameters, $"@last_viewed_at{index}", item.LastViewedAt);
                    AddParameter(parameters, $"@lidarr_album_id{index}", item.LidarrAlbumId);
                    AddParameter(parameters, $"@lidarr_track_id{index}", item.LidarrTrackId);
                    AddParameter(parameters, $"@lidarr_track_count{index}", item.LidarrTrackCount);
                    AddParameter(parameters, $"@lidarr_duration_seconds{index}", item.LidarrDurationSeconds);
                    AddParameter(parameters, $"@lidarr_release_disambiguation{index}", item.LidarrReleaseDisambiguation);
                }

                await context.Database
                    .ExecuteSqlRawAsync(commandText, parameters, cancellationToken)
                    .ConfigureAwait(false);
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        private static void AddParameter(List<object> parameters, string name, object? value)
        {
            parameters.Add(new SqliteParameter(name, value ?? DBNull.Value));
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            // Critical: never block host startup (BackgroundService.StartAsync runs until first await)
            await Task.Yield();

            Log.Information("Wishlist background service started");

            // Wait for Soulseek to connect before the first run so we don't immediately
            // miss the first interval on a fresh start when the network is still coming up.
            var warmupDeadline = DateTime.UtcNow.AddSeconds(60);
            while (!stoppingToken.IsCancellationRequested
                   && !IsClientSearchReady()
                   && DateTime.UtcNow < warmupDeadline)
            {
                await Task.Delay(2000, stoppingToken).ConfigureAwait(false);
            }

            while (!stoppingToken.IsCancellationRequested)
            {
                var options = OptionsMonitor.CurrentValue;
                var intervalSeconds = Client.ServerInfo.WishlistInterval ??
                    options.Wishlist?.IntervalSeconds ??
                    3600;

                try
                {
                    if (options.Wishlist?.Enabled == true && IsClientSearchReady())
                    {
                        await ProcessWishlistItemsAsync(stoppingToken);
                    }
                }
                catch (InvalidOperationException ex) when (IsExpectedSearchDeferral(ex))
                {
                    Log.Warning("Deferred wishlist cycle because search is temporarily unavailable: {Message}", ex.Message);
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "Error processing wishlist items: {Message}", ex.Message);
                }

                await WaitForNextCycleAsync(TimeSpan.FromSeconds(intervalSeconds), stoppingToken);
            }

            Log.Information("Wishlist background service stopped");
        }

        internal static IReadOnlyList<WishlistCsvTrack> ParseCsvTracks(string csvText, bool includeAlbum)
        {
            var rows = ParseCsvRows(csvText);
            if (rows.Count == 0)
            {
                return [];
            }

            var firstRow = rows[0];
            var hasHeader = LooksLikeHeader(firstRow);
            var header = hasHeader ? firstRow : [];
            var titleIndex = hasHeader ? FindColumn(header, "trackname", "track", "title", "songname", "song", "name") : 0;
            var artistIndex = hasHeader ? FindColumn(header, "artistname", "artistnames", "artists", "artist") : 1;
            var albumIndex = hasHeader ? FindColumn(header, "albumname", "album", "release") : 2;
            var startIndex = hasHeader ? 1 : 0;
            var tracks = new List<WishlistCsvTrack>();

            for (var index = startIndex; index < rows.Count; index++)
            {
                var row = rows[index];
                var title = GetCell(row, titleIndex);
                var artist = GetCell(row, artistIndex);
                var album = GetCell(row, albumIndex);
                var searchText = BuildSearchText(title, artist, includeAlbum ? album : string.Empty);

                tracks.Add(new WishlistCsvTrack
                {
                    RowNumber = index + 1,
                    SearchText = searchText,
                    RawText = string.Join(",", row),
                });
            }

            return tracks;
        }

        private static string BuildSearchText(string title, string artist, string album)
        {
            var parts = new[] { artist, title, album }
                .Select(part => part.Trim())
                .Where(part => !string.IsNullOrWhiteSpace(part))
                .ToArray();

            return parts.Length >= 2 ? string.Join(" ", parts) : string.Empty;
        }

        private static int FindColumn(IReadOnlyList<string> header, params string[] names)
        {
            for (var index = 0; index < header.Count; index++)
            {
                var normalized = NormalizeHeader(header[index]);
                if (names.Contains(normalized, StringComparer.OrdinalIgnoreCase))
                {
                    return index;
                }
            }

            return -1;
        }

        private static string GetCell(IReadOnlyList<string> row, int index)
        {
            return index >= 0 && index < row.Count ? row[index].Trim() : string.Empty;
        }

        private static bool LooksLikeHeader(IReadOnlyList<string> row)
        {
            return row
                .Select(NormalizeHeader)
                .Any(value => value is "trackname" or "track" or "title" or "songname" or "song" or "artistname" or "artist" or "artists" or "albumname" or "album");
        }

        private static string NormalizeHeader(string value)
        {
            var builder = new StringBuilder();
            foreach (var ch in value)
            {
                if (char.IsLetterOrDigit(ch))
                {
                    builder.Append(char.ToLowerInvariant(ch));
                }
            }

            return builder.ToString();
        }

        private static List<List<string>> ParseCsvRows(string csvText)
        {
            var rows = new List<List<string>>();
            var row = new List<string>();
            var field = new StringBuilder();
            var inQuotes = false;

            for (var index = 0; index < csvText.Length; index++)
            {
                var ch = csvText[index];
                if (ch == '"')
                {
                    if (inQuotes && index + 1 < csvText.Length && csvText[index + 1] == '"')
                    {
                        field.Append('"');
                        index++;
                    }
                    else
                    {
                        inQuotes = !inQuotes;
                    }
                }
                else if (ch == ',' && !inQuotes)
                {
                    row.Add(field.ToString());
                    field.Clear();
                }
                else if ((ch == '\n' || ch == '\r') && !inQuotes)
                {
                    if (ch == '\r' && index + 1 < csvText.Length && csvText[index + 1] == '\n')
                    {
                        index++;
                    }

                    row.Add(field.ToString());
                    field.Clear();
                    AddCsvRow(rows, row);
                    row = [];
                }
                else
                {
                    field.Append(ch);
                }
            }

            row.Add(field.ToString());
            AddCsvRow(rows, row);
            return rows;
        }

        private static void AddCsvRow(List<List<string>> rows, List<string> row)
        {
            if (row.Any(value => !string.IsNullOrWhiteSpace(value)))
            {
                rows.Add(row);
            }
        }

        private async Task ProcessWishlistItemsAsync(CancellationToken cancellationToken)
        {
            using var context = ContextFactory.CreateDbContext();

            var enabledItems = await context.WishlistItems
                .Where(w => w.Enabled)
                .OrderBy(w => w.LastSearchedAt ?? DateTime.MinValue)
                .ThenBy(w => w.CreatedAt)
                .ToListAsync(cancellationToken);

            Log.Information("Processing {Count} enabled wishlist items", enabledItems.Count);

            foreach (var item in enabledItems)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                try
                {
                    await context.Entry(item).ReloadAsync(cancellationToken);
                    if (context.Entry(item).State == EntityState.Detached || !item.Enabled)
                    {
                        continue;
                    }

                    if (!await ProcessItemInCycleAsync(item, context, cancellationToken))
                    {
                        continue;
                    }

                    // Small delay between searches to avoid hammering the network
                    await Task.Delay(5000, cancellationToken);
                }
                catch (InvalidOperationException ex) when (IsSearchRateLimitExceeded(ex))
                {
                    Log.Warning("Stopping wishlist cycle early because the Soulseek search safety budget is exhausted");
                    break;
                }
                catch (InvalidOperationException ex) when (IsSearchUnavailableDuringLogin(ex))
                {
                    Log.Warning("Stopping wishlist cycle early because Soulseek is still logging in: {Message}", ex.Message);
                    break;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    Log.Debug("Wishlist cycle cancelled during shutdown");
                    break;
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "Error executing wishlist search for {Id}: {Message}", item.Id, ex.Message);
                }
            }
        }

        /// <summary>
        ///     How the downloads of one slot of a track item stand, read from the download requests the item created:
        ///     how many came in, how many are still under way, and whether one was given up on. BesideFor names the
        ///     request whose download is marked "keep waiting" and has waited in a peer's queue past the timeout, with
        ///     nothing running next to it: that request may get a second source.
        /// </summary>
        internal readonly record struct SlotDownloads(int Succeeded, int Pending, bool Failed, Guid? BesideFor = null)
        {
            /// <summary>Gets what counts against the download limit: what is in and what is under way.</summary>
            public int Used => Succeeded + Pending;
        }

        /// <summary>
        ///     How a track item's downloads stand. A plain search, which also takes the extended mix, has two slots
        ///     that are counted apart; every other search has only the first.
        /// </summary>
        internal readonly record struct TrackDownloadState(SlotDownloads Original, SlotDownloads Extended, bool CancelledByUser = false)
        {
            public int Succeeded => Original.Succeeded + Extended.Succeeded;

            public int Pending => Original.Pending + Extended.Pending;
        }

        /// <summary>
        ///     What a track item with automatic downloads does next.
        /// </summary>
        internal enum TrackStep
        {
            /// <summary>Search the network (when the wait after an empty search allows it).</summary>
            Search,

            /// <summary>A download was given up on: take the next result of the last search.</summary>
            NextResult,

            /// <summary>A download is still under way.</summary>
            Wait,

            /// <summary>The item is done.</summary>
            Done,

            /// <summary>The user cancelled its download: switch the item off, without trying another source.</summary>
            Stopped,
        }

        /// <summary>
        ///     A track item's downloads and what follows from them.
        /// </summary>
        /// <param name="Step">What the item does next.</param>
        /// <param name="Downloads">How its downloads stand.</param>
        /// <param name="TwoSlots">True for a plain search, which also takes the extended mix.</param>
        /// <param name="OriginalIn">True when the track the search names has come in.</param>
        /// <param name="ExtendedIn">True when the extended mix is in: downloaded, or shared locally.</param>
        /// <param name="OriginalNeedsNext">True when a download of the original was given up on and nothing replaces it yet.</param>
        /// <param name="ExtendedNeedsNext">The same for the extended mix.</param>
        internal readonly record struct TrackPlan(
            TrackStep Step,
            TrackDownloadState Downloads,
            bool TwoSlots,
            bool OriginalIn,
            bool ExtendedIn,
            bool OriginalNeedsNext,
            bool ExtendedNeedsNext);

        /// <summary>
        ///     True while an item whose last search found nothing usable has to wait for its next background search.
        ///     Job-owned items keep their own schedule: the job gives up after a fixed number of searches.
        /// </summary>
        internal static bool IsWaitingAfterEmptySearch(WishlistItem item, int retryHours, DateTime now)
            => retryHours > 0
                && item.JobId == null
                && item.LastSearchedAt.HasValue
                && item.LastMatchCount == 0
                && now - item.LastSearchedAt.Value < TimeSpan.FromHours(retryHours);

        /// <summary>
        ///     How many more files a track item may queue now, given how many it already has or has under way.
        ///     Without a limit of its own an item queues one search's worth, once.
        /// </summary>
        internal static int RemainingTrackDownloads(int? itemLimit, int globalLimit, int used)
            => itemLimit.HasValue
                ? Math.Min(itemLimit.Value, globalLimit) - used
                : used > 0 ? 0 : globalLimit;

        /// <summary>
        ///     The number of successful downloads after which a track item is done: its own limit (one when unset),
        ///     capped by wishlist.max_downloads.
        /// </summary>
        private int TrackDownloadLimit(WishlistItem item) => Math.Min(item.MaxDownloads ?? 1, GlobalMaxDownloads);

        /// <summary>
        ///     Queues a given-up download of a track item for an immediate follow-up.
        /// </summary>
        private void OnDownloadGivenUp(slskd.Transfers.Transfer transfer)
        {
            // only a track item follows up its own downloads (they are queued with NoAutoRetry)
            if (transfer.NoAutoRetry && transfer.RequestId is { } requestId)
            {
                givenUpDownloads.Enqueue((requestId, transfer.Exception == slskd.Transfers.Downloads.DownloadService.CancelledByUserMessage));
                givenUpSignal.Release();
            }
        }

        /// <summary>
        ///     Waits for the next cycle. A download of a track item that is given up on meanwhile is followed up at
        ///     once, not at the next cycle.
        /// </summary>
        private async Task WaitForNextCycleAsync(TimeSpan interval, CancellationToken stoppingToken)
        {
            var due = DateTime.UtcNow + interval;
            while (due - DateTime.UtcNow is var left && left > TimeSpan.Zero && await givenUpSignal.WaitAsync(left, stoppingToken))
            {
                try
                {
                    await FollowUpGivenUpDownloadsAsync(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "Could not follow up a given-up wishlist download: {Message}", ex.Message);
                }
            }
        }

        /// <summary>
        ///     Follows up the downloads of track items given up on since the last look. An item whose download the user
        ///     cancelled is switched off: it does not try another source. Any other item takes its next step now, which
        ///     is the next result of its last search.
        /// </summary>
        internal async Task FollowUpGivenUpDownloadsAsync(CancellationToken cancellationToken)
        {
            var given = new List<(Guid RequestId, bool ByUser)>();
            while (givenUpDownloads.TryDequeue(out var download))
            {
                given.Add(download);
            }

            if (given.Count == 0)
            {
                return;
            }

            var requestIds = given.Select(download => download.RequestId).Distinct().ToList();
            Dictionary<Guid, Guid> itemByRequest;
            await using (var transfers = TransfersContextFactory.CreateDbContext())
            {
                itemByRequest = await transfers.DownloadRequests
                    .AsNoTracking()
                    .Where(request => requestIds.Contains(request.Id) && request.WishlistItemId != null)
                    .ToDictionaryAsync(request => request.Id, request => request.WishlistItemId!.Value, cancellationToken)
                    .ConfigureAwait(false);
            }

            using var context = ContextFactory.CreateDbContext();
            foreach (var downloads in given.Where(download => itemByRequest.ContainsKey(download.RequestId)).GroupBy(download => itemByRequest[download.RequestId]))
            {
                var item = await context.WishlistItems.FirstOrDefaultAsync(w => w.Id == downloads.Key, cancellationToken);
                if (item == null || !item.Enabled || item.SearchMode != "track" || !item.AutoDownload)
                {
                    continue;
                }

                if (downloads.Any(download => download.ByUser))
                {
                    item.Enabled = false;
                    await context.SaveChangesAsync(cancellationToken);
                    Log.Information("Wishlist item {Id} ({SearchText}) switched off: its download was cancelled by the user", item.Id, item.SearchText);
                    continue;
                }

                if (OptionsMonitor.CurrentValue.Wishlist?.Enabled == true && IsClientSearchReady())
                {
                    await ProcessItemInCycleAsync(item, context, cancellationToken);
                }
            }
        }

        /// <summary>
        ///     One item's turn in the background cycle.
        /// </summary>
        /// <returns>True when the item was acted on (searched, or its next result queued).</returns>
        internal async Task<bool> ProcessItemInCycleAsync(WishlistItem item, WishlistDbContext context, CancellationToken cancellationToken)
        {
            if (!await ShouldSearchInCycleAsync(item, context, cancellationToken))
            {
                return false;
            }

            await ExecuteWishlistSearchAsync(item, context, cancellationToken, cycle: true);
            return true;
        }

        /// <summary>
        ///     Decides, without using the network, whether the background cycle searches this item now. A track item
        ///     whose track is already in (shared locally, or downloaded) is switched off here.
        /// </summary>
        internal async Task<bool> ShouldSearchInCycleAsync(WishlistItem item, WishlistDbContext context, CancellationToken cancellationToken)
        {
            var options = OptionsMonitor.CurrentValue.Wishlist;

            if (item.SearchMode == "track")
            {
                if (options.SkipOwned && await FindOwnedCopyAsync(item, extendedMix: false, cancellationToken) is { } owned)
                {
                    item.Enabled = false;
                    await context.SaveChangesAsync(cancellationToken);
                    Log.Information("Wishlist item {Id} ({SearchText}) switched off without searching: already owned as {Filename}", item.Id, item.SearchText, owned);
                    return false;
                }

                if (item.AutoDownload)
                {
                    var plan = await GetTrackPlanAsync(item, cancellationToken);
                    switch (plan.Step)
                    {
                        case TrackStep.Done:
                            item.Enabled = false;
                            await context.SaveChangesAsync(cancellationToken);
                            Log.Information("Wishlist item {Id} ({SearchText}) switched off: {Count} download(s) succeeded", item.Id, item.SearchText, plan.Downloads.Succeeded);
                            return false;

                        case TrackStep.Stopped:
                            item.Enabled = false;
                            await context.SaveChangesAsync(cancellationToken);
                            Log.Information("Wishlist item {Id} ({SearchText}) switched off: its download was cancelled by the user", item.Id, item.SearchText);
                            return false;

                        case TrackStep.Wait:
                            Log.Debug("Skipped wishlist search for {Id} ({SearchText}): its download is still under way", item.Id, item.SearchText);
                            return false;

                        case TrackStep.NextResult:
                            // not a new search: the wait after an empty search does not apply
                            return true;
                    }
                }
            }

            if (IsWaitingAfterEmptySearch(item, options.EmptyResultRetryHours, DateTime.UtcNow) && !await LastSearchFailedAsync(item))
            {
                return false;
            }

            return true;
        }

        /// <summary>
        ///     True when the item's last search ended in an error or was cancelled. Such a search says nothing about
        ///     whether results exist, so it does not start the wait that follows an empty result.
        /// </summary>
        private async Task<bool> LastSearchFailedAsync(WishlistItem item)
        {
            if (!item.LastSearchId.HasValue)
            {
                return false;
            }

            var lastSearchId = item.LastSearchId.Value;
            var last = await SearchService.FindAsync(search => search.Id == lastSearchId, includeResponses: false);
            return last != null && (last.State.HasFlag(SearchStates.Errored) || last.State.HasFlag(SearchStates.Cancelled));
        }

        /// <summary>
        ///     Looks for a finished lossless copy of a track item's track: first in the local shares, then among the
        ///     downloads that have come in since (the share index is only as fresh as the last scan).
        /// </summary>
        /// <param name="item">The track item.</param>
        /// <param name="extendedMix">True to look for the track's plain "Extended Mix" instead of the version the
        /// item asks for.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The file's name, or null when there is none (or when in doubt).</returns>
        private async Task<string?> FindOwnedCopyAsync(WishlistItem item, bool extendedMix, CancellationToken cancellationToken)
        {
            try
            {
                if (ShareService != null)
                {
                    var files = await ShareService.SearchLocalAsync(new SearchQuery(item.SoulseekSearchText)).ConfigureAwait(false);
                    foreach (var file in files)
                    {
                        cancellationToken.ThrowIfCancellationRequested();

                        if (!WishlistOwnership.IsOwnedCopy(item.SoulseekSearchText, file.Filename, extendedMix))
                        {
                            continue;
                        }

                        // The shared name hides the folders above the share root and may be an alias: the rule on
                        // folders for unfinished downloads is applied to the real path as well.
                        var localFilename = (await ShareService.ResolveFileAsync(file.Filename).ConfigureAwait(false)).Filename;
                        if (!IsInIncompleteDirectory(localFilename) &&
                            !WishlistOwnership.IsInUnfinishedFolder(localFilename.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries)))
                        {
                            return file.Filename;
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // Not being able to tell means "not owned": the item is searched as usual.
                Log.Debug(ex, "Could not check the shares for an owned copy of {SearchText}: {Message}", item.SearchText, ex.Message);
            }

            return await FindDownloadedCopyAsync(item, extendedMix, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        ///     Looks among the downloads that succeeded for another request (another wishlist item with nearly the
        ///     same search text, or a manual download) for a lossless file that is still on disk and whose name
        ///     contains every word of this item's search text. Without this the second of two such items fetches
        ///     the same track once more.
        /// </summary>
        private async Task<string?> FindDownloadedCopyAsync(WishlistItem item, bool extendedMix, CancellationToken cancellationToken)
        {
            // any word narrows the query; all of them are checked afterwards. SQLite's LIKE ignores case for ASCII only.
            var words = WishlistOwnership.Words(item.SoulseekSearchText);
            var word = words.Where(w => w.All(char.IsAscii)).OrderByDescending(w => w.Length).FirstOrDefault();
            if (word == null || word.Length < 3)
            {
                return null;
            }

            try
            {
                await using var context = TransfersContextFactory.CreateDbContext();

                var itemId = item.Id;
                var downloaded = await context.Transfers
                    .AsNoTracking()
                    .Where(t => t.Direction == TransferDirection.Download)
                    .Where(t => (t.State & TransferStates.Succeeded) == TransferStates.Succeeded)
                    .Where(t => t.LocalFilename != null && EF.Functions.Like(t.LocalFilename, $"%{word}%"))
                    .Where(t => !context.DownloadRequests.Any(request => request.Id == t.RequestId && request.WishlistItemId == itemId))
                    .Select(t => t.LocalFilename!)
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);

                return downloaded.FirstOrDefault(localFilename =>
                    WishlistOwnership.IsOwnedCopy(item.SoulseekSearchText, localFilename, extendedMix) &&
                    !IsInIncompleteDirectory(localFilename) &&
                    System.IO.File.Exists(localFilename));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Could not check earlier downloads for a copy of {SearchText}: {Message}", item.SearchText, ex.Message);
                return null;
            }
        }

        /// <summary>
        ///     True when a local file lies in the configured incomplete directory, whatever that directory is called.
        ///     <see cref="WishlistOwnership"/> already rejects folders named after unfinished downloads; this covers
        ///     an incomplete directory with another name.
        /// </summary>
        private bool IsInIncompleteDirectory(string localFilename)
        {
            var incomplete = OptionsMonitor.CurrentValue.Directories.Incomplete;
            if (string.IsNullOrWhiteSpace(incomplete))
            {
                return false;
            }

            var root = Path.GetFullPath(incomplete).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            return Path.GetFullPath(localFilename).StartsWith(root, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        ///     How long a failed download is left to the automatic retries before the item gives up on it: at least
        ///     <see cref="MinimumDownloadSettleTime"/>, and long enough for auto-retry to have had two turns (it waits
        ///     retry_delay_seconds after a failure and scans every check_interval_seconds).
        /// </summary>
        private TimeSpan DownloadSettleTime()
        {
            var autoRetry = OptionsMonitor.CurrentValue.Global.Download.AutoRetry;
            var retryWindow = autoRetry.Enabled
                ? TimeSpan.FromSeconds(2L * (autoRetry.RetryDelaySeconds + autoRetry.CheckIntervalSeconds))
                : TimeSpan.Zero;

            return retryWindow > MinimumDownloadSettleTime ? retryWindow : MinimumDownloadSettleTime;
        }

        /// <summary>
        ///     Reads how a track item's downloads stand. A request with nothing running whose last attempt was given up
        ///     on (removed from the downloads list) is closed as failed, and the item is free to try another source;
        ///     closed as cancelled when the user cancelled that attempt, so that no other source is tried. One whose
        ///     last attempt is still restarted at the same peer is waited for, but not longer than
        ///     <see cref="DownloadSettleTime"/> plus <see cref="slskd.Transfers.Downloads.DownloadService.RestartWindow"/> after it ended.
        /// </summary>
        private async Task<TrackDownloadState> GetTrackDownloadStateAsync(WishlistItem item, CancellationToken cancellationToken)
        {
            var itemId = item.Id;
            var twoSlots = TrackTitleMatch.AllowsExtendedMix(item.SearchText);

            try
            {
                await using var context = TransfersContextFactory.CreateDbContext();

                var read = () => context.DownloadRequests
                    .AsNoTracking()
                    .Where(request => request.WishlistItemId == itemId)
                    .Select(request => new { request.Id, request.State, request.CreatedAt, request.OriginalFilename })
                    .ToListAsync(cancellationToken);

                var requests = await read().ConfigureAwait(false);
                var open = requests.Where(request => request.State == DownloadRequestState.Active).ToList();
                var besideFor = new HashSet<Guid>();
                var cancelled = 0;
                if (open.Count > 0)
                {
                    var openIds = open.Select(request => request.Id).ToList();
                    var attempts = (await context.Transfers
                        .AsNoTracking()
                        .Where(transfer => transfer.RequestId.HasValue && openIds.Contains(transfer.RequestId.Value))
                        .Select(transfer => new
                        {
                            RequestId = transfer.RequestId!.Value,
                            transfer.Id,
                            transfer.State,
                            transfer.EndedAt,
                            transfer.NoAutoRetry,
                            transfer.KeepWaiting,
                            transfer.Removed,
                            transfer.Exception,
                            WaitingSince = transfer.EnqueuedAt ?? transfer.RequestedAt,
                        })
                        .ToListAsync(cancellationToken)
                        .ConfigureAwait(false))
                        .ToLookup(attempt => attempt.RequestId);

                    var now = DateTime.UtcNow;
                    var settledBefore = now - DownloadSettleTime();
                    var queueTimeoutHours = OptionsMonitor.CurrentValue.AutoReplace.QueueTimeoutHours;
                    var givenUp = new List<Guid>();
                    var cancelledByUser = new List<Guid>();
                    foreach (var request in open)
                    {
                        var own = attempts[request.Id].ToList();
                        var running = own.Where(attempt => !attempt.State.HasFlag(TransferStates.Completed)).ToList();

                        // Automatic replacement leaves these downloads alone, so one that keeps waiting in a peer's
                        // queue is cancelled here. It still counts as under way now; the next look gives up on it.
                        // ponytail: a peer that is busy sending us other files is not spared, unlike in auto-replace.
                        foreach (var waiting in running.Where(attempt =>
                            attempt.NoAutoRetry &&
                            !attempt.KeepWaiting &&
                            queueTimeoutHours > 0 &&
                            attempt.State == (TransferStates.Queued | TransferStates.Remotely) &&
                            now - attempt.WaitingSince >= TimeSpan.FromHours(queueTimeoutHours)))
                        {
                            Log.Information("Cancelling a download of wishlist item {Id} that waited in a peer's queue for over {Hours} hours", itemId, queueTimeoutHours);
                            DownloadService.TryCancel(waiting.Id);
                        }

                        // One marked "keep waiting" stays in its queue. Past the timeout, with nothing running next to
                        // it, the next result of the search is downloaded next to it, under the same request.
                        if (queueTimeoutHours > 0 && running.Count > 0 && running.All(attempt =>
                            attempt.KeepWaiting &&
                            attempt.State == (TransferStates.Queued | TransferStates.Remotely) &&
                            now - attempt.WaitingSince >= TimeSpan.FromHours(queueTimeoutHours)))
                        {
                            besideFor.Add(request.Id);
                        }

                        if (running.Count > 0)
                        {
                            continue;
                        }

                        // a request whose attempts were all pruned counts from its creation
                        var lastActivity = own.Count == 0 ? request.CreatedAt : own.Max(attempt => attempt.EndedAt ?? DateTime.MinValue);
                        var last = own.OrderByDescending(attempt => attempt.EndedAt).FirstOrDefault();

                        if (last?.Removed == true && last.Exception == slskd.Transfers.Downloads.DownloadService.CancelledByUserMessage)
                        {
                            cancelledByUser.Add(request.Id);
                        }
                        else if (last?.Removed == true || lastActivity < settledBefore - slskd.Transfers.Downloads.DownloadService.RestartWindow)
                        {
                            givenUp.Add(request.Id);
                        }
                    }

                    // Checked again in the same statement: a new attempt may have been queued since the read above. A
                    // request with an attempt running is not given up, and counts as still under way.
                    Task<int> CloseAsync(List<Guid> ids, DownloadRequestState state)
                        => context.DownloadRequests
                            .Where(request => ids.Contains(request.Id) && request.State == DownloadRequestState.Active)
                            .Where(request => !context.Transfers.Any(transfer =>
                                transfer.RequestId == request.Id &&
                                (transfer.State & TransferStates.Completed) != TransferStates.Completed))
                            .ExecuteUpdateAsync(
                                setter => setter
                                    .SetProperty(request => request.State, state)
                                    .SetProperty(request => request.CompletedAt, DateTime.UtcNow),
                                cancellationToken);

                    var closed = givenUp.Count > 0 ? await CloseAsync(givenUp, DownloadRequestState.Failed).ConfigureAwait(false) : 0;
                    if (closed > 0)
                    {
                        Log.Information("Gave up on {Count} failed download(s) of wishlist item {Id}; the item tries another source", closed, itemId);
                    }

                    cancelled = cancelledByUser.Count > 0 ? await CloseAsync(cancelledByUser, DownloadRequestState.Cancelled).ConfigureAwait(false) : 0;
                    if (closed + cancelled > 0)
                    {
                        requests = await read().ConfigureAwait(false);
                    }
                }

                SlotDownloads Slot(bool extended)
                {
                    var own = requests
                        .Where(request => (twoSlots && TrackTitleMatch.IsExtendedMixFile(request.OriginalFilename)) == extended)
                        .ToList();
                    return new SlotDownloads(
                        own.Count(request => request.State == DownloadRequestState.Completed),
                        own.Count(request => request.State == DownloadRequestState.Active),
                        own.Any(request => request.State == DownloadRequestState.Failed),
                        own.Where(request => request.State == DownloadRequestState.Active && besideFor.Contains(request.Id))
                            .Select(request => (Guid?)request.Id)
                            .FirstOrDefault());
                }

                return new TrackDownloadState(Slot(extended: false), Slot(extended: true), cancelled > 0);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // Not knowing must not lead to a second download: treat the item as busy and look again next cycle.
                Log.Warning(ex, "Could not read the download state of wishlist item {Id}; not downloading for it this cycle: {Message}", itemId, ex.Message);
                return new TrackDownloadState(new SlotDownloads(0, 1, false), default);
            }
        }

        /// <summary>
        ///     Reads a track item's downloads and decides what it does next.
        /// </summary>
        /// <remarks>
        ///     The item is done once the track its search names is in. A plain search also takes the extended mix:
        ///     while that one is under way, or still has results to try, the item stays on. When only the extended
        ///     mix was found and has come in, the item is done too; an extended mix that was merely shared locally
        ///     does not end it, it then searches for the original alone.
        /// </remarks>
        private async Task<TrackPlan> GetTrackPlanAsync(WishlistItem item, CancellationToken cancellationToken)
        {
            var downloads = await GetTrackDownloadStateAsync(item, cancellationToken);
            var twoSlots = TrackTitleMatch.AllowsExtendedMix(item.SearchText);

            var originalIn = downloads.Original.Succeeded > 0 && downloads.Succeeded >= TrackDownloadLimit(item);
            var extendedDownloaded = downloads.Extended.Succeeded > 0;
            var extendedIn = twoSlots && (extendedDownloaded ||
                (OptionsMonitor.CurrentValue.Wishlist.SkipOwned && await FindOwnedCopyAsync(item, extendedMix: true, cancellationToken) != null));

            var originalNeedsNext = !originalIn &&
                (downloads.Original.BesideFor.HasValue || (downloads.Original.Failed && downloads.Original.Pending == 0));
            var extendedNeedsNext = twoSlots && !extendedIn &&
                (downloads.Extended.BesideFor.HasValue || (downloads.Extended.Failed && downloads.Extended.Pending == 0));

            var step =
                downloads.CancelledByUser && downloads.Pending == 0 ? TrackStep.Stopped
                : originalNeedsNext || extendedNeedsNext ? TrackStep.NextResult
                : downloads.Pending > 0 ? TrackStep.Wait
                : originalIn || extendedDownloaded ? TrackStep.Done
                : TrackStep.Search;

            return new TrackPlan(step, downloads, twoSlots, originalIn, extendedIn, originalNeedsNext, extendedNeedsNext);
        }

        /// <summary>
        ///     For a track item one of whose downloads was given up on: queues the next best result of its last
        ///     search, without searching the network. The source that failed is left out, so this walks down the
        ///     results in ranking order, one per cycle and per slot.
        /// </summary>
        /// <remarks>
        ///     When no result is left, the item repeats its search once. When the results of that search are used up
        ///     as well, it is switched off. The extended mix never brings about a search of its own: once the track
        ///     itself is in and the extended mix has no result left, the item is done.
        /// </remarks>
        /// <returns>False when the item has to search the network now; true when this cycle is done for it.</returns>
        private async Task<bool> TryTakeNextResultAsync(WishlistItem item, WishlistDbContext context, CancellationToken cancellationToken)
        {
            if (item.SearchMode != "track" || !item.AutoDownload)
            {
                return false;
            }

            var plan = await GetTrackPlanAsync(item, cancellationToken);
            if (plan.Step != TrackStep.NextResult)
            {
                return false;
            }

            var lastSearchId = item.LastSearchId;
            var last = lastSearchId.HasValue
                ? await SearchService.FindAsync(search => search.Id == lastSearchId.Value, includeResponses: true)
                : null;

            var queued = 0;
            if (last?.Responses?.Any() == true)
            {
                var ignoredResults = await context.WishlistIgnoredResults
                    .Where(rule => rule.WishlistItemId == item.Id)
                    .ToListAsync(cancellationToken);
                IReadOnlySet<string> blockedUsers = UserBlockService == null
                    ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                    : await UserBlockService.GetBlockedUsernamesAsync(cancellationToken);

                // a download that keeps waiting does not count against the limit of the source started next to it
                static int Used(SlotDownloads slot) => slot.Used - (slot.BesideFor.HasValue ? 1 : 0);

                if (plan.OriginalNeedsNext)
                {
                    queued += (await AutoDownloadBestResultsAsync(last, item, ignoredResults, blockedUsers, Used(plan.Downloads.Original), cancellationToken, besideFor: plan.Downloads.Original.BesideFor)).EnqueuedCount;
                }

                if (plan.ExtendedNeedsNext)
                {
                    queued += (await AutoDownloadBestResultsAsync(last, item, ignoredResults, blockedUsers, Used(plan.Downloads.Extended), cancellationToken, extendedMixSlot: true, besideFor: plan.Downloads.Extended.BesideFor)).EnqueuedCount;
                }
            }

            if (queued > 0)
            {
                item.TotalDownloadCount += queued;
                await context.SaveChangesAsync(cancellationToken);
                Log.Information("Wishlist item {Id} ({SearchText}) queued the next result of its last search, after a failed download or next to one that keeps waiting", item.Id, item.SearchText);
                return true;
            }

            if (plan.Downloads.Pending > 0)
            {
                return true;
            }

            if (plan.OriginalIn || item.RepeatSearchCount > 0)
            {
                item.Enabled = false;
                await context.SaveChangesAsync(cancellationToken);
                Log.Information("Wishlist item {Id} ({SearchText}) switched off: every result it could download has failed", item.Id, item.SearchText);
                return true;
            }

            item.RepeatSearchCount++;
            await context.SaveChangesAsync(cancellationToken);
            Log.Information("Wishlist item {Id} ({SearchText}) has no result left to try; it repeats its search once", item.Id, item.SearchText);
            return false;
        }

        /// <summary>
        ///     The peer and file of every attempt of this item's requests that were given up on. The next search
        ///     usually finds the same source first; without this the item would download it, fail and give up again
        ///     every cycle, without ever trying another source.
        /// </summary>
        /// <param name="itemId">The wishlist item.</param>
        /// <param name="alsoRequest">A request whose sources are left out as well, failed or not: the one a second source is started for.</param>
        /// <param name="cancellationToken">The token to monitor for cancellation.</param>
        /// <returns>
        ///     The failed sources, and the peers that refused one of them within the last 90 minutes because they were too busy.
        ///     Such a peer refuses its other copies of the file just the same, so those are skipped too.
        /// </returns>
        private async Task<(HashSet<(string Username, string Filename)> Files, HashSet<string> BusyPeers)> GetFailedSourcesAsync(Guid itemId, Guid? alsoRequest, CancellationToken cancellationToken)
        {
            try
            {
                await using var context = TransfersContextFactory.CreateDbContext();

                // an attempt that a restart cut short says nothing about its source: that source may be taken again
                var shutdown = Application.ApplicationShutdownTransferExceptionMessage;
                var sources = await context.Transfers
                    .AsNoTracking()
                    .Where(transfer => (alsoRequest.HasValue && transfer.RequestId == alsoRequest) || context.DownloadRequests.Any(request =>
                        request.Id == transfer.RequestId &&
                        request.WishlistItemId == itemId &&
                        request.State == DownloadRequestState.Failed))
                    .Where(transfer => transfer.Exception != shutdown)
                    .Select(transfer => new { transfer.Username, transfer.Filename, transfer.Exception, transfer.EndedAt })
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);

                var busySince = DateTime.UtcNow - BusyPeerWindow;
                var busyPeers = sources
                    .Where(source => source.EndedAt >= busySince && IsBusyRefusal(source.Exception))
                    .Select(source => source.Username)
                    .ToHashSet();

                return (sources.Select(source => (source.Username, source.Filename)).ToHashSet(), busyPeers);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Could not read the failed sources of wishlist item {Id}: {Message}", itemId, ex.Message);
                return ([], []);
            }
        }

        /// <summary>How long a peer that refused a download for being too busy is passed over.</summary>
        private static readonly TimeSpan BusyPeerWindow = TimeSpan.FromMinutes(90);

        /// <summary>
        ///     True when a peer refused a download because it is too busy, not because of the file: its other copies of
        ///     the file would be refused too.
        /// </summary>
        internal static bool IsBusyRefusal(string? exception)
            => exception is not null
                && (exception.Contains("Overwhelmed", StringComparison.OrdinalIgnoreCase)
                    || exception.Contains("try again later", StringComparison.OrdinalIgnoreCase)
                    || exception.Contains("Too many files", StringComparison.OrdinalIgnoreCase)
                    || exception.Contains("Too many megabytes", StringComparison.OrdinalIgnoreCase));

        private async Task<SlskdSearch?> ExecuteWishlistSearchAsync(
            WishlistItem item,
            WishlistDbContext context,
            CancellationToken cancellationToken,
            bool cycle = false)
        {
            // A second search of an item whose search is still running would only duplicate network traffic
            // and could enqueue the same release from two peers, so it is skipped.
            if (!searchesInFlight.TryAdd(item.Id, 0))
            {
                Log.Information("Skipped wishlist search for {Id} ({SearchText}): a search for this item is already running", item.Id, item.SearchText);
                return null;
            }

            try
            {
                // The background cycle first walks down the results it already has; "search now" always searches.
                if (cycle && await TryTakeNextResultAsync(item, context, cancellationToken))
                {
                    return null;
                }

                return await SearchItemAsync(item, context, cancellationToken);
            }
            finally
            {
                searchesInFlight.TryRemove(item.Id, out _);
            }
        }

        private async Task<SlskdSearch> SearchItemAsync(
            WishlistItem item,
            WishlistDbContext context,
            CancellationToken cancellationToken)
        {
            Log.Information("Executing wishlist search: {SearchText}", item.SearchText);

            var searchId = Guid.NewGuid();
            var query = new SearchQuery(item.SoulseekSearchText);
            var scope = SearchScope.Network;

            var itemFileFilter = CreateFileFilter(item.Filter);
            var globalSoulseekFileFilter = CreateFileFilter(GlobalFilter);
            Func<Soulseek.File, bool> userFileFilter = file => itemFileFilter(file) && globalSoulseekFileFilter(file);
            var wishlistFileFilter = WishlistSearchPolicy.CreateSoulseekFileFilter(
                item.SoulseekSearchText,
                userFileFilter);
            var searchOptions = new SearchOptions(
                searchTimeout: 15000,
                responseLimit: item.MaxResults,
                filterResponses: true)
                .WithFilters(fileFilter: wishlistFileFilter);

            var search = await SearchService.StartAsync(searchId, query, scope, searchOptions, requestedProviders: null, safetySource: "wishlist", wishlistItemId: item.Id);

            // Poll for search completion (up to 20 seconds)
            var maxWait = TimeSpan.FromSeconds(20 + SmartSearchFallback.MaximumAdditionalWaitSeconds);
            var pollInterval = TimeSpan.FromSeconds(1);
            var waited = TimeSpan.Zero;
            slskd.Search.Search? searchState = null;

            while (waited < maxWait)
            {
                await Task.Delay(pollInterval, cancellationToken);
                waited += pollInterval;

                searchState = await SearchService.FindAsync(s => s.Id == searchId, includeResponses: false);

                if (searchState?.State.HasFlag(Soulseek.SearchStates.Completed) == true)
                {
                    break;
                }
            }

            // Hydrate the response payload once after polling only the lightweight state projection.
            var searchWithResponses = await SearchService.FindAsync(s => s.Id == searchId, includeResponses: true);

            var ignoredResults = await context.WishlistIgnoredResults
                .Where(rule => rule.WishlistItemId == item.Id)
                .ToListAsync(cancellationToken);
            IReadOnlySet<string> blockedUsers = UserBlockService == null
                ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                : await UserBlockService.GetBlockedUsernamesAsync(cancellationToken);

            var hitStats = CountWishlistHits(
                searchWithResponses,
                item.SoulseekSearchText,
                item.Filter,
                ignoredResults,
                blockedUsers,
                GlobalFilter,
                trackMode: item.SearchMode == "track",
                extendedMix: TrackTitleMatch.AllowsExtendedMix(item.SearchText));

            // Update wishlist item stats
            item.LastSearchedAt = DateTime.UtcNow;
            item.LastSearchId = searchId;
            item.TotalSearchCount++;
            item.LastResponseCount = searchWithResponses?.ResponseCount ?? 0;
            item.LastVisibleHitCount = hitStats.Visible;
            item.LastHiddenLockedHitCount = hitStats.HiddenLocked;
            item.LastFilteredOutHitCount = hitStats.FilteredOut;
            item.LastIgnoredResultHitCount = hitStats.Ignored;
            item.LastBlockedHitCount = hitStats.Blocked;
            item.LastMatchCount = hitStats.Visible;

            await context.SaveChangesAsync(cancellationToken);

            Log.Information(
                "Wishlist search {Id} completed with {Visible} visible hits ({Responses} responses, {HiddenLocked} locked hidden, {FilteredOut} filtered out, {Ignored} ignored, {Blocked} blocked)",
                searchId,
                item.LastVisibleHitCount,
                item.LastResponseCount,
                item.LastHiddenLockedHitCount,
                item.LastFilteredOutHitCount,
                item.LastIgnoredResultHitCount,
                item.LastBlockedHitCount);

            var autoDownloadState = await context.WishlistItems
                .AsNoTracking()
                .Where(candidate => candidate.Id == item.Id)
                .Select(candidate => new { candidate.Enabled, candidate.AutoDownload })
                .SingleAsync(cancellationToken);

            // Re-read state after the search completes so disabling an item while
            // the network search is in flight cannot enqueue stale results.
            var isTrack = item.SearchMode == "track";
            var hasResponses = searchWithResponses?.Responses?.Any() == true;
            if (!autoDownloadState.Enabled || !autoDownloadState.AutoDownload || searchWithResponses == null)
            {
                return searchWithResponses ?? search;
            }

            var queued = 0;
            if (isTrack)
            {
                // A track item stays on until a download has actually succeeded, not merely been queued: a failed
                // download must not leave it switched off with nothing in. What a slot already has and what is still
                // under way count against its limit, so a search never queues a second copy next to the first.
                var plan = await GetTrackPlanAsync(item, cancellationToken);
                if (plan.Step == TrackStep.Done)
                {
                    item.Enabled = false;
                    await context.SaveChangesAsync(cancellationToken);
                    Log.Information("Wishlist item {Id} switched off: {Count} download(s) succeeded", item.Id, plan.Downloads.Succeeded);
                    return searchWithResponses;
                }

                if (hasResponses && !plan.OriginalIn)
                {
                    queued += (await AutoDownloadBestResultsAsync(searchWithResponses, item, ignoredResults, blockedUsers, plan.Downloads.Original.Used, cancellationToken)).EnqueuedCount;
                }

                // A plain track search also takes the best "Extended Mix" from the same results, as a second slot. It
                // is never searched for on its own, and not at all once the extended mix is in.
                if (hasResponses && plan.TwoSlots && !plan.ExtendedIn)
                {
                    queued += (await AutoDownloadBestResultsAsync(searchWithResponses, item, ignoredResults, blockedUsers, plan.Downloads.Extended.Used, cancellationToken, extendedMixSlot: true)).EnqueuedCount;
                }

                if (queued == 0 && plan.ExtendedIn && !plan.OriginalIn && plan.Downloads.Pending == 0 &&
                    !searchWithResponses.State.HasFlag(SearchStates.Errored) && !searchWithResponses.State.HasFlag(SearchStates.Cancelled))
                {
                    item.Enabled = false;
                    await context.SaveChangesAsync(cancellationToken);
                    Log.Information("Wishlist item {Id} switched off: its extended mix is in and the search found no original to download", item.Id);
                    return searchWithResponses;
                }

                if (queued > 0)
                {
                    Log.Information("Wishlist item {Id} queued {Count} file(s); it stays on until a download has succeeded", item.Id, queued);
                }
            }
            else if (hasResponses)
            {
                queued = (await AutoDownloadBestResultsAsync(searchWithResponses, item, ignoredResults, blockedUsers, 0, cancellationToken)).EnqueuedCount;
                if (queued > 0)
                {
                    // Album and discography items queue one complete folder and are done.
                    item.Enabled = false;
                    Log.Information("Wishlist item {Id} disabled after queueing its {Mode} ({Count} file(s))", item.Id, item.SearchMode, queued);
                }
            }

            if (queued > 0)
            {
                item.TotalDownloadCount += queued;
                await context.SaveChangesAsync(cancellationToken);
                Log.Information("Wishlist item {Id} enqueued {Count} download(s)", item.Id, queued);
            }

            return searchWithResponses;
        }

        private async Task<WishlistDownloadResult> AutoDownloadBestResultsAsync(
            SlskdSearch search,
            WishlistItem item,
            IReadOnlyCollection<WishlistIgnoredResult> ignoredResults,
            IReadOnlySet<string> blockedUsers,
            int trackDownloadsUsed,
            CancellationToken cancellationToken,
            bool extendedMixSlot = false,
            Guid? besideFor = null)
        {
            try
            {
                var wishlistItemId = item.Id;
                var filter = item.Filter;
                var mode = item.SearchMode;
                var isDiscography = mode == "discography";

                // Album/discography items take the complete best folder: max_downloads (item and global) do not apply.
                var remainingDownloads = mode != "track"
                    ? int.MaxValue
                    : RemainingTrackDownloads(item.MaxDownloads, GlobalMaxDownloads, trackDownloadsUsed);
                if (remainingDownloads <= 0)
                {
                    return WishlistDownloadResult.Empty;
                }

                var itemResultFileFilter = CreateSearchResultFileFilter(filter);
                var globalResultFileFilter = CreateSearchResultFileFilter(GlobalFilter);
                var fileFilter = WishlistSearchPolicy.CreateResultFileFilter(
                    item.SoulseekSearchText,
                    file => itemResultFileFilter(file) && globalResultFileFilter(file) &&
                        (mode != "track" || (extendedMixSlot
                            ? TrackTitleMatch.AcceptsExtendedMix(item.SoulseekSearchText, file.Filename)
                            : TrackTitleMatch.Accepts(item.SoulseekSearchText, file.Filename))));
                var alreadyDownloaded = await GetRecentlyCompletedTrackKeysAsync(item.SoulseekSearchText, cancellationToken)
                    .ConfigureAwait(false);
                var (failedSources, busyPeers) = await GetFailedSourcesAsync(wishlistItemId, besideFor, cancellationToken).ConfigureAwait(false);

                var candidates = new List<SourceCandidate>();
                foreach (var response in search.Responses)
                {
                    if (blockedUsers.Contains(response.Username) || busyPeers.Contains(response.Username))
                    {
                        continue;
                    }

                    foreach (var file in response.Files)
                    {
                        if (!fileFilter(file) ||
                            IsIgnored(ignoredResults, response.Username, file.Filename) ||
                            failedSources.Contains((response.Username, file.Filename)) ||
                            IsAlreadyDownloadedElsewhere(alreadyDownloaded, file.Filename, file.Length))
                        {
                            continue;
                        }

                        candidates.Add(new SourceCandidate
                        {
                            Username = response.Username,
                            Filename = file.Filename,
                            Size = file.Size,
                            HasFreeUploadSlot = response.HasFreeUploadSlot,
                            QueueLength = (int)response.QueueLength,
                            UploadSpeed = response.UploadSpeed,
                            BitRate = file.BitRate,
                            SampleRate = file.SampleRate,
                            BitDepth = file.BitDepth,
                            Length = file.Length,
                        });
                    }
                }

                if (candidates.Count == 0)
                {
                    return WishlistDownloadResult.Empty;
                }

                // Group by (user, directory) so we can download a complete album at once; a discography groups by
                // (user, discography root) so every subfolder comes along.
                // Rank one representative file per group (peer-level stats are the same for all).
                Func<string, string> groupDirectory = isDiscography ? GetDiscographyRoot : GetParentDirectory;
                var filterTerms = ParseFilterTerms(filter);
                var editionExpectation = BuildEditionExpectation(item);

                // A track is one file: its lossless candidates are ranked across every peer and folder at once.
                // Album and discography folders keep the ranking they had.
                var trackRanking = mode == "track" ? TrackLosslessRanking.Create(candidates) : null;
                var groupPlans = candidates
                    .GroupBy(c => (c.Username, Dir: groupDirectory(c.Filename)))
                    .Select(group => BuildGroupPlan(group.Key, group, filterTerms, remainingDownloads, editionExpectation, keepEveryPath: isDiscography, trackRanking))
                    .ToList();
                var ranked = await RankingService.RankSourcesAsync(
                    groupPlans.Select(plan => plan.Representative),
                    cancellationToken);

                var groupPlansByKey = groupPlans.ToDictionary(plan => plan.Key);
                var rankedPlans = ranked
                    .Where(rep => groupPlansByKey.ContainsKey((rep.Username, groupDirectory(rep.Filename))))
                    .Select(rep => new
                    {
                        Plan = groupPlansByKey[(rep.Username, groupDirectory(rep.Filename))],
                        Ranked = rep,
                    })
                    .ToList();

                var editionMode = OptionsMonitor.CurrentValue.Integration.Lidarr.EditionMatchMode;
                var excludeMismatches = editionExpectation.HasValue &&
                    string.Equals(editionMode, "exclude", StringComparison.OrdinalIgnoreCase);
                var preferMatchingEdition = editionExpectation.HasValue &&
                    !string.Equals(editionMode, "off", StringComparison.OrdinalIgnoreCase);

                var bestPlan = rankedPlans
                    .Where(candidate => !excludeMismatches || !candidate.Plan.EditionMismatch)
                    .OrderBy(candidate => preferMatchingEdition && candidate.Plan.EditionMismatch ? 1 : 0)
                    .ThenByDescending(candidate => candidate.Plan.Coverage)
                    .ThenByDescending(candidate => candidate.Plan.WeakestQuality)
                    .ThenByDescending(candidate => candidate.Plan.RepresentativeQuality)
                    .ThenByDescending(candidate => candidate.Ranked.SmartScore)
                    .FirstOrDefault();
                if (bestPlan == null)
                {
                    if (excludeMismatches && rankedPlans.Count > 0)
                    {
                        Log.Information(
                            "Skipping wishlist auto-download for {WishlistItemId}: no candidate matched Lidarr's expected track count/duration/edition ({Count} candidate(s) rejected)",
                            wishlistItemId,
                            rankedPlans.Count);
                    }

                    return WishlistDownloadResult.Empty;
                }

                // A discography is many albums by design: the per-search safety limit does not apply to it.
                if (!isDiscography && bestPlan.Plan.Files.Count > MaximumAutomaticDownloadsPerSearch)
                {
                    Log.Warning(
                        "Skipping wishlist auto-download from {Username} in {Directory}: release candidate contains {Count} files, above the safety limit of {Limit}",
                        bestPlan.Plan.Key.Username,
                        bestPlan.Plan.Key.Dir,
                        bestPlan.Plan.Files.Count,
                        MaximumAutomaticDownloadsPerSearch);
                    return WishlistDownloadResult.Empty;
                }

                using var latestContext = ContextFactory.CreateDbContext();
                var latestState = await latestContext.WishlistItems
                    .AsNoTracking()
                    .Where(candidate => candidate.Id == wishlistItemId)
                    .Select(candidate => new
                    {
                        candidate.Enabled,
                        candidate.AutoDownload,
                        candidate.TotalDownloadCount,
                        candidate.MaxDownloads,
                    })
                    .SingleAsync(cancellationToken);

                if (!latestState.Enabled || !latestState.AutoDownload)
                {
                    Log.Information(
                        "Skipping wishlist auto-download for {WishlistItemId}: automatic downloads were disabled before enqueue",
                        wishlistItemId);
                    return WishlistDownloadResult.Empty;
                }

                var finalRemainingDownloads = mode != "track"
                    ? int.MaxValue
                    : RemainingTrackDownloads(latestState.MaxDownloads, GlobalMaxDownloads, trackDownloadsUsed);
                if (finalRemainingDownloads <= 0)
                {
                    return WishlistDownloadResult.Empty;
                }

                var latestBlockedUsers = UserBlockService == null
                    ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                    : await UserBlockService.GetBlockedUsernamesAsync(cancellationToken);
                if (latestBlockedUsers.Contains(bestPlan.Plan.Key.Username))
                {
                    Log.Information(
                        "Skipping wishlist auto-download for {WishlistItemId}: selected user {Username} was blocked before enqueue",
                        wishlistItemId,
                        bestPlan.Plan.Key.Username);
                    return WishlistDownloadResult.Empty;
                }

                var filesToDownload = bestPlan.Plan.Files
                    .Select(c => new slskd.Transfers.Downloads.DownloadEnqueueRequest
                    {
                        Filename = c.Filename,
                        Size = c.Size,
                        BitRate = c.BitRate,
                        SampleRate = c.SampleRate,
                        BitDepth = c.BitDepth,
                        Length = c.Length,
                        WishlistItemId = wishlistItemId,
                        DestinationDirectory = item.DestinationDirectory, // a job's target directory; null = default
                        NoAutoRetry = mode == "track", // a failed track is followed up here, with the next result
                        RequestId = besideFor, // a second source for a download that keeps waiting
                        BesideWaiting = besideFor.HasValue,
                    })
                    .Take(isDiscography ? int.MaxValue : Math.Min(finalRemainingDownloads, MaximumAutomaticDownloadsPerSearch))
                    .ToList();

                var bestDir = bestPlan.Plan.Key.Dir;

                Log.Information(
                    "Auto-downloading {Count} file(s) ({Mode} mode) from {Username} in {Directory} (coverage: {Coverage}, score: {Score:F1})",
                    filesToDownload.Count,
                    mode,
                    bestPlan.Plan.Key.Username,
                    bestDir,
                    bestPlan.Plan.Coverage,
                    bestPlan.Ranked.SmartScore);

                var (enqueued, failed) = await DownloadService.EnqueueAsync(bestPlan.Plan.Key.Username, filesToDownload, cancellationToken);
                if (failed.Count > 0)
                {
                    Log.Warning(
                        "Wishlist auto-download could not enqueue {FailedCount}/{RequestedCount} file(s) from {Username}",
                        failed.Count,
                        filesToDownload.Count,
                        bestPlan.Plan.Key.Username);
                }

                return new WishlistDownloadResult(enqueued.Count, failed.Count);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Error auto-downloading wishlist results: {Message}", ex.Message);
                return WishlistDownloadResult.Empty;
            }
        }

        internal static string GetParentDirectory(string filename)
        {
            var normalized = filename.Replace('\\', '/');
            var lastSlash = normalized.LastIndexOf('/');
            return lastSlash < 0 ? string.Empty : normalized[..lastSlash];
        }

        /// <summary>
        ///     The path up to and including the first folder whose name contains "discography"; the parent directory
        ///     when no folder does.
        /// </summary>
        internal static string GetDiscographyRoot(string filename)
        {
            var segments = GetParentDirectory(filename).Split('/');
            var index = Array.FindIndex(segments, segment => segment.Contains("discography", StringComparison.OrdinalIgnoreCase));
            return string.Join('/', index < 0 ? segments : segments[..(index + 1)]);
        }

        private static WishlistGroupPlan BuildGroupPlan(
            (string Username, string Dir) key,
            IEnumerable<SourceCandidate> candidates,
            WishlistFilterTerms filterTerms,
            int remainingDownloads,
            WishlistEditionExpectation? edition,
            bool keepEveryPath = false,
            TrackLosslessRanking? trackRanking = null)
        {
            // A discography spans folders, so tracks are told apart by full path instead of by name.
            var rankedPerTrack = candidates
                .GroupBy(candidate => keepEveryPath ? candidate.Filename : GetTrackIdentity(candidate), StringComparer.OrdinalIgnoreCase)
                .Select(group => group
                    .Select(candidate => (Candidate: candidate, Quality: trackRanking?.GetQualityKey(candidate) ?? GetQualityKey(candidate, filterTerms)))
                    .OrderByDescending(ranked => ranked.Quality)
                    .First())
                .ToList();
            var rankedFiles = rankedPerTrack
                .OrderByDescending(ranked => ranked.Quality)
                .Take(remainingDownloads)
                .ToList();
            var files = rankedFiles
                .Select(ranked => ranked.Candidate)
                .ToList();

            var qualityKeys = rankedFiles
                .Select(ranked => ranked.Quality)
                .OrderBy(keyValue => keyValue)
                .ToList();
            var weakestQuality = qualityKeys.Count == 0
                ? default
                : qualityKeys[0];
            var representativeQuality = files.Count == 0
                ? default
                : rankedFiles[0].Quality;

            var editionMismatch = false;
            if (edition.HasValue)
            {
                int? totalLengthSeconds = edition.Value.IsTrackLevel
                    ? files.FirstOrDefault()?.Length
                    : (rankedPerTrack.Count > 0 && rankedPerTrack.All(ranked => ranked.Candidate.Length.HasValue)
                        ? rankedPerTrack.Sum(ranked => ranked.Candidate.Length!.Value)
                        : (int?)null);

                editionMismatch = IsEditionMismatch(edition.Value, key.Dir, rankedPerTrack.Count, totalLengthSeconds);
            }

            return new WishlistGroupPlan(
                key,
                files,
                Math.Min(rankedPerTrack.Count, remainingDownloads),
                weakestQuality,
                representativeQuality,
                files.FirstOrDefault() ?? rankedPerTrack[0].Candidate,
                editionMismatch);
        }

        /// <summary>
        ///     The facts slskdN knows about the Lidarr release/track a Wishlist item targets,
        ///     used to reject or down-rank Soulseek candidates that don't actually match
        ///     (e.g. a "Sessions" edition with a similar name to the wanted studio album).
        /// </summary>
        internal readonly record struct WishlistEditionExpectation(
            bool IsTrackLevel,
            int? TrackCount,
            int? DurationSeconds,
            string? ReleaseDisambiguation,
            string SearchText);

        private static WishlistEditionExpectation? BuildEditionExpectation(WishlistItem item)
        {
            if (!item.LidarrTrackCount.HasValue && !item.LidarrDurationSeconds.HasValue)
            {
                return null;
            }

            return new WishlistEditionExpectation(
                IsTrackLevel: item.LidarrTrackId.HasValue,
                TrackCount: item.LidarrTrackCount,
                DurationSeconds: item.LidarrDurationSeconds,
                ReleaseDisambiguation: item.LidarrReleaseDisambiguation,
                SearchText: item.SearchText);
        }

        // Version/edition markers that make a candidate suspect unless Lidarr's own release
        // title/disambiguation (or the Wishlist search text) already carries the same term.
        private static readonly string[] EditionMismatchMarkers =
        [
            "session", "sessions", "live", "acoustic", "unplugged", "remix", "remixes",
            "karaoke", "instrumental", "instrumentals", "demo", "demos", "rehearsal",
            "interview", "radio edit", "bootleg", "commentary",
        ];

        internal static bool IsEditionMismatch(
            WishlistEditionExpectation expectation,
            string directory,
            int matchedTrackCount,
            int? totalLengthSeconds)
        {
            if (!expectation.IsTrackLevel && expectation.TrackCount.HasValue &&
                Math.Abs(matchedTrackCount - expectation.TrackCount.Value) > 1)
            {
                return true;
            }

            if (expectation.DurationSeconds.HasValue && totalLengthSeconds is > 0)
            {
                var tolerance = Math.Max(20, (int)(expectation.DurationSeconds.Value * 0.05));
                if (Math.Abs(totalLengthSeconds.Value - expectation.DurationSeconds.Value) > tolerance)
                {
                    return true;
                }
            }

            var normalizedDirectory = directory.Replace('\\', '/');
            var lastSlash = normalizedDirectory.LastIndexOf('/');
            var folderName = lastSlash < 0 ? normalizedDirectory : normalizedDirectory[(lastSlash + 1)..];

            foreach (var marker in EditionMismatchMarkers)
            {
                if (folderName.Contains(marker, StringComparison.OrdinalIgnoreCase) &&
                    !(expectation.ReleaseDisambiguation ?? string.Empty).Contains(marker, StringComparison.OrdinalIgnoreCase) &&
                    !expectation.SearchText.Contains(marker, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        internal static string GetTrackIdentity(string filename)
        {
            var normalized = filename.Replace('\\', '/');
            var lastSlash = normalized.LastIndexOf('/');
            var leaf = lastSlash < 0 ? normalized : normalized[(lastSlash + 1)..];
            var extension = Path.GetExtension(leaf);
            var stem = extension.Length > 0 ? leaf[..^extension.Length] : leaf;
            stem = Regex.Replace(stem, @"\s*\((?:\d+)\)\s*$", string.Empty);
            return stem.Trim().ToLowerInvariant();
        }

        private static string GetTrackIdentity(SourceCandidate candidate) => GetTrackIdentity(candidate.Filename);

        /// <summary>
        ///     Normalizes a remote filename (or a plain track title) into a title-only comparison
        ///     key: strips directory, extension, leading track/disc numbering, and punctuation.
        ///     Unlike <see cref="GetTrackIdentity(string)"/>, this is meant to recognize the same
        ///     song across different peers/directories, not just within one search's results.
        /// </summary>
        internal static string GetNormalizedTrackKey(string filename)
        {
            var normalized = filename.Replace('\\', '/');
            var lastSlash = normalized.LastIndexOf('/');
            var leaf = lastSlash < 0 ? normalized : normalized[(lastSlash + 1)..];
            var extension = Path.GetExtension(leaf);
            var stem = extension.Length > 0 ? leaf[..^extension.Length] : leaf;

            stem = Regex.Replace(stem, @"^\s*(?:disc\s*\d+[\s.\-_]*)?[A-Za-z]?\d{1,3}[\s.\-_)]+", string.Empty, RegexOptions.IgnoreCase);
            stem = Regex.Replace(stem, @"[^\p{L}\p{N}]+", " ");
            return stem.Trim().ToLowerInvariant();
        }

        internal readonly record struct CompletedTrackKey(string Key, int? LengthSeconds);

        /// <summary>
        ///     Looks up recently completed downloads (any peer, any Wishlist item) whose filename
        ///     or parsed title shares a significant token with the search text, as a cheap
        ///     backstop against re-downloading the same song into a different folder. Bounded by
        ///     an unindexed <c>Contains</c> prefilter; acceptable at the existing background
        ///     cadence, but worth a dedicated index if it proves slow on very large histories.
        /// </summary>
        private async Task<List<CompletedTrackKey>> GetRecentlyCompletedTrackKeysAsync(
            string searchText,
            CancellationToken cancellationToken)
        {
            var token = searchText
                .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .FirstOrDefault(part => part.Length >= 3);

            if (string.IsNullOrWhiteSpace(token))
            {
                return [];
            }

            // Defensive: this is a best-effort backstop, not a gate. Any failure here (including
            // an unconfigured Transfers context in tests) should skip the check, not block the
            // Wishlist auto-download it's guarding.
            try
            {
                await using var context = TransfersContextFactory.CreateDbContext();

                var rows = await context.Transfers
                    .Where(t => t.Direction == TransferDirection.Download)
                    .Where(t => t.State.HasFlag(TransferStates.Completed) && t.State.HasFlag(TransferStates.Succeeded))
                    .Where(t => EF.Functions.Like(t.Filename, $"%{token}%") || (t.Artist != null && EF.Functions.Like(t.Artist, $"%{token}%")))
                    .Select(t => new { t.Filename, t.Title, t.Length })
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);

                return rows
                    .Select(row => new CompletedTrackKey(
                        !string.IsNullOrWhiteSpace(row.Title) ? NormalizeTitleKey(row.Title!) : GetNormalizedTrackKey(row.Filename),
                        row.Length))
                    .Where(key => !string.IsNullOrWhiteSpace(key.Key))
                    .ToList();
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Could not look up recently completed downloads for duplicate check: {Message}", ex.Message);
                return [];
            }
        }

        private static string NormalizeTitleKey(string title)
        {
            var normalized = Regex.Replace(title, @"[^\p{L}\p{N}]+", " ");
            return normalized.Trim().ToLowerInvariant();
        }

        /// <summary>
        ///     True when a candidate file's normalized title matches something already downloaded
        ///     elsewhere and, if both durations are known, they're within a few seconds of each
        ///     other. Guards only the automatic Wishlist download path; manual downloads from the
        ///     Search tab are never silently skipped.
        /// </summary>
        internal static bool IsAlreadyDownloadedElsewhere(
            IReadOnlyCollection<CompletedTrackKey> alreadyDownloaded,
            string filename,
            int? lengthSeconds)
        {
            if (alreadyDownloaded.Count == 0)
            {
                return false;
            }

            var key = GetNormalizedTrackKey(filename);
            if (string.IsNullOrWhiteSpace(key))
            {
                return false;
            }

            foreach (var entry in alreadyDownloaded)
            {
                if (!string.Equals(entry.Key, key, StringComparison.Ordinal))
                {
                    continue;
                }

                if (entry.LengthSeconds.HasValue && lengthSeconds.HasValue &&
                    Math.Abs(entry.LengthSeconds.Value - lengthSeconds.Value) > 5)
                {
                    continue;
                }

                return true;
            }

            return false;
        }

        private static (int Class, double EffectiveBitrate, int CodecPreference, int SampleRate, int BitDepth, int HasBitrate, long Size) GetQualityKey(
            SourceCandidate candidate,
            WishlistFilterTerms filterTerms)
        {
            var matchingHints = GetMatchingFormatHints(candidate, filterTerms).ToList();
            if (matchingHints.Count == 0)
            {
                matchingHints.Add(Path.GetExtension(candidate.Filename).TrimStart('.'));
            }

            return matchingHints
                .Select(format => GetQualityKey(candidate, format))
                .OrderByDescending(key => key)
                .First();
        }

        private static IEnumerable<string> GetMatchingFormatHints(
            SourceCandidate candidate,
            WishlistFilterTerms filterTerms)
        {
            var normalizedFilename = candidate.Filename.Replace('\\', '/').ToLowerInvariant();
            var extension = Path.GetExtension(normalizedFilename).TrimStart('.');

            foreach (var clause in filterTerms.Clauses)
            {
                var bitrateMatches = !clause.MinimumBitrate.HasValue ||
                    (candidate.BitRate.HasValue && candidate.BitRate.Value >= clause.MinimumBitrate.Value);
                if (!MatchesFilenameClause(normalizedFilename, extension, clause) || !bitrateMatches)
                {
                    continue;
                }

                var formatHints = clause.Include
                    .Where(IsAudioFormatTerm)
                    .Where(format => extension.Equals(format.TrimStart('.'), StringComparison.Ordinal))
                    .ToList();
                if (formatHints.Count == 0)
                {
                    yield return extension;
                    continue;
                }

                foreach (var formatHint in formatHints)
                {
                    yield return formatHint.TrimStart('.');
                }
            }
        }

        private static bool IsAudioFormatTerm(string term)
            => term.TrimStart('.') is "flac" or "alac" or "wav" or "ape" or "aiff" or "aif" or
                "mp3" or "aac" or "m4a" or "ogg" or "oga" or "opus";

        private static (int Class, double EffectiveBitrate, int CodecPreference, int SampleRate, int BitDepth, int HasBitrate, long Size) GetQualityKey(
            SourceCandidate candidate,
            string format)
        {
            var normalizedFormat = format.TrimStart('.').ToLowerInvariant();
            var bitrate = candidate.BitRate.GetValueOrDefault();
            var hasBitrate = candidate.BitRate.HasValue && bitrate > 0;

            if (normalizedFormat is "flac" or "alac" or "wav" or "ape" or "aiff" or "aif")
            {
                var losslessPreference = normalizedFormat switch
                {
                    "flac" => 6,
                    "alac" => 5,
                    "wav" => 4,
                    "ape" => 3,
                    _ => 2,
                };
                return (
                    2,
                    0,
                    losslessPreference,
                    candidate.SampleRate.GetValueOrDefault(),
                    candidate.BitDepth.GetValueOrDefault(),
                    hasBitrate ? 1 : 0,
                    candidate.Size);
            }

            var efficiency = normalizedFormat switch
            {
                "opus" => 2.0,
                "aac" or "m4a" => 1.25,
                "ogg" or "oga" => 1.1,
                _ => 1.0,
            };
            var codecPreference = normalizedFormat switch
            {
                "opus" => 4,
                "aac" or "m4a" => 3,
                "ogg" or "oga" => 2,
                "mp3" => 1,
                _ => 0,
            };
            return (
                hasBitrate ? 1 : 0,
                bitrate * efficiency,
                codecPreference,
                candidate.SampleRate.GetValueOrDefault(),
                candidate.BitDepth.GetValueOrDefault(),
                hasBitrate ? 1 : 0,
                candidate.Size);
        }

        private static WishlistHitStats CountWishlistHits(
            SlskdSearch? search,
            string searchText,
            string filter,
            IReadOnlyCollection<WishlistIgnoredResult> ignoredResults,
            IReadOnlySet<string> blockedUsers,
            string globalFilter = "",
            bool trackMode = false,
            bool extendedMix = false)
        {
            if (search?.Responses == null)
            {
                return new WishlistHitStats(0, 0, 0, 0, 0);
            }

            // a track item counts only the hits it may download: with only remixes on offer it has found nothing
            var itemFileFilter = CreateSearchResultFileFilter(filter);
            var globalFileFilter = CreateSearchResultFileFilter(globalFilter);
            var fileFilter = WishlistSearchPolicy.CreateResultFileFilter(
                searchText,
                file => itemFileFilter(file) && globalFileFilter(file) &&
                    (!trackMode || TrackTitleMatch.Accepts(searchText, file.Filename) ||
                        (extendedMix && TrackTitleMatch.AcceptsExtendedMix(searchText, file.Filename))));
            var visible = 0;
            var hiddenLocked = 0;
            var filteredOut = 0;
            var ignored = 0;
            var blocked = 0;

            foreach (var response in search.Responses)
            {
                foreach (var file in response.Files)
                {
                    if (!fileFilter(file))
                    {
                        filteredOut++;
                    }
                    else if (blockedUsers.Contains(response.Username))
                    {
                        blocked++;
                    }
                    else if (IsIgnored(ignoredResults, response.Username, file.Filename))
                    {
                        ignored++;
                    }
                    else
                    {
                        visible++;
                    }
                }

                foreach (var file in response.LockedFiles)
                {
                    if (!fileFilter(file))
                    {
                        filteredOut++;
                    }
                    else if (blockedUsers.Contains(response.Username))
                    {
                        blocked++;
                    }
                    else if (IsIgnored(ignoredResults, response.Username, file.Filename))
                    {
                        ignored++;
                    }
                    else
                    {
                        hiddenLocked++;
                    }
                }
            }

            return new WishlistHitStats(visible, hiddenLocked, filteredOut, ignored, blocked);
        }

        internal static bool IsIgnored(
            IReadOnlyCollection<WishlistIgnoredResult> ignoredResults,
            string username,
            string filename)
        {
            var directory = GetParentDirectory(filename);
            return ignoredResults.Any(rule =>
                rule.Username.Equals(username, StringComparison.OrdinalIgnoreCase) &&
                rule.Directory.Equals(directory, StringComparison.OrdinalIgnoreCase));
        }

        internal static string NormalizeDirectory(string directory) =>
            directory.Replace('\\', '/').Trim().TrimEnd('/');

        /// <summary>
        ///     Creates a file filter function from a wishlist filter string. Positive terms match either a file extension
        ///     or any filename/path substring; terms prefixed with '-' exclude filename/path substrings. Metadata
        ///     directives such as minbr:320 are evaluated against the file attributes.
        /// </summary>
        internal static Func<Soulseek.File, bool> CreateFileFilter(string filter)
        {
            var terms = ParseFilterTerms(filter);
            if (IsUnfiltered(terms))
            {
                return _ => true;
            }

            return file => MatchesFileFilter(file.Filename, file.BitRate, terms);
        }

        internal static Func<slskd.Search.File, bool> CreateSearchResultFileFilter(string filter)
        {
            var terms = ParseFilterTerms(filter);
            if (IsUnfiltered(terms))
            {
                return _ => true;
            }

            return file => MatchesFileFilter(file.Filename, file.BitRate, terms);
        }

        internal static Func<string, bool> CreateSearchFileFilter(string filter)
        {
            var terms = ParseFilterTerms(filter);
            if (IsUnfiltered(terms))
            {
                return _ => true;
            }

            return filename => MatchesFileFilter(filename, null, terms);
        }

        private static WishlistFilterTerms ParseFilterTerms(string filter)
        {
            var clauses = new List<WishlistFilterClause>();
            var exclude = new HashSet<string>(StringComparer.Ordinal);
            var include = new HashSet<string>(StringComparer.Ordinal);
            int? minimumBitrate = null;

            foreach (Match match in Regex.Matches(filter, "-?\"[^\"]+\"|\\S+"))
            {
                var rawTerm = match.Value;
                if (rawTerm.Equals("OR", StringComparison.OrdinalIgnoreCase))
                {
                    AddClause();
                    continue;
                }

                if (TryParseMinimumBitrate(rawTerm, out var parsedBitrate))
                {
                    minimumBitrate = Math.Max(minimumBitrate ?? 0, parsedBitrate);
                    continue;
                }

                var isExclude = rawTerm.StartsWith("-", StringComparison.Ordinal);
                var term = (isExclude ? rawTerm[1..] : rawTerm)
                    .Trim()
                    .Trim('"')
                    .ToLowerInvariant();

                if (string.IsNullOrWhiteSpace(term))
                {
                    continue;
                }

                // A leading dot (".flac") is kept: it means "match the extension only" (see MatchesFilenameClause).
                (isExclude ? exclude : include).Add(term);
            }

            AddClause();
            if (clauses.Count == 0)
            {
                clauses.Add(new WishlistFilterClause(new HashSet<string>(StringComparer.Ordinal), null));
            }

            return new WishlistFilterTerms(clauses, exclude);

            void AddClause()
            {
                if (include.Count > 0 || minimumBitrate.HasValue)
                {
                    clauses.Add(new WishlistFilterClause(include, minimumBitrate));
                }

                include = new HashSet<string>(StringComparer.Ordinal);
                minimumBitrate = null;
            }
        }

        private static bool MatchesFileFilter(string filename, int? bitrate, WishlistFilterTerms terms)
        {
            var normalizedFilename = filename.Replace('\\', '/').ToLowerInvariant();
            var extension = Path.GetExtension(normalizedFilename).TrimStart('.');

            if (terms.Exclude.Any(term => normalizedFilename.Contains(term, StringComparison.Ordinal)))
            {
                return false;
            }

            return terms.Clauses.Any(clause =>
                MatchesFilenameClause(normalizedFilename, extension, clause) &&
                (!clause.MinimumBitrate.HasValue ||
                    (bitrate.HasValue && bitrate.Value >= clause.MinimumBitrate.Value)));
        }

        private static bool MatchesFilenameClause(
            string normalizedFilename,
            string extension,
            WishlistFilterClause clause)
        {
            // ".flac" matches the extension only; a bare "flac" also matches anywhere in the path (legacy),
            // which lets "cover.jpg" in an "[FLAC]" folder through.
            return clause.Include.Count == 0 || clause.Include.Any(term =>
                term.StartsWith('.')
                    ? extension.Equals(term[1..], StringComparison.Ordinal)
                    : extension.Equals(term, StringComparison.Ordinal)
                        || normalizedFilename.Contains(term, StringComparison.Ordinal));
        }

        private static bool TryParseMinimumBitrate(string term, out int bitrate)
        {
            bitrate = 0;
            var match = Regex.Match(
                term,
                @"^(?:minbr|minbitrate):(?<value>\d+)$",
                RegexOptions.IgnoreCase);
            return match.Success &&
                int.TryParse(match.Groups["value"].Value, out bitrate) &&
                bitrate > 0;
        }

        private static bool IsUnfiltered(WishlistFilterTerms terms)
            => terms.Exclude.Count == 0 &&
                terms.Clauses.Count == 1 &&
                terms.Clauses[0].Include.Count == 0 &&
                !terms.Clauses[0].MinimumBitrate.HasValue;

        private readonly record struct WishlistFilterClause(
            HashSet<string> Include,
            int? MinimumBitrate);

        private readonly record struct WishlistFilterTerms(
            List<WishlistFilterClause> Clauses,
            HashSet<string> Exclude);

        private readonly record struct WishlistHitStats(int Visible, int HiddenLocked, int FilteredOut, int Ignored, int Blocked);

        private readonly record struct WishlistGroupPlan(
            (string Username, string Dir) Key,
            IReadOnlyList<SourceCandidate> Files,
            int Coverage,
            (int Class, double EffectiveBitrate, int CodecPreference, int SampleRate, int BitDepth, int HasBitrate, long Size) WeakestQuality,
            (int Class, double EffectiveBitrate, int CodecPreference, int SampleRate, int BitDepth, int HasBitrate, long Size) RepresentativeQuality,
            SourceCandidate Representative,
            bool EditionMismatch);

        private bool IsClientSearchReady()
        {
            return Client.State.HasFlag(SoulseekClientStates.Connected)
                && Client.State.HasFlag(SoulseekClientStates.LoggedIn);
        }

        private static bool IsExpectedSearchDeferral(Exception exception)
        {
            return IsSearchRateLimitExceeded(exception) || IsSearchUnavailableDuringLogin(exception);
        }

        private static bool IsSearchRateLimitExceeded(Exception exception)
        {
            return exception.Message.Contains("Search rate limit exceeded", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsSearchUnavailableDuringLogin(Exception exception)
        {
            return exception.Message.Contains("must be connected and logged in", StringComparison.OrdinalIgnoreCase)
                && exception.Message.Contains("LoggingIn", StringComparison.OrdinalIgnoreCase);
        }

        private readonly record struct WishlistDownloadResult(int EnqueuedCount, int FailedCount)
        {
            public static WishlistDownloadResult Empty { get; } = new(0, 0);
        }

    }
}
