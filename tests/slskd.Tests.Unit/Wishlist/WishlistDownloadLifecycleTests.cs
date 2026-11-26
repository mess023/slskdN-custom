// <copyright file="WishlistDownloadLifecycleTests.cs" company="slskdN Team">
//     Copyright (c) slskdN Team. All rights reserved.
// </copyright>
namespace slskd.Tests.Unit.Wishlist;

using System.Linq.Expressions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Moq;
using slskd.Search;
using slskd.Shares;
using slskd.Transfers;
using slskd.Transfers.Downloads;
using slskd.Transfers.Ranking;
using slskd.Wishlist;
using Soulseek;
using SearchFile = slskd.Search.File;
using SearchResponse = slskd.Search.Response;
using SlskdSearch = slskd.Search.Search;
using SlskdTransfer = slskd.Transfers.Transfer;

// A track item is done when its track is in: downloaded, or already shared locally. Until then it stays on, but it
// neither searches while its download is under way nor every cycle when nothing can be found.
public sealed class WishlistDownloadLifecycleTests : IDisposable
{
    private const string Track = @"Music\Artist - Title.flac";

    private readonly SqliteConnection wishlistConnection = new("Data Source=:memory:");
    private readonly SqliteConnection transfersConnection = new("Data Source=:memory:");
    private readonly DbContextOptions<WishlistDbContext> wishlistOptions;
    private readonly DbContextOptions<TransfersDbContext> transfersOptions;
    private readonly Mock<ISearchService> searches = new();
    private readonly Mock<IDownloadService> downloads = new();
    private readonly Mock<IShareService> shares = new();
    private readonly string testRoot = Path.Combine(Path.GetTempPath(), "slskdn-wishlist-tests", Guid.NewGuid().ToString("N"));
    private readonly string incompleteDirectory;
    private readonly string downloadDirectory;

    public WishlistDownloadLifecycleTests()
    {
        incompleteDirectory = Path.Combine(testRoot, "parts");
        downloadDirectory = Path.Combine(testRoot, "complete");
        wishlistConnection.Open();
        transfersConnection.Open();
        wishlistOptions = new DbContextOptionsBuilder<WishlistDbContext>().UseSqlite(wishlistConnection).Options;
        transfersOptions = new DbContextOptionsBuilder<TransfersDbContext>().UseSqlite(transfersConnection).Options;
        using var wishlist = new WishlistDbContext(wishlistOptions);
        wishlist.Database.EnsureCreated();
        using var transfers = new TransfersDbContext(transfersOptions);
        transfers.Database.EnsureCreated();

        shares.Setup(s => s.SearchLocalAsync(It.IsAny<SearchQuery>())).ReturnsAsync(Array.Empty<Soulseek.File>());
        shares.Setup(s => s.ResolveFileAsync(It.IsAny<string>())).ReturnsAsync((string remote) => ("local", Path.Combine(Path.GetTempPath(), "slskdn-wishlist-tests", "shared", Path.GetFileName(remote.Replace('\\', '/'))), 1000L));
    }

    public void Dispose()
    {
        wishlistConnection.Dispose();
        transfersConnection.Dispose();
        if (System.IO.Directory.Exists(testRoot))
        {
            System.IO.Directory.Delete(testRoot, recursive: true);
        }
    }

    [Fact]
    public async Task Cycle_TrackItemWhoseDownloadSucceeded_IsSwitchedOffWithoutSearching()
    {
        var itemId = await AddItemAsync();
        await AddRequestAsync(itemId, DownloadRequestState.Completed, Attempt(TransferStates.Completed | TransferStates.Succeeded, endedMinutesAgo: 1));

        Assert.False(await ShouldSearchAsync(itemId));
        Assert.False((await GetItemAsync(itemId)).Enabled);
    }

