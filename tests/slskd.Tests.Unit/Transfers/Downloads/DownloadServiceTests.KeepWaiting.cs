// <copyright file="DownloadServiceTests.KeepWaiting.cs" company="slskdN Team">
//     Copyright (c) slskdN Team. All rights reserved.
// </copyright>
namespace slskd.Tests.Unit.Transfers.Downloads;

using System;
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

// A download marked "keep waiting" stays in the peer's queue past the timeout, and may get a second source next to
// it: whichever comes in first is kept, the other is cancelled.
public partial class DownloadServiceTests
{
    [Fact]
    public async Task EnqueueAsync_SecondSourceNextToADownloadThatKeepsWaiting_GetsThroughAndTheFirstToComeInWins()
    {
        var workDirectory = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"slskdn-keep-waiting-{Guid.NewGuid():N}");
        System.IO.Directory.CreateDirectory(workDirectory);
        var (databasePath, options) = await CreateTransfersDatabaseAsync();
        var request = CreateRequest(DownloadRequestState.Active);
        var waiting = Running(request.Id, "bob", keepWaiting: true);

        await using (var context = new TransfersDbContext(options))
        {
            context.DownloadRequests.Add(request);
            context.Transfers.Add(waiting);
            await context.SaveChangesAsync();
        }

        var payload = new byte[] { 0x66, 0x4C, 0x61, 0x43, 0x00, 0x00, 0x00, 0x22 };
        var soulseekClient = new Mock<ISoulseekClient>();
        soulseekClient.SetupGet(client => client.Downloads).Returns(Array.Empty<Soulseek.Transfer>());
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
            .Returns(async (string username, string remoteFilename, Func<Task<Stream>> outputStreamFactory, long size, long startOffset, int? token, TransferOptions transferOptions, CancellationToken cancellationToken) =>
            {
                await using (var output = await outputStreamFactory())
                {
                    await output.WriteAsync(payload, cancellationToken);
                }

                var completed = new Soulseek.Transfer(TransferDirection.Download, username, remoteFilename, token: token ?? 1, state: TransferStates.Completed | TransferStates.Succeeded, size: payload.Length, startOffset: 0, bytesTransferred: payload.Length);
                transferOptions.StateChanged?.Invoke((TransferStates.InProgress, completed));
                return completed;
            });

        var configured = new slskd.Options
        {
            Directories = new slskd.Options.DirectoriesOptions
            {
                Downloads = System.IO.Path.Combine(workDirectory, "downloads"),
                Incomplete = System.IO.Path.Combine(workDirectory, "incomplete"),
            },
        };
        var service = CreateDownloadService(options, soulseekClient, configured);

