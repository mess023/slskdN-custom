// <copyright file="WishlistTrackRankingTests.cs" company="slskdN Team">
//     Copyright (c) slskdN Team. All rights reserved.
// </copyright>
namespace slskd.Tests.Unit.Wishlist;

using System.Linq.Expressions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Moq;
using slskd.Search;
using slskd.Shares;
using slskd.Transfers;
using slskd.Transfers.Downloads;
using slskd.Transfers.Ranking;
using slskd.Wishlist;
using Soulseek;
using SearchFile = slskd.Search.File;
using SearchResponse = slskd.Search.Response;
using SlskdSearch = slskd.Search.Search;
using SlskdTransfer = slskd.Transfers.Transfer;

// Which file a track-mode wishlist item downloads: the asked-for version, then FLAC only when it is proven to be of
// higher quality, then AIFF/AIF/WAV before FLAC/ALAC, then the largest file.
public sealed class WishlistTrackRankingTests : IDisposable
{
    private readonly SqliteConnection wishlistConnection = new("Data Source=:memory:");
    private readonly SqliteConnection transfersConnection = new("Data Source=:memory:");
    private readonly DbContextOptions<WishlistDbContext> wishlistOptions;
    private readonly DbContextOptions<TransfersDbContext> transfersOptions;

    public WishlistTrackRankingTests()
    {
        wishlistConnection.Open();
        transfersConnection.Open();
        wishlistOptions = new DbContextOptionsBuilder<WishlistDbContext>().UseSqlite(wishlistConnection).Options;
        transfersOptions = new DbContextOptionsBuilder<TransfersDbContext>().UseSqlite(transfersConnection).Options;
        using (var wishlist = new WishlistDbContext(wishlistOptions))
        {
            wishlist.Database.EnsureCreated();
        }

        using (var transfers = new TransfersDbContext(transfersOptions))
        {
            transfers.Database.EnsureCreated();
        }
    }

    public void Dispose()
    {
        wishlistConnection.Dispose();
        transfersConnection.Dispose();
    }

    [Fact]
    public async Task DamSwindle_TheAiffWinsFromTheSmaller16BitFlac()
    {
        // 26 November: a FLAC of 46.7 MB was downloaded while a dozen AIFF/WAV copies of 66 MB were on offer.
        var chosen = await ChooseAsync(
            "Dam Swindle All I Want",
            new Offer("oxonium", @"Music\Dam Swindle\Keep on Swindling, Pt. 1 (2022)\04 - Dam Swindle - All I Want.flac", 46_730_646, 16, 44100, null),
            new Offer("rgr7000", @"DEEP HOUSE\Groove\Dam Swindle - All I Want.aiff", 66_882_520, null, null, null),
            new Offer("TRK2026", @"untitled folder 4\Dam Swindle - All I Want.wav", 66_032_154, 16, 44100, null));

        Assert.Equal("rgr7000", chosen.Username);
    }

    [Fact]
    public async Task BlondIsh_RemixesAreRejected_TheOriginalMixIsDownloaded()
    {
        var chosen = await ChooseAsync(
            "BLOND ISH Madonna Eran Hersh Darmon Sorry",
            new Offer("djsimpson", @"Sorry\BLOND ISH, Madonna, Eran Hersh, Darmon - Sorry (Miss Monique Remix).aiff", 66_218_632, null, null, null),
            new Offer("hhhh0000", @"Sorry\BLOND ISH, Madonna, Eran Hersh, Darmon - Sorry (Franky Rizardo Remix).aiff", 53_761_784, 16, 44100, null),
            new Offer("Ritro1", @"Sorry\BLOND ISH, Eran Hersh, Darmon, Madonna - Sorry (Original Mix).aiff", 53_191_554, null, null, null),
            new Offer("leandrol", @"Sorry\BLOND ISH, Madonna, Eran Hersh, Darmon - Sorry (Original Mix).wav", 52_185_198, 16, 44100, null),
            new Offer("MacDon", @"Sorry\Blond Ish, Madonna, Eran Hersh, Darmon - Sorry (With Madonna) - Franky Rizardo Remix.flac", 41_728_208, 24, 48000, null),
            new Offer("djelvigilante", @"Sorry (Remixes)\BLOND ISH, Madonna - Sorry (Eran Hersh and Darmon Remix).flac", 33_757_626, 24, 44100, null));

        Assert.Equal("Ritro1", chosen.Username);
    }