    [Fact]
    public async Task Cycle_TrackItemWithADownloadUnderWay_IsLeftAloneAndStaysOn()
    {
        var itemId = await AddItemAsync();
        var requestId = await AddRequestAsync(itemId, DownloadRequestState.Active, Attempt(TransferStates.Queued | TransferStates.Remotely, endedMinutesAgo: null));

        Assert.False(await ShouldSearchAsync(itemId));
        Assert.True((await GetItemAsync(itemId)).Enabled);
        Assert.Equal(DownloadRequestState.Active, await GetRequestStateAsync(requestId));
    }

    [Fact]
    public async Task Cycle_TrackItemWhoseDownloadFailedJustNow_WaitsForTheAutomaticRetries()
    {
        var itemId = await AddItemAsync();
        var requestId = await AddRequestAsync(itemId, DownloadRequestState.Active, Attempt(TransferStates.Completed | TransferStates.Errored, endedMinutesAgo: 5));

        Assert.False(await ShouldSearchAsync(itemId));
        Assert.True((await GetItemAsync(itemId)).Enabled);
        Assert.Equal(DownloadRequestState.Active, await GetRequestStateAsync(requestId));
    }

    [Fact]
    public async Task Cycle_TrackItemWhoseDownloadFailedForGood_GivesUpOnItAndSearchesAgain()
    {
        var itemId = await AddItemAsync();
        var requestId = await AddRequestAsync(
            itemId,
            DownloadRequestState.Active,
            Attempt(TransferStates.Completed | TransferStates.Errored, endedMinutesAgo: 180, removed: true),
            Attempt(TransferStates.Completed | TransferStates.Rejected, endedMinutesAgo: 90));

        // The item was not left switched off with nothing in: it is free to look for another source...
        Assert.True(await ShouldSearchAsync(itemId));
        Assert.True((await GetItemAsync(itemId)).Enabled);

        // ...and the old request is closed, so the automatic retries leave it alone from now on.
        Assert.Equal(DownloadRequestState.Failed, await GetRequestStateAsync(requestId));
    }

    [Fact]
    public async Task Cycle_RequestWhoseAttemptsWerePruned_IsGivenUpOn()
    {
        var itemId = await AddItemAsync();
        var requestId = await AddRequestAsync(itemId, DownloadRequestState.Active);

        Assert.True(await ShouldSearchAsync(itemId));
        Assert.Equal(DownloadRequestState.Failed, await GetRequestStateAsync(requestId));
    }

    [Fact]
    public async Task Cycle_WhenTheDownloadStateCannotBeRead_DoesNotSearch()
    {
        var itemId = await AddItemAsync();
        var service = CreateService(transfersFactory: Mock.Of<IDbContextFactory<TransfersDbContext>>());

        // Not knowing whether a download is under way must not lead to a second one.
        Assert.False(await ShouldSearchAsync(itemId, service));
        Assert.True((await GetItemAsync(itemId)).Enabled);
    }

    [Fact]
    public async Task Cycle_TrackItemAlreadySharedAsLossless_IsSwitchedOffWithoutSearching()
    {
        var itemId = await AddItemAsync();
        Share(@"Music\complete\Artist - Title (Original Mix).flac");

        Assert.False(await ShouldSearchAsync(itemId));
        Assert.False((await GetItemAsync(itemId)).Enabled);
    }

    [Theory]
    [InlineData(@"Music\Incomplete\Artist - Title.flac")]
    [InlineData(@"Music\downloading\Artist - Title.flac")]
    [InlineData(@"Music\complete\Artist - Title.mp3")]
    [InlineData(@"Music\Artist - Title\01 - Intro.flac")]
    public async Task Cycle_UnfinishedLossyOrLooselyMatchingCopies_DoNotCountAsOwned(string sharedFile)
    {
        var itemId = await AddItemAsync();
        Share(sharedFile);

        Assert.True(await ShouldSearchAsync(itemId));
        Assert.True((await GetItemAsync(itemId)).Enabled);
    }

