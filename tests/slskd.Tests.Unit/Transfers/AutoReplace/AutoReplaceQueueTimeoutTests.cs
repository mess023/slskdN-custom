// <copyright file="AutoReplaceQueueTimeoutTests.cs" company="slskdN Team">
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
using SlskdOptions = slskd.Options;
using SlskdTransfer = slskd.Transfers.Transfer;

// A download that waits in a peer's queue for longer than auto_replace.queue_timeout_hours is treated as stuck.
public class AutoReplaceQueueTimeoutTests
{
    private const TransferStates QueuedRemotely = TransferStates.Queued | TransferStates.Remotely;
    private const string Shutdown = "Application shut down";

    [Fact]
    public void GetStuckDownloads_IncludesDownloadsThatWaitedInAPeersQueueLongerThanTheTimeout()
    {
        var hanger = Queued("slow-peer", hoursAgo: 13);
        var recent = Queued("busy-peer", hoursAgo: 2);
        var failed = new SlskdTransfer { Id = Guid.NewGuid(), Username = "gone", Filename = "Artist - Other.flac", State = TransferStates.Completed | TransferStates.Errored };
        using var service = CreateService(queueTimeoutHours: 12, out _, failed, hanger, recent);

        var stuck = service.GetStuckDownloads().Select(download => download.Id).ToList();

        Assert.Equal(new[] { failed.Id, hanger.Id }, stuck);
    }

    [Fact]
    public void GetStuckDownloads_LeavesDownloadsAloneWhoseOwnerTriesTheNextSourceItself()
    {
        // a track-mode wishlist item follows up its own downloads, failed or waiting
        var hanger = Queued("slow-peer", hoursAgo: 13);
        hanger.NoAutoRetry = true;
        var failed = new SlskdTransfer { Id = Guid.NewGuid(), Username = "gone", Filename = "Artist - Other.flac", State = TransferStates.Completed | TransferStates.Errored, NoAutoRetry = true };
        using var service = CreateService(queueTimeoutHours: 12, out _, failed, hanger);

        Assert.Empty(service.GetStuckDownloads());
    }

    [Fact]
    public void GetStuckDownloads_WithTimeoutZero_NeverTreatsAQueuedDownloadAsStuck()
    {
        var hanger = Queued("slow-peer", hoursAgo: 500);
        using var service = CreateService(queueTimeoutHours: 0, out _, hanger);

        Assert.Empty(service.GetStuckDownloads());
    }

    [Fact]
    public void GetStuckDownloads_CountsTheWaitAtAPeerAcrossRestarts()
    {
        // Every restart ends the attempt and auto-retry queues a new one with the same peer. Measured on the current
        // attempt alone, the wait would start over each time and the timeout would never be reached.
        var requestId = Guid.NewGuid();
        var first = Ended("slow-peer", requestId, requestedHoursAgo: 40, Shutdown);
        var second = Ended("slow-peer", requestId, requestedHoursAgo: 20, Shutdown);
        var current = Queued("slow-peer", hoursAgo: 1, requestId);
        using var service = CreateService(queueTimeoutHours: 12, out _, first, second, current);

        Assert.Equal(current.Id, Assert.Single(service.GetStuckDownloads()).Id);
    }

    [Fact]
    public void GetStuckDownloads_TimeSpentOnlyInTheLocalBatchDoesNotCount()
    {
        // R1: file 451 of a large discography waited here, Queued, Locally, until a restart ended it; it never stood in
        // the peer's queue (no EnqueuedAt). The new attempt was queued at the peer an hour ago: nothing is due yet.
        var requestId = Guid.NewGuid();
        var waitedLocally = Ended("slow-peer", requestId, requestedHoursAgo: 40, Shutdown);
        waitedLocally.EnqueuedAt = null;
        var current = Queued("slow-peer", hoursAgo: 1, requestId);
        using var service = CreateService(queueTimeoutHours: 12, out _, waitedLocally, current);

        Assert.Empty(service.GetStuckDownloads());
    }

