// <copyright file="WishlistOwnershipTests.cs" company="slskdN Team">
//     Copyright (c) slskdN Team. All rights reserved.
// </copyright>
namespace slskd.Tests.Unit.Wishlist;

using slskd.Wishlist;

// A wrong "already owned" keeps a track from ever being downloaded, so every doubt has to come out as "not owned".
public class WishlistOwnershipTests
{
    [Theory]
    [InlineData(@"Music\complete\Hidden Empire - Hot Girls Hot Boys (Original Mix).flac")]
    [InlineData("Music/complete/hidden empire - hot girls hot boys.FLAC")]
    [InlineData(@"@@abcde\Soulseek\03 Hot Girls Hot Boys - Hidden Empire.wav")]
    [InlineData(@"Music\Hidden_Empire-Hot_Girls_Hot_Boys.aiff")]
    public void IsOwnedCopy_LosslessFileNamedAfterEveryWordOfTheSearch_IsOwned(string path)
    {
        Assert.True(WishlistOwnership.IsOwnedCopy("Hidden Empire Hot Girls Hot Boys", path));
    }

    // The hard rule: nothing in a folder for unfinished downloads counts, however well the name matches.
    [Theory]
    [InlineData(@"Music\Incomplete\Hidden Empire - Hot Girls Hot Boys.flac")]
    [InlineData(@"Music\incomplete\sub\Hidden Empire - Hot Girls Hot Boys.flac")]
    [InlineData(@"Music\downloading\Hidden Empire - Hot Girls Hot Boys.flac")]
    [InlineData(@"Music\Downloading\Hidden Empire - Hot Girls Hot Boys.flac")]
    [InlineData("Music/DOWNLOADING/Hidden Empire - Hot Girls Hot Boys.flac")]
    [InlineData(@"slskd-incomplete\Hidden Empire - Hot Girls Hot Boys.flac")]
    [InlineData(@"Incomplete\Hidden Empire - Hot Girls Hot Boys.flac")]
    public void IsOwnedCopy_FileInAFolderForUnfinishedDownloads_IsNeverOwned(string path)
    {
        Assert.False(WishlistOwnership.IsOwnedCopy("Hidden Empire Hot Girls Hot Boys", path));
    }

    [Theory]
    [InlineData(@"Music\Hidden Empire - Hot Girls Hot Boys.mp3")] // lossy does not count
    [InlineData(@"Music\Hidden Empire - Hot Girls Hot Boys.m4a")] // may be lossy: in doubt
    [InlineData(@"Music\Hidden Empire - Hot Girls Hot Boys.flac.part")]
    [InlineData(@"Music\Hidden Empire - Hot Girls Hot Boys")] // no extension
    [InlineData(@"Music\Hidden Empire\Hot Girls Hot Boys\01 - Intro.flac")] // the words are only in folder names
    [InlineData(@"Music\Hidden Empire\03 - Hot Girls Hot Boys.flac")] // artist only in a folder name
    [InlineData(@"Music\Hidden Empire - Hot Girls.flac")] // a word is missing
    [InlineData(@"Music\Hidden Empires - Hotel Girls Hot Boys.flac")] // parts of other words are not the word
    [InlineData("")]
    public void IsOwnedCopy_AnythingLessThanAFullLosslessNameMatch_IsNotOwned(string path)
    {
        Assert.False(WishlistOwnership.IsOwnedCopy("Hidden Empire Hot Girls Hot Boys", path));
    }

    [Theory]
    [InlineData("Thriller")] // one word does not identify a track
    [InlineData("Hidden Empire -live")] // an exclusion cannot be honoured by a word match
    [InlineData("Hidden OR Empire")]
    [InlineData("\"Hidden Empire\" Hot")]
    [InlineData("")]
    [InlineData(null)]
    public void IsOwnedCopy_SearchTextThatAWordMatchCannotHonour_IsNotOwned(string? searchText)
    {
        Assert.False(WishlistOwnership.IsOwnedCopy(searchText, @"Music\Hidden Empire - Hot Girls Hot Boys Thriller live.flac"));
    }

    // Another version of the track holds every word of the search too; owning it is not owning the track asked for.
    [Theory]
    [InlineData("Artist Title", @"Music\Artist - Title (Live).flac", false)]
    [InlineData("Artist Title", @"Music\Artist - Title (Remix).flac", false)]
    [InlineData("Artist Title", @"Music\Artist - Title (Radio Edit).flac", false)]
    [InlineData("Artist Title", @"Music\Artist - Title (Acoustic Version).wav", false)]
    [InlineData("Artist Title", @"Music\Artist - Title (Instrumental).flac", false)]
    [InlineData("Artist Title live", @"Music\Artist - Title (Live).flac", true)] // the live version was asked for
    [InlineData("Artist Title remix", @"Music\Artist - Title (Remix).flac", true)]
    [InlineData("Artist Title", @"Music\Artist - Title (Original Mix).flac", true)]
    [InlineData("Artist Title", @"Music\Artist - Title (Extended Mix).flac", false)] // an extended mix is a version too
    [InlineData("Artist Title", @"Music\Artist - Title (Edit).flac", false)] // so is an edit
    [InlineData("Artist Title edit", @"Music\Artist - Title (Edit).flac", true)]
    public void IsOwnedCopy_AnotherVersionOfTheTrack_IsNotOwned(string searchText, string path, bool expected)
    {
        Assert.Equal(expected, WishlistOwnership.IsOwnedCopy(searchText, path));
    }

    // The original and the extended mix are told apart: an owned extended mix does not count as the original.
    [Theory]
    [InlineData(@"Music\Artist - Title (Extended Mix).flac", true, true)]
    [InlineData(@"Music\Artist - Title (Extended Mix).flac", false, false)]
    [InlineData(@"Music\Artist - Title.flac", true, false)]
    [InlineData(@"Music\Artist - Title.flac", false, true)]
    [InlineData(@"Music\Artist - Title (Somebody Remix) (Extended Mix).flac", true, false)] // a remix, not the extended mix
    public void IsOwnedCopy_LooksForEitherTheOriginalOrTheExtendedMix(string path, bool extendedMix, bool expected)
    {
        Assert.Equal(expected, WishlistOwnership.IsOwnedCopy("Artist Title", path, extendedMix));
    }

    [Fact]
    public void IsOwnedCopy_MatchesWholeWordsRegardlessOfPunctuationAndScript()
    {
        Assert.True(WishlistOwnership.IsOwnedCopy("Lika Deep Звездопад", @"Music\Lika Deep - Звездопад (Original Mix).flac"));
        Assert.True(WishlistOwnership.IsOwnedCopy("Meduza GENESI - Freak", @"Music\04 GENESI & MEDUZA — Freak.flac"));
        Assert.False(WishlistOwnership.IsOwnedCopy("Matt Mørra Second Skin", @"Music\Matt Morra - Second Skin.flac"));
    }
}
