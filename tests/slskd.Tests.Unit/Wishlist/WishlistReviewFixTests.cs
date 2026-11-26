// <copyright file="WishlistReviewFixTests.cs" company="slskdN Team">
//     Copyright (c) slskdN Team. All rights reserved.
// </copyright>
namespace slskd.Tests.Unit.Wishlist;

using System.Data.Common;
using System.Linq.Expressions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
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

// R3, R4 and R7 of the review of the download fixes.
public sealed class WishlistReviewFixTests : IDisposable
{
    private const string Track = @"Music\Artist - Title.flac";

    private readonly SqliteConnection wishlistConnection = new("Data Source=:memory:");
    private readonly SqliteConnection transfersConnection = new("Data Source=:memory:");
    private readonly DbContextOptions<WishlistDbContext> wishlistOptions;
    private readonly DbContextOptions<TransfersDbContext> transfersOptions;
    private readonly Mock<ISearchService> searches = new();
    private readonly Mock<IDownloadService> downloads = new();
    private readonly Mock<IShareService> shares = new();
    private readonly List<(string Username, string Filename)> queued = [];

    public WishlistReviewFixTests()
    {
        wishlistConnection.Open();
        transfersConnection.Open();
        wishlistOptions = new DbContextOptionsBuilder<WishlistDbContext>().UseSqlite(wishlistConnection).Options;
        transfersOptions = new DbContextOptionsBuilder<TransfersDbContext>().UseSqlite(transfersConnection).Options;
        using (var wishlist = new WishlistDbContext(wishlistOptions))
        {
            wishlist.Database.EnsureCreated();
        }

        using (var transfers = new TransfersDbContext(transfersOptions))
        {
            transfers.Database.EnsureCreated();
        }

        shares.Setup(s => s.SearchLocalAsync(It.IsAny<SearchQuery>())).ReturnsAsync(Array.Empty<Soulseek.File>());
        downloads
            .Setup(d => d.EnqueueAsync(It.IsAny<string>(), It.IsAny<IEnumerable<DownloadEnqueueRequest>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string username, IEnumerable<DownloadEnqueueRequest> files, CancellationToken _) =>
            {
                queued.AddRange(files.Select(file => (username, file.Filename)));
                return (files.Select(file => new SlskdTransfer { Id = Guid.NewGuid(), Username = username, Filename = file.Filename }).ToList(), new List<string>());
            });
    }

    public void Dispose()
    {
        wishlistConnection.Dispose();
        transfersConnection.Dispose();
    }

    [Fact]
    public async Task RunSearch_SourceThatFailedForThisItemBefore_IsNotTriedAgain()
    {
        // R3: the search finds the same peer and file first every time; it failed, was given up on, and would be
        // downloaded, fail and be given up on again every cycle.
        var itemId = await AddItemAsync();
        await AddRequestAsync(itemId, DownloadRequestState.Failed, Attempt("peer", Track, TransferStates.Completed | TransferStates.Errored));
        SetUpSearchFinding(("peer", Track));

        await CreateService().RunSearchAsync(itemId);

        Assert.Empty(queued);
        Assert.True((await GetItemAsync(itemId)).Enabled);
    }

    [Fact]
    public async Task RunSearch_SourceThatFailedBefore_GivesWayToAnotherSourceOfTheSameTrack()
    {
        var itemId = await AddItemAsync();
        await AddRequestAsync(itemId, DownloadRequestState.Failed, Attempt("peer", Track, TransferStates.Completed | TransferStates.Errored));
        SetUpSearchFinding(("peer", Track), ("other-peer", @"Shared\Artist - Title.flac"));

        await CreateService().RunSearchAsync(itemId);

        Assert.Equal(new[] { ("other-peer", @"Shared\Artist - Title.flac") }, queued);
    }

    [Fact]
    public async Task RunSearch_SourceThatFailedForAnotherItem_IsStillTried()
    {
        var itemId = await AddItemAsync();
        await AddRequestAsync(Guid.NewGuid(), DownloadRequestState.Failed, Attempt("peer", Track, TransferStates.Completed | TransferStates.Errored));
        SetUpSearchFinding(("peer", Track));

        await CreateService().RunSearchAsync(itemId);

        Assert.Equal(new[] { ("peer", Track) }, queued);
    }