    [Theory]
    [InlineData(TransferStates.InProgress, null)]
    [InlineData(TransferStates.Completed | TransferStates.Succeeded, 30)]
    public void GetStuckDownloads_PeerThatIsDeliveringOtherFilesToUs_IsNotTimedOut(TransferStates otherState, int? otherEndedMinutesAgo)
    {
        // R1: the rest of an album waits in the peer's queue while the peer sends us its files one by one.
        var waiting = Queued("busy-peer", hoursAgo: 13);
        var other = new SlskdTransfer
        {
            Id = Guid.NewGuid(),
            Username = "busy-peer",
            Direction = TransferDirection.Download,
            Filename = "Artist - Other Track.flac",
            RequestedAt = DateTime.UtcNow.AddHours(-14),
            EndedAt = otherEndedMinutesAgo.HasValue ? DateTime.UtcNow.AddMinutes(-otherEndedMinutesAgo.Value) : null,
            State = otherState,
        };
        using var service = CreateService(queueTimeoutHours: 12, out _, waiting, other);

        Assert.Empty(service.GetStuckDownloads());
    }

    [Fact]
    public void GetStuckDownloads_PeerThatDeliveredLongAgo_DoesNotProtectAWaitingDownload()
    {
        var waiting = Queued("slow-peer", hoursAgo: 13);
        var old = new SlskdTransfer
        {
            Id = Guid.NewGuid(),
            Username = "slow-peer",
            Direction = TransferDirection.Download,
            Filename = "Artist - Other Track.flac",
            RequestedAt = DateTime.UtcNow.AddHours(-14),
            EndedAt = DateTime.UtcNow.AddHours(-5),
            State = TransferStates.Completed | TransferStates.Succeeded,
        };
        using var service = CreateService(queueTimeoutHours: 12, out _, waiting, old);

        Assert.Equal(waiting.Id, Assert.Single(service.GetStuckDownloads()).Id);
    }

    [Fact]
    public void GetStuckDownloads_AReplacementAtAnotherPeerStartsANewWait()
    {
        var requestId = Guid.NewGuid();
        var before = Ended("slow-peer", requestId, requestedHoursAgo: 40, "Operation cancelled");
        var replacement = Queued("fast-peer", hoursAgo: 1, requestId);
        using var service = CreateService(queueTimeoutHours: 12, out _, before, replacement);

        Assert.Empty(service.GetStuckDownloads());
    }

    [Fact]
    public void GetStuckDownloads_AttemptsCutShortByARestartOrAFullQueueDoNotUseUpTheReplacementBudget()
    {
        var restarted = Guid.NewGuid();
        var reallyFailed = Guid.NewGuid();
        var records = new List<SlskdTransfer>();

        // six attempts, five of which only ended because the application restarted or the peer's queue was full
        records.AddRange(Enumerable.Range(2, 4).Select(hours => Ended("slow-peer", restarted, requestedHoursAgo: hours * 20, Shutdown)));
        records.Add(Ended("slow-peer", restarted, requestedHoursAgo: 30, "Transfer rejected: Too many files"));
        var waiting = Queued("slow-peer", hoursAgo: 13, restarted);
        records.Add(waiting);

        // six attempts that each failed for real: the budget of three replacements is spent
        records.AddRange(Enumerable.Range(2, 5).Select(hours => Ended("gone", reallyFailed, requestedHoursAgo: hours * 20, "User gone appears to be offline")));
        var exhausted = Ended("gone", reallyFailed, requestedHoursAgo: 13, "User gone appears to be offline", removed: false);
        records.Add(exhausted);

        using var service = CreateService(queueTimeoutHours: 12, out _, records.ToArray());

        Assert.Equal(waiting.Id, Assert.Single(service.GetStuckDownloads()).Id);
    }

    [Theory]
    [InlineData(11, 0, false)] // not yet
    [InlineData(12, 0, true)] // first look after one timeout
    [InlineData(23, 1, false)] // one search spent: wait a second period
    [InlineData(24, 1, true)]
    [InlineData(35, 2, false)]
    [InlineData(36, 2, true)]
    public void IsQueueTimeoutDue_SpreadsTheSearchesOverOneTimeoutPeriodEach(int hoursWaited, int searchesSpent, bool expected)
    {
        var now = new DateTime(2026, 11, 17, 12, 0, 0, DateTimeKind.Utc);

        Assert.Equal(expected, AutoReplaceService.IsQueueTimeoutDue(now.AddHours(-hoursWaited), searchesSpent, timeoutHours: 12, now));
    }

