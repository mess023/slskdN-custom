// <copyright file="WishlistDigestService.cs" company="slskdN Team">
//     Copyright (c) slskdN Team. All rights reserved.
// </copyright>
namespace slskd.Wishlist;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Serilog;
using slskd.Common.IO;
using slskd.Common.Security;
using slskd.Transfers;
using slskd.Transfers.Downloads;
using Soulseek;

/// <summary>
///     Sends an hourly Home Assistant digest of the wishlist items that completed since the previous digest.
/// </summary>
public sealed class WishlistDigestService : BackgroundService
{
    internal const int MaxEntries = 10;
    internal const int MaxNameLength = 80;

    // ponytail: fixed budget below the 4 KB push payload limit of Firebase (used when the phone is away from the LAN);
    // title and JSON overhead fit in the remaining kilobyte. Make it an option if other push routes need a smaller one.
    internal const int MaxHtmlBytes = 3000;

    private static readonly JsonSerializerOptions StateJson = new(JsonSerializerDefaults.Web);
    private static readonly Regex TemplateTagStart = new(@"\{(?=[{%#])", RegexOptions.Compiled);

    public WishlistDigestService(
        IDbContextFactory<WishlistDbContext> wishlistContextFactory,
        IDbContextFactory<TransfersDbContext> transfersContextFactory,
        IHttpClientFactory httpClientFactory,
        IOptionsMonitor<slskd.Options> optionsMonitor,
        string statePath,
        TimeZoneInfo? timeZone = null)
    {
        WishlistContextFactory = wishlistContextFactory;
        TransfersContextFactory = transfersContextFactory;
        HttpClientFactory = httpClientFactory;
        OptionsMonitor = optionsMonitor;
        StatePath = statePath;
        TimeZone = timeZone ?? TimeZoneInfo.Local;
    }

    private IDbContextFactory<WishlistDbContext> WishlistContextFactory { get; }
    private IDbContextFactory<TransfersDbContext> TransfersContextFactory { get; }
    private IHttpClientFactory HttpClientFactory { get; }
    private IOptionsMonitor<slskd.Options> OptionsMonitor { get; }
    private string StatePath { get; }
    private TimeZoneInfo TimeZone { get; }
    private ILogger Log { get; } = Serilog.Log.ForContext<WishlistDigestService>();

    /// <summary>
    ///     Builds a digest of the most recently completed wishlist items and sends it to the configured webhook now,
    ///     whether or not the digest is enabled. Never touches the saved digest state.
    /// </summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>Whether a URL is configured, whether Home Assistant accepted the message, and the number of items.</returns>
    public async Task<WishlistDigestSendResult> SendTestAsync(CancellationToken cancellationToken = default)
    {
        var url = OptionsMonitor.CurrentValue.Integration.HomeAssistant.WebhookUrl;
        if (string.IsNullOrWhiteSpace(url))
        {
            return new WishlistDigestSendResult(Configured: false, Sent: false, Items: 0);
        }

        IReadOnlyList<Guid>? storedCompletedItemIds = null;
        try
        {
            storedCompletedItemIds = ReadState()?.CompletedItemIds;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The test message still goes out; its completed count then only covers what the database still holds.
            Log.Warning("Could not read the wishlist digest state for the test notification ({Reason})", ex.GetType().Name);
        }

        var (digest, _) = await BuildDigestAsync(DigestKind.Test, sinceUtc: null, endUtc: null, storedCompletedItemIds, cancellationToken).ConfigureAwait(false);
        var sent = await PostAsync(url, digest, cancellationToken).ConfigureAwait(false);
        return new WishlistDigestSendResult(Configured: true, Sent: sent, Items: digest.Entries.Count);
    }

    internal static string Title(Digest digest) => digest.Kind == DigestKind.Test
        ? "slskdN: test notification"
        : $"slskdN: {digest.Entries.Count} wishlist {(digest.Entries.Count == 1 ? "item" : "items")} completed";

    internal static string RenderHtml(Digest digest, TimeZoneInfo zone) => Render(digest, zone, html: true, CountShownEntries(digest, zone));