    [Theory]
    [InlineData("incomplete")]
    [InlineData("slskd-downloading")]
    public async Task Cycle_SharedCopyWhoseRealPathLiesInAFolderForUnfinishedDownloads_IsNotOwned(string folder)
    {
        // R4: the shared name ("Music\complete\...") shows nothing; the folder lies above the share root.
        var itemId = await AddItemAsync();
        shares
            .Setup(s => s.SearchLocalAsync(It.IsAny<SearchQuery>()))
            .ReturnsAsync(new[] { new Soulseek.File(1, @"Music\complete\Artist - Title.flac", 1000, ".flac") });
        shares
            .Setup(s => s.ResolveFileAsync(It.IsAny<string>()))
            .ReturnsAsync(("local", Path.Combine(Path.GetTempPath(), "share-root", folder, "Music", "complete", "Artist - Title.flac"), 1000L));

        Assert.True(await ShouldSearchAsync(itemId, CreateService()));
        Assert.True((await GetItemAsync(itemId)).Enabled);
    }

    [Fact]
    public async Task Cycle_SharedCopyWithAnOrdinaryRealPath_IsStillOwned()
    {
        var itemId = await AddItemAsync();
        shares
            .Setup(s => s.SearchLocalAsync(It.IsAny<SearchQuery>()))
            .ReturnsAsync(new[] { new Soulseek.File(1, @"Music\complete\Artist - Title.flac", 1000, ".flac") });
        shares
            .Setup(s => s.ResolveFileAsync(It.IsAny<string>()))
            .ReturnsAsync(("local", Path.Combine(Path.GetTempPath(), "share-root", "Music", "complete", "Artist - Title.flac"), 1000L));

        Assert.False(await ShouldSearchAsync(itemId, CreateService()));
    }

    [Fact]
    public async Task Cycle_RetryQueuedWhileTheItemDecidesToGiveUp_KeepsTheRequestOpen()
    {
        // R7: the item reads "nothing running, failed long ago" and closes the request a moment later. When auto-retry
        // queues a new attempt in between, closing the request would let that attempt run while the item searches
        // for (and downloads) the track again.
        var itemId = await AddItemAsync();
        var requestId = await AddRequestAsync(itemId, DownloadRequestState.Active, Attempt("peer", Track, TransferStates.Completed | TransferStates.Errored, endedMinutesAgo: 180));

        var interceptor = new InsertBeforeGiveUp(() =>
        {
            using var context = new TransfersDbContext(transfersOptions);
            var retry = Attempt("other-peer", @"Shared\Artist - Title.flac", TransferStates.Queued | TransferStates.Remotely, endedMinutesAgo: null);
            retry.RequestId = requestId;
            context.Transfers.Add(retry);
            context.SaveChanges();
        });
        var interceptedOptions = new DbContextOptionsBuilder<TransfersDbContext>().UseSqlite(transfersConnection).AddInterceptors(interceptor).Options;
        var service = CreateService(new Factory<TransfersDbContext>(() => new TransfersDbContext(interceptedOptions)));

        Assert.False(await ShouldSearchAsync(itemId, service));
        Assert.True(interceptor.Fired);

        await using var verification = new TransfersDbContext(transfersOptions);
        Assert.Equal(DownloadRequestState.Active, (await verification.DownloadRequests.SingleAsync(r => r.Id == requestId)).State);
    }

    private static SlskdTransfer Attempt(string username, string filename, TransferStates state, int? endedMinutesAgo = 120)
        => new()
        {
            Id = Guid.NewGuid(),
            Username = username,
            Direction = TransferDirection.Download,
            Filename = filename,
            Size = 1000,
            RequestedAt = DateTime.UtcNow.AddMinutes(-(endedMinutesAgo ?? 0) - 1),
            EndedAt = endedMinutesAgo.HasValue ? DateTime.UtcNow.AddMinutes(-endedMinutesAgo.Value) : null,
            State = state,
        };