    [Fact]
    public async Task Cycle_CopyInTheConfiguredIncompleteDirectory_DoesNotCountAsOwned()
    {
        var itemId = await AddItemAsync();
        Share(@"Music\parts\Artist - Title.flac");
        shares.Setup(s => s.ResolveFileAsync(It.IsAny<string>())).ReturnsAsync(("local", Path.Combine(incompleteDirectory, "Artist - Title.flac"), 1000L));

        // The folder is not called "incomplete", but it is the directory unfinished downloads are written to.
        Assert.True(await ShouldSearchAsync(itemId));
        Assert.True((await GetItemAsync(itemId)).Enabled);
    }

    [Fact]
    public async Task Cycle_SecondItemForATrackAnotherItemAlreadyFetched_IsSwitchedOffWithoutSearching()
    {
        // "David Guetta Chris Willis Love Is Gone" fetched the file; "David Guetta Love Is Gone" asks for the same track.
        var itemId = await AddItemAsync(searchText: "David Guetta Love Is Gone");
        await AddDownloadAsync(Guid.NewGuid(), TransferStates.Completed | TransferStates.Succeeded, Downloaded("David Guetta & Chris Willis - Love Is Gone (Original Mix).flac"));

        Assert.False(await ShouldSearchAsync(itemId));
        Assert.False((await GetItemAsync(itemId)).Enabled);
    }

    [Fact]
    public async Task Cycle_TrackFetchedByAManualDownload_AlsoCountsAsOwned()
    {
        var itemId = await AddItemAsync(searchText: "David Guetta Love Is Gone");
        await AddDownloadAsync(wishlistItemId: null, TransferStates.Completed | TransferStates.Succeeded, Downloaded("03 - David Guetta - Love Is Gone.wav"));

        Assert.False(await ShouldSearchAsync(itemId));
    }

    [Theory]
    [InlineData("gone-from-disk")] // the file was deleted or moved since
    [InlineData("lossy")] // an mp3 is not the lossless copy the item wants
    [InlineData("downloading-folder")] // the hard rule: nothing in a folder for unfinished downloads
    [InlineData("incomplete-directory")]
    [InlineData("failed")] // the download never succeeded
    [InlineData("other-track")] // artist matches, title does not
    public async Task Cycle_EarlierDownloadThatIsNoFinishedLosslessCopyOfTheTrack_DoesNotSwitchTheItemOff(string situation)
    {
        var itemId = await AddItemAsync(searchText: "David Guetta Love Is Gone");
        var state = situation == "failed" ? TransferStates.Completed | TransferStates.Errored : TransferStates.Completed | TransferStates.Succeeded;
        var localFilename = situation switch
        {
            "gone-from-disk" => Path.Combine(downloadDirectory, "David Guetta - Love Is Gone.flac"),
            "lossy" => Downloaded("David Guetta - Love Is Gone.mp3"),
            "downloading-folder" => Downloaded(Path.Combine("downloading", "David Guetta - Love Is Gone.flac")),
            "incomplete-directory" => Downloaded("David Guetta - Love Is Gone.flac", incompleteDirectory),
            "other-track" => Downloaded("David Guetta - Love Don't Let Me Go.flac"),
            _ => Downloaded("David Guetta - Love Is Gone.flac"),
        };
        await AddDownloadAsync(Guid.NewGuid(), state, localFilename);

        Assert.True(await ShouldSearchAsync(itemId));
        Assert.True((await GetItemAsync(itemId)).Enabled);
    }

    [Fact]
    public async Task Cycle_ItemsOwnEarlierDownload_IsLeftToItsDownloadLimit()
    {
        // An item that may fetch several files must not be switched off by its own first one; its limit decides.
        var itemId = await AddItemAsync(searchText: "David Guetta Love Is Gone", autoDownload: false);
        await AddDownloadAsync(itemId, TransferStates.Completed | TransferStates.Succeeded, Downloaded("David Guetta - Love Is Gone.flac"));

        Assert.True(await ShouldSearchAsync(itemId));
        Assert.True((await GetItemAsync(itemId)).Enabled);
    }

