// <copyright file="PeerBatchGate.cs" company="slskdN Team">
//     Copyright (c) slskdN Team. All rights reserved.
// </copyright>

namespace slskd.Transfers.Downloads
{
    using System;
    using System.Collections.Generic;
    using System.Threading;
    using System.Threading.Tasks;

    /// <summary>
    ///     Sends a large folder to one peer in parts: at most <c>limit</c> downloads are with the peer at a time, the
    ///     others wait locally (in order) until one finishes. When the peer still refuses a download because its own
    ///     queue is full, the limit drops to the number it did accept.
    /// </summary>
    /// <remarks>
    ///     ponytail: the limit learned from a refusal lives in memory only and is relearned after a restart; persist it
    ///     per peer if relearning turns out to cost too many refused downloads.
    /// </remarks>
    internal sealed class PeerBatchGate
    {
        private readonly object sync = new();
        private readonly LinkedList<TaskCompletionSource> waiters = new();
        private int configuredLimit;
        private int? learnedLimit;
        private int active;

        /// <summary>
        ///     Gets the number of downloads that passed the gate and have not finished yet.
        /// </summary>
        public int Active
        {
            get
            {
                lock (sync)
                {
                    return active;
                }
            }
        }

        /// <summary>
        ///     Gets the number of downloads waiting locally for a place.
        /// </summary>
        public int Waiting
        {
            get
            {
                lock (sync)
                {
                    return waiters.Count;
                }
            }
        }

        private int Limit => Math.Min(configuredLimit <= 0 ? int.MaxValue : configuredLimit, learnedLimit ?? int.MaxValue);

        /// <summary>
        ///     Waits for a place with this peer. Completes at once while fewer than <paramref name="limit"/> downloads
        ///     are with the peer.
        /// </summary>
        /// <param name="limit">The configured number of downloads sent to one peer at a time; 0 for no limit.</param>
        /// <param name="cancellationToken">Cancels the wait (the download was cancelled or the application stops).</param>
        /// <returns>A task that completes when the download may be sent to the peer.</returns>
        public Task EnterAsync(int limit, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            TaskCompletionSource waiter;
            lock (sync)
            {
                configuredLimit = limit;
                AdmitWaiters(); // the configured limit may have been raised since the last call

                if (waiters.Count == 0 && active < Limit)
                {
                    active++;
                    return Task.CompletedTask;
                }

                waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                waiters.AddLast(waiter);
            }

            var registration = cancellationToken.Register(() =>
            {
                if (waiter.TrySetCanceled(cancellationToken))
                {
                    lock (sync)
                    {
                        waiters.Remove(waiter);
                    }
                }
            });
            _ = waiter.Task.ContinueWith(_ => registration.Dispose(), TaskScheduler.Default);

            return waiter.Task;
        }

        /// <summary>
        ///     Gives back a place obtained from <see cref="EnterAsync"/>; the longest-waiting download takes it.
        /// </summary>
        public void Exit()
        {
            lock (sync)
            {
                if (active > 0)
                {
                    active--;
                }

                AdmitWaiters();
            }
        }

        /// <summary>
        ///     Records that the peer refused a download because its queue is full. Call before <see cref="Exit"/> for
        ///     the refused download.
        /// </summary>
        /// <returns>
        ///     The number of other downloads the peer is still holding, which becomes the new limit; 0 when the refused
        ///     download was the only one, in which case the limit is unchanged and waiting would not help.
        /// </returns>
        public int ShrinkToAccepted()
        {
            lock (sync)
            {
                var accepted = Math.Max(0, active - 1);
                if (accepted > 0)
                {
                    learnedLimit = Math.Min(learnedLimit ?? int.MaxValue, accepted);
                }

                return accepted;
            }
        }

        private void AdmitWaiters()
        {
            while (waiters.First is { } next && active < Limit)
            {
                waiters.RemoveFirst();

                // a waiter cancelled at this very moment keeps its cancellation and does not take the place
                if (next.Value.TrySetResult())
                {
                    active++;
                }
            }
        }
    }
}