    [Fact]
    public async Task DeerJade_The24BitFlacStillWinsWhenThereIsNoAiffOrWav()
    {
        var chosen = await ChooseAsync(
            "Deer Jade Coming Home",
            new Offer("djelvigilante", @"Z:\D\Deer Jade\(2026) Coming Home\01-01. Deer Jade - Coming Home.flac", 45_618_347, 24, 44100, null),
            new Offer("uncloyed23", @"WEB-FLAC-2026\01-deer_jade - Deer Jade Coming Home (Original Mix).flac", 26_776_586, 16, 44100, 992),
            new Offer("WOLVPAKK", @"Deer Jade\Coming Home\01 Deer Jade - Coming Home.m4a", 41_017_674, null, null, null));

        Assert.Equal("djelvigilante", chosen.Username);
    }

    [Fact]
    public async Task AFlacOfProvenHigherQuality_WinsFromA16BitAiff()
    {
        var chosen = await ChooseAsync(
            "Artist Title",
            new Offer("hires", @"Music\Artist - Title.flac", 120_000_000, 24, 96000, null),
            new Offer("cd", @"Music\Artist - Title.aiff", 52_000_000, 16, 44100, null));

        Assert.Equal("hires", chosen.Username);
    }

    [Fact]
    public async Task AFlacOfUnknownQuality_DoesNotWinFromAnAiffOfUnknownQuality()
    {
        // unknown counts as 16 bit / 44.1 kHz on both sides: nothing is proven, so the uncompressed file wins
        var chosen = await ChooseAsync(
            "Artist Title",
            new Offer("flac-peer", @"Music\Artist - Title.flac", 30_000_000, null, null, null),
            new Offer("aiff-peer", @"Music\Artist - Title.aiff", 52_000_000, null, null, null));

        Assert.Equal("aiff-peer", chosen.Username);
    }

    [Fact]
    public async Task MixedCase_A24BitFlacAt44kDoesNotWinFromA16BitAiffAt48k()
    {
        // the FLAC is better in bit depth, the AIFF in sample rate: not proven higher, so the AIFF wins
        var chosen = await ChooseAsync(
            "Artist Title",
            new Offer("flac-peer", @"Music\Artist - Title.flac", 40_000_000, 24, 44100, null),
            new Offer("aiff-peer", @"Music\Artist - Title.aiff", 57_000_000, 16, 48000, null));

        Assert.Equal("aiff-peer", chosen.Username);
    }

    [Fact]
    public async Task WithinTheSameFormat_TheLargestWinsWhateverIsKnownAboutItsBitrate()
    {
        // the old ranking put "bitrate known" before size, so a short edit beat the full-length file
        var chosen = await ChooseAsync(
            "Artist Title",
            new Offer("short", @"Music\Artist - Title.flac", 22_827_046, 16, 44100, 970),
            new Offer("full", @"Music\Artist - Title.flac", 44_910_575, 16, 44100, null));

        Assert.Equal("full", chosen.Username);
    }

    [Fact]
    public async Task LossyStaysBelowLossless_HoweverLargeItIs()
    {
        var chosen = await ChooseAsync(
            "Artist Title",
            new Offer("m4a-peer", @"Music\Artist - Title.m4a", 90_000_000, null, null, null),
            new Offer("flac-peer", @"Music\Artist - Title.flac", 25_000_000, 16, 44100, null));

        Assert.Equal("flac-peer", chosen.Username);
    }

    [Theory]
    [InlineData(24, 96000, 16, 44100, true)]
    [InlineData(24, 44100, 16, 44100, true)]
    [InlineData(16, 48000, 16, 44100, true)]
    [InlineData(16, 44100, 16, 44100, false)] // equal: nothing proven
    [InlineData(24, 44100, 16, 48000, false)] // mixed: lower sample rate
    [InlineData(24, 96000, 24, 96000, false)]
    [InlineData(16, 44100, 16, 32000, false)] // higher than the AIFF, but not higher than 16 bit / 44.1 kHz
    public void IsProvenHigher_FollowsTheRule(int flacBits, int flacRate, int aiffBits, int aiffRate, bool expected)
    {
        Assert.Equal(expected, TrackLosslessRanking.IsProvenHigher((flacBits, flacRate), (aiffBits, aiffRate)));
    }