    [Fact]
    public async Task Cycle_AlbumItems_AreNotCheckedAgainstTheShares()
    {
        var itemId = await AddItemAsync(searchText: "artist title album");
        Share(@"Music\complete\Artist - Title album.flac");

        Assert.True(await ShouldSearchAsync(itemId));
        shares.Verify(s => s.SearchLocalAsync(It.IsAny<SearchQuery>()), Times.Never);
    }

    [Fact]
    public async Task Cycle_WithSkipOwnedOff_DoesNotLookInTheShares()
    {
        var itemId = await AddItemAsync();
        Share(@"Music\complete\Artist - Title.flac");

        Assert.True(await ShouldSearchAsync(itemId, CreateService(skipOwned: false)));
        shares.Verify(s => s.SearchLocalAsync(It.IsAny<SearchQuery>()), Times.Never);
    }

    [Theory]
    [InlineData(1, 0, null, true)] // nothing found an hour ago: wait
    [InlineData(23, 0, null, true)]
    [InlineData(25, 0, null, false)] // a day has passed: search again
    [InlineData(1, 3, null, false)] // results were found: the wait is only for empty searches
    [InlineData(1, 0, "job:release", false)] // a job's item keeps the job's own schedule
    public void IsWaitingAfterEmptySearch_AppliesOnlyToAnEmptyLastSearchWithinTheRetryPeriod(int hoursSinceSearch, int matches, string? jobId, bool expected)
    {
        var now = new DateTime(2026, 11, 17, 12, 0, 0, DateTimeKind.Utc);
        var item = new WishlistItem { LastSearchedAt = now.AddHours(-hoursSinceSearch), LastMatchCount = matches, JobId = jobId };

        Assert.Equal(expected, WishlistService.IsWaitingAfterEmptySearch(item, retryHours: 24, now));
    }

    [Fact]
    public void IsWaitingAfterEmptySearch_NeverSearchedItemOrRetryPeriodZero_DoesNotWait()
    {
        var now = DateTime.UtcNow;

        Assert.False(WishlistService.IsWaitingAfterEmptySearch(new WishlistItem { LastSearchedAt = null }, retryHours: 24, now));
        Assert.False(WishlistService.IsWaitingAfterEmptySearch(new WishlistItem { LastSearchedAt = now.AddMinutes(-1) }, retryHours: 0, now));
    }

    [Fact]
    public async Task Cycle_ItemWithoutResults_IsSearchedAgainOnlyAfterTheRetryPeriod()
    {
        var recent = await AddItemAsync(searchText: "nowhere found", lastSearchedHoursAgo: 2, autoDownload: false);
        var dayOld = await AddItemAsync(searchText: "still nowhere", lastSearchedHoursAgo: 25, autoDownload: false);
        var everyCycle = CreateService(emptyResultRetryHours: 0);

        Assert.False(await ShouldSearchAsync(recent));
        Assert.True(await ShouldSearchAsync(dayOld));
        Assert.True(await ShouldSearchAsync(recent, everyCycle));
    }

    [Fact]
    public async Task Cycle_ItemWhoseLastSearchFailed_IsSearchedAgainAtOnce()
    {
        var searchId = Guid.NewGuid();
        var itemId = await AddItemAsync(searchText: "nowhere found", lastSearchedHoursAgo: 2, autoDownload: false, lastSearchId: searchId);
        searches
            .Setup(s => s.FindAsync(It.IsAny<Expression<Func<SlskdSearch, bool>>>(), It.IsAny<bool>()))
            .ReturnsAsync(new SlskdSearch { Id = searchId, State = SearchStates.Completed | SearchStates.Errored });

        // An error says nothing about whether the track exists; it must not cost a day.
        Assert.True(await ShouldSearchAsync(itemId));
    }

