// <copyright file="PeerBatchGateTests.cs" company="slskdN Team">
//     Copyright (c) slskdN Team. All rights reserved.
// </copyright>
namespace slskd.Tests.Unit.Transfers.Downloads;

using System;
using System.Threading;
using System.Threading.Tasks;
using slskd.Transfers.Downloads;
using Xunit;

public class PeerBatchGateTests
{
    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task EnterAsync_LetsOneBatchThroughAndTheRestFollowAsPlacesComeFree()
    {
        var gate = new PeerBatchGate();

        Assert.True(gate.EnterAsync(2, CancellationToken.None).IsCompletedSuccessfully);
        Assert.True(gate.EnterAsync(2, CancellationToken.None).IsCompletedSuccessfully);
        var third = gate.EnterAsync(2, CancellationToken.None);
        var fourth = gate.EnterAsync(2, CancellationToken.None);

        Assert.False(third.IsCompleted);
        Assert.Equal(2, gate.Active);
        Assert.Equal(2, gate.Waiting);

        gate.Exit();
        await third.WaitAsync(Soon);

        // first come, first served: the fourth is still waiting
        Assert.False(fourth.IsCompleted);
        Assert.Equal(2, gate.Active);

        gate.Exit();
        await fourth.WaitAsync(Soon);
        Assert.Equal(0, gate.Waiting);
    }

    [Fact]
    public void EnterAsync_WithoutALimit_NeverWaits()
    {
        var gate = new PeerBatchGate();

        for (var i = 0; i < 500; i++)
        {
            Assert.True(gate.EnterAsync(0, CancellationToken.None).IsCompletedSuccessfully);
        }

        Assert.Equal(500, gate.Active);
    }

    [Fact]
    public async Task EnterAsync_CancelledWhileWaiting_DoesNotTakeAPlace()
    {
        var gate = new PeerBatchGate();
        using var cancellation = new CancellationTokenSource();
        await gate.EnterAsync(1, CancellationToken.None);
        var cancelled = gate.EnterAsync(1, cancellation.Token);
        var patient = gate.EnterAsync(1, CancellationToken.None);

        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled.WaitAsync(Soon));
        Assert.Equal(1, gate.Waiting);

        gate.Exit();
        await patient.WaitAsync(Soon);
        Assert.Equal(1, gate.Active);
    }

    [Fact]
    public async Task ShrinkToAccepted_LowersTheLimitToWhatThePeerAccepted()
    {
        var gate = new PeerBatchGate();
        await gate.EnterAsync(50, CancellationToken.None);
        await gate.EnterAsync(50, CancellationToken.None);
        await gate.EnterAsync(50, CancellationToken.None); // this one is refused by the peer

        Assert.Equal(2, gate.ShrinkToAccepted());
        gate.Exit();

        // the refused file comes back and has to wait, although the configured limit is far higher
        var again = gate.EnterAsync(50, CancellationToken.None);
        Assert.False(again.IsCompleted);

        gate.Exit();
        await again.WaitAsync(Soon);
        Assert.Equal(2, gate.Active);
    }

    [Fact]
    public async Task ShrinkToAccepted_WhenTheRefusedDownloadIsTheOnlyOne_ChangesNothing()
    {
        var gate = new PeerBatchGate();
        await gate.EnterAsync(50, CancellationToken.None);

        // nothing else is with the peer, so waiting for a place cannot help: the caller must not queue it again
        Assert.Equal(0, gate.ShrinkToAccepted());
        gate.Exit();

        Assert.True(gate.EnterAsync(50, CancellationToken.None).IsCompletedSuccessfully);
        Assert.True(gate.EnterAsync(50, CancellationToken.None).IsCompletedSuccessfully);
    }

    [Fact]
    public async Task EnterAsync_AfterTheConfiguredLimitIsRaised_AdmitsWaitingDownloads()
    {
        var gate = new PeerBatchGate();
        await gate.EnterAsync(1, CancellationToken.None);
        var waiting = gate.EnterAsync(1, CancellationToken.None);
        Assert.False(waiting.IsCompleted);

        // the option was changed to 3: the next call lets the waiting download and itself through
        await gate.EnterAsync(3, CancellationToken.None).WaitAsync(Soon);
        await waiting.WaitAsync(Soon);
        Assert.Equal(3, gate.Active);
    }
}