        try
        {
            var (enqueued, failed) = await service.EnqueueAsync(
                "carol",
                new[] { new DownloadEnqueueRequest { Filename = @"Shared\track.flac", Size = payload.Length, RequestId = request.Id, BesideWaiting = true } });

            Assert.Empty(failed);
            Assert.Equal(request.Id, Assert.Single(enqueued).RequestId);

            await WaitUntilAsync(() => service.Find(t => t.Id == waiting.Id)?.State == (TransferStates.Completed | TransferStates.Cancelled), TimeSpan.FromSeconds(30));
            Assert.Equal(TransferStates.Completed | TransferStates.Succeeded, service.Find(t => t.Id == enqueued[0].Id)!.State);
        }
        finally
        {
            await ShutdownAndDeleteDatabaseAsync(service, databasePath);
            DeleteDirectory(workDirectory, databasePath);
        }
    }

    [Theory]
    [InlineData(true, false)] // a plain retry does not run next to it
    [InlineData(false, true)] // and nothing runs next to a download that is not marked
    public async Task EnqueueAsync_SecondAttemptOfARequest_IsRefusedUnlessItGoesNextToADownloadThatKeepsWaiting(bool keepWaiting, bool besideWaiting)
    {
        var (databasePath, options) = await CreateTransfersDatabaseAsync();
        var request = CreateRequest(DownloadRequestState.Active);

        await using (var context = new TransfersDbContext(options))
        {
            context.DownloadRequests.Add(request);
            context.Transfers.Add(Running(request.Id, "bob", keepWaiting));
            await context.SaveChangesAsync();
        }

        var service = CreateDownloadService(options, CreateHangingSoulseekClient());

        try
        {
            var (enqueued, failed) = await service.EnqueueAsync(
                "carol",
                new[] { new DownloadEnqueueRequest { Filename = @"Shared\track.flac", Size = 1234, RequestId = request.Id, BesideWaiting = besideWaiting } });

            Assert.Empty(enqueued);
            Assert.Single(failed);
        }
        finally
        {
            await ShutdownAndDeleteDatabaseAsync(service, databasePath);
        }
    }

    [Fact]
    public async Task EnqueueAsync_RetryFromTheSamePeer_KeepsTheMark_TheSameFileForAnotherRequestDoesNotGetIt()
    {
        var (databasePath, options) = await CreateTransfersDatabaseAsync();
        var retried = CreateRequest(DownloadRequestState.Active);
        var continued = CreateRequest(DownloadRequestState.Active);
        var marked = CreateFailedDownload("dave", @"Music\track.flac", DateTime.UtcNow.AddHours(-1));
        marked.RequestId = retried.Id;
        marked.KeepWaiting = true;
        var markedToo = CreateFailedDownload("alice", @"Music\track.flac", DateTime.UtcNow.AddHours(-1));
        markedToo.RequestId = retried.Id;
        markedToo.KeepWaiting = true;

        await using (var context = new TransfersDbContext(options))
        {
            context.DownloadRequests.AddRange(retried, continued);
            context.Transfers.AddRange(marked, markedToo);
            await context.SaveChangesAsync();
        }

        var service = CreateDownloadService(options, CreateHangingSoulseekClient());

        try
        {
            var (retry, _) = await service.EnqueueAsync(
                "dave",
                new[] { new DownloadEnqueueRequest { Filename = @"Music\track.flac", Size = 1234, RequestId = retried.Id } });
            Assert.True(service.Find(t => t.Id == retry.Single().Id)!.KeepWaiting);

            // the mark belongs to the download, not to the file: another request for it starts without it
            var (second, _) = await service.EnqueueAsync(
                "alice",
                new[] { new DownloadEnqueueRequest { Filename = @"Music\track.flac", Size = 1234, RequestId = continued.Id } });
            Assert.False(service.Find(t => t.Id == second.Single().Id)!.KeepWaiting);
        }
        finally
        {
            await ShutdownAndDeleteDatabaseAsync(service, databasePath);
        }
    }

    [Fact]
    public async Task SetKeepWaiting_SwitchesTheMark_AndAnUpdateFromAStaleCopyDoesNotUndoIt()
    {
        var (databasePath, options) = await CreateTransfersDatabaseAsync();
        var download = Running(Guid.NewGuid(), "bob", keepWaiting: false);

        await using (var context = new TransfersDbContext(options))
        {
            context.Transfers.Add(download);
            await context.SaveChangesAsync();
        }

        var service = CreateDownloadService(options, CreateHangingSoulseekClient());

        try
        {
            var staleCopy = service.Find(t => t.Id == download.Id)!;

            Assert.True(service.SetKeepWaiting(download.Id, true));
            Assert.False(service.SetKeepWaiting(Guid.NewGuid(), true));

            staleCopy.PlaceInQueue = 7;
            service.Update(staleCopy);

            var stored = service.Find(t => t.Id == download.Id)!;
            Assert.True(stored.KeepWaiting);
            Assert.Equal(7, stored.PlaceInQueue);
        }
        finally
        {
            await ShutdownAndDeleteDatabaseAsync(service, databasePath);
        }
    }

    private static slskd.Transfers.Transfer Running(Guid requestId, string username, bool keepWaiting)
        => new()
        {
            Id = Guid.NewGuid(),
            RequestId = requestId,
            Username = username,
            Direction = TransferDirection.Download,
            Filename = @"Music\track.flac",
            Size = 1234,
            RequestedAt = DateTime.UtcNow.AddHours(-3),
            EnqueuedAt = DateTime.UtcNow.AddHours(-3),
            State = TransferStates.Queued | TransferStates.Remotely,
            KeepWaiting = keepWaiting,
        };
}