    [Theory]
    [InlineData(null, int.MaxValue, 0, int.MaxValue)] // no limits: one search's worth...
    [InlineData(null, int.MaxValue, 1, 0)] // ...once
    [InlineData(null, 1, 0, 1)] // wishlist.max_downloads: 1
    [InlineData(null, 1, 1, 0)]
    [InlineData(3, int.MaxValue, 1, 2)]
    [InlineData(3, 2, 1, 1)]
    [InlineData(3, 2, 2, 0)]
    public void RemainingTrackDownloads_CountsWhatIsInAndWhatIsUnderWay(int? itemLimit, int globalLimit, int used, int expected)
    {
        Assert.Equal(expected, WishlistService.RemainingTrackDownloads(itemLimit, globalLimit, used));
    }

    [Fact]
    public async Task RunSearch_TrackItem_StaysOnAfterQueueingAndIsSwitchedOffOnlyOnceTheDownloadSucceeded()
    {
        var itemId = await AddItemAsync();
        SetUpSearchFinding(Track);
        var queued = SetUpEnqueue(itemId);
        var service = CreateService();

        await service.RunSearchAsync(itemId);

        // Queued is not downloaded: the item stays on.
        var item = await GetItemAsync(itemId);
        Assert.True(item.Enabled);
        Assert.Equal(1, item.TotalDownloadCount);
        Assert.Single(queued);

        // While that download is under way a second search must not queue a second copy.
        await service.RunSearchAsync(itemId);
        Assert.Single(queued);
        Assert.True((await GetItemAsync(itemId)).Enabled);

        // Once it has come in, the item is done.
        await using (var transfers = new TransfersDbContext(transfersOptions))
        {
            await transfers.Transfers.ExecuteUpdateAsync(s => s.SetProperty(t => t.State, TransferStates.Completed | TransferStates.Succeeded));
            await transfers.DownloadRequests.ExecuteUpdateAsync(s => s.SetProperty(r => r.State, DownloadRequestState.Completed));
        }

        await service.RunSearchAsync(itemId);
        Assert.Single(queued);
        Assert.False((await GetItemAsync(itemId)).Enabled);
    }

    [Fact]
    public async Task RunSearch_AlbumItem_IsStillSwitchedOffAsSoonAsItsFolderIsQueued()
    {
        var itemId = await AddItemAsync(searchText: "artist title album");
        SetUpSearchFinding(Track);
        var queued = SetUpEnqueue(itemId);

        await CreateService().RunSearchAsync(itemId);

        Assert.Single(queued);
        Assert.False((await GetItemAsync(itemId)).Enabled);
    }

    [Fact]
    public async Task UpdateAsync_ChangedSearchText_ForgetsTheLastSearchSoTheNewTextIsSearchedAtOnce()
    {
        var itemId = await AddItemAsync(searchText: "awakening the rising phoenix 1111 hz for meditation", lastSearchedHoursAgo: 2, autoDownload: false);
        var service = CreateService();
        Assert.False(await ShouldSearchAsync(itemId, service));

        var item = await GetItemAsync(itemId);
        item.SearchText = "rising phoenix 1111 hz";
        await service.UpdateAsync(item);

        Assert.Null((await GetItemAsync(itemId)).LastSearchedAt);
        Assert.True(await ShouldSearchAsync(itemId, service));
    }

    private static SlskdTransfer Attempt(TransferStates state, int? endedMinutesAgo, bool removed = false)
        => new()
        {
            Id = Guid.NewGuid(),
            Username = "peer",
            Direction = TransferDirection.Download,
            Filename = Track,
            Size = 1000,
            RequestedAt = DateTime.UtcNow.AddMinutes(-(endedMinutesAgo ?? 0) - 1),
            EndedAt = endedMinutesAgo.HasValue ? DateTime.UtcNow.AddMinutes(-endedMinutesAgo.Value) : null,
            State = state,
            Removed = removed,
        };

