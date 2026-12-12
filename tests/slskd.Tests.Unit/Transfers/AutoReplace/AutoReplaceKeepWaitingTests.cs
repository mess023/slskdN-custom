// <copyright file="AutoReplaceKeepWaitingTests.cs" company="slskdN Team">
//     Copyright (c) slskdN Team. All rights reserved.
// </copyright>
namespace slskd.Tests.Unit.Transfers.AutoReplace;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using Moq;
using slskd.Search;
using slskd.Transfers;
using slskd.Transfers.AutoReplace;
using slskd.Transfers.Downloads;
using slskd.Transfers.Ranking;
using Soulseek;
using Xunit;
using SearchFile = slskd.Search.File;
using SearchModel = slskd.Search.Search;
using SlskdOptions = slskd.Options;
using SlskdTransfer = slskd.Transfers.Transfer;

// A download that waits in a peer's queue past the timeout is cancelled, without a search for another source: a
// manual download is moved to another peer by hand only. One marked "keep waiting" stays.
public class AutoReplaceKeepWaitingTests
{
    private const TransferStates QueuedRemotely = TransferStates.Queued | TransferStates.Remotely;

    [Fact]
    public void QueueTimeout_IsTwoHoursByDefault()
        => Assert.Equal(2, new SlskdOptions.AutoReplaceOptions().QueueTimeoutHours);

