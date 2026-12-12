// <copyright file="TrackLosslessRanking.cs" company="slskdN Team">
//     Copyright (c) slskdN Team. All rights reserved.
// </copyright>

namespace slskd.Wishlist
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using slskd.Transfers.Ranking;

    /// <summary>
    ///     Ranks the lossless candidates of a track-mode wishlist search, across every peer and folder. Every candidate
    ///     has already passed <see cref="TrackTitleMatch"/> (right title, right version); among those:
    ///     <list type="number">
    ///         <item>a FLAC or ALAC only before AIFF/AIF/WAV when it is shown to be of higher quality: bit depth and
    ///         sample rate both at least those of the best uncompressed file, and one of them higher than both that
    ///         file and 16 bit / 44.1 kHz;</item>
    ///         <item>AIFF/AIF/WAV before FLAC/ALAC;</item>
    ///         <item>the largest file.</item>
    ///     </list>
    ///     An unknown bit depth or sample rate counts as 16 bit / 44.1 kHz. Lossy files are not ranked here and stay
    ///     below every lossless one.
    /// </summary>
    internal sealed class TrackLosslessRanking
    {
        private const int DefaultBitDepth = 16;
        private const int DefaultSampleRate = 44100;

        private static readonly HashSet<string> Uncompressed = new(StringComparer.OrdinalIgnoreCase) { ".wav", ".aiff", ".aif" };
        private static readonly HashSet<string> Compressed = new(StringComparer.OrdinalIgnoreCase) { ".flac", ".alac", ".ape" };

        // the best bit depth and the best sample rate among the uncompressed candidates, if there are any
        private readonly (int BitDepth, int SampleRate)? bestUncompressed;

        private TrackLosslessRanking((int BitDepth, int SampleRate)? bestUncompressed)
        {
            this.bestUncompressed = bestUncompressed;
        }

        /// <summary>
        ///     Prepares the ranking for one search's candidates.
        /// </summary>
        public static TrackLosslessRanking Create(IEnumerable<SourceCandidate> candidates)
        {
            var uncompressed = candidates
                .Where(candidate => Uncompressed.Contains(Path.GetExtension(candidate.Filename)))
                .Select(Quality)
                .ToList();

            return new TrackLosslessRanking(uncompressed.Count == 0
                ? null
                : (uncompressed.Max(q => q.BitDepth), uncompressed.Max(q => q.SampleRate)));
        }

        /// <summary>
        ///     The ranking key of a candidate in the shape the wishlist compares, or null for a lossy candidate (which
        ///     keeps its existing key and therefore stays below every lossless one).
        /// </summary>
        public (int Class, double EffectiveBitrate, int CodecPreference, int SampleRate, int BitDepth, int HasBitrate, long Size)? GetQualityKey(SourceCandidate candidate)
        {
            var extension = Path.GetExtension(candidate.Filename);
            var uncompressed = Uncompressed.Contains(extension);
            if (!uncompressed && !Compressed.Contains(extension))
            {
                return null;
            }

            var provenHigher = !uncompressed && bestUncompressed.HasValue && IsProvenHigher(Quality(candidate), bestUncompressed.Value);

            // Class 2 keeps every lossless file above lossy (classes 0 and 1); the rest is compared in order.
            return (
                2,
                provenHigher ? 1 : 0,
                uncompressed ? 1 : 0,
                0,
                0,
                0,
                candidate.Size);
        }

        /// <summary>
        ///     True when a compressed file is shown to be of higher quality than the best uncompressed one.
        /// </summary>
        internal static bool IsProvenHigher((int BitDepth, int SampleRate) compressed, (int BitDepth, int SampleRate) uncompressed)
            => compressed.BitDepth >= uncompressed.BitDepth
                && compressed.SampleRate >= uncompressed.SampleRate
                && ((compressed.BitDepth > uncompressed.BitDepth && compressed.BitDepth > DefaultBitDepth)
                    || (compressed.SampleRate > uncompressed.SampleRate && compressed.SampleRate > DefaultSampleRate));

        private static (int BitDepth, int SampleRate) Quality(SourceCandidate candidate)
            => (candidate.BitDepth is > 0 ? candidate.BitDepth.Value : DefaultBitDepth,
                candidate.SampleRate is > 0 ? candidate.SampleRate.Value : DefaultSampleRate);
    }
}