    private WishlistService CreateService(
        IDbContextFactory<TransfersDbContext>? transfersFactory = null,
        bool skipOwned = true,
        int emptyResultRetryHours = 24)
    {
        var ranking = new Mock<ISourceRankingService>();
        ranking
            .Setup(r => r.RankSourcesAsync(It.IsAny<IEnumerable<SourceCandidate>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<SourceCandidate> candidates, CancellationToken _) => candidates
                .Select(c => new RankedSource { Username = c.Username, Filename = c.Filename, Size = c.Size, SmartScore = 1 })
                .ToList());

        var options = new slskd.Options
        {
            Directories = new slskd.Options.DirectoriesOptions { Incomplete = incompleteDirectory },
            Wishlist = new slskd.Options.WishlistOptions
            {
                MaxDownloads = 1,
                SkipOwned = skipOwned,
                EmptyResultRetryHours = emptyResultRetryHours,
            },
        };

        return new WishlistService(
            new Factory<WishlistDbContext>(() => new WishlistDbContext(wishlistOptions)),
            transfersFactory ?? new Factory<TransfersDbContext>(() => new TransfersDbContext(transfersOptions)),
            searches.Object,
            Mock.Of<ISoulseekClient>(),
            new TestOptionsMonitor<slskd.Options>(options),
            ranking.Object,
            downloads.Object,
            userBlockService: null,
            shareService: shares.Object);
    }

    private async Task<bool> ShouldSearchAsync(Guid itemId, WishlistService? service = null)
    {
        await using var context = new WishlistDbContext(wishlistOptions);
        var item = await context.WishlistItems.SingleAsync(candidate => candidate.Id == itemId);
        return await (service ?? CreateService()).ShouldSearchInCycleAsync(item, context, CancellationToken.None);
    }

    private async Task<Guid> AddItemAsync(
        string searchText = "artist title",
        int? lastSearchedHoursAgo = null,
        bool autoDownload = true,
        Guid? lastSearchId = null)
    {
        var item = new WishlistItem
        {
            Id = Guid.NewGuid(),
            SearchText = searchText,
            Enabled = true,
            AutoDownload = autoDownload,
            MaxResults = 25,
            LastSearchedAt = lastSearchedHoursAgo.HasValue ? DateTime.UtcNow.AddHours(-lastSearchedHoursAgo.Value) : null,
            LastSearchId = lastSearchId,
        };

        await using var context = new WishlistDbContext(wishlistOptions);
        context.WishlistItems.Add(item);
        await context.SaveChangesAsync();
        return item.Id;
    }

    private async Task<WishlistItem> GetItemAsync(Guid itemId)
    {
        await using var context = new WishlistDbContext(wishlistOptions);
        return await context.WishlistItems.AsNoTracking().SingleAsync(item => item.Id == itemId);
    }

    private async Task<Guid> AddRequestAsync(Guid itemId, DownloadRequestState state, params SlskdTransfer[] attempts)
    {
        var request = new DownloadRequest
        {
            Id = Guid.NewGuid(),
            Name = "Artist - Title.flac",
            OriginalFilename = Track,
            State = state,
            CreatedAt = DateTime.UtcNow.AddHours(-4),
            WishlistItemId = itemId,
        };

        await using var context = new TransfersDbContext(transfersOptions);
        context.DownloadRequests.Add(request);
        foreach (var attempt in attempts)
        {
            attempt.RequestId = request.Id;
            context.Transfers.Add(attempt);
        }

        await context.SaveChangesAsync();
        return request.Id;
    }

    private async Task<DownloadRequestState> GetRequestStateAsync(Guid requestId)
    {
        await using var context = new TransfersDbContext(transfersOptions);
        return (await context.DownloadRequests.AsNoTracking().SingleAsync(request => request.Id == requestId)).State;
    }

    // Puts a (tiny) downloaded file on disk and returns its path, the way a finished download is recorded.
    private string Downloaded(string relativeName, string? directory = null)
    {
        var path = Path.Combine(directory ?? downloadDirectory, relativeName);
        System.IO.Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        System.IO.File.WriteAllText(path, "audio");
        return path;
    }