    [Fact]
    public async Task ProcessStuckDownloadsAsync_WaitingDownload_IsCancelledWithoutASearch()
    {
        // another source exists, but is not looked for
        var waiting = Waiting(hoursAgo: 3);
        var downloads = Downloads(waiting);
        downloads.Setup(d => d.TryCancel(waiting.Id)).Returns(true);
        var searches = new Mock<ISearchService>();
        using var service = CreateService(downloads, alternativeFrom: "fast-peer", searches);

        var result = await service.ProcessStuckDownloadsAsync(new AutoReplaceRequest { Threshold = 40 });

        downloads.Verify(d => d.TryCancel(waiting.Id), Times.Once);
        Assert.Contains("cancelled", Assert.Single(result.Details).Error);
        searches.Verify(
            s => s.StartAsync(It.IsAny<Guid>(), It.IsAny<SearchQuery>(), It.IsAny<SearchScope>(), It.IsAny<SearchOptions>(), It.IsAny<List<string>>(), It.IsAny<string>(), It.IsAny<Guid?>()),
            Times.Never);
        downloads.Verify(d => d.EnqueueAsync(It.IsAny<string>(), It.IsAny<IEnumerable<DownloadEnqueueRequest>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ProcessStuckDownloadsAsync_KeepWaitingDownload_IsLeftAlone()
    {
        var waiting = Waiting(hoursAgo: 30, keepWaiting: true);
        var downloads = Downloads(waiting);
        using var service = CreateService(downloads, alternativeFrom: "fast-peer");

        await service.ProcessStuckDownloadsAsync(new AutoReplaceRequest { Threshold = 40 });

        Assert.Empty(service.GetStuckDownloads());
        downloads.Verify(d => d.TryCancel(It.IsAny<Guid>()), Times.Never);
        downloads.Verify(d => d.EnqueueAsync(It.IsAny<string>(), It.IsAny<IEnumerable<DownloadEnqueueRequest>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)] // the replacement budget is used up: it is still cancelled
    public void GetStuckDownloads_WaitingDownloadIsDueAfterOneTimeoutPeriod_WhateverItsSearches(int searchesSpent)
    {
        // three hours is past one period of two hours, not past two
        var waiting = Waiting(hoursAgo: 3);
        waiting.AutoReplaceAttempts = searchesSpent;
        using var service = CreateService(Downloads(waiting), alternativeFrom: null);

        Assert.Equal(waiting.Id, Assert.Single(service.GetStuckDownloads()).Id);
    }

    [Fact]
    public void CancelTimedOutQueuedDownloads_CancelsWhatWaitedTooLong_ButNotWhatKeepsWaiting()
    {
        var timedOut = Waiting(hoursAgo: 3);
        var recent = Waiting(hoursAgo: 1, username: "busy-peer");
        var keepWaiting = Waiting(hoursAgo: 3, keepWaiting: true, username: "unique-peer");
        var downloads = Downloads(timedOut, recent, keepWaiting);
        downloads.Setup(d => d.Find(It.IsAny<Expression<Func<SlskdTransfer, bool>>>())).Returns(timedOut);
        downloads.Setup(d => d.TryCancel(It.IsAny<Guid>())).Returns(true);
        using var service = CreateService(downloads, alternativeFrom: null);

        Assert.Equal(1, service.CancelTimedOutQueuedDownloads());

        downloads.Verify(d => d.TryCancel(timedOut.Id), Times.Once);
        downloads.Verify(d => d.TryCancel(It.Is<Guid>(id => id != timedOut.Id)), Times.Never);
    }

    private static SlskdTransfer Waiting(int hoursAgo, bool keepWaiting = false, Guid? requestId = null, string username = "slow-peer")
        => new()
        {
            Id = Guid.NewGuid(),
            RequestId = requestId ?? Guid.NewGuid(),
            Username = username,
            Direction = TransferDirection.Download,
            Filename = "Artist - Track.flac",
            Size = 1000,
            RequestedAt = DateTime.UtcNow.AddHours(-hoursAgo).AddMinutes(-1),
            EnqueuedAt = DateTime.UtcNow.AddHours(-hoursAgo),
            State = QueuedRemotely,
            KeepWaiting = keepWaiting,
        };

    // Each query is applied to the given records, like the database would; Find returns the first record as it is now.
    private static Mock<IDownloadService> Downloads(params SlskdTransfer[] records)
    {
        var downloads = new Mock<IDownloadService>();
        downloads
            .Setup(d => d.List(It.IsAny<Expression<Func<SlskdTransfer, bool>>>(), It.IsAny<bool>()))
            .Returns((Expression<Func<SlskdTransfer, bool>> expression, bool _) => records.Where(expression.Compile()).ToList());
        downloads.Setup(d => d.Find(It.IsAny<Expression<Func<SlskdTransfer, bool>>>())).Returns(records[0]);
        return downloads;
    }

    private static AutoReplaceService CreateService(Mock<IDownloadService> downloads, string? alternativeFrom, Mock<ISearchService>? searchService = null)
    {
        var transfers = new Mock<ITransferService>();
        transfers.SetupGet(service => service.Downloads).Returns(downloads.Object);

        var responses = alternativeFrom == null
            ? Array.Empty<Response>()
            : new[]
            {
                new Response
                {
                    Username = alternativeFrom,
                    HasFreeUploadSlot = true,
                    UploadSpeed = 1234,
                    Files = new[] { new SearchFile { Filename = "Artist - Track.flac", Extension = "flac", Size = 1000 } },
                },
            };

        searchService ??= new Mock<ISearchService>();
        searchService
            .Setup(s => s.StartAsync(It.IsAny<Guid>(), It.IsAny<SearchQuery>(), It.IsAny<SearchScope>(), It.IsAny<SearchOptions>(), It.IsAny<List<string>>(), It.IsAny<string>(), It.IsAny<Guid?>()))
            .ReturnsAsync(new SearchModel { State = SearchStates.Completed });
        searchService
            .Setup(s => s.FindAsync(It.IsAny<Expression<Func<SearchModel, bool>>>(), It.IsAny<bool>()))
            .ReturnsAsync(new SearchModel { State = SearchStates.Completed, Responses = responses });

        var ranking = new Mock<ISourceRankingService>();
        ranking
            .Setup(r => r.RankSourcesAsync(It.IsAny<IEnumerable<SourceCandidate>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<SourceCandidate> candidates, CancellationToken _) => candidates.Select(candidate => new RankedSource
            {
                Username = candidate.Username,
                Filename = candidate.Filename,
                Size = candidate.Size,
                HasFreeUploadSlot = candidate.HasFreeUploadSlot,
                QueueLength = candidate.QueueLength,
                UploadSpeed = candidate.UploadSpeed,
                SizeDiffPercent = candidate.SizeDiffPercent,
                SmartScore = 100,
            }));

        var options = new Mock<IOptionsMonitor<SlskdOptions>>();
        options.SetupGet(monitor => monitor.CurrentValue).Returns(new SlskdOptions
        {
            AutoReplace = new SlskdOptions.AutoReplaceOptions { MaxRetries = 3, QueueTimeoutHours = 2 },
        });

        return new AutoReplaceService(
            transfers.Object,
            searchService.Object,
            Mock.Of<ISoulseekClient>(),
            options.Object,
            ranking.Object,
            searchCompletionTimeout: TimeSpan.FromMilliseconds(10),
            searchPollInterval: TimeSpan.FromMilliseconds(1),
            minimumSearchInterval: TimeSpan.Zero)
        {
            CancelSettleTimeout = TimeSpan.FromSeconds(10),
            CancelFollowUpTimeout = TimeSpan.FromSeconds(10),
        };
    }
}