    [Fact]
    public async Task ReplaceDownloadAsync_WaitsForACancelledQueuedDownloadToEndBeforeEnqueueingTheReplacement()
    {
        var original = Queued("slow-peer", hoursAgo: 13, Guid.NewGuid());
        var order = new List<string>();
        var findCalls = 0;
        using var service = CreateService(queueTimeoutHours: 12, out var downloads, original);
        downloads.Setup(d => d.TryCancel(original.Id)).Returns(true).Callback(() => order.Add("cancel"));
        downloads
            .Setup(d => d.Find(It.IsAny<Expression<Func<SlskdTransfer, bool>>>()))
            .Returns(() =>
            {
                // the cancellation takes a moment to reach the record: still queued on the first two looks after it
                if (order.Contains("cancel") && ++findCalls > 2)
                {
                    original.State = TransferStates.Completed | TransferStates.Cancelled;
                }

                return original;
            });
        downloads.Setup(d => d.Remove(original.Id, false)).Callback(() =>
        {
            Assert.True(original.State.HasFlag(TransferStates.Completed), "removed before the cancelled download had ended");
            order.Add("remove");
        });
        downloads
            .Setup(d => d.EnqueueAsync("fast-peer", It.IsAny<IEnumerable<DownloadEnqueueRequest>>(), It.IsAny<CancellationToken>()))
            .Callback(() => order.Add("enqueue"))
            .ReturnsAsync((new List<SlskdTransfer> { new() }, new List<string>()));

        var replaced = await service.ReplaceDownloadAsync(new ReplaceDownloadRequest
        {
            OriginalId = original.Id.ToString(),
            OriginalUsername = original.Username,
            NewUsername = "fast-peer",
            NewFilename = original.Filename,
            NewSize = original.Size,
        });

        Assert.True(replaced);
        Assert.Equal(new[] { "cancel", "remove", "enqueue" }, order);
        downloads.Verify(
            d => d.EnqueueAsync(
                "fast-peer",
                It.Is<IEnumerable<DownloadEnqueueRequest>>(files => files.Single().RequestId == original.RequestId),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    private static SlskdTransfer Queued(string username, int hoursAgo, Guid? requestId = null)
        => new()
        {
            Id = Guid.NewGuid(),
            RequestId = requestId,
            Username = username,
            Direction = TransferDirection.Download,
            Filename = "Artist - Track.flac",
            Size = 1234,
            RequestedAt = DateTime.UtcNow.AddHours(-hoursAgo).AddMinutes(-1),
            EnqueuedAt = DateTime.UtcNow.AddHours(-hoursAgo),
            State = QueuedRemotely,
        };

    private static SlskdTransfer Ended(string username, Guid requestId, int requestedHoursAgo, string exception, bool removed = true)
        => new()
        {
            Id = Guid.NewGuid(),
            RequestId = requestId,
            Username = username,
            Direction = TransferDirection.Download,
            Filename = "Artist - Track.flac",
            Size = 1234,
            RequestedAt = DateTime.UtcNow.AddHours(-requestedHoursAgo),
            EnqueuedAt = DateTime.UtcNow.AddHours(-requestedHoursAgo),
            EndedAt = DateTime.UtcNow.AddHours(-requestedHoursAgo + 1),
            State = TransferStates.Completed | TransferStates.Errored,
            Exception = exception,
            Removed = removed,
        };

    // The download service is a mock that applies each query to the given records, like the database would.
    private static AutoReplaceService CreateService(int queueTimeoutHours, out Mock<IDownloadService> downloads, params SlskdTransfer[] records)
    {
        downloads = new Mock<IDownloadService>();
        downloads
            .Setup(service => service.List(It.IsAny<Expression<Func<SlskdTransfer, bool>>>(), It.IsAny<bool>()))
            .Returns((Expression<Func<SlskdTransfer, bool>> expression, bool includeRemoved) =>
                records.Where(expression.Compile()).Where(record => includeRemoved || !record.Removed).ToList());

        var transfers = new Mock<ITransferService>();
        transfers.SetupGet(service => service.Downloads).Returns(downloads.Object);
        var options = new Mock<IOptionsMonitor<SlskdOptions>>();
        options.SetupGet(monitor => monitor.CurrentValue).Returns(new SlskdOptions
        {
            AutoReplace = new SlskdOptions.AutoReplaceOptions { QueueTimeoutHours = queueTimeoutHours },
        });

        return new AutoReplaceService(
            transfers.Object,
            Mock.Of<ISearchService>(),
            Mock.Of<ISoulseekClient>(),
            options.Object,
            Mock.Of<ISourceRankingService>());
    }
}