    private async Task AddDownloadAsync(Guid? wishlistItemId, TransferStates state, string localFilename)
    {
        var request = new DownloadRequest
        {
            Id = Guid.NewGuid(),
            Name = Path.GetFileName(localFilename),
            OriginalFilename = @"Shared\" + Path.GetFileName(localFilename),
            State = state.HasFlag(TransferStates.Succeeded) ? DownloadRequestState.Completed : DownloadRequestState.Failed,
            CreatedAt = DateTime.UtcNow.AddHours(-4),
            WishlistItemId = wishlistItemId,
        };
        var attempt = new SlskdTransfer
        {
            Id = Guid.NewGuid(),
            RequestId = request.Id,
            Username = "peer",
            Direction = TransferDirection.Download,
            Filename = request.OriginalFilename,
            LocalFilename = localFilename,
            Size = 1000,
            RequestedAt = DateTime.UtcNow.AddHours(-3),
            EndedAt = DateTime.UtcNow.AddHours(-2),
            State = state,
        };

        await using var context = new TransfersDbContext(transfersOptions);
        context.DownloadRequests.Add(request);
        context.Transfers.Add(attempt);
        await context.SaveChangesAsync();
    }

    private void Share(string remoteFilename)
        => shares
            .Setup(s => s.SearchLocalAsync(It.IsAny<SearchQuery>()))
            .ReturnsAsync(new[] { new Soulseek.File(1, remoteFilename, 1000, Path.GetExtension(remoteFilename)) });

    private void SetUpSearchFinding(string remoteFilename)
    {
        searches
            .Setup(s => s.StartAsync(It.IsAny<Guid>(), It.IsAny<SearchQuery>(), It.IsAny<SearchScope>(), It.IsAny<SearchOptions>(), It.IsAny<List<string>>(), It.IsAny<string>(), It.IsAny<Guid?>()))
            .ReturnsAsync(new SlskdSearch { State = SearchStates.Requested });
        searches
            .Setup(s => s.FindAsync(It.IsAny<Expression<Func<SlskdSearch, bool>>>(), It.IsAny<bool>()))
            .ReturnsAsync(new SlskdSearch
            {
                State = SearchStates.Completed,
                ResponseCount = 1,
                FileCount = 1,
                Responses = new List<SearchResponse>
                {
                    new()
                    {
                        Username = "peer",
                        HasFreeUploadSlot = true,
                        FileCount = 1,
                        Files = new List<SearchFile> { new() { Filename = remoteFilename, Size = 1000, Extension = "flac" } },
                    },
                },
            });
    }

    // Stands in for the download service: records what was queued and writes the request and its first attempt,
    // which is what the wishlist reads back to see whether a download is under way.
    private List<DownloadEnqueueRequest> SetUpEnqueue(Guid itemId)
    {
        var queued = new List<DownloadEnqueueRequest>();
        downloads
            .Setup(d => d.EnqueueAsync(It.IsAny<string>(), It.IsAny<IEnumerable<DownloadEnqueueRequest>>(), It.IsAny<CancellationToken>()))
            .Returns(async (string username, IEnumerable<DownloadEnqueueRequest> files, CancellationToken _) =>
            {
                var enqueued = new List<SlskdTransfer>();
                foreach (var file in files)
                {
                    queued.Add(file);
                    Assert.Equal(itemId, file.WishlistItemId);
                    var attempt = Attempt(TransferStates.Queued | TransferStates.Remotely, endedMinutesAgo: null);
                    await AddRequestAsync(itemId, DownloadRequestState.Active, attempt);
                    enqueued.Add(attempt);
                }

                return (enqueued, new List<string>());
            });
        return queued;
    }

    private sealed class Factory<TContext>(Func<TContext> create) : IDbContextFactory<TContext>
        where TContext : DbContext
    {
        public TContext CreateDbContext() => create();
    }
}
