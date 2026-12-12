// <copyright file="DownloadServiceTests.RetryAndBatch.cs" company="slskdN Team">
//     Copyright (c) slskdN Team. All rights reserved.
// </copyright>
namespace slskd.Tests.Unit.Transfers.Downloads;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Moq;
using slskd.Transfers;
using slskd.Transfers.Downloads;
using Soulseek;
using Xunit;

// One download request, one copy of the file: retries only continue a request that is still open, and a large folder
// goes to a peer in parts.
public partial class DownloadServiceTests
{
    [Fact]
    public async Task StreamAutoRetryCandidatesAsync_SkipsFailedAttemptsOfRequestsThatAreNoLongerOpen()
    {
        var (databasePath, options) = await CreateTransfersDatabaseAsync();
        var now = DateTime.UtcNow;
        var open = CreateRequest(DownloadRequestState.Active);
        var succeeded = CreateRequest(DownloadRequestState.Completed);
        var givenUp = CreateRequest(DownloadRequestState.Failed);
        var stillWanted = CreateFailedDownload("alice", "open.flac", now.AddHours(-3));
        stillWanted.RequestId = open.Id;
        var alreadyIn = CreateFailedDownload("bob", "succeeded.flac", now.AddHours(-3));
        alreadyIn.RequestId = succeeded.Id;
        var abandoned = CreateFailedDownload("carol", "given-up.flac", now.AddHours(-3));
        abandoned.RequestId = givenUp.Id;

        await using (var context = new TransfersDbContext(options))
        {
            context.DownloadRequests.AddRange(open, succeeded, givenUp);
            context.Transfers.AddRange(stillWanted, alreadyIn, abandoned);
            await context.SaveChangesAsync();
        }

        try
        {
            using var service = CreateDownloadService(options, new Mock<ISoulseekClient>());
            var candidates = new List<slskd.Transfers.Transfer>();
            await foreach (var candidate in service.StreamAutoRetryCandidatesAsync(now.AddHours(-1)))
            {
                candidates.Add(candidate);
            }

            // The failure behind a file that has since come in from another peer must never be retried: that is the second copy.
            Assert.Equal(new[] { stillWanted.Id }, candidates.Select(candidate => candidate.Id));
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task StreamAutoRetryCandidatesAsync_AfterOldRowsArePruned_StillSkipsTheFailureBehindASucceededRequest()
    {
        // The retry ceiling counts the rows of a request. Removed rows are deleted after the retention period, the
        // count drops below the ceiling again, and the failure from before the success used to be retried once more.
        var (databasePath, options) = await CreateTransfersDatabaseAsync();
        var now = DateTime.UtcNow;
        var request = CreateRequest(DownloadRequestState.Completed);
        var oldFailure = CreateFailedDownload("alice", @"Music\track.flac", now.AddDays(-9));
        oldFailure.RequestId = request.Id;
        var earlierCopies = Enumerable.Range(0, 4).Select(_ =>
        {
            var copy = CreateFailedDownload("bob", @"Shared\track.flac", now.AddDays(-8));
            copy.RequestId = request.Id;
            copy.State = TransferStates.Completed | TransferStates.Succeeded;
            copy.Removed = true;
            return copy;
        }).ToList();
        var latestCopy = CreateFailedDownload("bob", @"Shared\track.flac", now.AddDays(-1));
        latestCopy.RequestId = request.Id;
        latestCopy.State = TransferStates.Completed | TransferStates.Succeeded;

        await using (var context = new TransfersDbContext(options))
        {
            context.DownloadRequests.Add(request);
            context.Transfers.Add(oldFailure);
            context.Transfers.AddRange(earlierCopies);
            context.Transfers.Add(latestCopy);
            await context.SaveChangesAsync();
            await context.Database.ExecuteSqlInterpolatedAsync($"UPDATE Transfers SET UpdatedAt = {now.AddDays(-8)} WHERE Removed = 1");
        }

        try
        {
            using var service = CreateDownloadService(options, new Mock<ISoulseekClient>());

            // six rows are above the ceiling of five; pruning brings the request back under it
            Assert.Equal(4, service.PruneRemoved(60));
            Assert.Equal(2, service.List(includeRemoved: true).Count);

            var candidates = new List<slskd.Transfers.Transfer>();
            await foreach (var candidate in service.StreamAutoRetryCandidatesAsync(now.AddHours(-1)))
            {
                candidates.Add(candidate);
            }

            Assert.Empty(candidates);
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task StreamAutoRetryCandidatesAsync_AttemptsCutShortByARestartOrAFullQueueDoNotUseUpTheRetries()
    {
        var (databasePath, options) = await CreateTransfersDatabaseAsync();
        var now = DateTime.UtcNow;

        slskd.Transfers.Transfer Attempt(Guid requestId, int hoursAgo, string? exception, bool removed)
        {
            var attempt = CreateFailedDownload("alice", @"Album\07.flac", now.AddHours(-hoursAgo));
            attempt.RequestId = requestId;
            attempt.Exception = exception;
            attempt.Removed = removed;
            return attempt;
        }

        // waited its turn through six restarts and one "queue full": none of that says the source is bad
        var waiting = CreateRequest(DownloadRequestState.Active);
        var waitingAttempts = Enumerable.Range(3, 6).Select(hours => Attempt(waiting.Id, hours, "Application shut down", removed: true)).ToList();
        waitingAttempts.Add(Attempt(waiting.Id, 9, "Transfer rejected: Too many files", removed: true));
        var stillWaiting = Attempt(waiting.Id, 2, "Application shut down", removed: false);

        // failed for real six times: the ceiling of five retries holds
        var broken = CreateRequest(DownloadRequestState.Active);
        var brokenAttempts = Enumerable.Range(3, 5).Select(hours => Attempt(broken.Id, hours, "User alice appears to be offline", removed: true)).ToList();
        var stillBroken = Attempt(broken.Id, 2, "User alice appears to be offline", removed: false);

        await using (var context = new TransfersDbContext(options))
        {
            context.DownloadRequests.AddRange(waiting, broken);
            context.Transfers.AddRange(waitingAttempts);
            context.Transfers.AddRange(brokenAttempts);
            context.Transfers.AddRange(stillWaiting, stillBroken);
            await context.SaveChangesAsync();
        }

        var fiveRetries = new slskd.Options
        {
            Global = new slskd.Options.GlobalOptions
            {
                Download = new slskd.Options.GlobalOptions.GlobalDownloadOptions
                {
                    AutoRetry = new slskd.Options.GlobalOptions.GlobalDownloadOptions.AutoRetryOptions { MaxAttempts = 5 },
                },
            },
        };

        try
        {
            using var service = CreateDownloadService(options, new Mock<ISoulseekClient>(), fiveRetries);
            var candidates = new List<slskd.Transfers.Transfer>();
            await foreach (var candidate in service.StreamAutoRetryCandidatesAsync(now.AddHours(-1)))
            {
                candidates.Add(candidate);
            }

            Assert.Equal(new[] { stillWaiting.Id }, candidates.Select(candidate => candidate.Id));
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task EnqueueAsync_WishlistDownloadOfAFileFetchedForAnotherItem_GetsARequestOfItsOwn()
    {
        var (databasePath, options) = await CreateTransfersDatabaseAsync();
        var otherItem = Guid.NewGuid();
        var thisItem = Guid.NewGuid();
        var otherRequest = new DownloadRequest
        {
            Id = Guid.NewGuid(),
            Name = "track.flac",
            OriginalFilename = @"Music\track.flac",
            State = DownloadRequestState.Completed,
            CreatedAt = DateTime.UtcNow.AddDays(-1),
            WishlistItemId = otherItem,
        };
        var fetched = CreateFailedDownload("alice", @"Music\track.flac", DateTime.UtcNow.AddDays(-1));
        fetched.RequestId = otherRequest.Id;
        fetched.State = TransferStates.Completed | TransferStates.Succeeded;

        await using (var context = new TransfersDbContext(options))
        {
            context.DownloadRequests.Add(otherRequest);
            context.Transfers.Add(fetched);
            await context.SaveChangesAsync();
        }

        var service = CreateDownloadService(options, CreateHangingSoulseekClient());

        try
        {
            var (enqueued, _) = await service.EnqueueAsync(
                "alice",
                new[] { new DownloadEnqueueRequest { Filename = @"Music\track.flac", Size = 1234, WishlistItemId = thisItem } });

            // Under the other item's request this item would never see its download come in, and would keep asking for it.
            var attempt = Assert.Single(enqueued);
            Assert.NotEqual(otherRequest.Id, attempt.RequestId);

            await using var verification = new TransfersDbContext(options);
            var requests = await verification.DownloadRequests.AsNoTracking().ToListAsync();
            Assert.Equal(thisItem, requests.Single(request => request.Id == attempt.RequestId).WishlistItemId);
            Assert.Equal(DownloadRequestState.Completed, requests.Single(request => request.Id == otherRequest.Id).State);
        }
        finally
        {
            await ShutdownAndDeleteDatabaseAsync(service, databasePath);
        }
    }

    [Theory]
    [InlineData(DownloadRequestState.Completed)]
    [InlineData(DownloadRequestState.Failed)]
    [InlineData(DownloadRequestState.Cancelled)]
    public async Task EnqueueAsync_RetryOfARequestThatIsNoLongerOpen_IsRefused(DownloadRequestState state)
    {
        var (databasePath, options) = await CreateTransfersDatabaseAsync();
        var request = CreateRequest(state);
        var oldFailure = CreateFailedDownload("alice", @"Music\track.flac", DateTime.UtcNow.AddDays(-3));
        oldFailure.RequestId = request.Id;

        await using (var context = new TransfersDbContext(options))
        {
            context.DownloadRequests.Add(request);
            context.Transfers.Add(oldFailure);
            await context.SaveChangesAsync();
        }

        var soulseekClient = CreateHangingSoulseekClient();
        var service = CreateDownloadService(options, soulseekClient);

        try
        {
            var (enqueued, failed) = await service.EnqueueAsync(
                "carol",
                new[] { new DownloadEnqueueRequest { Filename = @"Shared\track.flac", Size = 1234, RequestId = request.Id } });

            Assert.Empty(enqueued);
            Assert.Equal(new[] { @"Shared\track.flac" }, failed);
            Assert.Single(service.List(includeRemoved: true));
            soulseekClient.Verify(
                client => client.DownloadAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Func<Task<Stream>>>(), It.IsAny<long>(), It.IsAny<long>(), It.IsAny<int?>(), It.IsAny<TransferOptions>(), It.IsAny<CancellationToken>()),
                Times.Never);
        }
        finally
        {
            await ShutdownAndDeleteDatabaseAsync(service, databasePath);
        }
    }

    [Fact]
    public async Task EnqueueAsync_RetryAndReplacementAtTwoPeersAtOnce_OnlyOneGetsThrough()
    {
        // R8: the per-user lock does not cover two peers. The interceptor holds the first check until the second
        // check has run too (or two seconds have passed), which is the moment both used to see "nothing running".
        var databasePath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        var gate = new PauseFirstRequestCheck(TimeSpan.FromSeconds(2));
        var options = new DbContextOptionsBuilder<TransfersDbContext>()
            .UseSqlite($"Data Source={databasePath};Pooling=False")
            .AddInterceptors(gate)
            .Options;
        var request = CreateRequest(DownloadRequestState.Active);
        var failure = CreateFailedDownload("alice", @"Music\track.flac", DateTime.UtcNow.AddHours(-3));
        failure.RequestId = request.Id;

        await using (var context = new TransfersDbContext(options))
        {
            await context.Database.EnsureCreatedAsync();
            context.DownloadRequests.Add(request);
            context.Transfers.Add(failure);
            await context.SaveChangesAsync();
        }

        var service = CreateDownloadService(options, CreateHangingSoulseekClient());

        try
        {
            var retry = Task.Run(() => service.EnqueueAsync("bob", new[] { new DownloadEnqueueRequest { Filename = @"Shared\track.flac", Size = 1234, RequestId = request.Id } }));
            await gate.FirstArrived.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var replacement = Task.Run(() => service.EnqueueAsync("carol", new[] { new DownloadEnqueueRequest { Filename = @"Stuff\track.flac", Size = 1234, RequestId = request.Id } }));
            var results = await Task.WhenAll(retry, replacement);

            Assert.Equal(1, results.Sum(result => result.Enqueued.Count));
            Assert.Equal(1, results.Sum(result => result.Failed.Count));
        }
        finally
        {
            await ShutdownAndDeleteDatabaseAsync(service, databasePath);
        }
    }

    // Holds the "is an attempt of this request running?" check until both callers have reached it, or until the
    // timeout: without a lock both then see nothing running, with one the second never gets there while the first waits.
    private sealed class PauseFirstRequestCheck(TimeSpan timeout) : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        private readonly CountdownEvent both = new(2);

        public TaskCompletionSource FirstArrived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        // after the check has run: both callers have read "nothing running" before either can write its attempt
        public override System.Data.Common.DbDataReader ReaderExecuted(
            System.Data.Common.DbCommand command,
            Microsoft.EntityFrameworkCore.Diagnostics.CommandExecutedEventData eventData,
            System.Data.Common.DbDataReader result)
        {
            var text = command.CommandText;
            if (text.Contains("EXISTS", StringComparison.Ordinal) &&
                text.Contains("FROM \"Transfers\"", StringComparison.Ordinal) &&
                text.Contains("\"RequestId\"", StringComparison.Ordinal) &&
                !both.IsSet)
            {
                try
                {
                    both.Signal();
                }
                catch (InvalidOperationException)
                {
                    // both arrived already
                }

                FirstArrived.TrySetResult();
                both.Wait(timeout);
            }

            return result;
        }
    }

    [Fact]
    public async Task EnqueueAsync_RetryWhileAnotherAttemptOfTheRequestRuns_IsRefused()
    {
        var (databasePath, options) = await CreateTransfersDatabaseAsync();
        var request = CreateRequest(DownloadRequestState.Active);
        var running = new slskd.Transfers.Transfer
        {
            Id = Guid.NewGuid(),
            RequestId = request.Id,
            Username = "bob",
            Direction = TransferDirection.Download,
            Filename = @"Music\track.flac",
            Size = 1234,
            RequestedAt = DateTime.UtcNow.AddMinutes(-1),
            State = TransferStates.Queued | TransferStates.Remotely,
        };

        await using (var context = new TransfersDbContext(options))
        {
            context.DownloadRequests.Add(request);
            context.Transfers.Add(running);
            await context.SaveChangesAsync();
        }

        var service = CreateDownloadService(options, CreateHangingSoulseekClient());

        try
        {
            var (enqueued, failed) = await service.EnqueueAsync(
                "carol",
                new[] { new DownloadEnqueueRequest { Filename = @"Shared\track.flac", Size = 1234, RequestId = request.Id } });

            Assert.Empty(enqueued);
            Assert.Single(failed);
            Assert.Equal(running.Id, Assert.Single(service.List(includeRemoved: true)).Id);
        }
        finally
        {
            await ShutdownAndDeleteDatabaseAsync(service, databasePath);
        }
    }

    [Fact]
    public async Task EnqueueAsync_RetryFromAnotherPeer_ReplacesEarlierFailedAttemptsOfTheRequest()
    {
        var (databasePath, options) = await CreateTransfersDatabaseAsync();
        var request = CreateRequest(DownloadRequestState.Active);
        var first = CreateFailedDownload("alice", @"Music\track.flac", DateTime.UtcNow.AddHours(-3));
        first.RequestId = request.Id;
        var second = CreateFailedDownload("bob", @"Stuff\track.flac", DateTime.UtcNow.AddHours(-2));
        second.RequestId = request.Id;
        var unrelated = CreateFailedDownload("alice", @"Music\other.flac", DateTime.UtcNow.AddHours(-2));

        await using (var context = new TransfersDbContext(options))
        {
            context.DownloadRequests.Add(request);
            context.Transfers.AddRange(first, second, unrelated);
            await context.SaveChangesAsync();
        }

        var service = CreateDownloadService(options, CreateHangingSoulseekClient());

        try
        {
            var (enqueued, failed) = await service.EnqueueAsync(
                "carol",
                new[] { new DownloadEnqueueRequest { Filename = @"Shared\track.flac", Size = 1234, RequestId = request.Id } });

            Assert.Empty(failed);
            var retry = Assert.Single(enqueued);
            Assert.Equal(request.Id, retry.RequestId);

            // Both old failures of this request are out of sight, so neither is picked up again later (not after a restart either).
            var visible = service.List().Select(transfer => transfer.Id).ToHashSet();
            Assert.Equal(new[] { retry.Id, unrelated.Id }.ToHashSet(), visible);
        }
        finally
        {
            await ShutdownAndDeleteDatabaseAsync(service, databasePath);
        }
    }

    [Fact]
    public async Task EnqueueAsync_SameFileAskedForAgain_ReopensItsRequest()
    {
        var (databasePath, options) = await CreateTransfersDatabaseAsync();
        var request = CreateRequest(DownloadRequestState.Completed);
        var earlier = CreateFailedDownload("alice", @"Music\track.flac", DateTime.UtcNow.AddDays(-1));
        earlier.RequestId = request.Id;
        earlier.State = TransferStates.Completed | TransferStates.Succeeded;

        await using (var context = new TransfersDbContext(options))
        {
            context.DownloadRequests.Add(request);
            context.Transfers.Add(earlier);
            await context.SaveChangesAsync();
        }

        var service = CreateDownloadService(options, CreateHangingSoulseekClient());

        try
        {
            var (enqueued, _) = await service.EnqueueAsync("alice", new[] { (Filename: @"Music\track.flac", Size: 1234L) }, CancellationToken.None);

            Assert.Equal(request.Id, Assert.Single(enqueued).RequestId);
            await using var context = new TransfersDbContext(options);
            Assert.Equal(DownloadRequestState.Active, (await context.DownloadRequests.SingleAsync()).State);
        }
        finally
        {
            await ShutdownAndDeleteDatabaseAsync(service, databasePath);
        }
    }

    [Fact]
    public async Task EnqueueAsync_FolderLargerThanTheBatchSize_GoesToThePeerInParts()
    {
        var (databasePath, options) = await CreateTransfersDatabaseAsync();
        var sent = new ConcurrentQueue<string>();
        var service = CreateDownloadService(options, CreateRecordingSoulseekClient(sent), CreateBatchOptions(perUserBatchSize: 1));

        try
        {
            var (enqueued, failed) = await service.EnqueueAsync(
                "alice",
                new[] { (Filename: @"Album\01.flac", Size: 1L), (Filename: @"Album\02.flac", Size: 1L), (Filename: @"Album\03.flac", Size: 1L) },
                CancellationToken.None);

            Assert.Equal(3, enqueued.Count);
            Assert.Empty(failed);

            await WaitUntilAsync(() => sent.Count == 1, TimeSpan.FromSeconds(5));
            await Task.Delay(300);

            // One file is with the peer; the other two wait here instead of being refused there as "Too many files".
            Assert.Single(sent);
            Assert.Equal(2, service.List(transfer => transfer.State == (TransferStates.Queued | TransferStates.Locally)).Count(transfer => transfer.Filename != sent.Single()));

            // When the first one ends, the next follows by itself.
            var first = service.List(transfer => transfer.Filename == sent.Single()).Single();
            Assert.True(service.TryCancel(first.Id));
            await WaitUntilAsync(() => sent.Count == 2, TimeSpan.FromSeconds(5));
        }
        finally
        {
            await ShutdownAndDeleteDatabaseAsync(service, databasePath);
        }
    }

    [Fact]
    public async Task EnqueueAsync_PeerRefusesBecauseItsQueueIsFull_QueuesTheFileAgainBehindTheAcceptedOnes()
    {
        var (databasePath, options) = await CreateTransfersDatabaseAsync();
        var sent = new ConcurrentQueue<string>();
        var refusals = 0;
        var service = CreateDownloadService(
            options,
            CreateRecordingSoulseekClient(sent, filename =>
            {
                // the peer holds two files and refuses the third once
                if (filename.EndsWith("03.flac", StringComparison.Ordinal) && Interlocked.Increment(ref refusals) == 1)
                {
                    throw new TransferRejectedException("Transfer rejected: Too many files");
                }
            }),
            CreateBatchOptions(perUserBatchSize: 50));

        try
        {
            // separate calls, like a folder arriving bit by bit; each call sends its file without waiting for the previous one
            var first = (await service.EnqueueAsync("alice", new[] { (Filename: @"Album\01.flac", Size: 1L) }, CancellationToken.None)).Enqueued.Single();
            await service.EnqueueAsync("alice", new[] { (Filename: @"Album\02.flac", Size: 1L) }, CancellationToken.None);
            await WaitUntilAsync(() => sent.Count == 2, TimeSpan.FromSeconds(5));
            var refused = (await service.EnqueueAsync("alice", new[] { (Filename: @"Album\03.flac", Size: 1L) }, CancellationToken.None)).Enqueued.Single();

            // The refusal is not the end: a new attempt of the same request waits locally behind the two accepted files.
            var waiting = await WaitForTransferAsync(
                () => service.Find(transfer => transfer.Filename == @"Album\03.flac" && transfer.Id != refused.Id && !transfer.Removed),
                TimeSpan.FromSeconds(5));
            Assert.Equal(refused.RequestId, waiting.RequestId);
            Assert.Equal(TransferStates.Queued | TransferStates.Locally, waiting.State);
            Assert.True(service.List(transfer => transfer.Id == refused.Id, includeRemoved: true).Single().Removed);

            await Task.Delay(300);
            Assert.Equal(1, sent.Count(filename => filename == @"Album\03.flac"));

            // As soon as one of the accepted files ends, the refused one is sent again.
            Assert.True(service.TryCancel(first.Id));
            await WaitUntilAsync(() => sent.Count(filename => filename == @"Album\03.flac") == 2, TimeSpan.FromSeconds(5));
        }
        finally
        {
            await ShutdownAndDeleteDatabaseAsync(service, databasePath);
        }
    }

    [Theory]
    [InlineData(TransferStates.Completed | TransferStates.Rejected, "Transfer rejected: Too many files", true)]
    [InlineData(TransferStates.Completed | TransferStates.Rejected, "Transfer rejected: Too many megabytes", true)]
    [InlineData(TransferStates.Completed | TransferStates.Errored, "Failed to download file a.flac from user bob: Transfer rejected: Too many files", true)]
    [InlineData(TransferStates.Completed | TransferStates.Rejected, "Transfer rejected: File not shared.", false)]
    [InlineData(TransferStates.Completed | TransferStates.Errored, "User bob appears to be offline", false)]
    [InlineData(TransferStates.Completed | TransferStates.Succeeded, "Too many files", false)]
    [InlineData(TransferStates.Queued | TransferStates.Remotely, "Too many files", false)]
    [InlineData(TransferStates.Completed | TransferStates.Rejected, null, false)]
    public void IsQueueLimitRejection_RecognisesOnlyAFullQueueAtThePeer(TransferStates state, string? exception, bool expected)
    {
        Assert.Equal(expected, DownloadService.IsQueueLimitRejection(new slskd.Transfers.Transfer { State = state, Exception = exception }));
    }

    private static async Task<(string DatabasePath, DbContextOptions<TransfersDbContext> Options)> CreateTransfersDatabaseAsync()
    {
        var databasePath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        var options = new DbContextOptionsBuilder<TransfersDbContext>()
            .UseSqlite($"Data Source={databasePath};Pooling=False")
            .Options;

        await using var context = new TransfersDbContext(options);
        await context.Database.EnsureCreatedAsync();
        return (databasePath, options);
    }

    private static DownloadRequest CreateRequest(DownloadRequestState state)
        => new()
        {
            Id = Guid.NewGuid(),
            Name = "track.flac",
            OriginalFilename = @"Music\track.flac",
            State = state,
            CreatedAt = DateTime.UtcNow.AddDays(-3),
        };

    private static slskd.Options CreateBatchOptions(int perUserBatchSize)
    {
        var directories = CreateTestOptions().Directories;
        return new slskd.Options
        {
            Directories = directories,
            Global = new slskd.Options.GlobalOptions
            {
                Download = new slskd.Options.GlobalOptions.GlobalDownloadOptions { PerUserBatchSize = perUserBatchSize },
            },
        };
    }

    // A peer that keeps every download it is sent, like a file waiting in a remote queue. Records what it was sent.
    private static Mock<ISoulseekClient> CreateRecordingSoulseekClient(ConcurrentQueue<string> sent, Action<string>? onSend = null)
    {
        var soulseekClient = new Mock<ISoulseekClient>();
        soulseekClient
            .SetupGet(client => client.Downloads)
            .Returns(Array.Empty<Soulseek.Transfer>());
        soulseekClient
            .Setup(client => client.DownloadAsync(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<Func<Task<Stream>>>(),
                It.IsAny<long>(),
                It.IsAny<long>(),
                It.IsAny<int?>(),
                It.IsAny<TransferOptions>(),
                It.IsAny<CancellationToken>()))
            .Returns(async (
                string username,
                string remoteFilename,
                Func<Task<Stream>> outputStreamFactory,
                long size,
                long startOffset,
                int? token,
                TransferOptions transferOptions,
                CancellationToken cancellationToken) =>
            {
                sent.Enqueue(remoteFilename);
                onSend?.Invoke(remoteFilename);
                await Task.Delay(Timeout.Infinite, cancellationToken);
                return null!;
            });

        return soulseekClient;
    }
}
