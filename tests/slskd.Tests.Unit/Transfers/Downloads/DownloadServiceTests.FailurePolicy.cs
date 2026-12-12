// <copyright file="DownloadServiceTests.FailurePolicy.cs" company="slskdN Team">
//     Copyright (c) slskdN Team. All rights reserved.
// </copyright>
namespace slskd.Tests.Unit.Transfers.Downloads;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Moq;
using slskd.Transfers;
using slskd.Transfers.Downloads;
using Soulseek;
using Xunit;

// A failed download is removed from the list (soft-removed) as soon as it is given up on. A timeout is restarted once
// at the same peer, an unavailable peer for two hours; anything else, and a cancellation, is given up on at once.
public partial class DownloadServiceTests
{
    private const string Offline = "User alice appears to be offline";

    [Theory]
    [InlineData(TransferStates.Errored, "Disk full", true)]
    [InlineData(TransferStates.Rejected, "Transfer rejected: File not shared.", true)]
    [InlineData(TransferStates.Cancelled, "The operation was canceled.", true)]
    [InlineData(TransferStates.Aborted, null, true)]
    [InlineData(TransferStates.Errored, Offline, false)]
    [InlineData(TransferStates.Errored, "Failed to establish a direct or indirect transfer connection", false)]
    [InlineData(TransferStates.Errored, "Transfer rejected: Too many files", true)] // a rejection, also when reported as an error
    [InlineData(TransferStates.TimedOut, "Transfer timed out", false)]
    [InlineData(TransferStates.Errored, "Application shut down", false)]
    public void IsGivenUp_FirstFailure(TransferStates state, string? exception, bool expected)
    {
        var failed = Failed(state, exception, endedMinutesAgo: 0);

        Assert.Equal(expected, DownloadService.IsGivenUp(failed, () => [], restarts: true, DateTime.UtcNow));
    }

    [Theory]
    [InlineData(true, 119, false)]
    [InlineData(true, 121, true)]
    [InlineData(false, 119, false)]
    [InlineData(false, 121, true)]
    public void IsGivenUp_CutShortByAShutdown_IsLeftForARestartForTwoHours(bool restarts, int endedMinutesAgo, bool expected)
    {
        var failed = Failed(TransferStates.Errored, "Application shut down", endedMinutesAgo);

        Assert.Equal(expected, DownloadService.IsGivenUp(failed, () => [], restarts, DateTime.UtcNow));
    }

    [Theory]
    [InlineData(TransferStates.Errored, Offline)]
    [InlineData(TransferStates.TimedOut, "Transfer timed out")]
    public void IsGivenUp_WithoutAutomaticRetries_NothingRestartsIt(TransferStates state, string exception)
        => Assert.True(DownloadService.IsGivenUp(Failed(state, exception, endedMinutesAgo: 0), () => [], restarts: false, DateTime.UtcNow));

    [Fact]
    public void IsGivenUp_SecondTimeout_IsGivenUp()
    {
        var first = Failed(TransferStates.TimedOut, "Transfer timed out", endedMinutesAgo: 20);
        var second = Failed(TransferStates.TimedOut, "Transfer timed out", endedMinutesAgo: 0);

        Assert.True(DownloadService.IsGivenUp(second, () => [first], restarts: true, DateTime.UtcNow));
    }

    [Theory]
    [InlineData(119, false)]
    [InlineData(121, true)]
    public void IsGivenUp_UnavailablePeer_IsRestartedForTwoHoursFromItsFirstFailure(int firstFailedMinutesAgo, bool expected)
    {
        var first = Failed(TransferStates.Errored, Offline, endedMinutesAgo: firstFailedMinutesAgo);
        var restarted = Failed(TransferStates.Errored, "Remote connection closed", endedMinutesAgo: 0);
        restarted.RequestedAt = DateTime.UtcNow.AddMinutes(-15);

        Assert.Equal(expected, DownloadService.IsGivenUp(restarted, () => [first], restarts: true, DateTime.UtcNow));
    }

    [Fact]
    public void IsGivenUp_FailuresFromAnEarlierTimeTheFileWasAskedFor_DoNotCount()
    {
        // asked for again by hand a day later: it starts its own two hours
        var yesterday = Failed(TransferStates.TimedOut, "Transfer timed out", endedMinutesAgo: 24 * 60);
        var today = Failed(TransferStates.TimedOut, "Transfer timed out", endedMinutesAgo: 0);

        Assert.False(DownloadService.IsGivenUp(today, () => [yesterday], restarts: true, DateTime.UtcNow));
    }