    internal static string RenderText(Digest digest, TimeZoneInfo zone) => Render(digest, zone, html: false, CountShownEntries(digest, zone));

    internal static string ShortenText(string text) =>
        text.Length <= MaxNameLength ? text : Cut(text, MaxNameLength - 1) + "…";

    internal static string ShortenFileName(string name)
    {
        if (name.Length <= MaxNameLength)
        {
            return name;
        }

        var extension = Path.GetExtension(name);
        if (extension.Length > 11)
        {
            extension = string.Empty;
        }

        return Cut(name, MaxNameLength - extension.Length - 1) + "…" + extension;
    }

    /// <summary>
    ///     The number of entries listed: at most <see cref="MaxEntries"/>, fewer when the HTML would pass
    ///     <see cref="MaxHtmlBytes"/>. At least one entry is always listed.
    /// </summary>
    internal static int CountShownEntries(Digest digest, TimeZoneInfo zone)
    {
        // ponytail: renders up to ten times to find the fit; cheap at ten entries, measure per block if MaxEntries grows.
        var shown = Math.Min(MaxEntries, digest.Entries.Count);
        while (shown > 1 && Encoding.UTF8.GetByteCount(Render(digest, zone, html: true, shown)) > MaxHtmlBytes)
        {
            shown--;
        }

        return shown;
    }

    private static string Cut(string text, int length) =>
        text[..(char.IsHighSurrogate(text[length - 1]) ? length - 1 : length)];

    /// <summary>
    ///     One hourly run: sends a digest when wishlist items completed since the last sent digest.
    /// </summary>
    internal async Task RunOnceAsync(DateTime nowUtc, CancellationToken cancellationToken)
    {
        var options = OptionsMonitor.CurrentValue.Integration.HomeAssistant;
        if (!options.Enabled || string.IsNullOrWhiteSpace(options.WebhookUrl))
        {
            return;
        }

        nowUtc = DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc);
        DigestState? state;
        try
        {
            state = ReadState();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Keep the cursor and the completed ids: try again next hour instead of replacing the file.
            Log.Warning("Could not read the wishlist digest state ({Reason}); skipping this run", ex.GetType().Name);
            return;
        }

        if (state == null)
        {
            // Switched on at runtime, or the file was invalid: watch from now, so history is never resent.
            await InitializeStateAsync(nowUtc, cancellationToken).ConfigureAwait(false);
            return;
        }

        // ponytail: the cursor only moves when a digest is sent, so a request committed just after a run with an
        // earlier CompletedAt is still picked up next hour; one committed in the same instant as a send can be missed.
        var kind = state.LastSentAt == null ? DigestKind.First : DigestKind.Regular;
        var since = state.LastSentAt ?? state.WatchingSince;
        var (digest, completedIds) = await BuildDigestAsync(kind, since, nowUtc, state.CompletedItemIds, cancellationToken).ConfigureAwait(false);
        if (digest.Entries.Count == 0)
        {
            return;
        }