    private sealed record Offer(string Username, string Filename, long Size, int? BitDepth, int? SampleRate, int? BitRate);

    [Fact]
    public async Task OnlyRemixesOnOffer_NothingIsDownloaded()
    {
        // a plain search wants the original; a remix is never downloaded in its place, the item searches again later
        var queued = await QueuedAsync(
            "BLOND ISH Madonna Eran Hersh Darmon Sorry",
            new Offer("djsimpson", @"Sorry\BLOND ISH, Madonna, Eran Hersh, Darmon - Sorry (Miss Monique Remix).aiff", 66_218_632, null, null, null),
            new Offer("MacDon", @"Sorry\Blond Ish, Madonna, Eran Hersh, Darmon - Sorry (With Madonna) - Franky Rizardo Remix.flac", 41_728_208, 24, 48000, null),
            new Offer("djelvigilante", @"Sorry (Remixes)\BLOND ISH, Madonna - Sorry (Eran Hersh and Darmon Remix).flac", 33_757_626, 24, 44100, null));

        Assert.Empty(queued);
    }

    [Fact]
    public async Task ASearchForARemix_AcceptsOnlyThatRemix()
    {
        var chosen = await ChooseAsync(
            "BLOND ISH Madonna Sorry Franky Rizardo Remix",
            new Offer("Ritro1", @"Sorry\BLOND ISH, Madonna - Sorry (Original Mix).aiff", 99_000_000, null, null, null),
            new Offer("djsimpson", @"Sorry\BLOND ISH, Madonna - Sorry (Miss Monique Remix).aiff", 98_000_000, null, null, null),
            new Offer("plain", @"Sorry\BLOND ISH, Madonna - Sorry.wav", 97_000_000, null, null, null),
            new Offer("MacDon", @"Sorry\Blond Ish, Madonna - Sorry (Franky Rizardo Remix).flac", 41_728_208, 24, 48000, null),
            new Offer("hhhh0000", @"Sorry\BLOND ISH, Madonna - Sorry (Franky Rizardo Remix).aiff", 53_761_784, 16, 44100, null));

        // both Franky Rizardo files are approved; the 24-bit/48 kHz FLAC is proven higher than the 16-bit AIFF
        Assert.Equal("MacDon", chosen.Username);
    }

    [Theory]
    [InlineData(@"Music\Artist - Title.aiff")]
    [InlineData(@"Music\Artist - Title (Original Mix).aiff")]
    public async Task ASearchForTheOriginalMix_AcceptsAPlainFileAndAnOriginalMix(string filename)
    {
        var chosen = await ChooseAsync(
            "Artist Title Original Mix",
            new Offer("good", filename, 50_000_000, null, null, null),
            new Offer("remix", @"Music\Artist - Title (Somebody Remix).aiff", 90_000_000, null, null, null));

        Assert.Equal("good", chosen.Username);
    }

    [Fact]
    public async Task SpaceMotion_AnotherTrackInTheRightFolderIsRejected()
    {
        // 26 November: "Everybody" was downloaded for "Alarma" because the folder carried the release name
        var queued = await QueuedAsync(
            "Space Motion Alarma",
            new Offer("uncloyed23", @"Space_Motion-Alarma-WEB-FLAC-2026\02-space_motion-everybody_(original_mix).flac", 25_400_000, 16, 44100, 1000));

        Assert.Empty(queued);
    }

    [Fact]
    public async Task SpaceMotion_TheRightTrackFromTheSameFolderIsDownloaded()
    {
        var queued = await QueuedAsync(
            "Space Motion Alarma",
            new Offer("uncloyed23", @"Space_Motion-Alarma-WEB-FLAC-2026\02-space_motion-everybody_(original_mix).flac", 25_400_000, 16, 44100, 1000),
            new Offer("uncloyed23", @"Space_Motion-Alarma-WEB-FLAC-2026\01-space_motion-alarma_(original_mix).flac", 24_900_000, 16, 44100, 1000));

        Assert.EndsWith("01-space_motion-alarma_(original_mix).flac", Assert.Single(queued).Filename);
    }

