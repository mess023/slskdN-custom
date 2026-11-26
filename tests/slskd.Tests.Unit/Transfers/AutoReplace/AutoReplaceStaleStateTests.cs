// <copyright file="AutoReplaceStaleStateTests.cs" company="slskdN Team">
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
using SearchModel = slskd.Search.Search;
using SlskdOptions = slskd.Options;
using SlskdTransfer = slskd.Transfers.Transfer;

// R2 and R6 of the review: a replacement must act on the download as it is now, and must not lose it.
public class AutoReplaceStaleStateTests
{
    private const TransferStates QueuedRemotely = TransferStates.Queued | TransferStates.Remotely;

    [Fact]
    public async Task ProcessStuckDownloadsAsync_DownloadThatCameInDuringTheCycle_IsNotWrittenBack()
    {
        // R2: the cycle reads its candidates first and then searches for minutes. Writing the old row back would put
        // a download that has come in since back on "Queued, Remotely", with its file name gone.
        var snapshot = Stuck(QueuedRemotely);
        var current = Copy(snapshot, TransferStates.Completed | TransferStates.Succeeded, localFilename: "/downloads/Artist - Track.flac");
        var downloads = Downloads(snapshot, current);
        using var service = CreateService(downloads);

        var result = await service.ProcessStuckDownloadsAsync(new AutoReplaceRequest { Threshold = 40 });

        Assert.Equal(1, result.Skipped);
        downloads.Verify(d => d.Update(It.IsAny<SlskdTransfer>()), Times.Never);
        downloads.Verify(d => d.TryCancel(It.IsAny<Guid>()), Times.Never);
        Assert.Equal("/downloads/Artist - Track.flac", current.LocalFilename);
    }

    [Fact]
    public async Task ProcessStuckDownloadsAsync_AttemptIsCountedOnTheCurrentRow()
    {
        var snapshot = Stuck(TransferStates.Completed | TransferStates.TimedOut);
        var current = Copy(snapshot, snapshot.State, localFilename: null);
        current.BytesTransferred = 12345; // changed since the snapshot, must survive
        var downloads = Downloads(snapshot, current);
        SlskdTransfer? written = null;
        downloads.Setup(d => d.Update(It.IsAny<SlskdTransfer>())).Callback<SlskdTransfer>(t => written = t);
        using var service = CreateService(downloads);

        await service.ProcessStuckDownloadsAsync(new AutoReplaceRequest { Threshold = 40 });

        Assert.Same(current, written);
        Assert.Equal(1, written!.AutoReplaceAttempts);
        Assert.Equal(12345, written.BytesTransferred);
    }

