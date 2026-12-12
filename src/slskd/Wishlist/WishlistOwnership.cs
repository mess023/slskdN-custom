// <copyright file="WishlistOwnership.cs" company="slskdN Team">
//     Copyright (c) slskdN Team. All rights reserved.
// </copyright>

namespace slskd.Wishlist
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Text.RegularExpressions;

    /// <summary>
    ///     Decides whether a file in the local shares already satisfies a track-mode wishlist item.
    /// </summary>
    /// <remarks>
    ///     A wrong "yes" keeps the track from ever being downloaded, so every doubt counts as "no": the file must be
    ///     lossless, must not sit in a folder for unfinished downloads, and its own name (not a folder name) must
    ///     contain every word of the search text as a whole word.
    /// </remarks>
    internal static class WishlistOwnership
    {
        private static readonly HashSet<string> LosslessExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".flac", ".wav", ".aiff", ".aif", ".alac", ".ape", ".wv",
        };

        // Folders whose content is still being downloaded. Matched as part of a folder name, so "slskd-incomplete" counts too.
        private static readonly string[] UnfinishedFolderMarkers = ["incomplete", "downloading"];

        /// <summary>
        ///     A word: a run of letters and digits.
        /// </summary>
        internal static readonly Regex WordRegex = new(@"[\p{L}\p{N}]+", RegexOptions.Compiled | RegexOptions.CultureInvariant);

        /// <summary>
        ///     True when the shared file at <paramref name="path"/> is a finished lossless copy of the track that
        ///     <paramref name="searchText"/> asks for.
        /// </summary>
        /// <param name="searchText">The item's search text, as sent to Soulseek.</param>
        /// <param name="path">The shared file's path; either separator.</param>
        /// <returns>Whether the file counts as already owned.</returns>
        /// <param name="extendedMix">True to look for the track's plain "Extended Mix" instead of the version the
        /// search text names.</param>
        public static bool IsOwnedCopy(string? searchText, string? path, bool extendedMix = false)
        {
            var segments = (path ?? string.Empty).Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length == 0 || IsInUnfinishedFolder(segments))
            {
                return false;
            }

            var name = segments[^1];
            var dot = name.LastIndexOf('.');
            if (dot <= 0 || !LosslessExtensions.Contains(name[dot..]))
            {
                return false;
            }

            // exclusions, alternatives and phrases say more than "these words"; a plain word match cannot honour them
            var terms = (searchText ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (terms.Any(term => (term.Length > 1 && term[0] == '-') || term.Contains('"') || term.Equals("OR", StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }

            // a single word does not identify a track
            var wanted = Words(string.Join(' ', terms));
            var found = Words(name[..dot]);
            if (wanted.Count < 2 || !wanted.IsSubsetOf(found))
            {
                return false;
            }

            // "Artist - Title (Live)" holds every word of "Artist Title", but it is another version of the track
            return extendedMix
                ? TrackTitleMatch.IsExtendedMix(name[..dot])
                : TrackTitleMatch.SameVersion(searchText, name[..dot]);
        }

        /// <summary>
        ///     True when any folder on the way to the file holds unfinished downloads.
        /// </summary>
        internal static bool IsInUnfinishedFolder(IReadOnlyList<string> segments)
        {
            for (var i = 0; i < segments.Count - 1; i++)
            {
                if (UnfinishedFolderMarkers.Any(marker => segments[i].Contains(marker, StringComparison.OrdinalIgnoreCase)))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        ///     The words of a text: runs of letters and digits, lower-cased.
        /// </summary>
        internal static HashSet<string> Words(string? text)
            => WordRegex.Matches((text ?? string.Empty).ToLowerInvariant()).Select(match => match.Value).ToHashSet(StringComparer.Ordinal);
    }
}
