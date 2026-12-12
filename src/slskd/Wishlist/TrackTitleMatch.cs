// <copyright file="TrackTitleMatch.cs" company="slskdN Team">
//     Copyright (c) slskdN Team. All rights reserved.
// </copyright>

namespace slskd.Wishlist
{
    using System;
    using System.Collections.Generic;
    using System.Linq;

    /// <summary>
    ///     Decides whether a file is the track a search asks for: the title in the file name itself, and the same
    ///     version. Used for track-mode wishlist downloads, for the "already owned" check and for replacement sources.
    /// </summary>
    /// <remarks>
    ///     A search without a version ("Artist Title", or "Artist Title Original Mix") accepts files without a version
    ///     and files named "Original Mix"; it rejects every remix, edit, rework and the like, also one by the artist
    ///     itself. A search with a version ("Artist Title Franky Rizardo Remix") accepts only files with that version.
    /// </remarks>
    internal static class TrackTitleMatch
    {
        /// <summary>
        ///     Words and phrases that name a version of a track. "Original Mix" and "Original Version" name the
        ///     original and are not versions.
        /// </summary>
        internal static readonly string[] VersionMarkers =
        [
            "remix", "remixes", "remixed", "rmx", "edit", "re edit", "reedit", "rework", "reworked", "bootleg", "dub",
            "vip", "flip", "mashup", "mash up", "cover", "live", "acoustic", "unplugged", "instrumental", "instrumentals",
            "acapella", "a cappella", "acappella", "radio edit", "club mix", "extended mix", "extended", "version",
            "mix", "remaster", "remastered", "session", "sessions", "karaoke", "demo", "demos", "rehearsal",
            "interview", "commentary",
        ];

        // words that join artist names; leaving them out of the comparison keeps "feat." and "ft." from mattering
        private static readonly HashSet<string> JoinWords = new(StringComparer.Ordinal)
        {
            "feat", "ft", "featuring", "vs", "x", "with", "and", "the", "a",
        };

        private static readonly string[][] OriginalPhrases = [["original", "mix"], ["original", "version"]];

        private static readonly string[][] MarkerWords = VersionMarkers.Select(marker => marker.Split(' ')).ToArray();

        // the markers "Extended Mix" itself yields
        private static readonly HashSet<string> ExtendedMixMarkers = new(StringComparer.Ordinal) { "extended mix", "extended", "mix" };

        /// <summary>
        ///     True when <paramref name="filename"/> is the track <paramref name="searchText"/> asks for.
        /// </summary>
        public static bool Accepts(string? searchText, string? filename)
            => TitleInFilename(searchText, filename) && SameVersion(searchText, FileName(filename));

        /// <summary>
        ///     True when <paramref name="filename"/> is the plain "Extended Mix" of the track <paramref name="searchText"/>
        ///     asks for: the title in the file name, and "Extended Mix" as its only version ("X Remix (Extended Mix)" is
        ///     a remix, not the extended mix).
        /// </summary>
        public static bool AcceptsExtendedMix(string? searchText, string? filename)
            => TitleInFilename(searchText, filename) && IsExtendedMix(FileName(filename));

        /// <summary>
        ///     True when a search also gets the extended mix next to the original: a search without any version that
        ///     does not ask for the "Original Mix" by name.
        /// </summary>
        /// <param name="searchText">The item's search text as entered, "Original Mix" included.</param>
        public static bool AllowsExtendedMix(string? searchText)
        {
            var words = OrderedWords(searchText);
            return Markers(searchText).Count == 0 && WithoutOriginal(words).Count == words.Count;
        }

        /// <summary>
        ///     True when the version a text names is exactly "Extended Mix".
        /// </summary>
        internal static bool IsExtendedMix(string? text)
            => Markers(text).SetEquals(ExtendedMixMarkers);

        /// <summary>
        ///     True when the file at <paramref name="path"/> is a plain "Extended Mix"; folder names do not count.
        /// </summary>
        internal static bool IsExtendedMixFile(string? path)
            => IsExtendedMix(FileName(path));

