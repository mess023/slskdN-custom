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
    private const string ExtendedMix = @"Music\Artist - Title (Extended Mix).flac";

    private readonly SqliteConnection wishlistConnection = new("Data Source=:memory:");
    private readonly SqliteConnection transfersConnection = new("Data Source=:memory:");
    private readonly DbContextOptions<WishlistDbContext> wishlistOptions;
    private readonly DbContextOptions<TransfersDbContext> transfersOptions;
    private readonly Mock<ISearchService> searches = new();
    private readonly List<SlskdSearch> storedSearches = new();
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
    public async Task Cycle_OnlyTheExtendedMixCameIn_TheItemIsDoneAndDoesNotSearchForTheOriginal()
    {
        var itemId = await AddItemAsync();
        var extended = new SlskdTransfer
        {
            Id = Guid.NewGuid(),
            Username = "peer",
            Direction = TransferDirection.Download,
            Filename = @"Music\Artist - Title (Extended Mix).flac",
            Size = 1000,
            RequestedAt = DateTime.UtcNow.AddMinutes(-2),
            EndedAt = DateTime.UtcNow.AddMinutes(-1),
            State = TransferStates.Completed | TransferStates.Succeeded,
        };
        await AddRequestAsync(itemId, DownloadRequestState.Completed, extended);

        Assert.False(await ShouldSearchAsync(itemId));
        Assert.False((await GetItemAsync(itemId)).Enabled);
    }

    [Fact]
    public async Task Cycle_AfterARestartWithOneSlotStillUnderWay_NothingIsSearchedOrQueuedAgain()
    {
        // the original is queued at a peer, the extended mix failed: a fresh service must not queue either a second time
        var itemId = await AddItemAsync();
        await AddRequestAsync(itemId, DownloadRequestState.Active, Attempt(TransferStates.Queued | TransferStates.Remotely, endedMinutesAgo: null));
        await AddRequestAsync(itemId, DownloadRequestState.Active, Attempt(TransferStates.Completed | TransferStates.Errored, endedMinutesAgo: 2));

        Assert.False(await ShouldSearchAsync(itemId, CreateService()));
        Assert.True((await GetItemAsync(itemId)).Enabled);
    }

    [Fact]
    public async Task ExtendedMixSharedLocally_TheItemSearchesForTheOriginalAndDownloadsOnlyThat()
    {
        var itemId = await AddItemAsync();
        Share(@"Music\complete\Artist - Title (Extended Mix).flac");
        SetUpSearchFinding(("peer-a", Track), ("peer-c", ExtendedMix));
        var queued = SetUpEnqueue(itemId);

        Assert.True(await ShouldSearchAsync(itemId));
        await CreateService().RunSearchAsync(itemId);

        Assert.Equal(Track, Assert.Single(queued).File.Filename);
        Assert.True((await GetItemAsync(itemId)).Enabled);
    }

    [Fact]
    public async Task ExtendedMixSharedLocally_NoOriginalFound_TheItemIsDone()
    {
        var itemId = await AddItemAsync();
        Share(@"Music\complete\Artist - Title (Extended Mix).flac");
        SetUpSearchFinding(("peer-c", ExtendedMix));
        var queued = SetUpEnqueue(itemId);

        Assert.True(await ShouldSearchAsync(itemId));
        await CreateService().RunSearchAsync(itemId);

        Assert.Empty(queued);
        Assert.False((await GetItemAsync(itemId)).Enabled);
    }

    [Fact]
    public async Task Cycle_FailedDownload_TheNextResultOfTheSameSearchIsQueuedWithoutSearchingAgain()
    {
        var itemId = await AddItemAsync();
        SetUpSearchFinding(("peer-a", Track), ("peer-b", Track));
        var queued = SetUpEnqueue(itemId);

        Assert.True(await CycleAsync(itemId));
        var first = Assert.Single(queued);
        Assert.True(first.File.NoAutoRetry);
        await EndDownloadAsync(first.Username, Track);

        // It failed a moment ago. Nothing retries it, so the item moves on at its next turn.
        Assert.True(await CycleAsync(itemId));

        Assert.Equal(2, queued.Count);
        Assert.NotEqual(first.Username, queued[1].Username);
        Assert.Equal(1, NetworkSearches);
        var item = await GetItemAsync(itemId);
        Assert.True(item.Enabled);
        Assert.Equal(0, item.RepeatSearchCount);
    }

    [Theory]
    [InlineData("Transfer rejected: Overwhelmed with requests; try again later.")]
    [InlineData("Transfer rejected: Too many files")]
    public async Task Cycle_PeerRefusedForBeingBusy_ItsOtherCopiesAreSkippedForAnotherPeer(string refusal)
    {
        const string OtherCopy = @"Other\Artist - Title.flac";
        var itemId = await AddItemAsync();
        SetUpSearchFinding(("peer-a", Track), ("peer-a", OtherCopy), ("peer-b", Track));
        var queued = SetUpEnqueue(itemId);

        Assert.True(await CycleAsync(itemId));
        var first = Assert.Single(queued);
        Assert.Equal("peer-a", first.Username);
        await EndDownloadAsync("peer-a", first.File.Filename, exception: refusal);

        // A busy peer refuses its other copy just the same: the next try goes to another peer.
        Assert.True(await CycleAsync(itemId));

        Assert.Equal(2, queued.Count);
        Assert.Equal("peer-b", queued[1].Username);
    }

    [Fact]
    public async Task Cycle_EveryResultFailed_TheSearchIsRepeatedOnce_ItsResultsAreTriedToo_ThenTheItemIsSwitchedOff()
    {
        var itemId = await AddItemAsync();
        SetUpSearchFinding(("peer-a", Track));
        var queued = SetUpEnqueue(itemId);
        await CycleAsync(itemId);
        await EndDownloadAsync("peer-a", Track);

        // Nothing is left in the first search: the one repeat, which finds two more peers.
        SetUpSearchFinding(("peer-a", Track), ("peer-x", Track), ("peer-y", Track));
        await CycleAsync(itemId);
        Assert.Equal(2, NetworkSearches);
        Assert.Equal(1, (await GetItemAsync(itemId)).RepeatSearchCount);
        Assert.Equal(2, queued.Count);
        Assert.NotEqual("peer-a", queued[1].Username);

        // The results of the repeated search are walked down as well, without a third search.
        await EndDownloadAsync(queued[1].Username, Track);
        await CycleAsync(itemId);
        Assert.Equal(3, queued.Count);
        Assert.DoesNotContain(queued[2].Username, new[] { "peer-a", queued[1].Username });
        await EndDownloadAsync(queued[2].Username, Track);

        await CycleAsync(itemId);
        Assert.Equal(3, queued.Count);
        Assert.Equal(2, NetworkSearches);
        Assert.False((await GetItemAsync(itemId)).Enabled);
    }

    [Fact]
    public async Task Cycle_RepeatedSearchFindsNothingNew_TheItemIsSwitchedOffAtItsNextTurn()
    {
        // Every turn uses a new service and new database contexts, as after a restart: the repeat is remembered.
        var itemId = await AddItemAsync();
        SetUpSearchFinding(("peer-a", Track));
        var queued = SetUpEnqueue(itemId);
        await CycleAsync(itemId);
        await EndDownloadAsync("peer-a", Track);

        await CycleAsync(itemId);
        Assert.Equal(2, NetworkSearches);
        Assert.True((await GetItemAsync(itemId)).Enabled);

        await CycleAsync(itemId);
        Assert.Equal(2, NetworkSearches);
        Assert.Single(queued);
        Assert.False((await GetItemAsync(itemId)).Enabled);
    }

    [Fact]
    public async Task Cycle_ExtendedMixFailed_ItsNextResultIsQueued_AndTheItemStaysOnUntilNothingIsLeftToTry()
    {
        var itemId = await AddItemAsync();
        SetUpSearchFinding(("peer-a", Track), ("peer-c", ExtendedMix), ("peer-d", ExtendedMix));
        var queued = SetUpEnqueue(itemId);
        await CycleAsync(itemId);
        Assert.Equal(2, queued.Count);
        var firstExtended = queued.Single(download => download.File.Filename == ExtendedMix).Username;
        await EndDownloadAsync("peer-a", Track, succeeded: true);

        // The original is in and the extended mix is still under way: the item waits for it.
        Assert.False(await CycleAsync(itemId));
        Assert.True((await GetItemAsync(itemId)).Enabled);

        await EndDownloadAsync(firstExtended, ExtendedMix);
        Assert.True(await CycleAsync(itemId));
        Assert.Equal(3, queued.Count);
        Assert.Equal(ExtendedMix, queued[2].File.Filename);
        Assert.NotEqual(firstExtended, queued[2].Username);
        Assert.True((await GetItemAsync(itemId)).Enabled);

        // That one fails too. The extended mix never brings about a search of its own: the item is done.
        await EndDownloadAsync(queued[2].Username, ExtendedMix);
        await CycleAsync(itemId);
        Assert.Equal(3, queued.Count);
        Assert.Equal(1, NetworkSearches);
        Assert.False((await GetItemAsync(itemId)).Enabled);
    }

    [Fact]
    public async Task Cycle_OriginalFailedAfterTheExtendedMixCameIn_TheSearchIsRepeatedOnceForTheOriginalAlone()
    {
        var itemId = await AddItemAsync();
        SetUpSearchFinding(("peer-a", Track), ("peer-c", ExtendedMix));
        var queued = SetUpEnqueue(itemId);
        await CycleAsync(itemId);
        Assert.Equal(2, queued.Count);
        await EndDownloadAsync("peer-c", ExtendedMix, succeeded: true);
        await EndDownloadAsync("peer-a", Track);

        SetUpSearchFinding(("peer-a", Track), ("peer-b", Track), ("peer-c", ExtendedMix), ("peer-d", ExtendedMix));
        Assert.True(await CycleAsync(itemId));

        Assert.Equal(2, NetworkSearches);
        Assert.Equal(3, queued.Count);
        Assert.Equal(("peer-b", Track), (queued[2].Username, queued[2].File.Filename));
        Assert.Equal(1, (await GetItemAsync(itemId)).RepeatSearchCount);
    }

    [Fact]
    public async Task Cycle_DownloadCutShortByARestart_IsLeftToTheAutomaticRestart()
    {
        // automatic retry restarts it at the same peer; the item neither gives up on it nor queues it a second time
        var itemId = await AddItemAsync();
        SetUpSearchFinding(("peer-a", Track));
        var queued = SetUpEnqueue(itemId);
        await CycleAsync(itemId);
        await EndDownloadAsync("peer-a", Track, exception: "Application shut down");

        Assert.False(await CycleAsync(itemId));

        Assert.Single(queued);
        Assert.Equal(1, NetworkSearches);
        Assert.True((await GetItemAsync(itemId)).Enabled);
    }

    [Fact]
    public async Task Cycle_OwnDownloadThatWaitedTooLongInAPeersQueue_IsCancelled()
    {
        var itemId = await AddItemAsync();
        var hanger = Attempt(TransferStates.Queued | TransferStates.Remotely, endedMinutesAgo: null, noAutoRetry: true);
        hanger.RequestedAt = DateTime.UtcNow.AddHours(-13);
        var recent = Attempt(TransferStates.Queued | TransferStates.Remotely, endedMinutesAgo: null, noAutoRetry: true);
        var notOurs = Attempt(TransferStates.Queued | TransferStates.Remotely, endedMinutesAgo: null);
        notOurs.RequestedAt = DateTime.UtcNow.AddHours(-13);
        await AddRequestAsync(itemId, DownloadRequestState.Active, hanger);
        await AddRequestAsync(itemId, DownloadRequestState.Active, recent);
        await AddRequestAsync(itemId, DownloadRequestState.Active, notOurs);

        Assert.False(await CycleAsync(itemId));

        // only the one automatic replacement leaves alone, and only past auto_replace.queue_timeout_hours (2)
        downloads.Verify(d => d.TryCancel(hanger.Id), Times.Once);
        downloads.Verify(d => d.TryCancel(It.IsAny<Guid>()), Times.Once);
    }

    [Fact]
    public async Task Cycle_DownloadMarkedKeepWaiting_StaysInItsQueue_PastTheTimeoutTheNextResultIsQueuedNextToIt()
    {
        var itemId = await AddItemAsync();
        SetUpSearchFinding(("peer-a", Track), ("peer-b", Track));
        var queued = SetUpEnqueue(itemId);
        Assert.True(await CycleAsync(itemId));
        var first = Assert.Single(queued);

        // within the timeout nothing happens
        var requestId = await MarkKeepWaitingAsync(first.Username, waitedHours: 1);
        Assert.False(await CycleAsync(itemId));
        Assert.Single(queued);

        // past it the download is not cancelled; the next result goes next to it, under the same request
        await MarkKeepWaitingAsync(first.Username, waitedHours: 3);
        Assert.True(await CycleAsync(itemId));

        downloads.Verify(d => d.TryCancel(It.IsAny<Guid>()), Times.Never);
        Assert.Equal(2, queued.Count);
        Assert.Equal("peer-b", queued[1].Username);
        Assert.Equal(requestId, queued[1].File.RequestId);
        Assert.True(queued[1].File.BesideWaiting);
        Assert.Equal(1, NetworkSearches);

        // while that second source runs, nothing more is queued
        Assert.False(await CycleAsync(itemId));
        Assert.Equal(2, queued.Count);
    }

    [Fact]
    public async Task Cycle_DownloadMarkedKeepWaiting_NoOtherResultLeft_KeepsWaitingWithoutSearchingAgain()
    {
        var itemId = await AddItemAsync();
        SetUpSearchFinding(("peer-a", Track));
        var queued = SetUpEnqueue(itemId);
        Assert.True(await CycleAsync(itemId));
        await MarkKeepWaitingAsync(Assert.Single(queued).Username, waitedHours: 3);

        await CycleAsync(itemId);

        downloads.Verify(d => d.TryCancel(It.IsAny<Guid>()), Times.Never);
        Assert.Single(queued);
        Assert.Equal(1, NetworkSearches);
        var item = await GetItemAsync(itemId);
        Assert.True(item.Enabled);
        Assert.Equal(0, item.RepeatSearchCount);
    }

    [Fact]
    public async Task SearchNow_AfterAFailedDownload_SearchesTheNetworkAndDoesNotUseUpTheRepeat()
    {
        var itemId = await AddItemAsync();
        SetUpSearchFinding(("peer-a", Track), ("peer-b", Track));
        var queued = SetUpEnqueue(itemId);
        await CycleAsync(itemId);
        await EndDownloadAsync(queued[0].Username, Track);

        await CreateService().RunSearchAsync(itemId);

        Assert.Equal(2, NetworkSearches);
        Assert.Equal(2, queued.Count);
        Assert.NotEqual(queued[0].Username, queued[1].Username);
        Assert.Equal(0, (await GetItemAsync(itemId)).RepeatSearchCount);
    }

    [Fact]
    public async Task UpdateAsync_SwitchingAnItemBackOn_LetsItRepeatItsSearchOnceMore()
    {
        var itemId = await AddItemAsync();
        await using (var context = new WishlistDbContext(wishlistOptions))
        {
            await context.WishlistItems.ExecuteUpdateAsync(s => s.SetProperty(i => i.Enabled, false).SetProperty(i => i.RepeatSearchCount, 1));
        }

        var item = await GetItemAsync(itemId);
        item.Enabled = true;
        await CreateService().UpdateAsync(item);

        Assert.Equal(0, (await GetItemAsync(itemId)).RepeatSearchCount);
    }

    [Fact]
    public void Migration_AddsTheRepeatSearchCountColumnToAnExistingDatabaseOnce()
    {
        System.IO.Directory.CreateDirectory(testRoot);
        var connectionString = $"Data Source={Path.Combine(testRoot, "wishlist.db")};Pooling=False";
        using (var connection = new SqliteConnection(connectionString))
        {
            connection.Open();
            using var create = new SqliteCommand("CREATE TABLE WishlistItems (Id TEXT NOT NULL PRIMARY KEY, SearchText TEXT NOT NULL); INSERT INTO WishlistItems VALUES ('a', 'artist title')", connection);
            create.ExecuteNonQuery();
        }

        new slskd.Migrations.Z12012026_WishlistRepeatSearchCountMigration(connectionString).Apply();
        new slskd.Migrations.Z12012026_WishlistRepeatSearchCountMigration(connectionString).Apply();

        using var check = new SqliteConnection(connectionString);
        check.Open();
        using var count = new SqliteCommand("SELECT COUNT(*) FROM pragma_table_info('WishlistItems') WHERE name = 'RepeatSearchCount'", check);
        Assert.Equal(1L, (long)count.ExecuteScalar()!);
        using var value = new SqliteCommand("SELECT RepeatSearchCount FROM WishlistItems WHERE Id = 'a'", check);
        Assert.Equal(0L, (long)value.ExecuteScalar()!);
    }

    [Fact]
    public async Task Cycle_AnExtendedMixSharedLocally_DoesNotCountForAnOriginalMixSearch()
    {
        var itemId = await AddItemAsync(searchText: "artist title original mix");
        Share(@"Music\complete\Artist - Title (Extended Mix).flac");

        Assert.True(await ShouldSearchAsync(itemId));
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
            Attempt(TransferStates.Completed | TransferStates.Rejected, endedMinutesAgo: 1, removed: true));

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

        Assert.False(Assert.Single(queued).File.NoAutoRetry); // a folder keeps the automatic retries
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

    [Theory]
    [InlineData(100, DownloadRequestState.Active)] // automatic retry restarts it at the same peer for two hours
    [InlineData(200, DownloadRequestState.Failed)] // nothing restarted it after all
    public async Task Cycle_FailedDownloadThatIsNotGivenUpOn_IsWaitedForUntilItsRestartsCouldHaveRunOut(int endedMinutesAgo, DownloadRequestState expected)
    {
        var itemId = await AddItemAsync();
        var requestId = await AddRequestAsync(
            itemId,
            DownloadRequestState.Active,
            Attempt(TransferStates.Completed | TransferStates.Errored, endedMinutesAgo, noAutoRetry: true));

        await ShouldSearchAsync(itemId);

        Assert.Equal(expected, await GetRequestStateAsync(requestId));
    }

    [Fact]
    public async Task Cycle_DownloadTheUserCancelled_SwitchesTheItemOffWithoutTryingAnotherSource()
    {
        var itemId = await AddItemAsync();
        SetUpSearchFinding(("peer-a", Track), ("peer-b", Track));
        var queued = SetUpEnqueue(itemId);
        Assert.True(await CycleAsync(itemId));
        await EndDownloadAsync("peer-a", Track, exception: DownloadService.CancelledByUserMessage, failedAs: TransferStates.Cancelled);

        Assert.False(await CycleAsync(itemId));

        Assert.Single(queued);
        Assert.Equal(1, NetworkSearches);
        Assert.False((await GetItemAsync(itemId)).Enabled);
    }

    [Fact]
    public async Task FollowUp_DownloadGivenUpOn_TheNextResultIsQueuedAtOnce()
    {
        var itemId = await AddItemAsync();
        SetUpSearchFinding(("peer-a", Track), ("peer-b", Track));
        var queued = SetUpEnqueue(itemId);
        var service = CreateService(connected: true);
        await using (var context = new WishlistDbContext(wishlistOptions))
        {
            await service.ProcessItemInCycleAsync(await context.WishlistItems.SingleAsync(i => i.Id == itemId), context, CancellationToken.None);
        }

        await EndDownloadAsync("peer-a", Track, exception: "Disk full");
        downloads.Raise(d => d.DownloadGivenUp += null, await EndedAttemptAsync("peer-a"));
        await service.FollowUpGivenUpDownloadsAsync(CancellationToken.None);

        Assert.Equal(new[] { "peer-a", "peer-b" }, queued.Select(q => q.Username));
        Assert.Equal(1, NetworkSearches);
    }

    [Fact]
    public async Task FollowUp_DownloadTheUserCancelled_SwitchesTheItemOff_EvenWhileTheClientIsOffline()
    {
        var itemId = await AddItemAsync();
        SetUpSearchFinding(("peer-a", Track), ("peer-b", Track));
        var queued = SetUpEnqueue(itemId);

        // offline, the item takes no next step: only the user's cancel can switch it off
        var service = CreateService(connected: false);
        await using (var context = new WishlistDbContext(wishlistOptions))
        {
            await service.ProcessItemInCycleAsync(await context.WishlistItems.SingleAsync(i => i.Id == itemId), context, CancellationToken.None);
        }

        await EndDownloadAsync("peer-a", Track, exception: DownloadService.CancelledByUserMessage, failedAs: TransferStates.Cancelled);
        downloads.Raise(d => d.DownloadGivenUp += null, await EndedAttemptAsync("peer-a"));
        await service.FollowUpGivenUpDownloadsAsync(CancellationToken.None);

        Assert.Single(queued);
        Assert.False((await GetItemAsync(itemId)).Enabled);
    }

    private async Task<SlskdTransfer> EndedAttemptAsync(string username)
    {
        await using var context = new TransfersDbContext(transfersOptions);
        return await context.Transfers.AsNoTracking().SingleAsync(t => t.Username == username);
    }

    private static SlskdTransfer Attempt(TransferStates state, int? endedMinutesAgo, bool removed = false, string filename = Track, string username = "peer", bool noAutoRetry = false)
        => new()
        {
            NoAutoRetry = noAutoRetry,
            Id = Guid.NewGuid(),
            Username = username,
            Direction = TransferDirection.Download,
            Filename = filename,
            Size = 1000,
            RequestedAt = DateTime.UtcNow.AddMinutes(-(endedMinutesAgo ?? 0) - 1),
            EndedAt = endedMinutesAgo.HasValue ? DateTime.UtcNow.AddMinutes(-endedMinutesAgo.Value) : null,
            State = state,
            Removed = removed,
        };

    private WishlistService CreateService(
        IDbContextFactory<TransfersDbContext>? transfersFactory = null,
        bool skipOwned = true,
        int emptyResultRetryHours = 24,
        bool connected = false)
    {
        var client = new Mock<ISoulseekClient>();
        if (connected)
        {
            client.SetupGet(c => c.State).Returns(SoulseekClientStates.Connected | SoulseekClientStates.LoggedIn);
        }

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
            client.Object,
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
            OriginalFilename = attempts.FirstOrDefault()?.Filename ?? Track,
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

    // Marks the running download from that peer "keep waiting", as having waited that long in the peer's queue.
    private async Task<Guid> MarkKeepWaitingAsync(string username, int waitedHours)
    {
        await using var transfers = new TransfersDbContext(transfersOptions);
        var since = DateTime.UtcNow.AddHours(-waitedHours);
        await transfers.Transfers
            .Where(t => t.Username == username && t.EndedAt == null)
            .ExecuteUpdateAsync(s => s
                .SetProperty(t => t.KeepWaiting, true)
                .SetProperty(t => t.RequestedAt, since.AddMinutes(-1))
                .SetProperty(t => t.EnqueuedAt, since));
        return (await transfers.Transfers.SingleAsync(t => t.Username == username && t.EndedAt == null)).RequestId!.Value;
    }

    // One turn of the background cycle for the item, with a new service and new database contexts.
    private async Task<bool> CycleAsync(Guid itemId)
    {
        await using var context = new WishlistDbContext(wishlistOptions);
        var item = await context.WishlistItems.SingleAsync(candidate => candidate.Id == itemId);
        return await CreateService().ProcessItemInCycleAsync(item, context, CancellationToken.None);
    }

    // Ends the download of that file from that peer just now: failed (with the exception given), or come in. A failed
    // one is removed from the list as the download service does when it gives up on it.
    private async Task EndDownloadAsync(string username, string filename, bool succeeded = false, string? exception = null, TransferStates failedAs = TransferStates.Errored)
    {
        var state = succeeded ? TransferStates.Completed | TransferStates.Succeeded : TransferStates.Completed | failedAs;
        var removed = !succeeded && DownloadService.IsGivenUp(
            new SlskdTransfer { State = state, Exception = exception, EndedAt = DateTime.UtcNow },
            () => [],
            restarts: true,
            DateTime.UtcNow);
        await using var transfers = new TransfersDbContext(transfersOptions);
        var requestIds = await transfers.Transfers
            .Where(t => t.Username == username && t.Filename == filename)
            .Select(t => t.RequestId)
            .ToListAsync();
        await transfers.Transfers
            .Where(t => t.Username == username && t.Filename == filename && t.EndedAt == null)
            .ExecuteUpdateAsync(s => s
                .SetProperty(t => t.State, state)
                .SetProperty(t => t.EndedAt, DateTime.UtcNow)
                .SetProperty(t => t.Exception, exception)
                .SetProperty(t => t.Removed, removed));
        if (succeeded)
        {
            await transfers.DownloadRequests
                .Where(r => requestIds.Contains(r.Id))
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.State, DownloadRequestState.Completed));
        }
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

    // The number of searches that went out to the network.
    private int NetworkSearches => storedSearches.Count;

    private void SetUpSearchFinding(string remoteFilename)
        => SetUpSearchFinding(("peer", remoteFilename));

    private void SetUpSearchFinding(params (string Username, string Filename)[] offers)
    {
        searches
            .Setup(s => s.StartAsync(It.IsAny<Guid>(), It.IsAny<SearchQuery>(), It.IsAny<SearchScope>(), It.IsAny<SearchOptions>(), It.IsAny<List<string>>(), It.IsAny<string>(), It.IsAny<Guid?>()))
            .Returns((Guid id, SearchQuery _, SearchScope _, SearchOptions _, List<string> _, string _, Guid? _) =>
            {
                storedSearches.Add(new SlskdSearch
                {
                    Id = id,
                    State = SearchStates.Completed,
                    ResponseCount = offers.Select(offer => offer.Username).Distinct().Count(),
                    FileCount = offers.Length,
                    Responses = offers
                        .GroupBy(offer => offer.Username)
                        .Select(peer => new SearchResponse
                        {
                            Username = peer.Key,
                            HasFreeUploadSlot = true,
                            FileCount = peer.Count(),
                            Files = peer.Select(offer => new SearchFile { Filename = offer.Filename, Size = 1000, Extension = "flac" }).ToList(),
                        })
                        .ToList(),
                });
                return Task.FromResult(new SlskdSearch { Id = id, State = SearchStates.Requested });
            });
        searches
            .Setup(s => s.FindAsync(It.IsAny<Expression<Func<SlskdSearch, bool>>>(), It.IsAny<bool>()))
            .Returns((Expression<Func<SlskdSearch, bool>> match, bool _) => Task.FromResult(storedSearches.LastOrDefault(match.Compile())));
    }

    // Stands in for the download service: records what was queued and writes the request and its first attempt,
    // which is what the wishlist reads back to see whether a download is under way.
    private List<(string Username, DownloadEnqueueRequest File)> SetUpEnqueue(Guid itemId)
    {
        var queued = new List<(string Username, DownloadEnqueueRequest File)>();
        downloads
            .Setup(d => d.EnqueueAsync(It.IsAny<string>(), It.IsAny<IEnumerable<DownloadEnqueueRequest>>(), It.IsAny<CancellationToken>()))
            .Returns(async (string username, IEnumerable<DownloadEnqueueRequest> files, CancellationToken _) =>
            {
                var enqueued = new List<SlskdTransfer>();
                foreach (var file in files)
                {
                    queued.Add((username, file));
                    Assert.Equal(itemId, file.WishlistItemId);
                    var attempt = Attempt(TransferStates.Queued | TransferStates.Remotely, endedMinutesAgo: null, filename: file.Filename, username: username, noAutoRetry: file.NoAutoRetry);
                    if (file.RequestId is { } requestId)
                    {
                        // a further attempt of an existing request
                        attempt.RequestId = requestId;
                        await using var context = new TransfersDbContext(transfersOptions);
                        context.Transfers.Add(attempt);
                        await context.SaveChangesAsync();
                    }
                    else
                    {
                        await AddRequestAsync(itemId, DownloadRequestState.Active, attempt);
                    }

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