    private WishlistService CreateService(IDbContextFactory<TransfersDbContext>? transfersFactory = null)
    {
        var ranking = new Mock<ISourceRankingService>();
        ranking
            .Setup(r => r.RankSourcesAsync(It.IsAny<IEnumerable<SourceCandidate>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<SourceCandidate> candidates, CancellationToken _) => candidates
                .Select(c => new RankedSource { Username = c.Username, Filename = c.Filename, Size = c.Size, SmartScore = 1 })
                .ToList());

        return new WishlistService(
            new Factory<WishlistDbContext>(() => new WishlistDbContext(wishlistOptions)),
            transfersFactory ?? new Factory<TransfersDbContext>(() => new TransfersDbContext(transfersOptions)),
            searches.Object,
            Mock.Of<ISoulseekClient>(),
            new TestOptionsMonitor<slskd.Options>(new slskd.Options { Wishlist = new slskd.Options.WishlistOptions { MaxDownloads = 1 } }),
            ranking.Object,
            downloads.Object,
            userBlockService: null,
            shareService: shares.Object);
    }

    private async Task<bool> ShouldSearchAsync(Guid itemId, WishlistService service)
    {
        await using var context = new WishlistDbContext(wishlistOptions);
        var item = await context.WishlistItems.SingleAsync(candidate => candidate.Id == itemId);
        return await service.ShouldSearchInCycleAsync(item, context, CancellationToken.None);
    }

    private async Task<Guid> AddItemAsync()
    {
        var item = new WishlistItem { Id = Guid.NewGuid(), SearchText = "artist title", Enabled = true, AutoDownload = true, MaxResults = 25 };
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

    private async Task<Guid> AddRequestAsync(Guid wishlistItemId, DownloadRequestState state, params SlskdTransfer[] attempts)
    {
        var request = new DownloadRequest
        {
            Id = Guid.NewGuid(),
            Name = "Artist - Title.flac",
            OriginalFilename = Track,
            State = state,
            CreatedAt = DateTime.UtcNow.AddHours(-4),
            WishlistItemId = wishlistItemId,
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

    private void SetUpSearchFinding(params (string Username, string Filename)[] results)
    {
        searches
            .Setup(s => s.StartAsync(It.IsAny<Guid>(), It.IsAny<SearchQuery>(), It.IsAny<SearchScope>(), It.IsAny<SearchOptions>(), It.IsAny<List<string>>(), It.IsAny<string>(), It.IsAny<Guid?>()))
            .ReturnsAsync(new SlskdSearch { State = SearchStates.Requested });
        searches
            .Setup(s => s.FindAsync(It.IsAny<Expression<Func<SlskdSearch, bool>>>(), It.IsAny<bool>()))
            .ReturnsAsync(new SlskdSearch
            {
                State = SearchStates.Completed,
                ResponseCount = results.Length,
                FileCount = results.Length,
                Responses = results
                    .Select(result => new SearchResponse
                    {
                        Username = result.Username,
                        HasFreeUploadSlot = true,
                        FileCount = 1,
                        Files = new List<SearchFile> { new() { Filename = result.Filename, Size = 1000, Extension = "flac" } },
                    })
                    .ToList(),
            });
    }

    // Runs an action once, right before the statement that closes download requests.
    private sealed class InsertBeforeGiveUp(Action action) : DbCommandInterceptor
    {
        public bool Fired { get; private set; }

        public override InterceptionResult<int> NonQueryExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
        {
            Fire(command);
            return result;
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Fire(command);
            return ValueTask.FromResult(result);
        }

        private void Fire(DbCommand command)
        {
            if (!Fired && command.CommandText.TrimStart().StartsWith("UPDATE", StringComparison.OrdinalIgnoreCase) &&
                command.CommandText.Contains("DownloadRequests", StringComparison.Ordinal))
            {
                Fired = true;
                action();
            }
        }
    }

    private sealed class Factory<TContext>(Func<TContext> create) : IDbContextFactory<TContext>
        where TContext : DbContext
    {
        public TContext CreateDbContext() => create();
    }
}