    [Fact]
    public async Task RadioSlave_ALongerTrackFromTheSameReleaseIsRejected_EvenWithoutAiff()
    {
        var chosen = await ChooseAsync(
            "Radio Slave Don t Stop No Sleep",
            new Offer("Dubinyamind", @"Radio Slave - Don't Stop No Sleep\02. Radio Slave - War Dub (Version 2).flac", 64_000_000, 16, 44100, null),
            new Offer("SphinX", @"Radio Slave - Don't Stop No Sleep\01 - Radio Slave - Don't Stop No Sleep.flac", 47_000_000, 16, 44100, null),
            new Offer("cally999", @"Singles\02 Don't Stop No Sleep (Acapella).flac", 3_100_000, 16, 44100, null));

        Assert.Equal("SphinX", chosen.Username);
    }

    [Fact]
    public async Task TheProdigyBreathe_TheTrickAndACheapTrickSongAreRejected()
    {
        var queued = await QueuedAsync(
            "The Prodigy Breathe",
            new Offer("uckmc", @"Music backup Q-Z\The Prodigy\1997.06.30 The Fat Of The Land\1996.11.11 Breathe\The Trick.flac", 28_331_178, 16, 44100, null),
            new Offer("ManicEpiphany", @"Cheap Trick\Disc 10 - Next Position Please\Breathe\11 - Heaven's Falling.flac", 28_515_959, 16, 44100, null));

        Assert.Empty(queued);
    }

    [Fact]
    public async Task PlainSearch_OnlyAnOriginal_OneDownload()
    {
        var queued = await QueuedAsync(
            "Artist Title",
            new Offer("a", @"Music\Artist - Title.aiff", 50_000_000, null, null, null),
            new Offer("b", @"Music\Artist - Title (Original Mix).flac", 30_000_000, null, null, null));

        Assert.Equal(new[] { "a" }, queued.Select(q => q.Username));
    }

    [Fact]
    public async Task PlainSearch_OriginalAndExtendedMix_BothAreDownloaded()
    {
        var queued = await QueuedAsync(
            "Artist Title",
            new Offer("original", @"Music\Artist - Title (Original Mix).aiff", 50_000_000, null, null, null),
            new Offer("extended", @"Music\Artist - Title (Extended Mix).aiff", 70_000_000, null, null, null),
            new Offer("extended-flac", @"Music\Artist - Title (Extended Mix).flac", 45_000_000, 16, 44100, null));

        Assert.Equal(new[] { "extended", "original" }, queued.Select(q => q.Username).OrderBy(u => u));
    }

    [Fact]
    public async Task PlainSearch_OnlyAnExtendedMix_ItIsDownloaded()
    {
        var queued = await QueuedAsync(
            "Artist Title",
            new Offer("extended", @"Music\Artist - Title (Extended Mix).flac", 45_000_000, 16, 44100, null));

        Assert.Equal(new[] { "extended" }, queued.Select(q => q.Username));
    }

    [Fact]
    public async Task OriginalMixSearch_NeverTakesTheExtendedMix()
    {
        var queued = await QueuedAsync(
            "Artist Title Original Mix",
            new Offer("original", @"Music\Artist - Title (Original Mix).aiff", 50_000_000, null, null, null),
            new Offer("extended", @"Music\Artist - Title (Extended Mix).aiff", 70_000_000, null, null, null));

        Assert.Equal(new[] { "original" }, queued.Select(q => q.Username));
    }

    [Fact]
    public async Task PlainSearch_ARemixInItsExtendedMixIsNotTheExtendedMix()
    {
        var queued = await QueuedAsync(
            "Artist Title",
            new Offer("remix", @"Music\Artist - Title (Somebody Remix) (Extended Mix).aiff", 70_000_000, null, null, null));

        Assert.Empty(queued);
    }

    [Fact]
    public async Task ExtendedMixSearch_TakesOnlyTheExtendedMix()
    {
        var queued = await QueuedAsync(
            "Artist Title Extended Mix",
            new Offer("original", @"Music\Artist - Title.aiff", 90_000_000, null, null, null),
            new Offer("extended", @"Music\Artist - Title (Extended Mix).flac", 45_000_000, 16, 44100, null));

        Assert.Equal(new[] { "extended" }, queued.Select(q => q.Username));
    }

