// <copyright file="TrackTitleMatchTests.cs" company="slskdN Team">
//     Copyright (c) slskdN Team. All rights reserved.
// </copyright>
namespace slskd.Tests.Unit.Wishlist;

using slskd.Wishlist;

public class TrackTitleMatchTests
{
    [Theory]

    // a plain search wants the original: no version, or "Original Mix"
    [InlineData("Artist Title", @"Music\Artist - Title.flac", true)]
    [InlineData("Artist Title", @"Music\Artist - Title (Original Mix).flac", true)]
    [InlineData("Artist Title", @"Music\Artist - Title (Original Version).flac", true)]
    [InlineData("Artist Title", @"Music\Artist - Title (Somebody Remix).flac", false)]
    [InlineData("Artist Title", @"Music\Artist - Title (Artist Remix).flac", false)] // a remix by the artist itself
    [InlineData("Artist Title", @"Music\Artist - Title (Radio Edit).flac", false)]
    [InlineData("Artist Title", @"Music\Artist - Title (Edit).flac", false)]
    [InlineData("Artist Title", @"Music\Artist - Title (Somebody Rework).flac", false)]
    [InlineData("Artist Title", @"Music\Artist - Title (Dub).flac", false)]
    [InlineData("Artist Title", @"Music\Artist - Title (VIP).flac", false)]
    [InlineData("Artist Title", @"Music\Artist - Title (Acapella).flac", false)]
    [InlineData("Artist Title", @"Music\Artist - Title (Live).flac", false)]
    [InlineData("Artist Title", @"Music\Artist - Title (Nightmare Mix).flac", false)]
    [InlineData("Artist Title", @"Music\Artist - Title (Extended Mix).flac", false)] // doubtful case, see the report
    [InlineData("Artist Title", @"Music\Artist - Title (2015 Remastered).flac", false)] // doubtful case, see the report
    [InlineData("Artist Title Original Mix", @"Music\Artist - Title.flac", true)]
    [InlineData("Artist Title Original Mix", @"Music\Artist - Title (Original Mix).flac", true)]
    [InlineData("Artist Title Original Mix", @"Music\Artist - Title (Somebody Remix).flac", false)]

    // a search with a version wants that version, by that remixer
    [InlineData("Artist Title Franky Rizardo Remix", @"Music\Artist - Title (Franky Rizardo Remix).flac", true)]
    [InlineData("Artist Title Franky Rizardo Remix", @"Music\Artist - Title (Original Mix).flac", false)]
    [InlineData("Artist Title Franky Rizardo Remix", @"Music\Artist - Title.flac", false)]
    [InlineData("Artist Title Franky Rizardo Remix", @"Music\Artist - Title (Miss Monique Remix).flac", false)]
    [InlineData("Artist Title Radio Edit", @"Music\Artist - Title (Radio Edit).flac", true)]
    [InlineData("Artist Title Radio Edit", @"Music\Artist - Title (Extended Mix).flac", false)]

    // the title in the file name itself; the artist may be in a folder name
    [InlineData("Deer Jade Coming Home", @"Deer Jade - Coming Home\01 - Coming Home.flac", true)]
    [InlineData("Space Motion Alarma", @"Space_Motion-Alarma-WEB\02-space_motion-everybody_(original_mix).flac", false)]
    [InlineData("Radio Slave Don t Stop No Sleep", @"Radio Slave - Don't Stop No Sleep\02. Radio Slave - War Dub (Version 2).flac", false)]
    [InlineData("The Prodigy Breathe", @"The Prodigy\Breathe\The Trick.flac", false)]
    [InlineData("The Prodigy Breathe", @"Cheap Trick\Breathe\11 - Heaven's Falling.flac", false)]
    [InlineData("BLOND ISH Madonna Eran Hersh Darmon Sorry", @"x\BLOND ISH, Eran Hersh, Darmon, Madonna - Sorry (Original Mix).aiff", true)]
    [InlineData("Artist feat Other Title", @"Music\Artist ft. Other - Title.flac", true)]
    [InlineData("Artist Name Song Title", @"Artist Name\01 - Song Title.flac", true)] // the artist only in the folder
    [InlineData("Artist Name Song Title", @"Artist Name - Best Of\01 - Song Title.flac", true)]
    [InlineData("Jean Joël Barbier Gnossienne No 1", @"musique\Erik Satie, Jean-Joël Barbier\Gymnopédies (2002)\08 Gnossienne No. 1.flac", true)] // one of the folder's artists
    [InlineData("Jean Joël Barbier Gnossienne No 1", @"music\Erik Satie\08 Gnossienne No. 1.flac", false)] // another artist's folder
    [InlineData("Artist Name Song Title", @"Artist Name - Song\01 - Title.flac", false)] // part of the title only in a folder
    [InlineData("Radio Slave Don t Stop No Sleep", @"Radio Slave - Don't Stop\No Sleep.flac", false)]
    [InlineData("Artist Name Song Title", @"Misc\01 - Song Title.flac", false)] // the artist nowhere
    public void Accepts_RightTitleAndRightVersionOnly(string searchText, string filename, bool expected)
    {
        Assert.Equal(expected, TrackTitleMatch.Accepts(searchText, filename));
    }

    [Fact]
    public void Markers_LeaveTheOriginalOut()
    {
        Assert.Empty(TrackTitleMatch.Markers("Artist - Title (Original Mix)"));
        Assert.Equal(new[] { "remix" }, TrackTitleMatch.Markers("Artist - Title (Franky Rizardo Remix)"));
    }
}