        /// <summary>
        ///     True when the title is in the file name itself. Folder names do not count, with one exception: the
        ///     artist may be left out of the file name when a folder names that artist ("Artist", "Artist - Album",
        ///     or several artists such as "Composer, Artist"). The search text is "artist title", so the artist is the
        ///     words in front.
        /// </summary>
        /// <remarks>
        ///     ponytail: the split between artist and title is taken from a folder name, not known; a search text
        ///     written as "title artist" is rejected when the file name leaves the artist out.
        /// </remarks>
        public static bool TitleInFilename(string? searchText, string? filename)
        {
            // "Original Mix" in the search names the version, not the title: a plain file name need not contain it
            var wanted = Significant(WithoutOriginal(OrderedWords(searchText)));
            if (wanted.Count == 0)
            {
                return false;
            }

            var present = OrderedWords(FileName(filename)).ToHashSet(StringComparer.Ordinal);
            var missing = wanted.FindIndex(present.Contains);
            if (missing == 0 && wanted.All(present.Contains))
            {
                return true;
            }

            // only the leading words may be missing, the title after them must be complete, and a folder must name
            // those words as (one of) its artists
            if (missing <= 0 || !wanted.Skip(missing).All(present.Contains))
            {
                return false;
            }

            var artist = wanted.Take(missing).ToList();
            return FolderArtists(filename).Any(folderArtist => artist.All(folderArtist.Contains));
        }

        private static List<string> Significant(IEnumerable<string> words)
            => words.Where(word => !JoinWords.Contains(word)).ToList();

        // the artist each folder names: the whole folder name, or the part before " - " ("Artist - Album")
        private static IEnumerable<List<string>> FolderArtists(string? path)
        {
            var segments = (path ?? string.Empty).Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
            foreach (var segment in segments.SkipLast(1))
            {
                // in "Artist - Song" only "Artist" is the artist; the rest is never allowed to stand in for the title
                var dash = segment.IndexOf(" - ", StringComparison.Ordinal);
                yield return Significant(OrderedWords(dash > 0 ? segment[..dash] : segment));
            }
        }

        /// <summary>
        ///     True when both texts name the same version: both none (or "Original Mix"), or the same markers.
        /// </summary>
        public static bool SameVersion(string? left, string? right)
            => Markers(left).SetEquals(Markers(right));

        /// <summary>
        ///     The version markers in a text, "Original Mix" and "Original Version" left out.
        /// </summary>
        internal static HashSet<string> Markers(string? text)
        {
            var words = WithoutOriginal(OrderedWords(text));
            var found = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 0; i < MarkerWords.Length; i++)
            {
                if (ContainsPhrase(words, MarkerWords[i]))
                {
                    found.Add(VersionMarkers[i]);
                }
            }

            return found;
        }

        private static List<string> WithoutOriginal(List<string> words)
        {
            foreach (var phrase in OriginalPhrases)
            {
                words = RemovePhrase(words, phrase);
            }

            return words;
        }

        private static List<string> OrderedWords(string? text)
            => WishlistOwnership.WordRegex.Matches((text ?? string.Empty).ToLowerInvariant()).Select(match => match.Value).ToList();

        private static string FileName(string? path)
        {
            var name = (path ?? string.Empty).Replace('\\', '/');
            name = name[(name.LastIndexOf('/') + 1)..];
            var dot = name.LastIndexOf('.');
            return dot > 0 ? name[..dot] : name;
        }

        private static bool ContainsPhrase(List<string> words, string[] phrase)
        {
            for (var i = 0; i + phrase.Length <= words.Count; i++)
            {
                if (phrase.Select((word, j) => words[i + j] == word).All(match => match))
                {
                    return true;
                }
            }

            return false;
        }

        private static List<string> RemovePhrase(List<string> words, string[] phrase)
        {
            var result = new List<string>(words.Count);
            for (var i = 0; i < words.Count; i++)
            {
                if (i + phrase.Length <= words.Count && phrase.Select((word, j) => words[i + j] == word).All(match => match))
                {
                    i += phrase.Length - 1;
                    continue;
                }

                result.Add(words[i]);
            }

            return result;
        }
    }
}