        if (!await PostAsync(options.WebhookUrl, digest, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        // ponytail: at-least-once; a crash between Home Assistant's answer and this write repeats one digest.
        WriteState(state with { LastSentAt = nowUtc, CompletedItemIds = completedIds });
        Log.Information("Sent the wishlist digest for {Count} completed wishlist item(s) to Home Assistant", digest.Entries.Count);
    }

    /// <summary>
    ///     Startup step: when the digest is enabled through yaml or env and no state exists yet, watch from now, so a
    ///     restart leaves no gap. An existing state file is left as it is.
    /// </summary>
    internal async Task InitializeIfEnabledAsync(DateTime nowUtc, CancellationToken cancellationToken)
    {
        var options = OptionsMonitor.CurrentValue.Integration.HomeAssistant;
        if (options.Enabled && !string.IsNullOrWhiteSpace(options.WebhookUrl) && ReadState() == null)
        {
            await InitializeStateAsync(nowUtc, cancellationToken).ConfigureAwait(false);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            try
            {
                await InitializeIfEnabledAsync(DateTime.UtcNow, stoppingToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log.Warning(ex, "Failed to initialize the wishlist digest state: {Message}", ex.Message);
            }

            while (!stoppingToken.IsCancellationRequested)
            {
                var now = DateTime.UtcNow;

                // ponytail: ticks at the top of each UTC hour; zones with a :30 offset get :30 ticks locally.
                var next = new DateTime(now.Year, now.Month, now.Day, now.Hour, 0, 0, DateTimeKind.Utc).AddHours(1);
                await Task.Delay(next - now, stoppingToken).ConfigureAwait(false);

                try
                {
                    await RunOnceAsync(DateTime.UtcNow, stoppingToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Log.Warning(ex, "Wishlist digest run failed: {Message}", ex.Message);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // shutting down
        }
    }

    private static string Render(Digest digest, TimeZoneInfo zone, bool html, int shown)
    {
        // Home Assistant renders a notify message as a template once more, so search texts and file names must not
        // be able to open a template tag: in HTML every brace becomes an entity, in plain text a zero-width space
        // separates a brace from the next "{", "%" or "#".
        string Encode(string text) => html
            ? WebUtility.HtmlEncode(text).Replace("{", "&#123;", StringComparison.Ordinal)
            : TemplateTagStart.Replace(text, "{\u200B");
        var lineBreak = html ? "<br>" : "\n";
        var indent = html ? "&#160;&#160;" : "  ";

        var builder = new StringBuilder(Encode(Intro(digest, zone)));
        foreach (var entry in digest.Entries.Take(shown))
        {
            var searchText = Encode(ShortenText(entry.SearchText));
            builder.Append(lineBreak).Append(lineBreak).Append(html ? $"<b>{searchText}</b>" : searchText);
            builder.Append(lineBreak).Append(indent).Append(Encode($"Added: {FormatTime(entry.AddedAtUtc, zone)} · Tries: {entry.Tries}"));

            if (entry.Folder != null)
            {
                var files = entry.FileCount == 1 ? "1 file" : $"{entry.FileCount} files";
                builder.Append(lineBreak).Append(indent).Append(Encode($"Folder: {ShortenText(entry.Folder)} ({files})"));
            }
            else
            {
                foreach (var file in entry.Files)
                {
                    builder.Append(lineBreak).Append(indent).Append(Encode($"File: {ShortenFileName(file)}"));
                }
            }
        }

        var more = digest.Entries.Count - shown;
        if (more > 0)
        {
            builder.Append(lineBreak).Append(lineBreak).Append(CultureInfo.InvariantCulture, $"+{more} more");
        }

        var counts = digest.Counts;
        return builder
            .Append(lineBreak).Append(lineBreak)
            .Append(CultureInfo.InvariantCulture, $"Wishlist items completed: {counts.Completed}").Append(lineBreak)
            .Append(CultureInfo.InvariantCulture, $"Wishlist items remaining: {counts.Remaining}").Append(lineBreak)
            .Append(html ? "<small>" : string.Empty)
            .Append(indent).Append(CultureInfo.InvariantCulture, $"Without search results: {counts.WithoutResults}").Append(lineBreak)
            .Append(indent).Append(CultureInfo.InvariantCulture, $"With results: {counts.WithResults}")
            .Append(html ? "</small>" : string.Empty)
            .ToString();
    }

    private static string Intro(Digest digest, TimeZoneInfo zone) => digest.Kind switch
    {
        DigestKind.Test when digest.Entries.Count == 0 => "Test notification from slskdN. No wishlist items have completed yet.",
        DigestKind.Test => "Test notification from slskdN. The most recently completed wishlist items:",
        DigestKind.First => $"Great news! The following wishlist items have completed successfully since notifications were switched on at {FormatTime(digest.SinceUtc, zone)}.",
        _ => $"Great news! The following wishlist items have completed successfully since the last update at {FormatTime(digest.SinceUtc, zone)}.",
    };

    private static string FormatTime(DateTime? utc, TimeZoneInfo zone) => utc == null
        ? string.Empty
        : TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc.Value, DateTimeKind.Utc), zone).ToString("dd-MM-yyyy HH:mm", CultureInfo.InvariantCulture);

    private static string? LastSegment(string path)
    {
        var segment = path[(path.LastIndexOf('/') + 1)..];
        return segment.Length > 0 ? segment : null;
    }

    private async Task<(Digest Digest, List<Guid> CompletedItemIds)> BuildDigestAsync(
        DigestKind kind,
        DateTime? sinceUtc,
        DateTime? endUtc,
        IEnumerable<Guid>? storedCompletedItemIds,
        CancellationToken cancellationToken)
    {
        List<ItemInfo> items;
        using (var wishlist = WishlistContextFactory.CreateDbContext())
        {
            // ponytail: one light projection of every item in memory (about 2k rows); page it if wishlists reach 100k.
            items = await wishlist.WishlistItems
                .AsNoTracking()
                .Select(i => new ItemInfo(i.Id, i.SearchText, i.CreatedAt, i.TotalSearchCount, i.Enabled, i.LastMatchCount, i.TotalDownloadCount))
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
        }

        var itemsById = items.ToDictionary(i => i.Id);

        using var transfers = TransfersContextFactory.CreateDbContext();
        var completed = transfers.DownloadRequests
            .AsNoTracking()
            .Where(r => r.WishlistItemId != null && r.State == DownloadRequestState.Completed);

        var history = await completed
            .Select(r => new { ItemId = r.WishlistItemId!.Value, r.CompletedAt })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        // Completed requests are pruned some days after the user clears them, so the ids seen before are kept as well.
        var completedIds = history.Select(h => h.ItemId).Concat(storedCompletedItemIds ?? []).ToHashSet();

        IQueryable<DownloadRequest> selected;
        if (kind == DigestKind.Test)
        {
            var recentIds = history
                .Where(h => itemsById.ContainsKey(h.ItemId))
                .GroupBy(h => h.ItemId)
                .OrderByDescending(g => g.Max(h => h.CompletedAt))
                .Take(MaxEntries)
                .Select(g => (Guid?)g.Key)
                .ToList();
            selected = completed.Where(r => recentIds.Contains(r.WishlistItemId));
        }
        else
        {
            selected = completed.Where(r => r.CompletedAt > sinceUtc && r.CompletedAt <= endUtc);
        }

        var rows = await selected
            .Select(r => new
            {
                ItemId = r.WishlistItemId!.Value,
                CompletedAt = r.CompletedAt!.Value,
                r.Name,
                r.OriginalFilename,
                LocalFilename = transfers.Transfers
                    .Where(t => t.RequestId == r.Id
                        && t.Direction == TransferDirection.Download
                        && (t.State & TransferStates.Succeeded) == TransferStates.Succeeded)
                    .OrderByDescending(t => t.EndedAt)
                    .Select(t => t.LocalFilename)
                    .FirstOrDefault(),
            })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var entries = rows
            .Where(r => itemsById.ContainsKey(r.ItemId))
            .GroupBy(r => r.ItemId)
            .Select(group =>
            {
                var item = itemsById[group.Key];
                var ordered = group.OrderBy(r => r.CompletedAt).ToList();
                var mode = WishlistItem.ParseSearchText(item.SearchText).Mode;
                var folder = mode switch
                {
                    "album" => LastSegment(WishlistService.GetParentDirectory(ordered[0].OriginalFilename)),
                    "discography" => LastSegment(WishlistService.GetDiscographyRoot(ordered[0].OriginalFilename)),
                    _ => null,
                };
                var files = ordered
                    .Select(r => string.IsNullOrEmpty(r.LocalFilename) ? r.Name : Path.GetFileName(r.LocalFilename))
                    .ToList();

                return new DigestEntry(item.SearchText, item.CreatedAt, item.TotalSearchCount, files, folder, ordered.Count, ordered[^1].CompletedAt);
            })
            .OrderByDescending(e => e.LastCompletedAtUtc)
            .ToList();

        var remaining = items.Where(i => i.Enabled && !completedIds.Contains(i.Id)).ToList();
        var withoutResults = remaining.Count(i => i.LastMatchCount == 0 && i.TotalDownloadCount == 0);
        var counts = new DigestCounts(
            Completed: items.Count(i => completedIds.Contains(i.Id)),
            Remaining: remaining.Count,
            WithoutResults: withoutResults,
            WithResults: remaining.Count - withoutResults);

        return (new Digest(kind, sinceUtc, entries, counts), completedIds.ToList());
    }

    private async Task<bool> PostAsync(string url, Digest digest, CancellationToken cancellationToken)
    {
        var payload = new
        {
            title = Title(digest),
            message_html = RenderHtml(digest, TimeZone),
            message_text = RenderText(digest, TimeZone),
            test = digest.Kind == DigestKind.Test,
        };

        try
        {
            var client = HttpClientFactory.CreateClient(OutboundUriGuard.LocalNoRedirectHttpClientName);
            client.Timeout = TimeSpan.FromSeconds(10);
            using var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
            using var response = await client.PostAsync(url, content, cancellationToken).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                return true;
            }

            Log.Warning("Home Assistant did not accept the wishlist digest: {Reason}", $"HTTP {(int)response.StatusCode}");
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested
            && ex is HttpRequestException or TaskCanceledException or InvalidOperationException or UriFormatException)
        {
            // Never log the URL: the webhook id works as a password.
            var reason = ex is HttpRequestException http ? http.HttpRequestError.ToString() : ex.GetType().Name;
            Log.Warning("Home Assistant did not accept the wishlist digest: {Reason}", reason);
        }

        return false;
    }

    private async Task InitializeStateAsync(DateTime nowUtc, CancellationToken cancellationToken)
    {
        using var transfers = TransfersContextFactory.CreateDbContext();
        var completedIds = await transfers.DownloadRequests
            .AsNoTracking()
            .Where(r => r.WishlistItemId != null && r.State == DownloadRequestState.Completed)
            .Select(r => r.WishlistItemId!.Value)
            .Distinct()
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        WriteState(new DigestState(DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc), LastSentAt: null, completedIds));
    }

    /// <summary>
    ///     Reads the saved state; null when the file is missing or its content is invalid. An IO or access error is
    ///     thrown, so the caller can skip the run instead of replacing a state it merely could not read.
    /// </summary>
    private DigestState? ReadState()
    {
        if (!System.IO.File.Exists(StatePath))
        {
            return null;
        }

        var reason = "empty or incomplete";
        try
        {
            var state = JsonSerializer.Deserialize<DigestState>(System.IO.File.ReadAllText(StatePath), StateJson);
            if (state != null && state.WatchingSince != default)
            {
                return state;
            }
        }
        catch (JsonException)
        {
            reason = "not valid JSON";
        }

        Log.Warning("The wishlist digest state file is invalid ({Reason})", reason);
        return null;
    }

    private void WriteState(DigestState state)
    {
        AtomicFileWriter.WriteAllText(StatePath, JsonSerializer.Serialize(state, StateJson));
    }

    private sealed record ItemInfo(Guid Id, string SearchText, DateTime CreatedAt, int TotalSearchCount, bool Enabled, int LastMatchCount, int TotalDownloadCount);

    // ponytail: CompletedItemIds grows with every item that ever completed (16 bytes each); fine for tens of thousands.
    private sealed record DigestState(DateTime WatchingSince, DateTime? LastSentAt, IReadOnlyList<Guid>? CompletedItemIds);
}

/// <summary>
///     The outcome of a test digest.
/// </summary>
/// <param name="Configured">Whether a webhook URL is configured.</param>
/// <param name="Sent">Whether Home Assistant accepted the message.</param>
/// <param name="Items">The number of wishlist items in the message.</param>
public sealed record WishlistDigestSendResult(bool Configured, bool Sent, int Items);

internal enum DigestKind
{
    Regular,
    First,
    Test,
}

internal sealed record DigestEntry(
    string SearchText,
    DateTime AddedAtUtc,
    int Tries,
    IReadOnlyList<string> Files,
    string? Folder,
    int FileCount,
    DateTime LastCompletedAtUtc);

internal sealed record DigestCounts(int Completed, int Remaining, int WithoutResults, int WithResults);

internal sealed record Digest(DigestKind Kind, DateTime? SinceUtc, IReadOnlyList<DigestEntry> Entries, DigestCounts Counts);