    [Theory]
    [InlineData("Disk full", true)]
    [InlineData(Offline, false)]
    public async Task TryFail_RemovesWhatIsGivenUpOn_AndSaysSo(string error, bool expected)
    {
        var (databasePath, options) = await CreateTransfersDatabaseAsync();
        var download = Running(Guid.NewGuid(), "alice", keepWaiting: false);
        await using (var context = new TransfersDbContext(options))
        {
            context.Transfers.Add(download);
            await context.SaveChangesAsync();
        }

        using var service = CreateDownloadService(options, new Mock<ISoulseekClient>());
        var givenUp = new List<slskd.Transfers.Transfer>();
        service.DownloadGivenUp += givenUp.Add;

        try
        {
            Assert.True(service.TryFail(download.Id, new Exception(error)));

            Assert.Equal(expected, Assert.Single(service.List(t => t.Id == download.Id, includeRemoved: true)).Removed);
            Assert.Equal(expected ? 1 : 0, givenUp.Count);
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task TryFail_SecondTimeoutOfTheSameFileAtTheSamePeer_IsRemoved()
    {
        var (databasePath, options) = await CreateTransfersDatabaseAsync();
        var request = CreateRequest(DownloadRequestState.Active);
        var first = Running(request.Id, "alice", keepWaiting: false);
        first.State = TransferStates.Completed | TransferStates.TimedOut;
        first.EndedAt = DateTime.UtcNow.AddMinutes(-20);
        first.Removed = true;
        var second = Running(request.Id, "alice", keepWaiting: false);
        second.RequestedAt = DateTime.UtcNow.AddMinutes(-5);
        await using (var context = new TransfersDbContext(options))
        {
            context.DownloadRequests.Add(request);
            context.Transfers.AddRange(first, second);
            await context.SaveChangesAsync();
        }

        using var service = CreateDownloadService(options, new Mock<ISoulseekClient>());

        try
        {
            service.TryFail(second.Id, new TimeoutException("Transfer timed out"));

            var row = Assert.Single(service.List(t => t.Id == second.Id, includeRemoved: true));
            Assert.Equal(TransferStates.Completed | TransferStates.TimedOut, row.State);
            Assert.True(row.Removed);
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task TryCancelByUser_DownloadEndsAsCancelledByTheUser_AndIsRemoved()
    {
        var (databasePath, options) = await CreateTransfersDatabaseAsync();
        var running = Running(Guid.NewGuid(), "alice", keepWaiting: false);
        var stuck = Running(Guid.NewGuid(), "bob", keepWaiting: false);
        await using (var context = new TransfersDbContext(options))
        {
            context.Transfers.AddRange(running, stuck);
            await context.SaveChangesAsync();
        }

        using var service = CreateDownloadService(options, new Mock<ISoulseekClient>());
        var givenUp = new List<slskd.Transfers.Transfer>();
        service.DownloadGivenUp += givenUp.Add;

        // a running download ends through its token; one that has none is ended right away
        using var token = new CancellationTokenSource();
        var tokens = (ConcurrentDictionary<Guid, CancellationTokenSource>)typeof(DownloadService)
            .GetProperty("CancellationTokens", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(service)!;
        tokens[running.Id] = token;

        try
        {
            Assert.True(service.TryCancelByUser(running.Id));
            Assert.True(token.IsCancellationRequested);
            service.TryFail(running.Id, new OperationCanceledException());

            Assert.True(service.TryCancelByUser(stuck.Id));

            foreach (var id in new[] { running.Id, stuck.Id })
            {
                var row = Assert.Single(service.List(t => t.Id == id, includeRemoved: true));
                Assert.Equal(TransferStates.Completed | TransferStates.Cancelled, row.State);
                Assert.Equal(DownloadService.CancelledByUserMessage, row.Exception);
                Assert.True(row.Removed);
            }

            Assert.Equal(2, givenUp.Count);
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task TryCancel_ByTheSystem_IsRemovedButNotMarkedAsTheUsers()
    {
        var (databasePath, options) = await CreateTransfersDatabaseAsync();
        var stuck = Running(Guid.NewGuid(), "bob", keepWaiting: false);
        var finished = Running(Guid.NewGuid(), "carol", keepWaiting: false);
        finished.State = TransferStates.Completed | TransferStates.Succeeded;
        await using (var context = new TransfersDbContext(options))
        {
            context.Transfers.AddRange(stuck, finished);
            await context.SaveChangesAsync();
        }

        using var service = CreateDownloadService(options, new Mock<ISoulseekClient>());

        try
        {
            // a cancel of the user that came too late leaves nothing behind for a later cancel by the system
            Assert.False(service.TryCancelByUser(finished.Id));
            finished.State = TransferStates.Queued | TransferStates.Remotely;
            service.Update(finished);

            Assert.True(service.TryCancel(stuck.Id));
            Assert.True(service.TryCancel(finished.Id));

            foreach (var id in new[] { stuck.Id, finished.Id })
            {
                var row = Assert.Single(service.List(t => t.Id == id, includeRemoved: true));
                Assert.NotEqual(DownloadService.CancelledByUserMessage, row.Exception);
                Assert.True(row.Removed);
            }
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task Update_FromAStaleCopy_DoesNotBringBackARemovedDownload()
    {
        var (databasePath, options) = await CreateTransfersDatabaseAsync();
        var download = Running(Guid.NewGuid(), "alice", keepWaiting: false);
        await using (var context = new TransfersDbContext(options))
        {
            context.Transfers.Add(download);
            await context.SaveChangesAsync();
        }

        using var service = CreateDownloadService(options, new Mock<ISoulseekClient>());

        try
        {
            var stale = service.Find(t => t.Id == download.Id)!;
            service.TryFail(download.Id, new Exception("Disk full"));

            stale.BytesTransferred = 42;
            service.Update(stale);

            var row = Assert.Single(service.List(t => t.Id == download.Id, includeRemoved: true));
            Assert.True(row.Removed);
            Assert.Equal(42, row.BytesTransferred);
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task RemoveGivenUpDownloads_RemovesWhatRanOutOfRestarts_AndLeavesTheRest()
    {
        var (databasePath, options) = await CreateTransfersDatabaseAsync();
        var request = CreateRequest(DownloadRequestState.Active);

        var legacy = CreateFailedDownload("erin", "old.flac", DateTime.UtcNow.AddDays(-1)); // from before this rule
        var fresh = CreateFailedDownload("alice", "fresh.flac", DateTime.UtcNow.AddMinutes(-30));
        fresh.Exception = Offline;
        var firstAttempt = CreateFailedDownload("bob", "long.flac", DateTime.UtcNow.AddMinutes(-125));
        firstAttempt.Exception = "User bob appears to be offline";
        firstAttempt.RequestId = request.Id;
        firstAttempt.Removed = true;
        var lastAttempt = CreateFailedDownload("bob", "long.flac", DateTime.UtcNow.AddMinutes(-5));
        lastAttempt.Exception = "User bob appears to be offline";
        lastAttempt.RequestId = request.Id;
        var shutdown = CreateFailedDownload("dave", "cut.flac", DateTime.UtcNow.AddMinutes(-30));
        shutdown.Exception = "Application shut down";
        await using (var context = new TransfersDbContext(options))
        {
            context.DownloadRequests.Add(request);
            context.Transfers.AddRange(legacy, fresh, firstAttempt, lastAttempt, shutdown);
            await context.SaveChangesAsync();
        }

        using var service = CreateDownloadService(options, new Mock<ISoulseekClient>());
        var givenUp = new List<Guid>();
        service.DownloadGivenUp += transfer => givenUp.Add(transfer.Id);

        try
        {
            Assert.Equal(2, service.RemoveGivenUpDownloads());

            Assert.Equal(new[] { legacy.Id, lastAttempt.Id }.OrderBy(id => id), givenUp.OrderBy(id => id));
            Assert.Equal(
                new[] { fresh.Id, shutdown.Id }.OrderBy(id => id),
                service.List(t => true).Select(t => t.Id).OrderBy(id => id));
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task AutoRetry_RestartsAtTheSamePeerOnly_KeepingTheWishlistMark_AndMayRunNextToADownloadThatKeepsWaiting()
    {
        var failed = CreateFailedDownload("alice", @"Music	rack.flac", DateTime.UtcNow.AddHours(-1));
        failed.RequestId = Guid.NewGuid();
        failed.NoAutoRetry = true;
        failed.Exception = Offline;
        var downloads = new Mock<IDownloadService>();
        downloads
            .Setup(d => d.StreamAutoRetryCandidatesAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .Returns(ToAsyncSequence(new[] { failed }, () => { }));
        downloads
            .Setup(d => d.EnqueueAsync(It.IsAny<string>(), It.IsAny<IEnumerable<DownloadEnqueueRequest>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((new List<slskd.Transfers.Transfer>(), new List<string>()));
        using var service = new DownloadAutoRetryService(downloads.Object, Mock.Of<ISoulseekClient>(), new TestOptionsMonitor<slskd.Options>(new slskd.Options()));

        await service.RetryFailedDownloadsAsync(new slskd.Options.GlobalOptions.GlobalDownloadOptions.AutoRetryOptions(), CancellationToken.None);

        downloads.Verify(
            d => d.EnqueueAsync(
                "alice",
                It.Is<IEnumerable<DownloadEnqueueRequest>>(files =>
                    files.Single().Filename == failed.Filename &&
                    files.Single().RequestId == failed.RequestId &&
                    files.Single().NoAutoRetry &&
                    files.Single().BesideWaiting),
                It.IsAny<CancellationToken>()),
            Times.Once);
        downloads.Verify(
            d => d.EnqueueAsync(It.Is<string>(username => username != "alice"), It.IsAny<IEnumerable<DownloadEnqueueRequest>>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    private static slskd.Transfers.Transfer Failed(TransferStates state, string? exception, int endedMinutesAgo)
        => new()
        {
            Id = Guid.NewGuid(),
            Username = "alice",
            Direction = TransferDirection.Download,
            Filename = @"Music\track.flac",
            RequestedAt = DateTime.UtcNow.AddMinutes(-endedMinutesAgo - 5),
            EndedAt = DateTime.UtcNow.AddMinutes(-endedMinutesAgo),
            State = TransferStates.Completed | state,
            Exception = exception,
        };
}