    private async Task<(string Username, string Filename)> ChooseAsync(string searchText, params Offer[] offers)
    {
        var queued = await QueuedAsync(searchText, offers);
        return queued.Count == 0 ? (string.Empty, string.Empty) : Assert.Single(queued);
    }

    private async Task<List<(string Username, string Filename)>> QueuedAsync(string searchText, params Offer[] offers)
    {
        var itemId = Guid.NewGuid();
        await using (var context = new WishlistDbContext(wishlistOptions))
        {
            context.WishlistItems.Add(new WishlistItem { Id = itemId, SearchText = searchText, Enabled = true, AutoDownload = true, MaxResults = 100 });
            await context.SaveChangesAsync();
        }

        var searches = new Mock<ISearchService>();
        searches
            .Setup(s => s.StartAsync(It.IsAny<Guid>(), It.IsAny<SearchQuery>(), It.IsAny<SearchScope>(), It.IsAny<SearchOptions>(), It.IsAny<List<string>>(), It.IsAny<string>(), It.IsAny<Guid?>()))
            .ReturnsAsync(new SlskdSearch { State = SearchStates.Requested });
        searches
            .Setup(s => s.FindAsync(It.IsAny<Expression<Func<SlskdSearch, bool>>>(), It.IsAny<bool>()))
            .ReturnsAsync(new SlskdSearch
            {
                State = SearchStates.Completed,
                ResponseCount = offers.Length,
                FileCount = offers.Length,
                Responses = offers
                    .Select(offer => new SearchResponse
                    {
                        Username = offer.Username,
                        HasFreeUploadSlot = true,
                        FileCount = 1,
                        Files = new List<SearchFile>
                        {
                            new()
                            {
                                Filename = offer.Filename,
                                Size = offer.Size,
                                Extension = Path.GetExtension(offer.Filename).TrimStart('.'),
                                BitDepth = offer.BitDepth,
                                SampleRate = offer.SampleRate,
                                BitRate = offer.BitRate,
                                Length = 300,
                            },
                        },
                    })
                    .ToList(),
            });

        // the ranking service only breaks ties between equal plans; it keeps the order it is given
        var ranking = new Mock<ISourceRankingService>();
        ranking
            .Setup(r => r.RankSourcesAsync(It.IsAny<IEnumerable<SourceCandidate>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<SourceCandidate> candidates, CancellationToken _) => candidates
                .Select(c => new RankedSource { Username = c.Username, Filename = c.Filename, Size = c.Size, SmartScore = 1 })
                .ToList());

        var queued = new List<(string Username, string Filename)>();
        var downloads = new Mock<IDownloadService>();
        downloads
            .Setup(d => d.EnqueueAsync(It.IsAny<string>(), It.IsAny<IEnumerable<DownloadEnqueueRequest>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string username, IEnumerable<DownloadEnqueueRequest> files, CancellationToken _) =>
            {
                queued.AddRange(files.Select(file => (username, file.Filename)));
                return (files.Select(file => new SlskdTransfer { Id = Guid.NewGuid(), Username = username, Filename = file.Filename }).ToList(), new List<string>());
            });

        var shares = new Mock<IShareService>();
        shares.Setup(s => s.SearchLocalAsync(It.IsAny<SearchQuery>())).ReturnsAsync(Array.Empty<Soulseek.File>());

        var service = new WishlistService(
            new Factory<WishlistDbContext>(() => new WishlistDbContext(wishlistOptions)),
            new Factory<TransfersDbContext>(() => new TransfersDbContext(transfersOptions)),
            searches.Object,
            Mock.Of<ISoulseekClient>(),
            new TestOptionsMonitor<slskd.Options>(new slskd.Options
            {
                Wishlist = new slskd.Options.WishlistOptions { MaxDownloads = 1, Filter = ".flac OR .wav OR .alac OR .aiff OR .aif OR .m4a" },
            }),
            ranking.Object,
            downloads.Object,
            userBlockService: null,
            shareService: shares.Object);

        await service.RunSearchAsync(itemId);

        return queued;
    }

    private sealed class Factory<TContext>(Func<TContext> create) : IDbContextFactory<TContext>
        where TContext : DbContext
    {
        public TContext CreateDbContext() => create();
    }
}