    [Theory]
    [InlineData(TransferStates.InProgress)]
    [InlineData(TransferStates.Completed | TransferStates.Succeeded)]
    [InlineData(TransferStates.Queued | TransferStates.Locally)]
    public async Task ReplaceDownloadAsync_DownloadThatIsNoLongerStuck_IsNotCancelled(TransferStates now)
    {
        var current = Copy(Stuck(QueuedRemotely), now, localFilename: null);
        var downloads = new Mock<IDownloadService>();
        downloads.Setup(d => d.Find(It.IsAny<Expression<Func<SlskdTransfer, bool>>>())).Returns(current);
        using var service = CreateService(downloads);

        Assert.False(await service.ReplaceDownloadAsync(Replacement(current)));
        downloads.Verify(d => d.TryCancel(It.IsAny<Guid>()), Times.Never);
        downloads.Verify(d => d.EnqueueAsync(It.IsAny<string>(), It.IsAny<IEnumerable<DownloadEnqueueRequest>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ReplaceDownloadAsync_CancellationThatTakesLonger_StillGetsItsReplacement()
    {
        // R6: the original was cancelled but had not ended within the wait. Nothing retries a cancelled download,
        // so without the follow-up it was simply lost.
        var original = Stuck(QueuedRemotely);
        var cancelled = false;
        var looksAfterCancel = 0;
        var downloads = new Mock<IDownloadService>();
        downloads.Setup(d => d.TryCancel(original.Id)).Returns(true).Callback(() => cancelled = true);
        downloads
            .Setup(d => d.Find(It.IsAny<Expression<Func<SlskdTransfer, bool>>>()))
            .Returns(() =>
            {
                // still queued for the first few looks after the cancel, i.e. past the (shortened) settle time
                if (cancelled && ++looksAfterCancel > 8)
                {
                    original.State = TransferStates.Completed | TransferStates.Cancelled;
                }

                return original;
            });
        var enqueued = new TaskCompletionSource<DownloadEnqueueRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        downloads
            .Setup(d => d.EnqueueAsync("fast-peer", It.IsAny<IEnumerable<DownloadEnqueueRequest>>(), It.IsAny<CancellationToken>()))
            .Callback<string, IEnumerable<DownloadEnqueueRequest>, CancellationToken>((_, files, _) => enqueued.TrySetResult(files.Single()))
            .ReturnsAsync((new List<SlskdTransfer> { new() }, new List<string>()));

        using var service = CreateService(downloads, cancelSettleTimeout: TimeSpan.FromMilliseconds(300));

        Assert.False(await service.ReplaceDownloadAsync(Replacement(original))); // not enqueued yet...
        var replacement = await enqueued.Task.WaitAsync(TimeSpan.FromSeconds(10)); // ...but it follows
        Assert.Equal(original.RequestId, replacement.RequestId);
        downloads.Verify(d => d.Remove(original.Id, false), Times.Once);
    }

    private static SlskdTransfer Stuck(TransferStates state)
        => new()
        {
            Id = Guid.NewGuid(),
            RequestId = Guid.NewGuid(),
            Username = "slow-peer",
            Direction = TransferDirection.Download,
            Filename = "Artist - Track.flac",
            Size = 1000,
            RequestedAt = DateTime.UtcNow.AddHours(-14),
            EnqueuedAt = DateTime.UtcNow.AddHours(-13),
            State = state,
        };

    private static SlskdTransfer Copy(SlskdTransfer source, TransferStates state, string? localFilename)
        => new()
        {
            Id = source.Id,
            RequestId = source.RequestId,
            Username = source.Username,
            Direction = source.Direction,
            Filename = source.Filename,
            Size = source.Size,
            RequestedAt = source.RequestedAt,
            EnqueuedAt = source.EnqueuedAt,
            State = state,
            LocalFilename = localFilename,
        };

    private static ReplaceDownloadRequest Replacement(SlskdTransfer original)
        => new()
        {
            OriginalId = original.Id.ToString(),
            OriginalUsername = original.Username,
            NewUsername = "fast-peer",
            NewFilename = original.Filename,
            NewSize = original.Size,
        };

    // The cycle's list returns the snapshot; Find returns the row as it is now.
    private static Mock<IDownloadService> Downloads(SlskdTransfer snapshot, SlskdTransfer current)
    {
        var downloads = new Mock<IDownloadService>();
        downloads
            .Setup(d => d.List(It.IsAny<Expression<Func<SlskdTransfer, bool>>>(), It.IsAny<bool>()))
            .Returns((Expression<Func<SlskdTransfer, bool>> expression, bool _) => new[] { snapshot }.Where(expression.Compile()).ToList());
        downloads.Setup(d => d.Find(It.IsAny<Expression<Func<SlskdTransfer, bool>>>())).Returns(current);
        return downloads;
    }

    private static AutoReplaceService CreateService(Mock<IDownloadService> downloads, TimeSpan? cancelSettleTimeout = null)
    {
        var transfers = new Mock<ITransferService>();
        transfers.SetupGet(service => service.Downloads).Returns(downloads.Object);

        var searchService = new Mock<ISearchService>();
        searchService
            .Setup(s => s.StartAsync(It.IsAny<Guid>(), It.IsAny<SearchQuery>(), It.IsAny<SearchScope>(), It.IsAny<SearchOptions>(), It.IsAny<List<string>>(), It.IsAny<string>(), It.IsAny<Guid?>()))
            .ReturnsAsync(new SearchModel { State = SearchStates.Completed });
        searchService
            .Setup(s => s.FindAsync(It.IsAny<Expression<Func<SearchModel, bool>>>(), It.IsAny<bool>()))
            .ReturnsAsync(new SearchModel { State = SearchStates.Completed, Responses = Array.Empty<Response>() });

        var options = new Mock<IOptionsMonitor<SlskdOptions>>();
        options.SetupGet(monitor => monitor.CurrentValue).Returns(new SlskdOptions
        {
            AutoReplace = new SlskdOptions.AutoReplaceOptions { MaxRetries = 3, QueueTimeoutHours = 12 },
        });

        return new AutoReplaceService(
            transfers.Object,
            searchService.Object,
            Mock.Of<ISoulseekClient>(),
            options.Object,
            Mock.Of<ISourceRankingService>(),
            searchCompletionTimeout: TimeSpan.FromMilliseconds(10),
            searchPollInterval: TimeSpan.FromMilliseconds(1),
            minimumSearchInterval: TimeSpan.Zero)
        {
            CancelSettleTimeout = cancelSettleTimeout ?? TimeSpan.FromSeconds(10),
            CancelFollowUpTimeout = TimeSpan.FromSeconds(10),
        };
    }
}
